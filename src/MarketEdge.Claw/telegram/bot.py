"""Telegram Bot API transport. No inbound server, redirects, environment proxies or send retries."""
import asyncio
import http.client
import json
import re
import ssl
import time
import unicodedata
from dataclasses import dataclass
from urllib.parse import urlsplit


class BotFailure(Exception):
    def __init__(self, kind: str, retry_after: int = 0):
        super().__init__("Telegram " + kind)
        self.kind, self.retry_after = kind, retry_after


def integer(n, low, high=2**52 - 1):
    return type(n) is int and low <= n <= high


def message_entities(text, entities):
    if not isinstance(entities, (list, tuple)) or len(entities) > 100:
        raise ValueError("invalid message entities")
    boundaries = {0}
    units = 0
    for char in text:
        units += len(char.encode("utf-16-le")) // 2
        boundaries.add(units)
    end = 0
    result = []
    for entity in entities:
        if (not isinstance(entity, dict) or set(entity) != {"type", "offset", "length"}
                or entity["type"] != "bold" or not integer(entity["offset"], end, units)
                or not integer(entity["length"], 1, units)
                or entity["offset"] not in boundaries
                or entity["offset"] + entity["length"] not in boundaries):
            raise ValueError("invalid message entity range")
        end = entity["offset"] + entity["length"]
        result.append(dict(entity))
    return tuple(result)


class Bot:
    def __init__(self, token: str, *, fixture_origin=None):
        if not isinstance(token, str) or not re.fullmatch(r"[1-9][0-9]{0,15}:[A-Za-z0-9_-]{20,128}", token):
            raise BotFailure("invalid credential")
        self._token = token
        self.id = int(token.partition(":")[0])
        self._local_port = None
        if fixture_origin is not None:
            p = urlsplit(fixture_origin)
            if p.scheme != "http" or p.hostname != "127.0.0.1" or not p.port or p.netloc != f"127.0.0.1:{p.port}" or p.path or p.query or p.fragment:
                raise BotFailure("invalid fixture origin")
            self._local_port = p.port

    def _post(self, method, params, timeout):
        conn = (http.client.HTTPConnection("127.0.0.1", self._local_port, timeout)
                if self._local_port else http.client.HTTPSConnection("api.telegram.org", timeout=timeout,
                                                                     context=ssl.create_default_context()))
        # A transport error after writing the request is NOT proof that Telegram didn't send it.
        try:
            conn.request("POST", f"/bot{self._token}/{method}", json.dumps(params).encode(),
                         headers={"Content-Type": "application/json"})
            res = conn.getresponse()
            body = res.read(2_000_001)
            if len(body) > 2_000_000:
                raise BotFailure("uncertain")
            obj = json.loads(body)
            if not isinstance(obj, dict):
                raise BotFailure("uncertain")
            if res.status == 200 and obj.get("ok") is True and "result" in obj:
                return obj["result"]
            if res.status == 429 and obj.get("error_code") == 429:
                retry = obj.get("parameters", {}).get("retry_after")
                raise BotFailure("rate limited", retry if integer(retry, 1, 86400) else 60)
            if 400 <= res.status < 500 and obj.get("ok") is False:
                raise BotFailure("rejected")
            raise BotFailure("uncertain")
        except (OSError, ValueError, UnicodeError, AttributeError, http.client.HTTPException):
            raise BotFailure("uncertain") from None
        finally:
            conn.close()

    async def identify(self):
        me = await asyncio.to_thread(self._post, "getMe", {}, 8)
        if (not isinstance(me, dict) or me.get("is_bot") is not True or me.get("id") != self.id
                or not re.fullmatch(r"[A-Za-z0-9_]{3,32}", str(me.get("username", "")))):
            raise BotFailure("bot identity mismatch")
        return me["username"]

    async def poll(self, offset):
        request = asyncio.create_task(asyncio.to_thread(self._post, "getUpdates", {
            "offset": offset, "timeout": 15, "limit": 25, "allowed_updates": ["message", "callback_query"]}, 22))
        try:
            result = await asyncio.shield(request)
        except asyncio.CancelledError:
            # A cancelled to_thread call otherwise leaves a second long poll running
            # during restart/credential rotation. Wait for the bounded request to exit.
            await asyncio.gather(request, return_exceptions=True)
            raise
        if not isinstance(result, list) or len(result) > 25:
            raise BotFailure("invalid update batch")
        return result

    async def send(self, group, topic, text, buttons=None, *, entities=None):
        if not integer(group, -(2**52 - 1), -1) or not integer(topic, 2):
            raise BotFailure("invalid destination")
        if not isinstance(text, str) or not text.strip():
            raise BotFailure("invalid text")
        if entities is not None:
            try:
                entities = message_entities(text, entities)
                if self._token in text or len(text.encode("utf-16-le")) // 2 > 4096:
                    raise ValueError("invalid formatted text")
            except ValueError:
                raise BotFailure("invalid formatting") from None
        else:
            text = text.replace(self._token, "[redacted]")[:1800]
        fields = {"chat_id": group, "message_thread_id": topic, "text": text,
                  "link_preview_options": {"is_disabled": True}}
        if entities:
            fields["entities"] = list(entities)
        if buttons:
            fields["reply_markup"] = {"inline_keyboard": [buttons]}
        result = await asyncio.to_thread(self._post, "sendMessage", fields, 8)
        if (not isinstance(result, dict) or not isinstance(result.get("chat"), dict) or result["chat"].get("id") != group
                or result.get("message_thread_id") != topic or not integer(result.get("message_id"), 1)):
            raise BotFailure("uncertain")
        return result["message_id"]

    async def answer(self, callback_id):
        await asyncio.to_thread(self._post, "answerCallbackQuery", {"callback_query_id": callback_id}, 5)


@dataclass(frozen=True)
class Incoming:
    sender: int
    group: int
    topic: int
    command: str
    text: str
    message_id: int
    callback_id: str = ""


BOT_SECRET = re.compile(r"(?<!\d)[1-9]\d{0,15}:[A-Za-z0-9_-]{20,128}")
CHALLENGE = re.compile(r"(?<![A-Fa-f0-9])[A-Fa-f0-9]{40}(?![A-Fa-f0-9])")


def parse(update, bot_id, username, now=None):
    """Return only explicit commands, replies to *this bot*, or its scoped keyboard responses."""
    if not isinstance(update, dict):
        return None
    cb = update.get("callback_query")
    if cb is None:
        msg = update.get("message")
        sender = msg.get("from") if isinstance(msg, dict) else None
    elif isinstance(cb, dict) and "message" not in update:
        msg, sender = cb.get("message"), cb.get("from")
    else:
        return None
    if not isinstance(msg, dict) or not isinstance(sender, dict):
        return None
    uid, mid, date = sender.get("id"), msg.get("message_id"), msg.get("date")
    chat = msg.get("chat")
    if (sender.get("is_bot") is not False or not integer(uid, 1) or not integer(mid, 1)
            or not isinstance(chat, dict) or "sender_chat" in msg
            or any(k in msg for k in ("via_bot", "forward_origin", "forward_from", "external_reply", "is_automatic_forward"))
            or not integer(date, 1) or not -15 <= (now if now is not None else time.time()) - date <= 300):
        return None
    group, topic = chat.get("id"), msg.get("message_thread_id", 0)
    private = chat.get("type") == "private" and group == uid and topic == 0
    forum = (chat.get("type") == "supergroup" and chat.get("is_forum") is True
             and msg.get("is_topic_message") is True and integer(group, -(2**52 - 1), -1) and integer(topic, 2))
    if cb is not None:
        author = msg.get("from")
        if (not forum or not isinstance(author, dict) or author.get("id") != bot_id or author.get("is_bot") is not True
                or not isinstance(cb.get("data"), str) or not re.fullmatch(r"tg1:[yn]:[A-Za-z0-9_-]{24}", cb["data"])
                or not isinstance(cb.get("id"), str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}", cb["id"])):
            return None
        return Incoming(uid, group, topic, "callback", cb["data"], mid, cb["id"])
    text = msg.get("text")
    if (not (private or forum) or not isinstance(text, str) or not 1 <= len(text) <= 1500
            or any(unicodedata.category(c) in ("Cf", "Cs") or (ord(c) < 32 and c not in "\r\n\t") for c in text)
            or BOT_SECRET.search(text)):
        return None
    cmd = re.fullmatch(r"/([a-z]+)(?:@([A-Za-z0-9_]{3,32}))?(?:\s+(.+))?", text.strip(), re.DOTALL)
    arg = ""
    if cmd:
        name, mention, arg = cmd.groups()
        if mention and mention.lower() != username.lower():
            return None
        arg = (arg or "").strip()
        if private and name in ("start", "link") and CHALLENGE.fullmatch(arg):
            name = "link"
        elif not forum:
            return None
        elif name == "bind" and CHALLENGE.fullmatch(arg):
            pass
        elif name == "ask" and arg:
            pass
        elif name not in ("status", "preview") or arg:
            return None
    else:
        reply = msg.get("reply_to_message")
        if (not forum or text.lstrip().startswith("/") or not isinstance(reply, dict)
                or not isinstance(reply.get("from"), dict) or reply["from"].get("id") != bot_id
                or reply["from"].get("is_bot") is not True or reply.get("message_thread_id") != topic
                or not isinstance(reply.get("chat"), dict) or reply["chat"].get("id") != group):
            return None
        name, arg = "ask", text.strip()
    if name == "ask" and (CHALLENGE.search(arg) or re.search(r"\btg1:[yn]:[A-Za-z0-9_-]{24}", arg)):
        return None
    return Incoming(uid, group, topic, name, arg, mid)
