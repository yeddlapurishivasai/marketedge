"""Foreground listener only. Never starts, pairs, configures or publishes a gateway."""
import asyncio
import json
import logging
import os
from pathlib import Path
import re
import signal
import sys
import tempfile
from uuid import UUID

sys.path.insert(0, str(Path(__file__).resolve().parent))
from daemon import configuration, operate
from private_file import check_private

TENANT = "d526fa6e-1799-4b62-b774-984a64102a2d"
API_APP = "46dd4800-5daf-4625-a493-94607daeba42"
API = "https://market-edge-dr-api-01.azurewebsites.net"
BINARY = "/opt/marketedge/bin/marketedge-swing-shadow"
PORTFOLIOS = {"india": "0cc8d4e0-b32f-4008-a30c-49e0920f3e62", "us": "e415ea48-a5ab-4759-a004-95be7bfe63c8"}
FIELDS = {"TG_TRANSPORT", "TG_PLANNER", "TG_PAIRED_TOKEN", "TG_REVIEWED_SHA256"}
NATIVE_PORT = 42641


def credential(raw):
    def fields(pairs):
        if len(pairs) != 2 or {k for k, _ in pairs} != {"clientId", "clientSecret"}:
            raise ValueError("Invalid credential fields")
        return dict(pairs)

    if not isinstance(raw, str) or len(raw) > 8192:
        raise ValueError("Invalid credential")
    obj = json.loads(raw, object_pairs_hook=fields)
    if not isinstance(obj, dict):
        raise ValueError("Expected object")
    client, secret = obj["clientId"], obj["clientSecret"]
    if not isinstance(client, str) or str(UUID(client)) != client or not UUID(client).int:
        raise ValueError("Invalid client ID")
    if not isinstance(secret, str) or not re.fullmatch(r"[!-~]{1,4096}", secret):
        raise ValueError("Invalid credential")
    return {**obj, "tenantId": TENANT, "apiAppId": API_APP}


def settings(source, directory):
    if {k for k in source if k.startswith("TG_")} != FIELDS:
        raise ValueError("Missing or unexpected sidecar setting")
    transport, planner = (credential(source[k]) for k in ("TG_TRANSPORT", "TG_PLANNER"))
    token, pin = source["TG_PAIRED_TOKEN"], source["TG_REVIEWED_SHA256"]
    if (len({transport["clientId"], planner["clientId"], API_APP, TENANT,
             "31a501e5-2ddd-4fba-ad6c-6ca63d5587cc"}) != 5  # exclude the native gateway planner
            or len({transport["clientSecret"], planner["clientSecret"], token}) != 3
            or not re.fullmatch(r"[A-Za-z0-9._~-]{16,512}", token)
            or not re.fullmatch(r"[a-f0-9]{64}", pin)):
        raise ValueError("Invalid or overlapping sidecar binding")
    config = {"enabled": True, "apiBase": API, "settingsBinary": BINARY, "stateDirectory": str(directory),
              "transport": transport,
              "markets": {m: {**planner, "auth": "client-secret", "portfolioId": p} for m, p in PORTFOLIOS.items()}}
    return config, {"MARKETEDGE_TELEGRAM_GATEWAY_" + k: v for k, v in
                    {"PORT": str(NATIVE_PORT), "MARKETS": "india,us", "CONFIG_SHA256": pin, "TOKEN": token}.items()}


def private_tmpfs():
    root = Path("/dev/shm")
    mounts = [line.split() for line in Path("/proc/self/mountinfo").read_text().splitlines()]
    backing = [m for m in mounts if m[4] == str(root)]
    if (os.getuid() != 65534 or os.getgid() != 65534 or root.resolve(strict=True) != root
            or len(backing) != 1 or backing[0][backing[0].index("-") + 1] != "tmpfs"):
        raise ValueError("Expected image UID/GID and local tmpfs")
    return root


def load_config(directory, config):
    root = check_private(directory)
    path = root / "transport.json"
    with open(os.open(path, os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_WRONLY, 0o600),
              "w", encoding="utf-8") as f:
        json.dump(config, f)
    try:
        return configuration(path)
    finally:
        path.unlink()


async def wait_native():
    # ACA starts replica containers concurrently. A TCP accept is not attestation;
    # operate() still checks pairing, reviewed config and exact native inventories.
    async with asyncio.timeout(90):
        while True:
            try:
                _, writer = await asyncio.open_connection("127.0.0.1", NATIVE_PORT)
            except ConnectionRefusedError:
                await asyncio.sleep(1)
            else:
                writer.close()
                await writer.wait_closed()
                return


async def serve(config):
    task = asyncio.current_task()
    asyncio.get_running_loop().add_signal_handler(signal.SIGTERM, task.cancel)
    await wait_native()
    await operate(config, check_settings=True)


def main():
    import resource

    if len(sys.argv) != 1:
        raise ValueError("No bootstrap arguments accepted")
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="marketedge-tg-", dir=private_tmpfs()) as name:
        config, env = settings(os.environ, Path(name))
        os.environ.clear()
        os.environ.update(env)
        asyncio.run(serve(load_config(Path(name), config)))


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    try:
        main()
    except asyncio.CancelledError:
        sys.exit(0)
    except Exception as exc:
        # Errors at this boundary can contain credential JSON or upstream content.
        sys.exit(f"Telegram bootstrap stopped ({type(exc).__name__}); check protected inputs, paired policy and grants.")
