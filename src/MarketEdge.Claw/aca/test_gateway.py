import errno
from datetime import datetime, timedelta, timezone
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import tomllib
import unittest
from unittest.mock import patch
from zoneinfo import ZoneInfo

sys.path.insert(0, str(Path(__file__).resolve().parent))
import gateway


class PaperGatewayTests(unittest.TestCase):
    def test_native_cron_owner_settings_survive_restart(self):
        with patch.dict(os.environ, {"MARKETEDGE_ACA_STORAGE": "replica-local",
                                     "MARKETEDGE_NATIVE_CRON": "1",
                                     "CONTAINER_APP_NAME": "market-edge-claw-01"}):
            with tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                path = root / "config.toml"
                config = gateway.template().replace("[scheduler]\nenabled = true",
                                                    "[scheduler]\nenabled = false\n"
                                                    "max_run_history = 50").replace("catch_up_on_startup = false",
                                                                                  "catch_up_on_startup = true")
                path.write_text(config)
                path.chmod(0o600)
                gateway.init_state(root, require_existing=True)
                self.assertEqual(path.read_text(), config)
                path.write_text(config.replace("enabled = false", 'enabled = "false"'))
                with self.assertRaisesRegex(ValueError, "scheduler enabled"):
                    gateway.init_state(root, require_existing=True)

    def test_native_paper_jobs_have_only_two_fixed_weekday_triggers_per_market(self):
        with patch.dict(os.environ, {"MARKETEDGE_ACA_STORAGE": "replica-local",
                                     "MARKETEDGE_NATIVE_CRON": "1",
                                     "CONTAINER_APP_NAME": "market-edge-claw-01"}):
            config = tomllib.loads(gateway.template())
            self.assertFalse(config["scheduler"]["catch_up_on_startup"])
            for market, zone, morning, afternoon in (
                ("india", "Asia/Kolkata", "45 9 * * 1-5", "0 15 * * 1-5"),
                ("us", "America/New_York", "0 10 * * 1-5", "30 15 * * 1-5"),
            ):
                jobs = config["agents"][market + "_swing"]["cron_jobs"]
                self.assertEqual(jobs, [market + "_watchlist", market + "_paper_morning",
                                        market + "_paper_afternoon"])
                for slot, expression in (("morning", morning), ("afternoon", afternoon)):
                    job = config["cron"][market + "_paper_" + slot]
                    self.assertEqual(job["schedule"], {"kind": "cron", "expr": expression, "tz": zone})
                    self.assertEqual(job["command"], "marketedge-cron " + market + " paper")
                    minute, hour, *_ = expression.split()
                    for month in (1, 7):
                        at = datetime(2026, month, 5, int(hour), int(minute), tzinfo=ZoneInfo(zone))
                        opened = at.replace(hour=9, minute=15 if market == "india" else 30)
                        closed = at.replace(hour=15 if market == "india" else 16, minute=30 if market == "india" else 0)
                        self.assertEqual(at, opened + timedelta(minutes=30) if slot == "morning"
                                         else closed - timedelta(minutes=30))
                        if market == "us":
                            utc = at.astimezone(timezone.utc)
                            expected_hour = (15 if slot == "morning" else 20) - (month == 7)
                            self.assertEqual((utc.hour, utc.minute), (expected_hour, int(minute)))
                self.assertNotIn(market + "_paper", config["cron"])
            self.assertEqual(len(config["cron"]), 6)

    def test_non_native_scheduler_policy_cannot_be_changed(self):
        with patch.dict(os.environ, {"MARKETEDGE_NATIVE_CRON": "0"}):
            with tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                path = root / "config.toml"
                path.write_text(gateway.template().replace("[scheduler]\nenabled = false",
                                                          "[scheduler]\nenabled = true"))
                path.chmod(0o600)
                with self.assertRaisesRegex(ValueError, "gateway/scheduler policy"):
                    gateway.init_state(root, require_existing=True)

    @unittest.skipUnless(os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local", "ACA identity mode")
    def test_identity_is_not_inherited_by_other_mcp_commands(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            path = root / "config.toml"
            path.write_text(gateway.template().replace(f'command = "{gateway.PYTHON}"', 'command = "/other"', 1))
            path.chmod(0o600)
            with self.assertRaisesRegex(ValueError, "identity child"):
                gateway.init_state(root, require_existing=True)

    def test_replica_local_only_initializes_empty_unmounted_private_home(self):
        with tempfile.TemporaryDirectory() as tmp:
            home = Path(tmp)
            self.assertTrue(gateway.replica_home_is_empty(home, [Path("/")]))
            for mount in (home, home / ".zeroclaw", home / ".zeroclaw" / "workspace"):
                with self.assertRaisesRegex(ValueError, "mounted"):
                    gateway.replica_home_is_empty(home, [mount])
            (home / "keep").touch()
            self.assertFalse(gateway.replica_home_is_empty(home, []))
            home.chmod(0o755)
            with self.assertRaisesRegex(ValueError, "private"):
                gateway.replica_home_is_empty(home, [])

    def test_existing_install_never_reinitializes_missing_or_damaged_state(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / ".zeroclaw"
            path = root / "config.toml"
            with self.assertRaises(FileNotFoundError):
                gateway.init_state(root, require_existing=True)
            self.assertFalse(root.exists())
            root.mkdir(mode=0o700)
            with self.assertRaisesRegex(ValueError, "missing"):
                gateway.init_state(root, require_existing=True)
            self.assertFalse(path.exists())
            path.write_bytes(b"partial = [")
            path.chmod(0o600)
            with self.assertRaises(tomllib.TOMLDecodeError):
                gateway.init_state(root, require_existing=True)
            self.assertEqual(path.read_bytes(), b"partial = [")
            original = gateway.template().encode() + b"\n# original installation\n"
            path.write_bytes(original)
            gateway.init_state(root, require_existing=True)
            self.assertEqual(path.read_bytes(), original)

    def test_detached_grandchild_blocks_release_until_reaped(self):
        # Isolate subreaper status from the test harness and run outside of PID 1.
        script = """
import os, signal, subprocess, sys
from pathlib import Path
sys.path.insert(0,sys.argv[1])
import gateway
gateway.enable_subreaper()
child = subprocess.Popen([sys.executable, "-c",
    "import subprocess,sys; p=subprocess.Popen([sys.executable, '-c', "
    "'import signal; signal.pause()'], start_new_session=True); print(p.pid, flush=True)"],
    stdout=subprocess.PIPE, text=True)
grandchild = int(child.stdout.readline())
child.wait(timeout=5)
try:
    try:
        gateway.reap_descendants(timeout=0)
    except RuntimeError:
        pass
    else:
        raise AssertionError("live detached writer not detected")
finally:
    os.kill(grandchild, signal.SIGTERM)
gateway.reap_descendants()
"""
        subprocess.run([sys.executable, "-IB", "-c", script, str(Path(__file__).parent)],
                       timeout=10, check=True)

    def test_persistent_data_claim_survives_lock_loss_and_abrupt_death(self):
        with tempfile.TemporaryDirectory() as tmp:
            data = Path(tmp)
            other = subprocess.Popen([sys.executable, "-IB", "-c",
                "import sys;from pathlib import Path;sys.path.insert(0,sys.argv[1]);"
                "import gateway;d=Path(sys.argv[2]);f=gateway.writer_fence(d);"
                "gateway.claim_data(d);f.close();print('lost-lock',flush=True);sys.stdin.readline()",
                str(Path(__file__).parent), tmp], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual(other.stdout.readline().strip(), "lost-lock")
                with gateway.writer_fence(data), self.assertRaises(FileExistsError):
                    gateway.claim_data(data)
            finally:
                other.kill()
                other.wait(timeout=5)
                other.stdin.close()
                other.stdout.close()
            with gateway.writer_fence(data), self.assertRaises(FileExistsError):
                gateway.claim_data(data)

    def test_only_the_original_owner_can_release(self):
        with tempfile.TemporaryDirectory() as tmp:
            marker, nonce = gateway.claim_data(Path(tmp))
            with self.assertRaises(ValueError):
                gateway.release_data(marker, "not-the-owner")
            gateway.release_data(marker, nonce)
            self.assertFalse(marker.exists())

    def test_only_read_and_explicit_preview_can_dispatch(self):
        config = tomllib.loads(gateway.template())
        local = os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local"
        expected = {f"telegram_{market}_{role}" for market in ("india", "us") for role in ("read", "preview")}
        if local:
            expected = {"india_swing", "us_swing"}
        self.assertEqual(set(config["agents"]), expected)
        self.assertFalse(config["scheduler"]["enabled"])
        self.assertEqual(config["gateway"]["host"], "127.0.0.1")
        for alias, profile in config["risk_profiles"].items():
            agent = config["agents"][alias]
            market = alias.split("_")[0]
            swing = alias.endswith("_swing")
            server = f"marketedge_{market}_paper" if swing else f"{alias}_paper"
            self.assertEqual(agent["mcp_bundles"], [server])
            self.assertEqual(agent["skill_bundles"], [f"marketedge_{market}"] if swing else [])
            if swing:
                root = Path(config["skill_bundles"][f"marketedge_{market}"]["directory"])
                self.assertEqual({p.parent.name for p in root.glob("*/SKILL.md")},
                                 {f"{market}-swing-watchlist", f"{market}-swing-entry-check"})
            prefix = f"{server}__"
            read = prefix + "paper_get_context"
            preview = [prefix + "paper_force_watchlist_preview"] if swing or alias.endswith("_preview") else []
            if swing:
                preview.extend([prefix + "paper_send_watchlist_to_telegram", prefix + "paper_run_watchlist"])
            self.assertEqual(profile["allowed_tools"], [read, *preview])
            self.assertEqual(profile["always_ask"], preview)
            self.assertEqual(profile["auto_approve"], [read])

    def test_interprocess_fence_is_not_stolen_and_releases_on_exit(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            other = subprocess.Popen([sys.executable, "-IB", "-c",
                "import sys;from pathlib import Path;sys.path.insert(0,sys.argv[1]);"
                "import gateway;f= gateway.writer_fence(Path(sys.argv[2]));"
                "print('locked',flush=True);sys.stdin.readline()", str(Path(__file__).parent), tmp],
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual(other.stdout.readline().strip(), "locked")
                with self.assertRaises(OSError) as exc:
                    gateway.writer_fence(path)
                self.assertIn(exc.exception.errno, (errno.EACCES, errno.EAGAIN))
            finally:
                other.kill()
                other.wait(timeout=5)
                other.stdin.close()
                other.stdout.close()
            with gateway.writer_fence(path):
                db = sqlite3.connect(path / "fixture.db")
                with db:
                    self.assertEqual(db.execute("PRAGMA journal_mode=WAL").fetchone()[0], "wal")
                    db.execute("CREATE TABLE fixture (id INTEGER PRIMARY KEY)")
                db.close()


if __name__ == "__main__":
    unittest.main()
