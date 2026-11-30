"""Network-none, disposable ZeroClaw WebSocket approval fixture. No call reaches the Rust tool."""
import hashlib
import http.server
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import threading
import time
import urllib.request

from websockets.sync.client import connect

sys.path.insert(0, "/fixture")
import pilot

ROOT = Path("/zeroclaw-data/fixture-chat-preview")
CONF = ROOT / "config.toml"


def proxy(m):
    assert m in pilot.PORTFOLIOS and os.environ["MARKETEDGE_PAPER_MARKET"] == m
    assert hashlib.sha256(os.environ["MARKETEDGE_FOUNDRY_API_KEY"].encode()).hexdigest() == (ROOT / "challenge").read_text()
    p = subprocess.Popen(["/fixture/runner", "paper-mcp"], text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         stderr=subprocess.DEVNULL)
    try:
        for line in sys.stdin:
            q = json.loads(line)
            if q.get("method") == "tools/call":
                assert q["params"]["name"] == pilot.PREVIEW and q["params"]["arguments"] == {"mode":"force"}
                with (ROOT / (m+".markers")).open("a") as f:
                    f.write("inert-marker\n")
                print(json.dumps({"jsonrpc":"2.0","id":q["id"],"result":{"content":[{"type":"text","text":"inert marker only"}]}}),flush=True)
            elif q["method"] in ("initialize","notifications/initialized","tools/list","ping"):
                p.stdin.write(line); p.stdin.flush()
                if "id" in q:
                    print(p.stdout.readline().strip(),flush=True)
            elif "id" in q:
                print(json.dumps({"jsonrpc":"2.0","id":q["id"],"error":{"code":-32601,"message":"fixture refuses"}}),flush=True)
    finally:
        p.kill(); p.wait()


class Model(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        if self.path != "/v1/chat/completions":
            self.send_error(404); return
        n = int(self.headers["Content-Length"])
        assert 0 < n < 4_000_000
        body = json.loads(self.rfile.read(n))
        name = self.server.want
        message = {"role":"assistant","content":"fixture complete"}
        finish = "stop"
        if name:
            names = [t["function"]["name"] for t in body.get("tools", [])]
            assert [x for x in names if x.endswith("__"+name.split("__", 1)[1])] == [name], "Unexpected market discovery"
            self.server.want = None
            message = {"role":"assistant","tool_calls":[{"id":"call_"+secrets.token_hex(4),"type":"function",
                        "function":{"name":name,"arguments":json.dumps(getattr(self.server, "args", {"mode":"force"}))}}]}
            finish = "tool_calls"
        base = {"id":"chatcmpl-fixture","model":pilot.MODEL,"created":1}
        if body.get("stream"):
            if finish == "tool_calls":
                message["tool_calls"][0]["index"] = 0
            events = [{**base,"object":"chat.completion.chunk","choices":[{"index":0,"delta":d,"finish_reason":f}]}
                      for d,f in [(message,None),({},finish)]]
            out = ("".join("data: "+json.dumps(e)+"\n\n" for e in events)+"data: [DONE]\n\n").encode()
            typ = "text/event-stream"
        else:
            out = json.dumps({**base,"object":"chat.completion","choices":[{"index":0,"message":message,"finish_reason":finish}]}).encode()
            typ = "application/json"
        self.send_response(200); self.send_header("Content-Type",typ); self.send_header("Content-Length",str(len(out)))
        self.end_headers(); self.wfile.write(out)


def frames_until(ws, want):
    deadline = time.monotonic()+25
    while time.monotonic() < deadline:
        frame=json.loads(ws.recv(timeout=max(.1,deadline-time.monotonic())))
        if frame.get("type") == want:
            return frame
        if frame.get("type") in ("error","done") and want != "done":
            raise AssertionError(f"Native {frame['type']} before {want}")
    raise AssertionError(f"Timed out waiting for {want}")


def run(approved):
    assert list(Path("/sys/class/net").iterdir()) == [Path("/sys/class/net/lo")]
    model=http.server.ThreadingHTTPServer(("127.0.0.1",0), Model)
    model.want=None
    threading.Thread(target=model.serve_forever,daemon=True).start()
    token="zc_"+secrets.token_hex(32)
    text=approved.replace('uri = "'+pilot.ENDPOINT+'"',f'uri = "http://127.0.0.1:{model.server_port}/v1"').replace(
        'wire_api = "responses"', 'wire_api = "chat_completions"\nnative_tools = true').replace(
        f'command = "{pilot.ROOT}/shared/marketedge-swing-shadow"', 'command = "/marketedge-swing/python"')
    for m in pilot.PORTFOLIOS:
        text=text.replace('args = ["paper-mcp"]',f'args = ["-IB", "/fixture/approval.py", "child", "{m}"]',1)
    CONF.write_text(text+'\n[gateway]\nhost = "127.0.0.1"\nport = 42618\nrequire_pairing = true\npaired_tokens = '+json.dumps([token])+'\n')
    gw=subprocess.Popen(["zeroclaw","--config-dir",str(ROOT),"gateway","start"],stdin=subprocess.DEVNULL,
                        stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        for _ in range(80):
            try:
                with urllib.request.urlopen("http://127.0.0.1:42618/health",timeout=1) as resp:
                    h=json.load(resp)
                assert h["require_pairing"] and h["paired"]
                break
            except OSError:
                assert gw.poll() is None, "Disposable gateway startup failed"
                time.sleep(.15)
        else:
            raise AssertionError("Disposable gateway unavailable")
        for m in pilot.PORTFOLIOS:
            name=f"marketedge_{m}_paper__"+pilot.PREVIEW
            marker=ROOT/(m+".markers")
            def count():
                return len(marker.read_text().splitlines()) if marker.exists() else 0
            with connect(f"ws://127.0.0.1:42618/ws/chat?agent={m}_swing&session_id={m}-approval-fixture",
                         additional_headers={"Authorization":"Bearer "+token},proxy=None,open_timeout=5) as ws:
                frames_until(ws,"session_start")
                for decision in ("deny","approve","deny"):
                    prior=count(); model.want=name
                    ws.send(json.dumps({"type":"message","content":f"Request explicitly the {m} force-mode preview gate fixture"}))
                    req=frames_until(ws,"approval_request")
                    assert req["tool"] == name and count()==prior
                    ws.send(json.dumps({"type":"approval_response","request_id":req["request_id"],"decision":decision}))
                    frames_until(ws,"done")
                    assert count()==prior+int(decision=="approve")
                assert count()==1
            print(m,"paired WS: deny=0, approve-once=1 inert marker, repeat deny=0; no Rust tools/call",flush=True)
    finally:
        gw.terminate()
        try: gw.wait(5)
        except subprocess.TimeoutExpired: gw.kill(); gw.wait()
        model.shutdown(); model.server_close(); CONF.write_text(approved)


if __name__=="__main__":
    proxy(sys.argv[2])
