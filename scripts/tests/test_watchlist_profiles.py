"""Secret-free offline provisioning contract. Does not read the paired pilot."""
import importlib.util
from pathlib import Path
import tomllib
import unittest
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("watchlist_profile", ROOT / "scripts/local-claw-swing/watchlist_profile.py")
profiles = importlib.util.module_from_spec(spec)
spec.loader.exec_module(profiles)


class WatchlistProfileTests(unittest.TestCase):
    def test_exact_paired_scope_and_separate_settings_child(self):
        for market in profiles.MARKETS:
            for settings in (False, True):
                c = tomllib.loads(profiles.render(market, "paired-interactive", True, settings))
                alias = market+"_swing_paired_interactive"
                p = f"marketedge_{market}_paper"
                tools = [p+"__"+n for n in (profiles.READ, profiles.FORCE, profiles.PREPARE, profiles.ADD)]
                risk = c["risk_profiles"][alias]
                self.assertEqual(risk["level"], "supervised")
                self.assertEqual(risk["always_ask"], tools[1:])
                self.assertEqual(risk["allowed_tools"], risk["auto_approve"][:1]+risk["always_ask"]+risk["auto_approve"][1:])
                self.assertEqual(risk["auto_approve"], [tools[0]]+([f"marketedge_{market}_settings__telegram_get_settings"] if settings else []))
                self.assertEqual(c["agents"][alias]["mcp_bundles"], [p])
                self.assertEqual(c["agents"][alias]["channels"], [])
                self.assertEqual(c["agents"][alias]["delegates"], [])
                self.assertEqual(c["agents"][alias]["cron_jobs"], [])
                self.assertEqual(c["agents"]["default"]["mcp_bundles"], [])
                self.assertTrue(c["risk_profiles"]["no_tools"]["deny_all_tools"])
                self.assertFalse(c["scheduler"]["enabled"])
                self.assertTrue(c["gateway"]["require_pairing"])
                self.assertEqual(c["gateway"]["host"], "127.0.0.1")
                servers = c["mcp"]["servers"]
                self.assertEqual([s["name"] for s in servers], c["mcp_bundles"][p]["servers"])
                self.assertEqual(servers[0]["args"], ["paper-paired-mcp"])
                binding = {"MARKETEDGE_PAPER_MARKET": market, "MARKETEDGE_PAPER_PORTFOLIO_ID": profiles.PORTFOLIOS[market]}
                self.assertEqual(servers[0]["env"], {**binding, profiles.INTERACTIVE: "1"})
                if settings:
                    self.assertEqual(servers[1]["args"], ["paper-telegram-settings-mcp"])
                    self.assertEqual(servers[1]["env"], binding)

    def test_restricted_children_never_admit_paired_writes(self):
        for market in profiles.MARKETS:
            for profile in set(profiles.PROFILES)-{"paired-interactive"}:
                c = tomllib.loads(profiles.render(market, profile))
                p = f"marketedge_{market}_paper"
                prefix = p+"__"
                r = c["risk_profiles"][market+"_swing_"+profile.replace("-", "_")]
                self.assertTrue(all(prefix+n in r["excluded_tools"] and prefix+n not in r["allowed_tools"]
                                    for n in profiles.PRIVILEGED))
                self.assertEqual(r["auto_approve"], [prefix+profiles.READ])
                server, = c["mcp"]["servers"]
                self.assertEqual(server["args"], ["paper-mcp"])
                self.assertNotIn(profiles.INTERACTIVE, server["env"])
                if profile in ("status", "scheduled", "telegram"):
                    self.assertNotIn(profiles.PREVIEW, server["env"])
                    self.assertEqual(r["allowed_tools"], [prefix+profiles.READ])
                else:
                    self.assertEqual(r["always_ask"], [prefix+profiles.FORCE])

    def test_no_implicit_authority_or_overwrite(self):
        for args in [("india","paired-interactive",False), ("us","telegram",True),
                     ("us","scheduled",False,True), ("all","status",False)]:
            with self.assertRaises(ValueError):
                profiles.render(*args)
        directory=ROOT/"artifacts"
        directory.mkdir(exist_ok=True)
        path=directory/("profile-check-"+uuid4().hex+".toml")
        try:
            profiles.write_new(path, "india", "status", False)
            before=path.read_bytes()
            with self.assertRaises(FileExistsError):
                profiles.write_new(path, "india", "paired-interactive", True)
            self.assertEqual(path.read_bytes(), before)
        finally:
            path.unlink(missing_ok=True)


if __name__ == "__main__":
    unittest.main()
