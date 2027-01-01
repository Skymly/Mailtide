"""Offline rehearsal of the daily-driver plan. Never uses the live ledger."""
import contextlib
import io
from pathlib import Path
import runpy
import tempfile
import unittest


ledger = runpy.run_path(str(Path(__file__).with_name("progress.py")))
tasks = ledger["load_tasks"]()


class PlanTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="mailtide-plan-test-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def invoke(self, *args, expected=0):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            result = ledger["run"](args, self.root)
        self.assertEqual(result, expected, output.getvalue())
        return output.getvalue()

    def finish(self, key, action="pass", name="report.md"):
        path = self.root / key / name
        path.write_text(f"Rehearsal only {key} {action} {name}", encoding="utf-8")
        self.invoke(action, key, f"{key}/{name}")

    def test_resume_and_blocked_branch(self):
        self.assertIn("A01", self.invoke("check", expected=1))
        self.assertFalse((self.root / "events").exists())
        with self.assertRaises(ValueError):
            self.invoke("start", "E01")
        for key in list(tasks)[:6]:
            self.invoke("start", key)
            self.finish(key)
        self.invoke("start", "B01")
        self.assertIn("B01", self.invoke("next"))
        with self.assertRaises(ValueError):
            self.invoke("start", "C01")
        self.finish("B01", "block", "blocked.md")
        self.assertIn("C01", self.invoke("next"))
        self.invoke("start", "C01")
        self.finish("C01")
        self.invoke("start", "B01")
        self.finish("B01")
        self.invoke("start", "B02")

    def test_restarting_cannot_turn_a_block_receipt_into_a_pass(self):
        self.invoke("start", "A01")
        self.finish("A01", "block", "blocked.md")
        self.invoke("start", "A01")
        old = self.root / "A01/blocked.md"
        (self.root / "A01/copy.md").write_bytes(old.read_bytes())
        for name in ("blocked.md", "./blocked.md", "copy.md"):
            with self.assertRaisesRegex(ValueError, "新证据"):
                self.invoke("pass", "A01", "A01/" + name)
        self.finish("A01")
        self.invoke("reopen", "A01", "Run the checks again")
        self.invoke("start", "A01")
        with self.assertRaisesRegex(ValueError, "新证据"):
            self.invoke("pass", "A01", "A01/report.md")
        self.finish("A01", name="rerun.md")
        self.invoke("start", "A02")

    def test_delivery_faults_invalidate_the_interleaved_journey(self):
        self.assertIn("O03", ledger["affected"](tasks, "E03"))

    def test_invalid_evidence_and_event_gap(self):
        self.invoke("start", "A01")
        (self.root / "other.md").write_text("not A01", encoding="utf-8")
        (self.root / "A01/empty.md").write_text(" ", encoding="utf-8")
        for name in ("A01/missing.md", "A01/empty.md", "A01/../other.md"):
            with self.assertRaises(ValueError):
                self.invoke("pass", "A01", name)
        (self.root / "events/000003.json").write_text("{}", encoding="utf-8")
        with self.assertRaises(ValueError):
            self.invoke("check")

    def test_all_tasks_and_changed_receipt(self):
        for key in tasks:
            self.invoke("start", key)
            self.finish(key)
        self.assertIn("96/96", self.invoke("check"))
        (self.root / "D03/report.md").write_text("changed", encoding="utf-8")
        self.assertIn("D03", self.invoke("check", expected=2))
        self.invoke("reopen", "D03", "Evidence changed")
        states, _, stale = ledger["read_state"](tasks, self.root)
        self.assertFalse(stale)
        self.assertEqual(len(states), 76)
        self.assertTrue({"D02", "E06", "H06"} <= states.keys())
        self.assertFalse({"D03", "D06", "I06", "P06"} & states.keys())
        self.invoke("check", expected=1)
        self.invoke("start", "D03")
        self.finish("D03", name="updated.md")


if __name__ == "__main__":
    unittest.main()
