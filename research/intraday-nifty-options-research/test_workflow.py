"""Synthetic checks only. No market files, broker, credentials or model calls."""
import json
import unittest
from decimal import Decimal as D
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

from astra import FIRST_RETURN_AGENT, FIXED_AGENT, MODEL, Reviewer, parse
from strategy import Frame, Signal, TargetRule, first_return, frames, pullback, replay, settle, signals, snapshot


def bar(o=1000, h=1001, l=999, c=1000):
    return tuple(map(D, (o, h, l, c)))


class WorkflowTests(unittest.TestCase):
    def test_first_contact_consumes_the_level_even_after_a_veto(self):
        blocks = [bar(), bar(1010, 1014, 1006, '1012.5'), bar(1020, 1021, 1006, 1020),
                  bar(1020, 1021, 1008, 1020), bar(1035, 1041, 1033, 1040), bar(1040, 1041, 1020, 1040)]
        bars = [b for b in blocks for _ in range(5)] + [bar()] * 345
        five = frames(bars, (D(1000),) * 3)
        with patch("strategy.chart_patterns", return_value=[]):
            hits = list(signals(bars[:30], five))
            self.assertEqual([(s.minute, s.setup) for s in hits], [(15, "EMA9"), (30, "EMA9")])
            self.assertGreater(len(list(signals(bars[:30], five, first_returns=False))), len(hits))
            reviews = []

            def veto(info):
                reviews.append(info["asof_ist"])
                return False

            self.assertEqual(replay(bars, five, veto), [])
            self.assertEqual(reviews[:2], ["09:30", "09:45"])
        bars[10:15] = [bar(1020, 1021, 1002, 1020)] * 5
        five = frames(bars[:20], (D(1000),) * 3)
        self.assertEqual(first_return(five[:3], 1), ("ema", "EMA21"))
        self.assertIsNone(first_return(five, 1))

    def test_average_recross_needs_a_strong_directional_close(self):
        bars = [bar()] * 5 + [bar(1000, 1100, 999, 1001)] * 5
        for opening, expected in [(1011, ("mean", "Session average bounce (reclaim)")), (1029, None)]:
            five = frames(bars + [bar(opening, 1032, 1011, 1030)] * 5, (D(1000),) * 3)
            self.assertEqual(first_return(five, 1), expected)

    def test_near_ema_on_both_sides_keeps_the_close_and_proxy_rules(self):
        for d in (1, -1):
            def oriented(level):
                return D(1000) + d * (D(level) - 1000)

            def frame(low, close=1015):
                high, low = sorted((oriented(1020), oriented(low)), reverse=True)
                return Frame(bar(oriented(1012), high, low, oriented(close)), oriented(1004),
                             tuple(map(oriented, [1005, 1000, 995])))

            previous = frame(1010)
            self.assertEqual(pullback(previous, frame(1008), d), "EMA9 (near 3.00 pts)")
            self.assertEqual(pullback(previous, frame("1008.01"), d), "")
            self.assertEqual(pullback(previous, frame(1008), d, D(0)), "")
            self.assertEqual(pullback(previous, frame(1003), d), "EMA9+EMA21 (near 3.00 pts)+VWAP")
            self.assertEqual(pullback(previous, frame(1006), d), "EMA9 (near 1.00 pts)")
            self.assertEqual(pullback(previous, frame(1005, 1005), d), "")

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

    def test_fifty_point_target_is_independent_of_stop_distance_and_legacy_targets(self):
        for d in (1, -1):
            signal = Signal(15, "breakout", "test", d, D(1000 - 5*d), D(1000 - 25*d))
            bars = [bar()] * 375
            for i, points in enumerate((50, 60), 15):
                price = 1000 + d * points
                bars[i] = bar(price, price, price, price)
            trade = settle(signal, D(1000), bars, D(0))
            self.assertEqual((trade.stop, trade.target, trade.points, trade.exit_ist),
                             (signal.stop, 1000 + 50*d, 50, "09:31"))
            self.assertEqual(settle(signal, D(1000), bars, D(0), target_rule=TargetRule.TWO_R_WITH_FLOOR).points, 60)
            bars[15] = bar(1000, 1025, 975, 1000)
            self.assertEqual(settle(signal, D(1000), bars, D(0)).points, -25)
            wide = Signal(15, "ema", "EMA9", d, D(1000 - 38*d), D(1000 - 40*d))
            trade = settle(wide, D(1000), bars, D(0))
            self.assertEqual((trade.stop, trade.target), (wide.stop, 1000 + 50*d))
            self.assertEqual(settle(wide, D(1000), bars, D(0), target_rule=TargetRule.TWO_R).target, 1000 + 80*d)

    def test_target_needs_a_close_but_daily_profit_does_not(self):
        signal = Signal(15, "ema", "EMA9", 1, D(992), D(990))
        bars = [bar()] * 375
        bars[15] = bar(1000, 1061, 998, 1060)
        bars[19] = bar(1000, 1065, 999, 1064)
        a = settle(signal, D(1000), bars, D(0))
        b = settle(signal, D(1000), bars, D(80))
        self.assertEqual((a.reason, a.exit_ist, a.points), ("target", "09:35", 64))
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
        self.assertEqual((info["fixed_target_points"], info["target_reference"]), (50, 25050))
        self.assertNotIn("target_2r_reference", info)
        self.assertEqual((info["pullback_displacement_points"], info["ema_tolerance_points"]), (10, 3))
        reply = json.dumps(dict(policy="NSE-R5", side="CALL", decision="REJECT", confidence=70,
                                market_condition="RANGING", entry_quality="WEAK", stop_quality="TIGHT",
                                reason="No directional follow-through."))
        with self.assertRaises(ValueError):
            parse(reply, "PUT", "NSE-R5")
        with self.assertRaises(ValueError):
            parse(reply, "CALL", "NSE-R4")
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
            self.assertEqual(send.call_args.args[-1], FIRST_RETURN_AGENT)
            legacy = snapshot(Signal(15, "ema", "EMA9", 1, D(992), D(990)),
                              past, frames(past, (D(1000),) * 3), [], target_rule=TargetRule.FIXED_50)
            with self.assertRaisesRegex(ValueError, "Changed input"):
                Reviewer(cache).review(day, legacy)
            send.return_value = (reply.replace("NSE-R5", "NSE-R4"), 1.0, bill)
            self.assertEqual(Reviewer(cache, 2).review("2026-11-03", legacy)["decision"], "REJECT")
            self.assertEqual(send.call_args.args[-1], FIXED_AGENT)


if __name__ == "__main__":
    unittest.main()
