"""Isolated Copilot CLI sign-off and offline receipt replay. No broker access."""
import hashlib
import json
import os
import re
import subprocess
from pathlib import Path
from tempfile import TemporaryDirectory
from time import perf_counter
from uuid import uuid4

MODEL = "gpt-6.3-astra"
PLUGIN = Path(__file__).resolve().parent / "astra-review"
PROFILE = PLUGIN / "agents" / "nifty-signoff.agent.md"
AGENT = "nifty-paper-review:nifty-signoff"
FLOOR_PROFILE = PLUGIN / "agents" / "nifty-signoff-r2.agent.md"
FLOOR_AGENT = "nifty-paper-review:nifty-signoff-r2"
FIXED_PROFILE = PLUGIN / "agents" / "nifty-signoff-r4.agent.md"
FIXED_AGENT = "nifty-paper-review:nifty-signoff-r4"
FIRST_RETURN_PROFILE = PLUGIN / "agents" / "nifty-signoff-r5.agent.md"
FIRST_RETURN_AGENT = "nifty-paper-review:nifty-signoff-r5"
FIELDS = {"policy", "decision", "side", "confidence", "market_condition",
          "entry_quality", "stop_quality", "reason"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def parse(text: str, side: str, policy: str = "NSE-R1") -> dict:
    block = re.fullmatch(r"```(?:json)?\s*(.*?)\s*```", text.strip(), flags=re.S)
    result = json.loads(block[1] if block else text)
    require(isinstance(result, dict) and set(result) == FIELDS and result["policy"] == policy,
            "Invalid profile or response schema")
    require(result["side"] == side and result["decision"] in ("APPROVE", "REJECT"),
            "Invalid side or decision")
    require(type(result["confidence"]) is int and 0 <= result["confidence"] <= 100, "Bad confidence")
    require(result["market_condition"] in ("TRENDING", "RANGING", "TRANSITION", "UNCLEAR")
            and result["entry_quality"] in ("STRONG", "FAIR", "WEAK")
            and result["stop_quality"] in ("VALID", "TIGHT", "POOR"), "Bad chart assessment")
    reason = result["reason"]
    require(isinstance(reason, str) and 0 < len(reason.strip()) <= 220, "Bad reason")
    if reason.lstrip().startswith(("=", "+", "-", "@")):
        result["reason"] = "'" + reason
    return result


def prompt(data: dict) -> str:
    text = json.dumps(data, separators=(",", ":"), allow_nan=False)
    require(data["history"][0][0][0] == 25000 and not re.search(r"\d{4}-\d{2}-\d{2}", text),
            "Unmasked prompt")
    require(len(text) < 29000, "Prompt exceeds Windows command length budget")
    return text


def record(path: Path, value: dict):
    with path.open("x", encoding="utf-8") as f:
        json.dump(value, f, allow_nan=False, indent=2)


def invoke(text: str, session_id: str, events: Path, agent_name: str) -> tuple[str, float, dict]:
    args = ["copilot", "--plugin-dir", str(PLUGIN), "--agent", agent_name,
            "--session-id", session_id, "--model", MODEL,
            "--available-tools=ask_user", "--no-ask-user", "--deny-tool=shell,read,write,url",
            "--disable-builtin-mcps", "--no-custom-instructions", "--no-auto-update",
            "--no-remote", "--no-remote-export", "--no-color", "--log-level", "none",
            "--output-format", "json", "--stream", "off", "-p", text]
    with TemporaryDirectory(prefix="nifty-review-") as empty:
        start = perf_counter()
        proc = subprocess.run(args, cwd=empty, stdin=subprocess.DEVNULL, capture_output=True,
                              text=True, encoding="utf-8", timeout=180)
        elapsed = round(perf_counter() - start, 3)
    require(proc.returncode == 0, f"Copilot exit {proc.returncode}; inspect CLI setup before retrying")
    output = [json.loads(line) for line in proc.stdout.splitlines() if line.lstrip().startswith("{")]
    messages = [e["data"] for e in output if e["type"] == "assistant.message"]
    require(len(messages) == 1 and not messages[0].get("toolRequests")
            and not any(e["type"].startswith("tool.") for e in output), "Unexpected tools or replies")
    answer = messages[0]["content"]
    with events.open(encoding="utf-8") as f:
        log = [json.loads(line) for line in f]

    def event(kind):
        found = [e["data"] for e in log if e["type"] == kind]
        require(len(found) == 1, f"Expected exactly one {kind}")
        return found[0]

    agent = event("subagent.selected")
    receipt = event("session.shutdown")
    require(agent["agentName"] == agent_name and not agent["tools"] and receipt["toolDefinitionsTokens"] == 0,
            "Incorrect review agent or tool exposure")
    require(event("user.message")["content"] == text and event("assistant.message")["content"] == answer,
            "CLI transcript mismatch")
    require(set(receipt["modelMetrics"]) == {MODEL}, "Unexpected model")
    metrics = receipt["modelMetrics"][MODEL]
    usage = metrics["usage"]
    require(metrics["requests"]["count"] == 1 and usage["outputTokens"] == messages[0]["outputTokens"],
            "Unexpected model request count or output usage")
    return answer, elapsed, dict(model=MODEL, requests=1, tool_context=0,
                                inputTokens=usage["inputTokens"], outputTokens=usage["outputTokens"],
                                input_plus_output=usage["inputTokens"] + usage["outputTokens"],
                                nano_aiu=receipt["totalNanoAiu"])


class Reviewer:
    """A zero budget is strictly read-only. A nonzero budget includes previous attempts."""

    def __init__(self, cache: Path, max_calls: int = 0):
        require(0 <= max_calls <= 100, "Maximum 100 calls per study")
        self.cache = cache
        self.max_calls = max_calls

    def review(self, day: str, data: dict) -> dict:
        text = prompt(data)
        if "pullback_displacement_points" in data:
            policy, agent, profile = "NSE-R5", FIRST_RETURN_AGENT, FIRST_RETURN_PROFILE
        elif "fixed_target_points" in data:
            policy, agent, profile = "NSE-R4", FIXED_AGENT, FIXED_PROFILE
        elif "minimum_target_points" in data:
            policy, agent, profile = "NSE-R2", FLOOR_AGENT, FLOOR_PROFILE
        else:
            policy, agent, profile = "NSE-R1", AGENT, PROFILE
        key = data["asof_ist"].replace(":", "")
        folder = self.cache / day / "forecasts"
        request = folder / f"{key}.request.json"
        response = folder / f"{key}.json"
        usage = folder / f"{key}.usage.json"
        metadata = dict(model=MODEL, hash=hashlib.sha256(text.encode()).hexdigest(),
                        profile_hash=hashlib.sha256(profile.read_bytes()).hexdigest())
        if request.exists():
            require(response.exists() and usage.exists(), f"Incomplete attempt at {day} {key}; not retrying")
            sent, result, bill = [json.loads(p.read_text(encoding="utf-8"))
                                  for p in (request, response, usage)]
            require(sent["prompt"] == text and all(sent[k] == result[k] == v for k, v in metadata.items()),
                    f"Changed input, profile or model at {day} {key}")
            require(result["verified"] and result["reported_models"] == [MODEL] and not result["tools_used"],
                    "Unverified cached response")
        else:
            require(self.max_calls > 0, f"Missing offline review at {day} {key}; no calls permitted")
            require(not response.exists() and not usage.exists(), "Orphaned model artifacts")
            require(sum(1 for _ in self.cache.rglob("*.request.json")) < self.max_calls,
                    "Review budget reached; no automatic extension")
            uid = str(uuid4())
            home = Path(os.environ.get("COPILOT_HOME", Path.home() / ".copilot"))
            events = home / "session-state" / uid / "events.jsonl"
            require(not events.parent.exists(), "Expected a fresh Copilot session")
            folder.mkdir(parents=True, exist_ok=True)
            record(request, dict(**metadata, prompt=text, session_id=uid))
            answer, elapsed, bill = invoke(text, uid, events, agent)
            result = dict(**metadata, verified=True, reported_models=[MODEL], tools_used=False,
                          response=answer, elapsed_seconds=elapsed)
            record(response, result)
            record(usage, bill)
        require(bill["model"] == MODEL and bill["requests"] == 1 and bill["tool_context"] == 0
                and bill["input_plus_output"] == bill["inputTokens"] + bill["outputTokens"]
                and bill["nano_aiu"] >= 0, "Invalid model receipt")
        return dict(**parse(result["response"], data["eligible"], policy), seconds=result["elapsed_seconds"],
                    input_tokens=bill["inputTokens"], output_tokens=bill["outputTokens"],
                    nano_aiu=bill["nano_aiu"])
