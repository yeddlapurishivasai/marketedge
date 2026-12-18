"""Focused history provenance, official membership and scoped CLI regressions."""
import unittest
from datetime import date, datetime, timezone
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

import pandas as pd
from lxml import html

import cli
import db
import index_membership as membership
import screener
from quarterly import Quarter, statement_quarters


def members(count):
    return [{"isin": f"INE{i:09d}", "symbol": f"STOCK{i}", "company_name": f"Company {i}",
             "stock_id": i + 1} for i in range(count)]


def quarterly_page(labels, rows, heading="Quarterly Results"):
    headers = "".join(f"<th>{label}</th>" for label in labels)
    body = "".join("<tr><td>" + label + "</td>" +
                   "".join(f"<td>{value}</td>" for value in values) + "</tr>"
                   for label, values in rows.items())
    return html.fromstring(
        f'<section id="quarters"><h2>{heading}</h2><table><thead><tr><th></th>{headers}'
        f"</tr></thead><tbody>{body}</tbody></table></section>"
    )


def bse_page(rows, next_page=False):
    cells = "".join(
        f'<tr><td>{i}</td><td>{m["company_name"]}</td><td>{m["isin"]}</td><td>100</td></tr>'
        for i, m in enumerate(rows)
    )
    pager = (
        """<tr><td colspan="4"><table><tr><td><span>1</span></td><td>
        <a href="javascript:__doPostBack('ctl00$ContentPlaceHolder1$gvData','Page$2')">2</a>
        </td></tr></table></td></tr>""" if next_page else ""
    )
    content = (
        '<html><form><input type="hidden" name="__VIEWSTATE" value="public-state">'
        '<input type="hidden" name="__EVENTVALIDATION" value="public-validation">'
        '<table><tr><td><table id="ContentPlaceHolder1_gvData">'
        '<tr><th>Scrip Code</th><th>Company</th><th>ISIN No.</th><th>Close Price</th></tr>'
        f"{cells}{pager}</table></td></tr></table></form></html>"
    ).encode()
    response = MagicMock(content=content)
    response.json.side_effect = ValueError()
    return response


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


class OfficialMembershipTests(unittest.TestCase):
    def test_official_nifty_csv_needs_unique_complete_identities_not_weights(self):
        rows = members(50)
        csv = "Company Name,Symbol,ISIN Code\n" + "\n".join(
            f'{m["company_name"]},{m["symbol"]},{m["isin"]}' for m in rows)
        self.assertEqual(membership.parse_nifty(csv)[0]["isin"], rows[0]["isin"])
        with self.assertRaises(ValueError):
            membership.parse_nifty(csv.rsplit("\n", 1)[0])
        rows[-1]["isin"] = rows[0]["isin"]
        with self.assertRaises(ValueError):
            membership.validate("NIFTY50", rows)

    def test_sensex_candidate_rejects_successful_empty_app_shell(self):
        response = MagicMock(content=b"<html><app-root></app-root></html>")
        response.json.side_effect = ValueError()
        with self.assertRaisesRegex(ValueError, "no validated"):
            membership.parse_sensex(response)
        response.json.side_effect = None
        response.json.return_value = {"Table": [
            {"ISIN": m["isin"], "ScripName": m["company_name"]} for m in members(30)]}
        result = membership.parse_sensex(response)
        self.assertEqual(len(result), 30)
        self.assertTrue(all(m["symbol"] is None for m in result))

    def test_primary_nifty_failure_uses_official_archive(self):
        response = SimpleNamespace(
            text="Company Name,Symbol,ISIN Code\n" + "\n".join(
                f'{m["company_name"]},{m["symbol"]},{m["isin"]}' for m in members(50)),
            raise_for_status=lambda: None)
        session = MagicMock()
        session.get.side_effect = [membership.requests.Timeout("timeout"), response]
        result, url = membership.fetch_members(session, "NIFTY50")
        self.assertEqual(len(result), 50)
        self.assertEqual(url, membership.NIFTY_URLS[1])

    def test_beta_bse_fallback_combines_both_public_pages_before_validation(self):
        source = members(30)
        shell = MagicMock(content=b"<html><app-root></app-root></html>")
        shell.json.side_effect = ValueError()
        session = MagicMock()
        session.get.side_effect = [shell, bse_page(source[:25], next_page=True)]
        session.post.return_value = bse_page(source[25:])
        result, url = membership.fetch_members(session, "SENSEX")
        self.assertEqual(len(result), 30)
        self.assertEqual(len({m["isin"] for m in result}), 30)
        self.assertEqual(url, membership.SENSEX_URLS[1])
        self.assertEqual(result[-1]["company_name"], "Company 29")
        posted = session.post.call_args
        self.assertEqual(posted.args, (url,))
        self.assertEqual(posted.kwargs["data"], {
            "__VIEWSTATE": "public-state", "__EVENTVALIDATION": "public-validation",
            "__EVENTTARGET": "ctl00$ContentPlaceHolder1$gvData", "__EVENTARGUMENT": "Page$2",
        })

    def test_beta_bse_repeated_or_partial_second_page_is_not_a_complete_snapshot(self):
        source = members(30)
        for following in (source[:5], source[25:29]):
            with self.subTest(page=following):
                session = MagicMock()
                session.post.return_value = bse_page(following)
                with self.assertRaises(ValueError):
                    membership._fetch_sensex(session, bse_page(source[:25], next_page=True),
                                             membership.SENSEX_URLS[1])

    def test_duplicate_mapped_stock_ids_rejected_but_unmapped_identities_are_allowed(self):
        source = members(30)
        source[1]["stock_id"] = source[0]["stock_id"]
        with self.assertRaisesRegex(ValueError, "duplicate mapped StockIds"):
            membership.validate("SENSEX", source)
        source[0]["stock_id"] = source[1]["stock_id"] = None
        self.assertEqual(len(membership.validate("SENSEX", source)), 30)
        conn = MagicMock()
        source[1]["stock_id"] = source[2]["stock_id"]
        with self.assertRaisesRegex(ValueError, "duplicate mapped StockIds"):
            db.save_index_members(conn, "SENSEX", source, membership.SENSEX_URLS[1],
                                  datetime.now(timezone.utc).replace(tzinfo=None))
        conn.cursor.assert_not_called()

    def test_crosswalk_is_exact_isin_not_fuzzy_company_names(self):
        text = "SYMBOL,NAME OF COMPANY, ISIN NUMBER\nCANONICAL,Unrelated Name,INE000000001\n"
        self.assertEqual(membership.parse_crosswalk(text), {"INE000000001": "CANONICAL"})
        with self.assertRaises(ValueError):
            membership.parse_crosswalk(text + "OTHER,Same Name,INE000000001\n")

    def test_unmapped_identities_persist_and_source_error_retains_previous_snapshot(self):
        conn = MagicMock()
        response = SimpleNamespace(
            text="SYMBOL,NAME OF COMPANY, ISIN NUMBER\nCANONICAL,Other,INE000000000\n",
            raise_for_status=lambda: None)
        with patch("index_membership.requests.Session") as session, patch(
            "index_membership.db.get_indian_stock_catalogue", return_value={"CANONICAL": 42}
        ), patch("index_membership.db.get_latest_index_members", return_value=[]), patch(
            "index_membership.fetch_members", side_effect=[
                (members(50), membership.NIFTY_URLS[0]), ValueError("blocked Sensex shell")]
        ), patch("index_membership.db.save_index_members") as save, patch(
            "index_membership.db.record_index_membership_error"
        ) as status, self.assertLogs("ingestion.membership", level="WARNING") as logs:
            session.return_value.get.return_value = response
            self.assertFalse(membership.refresh(conn))
        persisted = save.call_args.args[2]
        self.assertEqual(len(persisted), 50)
        self.assertEqual(persisted[0]["stock_id"], 42)
        self.assertIsNone(persisted[1]["stock_id"])
        self.assertEqual(persisted[1]["company_name"], "Company 1")
        self.assertTrue(any("mapping gap" in msg for msg in logs.output))
        self.assertEqual(status.call_args.args[1], "SENSEX")
        self.assertEqual(save.call_count, 1)
        conn.rollback.assert_called_once()

    def test_valid_same_day_cache_is_not_refetched_or_retimestamped(self):
        today = datetime.now(timezone.utc).date()
        snapshots = {}
        for code, count in membership.COUNTS.items():
            snapshots[code] = [dict(m, snapshot_date=today, captured_at=datetime(2024, 1, 1))
                               for m in members(count)]
        with patch("index_membership.db.get_indian_stock_catalogue", return_value={}), patch(
            "index_membership.db.get_latest_index_members", side_effect=lambda _, code: snapshots[code]
        ), patch("index_membership.fetch_members") as fetch, patch(
            "index_membership.db.save_index_members"
        ) as save:
            self.assertTrue(membership.refresh(MagicMock()))
        fetch.assert_not_called()
        save.assert_not_called()

    def test_snapshot_insert_is_atomic_and_keeps_null_stock_ids_and_original_capture(self):
        conn = MagicMock()
        old_capture = datetime(2024, 1, 1)
        now = datetime.now(timezone.utc).replace(tzinfo=None)
        rows = members(30)
        rows[0]["stock_id"] = None
        old = [dict(m, captured_at=old_capture, snapshot_date=now.date(),
                    source_url="https://www.bseindia.com/") for m in rows]
        with patch("db.get_latest_index_members", return_value=old):
            db.save_index_members(conn, "SENSEX", rows, "https://www.bseindia.com/", now)
        payload = conn.cursor.return_value.executemany.call_args.args[1]
        self.assertIsNone(payload[0][5])
        self.assertEqual(payload[0][7], old_capture)
        conn.commit.assert_called_once()
        conn.cursor.return_value.executemany.side_effect = RuntimeError("partial insert")
        with patch("db.get_latest_index_members", return_value=old), self.assertRaises(RuntimeError):
            db.save_index_members(conn, "SENSEX", rows, "https://www.bseindia.com/", now)
        conn.rollback.assert_called_once()

    def test_source_url_change_gets_new_capture_even_with_identical_members(self):
        conn = MagicMock()
        original_capture = datetime(2024, 1, 1)
        now = datetime.now(timezone.utc).replace(tzinfo=None)
        rows = members(30)
        old = [dict(m, captured_at=original_capture, snapshot_date=now.date(),
                    source_url=membership.SENSEX_URLS[0]) for m in rows]
        with patch("db.get_latest_index_members", return_value=old):
            db.save_index_members(conn, "SENSEX", rows, membership.SENSEX_URLS[1], now)
        payload = conn.cursor.return_value.executemany.call_args.args[1]
        self.assertTrue(all(row[6] == membership.SENSEX_URLS[1] and row[7] == now for row in payload))

    def test_persisted_cache_read_keeps_source_url_and_failure_status(self):
        conn = MagicMock()
        conn.cursor.return_value.execute.return_value.fetchall.return_value = [
            ("INE000000001", "TEST", "Company", None, date(2024, 1, 1), datetime(2024, 1, 1),
             membership.SENSEX_URLS[1], "Official source timed out")]
        cached = db.get_latest_index_members(conn, "SENSEX")
        self.assertEqual(cached[0]["source_url"], membership.SENSEX_URLS[1])
        self.assertEqual(cached[0]["source_error"], "Official source timed out")

    def test_same_day_cache_does_not_hide_source_failure_or_unmapped_companies(self):
        today = datetime.now(timezone.utc).date()
        snapshots = {}
        for code, count in membership.COUNTS.items():
            snapshots[code] = [
                dict(m, stock_id=None, snapshot_date=today, captured_at=datetime(2024, 1, 1),
                     source_url=membership.SENSEX_URLS[1], source_error="Official source unavailable")
                for m in members(count)]
        with patch("index_membership.db.get_indian_stock_catalogue", return_value={}), patch(
            "index_membership.db.get_latest_index_members", side_effect=lambda _, code: snapshots[code]
        ), patch("index_membership.fetch_members") as fetch, patch(
            "index_membership.db.save_index_members"
        ) as save, self.assertLogs("ingestion.membership", level="WARNING") as logs:
            self.assertFalse(membership.refresh(MagicMock()))
        fetch.assert_not_called()
        save.assert_not_called()
        self.assertEqual(sum("cached mapping gap" in msg for msg in logs.output), 80)
        self.assertEqual(sum("retains source failure" in msg for msg in logs.output), 2)


class FundamentalsScopeTests(unittest.TestCase):
    def args(self, **overrides):
        values = dict(market="india", limit=None, test_sample=False, sectors=None,
                      symbols=None, force=False, missing=True, earnings_window_days=3)
        values.update(overrides)
        return SimpleNamespace(**values)

    def test_unrestricted_india_keeps_all_index_members_when_other_filters_exclude_them(self):
        universe = [{"symbol": "STOCK0"}, {"symbol": "OTHER"}]
        with patch("cli._resolve_universe", return_value=universe), patch(
            "cli._apply_missing_filter", return_value=[]
        ), patch("cli._apply_earnings_window_filter", return_value=[]), patch(
            "cli.db.get_latest_index_members", side_effect=[members(50), members(30)]
        ):
            self.assertEqual(cli._fundamentals_universe(MagicMock(), self.args()), [universe[0]])

    def test_every_explicit_scope_and_us_never_expand_to_index_members(self):
        for override in ({"symbols": "OTHER"}, {"limit": 1}, {"sectors": "1"},
                         {"test_sample": True}, {"market": "us"}):
            with self.subTest(override=override), patch(
                "cli._resolve_universe", return_value=[{"symbol": "OTHER"}]
            ), patch("cli._apply_missing_filter", return_value=[]), patch(
                "cli._apply_earnings_window_filter", return_value=[]
            ), patch("cli.db.get_latest_index_members") as fetch:
                self.assertEqual(cli._fundamentals_universe(MagicMock(), self.args(**override)), [])
                fetch.assert_not_called()

    def test_limit_and_symbols_are_forwarded_unchanged_to_catalogue_selection(self):
        selected = [{"symbol": "RELIANCE"}]
        with patch("cli.db.get_universe", return_value=selected) as select:
            self.assertEqual(cli._resolve_universe(
                MagicMock(), self.args(limit=1, symbols="reliance,tcs")), selected)
        self.assertEqual(select.call_args.kwargs["limit"], 1)
        self.assertEqual(select.call_args.kwargs["symbols"], ["RELIANCE", "TCS"])

    def test_worker_opt_in_unions_catalogue_members_outside_stage2_and_deduplicates(self):
        source = members(50)
        selected = [{"symbol": "STOCK0"}, {"symbol": "STAGE2"}]
        with patch("cli._resolve_universe", return_value=selected), patch(
            "cli._apply_missing_filter", side_effect=lambda _, __, universe, ___: list(universe)
        ), patch("cli._apply_earnings_window_filter", side_effect=lambda _, __, universe: universe), patch(
            "cli.db.get_latest_index_members", side_effect=[source, members(30)]
        ), patch("cli.db.get_universe", return_value=[
            {"symbol": "STOCK0"}, {"symbol": "STOCK49"}
        ]) as catalogue:
            result = cli._fundamentals_universe(
                MagicMock(), self.args(symbols="STOCK0,STAGE2", include_index_members=True))
        self.assertEqual([r["symbol"] for r in result], ["STAGE2", "STOCK0", "STOCK49"])
        self.assertEqual(set(catalogue.call_args.kwargs["symbols"]),
                         {m["symbol"] for m in source})

    def test_worker_opt_in_still_unions_members_when_stage2_selection_is_empty(self):
        with patch("cli._resolve_universe", return_value=[{"symbol": "UNRELATED"}]) as resolve, patch(
            "cli._apply_missing_filter", return_value=[]
        ), patch("cli._apply_earnings_window_filter", return_value=[]), patch(
            "cli.db.get_latest_index_members", side_effect=[members(50), members(30)]
        ), patch("cli.db.get_universe", return_value=[{"symbol": "STOCK49"}]):
            result = cli._fundamentals_universe(
                MagicMock(), self.args(include_index_members=True))
        self.assertEqual(result, [{"symbol": "STOCK49"}])
        resolve.assert_not_called()

    def test_worker_opt_in_never_widens_limit_sector_or_sample_or_us_scopes(self):
        selected = [{"symbol": "SCOPED"}]
        for override in ({"limit": 1}, {"sectors": "1"}, {"test_sample": True}, {"market": "us"}):
            with self.subTest(override=override), patch(
                "cli._resolve_universe", return_value=selected
            ) as resolve, patch("cli._apply_missing_filter", return_value=selected), patch(
                "cli._apply_earnings_window_filter", return_value=selected
            ), patch("cli.db.get_latest_index_members") as memberships, patch(
                "cli.db.get_universe"
            ) as catalogue:
                self.assertEqual(cli._fundamentals_universe(
                    MagicMock(), self.args(include_index_members=True, **override)), selected)
                resolve.assert_called_once()
                memberships.assert_not_called()
                catalogue.assert_not_called()

    def test_worker_index_only_backfill_still_unions_members_while_bypassing_filters(self):
        with patch("cli._resolve_universe") as resolve, patch(
            "cli._apply_missing_filter"
        ) as missing, patch("cli._apply_earnings_window_filter") as window, patch(
            "cli.db.get_latest_index_members", side_effect=[members(50), members(30)]
        ), patch("cli.db.get_universe", return_value=[{"symbol": "STOCK49"}]):
            result = cli._fundamentals_universe(
                MagicMock(), self.args(include_index_members=True, backfill_history=True))
        self.assertEqual(result, [{"symbol": "STOCK49"}])
        resolve.assert_not_called()
        missing.assert_not_called()
        window.assert_not_called()

    def test_worker_flag_is_fundamentals_only_and_defaults_off(self):
        parser = cli.build_parser()
        args = parser.parse_args(["ingest", "fundamentals", "--market", "india"])
        self.assertFalse(args.include_index_members)
        args = parser.parse_args([
            "ingest", "fundamentals", "--market", "india", "--include-index-members"])
        self.assertTrue(args.include_index_members)
        self.assertNotIn("include_index_members",
                         parser.parse_args(["ingest", "bars", "--market", "india"]).__dict__)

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
            "cli.db.require_index_fundamentals_schema", side_effect=RuntimeError("missing table")
        ), patch("cli.index_membership.refresh") as refresh, self.assertLogs("ingestion", level="ERROR"):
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
            ), patch("cli.db.require_index_fundamentals_schema"), patch(
                "cli.index_membership.refresh", return_value=True
            ), patch("cli._fundamentals_universe", return_value=selected), patch(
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

    def test_scoped_india_commands_have_no_exchange_membership_network_dependency(self):
        selected = [{"symbol": "SCOPED", "is_fno": False}]
        scopes = ({"symbols": "SCOPED"}, {"limit": 1}, {"sectors": "1"}, {"test_sample": True},
                  {"limit": 1, "include_index_members": True},
                  {"sectors": "1", "include_index_members": True},
                  {"test_sample": True, "include_index_members": True})
        for scope in scopes:
            conn = MagicMock()
            with self.subTest(scope=scope), patch(
                "cli.db.get_connection", return_value=conn
            ), patch("cli.db.require_index_fundamentals_schema") as schema, patch(
                "cli.index_membership.refresh", side_effect=RuntimeError("exchange outage")
            ) as refresh, patch("cli._fundamentals_universe", return_value=selected), patch(
                "cli.db.seed_tickers"
            ) as seed, patch("cli.fetch.fetch_market_caps", return_value={}), patch(
                "cli._process_symbol_fundamentals", return_value={}
            ), patch("cli.Config.FUNDAMENTALS_THREADS", 1), patch("cli._progress_reporter"):
                self.assertEqual(cli.cmd_ingest_fundamentals(self.args(**scope)), 0)
            schema.assert_called_once_with(conn)
            seed.assert_called_once_with(conn, "india", selected)
            refresh.assert_not_called()

    def test_normal_index_refresh_commands_keep_nonzero_result_on_source_failure(self):
        for scope in ({}, {"include_index_members": True},
                      {"symbols": "STAGE2", "include_index_members": True}):
            with self.subTest(scope=scope), patch(
                "cli.db.get_connection", return_value=MagicMock()
            ), patch("cli.db.require_index_fundamentals_schema"), patch(
                "cli.index_membership.refresh", return_value=False
            ) as refresh, patch("cli._fundamentals_universe", return_value=[]), patch(
                "cli.fetch.fetch_market_caps", return_value={}
            ), patch("cli.index_pe.refresh", return_value=True
            ), patch("cli._progress_reporter"):
                self.assertEqual(cli.cmd_ingest_fundamentals(self.args(**scope)), 1)
            refresh.assert_called_once()


class NightlyIndexRefreshTests(unittest.TestCase):
    def run_command(self, failed=0, required=None):
        selected = [{"symbol": "INDEX", "is_fno": True}, {"symbol": "STAGE2", "is_fno": False}]
        args = FundamentalsScopeTests().args(symbols="STAGE2", include_index_members=True)
        with patch("cli.db.get_connection", return_value=MagicMock()), patch(
            "cli.db.require_index_fundamentals_schema"
        ), patch("cli.index_pe.refresh", return_value=True
        ), patch("cli.index_membership.refresh", return_value=True) as membership, patch(
            "cli._fundamentals_universe", return_value=selected
        ), patch("cli._index_member_symbols", return_value=required or {"INDEX"}), patch(
            "cli.db.seed_tickers"
        ), patch("cli.fetch.fetch_market_caps", return_value={"INDEX": 100}), patch(
            "cli._process_symbol_fundamentals",
            side_effect=lambda *a, **k: {"index_required": int(k["require_history"]),
                                        "index_failed": failed if k["require_history"] else 0}
        ) as process, patch("cli.Config.FUNDAMENTALS_THREADS", 1), patch("cli._progress_reporter"):
            result = cli.cmd_ingest_fundamentals(args)
        return result, process, membership

    def test_nightly_members_bypass_reported_cache_without_forcing_unrelated_stage2_stocks(self):
        result, process, membership = self.run_command()
        self.assertEqual(result, 0)
        calls = {call.args[2]: call.kwargs for call in process.call_args_list}
        self.assertTrue(calls["INDEX"]["force_reported"])
        self.assertTrue(calls["INDEX"]["require_history"])
        self.assertFalse(calls["STAGE2"]["force_reported"])
        self.assertFalse(calls["STAGE2"]["require_history"])
        membership.assert_called_once_with(unittest.mock.ANY, force=True)

    def test_incomplete_index_data_is_failed_not_a_completed_nightly_job(self):
        with self.assertLogs("ingestion", level="ERROR"):
            result, _, _ = self.run_command(failed=1)
        self.assertEqual(result, 1)

    def test_missing_required_member_cannot_be_a_successful_partial_universe(self):
        with self.assertLogs("ingestion", level="ERROR"):
            result, process, _ = self.run_command(required={"INDEX", "MISSING"})
        self.assertEqual(result, 1)
        process.assert_not_called()

    def test_required_history_write_failure_propagates_instead_of_latest_snapshot_success(self):
        result = screener._parse_quarters(
            quarterly_page(["Dec 2024"], {"Sales": [10], "EPS in Rs": [2]}), "TEST", True)
        ticker = SimpleNamespace(quarterly_income_stmt=None)
        with patch("cli.screener.is_enabled", return_value=True), patch(
            "cli._screener_refresh_due", return_value=False
        ) as cache, patch("cli.screener.fetch_quarterly", return_value=result), patch(
            "cli.db.upsert_quarterly_fundamentals", side_effect=RuntimeError("write rejected")
        ), patch("cli.db.upsert_earnings_fundamentals") as legacy, self.assertLogs("ingestion", level="ERROR"):
            with self.assertRaisesRegex(RuntimeError, "write rejected"):
                cli._try_earnings_fundamentals(
                    MagicMock(), "india", "TEST", ticker, date(2025, 2, 1), require_history=True)
        cache.assert_not_called()
        legacy.assert_not_called()

    def test_missing_market_cap_is_explicit_index_failure_even_with_valid_financials(self):
        with patch("cli._try_analyst_snapshot", return_value=True), patch(
            "cli._try_eps_forecasts", return_value=0
        ), patch("cli._try_earnings_fundamentals", return_value=True), patch(
            "cli._try_stock_signals", return_value=True
        ), patch("cli.db.refresh_fundamental_idea"), self.assertLogs("ingestion", level="ERROR"):
            counts = cli._process_symbol_fundamentals(
                MagicMock(), "india", "INDEX", MagicMock(), date(2026, 12, 14), {},
                force_reported=True, require_history=True)
        self.assertEqual(counts["index_required"], 1)
        self.assertEqual(counts["index_failed"], 1)


if __name__ == "__main__":
    unittest.main()
