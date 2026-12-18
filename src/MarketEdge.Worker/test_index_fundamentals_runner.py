import unittest
from unittest.mock import MagicMock, patch

from ingestion_runner import _build_args, run_fundamentals_job


class IndexFundamentalsRunnerTests(unittest.TestCase):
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

    def test_normal_india_stage2_job_includes_index_members_even_without_stage2_symbols(self):
        for rows in ([], [{"symbol": "STAGE2"}]):
            with self.subTest(rows=rows):
                call = self.run_job(members=rows)
                self.assertIsNotNone(call)
                self.assertTrue(call.args[4]["includeIndexMembers"])
                self.assertEqual(call.args[4]["symbols"], [r["symbol"] for r in rows])

    def test_user_explicit_symbols_us_and_full_market_do_not_expand_scope(self):
        explicit = self.run_job(symbols=["ONLY"])
        self.assertNotIn("includeIndexMembers", explicit.args[4])
        self.assertEqual(explicit.args[4]["symbols"], ["ONLY"])
        self.assertTrue(explicit.args[4]["force"])
        us = self.run_job(market="us", members=[{"symbol": "US"}])
        self.assertFalse(us.args[4]["includeIndexMembers"])
        self.assertIsNone(self.run_job(market="us"))
        full = self.run_job(universe="all", members=[{"symbol": "ALL"}])
        self.assertNotIn("includeIndexMembers", full.args[4])
        self.assertTrue(full.args[4]["force"])

    def test_cli_flag_is_limited_to_india_fundamentals(self):
        for market, step, expected in (("india", "fundamentals", True),
                                       ("us", "fundamentals", False),
                                       ("india", "bars", False)):
            args = _build_args("cli.py", step, market, {"includeIndexMembers": True})
            self.assertEqual("--include-index-members" in args, expected)


if __name__ == "__main__":
    unittest.main()
