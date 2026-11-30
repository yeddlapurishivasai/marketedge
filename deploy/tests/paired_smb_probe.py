"""Disposable SMB fixture payload. Not the gateway entrypoint or a production recovery tool."""
import ctypes
import errno
import hashlib
import json
import os
import re
import secrets
from pathlib import Path
import signal
import sqlite3
import stat
import subprocess
import sys
import time
import tomllib
import urllib.error
import urllib.request

sys.path.insert(0, "/opt/marketedge/aca")
import gateway as g

phase, data_name, fence_name, run = sys.argv[1:]
root = g.ROOT.parent
checkpoint = "mount-verification"
exits = {"writer-fence": 80, "persistent-claim": 81, "second-process-exclusion": 82,
         "config-wal": 83, "native-startup": 84, "native-db-integrity": 86,
         "code-command": 100, "parse-code": 112, "pair-http": 120, "pair-response": 131,
         "unauthenticated-denied": 142, "authenticated-config": 150, "paired-readiness": 165,
         "orderly-drain": 170, "descendant-drain": 171, "sync": 175, "claim-release": 176,
         "key-publish": 71, "check-noreplace": 72, "key-readback": 73,
         "bearer-seal": 74, "bearer-unseal": 75, "hardlink-capability": 76,
         "existing-state-only": 77}


class ProbeError(Exception):
    def __init__(self, number, category):
        self.number, self.category = number, category


def fail(number, category):
    raise ProbeError(number, category)


def stage(name):
    global checkpoint
    checkpoint = name
    info("stage=" + name)


def safe_class(value):
    value = value.lower()
    for i, pattern in enumerate((b"permission denied", b"database is locked", b"read-only",
                                 b"operation not supported", b"invalid argument", b"timed out",
                                 b"access denied", b"sharing violation"), 1):
        if pattern in value:
            return i
    return 0


def pair_failure(error):
    with error:
        body = error.read(8193)
    if len(body) > 8192:
        fail(249, "unknown-pair-failure")
    try:
        obj = json.loads(body)
    except (ValueError, UnicodeError):
        fail(249, "unknown-pair-failure")
    msg = obj.get("error") if isinstance(obj, dict) else None
    if not isinstance(msg, str):
        fail(249, "unknown-pair-failure")
    for prefix, base in (("Device registry error:", 180), ("Token persistence error:", 210)):
        if msg.startswith(prefix):
            reason = msg[len(prefix):].casefold()
            kinds = (("denied", "os error 13"), ("database is locked",), ("read-only", "os error 30"),
                     ("not supported", "os error 95"), ("invalid argument", "os error 22"),
                     ("sharing violation", "os error 16", "resource busy"), ("already exists", "os error 17"),
                     ("not permitted", "os error 1)"), ("no such file", "os error 2)"), ("disk i/o", "os error 5)"),
                     ("hard link", "hard-link", "hard_link"), ("rename", "atomically replace", "atomic replace"),
                     ("temp file", "temporary file"), ("backup",), ("device registry",), ("lock",),
                     ("symlink",), ("sync",), ("save config", "saving config"), ("copy",),
                     ("serialize",), ("changed on disk", "modified since", "externally modified", "changed since"),
                     ("database", "sqlite"), ("open",), ("write",), ("persist",), ("checksum", "fingerprint"))
            idx = next((i for i, words in enumerate(kinds, 1) if any(w in reason for w in words)), 0)
            fail(base + idx, "classified-pair-500")
    fail(249, "unknown-pair-failure")


def require(condition):
    if not condition:
        raise ValueError("probe gate")


def info(flag):
    print("R6 storage probe:", phase, flag, flush=True)


def access(path, payload=None, bearer=None):
    headers = {"Content-Type": "application/json"}
    if bearer:
        headers["Authorization"] = "Bearer " + bearer
    req = urllib.request.Request("http://127.0.0.1:42641" + path,
                                 data=json.dumps(payload).encode() if payload else None,
                                 headers=headers)
    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *args):
            return None
    with urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect()).open(req, timeout=3) as reply:
        return json.load(reply)

def prepare_fresh_key():
    # Scratch only: never initialize or repair existing state.
    stage("hardlink-capability")
    a, b = g.ROOT / ".fixture-a", g.ROOT / ".fixture-b"
    with a.open("xb") as f:
        f.write(b"a")
    try:
        os.link(a, b)
    except OSError as exc:
        if exc.errno not in (errno.EOPNOTSUPP, errno.ENOSYS, errno.EPERM, errno.EACCES):
            raise
        outcome = exc.errno
    else:
        b.unlink()
        outcome = 0
    if "SCRATCH_LOCAL_DRYRUN" not in os.environ:
        require(outcome != 0)
    stage("check-noreplace")
    with b.open("xb") as f:
        f.write(b"b")
    rename = ctypes.CDLL(None, use_errno=True).renameat2
    rename.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    def publish(source, target):
        if rename(-100, os.fsencode(source), -100, os.fsencode(target), 1):
            raise OSError(ctypes.get_errno(), "no-replace")
    try:
        publish(a, b)
    except FileExistsError:
        require(a.read_bytes() == b"a" and b.read_bytes() == b"b")
    else:
        fail(72, "noreplace-not-enforced")
    stage("key-publish")
    key_path = g.ROOT / ".secret_key"
    require(not os.path.lexists(key_path))
    temp = g.ROOT / (".probe-key-" + secrets.token_hex(16))
    material = secrets.token_hex(32).encode("ascii")
    with temp.open("xb") as f:
        require(stat.S_IMODE(os.fstat(f.fileno()).st_mode) == 0o600)
        f.write(material)
        f.flush()
        os.fsync(f.fileno())
    g.sync_dir(g.ROOT)
    publish(temp, key_path)
    g.sync_dir(g.ROOT)
    g.flush_data(g.ROOT)
    stage("key-readback")
    require(stat.S_ISREG(key_path.lstat().st_mode) and stat.S_IMODE(key_path.lstat().st_mode) == 0o600)
    require(secrets.compare_digest(material, key_path.read_bytes()))
    return outcome


def wrap(data, encrypt):
    name = "PROBE_WRAP_PUBLIC" if encrypt else "PROBE_WRAP_PRIVATE"
    pem = os.environ.pop(name).encode("ascii")
    fd = os.memfd_create("ephemeral-probe-key")
    try:
        os.write(fd, pem)
        os.lseek(fd, 0, os.SEEK_SET)
        args = ["openssl", "pkeyutl", "-encrypt" if encrypt else "-decrypt"]
        if encrypt:
            args.append("-pubin")
        for opt in ("rsa_padding_mode:oaep", "rsa_oaep_md:sha256", "rsa_mgf1_md:sha256"):
            args.extend(["-pkeyopt", opt])
        result = subprocess.run(args + ["-inkey", "/proc/self/fd/" + str(fd)], input=data, pass_fds=(fd,),
                                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=5,
                                env={"PATH": os.environ["PATH"]})
        require(result.returncode == 0 and result.stdout)
        return result.stdout
    finally:
        os.close(fd)


def pair_and_check(env, health, config):
    if phase == "remount":
        stage("bearer-unseal")
        token = wrap((root / "sealed-fixture.bin").read_bytes(), False).decode("ascii")
        require(tomllib.loads(config.read_text())["gateway"]["paired_tokens"])
        check_auth(token, config)
        return
    stage("code-command")
    try:
        cli = subprocess.run([g.ZC, "--config-dir", str(g.ROOT), "gateway", "get-paircode",
                              "--new", "--host", "127.0.0.1", "--port", "42641", "--json"],
                             env=env, capture_output=True, timeout=15)
    except subprocess.TimeoutExpired:
        fail(110, "cli-timeout")
    if cli.returncode != 0:
        n = safe_class(cli.stderr + cli.stdout)
        info("native-cli-exit=" + str(cli.returncode))
        fail(100+n, "cli-nonzero-class-" + str(n))
    stage("parse-code")
    try:
        result = json.loads(cli.stdout)
    except (ValueError, UnicodeError):
        # A diagnostic prefix is not a pairing proof. Accept exactly one complete JSON object
        # line with the machine-output field, never extract a code from diagnostic text.
        candidates = []
        for line in cli.stdout.splitlines():
            if line.lstrip().startswith(b"{"):
                try:
                    obj = json.loads(line)
                except (ValueError, UnicodeError):
                    continue
                if isinstance(obj, dict) and "pairing_code" in obj:
                    candidates.append(obj)
        if len(candidates) != 1:
            fail(112, "missing-or-ambiguous-cli-json")
        result = candidates[0]
        info("parse=one-machine-object-with-diagnostics")
    del cli
    if not isinstance(result, dict) or not isinstance(result.get("pairing_code"), str) or not result["pairing_code"]:
        fail(113, "cli-json-missing-code")
    stage("pair-http")
    try:
        reply = access("/api/pair", {"code": result["pairing_code"], "device_name": "disposable-r6", "device_type": "probe"})
    except urllib.error.HTTPError as error:
        if error.code == 500:
            pair_failure(error)
        statuses = [400, 401, 403, 404, 409, 429, 500, 503]
        fail(121 + (statuses.index(error.code) if error.code in statuses else 8), "pair-http-" + str(error.code))
    del result
    stage("pair-response")
    if not isinstance(reply, dict) or reply.get("paired") is not True:
        fail(131, "pair-not-accepted")
    if reply.get("persisted") is not True:
        n = safe_class(json.dumps({k: reply.get(k) for k in ("error", "reason", "message", "warning")}).encode())
        fail(132+n, "pair-not-persisted-class-" + str(n))
    token = reply.get("token")
    if not isinstance(token, str) or not token:
        fail(141, "no-usable-bearer")
    del reply
    check_auth(token, config)
    stage("bearer-seal")
    ciphertext = wrap(token.encode("ascii"), True)
    with (root / "sealed-fixture.bin").open("xb") as sink:
        sink.write(ciphertext)
        sink.flush()
        os.fsync(sink.fileno())


def check_auth(token, config):
    stage("unauthenticated-denied")
    try:
        access("/api/config")
    except urllib.error.HTTPError as error:
        if error.code not in (401, 403):
            fail(143, "unexpected-unauthenticated-status")
    else:
        fail(144, "unprotected-config")
    stage("authenticated-config")
    try:
        secured = access("/api/config", bearer=token)
    except urllib.error.HTTPError as error:
        statuses = [400, 401, 403, 404, 409, 429, 500, 503]
        fail(151 + (statuses.index(error.code) if error.code in statuses else 8), "authenticated-http-" + str(error.code))
    if not isinstance(secured, dict) or not secured:
        fail(160, "empty-authenticated-config")
    del secured, token
    stage("paired-readiness")
    h = access("/health")
    require(h.get("status") == "ok" and h.get("require_pairing") is True)
    require(tomllib.loads(config.read_text())["gateway"]["paired_tokens"])


def contender(code, *args):
    completed = subprocess.run([sys.executable, "-IB", "-c",
                                "import sys,errno;from pathlib import Path;"
                                "sys.path.insert(0,'/opt/marketedge/aca');import gateway as g\n" + code, *args],
                               timeout=15, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    require(completed.returncode == 0)


def main():
    global checkpoint
    require(re.fullmatch(r"[a-f0-9]{16}", run) and data_name == f"r6p-{run}-d" and fence_name == f"r6p-{run}-f")
    if phase not in ("write", "remount") or not os.getuid() == os.getgid() == 65534:
        sys.exit(19)
    for path, share, nobrl in ((root, data_name, True), (g.FENCE, fence_name, False)):
        base = 20 if nobrl else 45
        try:
            fs, device, opts = g.mount_at(path)
        except ValueError:
            sys.exit(base)
        if fs not in ("cifs", "smb3"):
            sys.exit(base + {"9p": 1, "virtiofs": 2, "fuse": 3, "overlay": 4,
                             "ext4": 5, "tmpfs": 6}.get(fs, 7))
        if device.lower() != "//marketedgeclawdata01.file.core.windows.net/" + share:
            sys.exit(base + (8 if share not in device.lower() else 9))
        if ("nobrl" in opts) != nobrl:
            sys.exit(base + 10)
        if nobrl and "cache=strict" not in opts:
            sys.exit(base + 11)
        meta = path.stat()
        if not meta.st_uid == meta.st_gid == 65534:
            sys.exit(base + 12)
        if stat.S_IMODE(meta.st_mode) != 0o700:
            sys.exit(base + 13)
    if g.SECRETS.exists():
        sys.exit(70)
    if phase == "remount":
        # This is process-local, after verifying both UNC sources are the disposable shares.
        os.environ["CONTAINER_APP_NAME"] = "market-edge-claw-01"
    elif os.getenv("CONTAINER_APP_NAME") == "market-edge-claw-01":
        fail(77, "refuse-bootstrap-in-preservation-mode")
    os.umask(0o077)
    g.enable_subreaper()
    checkpoint = "writer-fence"
    with g.writer_fence():
        checkpoint = "persistent-claim"
        marker, nonce = g.claim_data(root)
        checkpoint = "second-process-exclusion"
        contender("try: f=g.writer_fence()\nexcept OSError as e: sys.exit(0 if e.errno in (errno.EAGAIN,errno.EACCES) else 2)\nsys.exit(1)")
        contender("try: g.claim_data(g.ROOT.parent)\nexcept FileExistsError: sys.exit(0)\nsys.exit(1)")
        manifest = root / "probe-result.json"
        config = g.ROOT / "config.toml"
        fixture = root / "probe.db"
        checkpoint = "config-wal"
        if phase == "write":
            require(not any(p.exists() for p in (g.ROOT, manifest, fixture)))
            g.init_state(g.ROOT, require_existing=False)
            # No MCP children, provider requests, owner edge or notification processes in this storage fixture.
            raw = config.read_text()
            require(raw.count("[mcp]\nenabled = true") == 1)
            config.write_text(raw.replace("[mcp]\nenabled = true", "[mcp]\nenabled = false"))
            require(stat.S_IMODE(config.stat().st_mode) == 0o600)
            unsupported_link = prepare_fresh_key()
        else:
            stage("existing-state-only")
            baseline = json.loads(manifest.read_text())
            require(baseline["run"] == run and hashlib.sha256(config.read_bytes()).hexdigest() == baseline["config"])
            require(hashlib.sha256((g.ROOT / ".secret_key").read_bytes()).hexdigest() == baseline["key"])
            require(os.environ["CONTAINER_APP_NAME"] == "market-edge-claw-01")
            g.init_state(g.ROOT, require_existing=True)
            require(hashlib.sha256(config.read_bytes()).hexdigest() == baseline["config"])
            require(hashlib.sha256((g.ROOT / ".secret_key").read_bytes()).hexdigest() == baseline["key"])
            checkpoint = "config-wal"
        db = sqlite3.connect(fixture.as_uri() + ("?mode=rwc" if phase == "write" else "?mode=rw"), uri=True)
        try:
            if phase == "write":
                require(db.execute("PRAGMA journal_mode=WAL").fetchone() == ("wal",))
                db.execute("PRAGMA synchronous=FULL")
                db.execute("CREATE TABLE probe(run TEXT NOT NULL)")
                db.execute("INSERT INTO probe VALUES (?)", (run,))
                db.commit()
            require(db.execute("PRAGMA journal_mode").fetchone() == ("wal",))
            require(db.execute("SELECT run FROM probe").fetchall() == [(run,)])
            require(db.execute("PRAGMA integrity_check").fetchall() == [("ok",)])
        finally:
            db.close()
        checkpoint = "native-startup"
        env = {"HOME": str(root), "PATH": os.environ["PATH"], "LANG": "C.UTF-8"}
        proc = subprocess.Popen([g.ZC, "--config-dir", str(g.ROOT), "gateway", "start"], env=env,
                                start_new_session=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            for _ in range(75):
                require(proc.poll() is None)
                try:
                    health = access("/health")
                    if health.get("status") == "ok" and health.get("require_pairing") is True:
                        break
                except OSError:
                    pass
                time.sleep(1)
            else:
                raise TimeoutError()
            if phase == "remount":
                stage("paired-readiness")
                require(tomllib.loads(config.read_text())["gateway"]["paired_tokens"])
            pair_and_check(env, health, config)
        finally:
            # Preserve the primary failure, even if shutdown produces another one.
            prior = sys.exc_info()[0] is not None
            prior_stage = checkpoint
            try:
                stage("orderly-drain")
                g.terminate_group(proc)
                stage("descendant-drain")
                g.reap_descendants()
            except (OSError, RuntimeError, subprocess.SubprocessError):
                if not prior:
                    raise
                info("secondary-drain-failure")
            finally:
                if prior:
                    checkpoint = prior_stage
        checkpoint = "native-db-integrity"
        records = {}
        for path in g.ROOT.rglob("*"):
            if path.is_file():
                with path.open("rb") as f:
                    if f.read(16) != b"SQLite format 3\x00":
                        continue
                cn = sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)
                try:
                    require(cn.execute("PRAGMA integrity_check").fetchall() == [("ok",)])
                    records[str(path.relative_to(g.ROOT))] = cn.execute("PRAGMA journal_mode").fetchone()[0]
                finally:
                    cn.close()
        require("wal" in records.values())
        if phase == "write":
            with manifest.open("x") as f:
                json.dump({"run": run, "config": hashlib.sha256(config.read_bytes()).hexdigest(), "dbs": records,
                           "key": hashlib.sha256((g.ROOT / ".secret_key").read_bytes()).hexdigest(),
                           "link_errno": unsupported_link}, f)
                f.flush()
                os.fsync(f.fileno())
        else:
            require(records == baseline["dbs"])
            require(hashlib.sha256(config.read_bytes()).hexdigest() == baseline["config"])
            require(hashlib.sha256((g.ROOT / ".secret_key").read_bytes()).hexdigest() == baseline["key"])
        stage("sync")
        g.flush_data(root)
        stage("claim-release")
        g.release_data(marker, nonce)
    info("PASS")


try:
    main()
except ProbeError as error:
    info("FAILED " + error.category)
    sys.exit(error.number)
except Exception as error:
    # Never include native output, credentials, exception text or file contents.
    info("FAILED " + checkpoint + " " + type(error).__name__ + " errno=" + str(getattr(error, "errno", None)))
    sys.exit(exits.get(checkpoint, 90))
