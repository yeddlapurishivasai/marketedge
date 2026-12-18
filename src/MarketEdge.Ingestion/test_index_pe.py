"""Offline paired official valuations, point-in-time writes and job-scope regressions."""
import unittest
from contextlib import ExitStack
from datetime import date, datetime, time, timedelta, timezone
from decimal import Decimal
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

import requests

import cli
import index_pe as pe


DAY = date(2026, 12, 11)
NOW = datetime(2026, 12, 13, 15, tzinfo=timezone.utc)
CAPTURE = datetime(2026, 12, 13, 15, 1)
CLOSES = {"NIFTY50": "26046.95", "SENSEX": "85267.66"}


def report(code, day=DAY, value="21.11", close=None):
    close = CLOSES[code] if close is None else close
    if code == "NIFTY50":
        return (f"Index Name,Index Date,P/E,Closing Index Value\n"
                f"Nifty 50,{day:%d-%m-%Y},{value},{close}\n")
    return (f"Date,Index Code,Index ID,Index Name,P/E,Close\n"
            f"{day:%m/%d/%Y},SENSEX,1,BSE SENSEX,{value},{close}\n")


def url_parts(url):
    code = "NIFTY50" if "nseindia" in url else "SENSEX"
    return code, datetime.strptime(url.rsplit("_", 1)[1][:-4], "%d%m%Y").date()


class ReportParsingTests(unittest.TestCase):
    def parse(self, text, code="NIFTY50", day=DAY):
        return pe.parse_report(text, code, day, today=NOW.date())

    def test_exact_official_identities_and_us_ordered_bse_date(self):
        self.assertEqual(self.parse("\ufeff" + report("NIFTY50")),
                         (Decimal("21.11"), None, Decimal(CLOSES["NIFTY50"])))
        self.assertEqual(self.parse(report("SENSEX", value="21.51"), "SENSEX"),
                         (Decimal("21.51"), None, Decimal(CLOSES["SENSEX"])))
        historical_name = report("SENSEX").replace("BSE SENSEX", "S&P BSE SENSEX")
        self.assertEqual(self.parse(historical_name, "SENSEX")[0], Decimal("21.11"))
        with self.assertRaises(ValueError):
            self.parse(report("SENSEX").replace("12/11/2026", "11/12/2026"), "SENSEX")

    def test_wrong_identity_date_and_duplicate_target_fail_instead_of_na(self):
        fixtures = [
            ("NIFTY50", report("NIFTY50").replace("Nifty 50", "Nifty Next 50")),
            ("NIFTY50", report("NIFTY50", day=DAY - timedelta(days=1))),
            ("NIFTY50", report("NIFTY50") + "Nifty 50,11-12-2026,22,26000\n"),
            ("SENSEX", report("SENSEX").replace(",SENSEX,", ",SENSEX50,")),
            ("SENSEX", report("SENSEX").replace(",1,", ",2,")),
            ("SENSEX", report("SENSEX").replace("BSE SENSEX", "BSE SENSEX 50")),
            ("SENSEX", report("SENSEX") + "12/11/2026,SENSEX,1,BSE SENSEX,22,85000\n"),
            ("SENSEX", report("SENSEX") + "12/11/2026,OTHER,1,Other index,22,85000\n"),
        ]
        for code, text in fixtures:
            with self.subTest(code=code, text=text), self.assertRaises(ValueError):
                self.parse(text, code)

    def test_missing_columns_html_and_malformed_rows_are_not_null_observations(self):
        fixtures = [
            "",
            "<html><body>Access denied</body></html>",
            report("NIFTY50").replace(",P/E", "").replace(",21.11", ""),
            "Index Name,Index Date,P/E,P/E\nNifty 50,11-12-2026,21,22\n",
            "Index Name,Index Date,P/E\nNifty 50,11-12-2026\n",
            'Index Name,Index Date,P/E\nNifty 50,11-12-2026,"21\n',
            report("SENSEX").replace(",Index ID", "").replace(",1,", ","),
        ]
        for text in fixtures:
            code = "SENSEX" if "Index Code" in text else "NIFTY50"
            with self.subTest(text=text), self.assertRaises(ValueError):
                self.parse(text, code)

    def test_only_explicit_provider_na_markers_produce_reasoned_nulls(self):
        for code in pe.ARCHIVES:
            for marker in ("", "-", "--", "N/A", "NA", "N.A.", "Not Available"):
                with self.subTest(code=code, marker=marker):
                    amount, reason, close = self.parse(report(code, value=marker), code)
                    self.assertIsNone(amount)
                    self.assertIn("Official report P/E unavailable", reason)
                    self.assertIn(marker or "blank", reason)
                    self.assertEqual(close, Decimal(CLOSES[code]))

    def test_close_is_required_even_when_pe_is_unavailable(self):
        for code in pe.ARCHIVES:
            column = "Closing Index Value" if code == "NIFTY50" else "Close"
            for value in ("21.11", "-"):
                text = report(code, value=value).replace(f",{column}", "").replace(
                    f",{CLOSES[code]}", "")
                with self.subTest(code=code, value=value), self.assertRaises(ValueError):
                    self.parse(text, code)

    def test_invalid_nonpositive_or_out_of_precision_close_is_not_a_legacy_null(self):
        for close in ("", "-", "--", "NA", "N/A", "0", "-1", "NaN", "inf", "Infinity",
                      "1e2", "21%", "100000000000000", "21.1234567", "0.0000001"):
            for code in pe.ARCHIVES:
                for value in ("21.11", "-"):
                    with self.subTest(code=code, close=close, pe=value), self.assertRaises(ValueError):
                        self.parse(report(code, value=value, close=close), code)
        for close in ("0.000001", "99999999999999.999999", "21.1100000"):
            self.assertEqual(self.parse(report("NIFTY50", close=close))[2], Decimal(close))

    def test_bad_nonpositive_nonfinite_and_out_of_precision_values_fail(self):
        for value in ("0", "0.0000000", "-21", "NaN", "inf", "Infinity", "unknown",
                      "1e2", "21%", "1000000000000", "21.1234567", "0.0000001"):
            for code in pe.ARCHIVES:
                with self.subTest(code=code, value=value), self.assertRaises(ValueError):
                    self.parse(report(code, value=value), code)
        for value in ("0.000001", "999999999999.999999", "21.1100000"):
            self.assertEqual(self.parse(report("NIFTY50", value=value))[0], Decimal(value))

    def test_future_and_mismatched_observations_fail(self):
        with self.assertRaises(ValueError):
            self.parse(report("NIFTY50", day=DAY + timedelta(days=1)))
        tomorrow = NOW.date() + timedelta(days=1)
        with self.assertRaises(ValueError):
            self.parse(report("NIFTY50", day=tomorrow), day=tomorrow)

    def test_unrelated_indices_are_never_used_as_fallback(self):
        text = report("NIFTY50") + "Nifty Next 50,11-12-2026,999,1\n"
        self.assertEqual(self.parse(text), (Decimal("21.11"), None, Decimal(CLOSES["NIFTY50"])))
        text = report("SENSEX") + "12/11/2026,SENSEX50,47,BSE SENSEX 50,999,1\n"
        self.assertEqual(self.parse(text, "SENSEX"),
                         (Decimal("21.11"), None, Decimal(CLOSES["SENSEX"])))
        for code in pe.ARCHIVES:
            text = report(code, close="-")
            text += ("Nifty Next 50,11-12-2026,999,25000\n" if code == "NIFTY50" else
                     "12/11/2026,SENSEX50,47,BSE SENSEX 50,999,85000\n")
            with self.subTest(code=code), self.assertRaises(ValueError):
                self.parse(text, code)
        self.assertIn("11122026.csv", pe.archive_url("NIFTY50", DAY))
        self.assertIn("AllIndices_11122026.csv", pe.archive_url("SENSEX", DAY))


class ArchiveHttpTests(unittest.TestCase):
    def client(self, responses):
        session = MagicMock()
        session.get.side_effect = responses
        return pe._ArchiveClient(session), session

    @patch("index_pe.time.sleep")
    def test_404_is_a_gap_without_retries_and_200_csv_is_accepted(self, sleep):
        client, session = self.client([
            SimpleNamespace(status_code=404),
            SimpleNamespace(status_code=200, text=report("SENSEX")),
        ])
        self.assertIsNone(client.fetch("https://www.bseindia.com/missing.csv"))
        self.assertEqual(client.fetch("https://www.bseindia.com/report.csv"), report("SENSEX"))
        self.assertEqual(session.get.call_count, 2)
        self.assertEqual(session.get.call_args.kwargs,
                         {"timeout": (5, 20), "allow_redirects": False})
        sleep.assert_called()

    @patch("index_pe.time.sleep")
    def test_network_and_server_errors_have_bounded_retries(self, _sleep):
        for failure in (requests.Timeout("timeout"), SimpleNamespace(status_code=503)):
            client, session = self.client([failure] * pe.MAX_ATTEMPTS)
            with self.subTest(failure=failure), self.assertRaises(pe.ProviderError):
                client.fetch("https://www.bseindia.com/report.csv")
            self.assertEqual(session.get.call_count, pe.MAX_ATTEMPTS)

    @patch("index_pe.time.sleep")
    def test_transient_error_recovers_but_blocking_and_redirects_do_not_retry(self, _sleep):
        client, session = self.client([
            requests.ConnectionError("reset"),
            SimpleNamespace(status_code=200, text=report("NIFTY50")),
        ])
        self.assertEqual(client.fetch("https://nsearchives.nseindia.com/report.csv"),
                         report("NIFTY50"))
        self.assertEqual(session.get.call_count, 2)
        for status in (401, 403, 429, 302):
            client, session = self.client([SimpleNamespace(status_code=status)])
            exception = pe.CircuitOpen if status != 302 else pe.ProviderError
            with self.subTest(status=status), self.assertRaises(exception):
                client.fetch("https://www.bseindia.com/report.csv")
            session.get.assert_called_once()

    def test_utf8_bom_is_not_misdecoded_as_an_iso8859_header(self):
        response = requests.Response()
        response.status_code = 200
        response.encoding = "ISO-8859-1"
        response._content = ("\ufeff" + report("NIFTY50")).encode("utf-8")
        client, _session = self.client([response])
        text = client.fetch(pe.archive_url("NIFTY50", DAY))
        self.assertEqual(pe.parse_report(text, "NIFTY50", DAY, today=NOW.date()),
                         (Decimal("21.11"), None, Decimal(CLOSES["NIFTY50"])))


class ScopeAndPersistenceTests(unittest.TestCase):
    def connection(self):
        conn = MagicMock()
        conn.cursor.return_value.nextset.return_value = None
        return conn

    def read_scope(self, latest, *, today=NOW.date(), backfill=False):
        conn = self.connection()
        cursor = conn.cursor.return_value
        cursor.execute.return_value.fetchone.return_value = (latest,)
        cursor.execute.return_value.fetchall.return_value = [(DAY, True, time(15, 30))]
        start, sessions = pe._read_scope(conn, "NIFTY50", today, backfill)
        conn.commit.assert_called_once()
        cursor.close.assert_called_once()
        self.assertEqual(sessions[DAY], (True, time(15, 30)))
        return start

    def test_initial_calendar_year_and_nightly_overlap_are_bounded(self):
        self.assertEqual(self.read_scope(None), date(2025, 12, 13))
        self.assertEqual(self.read_scope(DAY), DAY - timedelta(days=7))
        self.assertEqual(self.read_scope(DAY, backfill=True), date(2025, 12, 13))
        self.assertEqual(self.read_scope(date(2024, 1, 1)), date(2025, 12, 13))
        self.assertEqual(self.read_scope(None, today=date(2024, 2, 29)), date(2023, 2, 28))
        with self.assertRaises(ValueError):
            self.read_scope(NOW.date() + timedelta(days=1))

    def test_unchanged_capture_guard_ignores_new_capture_but_compares_value_reason_and_provenance(self):
        conn = self.connection()
        observation = pe.Observation(DAY, Decimal("21.110000"), None,
                                     pe.archive_url("NIFTY50", DAY), CAPTURE,
                                     Decimal(CLOSES["NIFTY50"]))
        with patch("index_pe._utc_now", return_value=CAPTURE):
            pe._persist(conn, "NIFTY50", [observation], CAPTURE, None)
        append, history, status = conn.cursor.return_value.execute.call_args_list
        sql, *payload = history.args
        # EXCEPT supplies null-safe material equality. Capture must not participate,
        # otherwise every nightly reread would replace the original CapturedAt.
        compare = sql.split("WHEN MATCHED AND EXISTS (", 1)[1].split("THEN UPDATE", 1)[0]
        for column in ("Pe", "UnavailableReason", "SourceUrl"):
            self.assertIn(f"s.{column}", compare)
            self.assertIn(f"t.{column}", compare)
        self.assertIn("EXCEPT", compare)
        self.assertNotIn("CapturedAt", compare)
        self.assertIn("s.SourceUrl COLLATE Latin1_General_100_BIN2", compare)
        self.assertIn("t.SourceUrl COLLATE Latin1_General_100_BIN2", compare)
        self.assertIn("CapturedAt = s.CapturedAt", sql)
        self.assertIn("WITH (HOLDLOCK)", sql)
        self.assertEqual(payload, ["NIFTY50", DAY, "21.110000", None,
                                   observation.source_url, CAPTURE])
        self.assertEqual(append.args, (pe._OBSERVATION_APPEND, "NIFTY50", DAY, "21.110000",
                                      None, CLOSES["NIFTY50"], observation.source_url, CAPTURE))
        self.assertEqual(status.args[0], pe._SOURCE_MERGE)
        paired_compare = append.args[0].split("-- Compare only the latest paired capture,", 1)[1]
        self.assertIn("SELECT TOP (1)", paired_compare)
        self.assertIn("ORDER BY CapturedAt DESC", paired_compare)
        self.assertIn("AND [Close] IS NOT NULL", paired_compare)
        self.assertIn("EXCEPT", paired_compare)
        for column in ("Pe", "UnavailableReason", "[Close]", "SourceUrl"):
            self.assertIn(f"latest.{column}", paired_compare)
        self.assertNotIn("@CapturedAt", paired_compare.split("BEGIN", 1)[0])
        conn.commit.assert_called_once()

    def test_existing_cache_is_preserved_at_its_original_timestamp_with_no_fabricated_close(self):
        sql = pe._OBSERVATION_APPEND
        seed = sql.split("-- Never attach a newly fetched price", 1)[1].split(
            "END;", 1)[0]
        self.assertIn("h.CapturedAt, h.Pe, h.UnavailableReason,\n               NULL, h.SourceUrl", seed)
        self.assertIn("FROM [options].[IndexPeHistory] AS h", seed)
        self.assertIn("NOT EXISTS", seed)
        for key in ("IndexCode", "TradeDate", "CapturedAt"):
            self.assertIn(f"o.{key} = h.{key}", seed)
        self.assertNotIn("@Close", seed)
        self.assertNotIn("@CapturedAt", seed)
        self.assertNotIn("UPDATE [options].[IndexValuationObservations]", sql)
        self.assertNotIn("DELETE", sql)
        self.assertIn("FROM [options].[IndexPeHistory] WITH (UPDLOCK, HOLDLOCK)", sql)
        self.assertIn("FROM [options].[IndexValuationObservations] WITH (UPDLOCK, HOLDLOCK)", sql)
        legacy_guard = sql.split("IF @LegacyCapturedAt IS NOT NULL", 1)[1].split(
            "-- Never attach", 1)[0]
        self.assertIn("o.CapturedAt = @LegacyCapturedAt", legacy_guard)
        self.assertIn("EXCEPT", legacy_guard)
        self.assertIn("THROW", legacy_guard)
        # A paired row already at the cache key is valid: only P/E/reason/source
        # are comparable with legacy knowledge; its close must not be nulled.
        self.assertNotIn("o.[Close]", legacy_guard)

    def test_revisions_na_source_changes_and_reversion_reach_append_guard_without_collapse(self):
        conn = self.connection()
        url = pe.archive_url("NIFTY50", DAY)
        values = [
            (Decimal("21.11"), None, Decimal("26000"), url),
            (Decimal("22"), None, Decimal("26000"), url),
            (Decimal("21.11"), None, Decimal("26000"), url),
            (Decimal("21.11"), None, Decimal("26100"), url),
            (None, "Official report P/E unavailable (-)", Decimal("26100"), url),
            (None, "Official report P/E unavailable (NA)", Decimal("26100"), url),
            (None, "Official report P/E unavailable (NA)", Decimal("26100"), url + "?v=2"),
        ]
        observations = [
            pe.Observation(DAY, amount, reason, source, CAPTURE + timedelta(seconds=i), close)
            for i, (amount, reason, close, source) in enumerate(values)
        ]
        pe._persist(conn, "NIFTY50", observations, CAPTURE, None)
        appends = [c.args for c in conn.cursor.return_value.execute.call_args_list
                   if c.args[0] == pe._OBSERVATION_APPEND]
        self.assertEqual([a[3:] for a in appends], [
            (str(o.pe) if o.pe is not None else None, o.unavailable_reason,
             str(o.close), o.source_url, o.captured_at) for o in observations
        ])
        self.assertEqual(len(appends), len(values))
        conn.commit.assert_called_once()

    def test_unchanged_rerun_uses_latest_pair_guard_and_never_uses_cache_capture_as_new_capture(self):
        conn = self.connection()
        url = pe.archive_url("SENSEX", DAY)
        for captured in (CAPTURE, CAPTURE + timedelta(days=1)):
            pe._persist(conn, "SENSEX", [
                pe.Observation(DAY, Decimal("21.11"), None, url, captured, Decimal("85000"))
            ], captured, None)
        appends = [c.args for c in conn.cursor.return_value.execute.call_args_list
                   if c.args[0] == pe._OBSERVATION_APPEND]
        self.assertEqual(appends[0][1:-1], appends[1][1:-1])
        self.assertEqual([a[-1] for a in appends], [CAPTURE, CAPTURE + timedelta(days=1)])
        self.assertNotIn("UPDATE", pe._OBSERVATION_APPEND.replace("UPDLOCK", ""))
        self.assertEqual(conn.commit.call_count, 2)

    def test_same_timestamp_collision_and_stale_changes_are_checked_before_cache_writes(self):
        sql = pe._OBSERVATION_APPEND
        collision = sql.split("o.CapturedAt = @CapturedAt AND EXISTS (", 1)[1].split(
            "IF @LegacyCapturedAt >", 1)[0]
        for value in ("@Pe", "@Reason", "@Close", "@SourceUrl"):
            self.assertIn(value, collision)
        self.assertIn("EXCEPT", collision)
        self.assertIn("THROW 50002", collision)
        self.assertIn("IF @CapturedAt <= @LatestCapturedAt OR @CapturedAt <= @LegacyCapturedAt", sql)
        self.assertIn("THROW 50004", sql)
        self.assertIn("IF @LegacyCapturedAt > @CapturedAt AND EXISTS", sql)
        for message in ("Conflicting index valuation at the same capture timestamp",
                        "Stale capture cannot revise newer index valuations"):
            conn = self.connection()
            conn.cursor.return_value.execute.side_effect = RuntimeError(message)
            observation = pe.Observation(
                DAY, Decimal("22"), None, pe.archive_url("SENSEX", DAY), CAPTURE, Decimal("85000"))
            with self.subTest(message=message), self.assertRaisesRegex(RuntimeError, message):
                pe._persist(conn, "SENSEX", [observation], CAPTURE, None)
            conn.cursor.return_value.execute.assert_called_once()
            conn.rollback.assert_called_once()
            conn.commit.assert_not_called()

    def test_new_captures_cannot_write_legacy_null_closes(self):
        for close in (None, Decimal("-1"), Decimal("0"), Decimal("NaN"), Decimal("1.1234567")):
            conn = self.connection()
            observation = pe.Observation(
                DAY, Decimal("21.11"), None, pe.archive_url("SENSEX", DAY), CAPTURE, close)
            with self.subTest(close=close), self.assertRaises(ValueError):
                pe._persist(conn, "SENSEX", [observation], CAPTURE, None)
            conn.cursor.return_value.execute.assert_not_called()
            conn.rollback.assert_called_once()
            conn.commit.assert_not_called()

    def test_failure_retains_last_success_and_accepts_no_placeholder_rows(self):
        conn = self.connection()
        pe._persist(conn, "SENSEX", [], CAPTURE, "blocked")
        cursor = conn.cursor.return_value
        cursor.executemany.assert_not_called()
        sql, code, attempted, success, error, source = cursor.execute.call_args.args
        self.assertIn("COALESCE(s.LastSuccessAt, t.LastSuccessAt)", sql)
        self.assertEqual((code, attempted, success, error), ("SENSEX", CAPTURE, None, "blocked"))
        self.assertEqual(source, "https://www.bseindia.com/Downloads/AllIndices/")
        conn.commit.assert_called_once()

    def test_history_and_source_status_share_transaction_and_failed_write_rolls_back(self):
        observation = pe.Observation(DAY, None, "Official report P/E unavailable (-)",
                                     pe.archive_url("SENSEX", DAY), CAPTURE, Decimal("85000"))
        for position, operation in enumerate(("append", "cache", "status")):
            conn = self.connection()
            cursor = conn.cursor.return_value
            cursor.execute.side_effect = [None] * position + [RuntimeError(f"{operation} failure")]
            with self.subTest(operation=operation), self.assertRaisesRegex(
                RuntimeError, f"{operation} failure"
            ):
                pe._persist(conn, "SENSEX", [observation], CAPTURE, "source partially unavailable")
            self.assertEqual(cursor.execute.call_count, position + 1)
            conn.rollback.assert_called_once()
            conn.commit.assert_not_called()
            cursor.close.assert_called_once()

    def test_deferred_batch_error_rolls_back_before_cache_write(self):
        conn = self.connection()
        cursor = conn.cursor.return_value
        cursor.nextset.side_effect = [True, RuntimeError("deferred append failure")]
        observation = pe.Observation(
            DAY, Decimal("21.11"), None, pe.archive_url("SENSEX", DAY), CAPTURE, Decimal("85000"))
        with self.assertRaisesRegex(RuntimeError, "deferred append failure"):
            pe._persist(conn, "SENSEX", [observation], CAPTURE, None)
        cursor.execute.assert_called_once()
        self.assertEqual(cursor.nextset.call_count, 2)
        conn.rollback.assert_called_once()
        conn.commit.assert_not_called()

    def test_missing_observations_schema_fails_before_network(self):
        conn = self.connection()
        conn.cursor.return_value.execute.side_effect = [
            None, None, RuntimeError("missing IndexValuationObservations")]
        with patch("index_pe.requests.Session") as session, self.assertLogs(
            "ingestion.index_pe", level="ERROR"
        ):
            self.assertFalse(pe.refresh(conn, now=NOW))
        self.assertIn("IndexValuationObservations", conn.cursor.return_value.execute.call_args.args[0])
        conn.rollback.assert_called_once()
        session.assert_not_called()

    def test_missing_pe_schema_fails_without_network_or_business_table_writes(self):
        conn = self.connection()
        conn.cursor.return_value.execute.side_effect = RuntimeError("missing IndexPeHistory")
        with patch("index_pe.requests.Session") as session, self.assertLogs(
            "ingestion.index_pe", level="ERROR"
        ):
            self.assertFalse(pe.refresh(conn, now=NOW))
        conn.rollback.assert_called_once()
        session.assert_not_called()


class RefreshTests(unittest.TestCase):
    def run_refresh(self, fetch, *, sessions=None, start=DAY, persist_effect=None, now=NOW):
        conn = MagicMock()
        with patch("index_pe._require_schema"), patch(
            "index_pe._read_scope", return_value=(start, sessions or {})
        ), patch("index_pe._ArchiveClient.fetch", side_effect=fetch) as requested, patch(
            "index_pe._persist", side_effect=persist_effect
        ) as persist, patch("index_pe._utc_now", return_value=CAPTURE), patch(
            "index_pe.requests.Session"
        ) as session, patch("index_pricing.append"), patch("index_pricing.refresh_rate"):
            result = pe.refresh(conn, now=now)
        session.return_value.close.assert_called_once()
        return result, requested, persist

    def observations(self, url):
        code, day = url_parts(url)
        return report(code, day, "21.11" if code == "NIFTY50" else "21.51")

    def test_verified_holiday_skipped_unknown_dates_probed_and_special_sunday_kept(self):
        saturday = date(2026, 12, 12)
        sessions = {saturday: (False, None)}
        result, requested, persist = self.run_refresh(self.observations, sessions=sessions)
        self.assertTrue(result)
        self.assertEqual(requested.call_count, 4)
        self.assertNotIn(saturday, [url_parts(c.args[0])[1] for c in requested.call_args_list])
        for call in persist.call_args_list:
            _, code, rows, attempted, error = call.args
            self.assertEqual({r.trade_date for r in rows}, {DAY, NOW.date()})
            self.assertEqual(attempted, CAPTURE)
            self.assertIsNone(error)
            self.assertEqual({r.captured_at for r in rows}, {CAPTURE})
            self.assertEqual({r.pe for r in rows},
                             {Decimal("21.11" if code == "NIFTY50" else "21.51")})
            self.assertEqual({r.close for r in rows}, {Decimal(CLOSES[code])})
            self.assertTrue(all(r.source_url == pe.archive_url(code, r.trade_date) for r in rows))

    def test_unknown_404_gaps_stay_absent_without_invented_closed_days(self):
        def fetch(url):
            return self.observations(url) if url_parts(url)[1] == DAY else None
        result, _, persist = self.run_refresh(fetch)
        self.assertTrue(result)
        for call in persist.call_args_list:
            rows, error = call.args[2], call.args[4]
            self.assertEqual([o.trade_date for o in rows], [DAY])
            self.assertIsNone(error)

    def test_missing_completed_verified_session_fails_but_retains_real_observations(self):
        def fetch(url):
            return self.observations(url) if url_parts(url)[1] == DAY else None
        with self.assertLogs("ingestion.index_pe", level="ERROR"):
            result, _, persist = self.run_refresh(
                fetch, sessions={NOW.date(): (True, time(18))})
        self.assertFalse(result)
        for call in persist.call_args_list:
            self.assertEqual([o.trade_date for o in call.args[2]], [DAY])
            self.assertIn("expected completed trading-session archive missing", call.args[4])

    def test_uncompleted_verified_session_is_not_requested(self):
        result, requested, _ = self.run_refresh(
            self.observations, sessions={NOW.date(): (True, time(22))})
        self.assertTrue(result)
        self.assertNotIn(NOW.date(), [url_parts(c.args[0])[1] for c in requested.call_args_list])

    def test_verified_trading_session_without_close_time_still_probes_archive(self):
        for available in (True, False):
            def fetch(url):
                if not available and url_parts(url)[1] == NOW.date():
                    return None
                return self.observations(url)
            with self.subTest(available=available), self.assertLogs(
                "ingestion.index_pe", level="INFO"
            ) as logs:
                result, requested, persist = self.run_refresh(
                    fetch, sessions={NOW.date(): (True, None)})
            self.assertTrue(result)
            self.assertEqual(requested.call_count, 6)
            for call in persist.call_args_list:
                dates = {o.trade_date for o in call.args[2]}
                self.assertEqual(NOW.date() in dates, available)
                self.assertIsNone(call.args[4])
            self.assertTrue(all("calendar-skipped=0" in message for message in logs.output))
            self.assertTrue(all(f"missing404={0 if available else 1}" in message
                                for message in logs.output))

    def test_all_404_is_failure_not_empty_success_even_with_existing_history(self):
        with self.assertLogs("ingestion.index_pe", level="ERROR"):
            result, requested, persist = self.run_refresh(lambda _url: None)
        self.assertFalse(result)
        self.assertEqual(requested.call_count, 6)
        for call in persist.call_args_list:
            self.assertEqual(call.args[2], [])
            self.assertIn("No usable official daily observations", call.args[4])

    def test_partial_provider_failure_does_not_prevent_other_index_success(self):
        def fetch(url):
            if url_parts(url)[0] == "NIFTY50":
                raise pe.CircuitOpen("HTTP 403")
            return self.observations(url)
        with self.assertLogs("ingestion.index_pe", level="ERROR"):
            result, requested, persist = self.run_refresh(fetch)
        self.assertFalse(result)
        self.assertEqual(requested.call_count, 4)
        nifty, sensex = [call.args for call in persist.call_args_list]
        self.assertEqual(nifty[1:3], ("NIFTY50", []))
        self.assertIn("403", nifty[4])
        self.assertEqual(sensex[1], "SENSEX")
        self.assertEqual(len(sensex[2]), 3)
        self.assertIsNone(sensex[4])

    def test_repeated_network_or_bad_html_failures_stop_without_hammering_year(self):
        for failure in (pe.ProviderError("network exhausted"), "<html>blocked</html>"):
            def fetch(_url):
                if isinstance(failure, Exception):
                    raise failure
                return failure
            with self.subTest(failure=failure), self.assertLogs("ingestion.index_pe", level="ERROR"):
                result, requested, persist = self.run_refresh(fetch, start=date(2025, 12, 13))
            self.assertFalse(result)
            self.assertEqual(requested.call_count, 2 * pe.MAX_CONSECUTIVE_FAILURES)
            self.assertTrue(all("Circuit stopped coverage" in call.args[4]
                                for call in persist.call_args_list))

    def test_valid_na_is_persisted_but_bad_value_makes_refresh_explicitly_partial(self):
        def fetch(url):
            code, day = url_parts(url)
            return report(code, day, "-" if day == DAY else "NaN")
        with self.assertLogs("ingestion.index_pe", level="ERROR"):
            result, _, persist = self.run_refresh(fetch)
        self.assertFalse(result)
        for call in persist.call_args_list:
            self.assertEqual(len(call.args[2]), 1)
            self.assertIsNone(call.args[2][0].pe)
            self.assertIn("unavailable (-)", call.args[2][0].unavailable_reason)
            self.assertIn("malformed reported P/E", call.args[4])

    def test_bad_close_is_partial_failure_not_a_new_legacy_null_observation(self):
        def fetch(url):
            code, day = url_parts(url)
            return report(code, day, value="-", close=CLOSES[code] if day == DAY else "NA")
        with self.assertLogs("ingestion.index_pe", level="ERROR"):
            result, _, persist = self.run_refresh(fetch)
        self.assertFalse(result)
        for call in persist.call_args_list:
            rows = call.args[2]
            self.assertEqual([o.trade_date for o in rows], [DAY])
            self.assertEqual(rows[0].close, Decimal(CLOSES[call.args[1]]))
            self.assertIsNone(rows[0].pe)
            self.assertIn("malformed reported close", call.args[4])

    def test_database_write_failure_records_error_and_other_index_is_attempted(self):
        with self.assertLogs("ingestion.index_pe", level="ERROR"):
            result, requested, persist = self.run_refresh(
                self.observations, persist_effect=[RuntimeError("write rejected"), None, None])
        self.assertFalse(result)
        self.assertEqual(requested.call_count, 6)
        calls = [call.args for call in persist.call_args_list]
        self.assertEqual(calls[1][1:3], ("NIFTY50", []))
        self.assertIn("write rejected", calls[1][4])
        self.assertEqual(calls[2][1], "SENSEX")


class CliIntegrationTests(unittest.TestCase):
    def run_command(self, *, pe_ok=True, empty=False, membership_ok=True, **overrides):
        args = dict(market="india", limit=None, test_sample=False, sectors=None,
                    symbols="STAGE2", include_index_members=True, missing=False,
                    force=False, earnings_window_days=None, backfill_history=False)
        args.update(overrides)
        selected = [] if empty else [{"symbol": "INDEX", "is_fno": True}]
        with ExitStack() as stack:
            for target, options in [
                ("cli.db.get_connection", {"return_value": MagicMock()}),
                ("cli.db.require_index_fundamentals_schema", {}),
                ("cli.index_membership.refresh", {"return_value": membership_ok}),
                ("cli._fundamentals_universe", {"return_value": selected}),
                ("cli._index_member_symbols", {"return_value": {"INDEX"}}),
                ("cli.db.seed_tickers", {}),
                ("cli.fetch.fetch_market_caps", {"return_value": {"INDEX": 100}}),
                ("cli._process_symbol_fundamentals", {"return_value": {}}),
                ("cli._progress_reporter", {}),
                ("cli.Config.FUNDAMENTALS_THREADS", {"new": 1}),
            ]:
                stack.enter_context(patch(target, **options))
            refresh = stack.enter_context(patch("cli.index_pe.refresh", return_value=pe_ok))
            result = cli.cmd_ingest_fundamentals(SimpleNamespace(**args))
        return result, refresh

    def test_normal_worker_job_refreshes_pe_and_failure_sets_cli_exit(self):
        for success in (True, False):
            result, refresh = self.run_command(pe_ok=success)
            self.assertEqual(result, 0 if success else 1)
            refresh.assert_called_once_with(unittest.mock.ANY, backfill=False)

    def test_empty_stage2_selection_still_refreshes_pe_before_existing_member_validation(self):
        with self.assertLogs("ingestion", level="ERROR"):
            result, refresh = self.run_command(empty=True, symbols=None)
        self.assertEqual(result, 1)
        refresh.assert_called_once()

    def test_membership_failure_still_attempts_independent_pe_path(self):
        result, refresh = self.run_command(membership_ok=False)
        self.assertEqual(result, 1)
        refresh.assert_called_once()

    def test_all_scoped_legacy_and_us_workflows_never_require_pe_schema_or_http(self):
        scopes = [
            {"symbols": "EXPLICIT", "include_index_members": False},
            {"symbols": None, "include_index_members": False},
            {"limit": 1}, {"sectors": "1"}, {"test_sample": True},
            {"market": "us"},
        ]
        for scope in scopes:
            with self.subTest(scope=scope):
                result, refresh = self.run_command(**scope)
                self.assertEqual(result, 0)
                refresh.assert_not_called()

    def test_explicit_worker_history_backfill_passes_through_without_force_expansion(self):
        result, refresh = self.run_command(backfill_history=True)
        self.assertEqual(result, 0)
        refresh.assert_called_once_with(unittest.mock.ANY, backfill=True)
        _, refresh = self.run_command(force=True)
        refresh.assert_called_once_with(unittest.mock.ANY, backfill=False)


if __name__ == "__main__":
    unittest.main()
