"""Rehearse the actual GUID-based bridge on a disposable stopped ledger."""
from contextlib import closing
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

from tests.python.integration import copy_project_files
from tests.python.test_fast_processing import bridge, here, populate, request

candidate = here / "src/bridge/bin/Debug/net10.0/Bridge.dll"


def snapshot(path):
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True)) as db:
        return {name: db.execute(f"SELECT * FROM {name} ORDER BY 1").fetchall()
                for name in ("items", "binding", "verification", "mailbox_snapshot",
                             "retry_checks", "retry_reasons", "retries")}


def run(previous):
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        copy_project_files(root, "src/tools/init.py")
        subprocess.run([sys.executable, "-m", "src.tools.init", "--live"], cwd=root, check=True)
        ledger = root / "ledger.sqlite"
        backup = root / "backup.sqlite"
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            (root / "Messages/21.olk15Message").write_bytes(b"invalid")
            with bridge(root) as (conn, index):
                rows = snapshot(ledger)["items"]
                ids = [next(uid for uid, record, *_ in rows if record == key) for key in (21, 7)]
                for uid in ids:
                    assert not request(conn, index["Validity"], uid)
            before = snapshot(ledger)
            assert len(before["retries"]) == 2
            assert sum(row[-1] is None for row in before["retries"]) == 1
            command = ["dotnet", candidate, "--rollback-retries", ledger, previous, backup]
            subprocess.run(command, check=True, cwd=root)
            assert snapshot(backup) == before
            converted = snapshot(ledger)
            assert {k: v for k, v in converted.items() if k != "retries"} == {
                k: v for k, v in before.items() if k != "retries"}
            for old, new in zip(before["retries"], converted["retries"], strict=True):
                assert old[0] == new[0] and old[2:] == new[2:]
                assert old[1].split("/", 1)[1] == new[1].split("/", 1)[1]
                assert len(new[1].split("/", 1)[0]) == 36

            for binary, expected in [(previous, converted), (candidate, before)]:
                with bridge(root, binary=binary) as (conn, restored):
                    assert restored["Validity"] == index["Validity"] and restored["Next"] == index["Next"]
                    for uid in ids:
                        assert not request(conn, index["Validity"], uid)
                    deadline = time.monotonic() + 30
                    while "Metadata rows=" not in (root / "bridge.log").read_text():
                        assert time.monotonic() < deadline
                        request(conn)
                        time.sleep(.1)
                    for uid in ids:
                        assert not request(conn, index["Validity"], uid)
                after = snapshot(ledger)
                for table in expected.keys() - {"retry_checks"}:
                    assert expected[table] == after[table], table
                if binary == previous:
                    assert expected["retry_checks"] == after["retry_checks"]
    print("Candidate to baseline to candidate preserved deadlines, quarantine, attempts and UID bindings.")


if __name__ == "__main__":
    if not __debug__ or len(sys.argv) != 2:
        sys.exit("Run python3 -m tests.python.test_retry_rollback /path/to/previous/Bridge.dll")
    run(Path(sys.argv[1]).resolve(strict=True))
