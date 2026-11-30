"""Disposable network-none image test. The two writes are replaced by inert receipts."""
import base64
import json
import os
from pathlib import Path
import subprocess
import sys
import urllib.request
import urllib.error

from websockets.sync.client import connect

assert {p.name for p in Path("/sys/class/net").iterdir()} == {"lo"}
root = Path("/zeroclaw-data/.zeroclaw")
runner = Path("/opt/marketedge/bin/marketedge-swing-shadow")

if sys.argv[1:] == ["install-fixture"]:
    assert os.getuid() == 0 and not runner.with_suffix(".original").exists()
    runner.rename(runner.with_suffix(".original"))
    runner.write_text("""#!/usr/local/bin/python
import json, os, sys
if sys.argv[1]=='paper-native-cron':
    market,lane=sys.argv[2:]
    assert market in ('india','us') and lane in ('paper','watchlist') and os.environ['IDENTITY_HEADER']=='offline-only'
    assert os.environ['MARKETEDGE_PAPER_MARKET']==market
    open('/tmp/native-'+market+'-'+lane+'-fired','w').close()
elif sys.argv[1] in ('paper-owner-update-once','paper-owner-evaluate-once','paper-owner-apply-saved','paper-claw-schedule-status'):
    if sys.argv[1]=='paper-owner-apply-saved':
        assert sys.argv[2:]==['00000000-0000-4000-8000-000000000003','PG','CROX']
    print(json.dumps({'fixtureReceipt':sys.argv[1], 'market':os.environ['MARKETEDGE_PAPER_MARKET']}))
else:
    os.execv('/opt/marketedge/bin/marketedge-swing-shadow.original',sys.argv)
""")
    runner.chmod(0o755)
    sys.exit(0)

assert os.getuid() == 65534
who, tenant = ("00000000-0000-4000-8000-000000000001", "00000000-0000-4000-8000-000000000002")
claims = {"auth_typ": "aad", "claims": [{"typ": "tid", "val": tenant}, {"typ": "oid", "val": who}]}
headers = {"X-MS-CLIENT-PRINCIPAL-ID": who, "X-MS-CLIENT-PRINCIPAL": base64.b64encode(json.dumps(claims).encode()).decode()}
Path("/mnt/claw-gateway-secrets/foundry-api-key").write_text("offline-fixture")
native = "/opt/marketedge/aca/gateway.py"
env = dict(os.environ, IDENTITY_ENDPOINT="http://localhost:12356/msi/token", IDENTITY_HEADER="offline-fixture")
for action in ("paper", "watchlist"):
    direct = subprocess.run([sys.executable, "-IB", native, "manual", "india", action],
                            env=env, capture_output=True, timeout=5)
    assert direct.returncode == 0 and b"fixtureReceipt" in direct.stdout, ("wrapper", action, direct.returncode)

raw = subprocess.check_output(["zeroclaw", "--config-dir", str(root), "gateway", "get-paircode",
                               "--new", "--host", "127.0.0.1", "--port", "42641", "--json"], stderr=subprocess.DEVNULL)
codes = []
for line in raw.splitlines():
    try:
        result = json.loads(line)
    except ValueError:
        continue
    if isinstance(result, dict) and result.get("pairing_code"):
        codes.append(result["pairing_code"])
assert len(codes) == 1
req = urllib.request.Request("http://127.0.0.1:8080/api/pair", headers=dict(headers, **{"Content-Type": "application/json"}),
                             data=json.dumps({"code": codes.pop(), "device_type": "probe", "device_name": "fixture"}).encode())
with urllib.request.urlopen(req, timeout=5) as r:
    paired = json.load(r)
assert paired["paired"] and paired["persisted"]
inventory = "http://127.0.0.1:42641/api/agents/available"
for credential in (None, "invalid-fixture", paired["token"]):
    check = urllib.request.Request(inventory, headers={"Authorization": "Bearer " + credential} if credential else {})
    try:
        with urllib.request.urlopen(check, timeout=5) as response:
            assert response.headers.get_content_type() == "application/json"
            status = response.status
    except urllib.error.HTTPError as error:
        status = error.code
    valid = credential == paired["token"]
    assert (valid and status == 200) or (not valid and status in (401, 403)), ("pair recheck", valid, status)
for market in ("india", "us"):
    with connect(f"ws://127.0.0.1:8080/ws/chat?agent={market}_swing&session_id=manual-fixture-{market}",
                 origin="https://127.0.0.1:8080", additional_headers=headers,
                 subprotocols=["zeroclaw.v1", "bearer." + paired["token"]], proxy=None, open_timeout=10) as ws:
        assert json.loads(ws.recv(timeout=10))["type"] == "session_start"
        for prompt, command in [(f"Run the {market} watchlist now.", "paper-owner-update-once"),
                                (f"Run {market} paper trading now.", "paper-owner-evaluate-once"),
                                ("force run again", "paper-owner-update-once"), ("Dry run schedule", "paper-claw-schedule-status"),
                                ("Run the watchlist in force mode", "paper-owner-update-once"),
                                ("Apply saved proposal 00000000-0000-4000-8000-000000000003 PG CROX", "paper-owner-apply-saved")]:
            ws.send(json.dumps({"type": "message", "content": prompt}))
            for _ in range(10):
                event = json.loads(ws.recv(timeout=15))
                assert event["type"] != "approval_request", "duplicate consent"
                if event["type"] == "done":
                    break
            text = event.get("full_response", "")
            if command not in text or market not in text:
                # Only static diagnoses; never print native output or secrets.
                category = next((s for s in ("Re-pair", "not confirmed", "not authenticate", "Invalid run receipt",
                                             "not ready", "already running", "credential") if s in text), "unexpected receipt")
                raise AssertionError((market, command, event["type"], category))
            print(f"{market}: {command} produced the stub receipt with one owner message")
