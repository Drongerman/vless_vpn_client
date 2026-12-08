import argparse
import copy
import json
from pathlib import Path
import tempfile
import unittest
from contextlib import redirect_stdout
import io
from unittest.mock import patch

import node_install
import provision


def template():
    return {"inbounds": [
        {"tag": "TCP", "port": 8443, "settings": {"clients": []}, "streamSettings": {"network": "tcp", "security": "reality", "realitySettings": {"privateKey": "old", "shortIds": ["old"], "serverNames": ["cover.example"]}}},
        {"tag": "XHTTP", "port": 9443, "settings": {"clients": [], "flow": "must-remove"}, "streamSettings": {"network": "xhttp", "security": "reality", "realitySettings": {"privateKey": "old", "shortIds": ["old"], "serverNames": ["cover.example"]}, "xhttpSettings": {"path": "/old"}}}
    ], "outbounds": [{"protocol": "freedom", "tag": "DIRECT"}]}


class FakePanel:
    def __init__(self):
        self.nodes = []
        self.hosts = []
        self.profiles = []
        self.groups = [{"uuid": "group-1", "inbounds": [{"uuid": "existing-inbound"}]}]
        self.mutations = []

    def api(self, path, method="GET", data=None):
        if method != "GET":
            self.mutations.append((path, method))
        if path == "nodes":
            if method == "POST":
                self.nodes.append({**copy.deepcopy(data), "uuid": "node-1", "isConnected": True})
                return copy.deepcopy(self.nodes[-1])
            return copy.deepcopy(self.nodes)
        if path == "hosts":
            if method == "POST":
                self.hosts.append({**copy.deepcopy(data), "uuid": "host-" + str(len(self.hosts))})
                return copy.deepcopy(self.hosts[-1])
            return copy.deepcopy(self.hosts)
        if path == "internal-squads":
            if method == "PATCH":
                self.groups[0]["inbounds"] = list(data["inbounds"])
                return copy.deepcopy(self.groups[0])
            return {"internalSquads": copy.deepcopy(self.groups)}
        if path == "config-profiles/template":
            return {"config": template()}
        if path == "config-profiles":
            if method == "POST":
                self.profiles.append({**copy.deepcopy(data), "uuid": "profile-1", "inbounds": [{"uuid": "inbound-" + str(i), "tag": x["tag"]} for i, x in enumerate(data["config"]["inbounds"])]})
                return copy.deepcopy(self.profiles[-1])
            return {"configProfiles": copy.deepcopy(self.profiles)}
        if path == "config-profiles/profile-1":
            return copy.deepcopy(self.profiles[0])
        if path == "keygen":
            return {"secretKey": "fake-node-secret"}
        raise AssertionError((path, method))


class ProvisionTests(unittest.TestCase):
    def setUp(self):
        self.args = argparse.Namespace(ip="45.144.48.88", name="future-node", country="PL", port=9443, ssh_port=22, tcp=False)
        self.settings = {"panel_ip": "91.232.103.73", "template_profile": "template", "image": "image@sha256:fake", "test_user": "test_user"}

    def test_xhttp_only_preserves_source_and_has_new_credentials(self):
        original = template()
        before = copy.deepcopy(original)
        new = provision.make_profile(original, "private", "public", 9443, False)
        self.assertEqual(original, before)
        self.assertEqual(len(new["config"]["inbounds"]), 1)
        inbound = new["config"]["inbounds"][0]
        self.assertNotIn("flow", inbound["settings"])
        self.assertEqual(inbound["streamSettings"]["realitySettings"]["privateKey"], "private")
        self.assertNotEqual(inbound["streamSettings"]["xhttpSettings"]["path"], "/old")

    def test_tcp_is_explicit_opt_in(self):
        new = provision.make_profile(template(), "private", "public", 9443, True)
        self.assertEqual({i["port"] for i in new["config"]["inbounds"]}, {443, 9443})

    def test_rejects_private_targets_and_port_collisions(self):
        for target in ["127.0.0.1", "192.168.1.10", "91.232.103.73"]:
            self.args.ip = target
            with self.assertRaises(ValueError):
                provision.validate_args(self.args, self.settings)
        self.args.ip = "45.144.48.88"
        self.args.port = 2222
        with self.assertRaises(ValueError):
            provision.validate_args(self.args, self.settings)

    def test_port_parser_preserves_existing_public_services(self):
        text = "LISTEN 0 4096 127.0.0.53:53 0.0.0.0:*\nLISTEN 0 4096 [::1]:53 [::]:*\nLISTEN 0 128 0.0.0.0:2200 0.0.0.0:*\nLISTEN 0 256 *:3128 *:*\n"
        self.assertEqual(node_install.ports(text), {2200, 3128})

    def test_existing_manual_node_never_mutated(self):
        panel = FakePanel()
        panel.nodes = [{"address": self.args.ip, "name": "existing", "note": None}]
        with tempfile.TemporaryDirectory() as temp, patch.object(provision, "STATE", Path(temp)), patch.object(provision, "authorize") as auth:
            with self.assertRaises(RuntimeError):
                provision.provision(self.args, self.settings, panel)
        self.assertFalse(panel.mutations)
        auth.assert_not_called()

    def test_preflight_rejects_public_udp_before_firewall_changes(self):
        payload = {"owner": "test", "node_port": 2222, "ports": [9443], "ssh_port": 22}
        def fake_run(args):
            if args == ["ss", "-H", "-lnt"]:
                return "LISTEN 0 128 0.0.0.0:22 0.0.0.0:*\n"
            if args == ["ss", "-H", "-lnu"]:
                return "UNCONN 0 0 0.0.0.0:51820 0.0.0.0:*\n"
            if args == ["ufw", "status"]:
                return "Status: inactive\n"
            raise AssertionError(args)
        with patch.object(node_install.os, "geteuid", return_value=0, create=True), patch.object(Path, "exists", return_value=False), patch.object(Path, "read_text", return_value='ID=ubuntu\nVERSION_ID="24.04"\n'), patch.object(node_install.shutil, "which", side_effect=lambda x: "/usr/sbin/ufw" if x == "ufw" else None), patch.object(node_install, "run", side_effect=fake_run):
            with self.assertRaisesRegex(RuntimeError, "TCP/UDP"):
                node_install.preflight(payload)

    def test_failed_probe_does_not_publish_and_rerun_recovers_without_duplicates(self):
        panel = FakePanel()
        with redirect_stdout(io.StringIO()), tempfile.TemporaryDirectory() as temp, patch.object(provision, "STATE", Path(temp)), patch.object(provision, "authorize"), patch.object(provision, "remote", return_value={"ok": True}), patch.object(provision, "validate_config"), patch.object(provision, "verify_subscription"), patch.object(provision, "command", return_value="PrivateKey: fake-private\nPassword (PublicKey): fake-public\n") as cmd, patch.object(provision, "test_connection", side_effect=RuntimeError("simulated network failure")) as probe:
            with self.assertRaises(RuntimeError):
                provision.provision(self.args, self.settings, panel)
            self.assertEqual(panel.hosts, [])
            self.assertEqual(len(panel.nodes), 1)
            saved = json.loads((Path(temp) / "nodes" / self.args.ip / "state.json").read_text())
            private_before = saved["prepared"]
            probe.side_effect = None
            provision.provision(self.args, self.settings, panel)
            provision.provision(self.args, self.settings, panel)
            self.assertEqual(len(panel.nodes), 1)
            self.assertEqual(len(panel.profiles), 1)
            self.assertEqual(len(panel.hosts), 1)
            self.assertEqual(panel.groups[0]["inbounds"], ["existing-inbound", "inbound-0"])
            self.assertEqual(cmd.call_count, 1)  # Key generation never repeated.
            after = json.loads((Path(temp) / "nodes" / self.args.ip / "state.json").read_text())
            self.assertEqual(private_before, after["prepared"])
            self.assertEqual(after["stage"], "complete")

    def test_changed_resume_parameters_rejected(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(provision, "STATE", Path(temp)):
            work = Path(temp) / "nodes" / self.args.ip / "state.json"
            provision.save(work, {"spec": {"wrong": True}})
            with self.assertRaises(RuntimeError):
                provision.provision(self.args, self.settings, FakePanel())


if __name__ == "__main__":
    unittest.main()
