"""Offline fixtures for the public nightly pricing refresh."""
import unittest
from datetime import date, datetime, timezone
from decimal import Decimal
from unittest.mock import MagicMock, patch

import index_pe as pe
import index_pricing as pricing

DAY = date(2026, 12, 15)
PUBLISHED = date(2026, 12, 9)
URL = pricing.RELEASES + "?prid=64155"
LIST = """<table>
<tr><td class="tableheader"><b>Dec 10, 2026</b></td></tr>
<tr><td><a href="BS_PressReleaseDisplay.aspx?prid=64156">Variable Rate Repo Auction Result</a></td></tr>
<tr><td class="tableheader"><b>Dec 09, 2026</b></td></tr>
<tr><td><a href="BS_PressReleaseDisplay.aspx?prid=64155">91-Day, 182-Day and 364-Day T-Bill Auction Result: Cut-off</a></td></tr>
</table>"""
RELEASE = """<table>
<tr><td class="tableheader"><b> Date : Dec 09, 2026</b></td></tr>
<tr><td class="tableheader"><b>91-Day, 182-Day and 364-Day T-Bill Auction Result: Cut-off</b></td></tr>
<tr><td><table>
<tr><td>&nbsp;</td><td>T-Bill</td><td>91-Day</td><td>182-Day</td><td>364-Day</td></tr>
<tr><td>II.</td><td>Cut-off Price (₹) and Implicit Yield at Cut-Off Price</td>
<td>98.4911 <br> (YTM: 6.1449%) </td><td>96.7912 (YTM: 6.6486%)</td><td>93.6950 (YTM: 6.7478%)</td></tr>
</table></td></tr></table>"""
REPORTS = {
    "NIFTY50": "Index Name,Index Date,P/E,Closing Index Value,Div Yield\nNifty 50,15-12-2026,21,26000,1.32\n",
    "SENSEX": "Date,Index Code,Index ID,Index Name,P/E,Close,Div Yield\n12/15/2026,SENSEX,1,BSE SENSEX,-,84000,.89\n",
}


class PublicPricingTests(unittest.TestCase):
    def test_discovery_only_accepts_recent_unambiguous_official_links(self):
        self.assertEqual(pricing.discover_release(LIST, DAY), (PUBLISHED, URL))
        for listing in (LIST.replace("BS_Press", "https://other.test/BS_Press"),
                        LIST.replace("64155", "64155&other=1"), LIST + LIST,
                        LIST.replace("Dec 09", "Dec 16"), LIST.replace("Dec 09", "Nov 30"),
                        LIST.replace("Cut-off", "Full Result")):
            with self.subTest(listing=listing), self.assertRaises(ValueError):
                pricing.discover_release(listing, DAY)

    def test_release_must_match_date_tenor_units_and_implied_act365_yield(self):
        self.assertEqual(pricing.parse_release(RELEASE, PUBLISHED), Decimal("6.1449"))
        for before, after in (("Dec 09", "Dec 10"), (">91-Day</td>", ">182-Day</td>"),
                              ("Cut-off Price", "Weighted Average Price"), ("6.1449%", "6.1449"),
                              ("YTM:", "Rate:"), ("98.4911", "96.7912"), ("6.1449", "6.6486")):
            with self.subTest(before=before), self.assertRaises(ValueError):
                pricing.parse_release(RELEASE.replace(before, after), PUBLISHED)

    def test_missing_and_invalid_dividend_do_not_discard_close_or_pe_and_zero_is_explicit(self):
        without_last = REPORTS["NIFTY50"].replace(",Div Yield", "").replace(",1.32", "")
        self.assertEqual(pe._parse_valuation(without_last, "NIFTY50", DAY, today=DAY),
                         (Decimal("21"), None, Decimal("26000"), None))
        for raw in ("-", "NA", "", "NaN", "5%", "-1", "101", "0.1234567", "0"):
            result = pe._parse_valuation(REPORTS["NIFTY50"].replace("1.32", raw), "NIFTY50", DAY, today=DAY)
            self.assertEqual(result[:3], (Decimal("21"), None, Decimal("26000")))
            self.assertEqual(result[3], Decimal(0) if raw == "0" else None)

    def test_nightly_job_appends_exact_index_yields_and_rate_with_real_capture_times(self):
        pages = {pe.archive_url(code, DAY): report for code, report in REPORTS.items()}
        pages.update({pricing.RELEASES: LIST, URL: RELEASE})
        clock = datetime(2026, 12, 15, 13, tzinfo=timezone.utc)
        conn = MagicMock()
        conn.cursor.return_value.nextset.return_value = None
        for unavailable in (False, True):
            with self.subTest(unavailable=unavailable), patch("index_pe._require_schema"), patch(
                "index_pe._read_scope", return_value=(DAY, {})
            ), patch("index_pe._persist") as pe_write, patch(
                "index_pe._ArchiveClient.fetch", side_effect=pages.__getitem__
            ), patch("index_pe.requests.Session"), self.assertLogs("ingestion", level="INFO"):
                conn.reset_mock()
                conn.cursor.return_value.execute.side_effect = RuntimeError("table missing") if unavailable else None
                before = datetime.now(timezone.utc).replace(tzinfo=None)
                self.assertTrue(pe.refresh(conn, now=clock))
                self.assertEqual(pe_write.call_count, 2)
                if unavailable:
                    self.assertEqual(conn.rollback.call_count, 3)
                    continue
                calls = [call.args for call in conn.cursor.return_value.execute.call_args_list]
                self.assertEqual([(c[1], c[2], c[4]) for c in calls],
                                 [("NIFTY50", DAY, "1.32"), ("SENSEX", DAY, "0.89"), ("INR91D", PUBLISHED, "6.1449")])
                self.assertEqual(calls[-1][5], URL)
                self.assertTrue(all(c[3] >= before for c in calls))
                for capture, valuation in zip(calls, pe_write.call_args_list):
                    self.assertEqual(capture[3], valuation.args[2][0].captured_at)


if __name__ == "__main__":
    unittest.main()
