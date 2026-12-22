"""Standalone NIFTY paper replay. Only --mode astra with an explicit budget can run inference."""
import argparse
import csv
import sys
from dataclasses import asdict, fields
from datetime import date, datetime, time, timedelta, timezone
from decimal import Decimal as D
from itertools import groupby
from pathlib import Path

from astra import Reviewer, prompt, require
from strategy import EMA_BUFFER, TargetRule, Trade, frames, replay, seed_emas

IST = timezone(timedelta(hours=5, minutes=30))
OPEN = time(9, 15)
CSV_FIELDS = ("open", "high", "low", "close")
ROOT = next((p for p in Path(__file__).resolve().parents if (p / ".git").exists()),
            Path(__file__).resolve().parent)


def candles(path, end):
    previous = None
    with path.open(encoding="utf-8-sig", newline="") as f:
        rows = csv.DictReader(f)
        require({"start_ist", *CSV_FIELDS} <= set(rows.fieldnames or []), "Missing timestamp or OHLC columns")
        for row in rows:
            at = datetime.fromisoformat(row["start_ist"])
            require(at.utcoffset() == IST.utcoffset(None) and not at.second and not at.microsecond,
                    f"Expected minute start with +05:30 offset: {at}")
            require(previous is None or at > previous, f"Duplicate or unordered timestamp: {at}")
            previous = at
            if at.date() > end or not OPEN <= at.time() < time(15, 30):
                continue
            bar = tuple(D(row[k]) for k in CSV_FIELDS)
            o, h, l, c = bar
            require(all(v.is_finite() for v in bar) and 0 < l <= min(o,c) <= max(o,c) <= h,
                    f"Invalid OHLC at {at}")
            yield at, bar


def sessions(path, start, end):
    """Use preceding regular sessions only for EMA warm-up, never for the session proxy."""
    warm = []
    result = {}
    seed = None
    for day, group in groupby(candles(path, end), key=lambda item: item[0].date()):
        items = list(group)
        if len(items) != 375:
            print(f"Excluded {day}: {len(items)}/375 regular minutes", file=sys.stderr)
            continue
        opened = datetime.combine(day, OPEN, IST)
        require(all(at == opened + timedelta(minutes=i) for i, (at, _) in enumerate(items)),
                f"Missing minute in {day}")
        bars = [bar for _, bar in items]
        if day < start:
            warm.extend(b[3] for b in bars[4::5])
            continue
        if seed is None:
            seed = seed_emas(warm)
        five = frames(bars, seed)
        result[day.isoformat()] = bars, five
        seed = five[-1].emas
    require(result, "No complete sessions in the requested interval")
    return result


def summary(name, days, rows):
    equity = peak = drawdown = D(0)
    wins = losses = 0
    for row in rows:
        points = row["points"]
        wins += points > 0
        losses += points < 0
        equity += points
        peak = max(peak, equity)
        drawdown = max(drawdown, peak-equity)
    return dict(portfolio=name, sessions=len(days), trades=len(rows), wins=wins, losses=losses,
                win_pct=round(100*wins/len(rows), 2) if rows else None,
                points=round(equity, 2), max_dd=round(drawdown, 2),
                positive_days=sum(d[name+"_points"] > 0 for d in days),
                worst_day=round(min(d[name+"_points"] for d in days), 2),
                ambiguous_bars=sum(t["ambiguous"] for t in rows))


def compare(data, reviewer=None, *, ema_buffer=EMA_BUFFER, target_rule=TargetRule.FIRST_RETURN_50):
    daily, decisions, ledger, totals = [], [], [], []
    for name in (("mechanical", "astra") if reviewer else ("mechanical",)):
        rows = []
        for i, (day, (bars, five)) in enumerate(data.items()):
            if name == "mechanical":
                daily.append(dict(day=day))

            def accept(info):
                if name == "mechanical":
                    prompt(info)
                    return True
                result = reviewer.review(day, info)
                decisions.append(dict(day=day, time=info["asof_ist"], source=info["source"],
                                      setup=info["setup"], prior_points=info["closed_points"], **result))
                return result["decision"] == "APPROVE"

            trades = replay(bars, five, accept, ema_buffer=ema_buffer, target_rule=target_rule)
            daily[i][name+"_trades"] = len(trades)
            daily[i][name+"_points"] = sum((t.points for t in trades), D(0))
            rows.extend(dict(portfolio=name, day=day, trade=j, **asdict(t))
                        for j, t in enumerate(trades, 1))
        totals.append(summary(name, daily, rows))
        ledger.extend(rows)
    return totals, daily, ledger, decisions


def write(path, rows, columns):
    with path.open("x", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=columns)
        writer.writeheader()
        writer.writerows(rows)


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--candles", type=Path, required=True)
    cli.add_argument("--start", type=date.fromisoformat, required=True)
    cli.add_argument("--end", type=date.fromisoformat, required=True)
    cli.add_argument("--mode", choices=("baseline", "audit", "astra"), default="baseline")
    cli.add_argument("--exact-ema", action="store_true", help="Require literal EMA touches for the original research archives")
    targets = cli.add_mutually_exclusive_group()
    targets.add_argument("--legacy-2r", action="store_const", dest="target_rule", const=TargetRule.TWO_R,
                         help="Use the original NSE-R1 2R target")
    targets.add_argument("--legacy-floor", action="store_const", dest="target_rule", const=TargetRule.TWO_R_WITH_FLOOR,
                         help="Use the NSE-R2 2R target with a 60-point minimum")
    targets.add_argument("--legacy-fixed", action="store_const", dest="target_rule", const=TargetRule.FIXED_50,
                         help="Use NSE-R4 repeated touches and the fixed 50-point target")
    cli.set_defaults(target_rule=TargetRule.FIRST_RETURN_50)
    cli.add_argument("--cache", type=Path, help="External per-run receipt folder for audit or astra")
    cli.add_argument("--max-calls", type=int, help="Required cumulative cap for astra (1-100)")
    cli.add_argument("--output", type=Path, help="New external directory for optional CSV reports")
    args = cli.parse_args()
    require(args.start <= args.end, "Start is after end")
    require((args.mode == "baseline") == (args.cache is None), "Only audit and astra require --cache")
    require((args.mode == "astra") == (args.max_calls is not None), "Only astra requires --max-calls")
    if args.mode == "astra":
        require(1 <= args.max_calls <= 100, "Choose a call budget between 1 and 100")
    for path in (args.cache, args.output):
        if path:
            require(not path.resolve().is_relative_to(ROOT), "Keep reports and model cache outside this repository")
    if args.output:
        require(not args.output.exists(), "Use a new report directory; previous reports are never overwritten")
    if args.cache and args.output:
        require(not args.cache.resolve().is_relative_to(args.output.resolve()), "Use separate cache and output paths")
    data = sessions(args.candles, args.start, args.end)
    reviewer = Reviewer(args.cache, args.max_calls or 0) if args.cache else None
    totals, daily, ledger, decisions = compare(data, reviewer, ema_buffer=D(0) if args.exact_ema else EMA_BUFFER,
                                             target_rule=args.target_rule)
    for row in totals:
        print(row)
    if reviewer:
        tokens = sum(r["input_tokens"] + r["output_tokens"] for r in decisions)
        usd = D(sum(r["nano_aiu"] for r in decisions)) / D(10**11)
        print(f"{len(decisions)} reviews, {tokens} tokens, ${usd} metered including cached decisions")
    if args.output:
        args.output.mkdir(parents=True)
        write(args.output / "summary.csv", totals, totals[0].keys())
        write(args.output / "daily.csv", daily, daily[0].keys())
        write(args.output / "trades.csv", ledger, ["portfolio", "day", "trade", *(f.name for f in fields(Trade))])
        if decisions:
            write(args.output / "decisions.csv", decisions, decisions[0].keys())


if __name__ == "__main__":
    main()
