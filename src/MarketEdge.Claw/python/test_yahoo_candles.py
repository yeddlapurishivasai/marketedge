import json
import sys
import types
import unittest
from datetime import datetime, timezone
from unittest.mock import Mock, patch

import yahoo_candles as helper


class FixtureFrame:
    columns = types.SimpleNamespace(nlevels=1, is_unique=True)
    index = types.SimpleNamespace(tz=timezone.utc)

    def __init__(self, rows):
        self.rows = rows
        self.empty = not rows

    def __len__(self):
        return len(self.rows)

    def __getitem__(self, fields):
        assert tuple(fields) == helper.FIELDS
        return self

    def itertuples(self, *, name):
        assert name is None
        for seconds, *prices in self.rows:
            yield (datetime.fromtimestamp(seconds, tz=timezone.utc), *prices)


class YahooHelperTests(unittest.TestCase):
    def setUp(self):
        now = 1_795_530_600
        self.request = dict(version=1, market="india", symbol="M&M.NS",
                            start=now - helper.LOOKBACK, end=now, limit=1)

    def test_strict_request(self):
        self.assertEqual(helper.parse_request(json.dumps(self.request)), self.request)
        for extra in (
            {"symbol": "--help"}, {"symbol": "https://example.com"}, {"symbol": "XYZ.BO"},
            {"symbol": "XYZ.NS OTHER"}, {"start": 0}, {"market": []},
            {"interval": "1m"}, {"limit": 61}, {"limit": True},
        ):
            with self.subTest(extra=extra), self.assertRaises(ValueError):
                helper.parse_request(json.dumps(self.request | extra))

    def test_latest_completed_finite_candle(self):
        end = self.request["end"]
        frame = FixtureFrame([
            (end, 101, 105, 98, 102, 12),  # partial
            (end - 300, 103, 105, 98, float("nan"), 12),
            (end - 600, 101, 105, 98, 104.25, 30),
            (end - 900, 102, 106, 98, 104.5, 40),
        ])
        self.assertEqual(
            helper.normalize(frame, self.request),
            dict(version=1, symbol="M&M.NS", rows=[[end - 600, "101", "105", "98", "104.25", 30]]),
        )
        self.assertEqual(
            helper.normalize(FixtureFrame([(end, 101, 105, 98, 102, 12)]), self.request),
            helper.fail("no_completed_candle"),
        )
        self.assertIsNone(helper.prices(1, 2, 1, 3, 5))
        self.assertIsNone(helper.prices(1, 2, 1, 1, 5.5))

    def test_selects_only_requested_symbol_from_multiindex(self):
        end = self.request["end"]
        frame = FixtureFrame([(end - 300, 103, 105, 98, 104, 7)])
        multi = FixtureFrame(frame.rows)
        multi.columns = types.SimpleNamespace(nlevels=2)
        multi.xs = Mock(return_value=frame)
        self.assertEqual(helper.normalize(multi, self.request)["rows"], [
            [end - 300, "103", "105", "98", "104", 7]
        ])
        multi.xs.assert_called_once_with("M&M.NS", axis=1, level=1)

    def test_pinned_download_options_and_sanitized_errors(self):
        class FakeRateLimit(Exception):
            pass

        yahoo = types.ModuleType("yfinance")
        yahoo.Ticker = Mock()
        yahoo.cache = types.SimpleNamespace()
        exceptions = types.SimpleNamespace(
            YFPricesMissingError=type("Missing", (Exception,), {}),
            YFRateLimitError=FakeRateLimit,
        )
        timeout = types.SimpleNamespace(Timeout=TimeoutError)
        history = yahoo.Ticker.return_value.history
        history.return_value = FixtureFrame([])
        with (
            patch.dict("sys.modules", {
                "yfinance": yahoo,
                "yfinance.exceptions": exceptions,
                "curl_cffi.requests.exceptions": timeout,
            }),
            patch.object(sys, "version_info", (3, 12)),
            patch.object(sys, "prefix", "fake-test-venv"),
            patch.object(helper, "version", return_value=helper.YFINANCE_VERSION),
        ):
            self.assertEqual(helper.download(self.request), helper.fail("no_completed_candle"))
            yahoo.Ticker.assert_called_once_with("M&M.NS")
            history.assert_called_once_with(
                period=None, start=self.request["start"], end=self.request["end"], interval="5m",
                prepost=False, actions=False, auto_adjust=False, back_adjust=False, repair=False,
                keepna=False, rounding=False, timeout=5, raise_errors=True,
            )
            self.assertIsNone(yahoo.cache.get_tz_cache().lookup("arbitrary"))
            history.side_effect = FakeRateLimit("never propagate upstream content")
            self.assertEqual(helper.download(self.request), helper.fail("rate_limited"))
            history.side_effect = TimeoutError("never propagate upstream content")
            self.assertEqual(helper.download(self.request), helper.fail("timeout"))


if __name__ == "__main__":
    unittest.main()
