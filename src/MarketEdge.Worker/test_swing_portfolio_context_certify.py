"""Use a disposable local SQL Server database for the optional integration tests."""

import copy
from contextlib import closing
from datetime import date, timedelta
import json
import os
import unittest

import pyodbc

from swing_portfolio_context_certify import run, _parameters


_CONNECTION = os.getenv("SWING_CONTEXT_TEST_SQL")
_SESSION = date(2024, 7, 2)


class SwingPortfolioContextInputTests(unittest.TestCase):
    def test_requires_utc_whole_seconds_and_integer_ids(self):
        manifest = {
            "market": "us", "sessionDate": _SESSION.isoformat(),
            "exchangeCloseUtc": "2024-07-02T20:00:00Z", "barsFinalizedUtc": "2024-07-02T20:10:00Z",
            "cutoffUtc": "2024-07-03T01:00:00Z", "stage2RunId": 1, "technicalRunId": 2, "fundamentalRunId": 3,
        }
        self.assertEqual(_parameters(manifest)[1], _SESSION)
        with self.assertRaises(ValueError):
            _parameters({**manifest, "stage2RunId": True})
        with self.assertRaises(ValueError):
            _parameters({**manifest, "cutoffUtc": "2024-07-03T01:00:00-04:00"})


@unittest.skipUnless(_CONNECTION, "requires a disposable Swing SQL Server database")
class SwingPortfolioContextSqlTests(unittest.TestCase):
    def test_available_intraday_context_keeps_candidates_with_incomplete_daily_bars(self):
        with pyodbc.connect(_CONNECTION, autocommit=False) as connection:
            with closing(connection.cursor()) as cursor:
                db = cursor.execute("SELECT DB_NAME()").fetchval()
                if not db.startswith("MarketEdge_SwingContextTest_"):
                    self.fail("refusing to write anywhere except a disposable Swing test database")
                try:
                    self.seed(cursor)
                    cursor.execute("UPDATE dbo.USTechnicalScannerResults SET CreatedAt = '2024-07-02T19:45:00'")
                    cursor.execute("DELETE dbo.USBars1D WHERE Ticker = 'TECH' AND BarDate = ?", _SESSION)
                    call = "EXEC dbo.SwingPortfolioContextAvailable 'us', ?, ?"
                    context = cursor.execute(call, _SESSION, "2024-07-02T19:50:00").fetchone()
                    self.assertTrue(context.Ready)
                    self.assertIsNone(context.Blocker)
                    later = cursor.execute(call, _SESSION, "2024-07-02T19:51:00").fetchone()
                    self.assertEqual(context.SourceDigest, later.SourceDigest)
                    candidates = json.loads(context.Payload)["candidates"]
                    self.assertEqual(["BOTH", "STALE", "TECH"], [item["Ticker"] for item in candidates])
                    self.assertEqual("2024-W26", candidates[0]["Stage2"]["WeekNumber"])
                    stage = candidates[0]["Stage2"]
                    self.assertEqual((stage["Quadrant"], stage["ADClassification"], stage["ADRatio"], stage["Classification"]),
                                     ("leading", "neutral", 0.52, "reentry"))
                    self.assertNotIn("ADClassification", candidates[2]["Stage2"])  # SQL omits NULLs.
                    cursor.execute("UPDATE dbo.USStageAnalysisResults SET ADClassification='accumulating', ADRatio=0.73 WHERE Symbol='BOTH'")
                    changed = cursor.execute(call, _SESSION, "2024-07-02T19:51:00").fetchone()
                    self.assertNotEqual(context.SourceDigest, changed.SourceDigest)
                    self.assertEqual(_SESSION.isoformat(), candidates[0]["Bars"][-1]["BarDate"])
                    self.assertEqual("long", candidates[1]["Fundamental"]["Side"],
                                     "An active idea need not be refreshed today")
                    self.assertLess(candidates[2]["Bars"][-1]["BarDate"], _SESSION.isoformat())
                    self.assertNotIn("Fundamental", candidates[0], "Later data must remain outside the cutoff")
                    self.assertEqual(cursor.execute("SELECT COUNT(*) FROM dbo.SwingPortfolioContextCertification").fetchval(), 0)
                finally:
                    connection.rollback()

    def test_certification_and_projection_fail_closed(self):
        with pyodbc.connect(_CONNECTION, autocommit=False) as connection:
            with closing(connection.cursor()) as cursor:
                db = cursor.execute("SELECT DB_NAME()").fetchval()
            if not db.startswith("MarketEdge_SwingContextTest_"):
                self.fail("refusing to write anywhere except a disposable Swing test database")

            def read():
                with closing(connection.cursor()) as cursor:
                    return cursor.execute("EXEC dbo.SwingPortfolioContextRead 'us', ?", _SESSION).fetchone()

            try:
                # This fixture is isolated from other test sessions and never uses existing data.
                with closing(connection.cursor()) as cursor:
                    manifest = self.seed(cursor)
                connection.commit()
                verify = lambda mode, proof: run(connection, db, {**manifest, "proof": proof}, mode)
                self.assertEqual(tuple(read())[:2], (False, "session_not_certified"))
                summary = verify("preview", {"additionalBarTickers": ["NOTSTAGE"]})["snapshot"]
                self.assertEqual(summary["stage2RunId"], manifest["stage2RunId"])
                self.assertEqual(summary["stage2Week"], "2024-W26")
                proof = {
                    "version": "swing-certification/v1", "calendarRef": "synthetic/calendar",
                    "barFinalizerRef": "synthetic/bars", "stage2CoverageRef": "synthetic/stage",
                    "technicalCoverageRef": "synthetic/scanners", "fundamentalCoverageRef": "synthetic/fundamentals",
                    "sourceDigest": summary["sourceDigest"], "finalizedBarUniverseDigest": summary["barUniverseDigest"],
                    "fundamentalUniverseDigest": summary["universeDigest"], "additionalBarTickers": ["NOTSTAGE"],
                    "fundamentalHitCount": summary["fundamentalHitCount"],
                    "fundamentalHitDigest": summary["fundamentalHitDigest"],
                    "technicalScanners": [{**scanner, "completedUniverseDigest": summary["universeDigest"]}
                                          for scanner in summary["scanners"]],
                }
                missing = copy.deepcopy(proof)
                missing["technicalScanners"].pop()
                with self.assertRaisesRegex(pyodbc.Error, "Every enabled long technical scanner"):
                    verify("verify", missing)
                connection.rollback()
                self.assertFalse(verify("verify", proof)["imported"])
                self.assertEqual(tuple(read())[:2], (False, "session_not_certified"))
                self.assertTrue(verify("apply", proof)["imported"])
                published = read()
                self.assertTrue(published.Ready)
                payload = json.loads(published.Payload)
                self.assertEqual([row["Ticker"] for row in payload["candidates"]], ["BOTH", "FUND", "TECH"])
                tech = payload["candidates"][-1]
                self.assertEqual(len(tech["Bars"]), 200)
                self.assertEqual(tech["Bars"][-1]["BarDate"], _SESSION.isoformat())
                self.assertEqual(tech["ScannerMatches"][0]["SampleCount"], 1)
                self.assertEqual(len(payload["candidates"][1].get("ScannerMatches", [])), 0)
                self.assertEqual({bar["Ticker"] for bar in payload["additionalCloses"]},
                                 {"ZERO", "NOTSTAGE", "STALE"})
                with closing(connection.cursor()) as cursor:
                    self.add_job(cursor, "stage2_analysis", "2024-W27",
                                 "2024-07-07T01:00:00", "2024-07-07T01:30:00")
                self.assertTrue(read().Ready, "A later weekly run must not invalidate prior evidence")
                with closing(connection.cursor()) as cursor:
                    cursor.execute("UPDATE dbo.USBars1D SET Volume = 1200 WHERE Ticker = 'TECH' AND BarDate = ?", _SESSION)
                changed = read()
                self.assertEqual(tuple(changed)[:2], (False, "certified_source_changed"))
                self.assertIsNone(changed.Payload)
            finally:
                connection.rollback()
                with closing(connection.cursor()) as cursor:
                    self.cleanup(cursor)
                connection.commit()

    def test_preview_requires_latest_stage2_at_cutoff_and_post_finalization_scans(self):
        with pyodbc.connect(_CONNECTION, autocommit=False) as connection:
            with closing(connection.cursor()) as cursor:
                db = cursor.execute("SELECT DB_NAME()").fetchval()
            if not db.startswith("MarketEdge_SwingContextTest_"):
                self.fail("refusing to write anywhere except a disposable Swing test database")
            try:
                with closing(connection.cursor()) as cursor:
                    manifest = self.seed(cursor)
                    older = self.add_job(cursor, "stage2_analysis", "2024-W25",
                                         "2024-06-22T23:00:00", "2024-06-22T23:30:00")
                    early_scan = self.add_job(cursor, "scanner", "2024-W27",
                                              "2024-07-02T19:55:00", "2024-07-02T20:15:00")
                    early_fundamentals = self.add_job(cursor, "fundamentals", "2024-W27",
                                                      "2024-07-02T20:05:00", "2024-07-02T20:25:00")
                for override, blocker in (
                    ({"stage2RunId": older}, "stage2_run_not_latest_at_cutoff"),
                    ({"technicalRunId": early_scan}, "completed_source_runs_required"),
                    ({"fundamentalRunId": early_fundamentals}, "completed_source_runs_required"),
                ):
                    with self.subTest(override=override):
                        result = run(connection, db, {**manifest, **override}, "preview")
                        self.assertFalse(result["readyToReconcile"])
                        self.assertEqual(result["blocker"], blocker)
                        self.assertIsNone(result["snapshot"])
            finally:
                connection.rollback()

    @staticmethod
    def cleanup(cursor):
        cursor.execute("""
            DELETE dbo.SwingPortfolioContextCertification WHERE Market='us' AND SessionDate='2024-07-02';
            DELETE dbo.USBreakouts; DELETE dbo.USTechnicalScannerResults; DELETE dbo.USFundamentalIdeas;
            DELETE dbo.USStageAnalysisResults; DELETE dbo.USBars1D; DELETE dbo.USTickers; DELETE dbo.JobRuns;
        """)

    @staticmethod
    def add_job(cursor, job, week, start, end):
        return cursor.execute("""
            INSERT dbo.JobRuns (JobType, Market, WeekNumber, Status, StartedAt, CompletedAt)
            OUTPUT INSERTED.Id VALUES (?, 'us', ?, 'completed', ?, ?)
        """, job, week, start, end).fetchval()

    @classmethod
    def seed(cls, cursor):
        runs = [cls.add_job(cursor, *job) for job in (
            ("stage2_analysis", "2024-W26", "2024-06-29T23:00:00", "2024-06-29T23:30:00"),
            ("scanner", "2024-W27", "2024-07-02T20:40:00", "2024-07-02T20:50:00"),
            ("fundamentals", "2024-W27", "2024-07-02T20:40:00", "2024-07-02T21:00:00"),
        )]

        for ticker in ("BOTH", "FUND", "TECH", "ZERO", "NOTSTAGE", "STALE"):
            cursor.execute("INSERT dbo.USTickers (Ticker) VALUES (?)", ticker)
            cursor.execute("""
                INSERT dbo.USStageAnalysisResults (RunId, WeekNumber, Symbol, CompanyName, SectorId, SectorName, IsStage2)
                VALUES (?, '2024-W26', ?, ?, 1, 'Sector', ?)
            """, runs[0], ticker, ticker, ticker != "NOTSTAGE")
            n = 205 if ticker == "TECH" else 10
            cursor.executemany("""
                INSERT dbo.USBars1D (Ticker, BarDate, [Open], [High], [Low], [Close], Volume)
                VALUES (?, ?, 10, 11, 9, 10, 1000)
            """, [(ticker, _SESSION - timedelta(days=i)) for i in range(-1, n)])
        cursor.execute("""UPDATE dbo.USStageAnalysisResults SET Quadrant='leading', ADClassification='neutral',
                       ADRatio=0.52, Classification='reentry' WHERE Symbol='BOTH' AND RunId=?""", runs[0])
        for ticker in ("BOTH", "TECH", "NOTSTAGE"):
            cursor.execute("""
                INSERT dbo.USTechnicalScannerResults (RunId, ScannerName, ScanDate, Symbol, CreatedAt)
                VALUES (?, 'US_SETUP', ?, ?, '2024-07-02T20:45:00')
            """, runs[1], _SESSION, ticker)
        for ticker in ("BOTH", "FUND", "NOTSTAGE", "STALE"):
            updated = "2024-07-01T20:45:00" if ticker == "STALE" else "2024-07-02T20:45:00"
            cursor.execute("""
                INSERT dbo.USFundamentalIdeas (Ticker, EarningsDate, ConfidenceRationaleJson, CapturedAt, UpdatedAt)
                VALUES (?, '2024-07-01', '{"side":"long"}', ?, ?)
            """, ticker, updated, updated)
        for exit_at in ("2024-07-02T20:00:00", "2024-07-03T19:00:00"):
            cursor.execute("""
                INSERT dbo.USBreakouts (Ticker, TradeType, Direction, Status, EntryScanner, EntryAt, EntryPrice, ExitAt, PnLPct)
                VALUES ('TECH', 'swing', 'long', 'closed', 'US_SETUP', '2024-07-01T15:00:00', 10, ?, 5)
            """, exit_at)
        return {
            "market": "us", "sessionDate": _SESSION.isoformat(),
            "exchangeCloseUtc": "2024-07-02T20:00:00Z", "barsFinalizedUtc": "2024-07-02T20:10:00Z",
            "cutoffUtc": "2024-07-03T01:00:00Z", "stage2RunId": runs[0],
            "technicalRunId": runs[1], "fundamentalRunId": runs[2],
        }
