"""Generated Mac bridge profile, private TLS socket and disposable retry ledger."""
from contextlib import closing
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time

from tests.python.integration import copy_project_files
from tests.python.test_fast_processing import bridge, here, issues, populate, request


def stats(conn):
    return {k: int(v) for k, v in (pair.split("=") for pair in request(conn, 0, 3).decode().split())}


def run():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        copy_project_files(root, "src/tools/init.py")
        subprocess.run([sys.executable, "-m", "src.tools.init", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            db.execute("UPDATE Mail SET Message_TimeSent=1546304523 WHERE Record_RecordID=21")
            db.commit()
            source = root / "Messages/21.olk15Message"
            original = source.read_bytes()
            source.write_bytes(b"invalid")
            with closing(sqlite3.connect(root / "ledger.sqlite")) as meta:
                def uid(record):
                    return meta.execute("SELECT uid FROM items WHERE active=1 AND record=?", (record,)).fetchone()[0]

                def failure(key):
                    return meta.execute("SELECT issue,attempts,next_at,last_at FROM retries WHERE uid=?", (key,)).fetchone()

                with bridge(root) as (conn, index):
                    validity = index["Validity"]
                    bad, good = uid(21), uid(1)
                    assert stats(conn)["pending"] == len(index["Items"])
                    for _ in range(5):
                        assert not request(conn, validity, bad)
                    initial = failure(bad)
                    assert initial[1] == 1 and initial[2] is None
                    assert stats(conn)["cache_hits"] == 4 and stats(conn)["quarantined"] == 1
                    assert request(conn, validity, good)
                    assert stats(conn)["verified"] == 1
                    # The cache HTML references a missing inline part. Force deadlines
                    # in this disposable database to exercise every backoff step.
                    missing = uid(25)
                    for attempts, delay in enumerate((300, 1800, 7200, 86400, 86400), 1):
                        assert not request(conn, validity, missing)
                        issue, count, due, last = failure(missing)
                        assert issue == "MissingPart" and count == attempts, failure(missing)
                        assert delay * .8 <= due-last <= delay * 1.2
                        assert not request(conn, validity, missing)
                        assert failure(missing)[1] == attempts
                        if attempts < 5:
                            meta.execute("UPDATE retries SET next_at=0 WHERE uid=?", (missing,))
                            meta.commit()
                    assert stats(conn)["deferred"] == 1
                    log = (root / "bridge.log").read_text()
                    assert "message_date=2019-01-01T04:02:03+03:00 folder=Recovered/Cache" in log
                    assert "message_id=21@secret.test attempts=1 next_retry=none cached=true" in log
                    assert "message_id=25@secret.test attempts=5 next_retry=20" in log
                    assert "from@secret.test" not in log

                    # Native size mismatch gets a single normal confirmation.
                    size_uid = uid(7)
                    assert not request(conn, validity, size_uid)
                    assert meta.execute("SELECT reason FROM retry_reasons WHERE uid=?", (size_uid,)).fetchone() == ("DeclaredLarger",)
                    meta.execute("UPDATE retries SET next_at=0 WHERE uid=?", (size_uid,))
                    meta.commit()
                    assert not request(conn, validity, size_uid)
                    reason, count, due, last = failure(size_uid)
                    assert reason == "MissingPart" and count == 2 and 86400*.8 <= due-last <= 86400*1.2
                    stable = failure(size_uid)

                meta.execute("""UPDATE retries SET fingerprint='11111111-2222-3333-4444-555555555555' ||
                                substr(fingerprint,instr(fingerprint,'/')) WHERE uid=?""", (bad,))
                meta.commit()
                with bridge(root) as (conn, index):
                    assert failure(size_uid) == stable
                    markers = issues(conn, index)
                    assert markers[str(bad)] == initial[0]
                    assert markers[str(missing)] == "MissingPart"
                    assert str(good) not in markers
                    assert not request(conn, validity, bad)
                    assert failure(bad) == initial and stats(conn)["cache_hits"] == 1
                    # Simulate a due transient failure on a now readable message.
                    meta.execute("""INSERT INTO retries SELECT ?,fingerprint,'MissingPart',1,first_at,last_at,0
                                    FROM retries WHERE uid=?""", (good, bad))
                    meta.commit()
                    deadline = time.monotonic() + 20
                    while failure(good):
                        assert time.monotonic() < deadline
                        time.sleep(.25)
                    assert stats(conn)["recovered"] == 1
                    assert request(conn, validity, good)
                # A changed structure rule must not requeue unrelated size
                # failures or erase their confirmation history.
                other = uid(12)
                meta.execute("""INSERT INTO retries VALUES(?, 'structure-v0/old',
                                'UnsupportedStructure', 3, 1, 1, NULL)""", (other,))
                meta.commit()
                start = int(time.time())
                with bridge(root) as (conn, index):
                    assert failure(size_uid) == stable
                    assert start <= failure(other)[2] <= int(time.time()) + 300
                    assert failure(bad) == initial

                # Correct the generated header only. The previous UID remains
                # unavailable and its private reason must be removed.
                native = root / "Message Sources/7.olk15MsgSource"
                native.write_bytes(native.read_bytes().replace(b"size=4", b"size=3"))
                source.write_bytes(original)
                with bridge(root) as (conn, index):
                    deadline = time.monotonic() + 20
                    while uid(21) == bad:
                        assert time.monotonic() < deadline
                        request(conn)
                        time.sleep(.1)
                    assert uid(7) > size_uid and not request(conn, validity, size_uid)
                    assert b"<7@test>" in request(conn, validity, uid(7))
                    assert meta.execute("SELECT reason FROM retry_reasons WHERE uid=?", (size_uid,)).fetchone() is None
                    assert failure(bad) is None
                    assert not request(conn, validity, bad)
                    assert b"<21@secret.test>" in request(conn, validity, uid(21))

                # Force a frame overflow without building a huge profile.
                # This synthetic quarantine value must never reach the wire.
                meta.execute("DELETE FROM retries")
                meta.execute("""INSERT INTO retries SELECT ?, 'general-v1/' || policy ||
                    '/fixture', ?, 1, 1, 1, NULL FROM mailbox_snapshot""", (other, "X" * (16 << 20)))
                meta.commit()
                with bridge(root) as (conn, restored):
                    assert "IssuesRevision" not in restored and "Issues" not in restored
                    assert "stage=issues omitted=limit" in (root / "bridge.log").read_text()
                    assert restored["Validity"] == validity
                    assert request(conn, validity, good)


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run()
