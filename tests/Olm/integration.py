"""Native Outlook for Mac OLM -> bridge -> Go -> IMAPS regression."""
import email
from email.policy import default
import hashlib
import imaplib
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import ssl
import subprocess
import tempfile
import time

repo = Path(__file__).resolve().parents[2]


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return str(sock.getsockname()[1])


def main(root):
    instance = secrets.token_hex(5)
    state = root / "custom state"
    env = dict(os.environ, OLM_INSTANCE=instance, OLM_STATE_ROOT=str(state),
               OLM_RELAY_PORT=free_port(), OLM_IMAP_PORT=free_port())

    def run(*cmd):
        subprocess.run(cmd, check=True, cwd=root, env=env)

    for name in ["compose.olm.yaml", "Dockerfile", ".dockerignore"]:
        shutil.copy(repo / name, root)
    for name in ["src/__init__.py", "src/tools/__init__.py", "src/tools/init.py"]:
        target = root / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy(repo / name, target)
    run("python3", "-m", "src.tools.init", "--olm", instance)
    home = state / ("olm-" + instance)
    (root / ".local/bin").mkdir(parents=True)
    shutil.copy(repo / ".local/bin/imap", root / ".local/bin")
    shutil.copy(repo / "tests/Olm/Fixtures/native-outlook.olm", root / "native.olm")
    reader = ["dotnet", repo / "src/olm/bin/Release/net10.0/Olm.dll"]
    run(*reader, "probe", "native.olm")
    run(*reader, "bind", "native.olm", instance, "--allow-partial")
    compose = ["docker", "compose", "-f", "compose.olm.yaml"]
    context = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    try:
        run(*compose, "up", "--build", "--wait")
        previous = None
        for _ in range(2):
            process = subprocess.Popen([*reader, "serve", "native.olm", instance, "--allow-partial"],
                                       cwd=root, env=env)
            try:
                with imaplib.IMAP4_SSL("127.0.0.1", int(env["OLM_IMAP_PORT"]),
                                       ssl_context=context, timeout=10) as client:
                    client.login("archive", (home / "password").read_text().strip())
                    deadline = time.monotonic() + 90
                    while True:
                        assert process.poll() is None
                        status, _ = client.select("OLM", readonly=True)
                        if status == "OK":
                            break
                        assert time.monotonic() < deadline
                        time.sleep(.25)
                    validity = client.response("UIDVALIDITY")[1]
                    raw = subprocess.check_output([*compose, "exec", "-T", "imap", "/imap", "reader-status", "--json"],
                                                  cwd=root, env=env)
                    report = json.loads(raw)
                    assert len(raw) <= 1024 and report["info"]["format"] == "OLM"
                    counts = report["status"]["counts"]
                    assert counts["published"] == counts["verified"] > 0
                    status, ids = client.uid("SEARCH", None, "ALL")
                    assert status == "OK" and len(ids[0].split()) == 1
                    status, data = client.uid("FETCH", ids[0].split()[0], "(BODY.PEEK[])")
                    assert status == "OK"
                    wire = data[0][1]
                    message = email.message_from_bytes(wire, policy=default)
                    assert message["Subject"] == "OfficeIMO validation — Zażółć 日本語"
                    hashes = {
                        hashlib.sha256(part.get_payload(decode=True)).hexdigest()
                        for part in message.walk() if part.get_filename()
                    }
                    assert hashes == {
                        "a31bc9e0d54f843f4a3c088c88f7542e3ca553a0d9f2ec5956bb1e3ae23621d5",
                        "3d5b3a5d3cbfe3b002f15d1b73331b9ab4f528831c9631cc09e41e032d8ceb2f",
                    }
                    current = (validity, ids, wire)
                    assert previous is None or previous == current
                    previous = current
            finally:
                process.terminate()
                process.wait(timeout=10)
        print("OLM IMAPS restart passed")
    finally:
        run(*compose, "down", "--rmi", "local")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=repo / ".local") as tmp:
        main(Path(tmp))
