"""Exercise the RESX translator note check against real Git diffs."""

from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


CHECKER = Path(__file__).resolve().with_name("check_resx_translator_notes.py")
RESOURCE_DIR = "src/Aspire.Sample/Resources"
CATALOG = f"{RESOURCE_DIR}/Messages.resx"
DESIGNER = f"{RESOURCE_DIR}/Messages.Designer.cs"


class TranslatorNoteCheckTests(unittest.TestCase):
    def setUp(self) -> None:
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.repo = Path(directory.name)
        self.git("init", "--quiet")
        self.write(DESIGNER, "")

    def git(self, *args: str) -> str:
        return subprocess.check_output(["git", *args], cwd=self.repo, text=True).strip()

    def write(self, path: str, contents: str) -> None:
        file = self.repo / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(contents, encoding="utf-8")

    def commit(self) -> str:
        self.git("add", "--all")
        self.git(
            "-c", "user.name=RESX tests", "-c", "user.email=resx@example.test",
            "-c", "commit.gpgSign=false", "commit", "--quiet", "-m", "Test snapshot",
        )
        return self.git("rev-parse", "HEAD")

    def run_check(self, base: str, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(CHECKER), "--base", base, *args],
            cwd=self.repo, capture_output=True, text=True, check=False,
        )

    def test_reports_missing_context_and_placeholder_indices_on_changed_text(self) -> None:
        self.write(CATALOG, """<root>
  <data name="Result"><value>Started {0}.</value></data>
  <data name="Untouched"><value>Existing text</value></data>
</root>""")
        base = self.commit()
        self.write(CATALOG, """<root>
  <data name="Result">
    <value>Started {0} using port {1:D} ({1}).</value>
    <comment>CLI startup message. {0} is the resource name, for example api.</comment>
  </data>
  <data name="Untouched"><value>Existing text</value></data>
  <data name="NewLabel"><value>Start</value><comment> </comment></data>
</root>""")
        head = self.commit()

        result = self.run_check(base, "--head", head)

        self.assertEqual(result.returncode, 1)
        self.assertEqual(result.stderr.splitlines(), [
            f"{CATALOG}:Result: translator note does not mention {{1}}.",
            f"{CATALOG}:NewLabel: missing translator context; add a non-empty <comment>.",
        ])

    def test_ignores_xml_formatting_note_only_edits_deletions_and_non_sources(self) -> None:
        self.write(CATALOG, """<root>
  <data name="Deleted"><value>Old label</value></data>
  <data name="Same"><value>Ports &amp; sockets</value></data>
  <data name="NoteOnly"><value>Listening at {0}</value></data>
</root>""")
        base = self.commit()
        self.write(CATALOG, """<root>
  <data name="NoteOnly">
    <comment>CLI status message.</comment>
    <value>Listening at {0}</value>
  </data>
  <data xml:space="preserve" name="Same"><value><![CDATA[Ports & sockets]]></value></data>
  <data name="Count" type="System.Int32, mscorlib"><value>5</value></data>
</root>""")
        self.write(f"{RESOURCE_DIR}/Messages.fr.resx", '<root><data name="Same"><value>Ports</value></data></root>')

        result = self.run_check(base, "--head", self.commit())

        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, "")

    def test_checks_new_dotted_source_in_working_tree_and_ignores_escaped_placeholders(self) -> None:
        base = self.commit()
        path = f"{RESOURCE_DIR}/Errors.Validation.resx"
        self.write(f"{RESOURCE_DIR}/Errors.Validation.Designer.cs", "")
        self.write(path, """<root>
  <data name="Error">
    <value>Exit code: {{{1, -8:D2}}}. Keep {{0}}.</value>
    <comment>CLI failure hint.</comment>
  </data>
  <data name="Success">
    <value>Exit code: {1:D2}. Keep {{0}}.</value>
    <comment>CLI success hint. {1} is the exit code, for example 10.</comment>
  </data>
  <data name="NewTitle"><value>Cannot run</value></data>
</root>""")

        result = self.run_check(base)

        self.assertEqual(result.returncode, 1)
        self.assertEqual(result.stderr.splitlines(), [
            f"{path}:Error: translator note does not mention {{1}}.",
            f"{path}:NewTitle: missing translator context; add a non-empty <comment>.",
        ])
        committed = self.run_check(base, "--head", "HEAD")
        self.assertEqual(committed.returncode, 0, committed.stderr)

    def test_unchanged_entries_in_renamed_source_are_not_new(self) -> None:
        self.write(CATALOG, '<root><data name="Title"><value>Start {0}</value></data></root>')
        base = self.commit()
        self.git("mv", CATALOG, f"{RESOURCE_DIR}/Renamed.resx")
        self.git("mv", DESIGNER, f"{RESOURCE_DIR}/Renamed.Designer.cs")

        result = self.run_check(base, "--head", self.commit())

        self.assertEqual(result.returncode, 0, result.stderr)

    def test_invalid_source_fails_with_its_path(self) -> None:
        base = self.commit()
        for contents in ("<root><data>", '<?xml version="1.0" encoding="madeup"?><root />'):
            with self.subTest(contents=contents):
                self.write(CATALOG, contents)

                result = self.run_check(base)

                self.assertEqual(result.returncode, 2)
                self.assertIn(f"RESX translator note check could not run: {CATALOG}:", result.stderr)


if __name__ == "__main__":
    unittest.main()
