"""Isolated generated MSG -> bridge -> Go -> IMAPS regression."""
import email
from email.policy import default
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
    env = dict(os.environ, MSG_INSTANCE=instance, MSG_STATE_ROOT=str(state),
               MSG_RELAY_PORT=free_port(), MSG_IMAP_PORT=free_port())

    def run(*cmd):
        subprocess.run(cmd, check=True, cwd=root, env=env)

    for name in ["compose.msg.yaml", "Dockerfile", ".dockerignore"]:
        shutil.copy(repo / name, root)
    for name in ["src/__init__.py", "src/tools/__init__.py", "src/tools/init.py"]:
        target = root / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy(repo / name, target)
    run("python3", "-m", "src.tools.init", "--msg", instance)
    home = state / ("msg-" + instance)
    (root / ".local/bin").mkdir(parents=True)
    shutil.copy(repo / ".local/bin/imap", root / ".local/bin")
    run("dotnet", repo / "tests/Msg/bin/Release/net10.0/MsgTests.dll", "messages")
    reader = ["dotnet", repo / "src/msg/bin/Release/net10.0/Msg.dll"]
    run(*reader, "probe", "messages")
    run(*reader, "bind", "messages", instance)
    compose = ["docker", "compose", "-f", "compose.msg.yaml"]
    context = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    try:
        run(*compose, "up", "--build", "--wait")
        previous = None
        for _ in range(2):
            process = subprocess.Popen([*reader, "serve", "messages", instance], cwd=root, env=env)
            try:
                with imaplib.IMAP4_SSL("127.0.0.1", int(env["MSG_IMAP_PORT"]),
                                       ssl_context=context, timeout=10) as client:
                    client.login("archive", (home / "password").read_text().strip())
                    deadline = time.monotonic() + 90
                    while True:
                        assert process.poll() is None
                        status, _ = client.select("MSG", readonly=True)
                        if status == "OK":
                            break
                        assert time.monotonic() < deadline
                        time.sleep(.25)
                    validity = client.response("UIDVALIDITY")[1]
                    raw = subprocess.check_output([*compose, "exec", "-T", "imap", "/imap", "reader-status", "--json"],
                                                  cwd=root, env=env)
                    report = json.loads(raw)
                    assert len(raw) <= 1024 and report["info"]["format"] == "MSG"
                    counts = report["status"]["counts"]
                    assert counts["published"] == counts["verified"] > 0
                    def revalidate(*args):
                        reply = subprocess.check_output(
                            [*compose, "exec", "-T", "imap", "/imap", "reader-revalidate", *args],
                            cwd=root, env=env, timeout=30)
                        return json.loads(reply)["job"]

                    if previous is None:
                        assert revalidate("--scope", "pending")["total"] == 0
                        assert revalidate("--scope", "failed")["total"] == 0
                        assert revalidate("--scope", "all")["total"] == 2
                        deadline = time.monotonic() + 30
                        while revalidate("--status")["state"] != "completed":
                            assert time.monotonic() < deadline
                            time.sleep(.5)
                    assert revalidate("--status")["verified"] == 2
                    status, ids = client.uid("SEARCH", None, "ALL")
                    assert status == "OK" and len(ids[0].split()) == 2
                    status, data = client.uid("FETCH", ids[0].split()[-1], "(BODY.PEEK[])")
                    assert status == "OK"
                    wire = data[0][1]
                    message = email.message_from_bytes(wire, policy=default)
                    assert message.get_body().get_content().startswith("<b>HTML ")
                    assert next(message.iter_attachments()).get_payload(decode=True) == bytes([0, 1, 2, 255])
                    current = (validity, ids, wire)
                    assert previous is None or previous == current
                    previous = current
            finally:
                process.terminate()
                process.wait(timeout=10)
        print("MSG IMAPS restart passed")
    finally:
        run(*compose, "down", "--rmi", "local")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=repo / ".local") as tmp:
        main(Path(tmp))
