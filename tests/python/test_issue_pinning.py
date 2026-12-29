"""Pin recovery issue frames to the last index sent on each relay connection."""
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

from tests.python.integration import copy_project_files
from tests.python.test_fast_processing import bridge, issues, populate, request


def run():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        copy_project_files(root, "src/tools/init.py")
        subprocess.run([sys.executable, "-m", "src.tools.init", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            source = root / "Messages/21.olk15Message"
            source.write_bytes(b"invalid")
            with closing(sqlite3.connect(root / "ledger.sqlite")) as meta:
                with bridge(root) as (conn, index):
                    bad = meta.execute("SELECT uid FROM items WHERE active=1 AND record=21").fetchone()[0]
                    assert not request(conn, index["Validity"], bad)

                with bridge(root) as (conn, pinned):
                    validity = pinned["Validity"]
                    before = issues(conn, pinned)
                    assert before[str(bad)] == "InvalidData"
                    good = meta.execute("SELECT uid FROM items WHERE active=1 AND record=1").fetchone()[0]
                    assert request(conn, validity, good)
                    part = root / "Message Attachments/1.olk15MsgAttachment"
                    part.write_bytes(part.read_bytes()[:-4] + b"eHl6")
                    assert not request(conn, validity, good)

                    deadline = time.monotonic() + 20
                    while True:
                        request(conn, 0, 2)
                        current = meta.execute("SELECT uid FROM items WHERE active=1 AND record=1").fetchone()[0]
                        if current != good:
                            break
                        assert time.monotonic() < deadline
                        time.sleep(.1)

                    assert issues(conn, pinned) == before
                    advanced = json.loads(request(conn))
                    after = issues(conn, advanced)
                    assert after[str(bad)] == "InvalidData"
                    assert not request(conn, validity, good)
                    assert b"<1@test>" in request(conn, validity, current)
    print("Recovery issue frames stayed pinned across heartbeat publication.")


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run()
