"""Exercise the macOS OLK15 fixture adapter with a generated single-account profile."""
import contextlib
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest

from tests.python.integration import copy_project_files, generate, here


@unittest.skipUnless(sys.platform == "darwin", "macOS guarded file reads")
class FixtureReaderTests(unittest.TestCase):
    def test_preview_requires_unchanged_mime_demo(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work).resolve()
            copy_project_files(root, "src/tools/init.py")
            subprocess.run([sys.executable, "-m", "src.tools.init", "--test-data"],
                           cwd=root, check=True, capture_output=True)
            data = root / "Data"
            data.mkdir()
            with contextlib.closing(sqlite3.connect(data / "Outlook.copy.sqlite")) as db:
                generate(db, data, native=True)
                db.rollback()
                db.execute("DELETE FROM Mail WHERE Record_AccountUID != 1")
                db.commit()
                db.execute("PRAGMA journal_mode=DELETE")

            def preview():
                return subprocess.run(
                    ["dotnet", here / "src/bridge/bin/Release/net10.0/Bridge.dll", "--test-data-check"],
                    cwd=root, env=dict(os.environ, OLK15_TEST_ROOT=str(data)),
                    capture_output=True, text=True, timeout=60)

            result = preview()
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("mapped=", result.stderr)
            demo = root / ".local/source/demo.eml"
            demo.write_bytes(b"X" + demo.read_bytes()[1:])
            self.assertEqual(preview().returncode, 1)
            self.assertFalse(list((root / ".local").glob("uids*.sqlite")))


if __name__ == "__main__":
    unittest.main()
