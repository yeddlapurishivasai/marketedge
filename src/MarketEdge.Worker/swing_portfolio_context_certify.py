"""Preview or import an independently verified, post-close Swing evidence manifest."""

import argparse
from contextlib import closing
from datetime import date, datetime, timezone
import json
import os
from pathlib import Path

import pyodbc


_PREVIEW = """
SET NOCOUNT ON;
DECLARE @blocker VARCHAR(80), @digest VARCHAR(64), @summary NVARCHAR(MAX), @payload NVARCHAR(MAX);
EXEC dbo.SwingPortfolioContextCapture ?, ?, ?, ?, ?, ?, ?, ?,
    @blocker OUTPUT, @digest OUTPUT, @summary OUTPUT, @payload OUTPUT, @AdditionalBarTickers = ?;
SELECT @blocker AS Blocker, @summary AS Summary;
"""
_IMPORT = "EXEC dbo.SwingPortfolioContextImport ?, ?, ?, ?, ?, ?, ?, ?, ?, ?;"


def _utc(value: str) -> datetime:
    parsed = datetime.fromisoformat(value)
    if parsed.utcoffset() != timezone.utc.utcoffset(parsed) or parsed.microsecond:
        raise ValueError("manifest timestamps must be UTC, to whole seconds")
    return parsed.replace(tzinfo=None)


def _parameters(manifest: dict) -> tuple:
    market = manifest["market"]
    if market not in ("india", "us"):
        raise ValueError("market must be india or us")
    runs = tuple(manifest[key] for key in ("stage2RunId", "technicalRunId", "fundamentalRunId"))
    if any(type(run) is not int or not 1 <= run <= 2_147_483_647 for run in runs):
        raise ValueError("run IDs must be positive SQL integers")
    return (
        market, date.fromisoformat(manifest["sessionDate"]), _utc(manifest["exchangeCloseUtc"]),
        _utc(manifest["barsFinalizedUtc"]), _utc(manifest["cutoffUtc"]), *runs,
    )


def _result(cursor):
    while cursor.description is None:
        if not cursor.nextset():
            raise ValueError("SQL did not return a certification result")
    row = cursor.fetchone()
    if row is None:
        raise ValueError("SQL returned an empty certification result")
    return row


def run(connection, database: str, manifest: dict, mode: str) -> dict:
    if mode not in ("preview", "verify", "apply"):
        raise ValueError("invalid mode")
    with closing(connection.cursor()) as cursor:
        actual = cursor.execute("SELECT DB_NAME()").fetchone()[0]
        if actual != database:
            raise ValueError(f"database mismatch: expected {database!r}, connected to {actual!r}")

        params = _parameters(manifest)
        if mode == "preview":
            tickers = manifest.get("proof", {}).get("additionalBarTickers", [])
            blocker, summary = _result(cursor.execute(_PREVIEW, (*params, json.dumps(tickers))))
            return {"readyToReconcile": blocker is None, "blocker": blocker,
                    "snapshot": json.loads(summary) if summary else None}

        proof = manifest["proof"]
        if not isinstance(proof, dict):
            raise ValueError("independently verified proof object is required")
        proof_json = json.dumps(proof, separators=(",", ":"), ensure_ascii=False, allow_nan=False)
        imported, digest, summary = _result(cursor.execute(_IMPORT, (*params, proof_json, mode == "apply")))
        if mode == "apply":
            connection.commit()
        return {"imported": bool(imported), "sourceDigest": digest, "snapshot": json.loads(summary)}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("preview", "verify", "apply"), help="only apply writes a certificate")
    parser.add_argument("--database", required=True, help="exact database name; checked before execution")
    parser.add_argument("--manifest", type=Path, required=True)
    args = parser.parse_args(argv)
    connection_string = os.environ.get("SWING_CERTIFICATION_SQL_CONNECTION_STRING")
    if not connection_string:
        parser.error("set SWING_CERTIFICATION_SQL_CONNECTION_STRING explicitly; no default connection is used")

    try:
        if args.manifest.stat().st_size > 32768:
            raise ValueError("manifest exceeds 32 KiB")
        manifest = json.loads(args.manifest.read_text(encoding="utf-8"))
        with closing(pyodbc.connect(connection_string)) as connection:
            result = run(connection, args.database, manifest, args.mode)
        print(json.dumps(result, indent=2))
        return 2 if result.get("readyToReconcile") is False else 0
    except (OSError, KeyError, ValueError, TypeError, pyodbc.Error) as exc:
        parser.exit(2, f"Swing certification failed: {exc}\n")


if __name__ == "__main__":
    raise SystemExit(main())
