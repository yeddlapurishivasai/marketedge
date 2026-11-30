"""Offline smoke test against the pinned native binary and a built owner edge."""
import base64
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import unittest
import urllib.error
import urllib.request


OWNER = "00000000-0000-4000-8000-000000000001"
TENANT = "00000000-0000-4000-8000-000000000002"
CONFIG = """schema_version = 4
[gateway]
host = "127.0.0.1"
port = 42641
require_pairing = true
check_updates = false
allow_public_bind = false
allow_remote_admin = false
allow_self_upgrade = false
trust_forwarded_headers = false
[scheduler]
enabled = false
[providers.models.custom.fixture]
uri = "http://127.0.0.1:1/v1"
model = "offline-fixture"
[agents.fixture]
model_provider = "custom.fixture"
risk_profile = "fixture"
[risk_profiles.fixture]
level = "full"
allowed_commands = ["echo"]
allowed_tools = ["shell"]
auto_approve = ["shell"]
"""


class AutomationGatewaySmoke(unittest.TestCase):
    def test_paired_owner_native_automation_lifecycle(self):
        edge_binary = os.environ["MARKETEDGE_TEST_OWNER_EDGE"]
        local = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        headers = {
            "Host": "owner.test",
            "Origin": "https://owner.test",
            "X-Ms-Client-Principal-Id": OWNER,
            "X-Ms-Client-Principal": base64.b64encode(json.dumps({
                "auth_typ": "aad",
                "claims": [{"typ": "oid", "val": OWNER}, {"typ": "tid", "val": TENANT}],
            }).encode()).decode(),
        }

        def request(method, path, body=None, *, paired=True, origin=True, status=200):
            h = dict(headers)
            if not paired:
                h.pop("Authorization", None)
            if not origin:
                h.pop("Origin")
            data = None if body is None else json.dumps(body).encode()
            if data is not None:
                h["Content-Type"] = "application/json"
            req = urllib.request.Request("http://127.0.0.1:8080" + path, data, h, method=method)
            try:
                response = local.open(req, timeout=15)
            except urllib.error.HTTPError as error:
                response = error
            with response:
                self.assertEqual(response.code, status, f"{method} {path}")
                raw = response.read()
            return json.loads(raw) if status == 200 else None

        def ready(process, url):
            for _ in range(100):
                if process.poll() is not None:
                    self.fail(f"Smoke process exited before readiness: {process.returncode}")
                try:
                    with local.open(urllib.request.Request(url, headers=headers), timeout=1) as response:
                        if response.code == 200:
                            return
                except (OSError, urllib.error.HTTPError):
                    time.sleep(0.1)
            self.fail("Smoke process readiness deadline expired")

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "config.toml").write_text(CONFIG)
            children = []
            with (root / "native.log").open("w+") as log:
                try:
                    native = subprocess.Popen(
                        ["/usr/local/bin/zeroclaw", "--config-dir", str(root), "gateway", "start"],
                        stdout=log, stderr=subprocess.STDOUT,
                        env={"PATH": os.environ["PATH"], "HOME": str(root)},
                    )
                    children.append(native)
                    ready(native, "http://127.0.0.1:42641/health")
                    match = re.search(r"X-Pairing-Code: (\S+)", Path(log.name).read_text())
                    self.assertIsNotNone(match, "Native gateway did not issue a fixture pairing code")
                    env = {"MARKETEDGE_ACA_OWNER_OID": OWNER, "MARKETEDGE_ACA_TENANT_ID": TENANT,
                           "MARKETEDGE_OWNER_AUTOMATIONS": "1"}
                    edge = subprocess.Popen([edge_binary], env=env, stdout=subprocess.DEVNULL,
                                            stderr=subprocess.DEVNULL)
                    children.append(edge)
                    ready(edge, "http://127.0.0.1:8080/health")
                    pair = request("POST", "/api/pair", {
                        "code": match[1], "device_name": "offline-smoke", "device_type": "browser",
                    })
                    headers["Authorization"] = "Bearer " + pair["token"]
                    request("POST", "/api/cron", {"agent": "fixture", "schedule": "0 0 * * *",
                                                 "command": "echo unpaired"}, paired=False, status=401)
                    request("POST", "/api/cron", {}, origin=False, status=403)
                    request("PATCH", "/api/config", [], status=403)
                    request("POST", "/admin/paircode/new", status=403)
                    self.assertFalse(request("GET", "/api/cron/settings")["enabled"])
                    settings = request("PATCH", "/api/cron/settings", {
                        "enabled": True, "catch_up_on_startup": True, "max_run_history": 50,
                    })
                    self.assertTrue(settings["enabled"])
                    self.assertTrue(settings["catch_up_on_startup"])
                    self.assertEqual(settings["max_run_history"], 50)
                    created = request("POST", "/api/cron", {
                        "agent": "fixture", "name": "offline-smoke", "schedule": "0 0 * * *",
                        "job_type": "shell", "command": "echo automation-smoke",
                    })["job"]
                    job_id = created["id"]
                    self.assertIn(job_id, [j["id"] for j in request("GET", "/api/cron")["jobs"]])
                    for enabled in (False, True):
                        updated = request("PATCH", "/api/cron/" + job_id, {
                            "agent": "fixture", "name": "edited-smoke", "enabled": enabled,
                        })["job"]
                        self.assertEqual(updated["enabled"], enabled)
                        self.assertEqual(updated["name"], "edited-smoke")
                    result = request("POST", "/api/cron/" + job_id + "/run")
                    self.assertEqual(result["job_id"], job_id)
                    self.assertTrue(result["success"], "Offline echo job did not execute")
                    self.assertIn("automation-smoke", result["output"])
                    self.assertEqual(len(request("GET", "/api/cron/" + job_id + "/runs")["runs"]), 1)
                    native.terminate()
                    native.wait(timeout=5)
                    native = subprocess.Popen(
                        ["/usr/local/bin/zeroclaw", "--config-dir", str(root), "gateway", "start"],
                        stdout=log, stderr=subprocess.STDOUT,
                        env={"PATH": os.environ["PATH"], "HOME": str(root)},
                    )
                    children.append(native)
                    ready(native, "http://127.0.0.1:42641/health")
                    self.assertEqual(request("GET", "/api/cron/settings")["max_run_history"], 50)
                    self.assertIn(job_id, [j["id"] for j in request("GET", "/api/cron")["jobs"]])
                    request("DELETE", "/api/cron/" + job_id)
                    self.assertNotIn(job_id, [j["id"] for j in request("GET", "/api/cron")["jobs"]])
                finally:
                    for process in reversed(children):
                        if process.poll() is None:
                            process.terminate()
                        process.wait(timeout=5)


if __name__ == "__main__":
    unittest.main()
