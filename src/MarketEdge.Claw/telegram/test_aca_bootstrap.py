import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import AsyncMock, Mock, patch

import aca_bootstrap as aca
import daemon
from bot import BotFailure
from control_api import AdapterHeartbeat
from progress import Progress


def inputs():
    return {
        "TG_TRANSPORT": json.dumps({"clientId": "00000000-0000-4000-8000-000000000001", "clientSecret": "fixture-transport"}),
        "TG_PLANNER": json.dumps({"clientId": "00000000-0000-4000-8000-000000000002", "clientSecret": "fixture-planner"}),
        "TG_PAIRED_TOKEN": "fixture-not-a-gateway-token", "TG_REVIEWED_SHA256": "a" * 64,
    }


class Bootstrap(unittest.TestCase):
    def test_strict_schema_and_fixed_bindings(self):
        source = inputs()
        config, env = aca.settings(source, Path("/private"))
        self.assertEqual(config["settingsBinary"], "/opt/marketedge/bin/marketedge-swing-shadow")
        self.assertEqual(config["apiBase"], aca.API)
        self.assertEqual({m: c["portfolioId"] for m, c in config["markets"].items()}, aca.PORTFOLIOS)
        self.assertEqual(env["MARKETEDGE_TELEGRAM_GATEWAY_PORT"], "42641")
        for update in ({"TG_TRANSPORT": source["TG_PLANNER"]},
                       {"TG_TRANSPORT": source["TG_TRANSPORT"].replace("fixture-transport", "fixture-planner")},
                       {"TG_TRANSPORT": source["TG_TRANSPORT"][:-1] + ', "clientId":"duplicate"}'},
                       {"TG_PLANNER": source["TG_PLANNER"][:-1] + ', "endpoint":"unreviewed"}'},
                       {"TG_PLANNER": "[]"}, {"TG_PAIRED_TOKEN": "invalid"}, {"TG_REVIEWED_SHA256": "AUTO"},
                       {"TG_BOT_TOKEN": "not-allowed"}, {"TG_PORT": "8080"}):
            with self.subTest(field=next(iter(update))), self.assertRaises((ValueError, KeyError)):
                aca.settings(source | update, Path("/private"))
        for key in source:
            with self.assertRaises(ValueError):
                aca.settings({k: v for k, v in source.items() if k != key}, Path("/private"))

    @unittest.skipUnless(sys.platform == "linux" and os.getuid() == 65534, "requires actual nonroot ACA UID")
    def test_image_acl_and_sanitized_handoff(self):
        async def offline(config, *, check_settings):
            root = Path(config["stateDirectory"])
            self.assertTrue(check_settings)
            self.assertEqual(root.parent, aca.private_tmpfs())
            self.assertEqual(root.stat().st_mode & 0o777, 0o700)
            self.assertFalse((root / "transport.json").exists())
            self.assertEqual(set(os.environ), set(aca.settings(inputs(), root)[1]))
            self.assertTrue(os.access(config["settingsBinary"], os.X_OK))
            c = Progress(root, 123)
            c.close()

        def guarded_read(path):
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)
            self.assertEqual(path.stat().st_uid, 65534)
            return daemon.configuration(path)

        with patch.dict(os.environ, inputs() | {"HTTPS_PROXY": "not-forwarded"}), \
                patch.object(sys, "argv", ["aca_bootstrap.py"]), \
                patch.object(aca, "wait_native", new_callable=AsyncMock), \
                patch.object(aca, "configuration", side_effect=guarded_read), \
                patch.object(aca, "operate", side_effect=offline) as run:
            aca.main()
            run.assert_awaited_once()


class DurableLease(unittest.IsolatedAsyncioTestCase):
    async def test_cold_replica_resumes_sql_cursor_and_refuses_partial_ack(self):
        api, mcp = Mock(), AsyncMock()
        beat = AdapterHeartbeat(123, 1, 0, None, ())
        with tempfile.TemporaryDirectory() as old:
            p = Progress(old, 123)
            try:
                self.assertTrue(p.take(11))
                bindings = daemon.ActiveBindings(api, beat, mcp, "fixture", p)
                api.heartbeat.return_value = AdapterHeartbeat(123, 1, 5, None, ())
                with self.assertRaises(BotFailure):
                    await bindings.heartbeat()
                api.heartbeat.return_value = AdapterHeartbeat(123, 1, 12, None, ())
                self.assertTrue(await bindings.heartbeat())
                api.heartbeat.assert_called_with(1, 12)
            finally:
                p.close()
        with tempfile.TemporaryDirectory() as new:
            p = Progress(new, 123)
            try:
                p.observe(api.heartbeat.return_value.next_offset)
                self.assertFalse(p.take(11))
                self.assertTrue(p.take(12))
            finally:
                p.close()

    async def test_no_bot_session_if_gateway_or_settings_preflight_fails(self):
        with tempfile.TemporaryDirectory() as state:
            config, _ = aca.settings(inputs(), Path(state))
            with patch.object(daemon, "check_private", return_value=Path(state)), \
                    patch.object(daemon, "SettingsMcp") as factory, patch.object(daemon, "ControlApi") as api, \
                    patch.object(daemon.Gateway, "from_env", new_callable=AsyncMock) as gateway:
                factory.return_value.portfolios = aca.PORTFOLIOS
                read = factory.return_value.read = AsyncMock(side_effect=RuntimeError("planner refused"))
                gateway.side_effect = RuntimeError("native gateway refused")
                with self.assertRaisesRegex(RuntimeError, "gateway"):
                    await daemon.operate(config, check_settings=True)
                read.assert_not_called()
                gateway.side_effect = None
                with self.assertRaisesRegex(RuntimeError, "planner"):
                    await daemon.operate(config, check_settings=True)
                api.return_value.session.assert_not_called()
