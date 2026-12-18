"""Data-ingestion job runner (queue-driven).

The .NET API enqueues an ``ingestion`` job; this module runs the bundled ingestion CLI
(``src/MarketEdge.Ingestion/cli.py``) on the worker — the Python host that already has
yfinance + pyodbc installed. Running ingestion here (instead of spawning Python from the
.NET API) is what makes ingestion work on cloud, where the API App Service has no Python
runtime or ingestion code.

Each step (``bars`` -> ``technical`` -> ``fundamentals``) is run as a subprocess with the
worker's interpreter; the ingestion CLI reads ``SQL_CONNECTION_STRING`` from the inherited
environment, so it talks to the same database as the worker. Progress and terminal state
are written to the run's ``JobRun`` row.
"""
from __future__ import annotations

import logging
import os
import subprocess
import sys
from datetime import datetime, timezone

from db import get_connection, update_job_status
from job_stages import StageTracker, steps_to_specs

logger = logging.getLogger(__name__)

# Steps in execution order; the bars step seeds the ticker universe internally.
_PIPELINE = ("bars", "technical", "fundamentals")

# Keep the tail of subprocess output for diagnostics (mirrors the old API behaviour).
_OUTPUT_TAIL = 4000

# Upper bound (seconds) on the inline bars-refresh subprocess run by the Stage 2 job. A hung
# yfinance fetch must not hold the Stage 2 run open past the queue visibility timeout (5h),
# which would risk the message being re-delivered and the run processed twice. Generous versus a
# realistic per-market bars fetch (minutes), yet well under the visibility limit. Env-overridable.
_BARS_REFRESH_TIMEOUT = int(os.getenv("BARS_REFRESH_TIMEOUT", "7200"))


def _now() -> datetime:
    return datetime.now(timezone.utc).replace(tzinfo=None)


def _resolve_cli() -> str:
    """Locate the ingestion ``cli.py``.

    Deployment bundles the ingestion project alongside the worker as ``ingestion/``; the
    repo layout keeps it as a sibling ``../MarketEdge.Ingestion``. ``INGESTION_DIR`` wins
    if set.
    """
    here = os.path.dirname(os.path.abspath(__file__))
    candidates = []
    env_dir = os.getenv("INGESTION_DIR")
    if env_dir:
        candidates.append(env_dir)
    candidates.append(os.path.join(here, "ingestion"))
    candidates.append(os.path.join(here, "..", "MarketEdge.Ingestion"))
    for d in candidates:
        cli = os.path.join(d, "cli.py")
        if os.path.isfile(cli):
            return cli
    raise FileNotFoundError(
        "Ingestion cli.py not found. Looked in: " + ", ".join(candidates)
    )


def _ordered_steps(requested: list[str] | None) -> list[str]:
    if not requested:
        return list(_PIPELINE)
    wanted = {str(s).lower() for s in requested}
    return [s for s in _PIPELINE if s in wanted]


def _build_args(cli: str, step: str, market: str, payload: dict,
                run_id: int | None = None,
                progress_start: int | None = None,
                progress_end: int | None = None,
                stage_key: str | None = None) -> list[str]:
    args = [sys.executable, cli, "ingest", step, "--market", market]
    if payload.get("testSample"):
        args.append("--test-sample")
    limit = payload.get("limit")
    if limit is not None:
        args += ["--limit", str(int(limit))]
    if payload.get("missingOnly"):
        args.append("--missing")
    if payload.get("force"):
        # Full refresh: bypass --missing and earnings-window filters in the CLI.
        args.append("--force")
    sectors = payload.get("sectorIds")
    if sectors:
        if isinstance(sectors, (list, tuple)):
            sectors = ",".join(str(s) for s in sectors)
        args += ["--sectors", str(sectors)]
    symbols = payload.get("symbols")
    if symbols:
        if isinstance(symbols, (list, tuple)):
            symbols = ",".join(str(s) for s in symbols)
        args += ["--symbols", str(symbols)]
    if step == "fundamentals" and market == "india" and payload.get("includeIndexMembers"):
        args.append("--include-index-members")
    if step == "bars" and payload.get("historyDays") is not None:
        args += ["--history-days", str(int(payload["historyDays"]))]
    # Let the step report live in-band progress straight to its JobRun row.
    if run_id is not None and progress_start is not None and progress_end is not None:
        args += ["--run-id", str(int(run_id)),
                 "--progress-start", str(int(progress_start)),
                 "--progress-end", str(int(progress_end))]
        if stage_key:
            args += ["--stage-key", str(stage_key)]
    return args


def run_steps_inline(market: str, symbols: list[str] | None, steps: list[str]) -> tuple[bool, str]:
    """Run ingestion steps as subprocesses WITHOUT creating/updating a JobRun.

    Used by other jobs that need to reuse ingestion logic mid-run — e.g. the pre-close scan
    refreshing the ``TickerTechnical`` snapshot (prices/52W + market cap) for the scanned
    universe so breakout confidence and lookups see today's data. Returns ``(failed, output_tail)``.
    """
    cli = _resolve_cli()
    cli_dir = os.path.dirname(cli)
    market = (market or "").lower()
    payload = {"symbols": symbols} if symbols else {}
    output: list[str] = []
    failed = False
    for step in _ordered_steps(steps):
        args = _build_args(cli, step, market, payload)
        try:
            proc = subprocess.run(
                args, cwd=cli_dir, env=os.environ.copy(),
                capture_output=True, text=True,
            )
            if proc.stdout:
                output.append(proc.stdout)
            if proc.stderr:
                output.append(proc.stderr)
            exit_code = proc.returncode
        except Exception as exc:  # noqa: BLE001 - record launch failure, stop
            output.append(f"[launch error] {exc}")
            exit_code = -1
        if exit_code != 0:
            failed = True
            output.append(f"[step '{step}' exited {exit_code}]")
            break
    full = "\n".join(output)
    return failed, (full[-_OUTPUT_TAIL:] if len(full) > _OUTPUT_TAIL else full)


def run_bars_refresh_inline(
    market: str,
    *,
    sector_ids: list[int] | None = None,
    limit: int | None = None,
    test_sample: bool = False,
    symbols: list[str] | None = None,
    history_days: int | None = None,
    timeout_seconds: int | None = None,
) -> tuple[bool, str]:
    """Run a full daily-bars refresh for a universe WITHOUT creating/updating a JobRun.

    Used by the Stage 2 analysis job to bring the analyzed universe's daily bars current in
    ``{Market}Bars1D`` before it reads them (Stage 2 runs entirely on the DB). The scheduled
    pre-close scan only refreshes bars for the *stage2* universe, so without this non-stage2
    stocks would be analysed on stale bars and a name that just entered Stage 2 could never be
    discovered.

    The universe is scoped with the ingestion CLI's ``--sectors``/``--limit``/``--test-sample``
    filters (matching the Stage 2 run) rather than an enumerated symbol list, so a full-market
    refresh doesn't exceed the OS command-line length limit. ``symbols`` may be passed for a
    small, explicit set (e.g. a retry run). ``--missing`` is intentionally NOT set: this is a
    full re-fetch so already-present-but-stale bars are overwritten with the latest window.
    Returns ``(failed, output_tail)``.
    """
    cli = _resolve_cli()
    cli_dir = os.path.dirname(cli)
    market = (market or "").lower()

    payload: dict = {}
    if test_sample:
        payload["testSample"] = True
    if limit is not None:
        payload["limit"] = int(limit)
    if sector_ids:
        payload["sectorIds"] = list(sector_ids)
    if symbols:
        payload["symbols"] = list(symbols)
    if history_days is not None:
        payload["historyDays"] = history_days

    args = _build_args(cli, "bars", market, payload)
    output: list[str] = []
    failed = False
    timeout = min(_BARS_REFRESH_TIMEOUT, timeout_seconds) if timeout_seconds is not None else _BARS_REFRESH_TIMEOUT
    if timeout <= 0:
        raise ValueError("Bars refresh timeout must be positive")
    try:
        proc = subprocess.run(
            args, cwd=cli_dir, env=os.environ.copy(),
            capture_output=True, text=True, timeout=timeout,
        )
        if proc.stdout:
            output.append(proc.stdout)
        if proc.stderr:
            output.append(proc.stderr)
        if proc.returncode != 0:
            failed = True
            output.append(f"[bars refresh exited {proc.returncode}]")
    except subprocess.TimeoutExpired as exc:  # noqa: BLE001 - bounded fetch; caller continues
        failed = True
        if exc.stdout:
            output.append(exc.stdout if isinstance(exc.stdout, str) else exc.stdout.decode(errors="replace"))
        output.append(f"[bars refresh timed out after {timeout}s]")
    except Exception as exc:  # noqa: BLE001 - record launch failure, caller decides
        failed = True
        output.append(f"[bars refresh launch error] {exc}")

    full = "\n".join(output)
    return failed, (full[-_OUTPUT_TAIL:] if len(full) > _OUTPUT_TAIL else full)


def run_ingestion_job(payload: dict) -> None:
    market = str(payload["market"]).lower()
    run_id = int(payload["runId"])
    steps = _ordered_steps(payload.get("steps"))
    missing = bool(payload.get("missingOnly"))

    cli = _resolve_cli()
    cli_dir = os.path.dirname(cli)
    output: list[str] = []

    conn = get_connection()
    try:
        update_job_status(conn, run_id, "running", progress=0, started_at=_now())
        logger.info(
            "Ingestion run %s: market=%s steps=%s missing=%s cli=%s",
            run_id, market, steps, missing, cli,
        )

        # One stage per ingestion step; the subprocess reports its own per-stage progress
        # while the runner owns the overall Progress bar (write_progress=False).
        tracker = StageTracker(conn, run_id, steps_to_specs(steps), write_progress=False)
        tracker.publish()

        failed = _run_steps(conn, run_id, market, steps, payload, cli, cli_dir, output,
                            tracker=tracker)

        full = "\n".join(output)
        tail = full[-_OUTPUT_TAIL:] if len(full) > _OUTPUT_TAIL else full
        if failed:
            update_job_status(conn, run_id, "failed", error=tail,
                              stages=tracker.snapshot(), completed_at=_now())
            logger.error("Ingestion run %s failed", run_id)
        else:
            metrics = {"market": market, "steps": steps, "output": tail}
            tracker.finish(status="completed", metrics=metrics, completed_at=_now())
            logger.info("Ingestion run %s completed (%s steps)", run_id, len(steps))
    except Exception as exc:
        logger.exception("Ingestion run %s crashed", run_id)
        try:
            update_job_status(conn, run_id, "failed", error=str(exc), completed_at=_now())
        except Exception:
            pass
        raise
    finally:
        conn.close()


def _run_steps(conn, run_id: int, market: str, steps: list[str], payload: dict,
               cli: str, cli_dir: str, output: list[str],
               progress_ceiling: int = 100, tracker: StageTracker | None = None) -> bool:
    """Run the requested ingestion steps as subprocesses in pipeline order.

    Appends each step's output to ``output`` and advances the run's progress up to
    ``progress_ceiling``. When a ``tracker`` is supplied each step is also recorded as a
    stage (running -> completed/failed) and the subprocess reports its own per-stage progress
    via ``--stage-key``. Returns ``True`` if any step failed (and the pipeline stopped).
    """
    missing = bool(payload.get("missingOnly"))
    failed = False
    n = len(steps)
    for i, step in enumerate(steps):
        header = f"=== {step} ({market}){' [missing-only]' if missing else ''} ==="
        output.append(header)
        band_start = int(i * progress_ceiling / n)
        band_end = int((i + 1) * progress_ceiling / n)
        if tracker is not None:
            tracker.start(step)
        args = _build_args(cli, step, market, payload,
                           run_id=run_id, progress_start=band_start, progress_end=band_end,
                           stage_key=step)
        try:
            proc = subprocess.run(
                args,
                cwd=cli_dir,
                env=os.environ.copy(),
                capture_output=True,
                text=True,
            )
            if proc.stdout:
                output.append(proc.stdout)
            if proc.stderr:
                output.append(proc.stderr)
            exit_code = proc.returncode
        except Exception as exc:  # noqa: BLE001 - record launch failure, stop pipeline
            output.append(f"[launch error] {exc}")
            exit_code = -1

        # Progress advances one slot per completed step, scaled to the ceiling.
        update_job_status(conn, run_id, "running",
                          progress=int((i + 1) * progress_ceiling / len(steps)))

        if exit_code != 0:
            failed = True
            if tracker is not None:
                tracker.fail(step, detail=f"exited {exit_code}")
            output.append(f"[step '{step}' exited {exit_code}]")
            break
        if tracker is not None:
            tracker.complete(step)
    return failed


def run_stock_refresh_job(payload: dict) -> None:
    """Re-ingest all pipeline steps for a single symbol.

    Backs the Stock Lookup refresh action: runs ``ingest bars`` ->
    ``ingest technical`` -> ``ingest fundamentals`` scoped to one symbol so lookup data
    reflects the latest ingestion outputs.
    """
    market = str(payload["market"]).lower()
    run_id = int(payload["runId"])
    syms = payload.get("symbols")
    if syms and isinstance(syms, (list, tuple)):
        symbol = str(syms[0]).upper()
    else:
        symbol = str(payload.get("symbol", "")).upper()
    if not symbol:
        raise ValueError("stock_refresh requires a symbol")

    steps = _ordered_steps(payload.get("steps"))
    # Ensure the single symbol is passed to every ingestion step.
    payload = {**payload, "symbols": [symbol]}

    cli = _resolve_cli()
    cli_dir = os.path.dirname(cli)
    output: list[str] = []

    conn = get_connection()
    try:
        update_job_status(conn, run_id, "running", progress=0, started_at=_now())
        logger.info("Stock refresh run %s: market=%s symbol=%s steps=%s",
                    run_id, market, symbol, steps)

        tracker = StageTracker(conn, run_id, steps_to_specs(steps), write_progress=False)
        tracker.publish()

        # Ingest the symbol's data.
        failed = _run_steps(conn, run_id, market, steps, payload, cli, cli_dir, output,
                            progress_ceiling=100, tracker=tracker)

        full = "\n".join(output)
        tail = full[-_OUTPUT_TAIL:] if len(full) > _OUTPUT_TAIL else full
        if failed:
            update_job_status(conn, run_id, "failed", error=tail,
                              stages=tracker.snapshot(), completed_at=_now())
            logger.error("Stock refresh run %s failed during ingestion", run_id)
            return

        metrics = {"market": market, "symbol": symbol, "steps": steps,
                   "output": tail}
        tracker.finish(status="completed", metrics=metrics, completed_at=_now())
        logger.info("Stock refresh run %s completed (symbol=%s)", run_id, symbol)
    except Exception as exc:
        logger.exception("Stock refresh run %s crashed", run_id)
        try:
            update_job_status(conn, run_id, "failed", error=str(exc), completed_at=_now())
        except Exception:
            pass
        raise
    finally:
        conn.close()


def run_fundamentals_job(payload: dict) -> None:
    """Fundamentals refresh for stage2 plus India's indices, or explicit symbols.

    Resolves the same stage2 symbol set the pre-close scan uses, then runs only the
    ``fundamentals`` ingestion step for those symbols (analyst snapshots, EPS forecasts,
    earnings fundamentals, market cap). Bars and the technical snapshot are intentionally
    left to the pre-close scan; this job just keeps fundamentals current overnight.
    Normal India stage2 runs include verified index members, even with no stage2 stocks.

    When the payload carries an explicit ``symbols`` list — the per-stock "Recalculate
    fundamentals" action in the stock popup — universe resolution is skipped entirely and
    only those symbols are refreshed, with ``force`` set so the earnings-window filter
    can't short-circuit an explicitly requested refresh.
    """
    market = str(payload["market"]).lower()
    run_id = int(payload["runId"])
    universe = (payload.get("universe") or "stage2").lower()
    requested = payload.get("symbols")
    explicit_symbols = (
        [str(s).strip().upper() for s in requested if str(s).strip()]
        if isinstance(requested, (list, tuple)) else []
    )
    include_index_members = market == "india" and universe == "stage2" and not explicit_symbols

    cli = _resolve_cli()
    cli_dir = os.path.dirname(cli)
    output: list[str] = []

    conn = get_connection()
    try:
        update_job_status(conn, run_id, "running", progress=0, started_at=_now())

        tracker = StageTracker(
            conn, run_id,
            [("resolve", "Resolve universe", 10), ("fundamentals", "Fundamentals", 90)],
            write_progress=False,
        )
        tracker.publish()

        tracker.start("resolve")
        if explicit_symbols:
            symbols = explicit_symbols
            logger.info("Fundamentals run %s: market=%s explicit symbols=%s",
                        run_id, market, ",".join(symbols))
            tracker.complete("resolve", detail=f"{len(symbols)} requested symbol(s)")
        else:
            from scanners.runner import load_universe
            meta_rows = load_universe(conn, market, universe)
            symbols = [m["symbol"] for m in meta_rows]
            logger.info("Fundamentals run %s: market=%s universe=%s symbols=%s",
                        run_id, market, universe, len(symbols))
            tracker.complete("resolve", detail=f"{len(symbols)} symbols")

        if not symbols and not include_index_members:
            metrics = {"market": market, "universe": universe, "symbols": 0,
                       "output": "no symbols in universe"}
            tracker.skip("fundamentals", detail="no symbols in universe")
            update_job_status(conn, run_id, "completed", progress=100,
                              metrics=metrics, stages=tracker.snapshot(), completed_at=_now())
            return

        if explicit_symbols:
            # An explicitly requested recalculate must always refetch.
            step_payload = {**payload, "symbols": symbols, "force": True}
        elif universe == "stage2":
            step_payload = {**payload, "symbols": symbols, "includeIndexMembers": include_index_members}
        else:
            # Full-market refresh ("all"): let the CLI iterate the whole market and bypass
            # the earnings-window filter via --force. Passing thousands of --symbols would
            # exceed the OS command-line length limit, so we don't scope by symbol here.
            step_payload = {**payload, "force": True}
            step_payload.pop("symbols", None)

        failed = _run_steps(conn, run_id, market, ["fundamentals"], step_payload,
                            cli, cli_dir, output, tracker=tracker)

        full = "\n".join(output)
        tail = full[-_OUTPUT_TAIL:] if len(full) > _OUTPUT_TAIL else full
        if failed:
            update_job_status(conn, run_id, "failed", error=tail,
                              stages=tracker.snapshot(), completed_at=_now())
            logger.error("Fundamentals run %s failed", run_id)
        else:
            metrics = {"market": market, "universe": universe, "symbols": len(symbols),
                       "steps": ["fundamentals"], "output": tail}
            tracker.finish(status="completed", metrics=metrics, completed_at=_now())
            logger.info("Fundamentals run %s completed (%s symbols)", run_id, len(symbols))
    except Exception as exc:
        logger.exception("Fundamentals run %s crashed", run_id)
        try:
            update_job_status(conn, run_id, "failed", error=str(exc), completed_at=_now())
        except Exception:
            pass
        raise
    finally:
        conn.close()
