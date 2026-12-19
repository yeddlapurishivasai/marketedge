"""Focused history provenance and scoped CLI regressions."""
import unittest
from datetime import date, datetime, timezone
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

import pandas as pd
from lxml import html

import cli
import db
import screener
from quarterly import Quarter, statement_quarters


def quarterly_page(labels, rows, heading="Quarterly Results"):
    headers = "".join(f"<th>{label}</th>" for label in labels)
    body = "".join("<tr><td>" + label + "</td>" +
                   "".join(f"<td>{value}</td>" for value in values) + "</tr>"
                   for label, values in rows.items())
    return html.fromstring(
        f'<section id="quarters"><h2>{heading}</h2><table><thead><tr><th></th>{headers}'
        f"</tr></thead><tbody>{body}</tbody></table></section>"
    )


class QuarterlyHistoryTests(unittest.TestCase):
    def test_retains_every_dated_quarter_from_one_table_without_changing_latest_snapshot(self):
        labels = ["Mar 2023", "Jun 2023", "Sep 2023", "Dec 2023",
                  "Mar 2024", "Jun 2024", "Sep 2024", "Dec 2024", "TTM"]
        rows = {"Sales +": ["1,234.5"] * 9, "Operating Profit": [100] * 9,
                "Net Profit": [50] * 9, "EPS in Rs": [2] * 9}
        result = screener._parse_quarters(quarterly_page(labels, rows), "TEST", True)
        self.assertEqual(len(result.quarters), 8)
        self.assertEqual(result.latest_quarter_end, date(2024, 12, 31))
        self.assertEqual(result.revenue, 1234.5 * 10_000_000)
        self.assertEqual(result.revenue_yoy_q, result.revenue)
        self.assertEqual(len(result.eps_quarters), 4)
        self.assertTrue(all(q.reporting_basis == "consolidated" and q.reported_at is None
                            and q.eps == 2 and q.revenue == result.revenue for q in result.quarters))
        self.assertEqual(len({q.captured_at for q in result.quarters}), 1)

    def test_excludes_annual_half_year_ttm_future_and_blank_columns(self):
        labels = ["Mar 2024", "Annual Mar 2024", "Sep 2024 Half Year", "TTM",
                  "Dec 2024", "Mar 2025", "Dec 2099"]
        rows = {"Sales": [100, 999, 999, 999, "", "", 999],
                "EPS in Rs": [2, 99, 99, 99, "", 3, 99]}
        result = screener._parse_quarters(quarterly_page(labels, rows), "TEST", False)
        self.assertEqual([q.quarter_end for q in result.quarters], [date(2024, 3, 31)])
        self.assertEqual(result.latest_quarter_end, date(2024, 3, 31))
        self.assertEqual(result.quarters[0].reporting_basis, "standalone")
        # A future provider column is never a reported historical quarter.
        self.assertIsNone(screener._quarter_end("FY Mar 2024"))
        half = quarterly_page(["Mar 2024", "Sep 2024"], {"Sales": [2, 3]}, "Half Yearly Results")
        self.assertIsNone(screener._parse_quarters(half, "TEST", False))

    def test_non_contiguous_dates_do_not_manufacture_year_ago_history(self):
        doc = quarterly_page(["Mar 2023", "Sep 2023", "Dec 2024"],
                             {"Sales": [10, 20, 40], "Net Profit": [1, 2, 4]})
        result = screener._parse_quarters(doc, "TEST", True)
        self.assertIsNone(result.revenue_yoy_q)
        self.assertEqual([q.quarter_end for q in result.quarters],
                         [date(2023, 3, 31), date(2023, 9, 30), date(2024, 12, 31)])

    def test_redirected_standalone_page_is_not_mislabeled_consolidated(self):
        doc = html.tostring(quarterly_page(["Mar 2024"], {"Sales": [10], "EPS in Rs": [2]}))
        response = SimpleNamespace(content=doc, url="https://www.screener.in/company/TEST/")
        with patch("screener._get", return_value=response):
            result = screener.fetch_quarterly("TEST")
        self.assertFalse(result.consolidated)
        self.assertEqual(result.quarters[0].reporting_basis, "standalone")
        self.assertEqual(result.quarters[0].source_url, response.url)

    def test_yahoo_requires_known_quarterly_reporting_basis_and_inr(self):
        stmt = pd.DataFrame({pd.Timestamp("2024-12-31"): [100, 2]},
                            index=["Total Revenue", "Diluted EPS"])
        self.assertEqual(statement_quarters(stmt, "TEST"), [])
        stmt.attrs.update(reporting_basis="consolidated", currency="INR", period_type="annual")
        self.assertEqual(statement_quarters(stmt, "TEST"), [])
        stmt.attrs["period_type"] = "quarterly"
        result = statement_quarters(stmt, "TEST")
        self.assertEqual(len(result), 1)
        self.assertEqual((result[0].revenue, result[0].eps), (100, 2))
        self.assertIsNone(result[0].reported_at)
        stmt.attrs["currency"] = "USD"
        self.assertEqual(statement_quarters(stmt, "TEST"), [])

    def test_latest_cache_does_not_prevent_history_bootstrap(self):
        current = ("screener", datetime.now(timezone.utc), None)
        with patch("cli.db.has_quarterly_history", return_value=False), patch(
            "cli.db.get_reported_source_state", return_value=current
        ):
            self.assertTrue(cli._screener_refresh_due(MagicMock(), "india", "TEST"))
        with patch("cli.db.has_quarterly_history", return_value=True), patch(
            "cli.db.get_reported_source_state", return_value=current
        ):
            self.assertFalse(cli._screener_refresh_due(MagicMock(), "india", "TEST"))

    def test_single_fetch_writes_history_and_legacy_snapshot_without_event_eps_leakage(self):
        result = screener._parse_quarters(
            quarterly_page(["Dec 2023", "Sep 2024", "Dec 2024"],
                           {"Sales": [10, 20, 30], "Operating Profit": [1, 2, 3],
                            "Net Profit": [1, 2, 3], "EPS in Rs": [1, 2, 3]}), "TEST", True)
        ticker = SimpleNamespace(
            info={}, calendar={},
            get_earnings_dates=lambda **_: pd.DataFrame(
                {"Reported EPS": [999], "EPS Estimate": [888]},
                index=pd.DatetimeIndex(["2025-01-20"])))
        with patch("cli.screener.is_enabled", return_value=True), patch(
            "cli._screener_refresh_due", return_value=True
        ), patch("cli.screener.fetch_quarterly", return_value=result) as fetch, patch(
            "cli.db.upsert_quarterly_fundamentals"
        ) as history, patch("cli.db.upsert_earnings_fundamentals") as snapshot:
            self.assertTrue(cli._try_earnings_fundamentals(
                MagicMock(), "india", "TEST", ticker, date(2025, 2, 1)))
        fetch.assert_called_once_with("TEST")
        self.assertEqual(history.call_args.args[2], result.quarters)
        self.assertEqual(history.call_args.args[2][-1].eps, 3)
        latest = snapshot.call_args.args[2]
        self.assertEqual(latest["revenue"], 30 * screener.CRORE)
        self.assertEqual(latest["last_reported_eps"], 999)
        self.assertEqual(latest["last_earnings_date"], date(2025, 1, 20))

    def test_force_bypasses_latest_cache_and_history_failure_does_not_drop_legacy_snapshot(self):
        result = screener._parse_quarters(
            quarterly_page(["Dec 2024"], {"Sales": [10], "EPS in Rs": [2]}), "TEST", True)
        ticker = SimpleNamespace(info={}, calendar={}, get_earnings_dates=lambda **_: None,
                                 quarterly_income_stmt=None)
        conn = MagicMock()
        with patch("cli.screener.is_enabled", return_value=True), patch(
            "cli._screener_refresh_due", return_value=False
        ) as cache, patch("cli.screener.fetch_quarterly", return_value=result), patch(
            "cli._earnings_history_quarters", return_value=[]
        ), patch("cli.db.upsert_quarterly_fundamentals", side_effect=RuntimeError("missing table")), patch(
            "cli.db.upsert_earnings_fundamentals"
        ) as latest, self.assertLogs("ingestion", level="ERROR"):
            self.assertTrue(cli._try_earnings_fundamentals(
                conn, "india", "TEST", ticker, date(2025, 2, 1), force_reported=True))
        cache.assert_not_called()
        conn.rollback.assert_called_once()
        latest.assert_called_once()

    def test_history_write_rolls_back_failure_and_rejects_empty_financial_row(self):
        row = Quarter(date(2024, 12, 31), "consolidated", revenue=100,
                      source_url="https://www.screener.in/company/TEST/consolidated/")
        conn = MagicMock()
        conn.cursor.return_value.execute.return_value.fetchone.return_value = (1,)
        conn.cursor.return_value.executemany.side_effect = RuntimeError("write failure")
        with self.assertRaises(RuntimeError):
            db.upsert_quarterly_fundamentals(conn, "TEST", [row])
        conn.rollback.assert_called_once()
        conn.commit.assert_not_called()
        self.assertFalse(Quarter(date(2024, 12, 31), "consolidated", eps=2,
                                 source_url=row.source_url).valid())


class FundamentalsScopeTests(unittest.TestCase):
    def args(self, **overrides):
        values = dict(market="india", limit=None, test_sample=False, sectors=None,
                      symbols=None, force=False, missing=True, earnings_window_days=3)
        values.update(overrides)
        return SimpleNamespace(**values)

    def test_limit_and_symbols_are_forwarded_unchanged_to_catalogue_selection(self):
        selected = [{"symbol": "RELIANCE"}]
        with patch("cli.db.get_universe", return_value=selected) as select:
            self.assertEqual(cli._resolve_universe(
                MagicMock(), self.args(limit=1, symbols="reliance,tcs")), selected)
        self.assertEqual(select.call_args.kwargs["limit"], 1)
        self.assertEqual(select.call_args.kwargs["symbols"], ["RELIANCE", "TCS"])

    def test_missing_history_bypasses_earnings_window_but_respects_selected_universe(self):
        universe = [{"symbol": "NEW"}, {"symbol": "CACHED"}]
        with patch("cli.db.get_due_earnings_tickers", return_value=set()), patch(
            "cli.db.get_quarterly_history_symbols", return_value={"CACHED"}
        ):
            self.assertEqual(cli._apply_earnings_window_filter(
                MagicMock(), self.args(), universe), [universe[0]])

    def test_explicit_history_backfill_bypasses_cache_filters_without_widening_scope(self):
        args = cli.build_parser().parse_args([
            "ingest", "fundamentals", "--market", "india", "--symbols", "TEST",
            "--backfill-history", "--missing", "--earnings-window-days", "3"])
        selected = [{"symbol": "TEST"}]
        with patch("cli._resolve_universe", return_value=selected), patch(
            "cli._apply_missing_filter"
        ) as missing, patch("cli._apply_earnings_window_filter") as window:
            self.assertEqual(cli._fundamentals_universe(MagicMock(), args), selected)
        missing.assert_not_called()
        window.assert_not_called()

    def test_missing_additive_schema_fails_visibly_before_network_fetch(self):
        conn = MagicMock()
        with patch("cli.db.get_connection", return_value=conn), patch(
            "cli.db.require_quarterly_schema", side_effect=RuntimeError("missing table")
        ), patch("cli.fetch.fetch_market_caps") as refresh, self.assertLogs("ingestion", level="ERROR"):
            self.assertEqual(cli.cmd_ingest_fundamentals(self.args()), 1)
        refresh.assert_not_called()
        conn.close.assert_called_once()

    def test_selected_india_universe_is_seeded_before_requests_without_seeding_us(self):
        selected = [{"symbol": "NEWINDEX", "is_fno": True}]
        for market in ("india", "us"):
            conn = MagicMock()
            events = []
            with self.subTest(market=market), patch(
                "cli.db.get_connection", return_value=conn
            ), patch("cli.db.require_quarterly_schema"), patch("cli._fundamentals_universe", return_value=selected), patch(
                "cli.db.seed_tickers", side_effect=lambda *args: events.append(("seed", args))
            ) as seed, patch(
                "cli.fetch.fetch_market_caps",
                side_effect=lambda *_: events.append(("request", ())) or {}
            ), patch("cli._process_symbol_fundamentals", return_value={}) as process, patch(
                "cli.Config.FUNDAMENTALS_THREADS", 1
            ), patch("cli._progress_reporter"):
                self.assertEqual(cli.cmd_ingest_fundamentals(self.args(market=market)), 0)
            process.assert_called_once()
            if market == "india":
                seed.assert_called_once_with(conn, "india", selected)
                self.assertEqual([event[0] for event in events], ["seed", "request"])
            else:
                seed.assert_not_called()
                self.assertEqual([event[0] for event in events], ["request"])

if __name__ == "__main__":
    unittest.main()
