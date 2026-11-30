"""Use the dashboard's paired /ws/chat protocol, including its approval_response frames."""
import asyncio
import json
import re
import shutil
import subprocess
import sys
import threading
import time
import urllib.request
import uuid
from pathlib import Path

from websockets.asyncio.client import connect

sys.path.insert(0, str(Path(__file__).resolve().parent))
import fixture


def dispatches():
    return [json.loads(line) for line in fixture.DISPATCH.read_text().splitlines()] if fixture.DISPATCH.exists() else []


async def turn(ws, prompt, decision=None):
    before = dispatches()
    await ws.send(json.dumps({"type": "message", "content": prompt}))
    asked = False
    content = ""
    async with asyncio.timeout(140 if decision == "expire" else 35):
        while True:
            event = json.loads(await ws.recv())
            kind = event["type"]
            if kind == "error":
                raise RuntimeError(event)
            if kind == "approval_request":
                assert not asked and decision and event["tool"] == fixture.QUALIFIED[fixture.FORCE], event
                assert "force" in event["arguments_summary"]
                print(f"Gateway requested {event['tool']} {event['arguments_summary']} (test: {decision}).", flush=True)
                asked = True
                await asyncio.sleep(.2)
                assert dispatches() == before, "MCP dispatched before approval"
                if decision == "expire":
                    assert 0 < event["timeout_secs"] <= 120, "Unexpected approval deadline"
                    continue
                await ws.send(json.dumps({"type": "approval_response", "request_id": event["request_id"],
                                          "decision": decision}))
            elif kind in ("done", "message"):
                content = event.get("content") or content
                break
            elif kind == "chunk":
                content += event.get("content", "")
            elif kind == "chunk_reset":
                content = ""
    assert asked == bool(decision)
    if decision in ("deny", "expire"):
        assert dispatches() == before and "denied" in content.lower(), content
    elif decision == "approve":
        assert dispatches() == [*before, {"name": fixture.FORCE, "args": {"mode": "force"}}]
        proposal = json.loads(fixture.PROPOSAL.read_text())
        pick, = proposal["proposedWatchlist"]
        expected = (f"Proposed watchlist (unpublished) for {proposal['targetSession']}: {pick['ticker']}; "
                    f"trigger {pick['trigger']}, ceiling {pick['maxEntry']}, {pick['reason']}.")
        assert content == expected, content
    else:
        assert dispatches() == [*before, {"name": fixture.GET, "args": {}}]
        assert f"Accepted watchlist for {fixture.TARGET}: CUPID." in content, content
    print(content, flush=True)


async def verify(token):
    def session():
        return connect("ws://127.0.0.1:42617/ws/chat?agent=india_swing&session_id=" + str(uuid.uuid4()),
                       subprotocols=["zeroclaw.v1", "bearer." + token], open_timeout=5, close_timeout=2)
    async with session() as ws:
        await turn(ws, fixture.STATUS_PROMPT)
        await turn(ws, fixture.FORCE_PROMPT, "deny")
        await turn(ws, fixture.FORCE_PROMPT, "approve")
        # A single approval was not a persistent grant.
        await turn(ws, fixture.FORCE_PROMPT, "expire")
    assert dispatches() == [{"name": fixture.GET, "args": {}}, {"name": fixture.FORCE, "args": {"mode": "force"}}]
    print("Verified: status only; deny did not dispatch; approve dispatched once; unanswered request did not dispatch.")


def main():
    directory = Path("/tmp/approval-config")
    directory.mkdir()
    shutil.copyfile(Path(__file__).with_name("config.toml"), directory / "config.toml")
    model = fixture.ThreadingHTTPServer(("127.0.0.1", 18765), fixture.Fixture)
    threading.Thread(target=model.serve_forever, daemon=True).start()
    with Path("/tmp/gateway.log").open("w+") as log:
        gw = subprocess.Popen(["/fixtures/bin/zeroclaw", "--config-dir", str(directory), "gateway", "start"],
                              stdout=log, stderr=subprocess.STDOUT)
        try:
            for _ in range(100):
                match = re.search(r"X-Pairing-Code: (\S+)", Path(log.name).read_text())
                if match:
                    break
                if gw.poll() is not None:
                    raise RuntimeError("Fixture gateway exited before pairing")
                time.sleep(.1)
            else:
                raise TimeoutError("Fixture gateway did not become ready")
            req = urllib.request.Request("http://127.0.0.1:42617/pair", method="POST",
                                         headers={"X-Pairing-Code": match[1]})
            with urllib.request.urlopen(req, timeout=5) as response:
                token = json.load(response)["token"]
            asyncio.run(verify(token))
        finally:
            gw.terminate()
            gw.wait(timeout=5)


if __name__ == "__main__":
    main()
