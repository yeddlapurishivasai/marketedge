"""Install-time sealing and fixed-market stdio launch. No production HTTP here."""
import base64
import json
import os
from pathlib import Path
import resource
import stat
import subprocess
import sys
from uuid import UUID

ROOT = Path("/marketedge-swing")
KEYS = ROOT / "keys"  # Outside the workspace, named volume, agent exports, and backups.
CERT = KEYS / "local-cert.pem"
KEY = KEYS / "local-key.pem"
PORTFOLIOS = {"india": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62", "us": "e415ea48-a5ab-4759-a004-95be7bfe63c8"}
BASE = "https://market-edge-dr-api-01.azurewebsites.net"


def openssl(*args, data=b""):
    return subprocess.run(
        [ROOT / "libs/loader", "--library-path", f"{ROOT}/lib:{ROOT}/libs", ROOT / "bin/openssl", *args],
        input=data, capture_output=True, check=True, timeout=30, env={"OPENSSL_CONF": "/dev/null"},
    ).stdout


def validate(raw):
    v = json.loads(raw)
    if set(v) != {"tenant", "api", "client", "secret", "market"} or v["market"] not in PORTFOLIOS:
        raise ValueError()
    for k in ("tenant", "api", "client"):
        if str(UUID(v[k])) != v[k] or UUID(v[k]).int == 0:
            raise ValueError()
    if not isinstance(v["secret"], str) or not 1 <= len(v["secret"]) <= 4096 or "\0" in v["secret"]:
        raise ValueError()
    return v


def protected(path, directory=False):
    s = path.lstat()
    if s.st_uid != 65534 or stat.S_IMODE(s.st_mode) != (0o700 if directory else 0o600):
        raise ValueError()
    if not (stat.S_ISDIR(s.st_mode) if directory else stat.S_ISREG(s.st_mode) and s.st_nlink == 1):
        raise ValueError()


def seal():
    # Only the Windows operator calls this through Docker stdin after authorization.
    raw = sys.stdin.buffer.read(16385)
    if len(raw) > 16384:
        raise ValueError()
    validate(raw)
    if not CERT.exists() and not KEY.exists():
        openssl("req", "-config", "/dev/null", "-x509", "-newkey", "rsa:3072", "-noenc",
                "-days", "3650", "-subj", "/CN=MarketEdge Local Swing Runtime",
                "-keyout", KEY, "-out", CERT)
    protected(KEY)
    protected(CERT)
    ciphertext = openssl("cms", "-encrypt", "-binary", "-aes-256-gcm", "-outform", "DER", CERT, data=raw)
    if unseal(ciphertext) != raw:
        raise ValueError()
    # Only a CMS ciphertext leaves the process. It is not a bearer credential.
    print(base64.b64encode(ciphertext).decode())


def unseal(data):
    protected(KEY)
    protected(CERT)
    return openssl("cms", "-decrypt", "-binary", "-inform", "DER", "-inkey", KEY, "-recip", CERT, data=data)


def main():
    if len(sys.argv) != 2 or os.getuid() != 65534:
        raise ValueError()
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    os.umask(0o077)
    mode = sys.argv[1]
    if mode == "check-helper":
        import ssl
        import yfinance
        assert sys.prefix == str(ROOT / "venv") and sys.base_prefix == str(ROOT)
        assert yfinance.__version__ == "0.2.66" and ssl.create_default_context().cert_store_stats()["x509_ca"]
        openssl("version")
        print(f"Python {sys.version.split()[0]}, pinned yfinance {yfinance.__version__}, venv and CA store OK")
        return
    protected(KEYS, directory=True)
    if mode == "seal":
        seal()
        return
    if mode not in PORTFOLIOS:
        raise ValueError()
    encoded = os.environ["MARKETEDGE_SWING_ENVELOPE"]
    if len(encoded) > 32000:
        raise ValueError()
    v = validate(unseal(base64.b64decode(encoded, validate=True)))
    if v["market"] != mode:
        raise ValueError()
    binary = str(ROOT / "bin/marketedge-swing-shadow")
    os.execve(binary, [binary, "paper-swing-mcp"], {
        "SSL_CERT_FILE": "/etc/ssl/certs/ca-certificates.crt",
        "MARKETEDGE_PAPER_API_BASE": BASE, "MARKETEDGE_PAPER_PORTFOLIO_ID": PORTFOLIOS[mode],
        "MARKETEDGE_PAPER_API_APP_ID": v["api"], "MARKETEDGE_PAPER_TENANT_ID": v["tenant"],
        "MARKETEDGE_PAPER_EXEC_AUTH": "client-secret", "MARKETEDGE_PAPER_EXEC_CLIENT_ID": v["client"],
        "MARKETEDGE_PAPER_EXEC_CLIENT_SECRET": v["secret"], "MARKETEDGE_PAPER_SWING_ACTIONS": "1",
        "MARKETEDGE_CLAW_PYTHON": str(ROOT / "python"),
    })


if __name__ == "__main__":
    try:
        main()
    except Exception:
        sys.exit("Swing child unavailable; check the authorized local runtime and credential binding.")
