"""Full Docker CLI to native reader test, using only the disposable WAL fixture."""
import imaplib
import json
import ssl
import subprocess
import sys
import time

from tests.python.test_verified_cache import CACHE, ids, run, docker


def revalidate(root, container, home, part):
    def command(*args):
        reply = json.loads(docker("exec", container, "/imap", "reader-revalidate", *args))
        assert reply["accepted"], reply
        return reply["job"]

    def wait_for(state):
        deadline = time.monotonic() + 120
        while True:
            job = command("--status")
            if job["state"] == state:
                return job
            assert time.monotonic() < deadline, job
            time.sleep(.5)

    tls = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    port = int(docker("port", container, "19993").split(":")[-1])
    password = (home / "password").read_text().strip()
    launcher = [sys.executable, "-m", "src.desktop.desktop", container]
    subprocess.run(launcher + ["--verified-cache", "on"], cwd=root, check=True)
    for restart in (False, True):
        with (root / "log").open("w") as log:
            proc = subprocess.Popen(launcher, cwd=root, stderr=log)
        try:
            with imaplib.IMAP4_SSL("127.0.0.1", port, ssl_context=tls, timeout=30) as client:
                client.login("archive", password)
                deadline = time.monotonic() + 90
                while client.list()[0] != "OK":
                    assert proc.poll() is None and time.monotonic() < deadline
                    time.sleep(.25)
                current = ids(client, "Folder-10", 12)
                if not restart:
                    before = current
                    assert command("--status")["state"] == "idle"
                    job = command("--scope", "pending")
                    assert job["state"] == "running" and job["total"] == 17, job
                    progress = json.loads(docker("exec", container, "/imap", "reader-status", "--json"))
                    assert progress["status"]["progress"]["phase"] == "Revalidate-pending", progress
                    assert client.uid("FETCH", current[1][0], "(BODY.PEEK[])")[0] == "OK"
                    paused = command("--pause")
                    assert paused["state"] == "paused"
                    continue
                assert before == current
                job = command("--status")
                assert job["state"] == "paused" and job["completed"] >= paused["completed"]
                assert command("--resume")["state"] == "running"
                finished = wait_for("completed")
                assert finished["completed"] == 17 and finished["verified"] and finished["failed"], finished
                assert finished["verified"] + finished["failed"] + finished["skipped"] == 17
                failed = command("--scope", "failed")
                assert 0 < failed["total"] <= finished["failed"], failed
                assert wait_for("completed")["failed"] > 0
                assert command("--scope", "all")["total"] == 17
                assert command("--cancel")["state"] == "cancelled"
                assert command("--status")["state"] == "cancelled"
                assert ids(client, "Folder-10", 12) == before
                # Change a verified attachment without changing its catalog record.
                # The old UID must retire and the pass must follow only its replacement.
                previous = ids(client, CACHE, 5)
                original = part.read_bytes()
                assert original.endswith(b"YWJj")
                part.write_bytes(original[:-4] + b"ZGVm")
                assert command("--scope", "all")["total"] == 17
                reconciled = wait_for("completed")
                assert reconciled["total"] == reconciled["completed"] == 17
                assert reconciled["replaced"] >= 1, reconciled
                assert sum(reconciled[key] for key in ("alreadyVerified", "changed", "deferred", "retired")) == reconciled["skipped"]
                updated = ids(client, CACHE, 5)
                assert previous[0] == updated[0] and previous[1][0] not in updated[1]
                assert ids(client, "Folder-10", 12) == before
                print("Revalidation scopes, progress, pause, restart, resume, cancel and UID replacement passed.")
        finally:
            proc.terminate()
            proc.wait(timeout=20)


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run(revalidate)
