"""Synthetic checks only. No market files, broker, credentials or model calls."""
import json
import unittest
from decimal import Decimal as D
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

from astra import MODEL, Reviewer, parse
from strategy import Frame, Signal, frames, replay, settle, signals, snapshot


def bar(o=1000, h=1001, l=999, c=1000):
    return tuple(map(D, (o, h, l, c)))


class WorkflowTests(unittest.TestCase):
    def test_double_top_waits_for_bearish_confirmation_without_backdating(self):
        bars = [bar()] * 18
        five = [Frame(bar(), D(1005), (D(1000),) * 3)] * 3
        with patch("strategy.chart_patterns", side_effect=lambda p, d:
                   [("Double top", D(1001), 3)] if len(p) == 15 else []), \
             patch("strategy.candle_patterns", side_effect=lambda p, d:
                   ["Bearish engulfing"] if len(p) == 17 else []):
            self.assertEqual(list(signals(bars[:16], five)), [])
            hit, = signals(bars, five)
            self.assertEqual((hit.side, hit.minute, hit.charts[0].minute), ("PUT", 17, 15))

    def test_touch_before_close_and_adverse_gap_both_directions(self):
        for d in (1, -1):
            signal = Signal(15, "ema", "EMA9", d, D(1000-8*d), D(1000-10*d))
            bars = [bar()] * 375
            bars[15] = bar(1000, 1010, 990, 1000)
            self.assertEqual(settle(signal, D(1000), bars, D(0)).points, -10)
            bars[15] = bar(1000-17*d, 1020, 980, 1000)
            trade = settle(signal, D(1000), bars, D(-45))
            self.assertEqual((trade.execution, trade.reason, trade.daily_points),
                             ("gap_open", "daily_loss", -62))
            bars[15] = bar(1000, 1030, 970, 1000)
            trade = settle(signal, D(1000), bars, D(75))
            self.assertTrue(trade.ambiguous)
            self.assertEqual(trade.reason, "stop")

    def test_2r_needs_a_close_but_daily_profit_does_not(self):
        signal = Signal(15, "ema", "EMA9", 1, D(992), D(990))
        bars = [bar()] * 375
        bars[15] = bar(1000, 1021, 998, 1020)
        bars[19] = bar(1000, 1025, 999, 1024)
        a = settle(signal, D(1000), bars, D(0))
        b = settle(signal, D(1000), bars, D(80))
        self.assertEqual((a.reason, a.exit_ist, a.points), ("target", "09:35", 24))
        self.assertEqual((b.reason, b.exit_ist, b.daily_points), ("daily_profit", "09:31", 100))

    def test_rejections_do_not_use_slots_or_expose_the_next_open(self):
        bars = [bar()] * 375
        bars[15] = bar(1004, 1005, 999, 1000)
        five = frames(bars, (D(1000),) * 3)
        opportunities = [Signal(n, "breakout", "Triple bottom", 1, D(995), D(997))
                         for n in range(15, 23)]
        for n in range(16, 23):
            bars[n] = bar(1000, 1001, 996, 1000)
        seen = []

        def approve(info):
            seen.append(info)
            return len(seen) != 1

        with patch("strategy.signals", return_value=opportunities):
            trades = replay(bars, five, approve)
        self.assertEqual(seen[0]["entry_reference"], 25000)
        self.assertEqual(seen[0]["trailing_1m"], [])
        self.assertEqual(seen[1]["entries_so_far"], 0)
        self.assertEqual((len(seen), len(trades), trades[0].entry_ist), (6, 5, "09:31"))

    def test_offline_cache_fails_closed_and_review_cannot_switch_sides(self):
        past = [bar()] * 15
        info = snapshot(Signal(15, "ema", "EMA9", 1, D(992), D(990)),
                        past, frames(past, (D(1000),) * 3), [])
        reply = json.dumps(dict(policy="NSE-R1", side="CALL", decision="REJECT", confidence=70,
                                market_condition="RANGING", entry_quality="WEAK", stop_quality="TIGHT",
                                reason="No directional follow-through."))
        with self.assertRaises(ValueError):
            parse(reply, "PUT")
        bill = dict(model=MODEL, requests=1, tool_context=0, inputTokens=10, outputTokens=5,
                    input_plus_output=15, nano_aiu=100)
        with TemporaryDirectory() as tmp, patch("astra.invoke", return_value=(reply, 1.0, bill)) as send:
            cache = Path(tmp)
            day = "2026-11-02"
            with self.assertRaisesRegex(ValueError, "Missing offline"):
                Reviewer(cache).review(day, info)
            self.assertEqual(Reviewer(cache, 1).review(day, info)["decision"], "REJECT")
            self.assertEqual(Reviewer(cache).review(day, info)["decision"], "REJECT")
            with self.assertRaisesRegex(ValueError, "Changed input"):
                Reviewer(cache).review(day, dict(info, risk_at_close=99))
            with self.assertRaisesRegex(ValueError, "budget"):
                Reviewer(cache, 1).review("2026-11-03", info)
            send.assert_called_once()


if __name__ == "__main__":
    unittest.main()
