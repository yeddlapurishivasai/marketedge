"""Offline policy/cutover tests; never spawn children or read a real pilot config."""
import importlib.util
import io
import json
from pathlib import Path
import tomllib
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location(
    "pilot", Path(__file__).resolve().parents[1] / "local-claw-swing" / "pilot.py")
pilot = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pilot)


def config(legacy):
    text = "[agents.default]\n"
    for market, portfolio in pilot.PORTFOLIOS.items():
        name = f"marketedge_{market}_paper"
        tools = [name + "__paper_get_context"]
        if legacy:
            tools.append(name + "__paper_submit_plan")
        text += f"""
[agents.{market}_swing]
risk_profile = "{name}"
skill_bundles = ["marketedge_{market}"]
mcp_bundles = ["{name}"]
[risk_profiles.{name}]
level = "supervised"
allowed_tools = {json.dumps(tools)}
auto_approve = {json.dumps(tools)}
[mcp_bundles.{name}]
servers = ["{name}"]
[[mcp.servers]]
name = "{name}"
transport = "stdio"
command = {json.dumps(str(pilot.ROOT / 'shared/marketedge-swing-shadow'))}
args = ["paper-mcp"]
[mcp.servers.env]
MARKETEDGE_PAPER_API_BASE = "{pilot.BASE}"
MARKETEDGE_PAPER_PORTFOLIO_ID = "{portfolio}"
MARKETEDGE_PAPER_API_APP_ID = "00000000-0000-0000-0000-000000000001"
MARKETEDGE_PAPER_TENANT_ID = "00000000-0000-0000-0000-000000000002"
MARKETEDGE_PAPER_PLAN_CLIENT_ID = "00000000-0000-0000-0000-000000000003"
MARKETEDGE_PAPER_PLAN_AUTH = "client-secret"
MARKETEDGE_PAPER_PLAN_CLIENT_SECRET = "fixture"
"""
    return text


class PilotTest(unittest.TestCase):
    def test_paired_transition_preserves_envelopes_and_rejects_external_routes(self):
        baseline = pilot.preview_amend(self.preview_source())
        initial = tomllib.loads(baseline)
        candidate = tomllib.loads(pilot.paired_amend(baseline))
        for before, after in zip(initial["mcp"]["servers"],candidate["mcp"]["servers"],strict=True):
            self.assertEqual(after["args"],["paper-paired-mcp"])
            self.assertEqual(after["env"]["MARKETEDGE_FOUNDRY_API_KEY"],before["env"]["MARKETEDGE_FOUNDRY_API_KEY"])
            self.assertNotIn("MARKETEDGE_PAPER_CHAT_PREVIEW",after["env"])
        self.assertEqual(initial["agents"],candidate["agents"])
        for m in pilot.PORTFOLIOS:
            p = "marketedge_"+m+"_paper"
            r = candidate["risk_profiles"][p]
            self.assertEqual(r["auto_approve"],initial["risk_profiles"][p]["auto_approve"])
            self.assertTrue(all(p+"__"+t in r["always_ask"] for t in (pilot.PREVIEW,*pilot.PAIRED_WRITES)))
        with self.assertRaises(AssertionError):
            pilot.paired_amend(baseline+'\n[channels.telegram.unexpected]\n')
        with self.assertRaises(AssertionError):
            pilot.paired_amend(baseline.replace("[agents.india_swing]",'[agents.india_swing]\ndelegates = ["us_swing"]'))

    def preview_source(self):
        prefix = (f'schema_version = 4\n[providers.models.custom.marketedge_foundry]\n'
                  f'api_key = "enc2:{"ab"*60}"\nuri = "{pilot.ENDPOINT}"\n'
                  f'model = "{pilot.MODEL}"\nwire_api = "responses"\n')
        return prefix + config(True).replace('risk_profile = ', f'model_provider = "{pilot.PROFILE}"\nrisk_profile = ').replace(
            'args = ["paper-mcp"]', 'args = ["paper-mcp"]\ntool_timeout_secs = 30').replace('"fixture"', '"enc2:'+"cd"*60+'"')

    def test_chat_preview_only_exact_profile_and_matching_supervised_tools(self):
        text = self.preview_source()
        c = tomllib.loads(pilot.preview_amend(text))
        for m in pilot.PORTFOLIOS:
            p = f"marketedge_{m}_paper"
            r = c["risk_profiles"][p]
            self.assertEqual(r["always_ask"], [p+"__"+pilot.PREVIEW])
            self.assertEqual(r["auto_approve"], [p+"__paper_get_context"])
            self.assertEqual(r["allowed_tools"], r["auto_approve"]+r["always_ask"])
        for old, new in [(pilot.ENDPOINT, pilot.ENDPOINT+"/"), (pilot.MODEL, "other-model"),
                         (pilot.PROFILE, "custom.other"), ("enc2:"+"ab"*60, "not-encrypted"),
                         ("tool_timeout_secs = 30", "tool_timeout_secs = 90")]:
            with self.subTest(old=old), self.assertRaises((AssertionError, KeyError, ValueError)):
                pilot.preview_amend(text.replace(old,new))
        for section,k,v in [("risk_profiles","auto_approve",["*"]),("risk_profiles","always_ask",[]),
                             ("risk_profiles","level","full"),("mcp_bundles","servers",["marketedge_us_paper"])]:
            changed=tomllib.loads(pilot.preview_amend(text))
            changed[section]["marketedge_india_paper"][k]=v
            with self.assertRaises(AssertionError):
                pilot.check(changed)
        with patch.object(pilot,"verify_tools") as verify:
            pilot.check(c,verify=True)
            for entry,_ in verify.call_args_list:
                child,tools=entry
                self.assertEqual(tools,["paper_get_context",pilot.PREVIEW])
                self.assertNotIn("enc2:",json.dumps(child))
                self.assertEqual(child["env"]["MARKETEDGE_PAPER_API_BASE"],"http://127.0.0.1:1")

    def test_discovery_rejects_retired_or_hidden_tools(self):
        for listed in (
            {"tools": [{"name": "paper_get_context"}, {"name": "paper_submit_plan"}]},
            {"tools": [{"name": "paper_get_context"}], "nextCursor": "other-tools"},
        ):
            child = Mock(stdin=io.StringIO(), stdout=io.StringIO(
                json.dumps({"id": 1, "result": {}}) + "\n" + json.dumps({"id": 2, "result": listed}) + "\n"))
            with patch.object(pilot.subprocess, "Popen", return_value=child), \
                 patch.object(pilot.select, "select", return_value=([child.stdout], [], [])):
                with self.assertRaises(AssertionError):
                    pilot.verify_tools({"command": "fixture", "args": []}, ["paper_get_context"])
            self.assertNotIn("tools/call", child.stdin.getvalue())

    def test_existing_approvals_preserved_and_no_originator_fallback(self):
        source = self.preview_source()
        for m in pilot.PORTFOLIOS:
            p = f"marketedge_{m}_paper"
            ask = p + "__" + pilot.PREVIEW
            existing = (f'["shell", "{ask}"]' if m == "india"
                        else '[\n  "*",  # keep every existing prompt\n  "file_write",\n]')
            source = source.replace(f"[risk_profiles.{p}]\n",
                                    f'[risk_profiles.{p}]\nalways_ask = {existing}\nexcluded_tools = ["shell"]\n')
            old = json.dumps([p+"__paper_get_context", p+"__paper_submit_plan"])
            source = source.replace("auto_approve = " + old, "auto_approve = []")
        route = 'approval_route = { approver_channel = "fixture", on_no_approver = "deny" }\n'
        source = source.replace('level = "supervised"\n', 'level = "supervised"\n' + route)
        after = tomllib.loads(pilot.preview_amend(source))
        before = tomllib.loads(source)
        for m in pilot.PORTFOLIOS:
            p = f"marketedge_{m}_paper"
            tool = p+"__"+pilot.PREVIEW
            old, new = (v["risk_profiles"][p] for v in (before, after))
            self.assertEqual(new["always_ask"].count(tool), 1)
            self.assertEqual([x for x in new["always_ask"] if x != tool],
                             [x for x in old["always_ask"] if x != tool])
            self.assertEqual(new["auto_approve"], [])
            self.assertEqual(new["excluded_tools"], old["excluded_tools"])
            self.assertEqual(new["approval_route"], old["approval_route"])
        with self.assertRaises(AssertionError):
            pilot.preview_amend(source.replace('on_no_approver = "deny"', 'on_no_approver = "inherit-originator"'))

    def test_apply_accepts_both_exact_policies_but_checks_children_and_prunes_retired_name(self):
        for legacy in (False, True):
            with self.subTest(legacy=legacy), patch.object(pilot, "verify_tools") as verify:
                updated = tomllib.loads(pilot.amend(config(legacy), {"india": "A" * 300}))
                self.assertEqual([args[1] for args, _ in verify.call_args_list],
                                 [["paper_get_context"], ["paper_get_context"], ["paper_run_swing"]])
                state = pilot.check(updated)
                self.assertTrue(state["india"]["bound"])
                self.assertFalse(state["us"]["bound"])
                self.assertNotIn("paper_submit_plan", json.dumps(updated))
                self.assertNotIn("__paper_run_swing", json.dumps(
                    updated["risk_profiles"]["marketedge_india_paper"]["auto_approve"]))

    def test_refuses_unexpected_permissions_or_unverified_old_child(self):
        c = tomllib.loads(config(True))
        c["risk_profiles"]["marketedge_india_paper"]["allowed_tools"].append("paper_run_watchlist")
        with self.assertRaises(AssertionError):
            pilot.check(c)
        with patch.object(pilot, "verify_tools", side_effect=AssertionError) as verify:
            with self.assertRaises(AssertionError):
                pilot.amend(config(True), {"india": "A" * 300})
            self.assertEqual(verify.call_args.args[1], ["paper_get_context"])


if __name__ == "__main__":
    unittest.main()
