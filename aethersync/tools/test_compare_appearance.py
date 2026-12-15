import io
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from tempfile import TemporaryDirectory

from compare_appearance import compare, read


def event(seq, stage, **data):
    return dict(seq=seq, utc=f"2026-01-01T00:00:{seq:02}Z", stage=stage, data=data)


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        resource = dict(game="chara/hand.mdl", local="sender-token", hash="ABC", swap="")
        state = dict(manifest="fingerprint", files=[resource], meta="", customize="", glamourer="")
        self.af = [event(1, "published", layer="body", collection="a", files=[resource]),
                   event(2, "actor", index=0, collection="a", found=True)]
        self.sender = [event(3, "capture", kind="Player", files=[dict(resource, omitted=False)]),
                       event(4, "outbound", operation="s1", route="Full", **state),
                       event(5, "sent", operation="s1", sent=True)]
        self.receiver = [event(1, "inbound", operation="i", **state),
                         event(2, "desired", operation="r", **state),
                         event(3, "collection", operation="r", status="Applied",
                               files=[dict(resource, local="receiver-token")]),
                         event(4, "readback", operation="r", valid=True,
                               files=[dict(resource, local="receiver-token")])]

    def report(self):
        result = io.StringIO()
        with redirect_stdout(result):
            compare(self.af, self.sender, self.receiver, "r")
        return result.getvalue()

    def test_matching_paths_on_different_machines(self):
        self.assertIn("Matching successful sends 1", self.report())
        self.assertNotIn("chara/hand.mdl", self.report())

    def test_capture_and_stale_resource(self):
        self.sender[0]["data"]["files"][0]["omitted"] = True
        self.receiver[-1]["data"]["files"][0]["local"] = "old"
        self.assertIn("unhashed body", self.report())
        self.assertIn("different local resource", self.report())

    def test_missing_and_invalid_readbacks(self):
        self.receiver[-1]["data"]["files"] = []
        self.assertIn("not observed at readback", self.report())
        self.receiver[-1]["data"]["valid"] = False
        self.assertIn("No comparable", self.report())

    def test_repeated_sends_are_ambiguous(self):
        self.sender += self.sender[1:]
        self.assertIn("No unique sender match", self.report())

    def test_failed_send_is_not_confirmation(self):
        self.sender[-1]["data"]["sent"] = False
        self.assertIn("Matching successful sends 0", self.report())

    def test_dropped_records(self):
        with TemporaryDirectory() as directory:
            path = Path(directory)/"example.jsonl"
            path.write_text('{"lost":1,"stage":"test"}\n')
            with self.assertRaises(ValueError):
                read(path)


if __name__ == "__main__":
    unittest.main()
