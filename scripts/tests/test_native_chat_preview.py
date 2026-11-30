"""Pinned Docker-only integration fixture. No live mounts, external network, or real preview calls.

Run inside the staged Python/gateway bundle with this file mounted at /fixture/test.py,
pilot.py at /fixture/pilot.py and the candidate ELF at /fixture/runner.
"""
import hashlib
import hmac
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tomllib

sys.path.insert(0, str(Path("/fixture") if Path(__file__).parent == Path("/fixture")
                       else Path(__file__).resolve().parents[1] / "local-claw-swing"))
import pilot

ROOT = Path("/zeroclaw-data/fixture-chat-preview")
CONF = ROOT / "config.toml"
RUNNER = "/fixture/runner"


def child(market):
    # This fixture is never installed. Only a fresh random canary can satisfy this check.
    actual = os.environ.get("MARKETEDGE_FOUNDRY_API_KEY", "")
    assert hmac.compare_digest(hashlib.sha256(actual.encode()).hexdigest(), (ROOT / "challenge").read_text())
    assert os.environ["MARKETEDGE_PAPER_MARKET"] == market
    assert os.environ["MARKETEDGE_PAPER_CHAT_PREVIEW"] == "1"
    assert os.environ["MARKETEDGE_FOUNDRY_MODEL"] == pilot.MODEL
    assert os.environ["MARKETEDGE_FOUNDRY_ENDPOINT"] == pilot.ENDPOINT
    spec = {"command": RUNNER, "args": ["paper-mcp"], "env": dict(os.environ)}
    pilot.verify_tools(spec, ["paper_get_context", pilot.PREVIEW])
    (ROOT / (market + ".ok")).write_text("OK")
    os.execve(RUNNER, [RUNNER, "paper-mcp"], os.environ)


def config():
    text = f'''schema_version = 4
[providers.models.custom.marketedge_foundry]
model = "{pilot.MODEL}"
uri = "{pilot.ENDPOINT}"
wire_api = "responses"
[scheduler]
enabled = false
[agents.default]
'''
    for m, pid in pilot.PORTFOLIOS.items():
        p = f"marketedge_{m}_paper"
        tools = json.dumps([p+"__paper_get_context", p+"__paper_submit_plan"])
        text += f'''[agents.{m}_swing]
model_provider = "{pilot.PROFILE}"
risk_profile = "{p}"
mcp_bundles = ["{p}"]
skill_bundles = ["marketedge_{m}"]
[skill_bundles.marketedge_{m}]
directory = "{ROOT}/skills/{m}"
[risk_profiles.{p}]
level = "supervised"
allowed_tools = {tools}
auto_approve = {tools}
[mcp_bundles.{p}]
servers = ["{p}"]
[[mcp.servers]]
name = "{p}"
transport = "stdio"
command = "{pilot.ROOT}/shared/marketedge-swing-shadow"
args = ["paper-mcp"]
tool_timeout_secs = 30
[mcp.servers.env]
MARKETEDGE_PAPER_API_BASE = "{pilot.BASE}"
MARKETEDGE_PAPER_PORTFOLIO_ID = "{pid}"
MARKETEDGE_PAPER_API_APP_ID = "00000000-0000-0000-0000-000000000001"
MARKETEDGE_PAPER_TENANT_ID = "00000000-0000-0000-0000-000000000002"
MARKETEDGE_PAPER_PLAN_CLIENT_ID = "00000000-0000-0000-0000-000000000003"
MARKETEDGE_PAPER_PLAN_AUTH = "client-secret"
'''
    return text


def run():
    os.umask(0o077)
    assert list(Path("/sys/class/net").iterdir()) == [Path("/sys/class/net/lo")]
    assert not (pilot.ROOT / "config.toml").exists()
    ROOT.mkdir(mode=0o700)
    for m in pilot.PORTFOLIOS:
        (ROOT / "skills" / m).mkdir(parents=True)
    canary = secrets.token_hex(32)
    (ROOT / "challenge").write_text(hashlib.sha256(canary.encode()).hexdigest())
    CONF.write_text(config().split("[scheduler]", 1)[0])
    cmd = ["zeroclaw", "--config-dir", str(ROOT)]
    op = [{"op": "add", "path": "/providers/models/custom/marketedge_foundry/api_key", "value": canary}]
    patched = subprocess.run(cmd + ["config", "patch", "-"], input=json.dumps(op), capture_output=True, text=True)
    assert patched.returncode == 0
    envelope = tomllib.loads(CONF.read_text())["providers"]["models"]["custom"]["marketedge_foundry"]["api_key"]
    assert envelope.startswith("enc2:") and canary not in CONF.read_text()
    # No separate test secret is needed for the non-invoked synthetic planning identity.
    raw = config().replace('wire_api = "responses"', 'wire_api = "responses"\napi_key = '+json.dumps(envelope))
    raw = raw.replace('MARKETEDGE_PAPER_PLAN_AUTH = "client-secret"', 'MARKETEDGE_PAPER_PLAN_AUTH = "client-secret"\nMARKETEDGE_PAPER_PLAN_CLIENT_SECRET = '+json.dumps(envelope))
    CONF.write_text(raw)
    pilot.preview_config(CONF, "preview-preflight")
    pilot.preview_config(CONF, "preview-apply")
    approved = CONF.read_text()
    assert canary not in approved and canary not in CONF.with_name(".marketedge-before-chat-preview.toml").read_text()
    assert approved.count(envelope) == raw.count(envelope) + 2
    # Only the disposable fixture substitutes a probe child and a no-server loopback provider.
    # It cannot contact Foundry or the API. No model turn is needed to discover the MCP.
    def native_config(text):
        text = text.replace('uri = "'+pilot.ENDPOINT+'"', 'uri = "http://127.0.0.1:1/v1"')
        text = text.replace(f'command = "{pilot.ROOT}/shared/marketedge-swing-shadow"', 'command = "/marketedge-swing/python"')
        for m in pilot.PORTFOLIOS:
            text = text.replace('args = ["paper-mcp"]', f'args = ["-IB", "/fixture/test.py", "child", "{m}"]', 1)
        return text
    try:
        for bad in (False, True):
            text = native_config(approved)
            if bad:
                # Authentication negative control: a one-nibble difference is not a usable credential.
                other = envelope[:-1] + ("0" if envelope[-1] != "0" else "1")
                text = text.replace('MARKETEDGE_FOUNDRY_API_KEY = '+json.dumps(envelope),
                                    'MARKETEDGE_FOUNDRY_API_KEY = '+json.dumps(other))
            CONF.write_text(text)
            for m in pilot.PORTFOLIOS:
                ok = ROOT / (m+".ok")
                ok.unlink(missing_ok=True)
                try:
                    subprocess.run(cmd+["agent","-a",m+"_swing","-m","/info"], stdout=subprocess.DEVNULL,
                                   stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL, timeout=18)
                except subprocess.TimeoutExpired:
                    pass
                assert ok.exists() != bad, f"{m} native MCP canary {'negative' if bad else 'positive'} failed"
                print(m, "tampered canary rejected" if bad else "native canary + two-tool discovery passed", flush=True)
        import approval
        approval.run(approved)
    finally:
        CONF.write_text(approved)
        pilot.preview_config(CONF, "preview-rollback")
        assert CONF.read_text() == raw
    for path in ROOT.rglob("*"):
        if path.is_file() and not path.is_symlink() and path.name != ".secret_key":
            assert canary.encode() not in path.read_bytes(), "synthetic canary persisted in clear"
    print("Both-market protected handoff and byte-exact rollback passed. No real preview was called.")


if __name__ == "__main__":
    if sys.argv[1:2] == ["child"]:
        child(sys.argv[2])
    else:
        run()
