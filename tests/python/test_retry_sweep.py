"""Exercise the actual bridge rotation on a disposable, offline WAL profile."""
from contextlib import closing
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

from tests.python.integration import copy_project_files
from tests.python.test_fast_processing import bridge, here, issues, populate, request


def run():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        copy_project_files(root, "src/tools/init.py")
        subprocess.run([sys.executable, "-m", "src.tools.init", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            db.executemany("""INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID,
                PathToDataFile,Message_MessageID,Message_HasAttachment,Message_PartiallyDownloaded)
                VALUES (?,1,10,?,?,0,0)""",
                ((i, f"Messages/{i}.olk15Message", f"{i}@test") for i in range(1000, 6302)))
            db.commit()
            with bridge(root) as (_, index):
                assert len(index["Items"]) == 5319
            with closing(sqlite3.connect(root / "ledger.sqlite")) as meta:
                meta.executescript("""
                    INSERT INTO retries SELECT uid,'general-v1/' || policy || '/fixture','InvalidData',1,1,1,NULL
                      FROM items,mailbox_snapshot WHERE record>=1000;
                    CREATE TRIGGER unchanged BEFORE UPDATE ON items
                      BEGIN SELECT RAISE(ABORT,'unchanged item rewrite'); END;
                """)
                for target in [1100, 2200, 3300, 4400, 5302]:
                    with bridge(root) as (conn, restored):
                        assert restored["Items"] == index["Items"]
                        assert len(issues(conn, restored)) == 5302
                        deadline = time.monotonic() + 45
                        while True:
                            request(conn, 0, 2)
                            count, = meta.execute("SELECT COUNT(*) FROM retry_checks").fetchone()
                            if count >= target:
                                break
                            assert time.monotonic() < deadline, (count, target)
                            time.sleep(.1)
                        assert count == target
                        assert meta.execute("SELECT COUNT(*) FROM retries WHERE next_at IS NULL").fetchone() == (5302,)
                        print(f"covered={count}/5302")
                    expected = 902 if target == 5302 else 1100
                    assert f"stage=metadata rows={expected}/{expected} " in (root / "bridge.log").read_text()
                # Simulate clock regression without changing the host clock.
                meta.executescript("""
                    DELETE FROM retries WHERE uid NOT IN (SELECT uid FROM retries ORDER BY uid LIMIT 1101);
                    UPDATE retry_checks SET checked_at=(CAST(strftime('%s','now') AS INTEGER)+3600)*1000;
                """)
                for remaining in [1, 0]:
                    with bridge(root) as (conn, restored):
                        deadline = time.monotonic() + 45
                        while True:
                            request(conn, 0, 2)
                            future, = meta.execute("SELECT COUNT(*) FROM retry_checks WHERE checked_at>(CAST(strftime('%s','now') AS INTEGER)+1)*1000").fetchone()
                            if future == remaining:
                                break
                            assert time.monotonic() < deadline, future
                            time.sleep(.1)
                    assert f"selected={1100 if remaining else 1} overdue={1101 if remaining else 1}" in (root / "bridge.log").read_text()


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run()
