import contextlib
import json
import threading
import unittest
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from unittest.mock import patch

from control_api import ControlApi, ControlApiError, DeliveryClaim, EntraCredential, _Http

PORTFOLIO = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
OTHER_PORTFOLIO = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"
TENANT = "cccccccc-cccc-4ccc-8ccc-cccccccccccc"
CLIENT = "dddddddd-dddd-4ddd-8ddd-dddddddddddd"
AUDIENCE = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee"
TOKEN = "fixture-token"
BOT_ID, OWNER_ID, CHAT_ID, TOPIC = 1234, 5678, -123456, 2
BOT_TOKEN = f"{BOT_ID}:" + "s" * 32
CHALLENGE = "a1" * 20
LISTENER_ID = "f0000000-0000-4000-8000-000000000003"
DELIVERY_ID = "f0000000-0000-4000-8000-000000000001"
LEASE_ID = "f0000000-0000-4000-8000-000000000002"
TRANSPORT_PATH = "/api/telegram/transport"
OUTBOX_SEND = {
    "chatId": CHAT_ID, "messageThreadId": TOPIC, "text": "daily update", "botVersion": 5,
    "portfolioId": PORTFOLIO, "routeVersion": 9,
}


@contextlib.contextmanager
def api_server(route):
    seen = []

    class Handler(BaseHTTPRequestHandler):
        def dispatch(self):
            body = self.rfile.read(int(self.headers.get("Content-Length", "0")))
            seen.append((self.command, self.path, self.headers, body))
            code, headers, response = route(self.command, self.path, self.headers, body)
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            for key, value in headers.items():
                self.send_header(key, value)
            self.end_headers()
            if response is not None:
                self.wfile.write(response if isinstance(response, bytes) else json.dumps(response).encode())

        do_GET = do_POST = dispatch

        def log_message(self, *_):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.02})
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_port}", seen
    finally:
        server.shutdown()
        server.server_close()
        thread.join()


class ControlApiTests(unittest.TestCase):
    def credentials(self):
        return EntraCredential(TENANT, CLIENT, AUDIENCE, "fixture-secret")

    def test_scoped_entra_request_uses_fixed_authority_and_only_mapped_market(self):
        with api_server(lambda *_: (204, {}, None)) as (origin, seen):
            api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
            expected = {
                "access_token": TOKEN, "token_type": "bearer", "expires_in": "3600",
            }
            with patch.object(api._token._http, "json", return_value=expected) as issue:
                self.assertEqual(api._token.get(), TOKEN)
                self.assertEqual(api._token.get(), TOKEN)
                issue.assert_called_once()
                (_, url), options = issue.call_args
                self.assertEqual(url, f"https://login.microsoftonline.com/{TENANT}/oauth2/v2.0/token")
                self.assertEqual(
                    urllib.parse.parse_qs(options["body"].decode("ascii"))["scope"],
                    [f"api://{AUDIENCE}/.default"],
                )
            with self.assertRaises(ControlApiError):
                api._portfolio("us")
            self.assertEqual(seen, [])
            self.assertNotIn("fixture-secret", repr(api._token._credential))

    def test_rejects_non_origin_configuration(self):
        for invalid in (
            "http://remote.invalid", "https://remote.invalid/api", "https://user@remote.invalid",
            "https://remote.invalid?x=1", "https://remote.invalid/#", "https://remote.invalid\\t",
        ):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                ControlApi(invalid, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
        with self.assertRaises(ValueError):
            ControlApi(
                "https://remote.invalid", {"india": PORTFOLIO, "us": PORTFOLIO},
                self.credentials(), LISTENER_ID,
            )

    def test_http_errors_no_redirect_and_never_report_bodies_or_urls(self):
        def route(_, path, *_args):
            if path == "/redirect":
                return 307, {"Location": "/other"}, b"server-secret"
            if path == "/rate":
                return 429, {"Retry-After": "86400"}, b"server-secret"
            return 500, {}, b"server-secret"

        with api_server(route) as (origin, seen):
            client = _Http()
            for path, code, ambiguous, retry in (
                ("/redirect", 307, False, None),
                ("/rate", 429, False, 86400),
                ("/failure", 500, True, None),
            ):
                with self.assertRaises(ControlApiError) as failure:
                    client.json("mutation", origin + path, body=b"{}", mutation=True)
                error = failure.exception
                self.assertEqual((error.status, error.ambiguous, error.retry_after), (code, ambiguous, retry))
                self.assertNotIn(origin, str(error))
                self.assertNotIn("server-secret", str(error))
            self.assertEqual([request[1] for request in seen], ["/redirect", "/rate", "/failure"])

    def test_ambiguous_invalid_write_response_is_not_retried(self):
        with api_server(lambda *_: (200, {}, b'{"a":1,"a":2}')) as (origin, seen):
            with self.assertRaises(ControlApiError) as failure:
                _Http().json("mutation", origin + "/", body=b"{}", mutation=True)
            self.assertTrue(failure.exception.ambiguous)
            self.assertEqual(len(seen), 1)

    def test_leased_link_and_resolve_validate_owner_and_local_portfolio(self):
        active = {
            "portfolioId": PORTFOLIO, "market": "india", "enabled": True,
            "chatId": str(CHAT_ID), "messageThreadId": TOPIC, "botVersion": 5, "routeVersion": 9,
        }
        state = {"botUserId": str(BOT_ID), "botVersion": 5, "nextOffset": 11, "linkedSenderId": str(OWNER_ID)}
        replies = iter([
            {**state, "routes": [active, {**active, "market": "us", "portfolioId": OTHER_PORTFOLIO}]},
            {**state, "routes": [{**active, "portfolioId": OTHER_PORTFOLIO}]},
            {**state, "routes": [{**active, "enabled": False, "chatId": None, "messageThreadId": None}]},
            {**state, "routes": [active]},
        ])

        def route(_, path, *_args):
            if path == f"{TRANSPORT_PATH}/session":
                return 200, {}, {**state, "routes": [active], "token": BOT_TOKEN}
            if path == f"{TRANSPORT_PATH}/verify":
                return 204, {}, None
            if path == f"{TRANSPORT_PATH}/heartbeat":
                return 200, {}, next(replies)
            return 404, {}, None

        with api_server(route) as (origin, seen):
            api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
            with patch.object(api._token, "get", return_value=TOKEN):
                session = api.session()
                self.assertEqual(session.token, BOT_TOKEN)
                self.assertEqual(session.linked_sender_id, OWNER_ID)
                self.assertEqual(session.routes[0].portfolio_id, PORTFOLIO)
                self.assertNotIn(BOT_TOKEN, repr(session))
                api.verify(5, "synthetic-challenge", OWNER_ID, OWNER_ID, None)
                api.verify(5, CHALLENGE, OWNER_ID, OWNER_ID, None)
                api.verify(5, CHALLENGE, OWNER_ID, CHAT_ID, TOPIC)
                binding = api.resolve(5, OWNER_ID, CHAT_ID, TOPIC, "ask")
                self.assertEqual(binding.portfolio_id, PORTFOLIO)
                self.assertIsNone(api.resolve(5, OWNER_ID, CHAT_ID, TOPIC, "status"))
                self.assertIsNone(api.resolve(5, OWNER_ID, CHAT_ID, TOPIC, "status"))
                self.assertIsNone(api.resolve(5, 999, CHAT_ID, TOPIC, "status"))
                self.assertIsNone(api.resolve(5, OWNER_ID, CHAT_ID, TOPIC, "trade"))

            self.assertEqual(len(seen), 7)
            self.assertEqual(json.loads(seen[1][3]), {
                "listenerId": LISTENER_ID, "botVersion": 5, "code": CHALLENGE,
                "senderId": str(OWNER_ID), "chatId": str(OWNER_ID), "messageThreadId": None,
                "chatType": "private", "isForum": False,
            })
            self.assertEqual(json.loads(seen[2][3]), {
                "listenerId": LISTENER_ID, "botVersion": 5, "code": CHALLENGE,
                "senderId": str(OWNER_ID), "chatId": str(CHAT_ID), "messageThreadId": TOPIC,
                "chatType": "supergroup", "isForum": True,
            })
            self.assertEqual(json.loads(seen[3][3]), {"listenerId": LISTENER_ID, "botVersion": 5})
            for method, path, headers, body in seen:
                self.assertEqual(method, "POST")
                self.assertTrue(path.startswith(TRANSPORT_PATH))
                self.assertEqual(headers["Authorization"], f"Bearer {TOKEN}")
                self.assertEqual(json.loads(body)["listenerId"], LISTENER_ID)
            self.assertNotIn("text", json.loads(seen[-1][3]))

    def test_bootstraps_unlinked_owner_and_sends_only_supported_offset_fields(self):
        state = {"botUserId": str(BOT_ID), "botVersion": 5, "nextOffset": 0, "linkedSenderId": None, "routes": []}

        def route(_, path, *_args):
            if path == f"{TRANSPORT_PATH}/session":
                return 200, {}, {**state, "token": BOT_TOKEN}
            if path == f"{TRANSPORT_PATH}/heartbeat":
                return 200, {}, {**state, "nextOffset": 1 << 31}
            return 404, {}, None

        with api_server(route) as (origin, seen):
            api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
            with patch.object(api._token, "get", return_value=TOKEN):
                session = api.session()
                self.assertIsNone(session.linked_sender_id)
                self.assertEqual(session.routes, ())
                self.assertEqual(session.token, BOT_TOKEN)
                self.assertEqual(api.heartbeat(5, 1 << 31).next_offset, 1 << 31)
                with self.assertRaises(ValueError):
                    api.heartbeat(5, (1 << 31) + 1)
            self.assertEqual([json.loads(call[3]) for call in seen], [
                {"listenerId": LISTENER_ID},
                {"listenerId": LISTENER_ID, "botVersion": 5, "nextOffset": 1 << 31},
            ])

    def test_claim_begin_replays_only_identical_ack_after_ambiguous_reply(self):
        ack_replies = iter([(500, {}, b"secret never echoed"), (204, {}, None)])

        def route(_, path, *_args):
            if path.endswith("/claim"):
                return 200, {}, {"deliveryId": DELIVERY_ID, "leaseId": LEASE_ID}
            if path.endswith("/begin"):
                return 200, {}, {**OUTBOX_SEND, "entities": [{"type": "bold", "offset": 0, "length": 5}]}
            if path.endswith("/ack"):
                return next(ack_replies)
            if path.endswith("/heartbeat"):
                return 200, {}, {
                    "botUserId": str(BOT_ID), "botVersion": 5, "nextOffset": 0, "linkedSenderId": str(OWNER_ID),
                    "routes": [{"portfolioId": PORTFOLIO, "market": "india", "enabled": True,
                                "chatId": str(CHAT_ID), "messageThreadId": TOPIC,
                                "botVersion": 5, "routeVersion": 9}],
                }
            return 400, {}, None

        with api_server(route) as (origin, seen):
            api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
            with patch.object(api._token, "get", return_value=TOKEN):
                claim = api.claim_outbox(5)
                self.assertEqual(claim.delivery_id, DELIVERY_ID)
                outgoing = api.begin_outbox(claim)
                self.assertEqual((outgoing.chat_id, outgoing.message_thread_id), (CHAT_ID, TOPIC))
                self.assertEqual((outgoing.portfolio_id, outgoing.route_version), (PORTFOLIO, 9))
                self.assertNotIn("daily update", repr(outgoing))
                self.assertEqual(outgoing.entities, ({"type": "bold", "offset": 0, "length": 5},))
                api.ack_outbox(claim, "retry", retry_after_seconds=86400)
            self.assertEqual(len(seen), 5)
            lease_request = {"listenerId": LISTENER_ID, "botVersion": 5, "leaseId": LEASE_ID}
            self.assertEqual(json.loads(seen[1][3]), lease_request)
            self.assertEqual(json.loads(seen[3][3]), {**lease_request,
                "outcome": "retry", "retryAfterSeconds": 86400,
            })
            self.assertEqual((seen[3][0], seen[3][1], seen[3][3]), (seen[4][0], seen[4][1], seen[4][3]))

    def test_outbox_never_replays_begin_or_retries_rejected_ack(self):
        def route(_, path, *_args):
            if path.endswith("/claim"):
                return 200, {}, {"deliveryId": DELIVERY_ID, "leaseId": LEASE_ID}
            if path.endswith("/begin"):
                return 500, {}, b"ambiguous begin"
            return 409, {}, b"expired ACK"

        with api_server(route) as (origin, seen):
            api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
            with patch.object(api._token, "get", return_value=TOKEN):
                claim = api.claim_outbox(5)
                with self.assertRaises(ControlApiError) as begin:
                    api.begin_outbox(claim)
                self.assertTrue(begin.exception.ambiguous)
                with self.assertRaises(ControlApiError) as ack:
                    api.ack_outbox(claim, "uncertain")
                self.assertEqual(ack.exception.status, 409)
            self.assertEqual([call[1].rsplit("/", 1)[-1] for call in seen], ["claim", "begin", "ack"])

    def test_outbox_begin_does_not_release_mismatched_destination(self):
        for field, value in (
            ("portfolioId", OTHER_PORTFOLIO), ("routeVersion", 8), ("chatId", CHAT_ID - 1),
            ("messageThreadId", TOPIC + 1), ("botVersion", 6),
        ):
            with self.subTest(field=field):
                def route(_, path, *_args):
                    if path == f"{TRANSPORT_PATH}/outbox/claim":
                        return 200, {}, {"deliveryId": DELIVERY_ID, "leaseId": LEASE_ID}
                    if path == f"{TRANSPORT_PATH}/outbox/{DELIVERY_ID}/begin":
                        return 200, {}, {**OUTBOX_SEND, field: value}
                    if path == f"{TRANSPORT_PATH}/heartbeat":
                        return 200, {}, {
                            "botUserId": str(BOT_ID), "botVersion": 5, "nextOffset": 0,
                            "linkedSenderId": str(OWNER_ID),
                            "routes": [{"portfolioId": PORTFOLIO, "market": "india", "enabled": True,
                                        "chatId": str(CHAT_ID), "messageThreadId": TOPIC,
                                        "botVersion": 5, "routeVersion": 9}],
                        }
                    if path == f"{TRANSPORT_PATH}/outbox/{DELIVERY_ID}/ack":
                        return 204, {}, None
                    return 404, {}, None

                with api_server(route) as (origin, seen):
                    api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
                    with patch.object(api._token, "get", return_value=TOKEN):
                        claim = api.claim_outbox(5)
                        self.assertIsNone(api.begin_outbox(claim))
                    self.assertEqual(len(seen), 4)
                    self.assertEqual(seen[-1][1], f"{TRANSPORT_PATH}/outbox/{DELIVERY_ID}/ack")
                    self.assertEqual(json.loads(seen[-1][3])["outcome"], "failed")

    def test_outbox_begin_requires_immutable_portfolio_and_version_fields(self):
        for field in ("portfolioId", "routeVersion"):
            with self.subTest(field=field):
                begin = {name: value for name, value in OUTBOX_SEND.items() if name != field}
                with api_server(lambda *_: (200, {}, begin)) as (origin, seen):
                    api = ControlApi(origin, {"india": PORTFOLIO}, self.credentials(), LISTENER_ID)
                    with patch.object(api._token, "get", return_value=TOKEN):
                        with self.assertRaises(ControlApiError) as failure:
                            api.begin_outbox(DeliveryClaim(5, DELIVERY_ID, LEASE_ID))
                    self.assertTrue(failure.exception.ambiguous)
                    self.assertEqual([call[1] for call in seen], [
                        f"{TRANSPORT_PATH}/outbox/{DELIVERY_ID}/begin",
                    ])


if __name__ == "__main__":
    unittest.main()
