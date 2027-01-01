import unittest
from unittest.mock import MagicMock, patch

from ingestion_runner import run_fundamentals_job


class FundamentalsRunnerTests(unittest.TestCase):
    def run_job(self, market="india", symbols=None, members=None, universe="stage2"):
        payload = {"market": market, "runId": 42, "universe": universe}
        if symbols is not None:
            payload["symbols"] = symbols
        with patch("ingestion_runner.get_connection", return_value=MagicMock()), \
                patch("ingestion_runner.update_job_status"), \
                patch("ingestion_runner.StageTracker"), \
                patch("ingestion_runner._resolve_cli", return_value="C:\\code\\cli.py"), \
                patch("scanners.runner.load_universe", return_value=members or []), \
                patch("ingestion_runner._run_steps", return_value=False) as steps:
            run_fundamentals_job(payload)
            return steps.call_args

    def test_empty_india_selection_never_triggers_a_full_refresh(self):
        self.assertIsNone(self.run_job())
        call = self.run_job(members=[{"symbol": "STAGE2"}])
        self.assertEqual(call.args[4]["symbols"], ["STAGE2"])

    def test_user_explicit_symbols_us_and_full_market_do_not_expand_scope(self):
        explicit = self.run_job(symbols=["ONLY"])
        self.assertEqual(explicit.args[4]["symbols"], ["ONLY"])
        self.assertTrue(explicit.args[4]["force"])
        us = self.run_job(market="us", members=[{"symbol": "US"}])
        self.assertEqual(us.args[4]["symbols"], ["US"])
        self.assertIsNone(self.run_job(market="us"))
        full = self.run_job(universe="all", members=[{"symbol": "ALL"}])
        self.assertTrue(full.args[4]["force"])

    def test_retired_messages_cannot_start_stage2(self):
        import worker
        with patch("worker.get_connection") as connect, self.assertLogs(level="WARNING"):
            worker.process_message('{"jobType":"options_analysis","market":"india","runId":42}')
            worker.process_message('{"jobType":"options_strangle","market":"india","runId":43}')
        connect.assert_not_called()


class ScannerDeliveryTests(unittest.TestCase):
    def test_unclaimed_redelivery_stops_before_market_data_or_breakouts(self):
        from scanners.runner import run_scanner_job
        conn = MagicMock()
        conn.cursor.return_value.execute.return_value.fetchone.return_value = None
        with patch("scanners.runner.get_connection", return_value=conn), \
                patch("scanners.runner.load_universe") as load, \
                patch("scanners.runner.update_job_status") as update, \
                self.assertLogs("scanners.runner", level="WARNING"):
            run_scanner_job({"market": "us", "runId": 42})
        load.assert_not_called()
        update.assert_not_called()
        conn.close.assert_called_once()


if __name__ == "__main__":
    unittest.main()
