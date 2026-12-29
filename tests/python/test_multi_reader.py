"""Run isolated OLK15 and PST deployments without shared ports or state."""
import contextlib
import imaplib
import json
import os
from pathlib import Path
import re
import sqlite3
import ssl
import subprocess
import sys
import tempfile
import time

from tests.python.integration import copy_project_files, docker, generate, here


def port(container, number):
    return int(docker("port", container, str(number)).split(":")[-1])


def client(port_number, certificate):
    tls = ssl.create_default_context(cafile=str(certificate))
    return imaplib.IMAP4_SSL("127.0.0.1", port_number, ssl_context=tls, timeout=10)


def wait_ready(port_number, certificate, password, process, log_path):
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError("reader exited before readiness:\n" + log_path.read_text())
        try:
            with client(port_number, certificate) as connection:
                connection.login("archive", password)
                if connection.list()[0] == "OK":
                    return
        except (OSError, imaplib.IMAP4.error):
            pass
        time.sleep(.2)
    raise RuntimeError("reader did not become ready:\n" + log_path.read_text())


def stop(process):
    if process.poll() is None:
        process.terminate()
        process.wait(timeout=15)


def first_uid(connection, folder):
    assert connection.select(folder, readonly=True)[0] == "OK"
    status, data = connection.uid("SEARCH", None, "ALL")
    assert status == "OK" and data[0]
    return data[0].split()[0]


def payload(connection, uid):
    status, data = connection.uid("FETCH", uid, "(BODY.PEEK[])")
    assert status == "OK" and data and isinstance(data[0], tuple)
    return data[0][1]


def close_client(connection):
    try:
        connection.logout()
    except (OSError, imaplib.IMAP4.abort):
        connection.shutdown()


def run():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        olk = root / "olk"
        pst = root / "pst"
        olk.mkdir()
        pst.mkdir()
        copy_project_files(olk, "src/tools/init.py")
        copy_project_files(pst, "src/tools/init.py")
        subprocess.run([sys.executable, "-m", "src.tools.init", "--live"], cwd=olk, check=True)
        with contextlib.closing(sqlite3.connect(olk / "Outlook.sqlite")) as db:
            generate(db, olk)
            db.rollback()
            db.execute("PRAGMA journal_mode=DELETE")

        instance = "isolation"
        state = pst / "state"
        pst_env = dict(os.environ, PST_STATE_ROOT=str(state), PST_INSTANCE=instance)
        pst_home = state / ("pst-" + instance)
        pst_reader_command = ["dotnet", here / "src/pst/bin/Release/net10.0/Pst.dll"]

        containers = []
        processes = []
        try:
            olk_container = docker("run", "--rm", "-d", "--read-only", "--cap-drop=ALL",
                                   "-v", f"{olk}/.local/live/server:/config:ro",
                                   "-p", "127.0.0.1::19993", "-p", "127.0.0.1::19994",
                                   "olk15-live-imap", "bridge")
            containers.append(olk_container)
            olk_port = port(olk_container, 19993)

            olk_log = (olk / "reader.log").open("w")
            olk_process = subprocess.Popen(
                ["dotnet", here / "src/bridge/bin/Release/net10.0/Bridge.dll",
                 olk / "Outlook.sqlite", "1", "--reconstruct"],
                cwd=olk, env=dict(os.environ, OLK15_BRIDGE_PORT=str(port(olk_container, 19994)),
                                  OLK15_DESKTOP_RECONNECT="1"),
                stdout=olk_log, stderr=olk_log)
            processes.append(olk_process)

            olk_password = (olk / ".local/live/password").read_text().strip()
            olk_cert = olk / ".local/live/server/cert.pem"
            try:
                wait_ready(olk_port, olk_cert, olk_password, olk_process, olk / "reader.log")
            except RuntimeError as error:
                raise RuntimeError(str(error) + "\ncontainer:\n" + docker("logs", olk_container)) from error

            subprocess.run([sys.executable, "-m", "src.tools.init", "--pst", instance],
                           cwd=pst, env=pst_env, check=True)
            subprocess.run(["dotnet", here / "tests/Pst/bin/Release/net10.0/PstTests.dll", "test.pst"],
                           cwd=pst, check=True, stdout=subprocess.DEVNULL)
            subprocess.run([*pst_reader_command, "bind", "test.pst", instance],
                           cwd=pst, env=pst_env, check=True)
            pst_container = docker("run", "--rm", "-d", "--read-only", "--cap-drop=ALL",
                                   "-v", f"{pst_home}/server:/config:ro",
                                   "-p", "127.0.0.1::19993", "-p", "127.0.0.1::19994",
                                   "olk15-live-imap", "bridge")
            containers.append(pst_container)
            pst_port = port(pst_container, 19993)
            assert olk_port != pst_port

            def start_pst():
                log = (pst / "reader.log").open("a")
                process = subprocess.Popen(
                    [*pst_reader_command, "serve", "test.pst", instance], cwd=pst,
                    env=dict(pst_env, PST_RELAY_PORT=str(port(pst_container, 19994))),
                    stdout=log, stderr=log)
                processes.append(process)
                return process

            pst_process = start_pst()
            pst_password = (pst_home / "password").read_text().strip()
            pst_cert = pst_home / "server/cert.pem"
            assert olk_password != pst_password
            wait_ready(pst_port, pst_cert, pst_password, pst_process, pst / "reader.log")

            with contextlib.ExitStack() as clients:
                olk_client = client(olk_port, olk_cert)
                pst_client = client(pst_port, pst_cert)
                clients.callback(close_client, pst_client)
                clients.callback(close_client, olk_client)
                olk_client.login("archive", olk_password)
                pst_client.login("archive", pst_password)
                olk_uid = first_uid(olk_client, "Folder-10")
                status, listing = pst_client.list()
                assert status == "OK"
                folders = re.findall(rb"Folder-[A-F0-9]{8}", b" ".join(listing))
                assert folders
                pst_uid = first_uid(pst_client, folders[0].decode())
                olk_before = payload(olk_client, olk_uid)
                pst_before = payload(pst_client, pst_uid)
                assert olk_before != pst_before
                for container, expected in [(olk_container, "OLK15"), (pst_container, "PST-OST")]:
                    raw = docker("exec", container, "/imap", "reader-status", "--json")
                    sample = json.loads(raw)
                    assert len(raw) < 1024 and sample["info"]["format"] == expected
                    assert sample["state"] == "ready" and sample["status"]["generation"] > 0
                    counts = sample["status"]["counts"]
                    assert 0 < counts["verified"] <= counts["published"]
                    if expected == "OLK15":
                        assert sample["counters"]["generation"] == sample["status"]["generation"]
                    else:
                        assert counts["published"] == counts["verified"] and sample["counters"] is None

                stop(pst_process)
                assert payload(olk_client, olk_uid) == olk_before
                pst_process = start_pst()
                wait_ready(pst_port, pst_cert, pst_password, pst_process, pst / "reader.log")
                assert payload(pst_client, pst_uid) == pst_before

                docker("stop", olk_container)
                containers.remove(olk_container)
                assert payload(pst_client, pst_uid) == pst_before
        finally:
            for process in processes:
                stop(process)
            for container in containers:
                subprocess.run(["docker", "stop", container], capture_output=True)
    print("OLK15 and PST remained independent across reader restart and container stop.")


if __name__ == "__main__":
    run()
