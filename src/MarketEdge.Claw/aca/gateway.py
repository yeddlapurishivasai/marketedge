"""Entrypoint for the PAPER-only Azure gateway."""
import ctypes
import errno
import fcntl
import json
import os
from pathlib import Path
import re
import signal
import stat
import subprocess
import sys
import threading
import time
import tomllib
import urllib.request
import uuid

ROOT = Path("/zeroclaw-data/.zeroclaw")
FENCE = Path("/run/marketedge-fence")
SECRETS = Path("/mnt/claw-gateway-secrets")
RUNNER = "/opt/marketedge/bin/marketedge-swing-shadow"
CHILD = "/opt/marketedge/aca/gateway.py"
PYTHON = "/usr/local/bin/python"
ZC = "/usr/local/bin/zeroclaw"
API = "https://market-edge-dr-api-01.azurewebsites.net"
MODEL = "gpt-6-sol"
FOUNDRY = "https://yeddlapurishivasai-6995-resource.services.ai.azure.com/openai/v1/responses"
PORTFOLIOS = {"india": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62", "us": "e415ea48-a5ab-4759-a004-95be7bfe63c8"}
PLAN = {"API_BASE": API, "API_APP_ID": "46dd4800-5daf-4625-a493-94607daeba42",
        "TENANT_ID": "d526fa6e-1799-4b62-b774-984a64102a2d", "PLAN_AUTH": "client-secret",
        "PLAN_CLIENT_ID": "31a501e5-2ddd-4fba-ad6c-6ca63d5587cc"}
CHAT_PLANNER_CLIENT = "18e724a5-3c08-466c-ba1e-f41eed1f2316"


def template():
    cron = native_cron()
    parts = ['''schema_version = 4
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
[tools]
optional = ["*"]
[mcp]
enabled = true
deferred_loading = false
[providers.models.custom.telegram]
native_tools = true
wire_api = "responses"
timeout_secs = 120
''', f'uri = "{FOUNDRY}"\nmodel = "{MODEL}"\n']
    if cron:
        parts[0] = parts[0].replace("[scheduler]\nenabled = false", "[reliability]\nscheduler_retries = 0\n[scheduler]\nenabled = true\ncatch_up_on_startup = false")
    for market, portfolio in PORTFOLIOS.items():
        bindings = [(f"telegram_{market}_{role}", f"telegram_{market}_{role}_paper", role, [])
                    for role in ("read", "preview")]
        if os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local":
            bundle = f"marketedge_{market}"
            parts.append(f'\n[skill_bundles.{bundle}]\ndirectory = "/opt/marketedge/skills/{bundle}"\n')
            bindings = [(f"{market}_swing", f"{bundle}_paper", "swing", [bundle])]
        for alias, server, role, skills in bindings:
            read = f"{server}__paper_get_context"
            ask = [] if role == "read" else [f"{server}__paper_force_watchlist_preview"]
            if role == "swing":
                ask.extend([f"{server}__paper_send_watchlist_to_telegram", f"{server}__paper_run_watchlist"])
            parts.append(f'''
[agents.{alias}]
model_provider = "custom.telegram"
risk_profile = "{alias}"
mcp_bundles = ["{server}"]
skill_bundles = {json.dumps(skills)}
cron_jobs = {json.dumps([market + "_watchlist", market + "_paper_morning", market + "_paper_afternoon"] if cron else [])}
delegate_same_risk_profile = false
[risk_profiles.{alias}]
level = "supervised"
allowed_commands = {json.dumps(["marketedge-cron"] if cron else [])}
allowed_tools = {json.dumps([read, *ask])}
auto_approve = {json.dumps([read])}
always_ask = {json.dumps(ask)}
[mcp_bundles.{server}]
servers = ["{server}"]
[[mcp.servers]]
name = "{server}"
transport = "stdio"
command = "{PYTHON}"
args = ["-IB", "{CHILD}", "child", "{market}", "{role}", "{portfolio}"]
tool_timeout_secs = 420
env = {{ MARKETEDGE_PAPER_MARKET = "{market}", MARKETEDGE_PAPER_PORTFOLIO_ID = "{portfolio}" }}
''')
        if cron:
            jobs = [("watchlist", "watchlist", "0 22 * * *" if market == "india" else "0 5 * * *", "Asia/Kolkata"),
                    ("paper_morning", "paper", "45 9 * * 1-5" if market == "india" else "0 10 * * 1-5",
                     "Asia/Kolkata" if market == "india" else "America/New_York"),
                    ("paper_afternoon", "paper", "0 15 * * 1-5" if market == "india" else "30 15 * * 1-5",
                     "Asia/Kolkata" if market == "india" else "America/New_York")]
            for job, lane, expr, timezone in jobs:
                parts.append(f'\n[cron.{market}_{job}]\nname = "{market.upper()} {job} (fixed market time)"\n'
                             f'job_type = "shell"\ncommand = "marketedge-cron {market} {lane}"\n'
                             f'schedule = {{ kind = "cron", expr = "{expr}", tz = "{timezone}" }}\n')
    return "".join(parts)


def native_cron():
    return (os.getenv("MARKETEDGE_NATIVE_CRON") == "1" and os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local"
            and os.getenv("CONTAINER_APP_NAME") == "market-edge-claw-01")


def secret(name):
    p = SECRETS / name  # Only called with fixed, reviewed filenames.
    if not p.exists():
        return None
    with p.open("rb") as f:
        value = f.read(4097).decode("ascii").rstrip("\r\n")
    if not 1 <= len(value) <= 4096 or not all(32 < ord(c) < 127 for c in value):
        raise ValueError(f"Invalid protected setting: {name}")
    return value


def child(market, role, portfolio):
    if (PORTFOLIOS.get(market) != portfolio or role not in ("read", "preview", "swing")
            or role == "swing" and os.getenv("MARKETEDGE_ACA_STORAGE") != "replica-local"
            or os.environ.get("MARKETEDGE_PAPER_MARKET") != market
            or os.environ.get("MARKETEDGE_PAPER_PORTFOLIO_ID") != portfolio):
        raise ValueError("Invalid PAPER child binding")
    env = {"MARKETEDGE_PAPER_" + k: v for k, v in PLAN.items()}
    env.update(MARKETEDGE_PAPER_MARKET=market, MARKETEDGE_PAPER_PORTFOLIO_ID=portfolio)
    if os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local":
        env.update(MARKETEDGE_PAPER_PLAN_AUTH="aca-planner-identity",
                   MARKETEDGE_PAPER_PLAN_CLIENT_ID=CHAT_PLANNER_CLIENT,
                   IDENTITY_ENDPOINT=os.environ["IDENTITY_ENDPOINT"],
                   IDENTITY_HEADER=os.environ["IDENTITY_HEADER"])
    else:
        planner = secret("planner-client-secret")
        if not planner:
            raise ValueError("Planner credential not provisioned")
        env["MARKETEDGE_PAPER_PLAN_CLIENT_SECRET"] = planner
    if role in ("preview", "swing"):
        key = secret("foundry-api-key")
        if not key:
            raise ValueError("Preview provider not provisioned")
        env.update(MARKETEDGE_PAPER_CHAT_PREVIEW="1", MARKETEDGE_FOUNDRY_MODEL=MODEL,
                   MARKETEDGE_FOUNDRY_ENDPOINT=FOUNDRY, MARKETEDGE_FOUNDRY_API_KEY=key)
    if role == "swing":
        env["MARKETEDGE_PAPER_CHAT_TELEGRAM_SEND"] = "1"
    # No transport, paired-owner publication, general position or executor capability.
    os.execve(RUNNER, [RUNNER, "paper-mcp"], env)


def planner_env(market, model=False):
    if market not in PORTFOLIOS:
        raise ValueError("Invalid bound market")
    env = {"MARKETEDGE_PAPER_" + k: v for k, v in PLAN.items()}
    env.update(MARKETEDGE_PAPER_PLAN_AUTH="aca-planner-identity",
               MARKETEDGE_PAPER_PLAN_CLIENT_ID=CHAT_PLANNER_CLIENT,
               MARKETEDGE_PAPER_MARKET=market, MARKETEDGE_PAPER_PORTFOLIO_ID=PORTFOLIOS[market],
               IDENTITY_ENDPOINT=os.environ["IDENTITY_ENDPOINT"], IDENTITY_HEADER=os.environ["IDENTITY_HEADER"])
    if model:
        key = secret("foundry-api-key")
        if not key:
            raise ValueError("Foundry credential unavailable")
        env.update(MARKETEDGE_FOUNDRY_MODEL=MODEL, MARKETEDGE_FOUNDRY_ENDPOINT=FOUNDRY, MARKETEDGE_FOUNDRY_API_KEY=key)
    return env


def owner_run(market, action, *args):
    commands = {"watchlist": "paper-owner-update-once", "paper": "paper-owner-evaluate-once",
                "status": "paper-claw-schedule-status", "readiness": "paper-watchlist-readiness", "apply": "paper-owner-apply-saved"}
    if action not in commands or (action == "apply" and not 2 <= len(args) <= 11) or (action != "apply" and args):
        raise ValueError("Invalid manual paper command")
    os.execve(RUNNER, [RUNNER, commands[action], *args], planner_env(market, model=action == "watchlist"))


def init_state(root, *, require_existing=False):
    if not require_existing:
        root.mkdir(mode=0o700, exist_ok=True)
    s = root.lstat()
    if not stat.S_ISDIR(s.st_mode) or s.st_mode & 0o077 or s.st_uid != os.getuid():
        raise ValueError("PAPER state must be a dedicated private directory owned by the runtime user")
    path = root / "config.toml"
    if not path.exists():
        if require_existing:
            raise ValueError("Existing gateway configuration is missing; refusing to initialize a replacement")
        with path.open("x", encoding="utf-8") as f:
            f.write(template())
            f.flush()
            os.fsync(f.fileno())
    config_stat = path.lstat()
    if not stat.S_ISREG(config_stat.st_mode) or config_stat.st_mode & 0o077 or config_stat.st_uid != os.getuid():
        raise ValueError("Unsafe PAPER gateway configuration permissions")
    cfg = tomllib.loads(path.read_text(encoding="utf-8"))
    ref = tomllib.loads(template())
    if cfg.get("cron", {}) != ref.get("cron", {}) or cfg.get("reliability", {}) != ref.get("reliability", {}):
        raise ValueError("Unexpected native cron configuration")
    for section in ("gateway", "scheduler", "tools"):
        for k, v in ref[section].items():
            if section == "scheduler" and k == "enabled" and native_cron():
                if not isinstance(cfg.get(section, {}).get(k), bool):
                    raise ValueError("Invalid native scheduler enabled setting")
                continue
            if section == "scheduler" and k == "catch_up_on_startup" and native_cron():
                if not isinstance(cfg.get(section, {}).get(k), bool):
                    raise ValueError("Invalid native scheduler catch-up setting")
                continue
            if cfg.get(section, {}).get(k) != v:
                raise ValueError("Unexpected gateway/scheduler policy; refusing to start")
    if set(cfg.get("agents", {})) != set(ref["agents"]) or cfg.get("channels", {}).get("telegram"):
        raise ValueError("Unexpected agents or duplicate native Telegram receiver")
    if cfg.get("skill_bundles", {}) != ref.get("skill_bundles", {}):
        raise ValueError("Unexpected gateway skill bundle")
    if os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local":
        # Only the reviewed stdio launchers may inherit the ACA identity environment.
        servers = cfg.get("mcp", {}).get("servers", [])
        expected = {s["name"]: s for s in ref["mcp"]["servers"]}
        if (len(servers) != len(expected) or {s.get("name") for s in servers} != set(expected)
                or any(any(s.get(k) != v for k, v in expected[s["name"]].items()) for s in servers)):
            raise ValueError("Unexpected managed identity child binding")
    for alias in ref["agents"]:
        for section in ("agents", "risk_profiles"):
            if any(cfg[section][alias].get(k, [] if k == "skill_bundles" else None) != v
                   for k, v in ref[section][alias].items()):
                raise ValueError("Unexpected paper gateway bindings")


def native_diagnostics(stream):
    # Never relay native output: it may include pairing codes. Emit only these static classifications.
    seen = set()
    categories = (b"disk i/o", b"database is locked", b"read-only", b"permission denied",
                  b"operation not supported", b"operation not permitted", b"no space", b"symlink",
                  b"cannot allocate memory", b"resource temporarily unavailable", b"sqlite",
                  b"failed to create", b"failed to open", b"mcp", b"credential", b"lock file",
                  b"insecure permissions", b"unsupported", b"invalid configuration")
    for line in iter(stream.readline, b""):
        lower = line.lower()
        for cat in categories:
            if cat in lower and cat not in seen:
                seen.add(cat)
                print("Gateway startup diagnostic:", cat.decode("ascii"), flush=True)


def mount_at(path):
    with open("/proc/self/mountinfo", encoding="utf-8") as mounts:
        for line in mounts:
            left, right = line.split(" - ", 1)
            fields = left.split()
            fs, device, super_options = right.strip().split(maxsplit=2)
            if fields[4] == str(path):
                return fs, device, set((fields[5] + "," + super_options).split(","))
    raise ValueError("Missing gateway storage mount")


def writer_fence(directory=FENCE):
    # SQLite's WAL file locks must be local to one kernel. The second private SMB
    # share keeps *server-enforced* byte-range locking, including across revisions.
    if "CONTAINER_APP_NAME" in os.environ:
        data_fs, data_device, data_options = mount_at(ROOT.parent)
        lock_fs, lock_device, lock_options = mount_at(directory)
        if (data_fs not in ("cifs", "smb3") or lock_fs not in ("cifs", "smb3")
                or data_device == lock_device or "nobrl" not in data_options or "nobrl" in lock_options):
            raise ValueError("Missing independent server-enforced writer fence")
    meta = directory.stat()
    if meta.st_uid != os.getuid() or meta.st_mode & 0o077:
        raise ValueError("Writer fence directory must be private")
    fd = os.open(directory / "writer.lock", os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600)
    if not stat.S_ISREG(os.fstat(fd).st_mode):
        os.close(fd)
        raise ValueError("Unexpected gateway fence file")
    try:
        fcntl.lockf(fd, fcntl.LOCK_EX | fcntl.LOCK_NB, 1)
    except OSError as exc:
        os.close(fd)
        if exc.errno in (errno.EACCES, errno.EAGAIN):
            print("Gateway writer fence is held; refusing a second writer.", flush=True)
        raise
    return os.fdopen(fd, "r+b", buffering=0)


def replica_home_is_empty(home, mount_points):
    # Do not initialize, inspect the contents of, or claim a mounted share in local mode.
    if any(p == home or home in p.parents for p in mount_points):
        raise ValueError("Replica-local storage cannot use a mounted state directory")
    meta = home.lstat()
    if (home.resolve(strict=True) != home or not stat.S_ISDIR(meta.st_mode)
            or meta.st_uid != os.getuid() or stat.S_IMODE(meta.st_mode) != 0o700):
        raise ValueError("Expected the image-owned private state directory")
    return not any(home.iterdir())


def serve():
    os.umask(0o077)
    enable_subreaper()
    storage = os.getenv("MARKETEDGE_ACA_STORAGE", "fenced")
    if storage == "replica-local":
        with open("/proc/self/mountinfo", encoding="utf-8") as mounts:
            empty = replica_home_is_empty(ROOT.parent, (Path(row.split()[4]) for row in mounts))
        serve_exclusive(require_existing=not empty)
        return
    if storage != "fenced":
        raise ValueError("Unknown gateway storage mode")
    with writer_fence():
        # A disconnected SMB lock is not enough: this non-expiring marker on the
        # data share survives that lock, process death, host loss and replacement.
        marker, nonce = claim_data(ROOT.parent)
        serve_exclusive(require_existing=os.getenv("CONTAINER_APP_NAME") == "market-edge-claw-01")
        release_data(marker, nonce)


def sync_dir(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def claim_data(directory):
    marker = directory / ".claw-writer-active"
    try:
        marker.mkdir(mode=0o700)
    except FileExistsError:
        print("Persistent writer claim exists; no takeover. Drain all replicas before operator recovery.", flush=True)
        raise
    nonce = uuid.uuid4().hex
    with (marker / "owner").open("x", encoding="ascii") as f:
        f.write(nonce)
        f.flush()
        os.fsync(f.fileno())
    sync_dir(marker)
    sync_dir(directory)
    return marker, nonce


def release_data(marker, nonce):
    owner = marker / "owner"
    if marker.is_symlink() or owner.is_symlink() or owner.read_text(encoding="ascii") != nonce:
        raise ValueError("Gateway writer claim changed")
    owner.unlink()
    marker.rmdir()
    sync_dir(marker.parent)


def enable_subreaper():
    # MCP grandchildren can outlive the native parent, even in a different process group.
    prctl = ctypes.CDLL(None, use_errno=True).prctl
    prctl.argtypes = [ctypes.c_int, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong]
    if prctl(36, 1, 0, 0, 0) != 0:  # Linux PR_SET_CHILD_SUBREAPER
        err = ctypes.get_errno()
        raise OSError(err, os.strerror(err))


def reap_descendants(timeout=5):
    deadline = time.monotonic() + timeout
    while True:
        try:
            pid, _ = os.waitpid(-1, os.WNOHANG)
        except ChildProcessError:
            return  # ECHILD after all leaders exited proves no adopted writer remains.
        if pid:
            continue
        if time.monotonic() >= deadline:
            raise RuntimeError("Gateway descendants did not drain; writer claim retained")
        time.sleep(0.05)


def flush_data(path):
    syncfs = ctypes.CDLL(None, use_errno=True).syncfs
    syncfs.argtypes = [ctypes.c_int]
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        if syncfs(fd) != 0:
            err = ctypes.get_errno()
            raise OSError(err, os.strerror(err))
    finally:
        os.close(fd)


def terminate_group(process):
    try:
        os.killpg(process.pid, signal.SIGTERM)
    except ProcessLookupError:
        pass
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired:
        os.killpg(process.pid, signal.SIGKILL)
        process.wait(timeout=5)
        raise RuntimeError("Gateway child required forced termination; writer claim retained")
    if process.returncode not in (0, -signal.SIGTERM):
        raise RuntimeError("Unexpected gateway child exit; writer claim retained")


def check_dashboard(local):
    base = "http://127.0.0.1:42641"
    with local.open(base + "/", timeout=3) as reply:
        page = reply.read(65536)
        if reply.headers.get_content_type() != "text/html" or b'<div id="root">' not in page:
            raise RuntimeError("Dashboard HTML missing")
    for extension, types in ((b"js", ("text/javascript", "application/javascript")), (b"css", ("text/css",))):
        asset = re.search(rb'"(/_app/assets/index-[\w-]+\.' + extension + rb')"', page)
        if not asset:
            raise RuntimeError("Dashboard entry asset missing")
        with local.open(base + asset[1].decode("ascii"), timeout=3) as reply:
            if reply.headers.get_content_type() not in types or not reply.read(1):
                raise RuntimeError("Dashboard entry asset unavailable")


def serve_exclusive(*, require_existing):
    init_state(ROOT, require_existing=require_existing)
    env = {k: os.environ[k] for k in ("PATH", "SSL_CERT_FILE", "LANG") if k in os.environ}
    env["HOME"] = "/zeroclaw-data"
    if os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local":
        # Stdio children inherit these in memory. Never serialize the platform header into TOML.
        env.update({k: os.environ[k] for k in ("MARKETEDGE_ACA_STORAGE", "IDENTITY_ENDPOINT", "IDENTITY_HEADER")
                    if k in os.environ})
    env["ZEROCLAW_gateway__web_dist_dir"] = "/usr/share/zeroclawlabs/web/dist"
    key = secret("foundry-api-key")
    if key:
        env["ZEROCLAW_providers__models__custom__telegram__api_key"] = key
    children = []
    stopping = False

    def stop(*_):
        nonlocal stopping
        stopping = True
        for process in reversed(children):
            if process.poll() is None:
                process.terminate()

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    try:
        # Native startup may display the pairing code; retrieve it via the operator console, not ACA logs.
        children.append(subprocess.Popen([ZC, "--config-dir", str(ROOT), *(["daemon"] if native_cron() else ["gateway", "start"])],
                                         env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                         start_new_session=True))
        threading.Thread(target=native_diagnostics, args=(children[0].stdout,), daemon=True).start()
        local = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        for _ in range(90):
            if stopping or children[0].poll() is not None:
                break
            try:
                with local.open("http://127.0.0.1:42641/health", timeout=1) as r:
                    h = json.load(r)
                if h.get("status") == "ok" and h.get("require_pairing") is True:
                    break
            except OSError:
                pass
            time.sleep(1)
        else:
            print("Native gateway health deadline expired.", flush=True)
            raise RuntimeError("native gateway not ready")
        if stopping:
            return
        if children[0].poll() is not None:
            print("Native gateway exited during startup; exit status:", children[0].returncode, flush=True)
            raise RuntimeError("native gateway stopped")
        check_dashboard(local)
        if os.getenv("MARKETEDGE_OWNER_INBOX") == "1":
            if not native_cron():
                raise ValueError("Invalid owner inbox host")
            children.append(subprocess.Popen([RUNNER, "paper-owner-telegram-inbox"], env=planner_env("india", model=True),
                                             start_new_session=True))
        edge = {k: os.getenv(k, "") for k in ("MARKETEDGE_ACA_OWNER_OID", "MARKETEDGE_ACA_TENANT_ID")}
        if native_cron():
            edge["MARKETEDGE_OWNER_AUTOMATIONS"] = "1"
        if os.getenv("MARKETEDGE_ACA_STORAGE") == "replica-local":
            edge.update({k: os.environ[k] for k in ("IDENTITY_ENDPOINT", "IDENTITY_HEADER") if k in os.environ})
            edge["MARKETEDGE_OWNER_COMMANDS"] = "1"
        children.append(subprocess.Popen(["/opt/marketedge/bin/owner-edge"], env=edge, start_new_session=True))
        print("PAPER gateway ready; native cron:", "enabled" if native_cron() else "off", flush=True)
        while not stopping and all(p.poll() is None for p in children):
            time.sleep(0.5)
        if not stopping:
            raise RuntimeError("gateway component stopped")
    finally:
        stop()
        for p in children:
            terminate_group(p)
        reap_descendants()
        flush_data(ROOT)


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["gateway"]:
            serve()
        elif len(sys.argv) == 5 and sys.argv[1] == "child":
            child(*sys.argv[2:])
        elif len(sys.argv) >= 4 and sys.argv[1] == "manual":
            owner_run(*sys.argv[2:])
        else:
            raise ValueError("Expected gateway or fixed PAPER child")
    except (ValueError, KeyError, OSError, RuntimeError) as error:
        # No upstream data or credentials in logs.
        sys.exit(f"PAPER gateway configuration or startup failed ({type(error).__name__}).")
