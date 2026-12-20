"""Offline checks for proposed tool pins. Never download or execute a candidate."""
import copy
import json
import unittest
from unittest.mock import patch

import cli_compatibility as cli


class ResolutionTests(unittest.TestCase):
    def setUp(self):
        self.pins = json.loads((cli.repo / "Manager/tools.lock.json").read_text())
        current = self.pins["Kubectl"].split(".")
        self.new = ".".join([*current[:2], str(int(current[2]) + 1)])

    def metadata(self, url):
        if url.endswith("/stable.txt"):
            return ("v" + self.new).encode()
        self.assertIn(f"/release/v{self.new}/bin/", url)
        self.assertTrue(url.endswith("/kubectl.sha256"))
        return b"a" * 64

    def test_freeze_and_replay(self):
        original = copy.deepcopy(self.pins)
        with patch.object(cli, "fetch", side_effect=self.metadata):
            proposal = cli.resolve(self.pins, ["Kubectl"])
        self.assertEqual(original, self.pins)
        self.assertEqual(self.new, proposal["Kubectl"])
        with patch.object(cli, "fetch", side_effect=self.metadata) as fetch:
            self.assertEqual(proposal, cli.resolve(self.pins, ["Kubectl"], proposal))
            self.assertEqual(len(original["Platforms"]), fetch.call_count)
            for key in ("Kubectl", "Flux", "GovcArchive"):
                changed = copy.deepcopy(proposal)
                changed["Platforms"]["linux-amd64"][key] = "b" * 64
                with self.assertRaises(ValueError):
                    cli.resolve(self.pins, ["Kubectl"], changed)

    def test_reject_unreviewed_changes(self):
        with patch.object(cli, "fetch", return_value=b"f" * 64):
            with self.assertRaisesRegex(ValueError, "digest change"):
                cli.resolve(self.pins, ["Kubectl"], self.pins)
        for tag in ("0.0.0", "1.38.0-rc.1", "../bad"):
            with self.assertRaises(ValueError):
                cli.resolve(self.pins, ["Kubectl"], {**self.pins, "Kubectl": tag})

    def test_release_replay_uses_exact_tag(self):
        data = {"tag_name": "v1.2.3", "prerelease": False, "draft": False, "assets": []}
        with patch.object(cli, "fetch", return_value=json.dumps(data)) as fetch:
            self.assertEqual(("1.2.3", {}), cli.release("example/example", "1.2.3"))
            fetch.assert_called_once_with("https://api.github.com/repos/example/example/releases/tags/v1.2.3")


if __name__ == "__main__":
    unittest.main()
