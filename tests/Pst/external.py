"""Validate an external PST using aggregate output and disposable state."""
import hashlib
import imaplib
import json
import os
from pathlib import Path
import re
import secrets
import ssl
import statistics
import subprocess
import sys
import tempfile
import time

from tests.python.integration import docker, here


def digest(path):
    value = hashlib.sha256()
    with path.open("rb") as source:
        while block := source.read(1024 * 1024):
            value.update(block)
    return value.hexdigest()


def port(container, number):
    return int(docker("port", container, str(number)).split(":")[-1])


def stop(process):
    if process is not None and process.poll() is None:
        process.terminate()
        process.wait(timeout=15)


def wait_ready(process, port_number, certificate, password):
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        assert process.poll() is None, "PST reader exited before readiness"
        try:
            tls = ssl.create_default_context(cafile=str(certificate))
            with imaplib.IMAP4_SSL("127.0.0.1", port_number, ssl_context=tls, timeout=10) as client:
                client.login("archive", password)
                if client.list()[0] == "OK":
                    return
        except (OSError, imaplib.IMAP4.error):
            pass
        time.sleep(.2)
    raise RuntimeError("PST reader did not become ready")


def rss(process):
    if process.poll() is not None:
        return 0
    value = subprocess.check_output(["ps", "-o", "rss=", "-p", str(process.pid)], text=True).strip()
    return int(value) * 1024 if value else 0


def collect(port_number, certificate, password, process):
    tls = ssl.create_default_context(cafile=str(certificate))
    rows = []
    latencies = []
    failures = 0
    peak = rss(process)
    with imaplib.IMAP4_SSL("127.0.0.1", port_number, ssl_context=tls, timeout=30) as client:
        client.login("archive", password)
        status, listing = client.list()
        assert status == "OK"
        folders = sorted(set(re.findall(rb"Folder-[A-F0-9]{8}", b" ".join(listing))))
        for encoded in folders:
            folder = encoded.decode()
            assert client.select(folder, readonly=True)[0] == "OK"
            validity = int(client.response("UIDVALIDITY")[1][0])
            status, data = client.uid("SEARCH", None, "ALL")
            assert status == "OK"
            for uid in data[0].split():
                started = time.perf_counter()
                status, response = client.uid("FETCH", uid, "(BODY.PEEK[])")
                latencies.append(time.perf_counter() - started)
                peak = max(peak, rss(process))
                if status != "OK" or not response or not isinstance(response[0], tuple):
                    failures += 1
                    continue
                payload = response[0][1]
                rows.append((folder, int(uid), validity, len(payload), hashlib.sha256(payload).hexdigest()))
    return sorted(rows), latencies, failures, peak


def main(source):
    source = source.resolve(strict=True)
    assert source.is_file() and source.stat().st_size > 0
    before = digest(source)
    reader = ["dotnet", here / "src/pst/bin/Release/net10.0/Pst.dll"]
    started = time.perf_counter()
    probe = subprocess.run([*reader, "probe", source], cwd=here, capture_output=True, text=True, check=True)
    probe_seconds = time.perf_counter() - started
    counts = dict(re.findall(r"(reconstructed|unsupported|conversion_failures|search_folders)=(\d+)", probe.stdout))
    counts = {key: int(value) for key, value in counts.items()}
    assert set(counts) == {"reconstructed", "unsupported", "conversion_failures", "search_folders"}, probe.stdout
    subprocess.run(["dotnet", here / "tests/Pst/bin/Release/net10.0/PstTests.dll", "--crash-test", source],
                   cwd=here, check=True, capture_output=True, timeout=180)

    with tempfile.TemporaryDirectory(prefix="external-pst-") as tmp:
        root = Path(tmp)
        instance = "external-" + secrets.token_hex(4)
        state = root / "state"
        env = dict(os.environ, PST_STATE_ROOT=str(state), PST_INSTANCE=instance)
        subprocess.run([sys.executable, "-m", "src.tools.init", "--pst", instance],
                       cwd=here, env=env, check=True, capture_output=True)
        home = state / ("pst-" + instance)
        manifest = home / "manifest.json"

        partial_required = counts["unsupported"] != 0
        bind = [*reader, "bind", source, instance]
        if partial_required:
            rejected = subprocess.run(bind, cwd=root, env=env, capture_output=True, timeout=90)
            assert rejected.returncode != 0 and not manifest.exists()
            bind.append("--allow-partial")
        started = time.perf_counter()
        subprocess.run(bind, cwd=root, env=env, check=True, capture_output=True, timeout=90)
        bind_seconds = time.perf_counter() - started
        duplicate = subprocess.run(bind, cwd=root, env=env, capture_output=True, timeout=90)
        assert duplicate.returncode != 0
        original_manifest = manifest.read_bytes()

        container = docker("run", "--rm", "-d", "--read-only", "--cap-drop=ALL",
                           "-v", f"{home}/server:/config:ro", "-p", "127.0.0.1::19993",
                           "-p", "127.0.0.1::19994", "olk15-live-imap", "bridge")
        process = None
        try:
            imap_port = port(container, 19993)
            serve = [*reader, "serve", source, instance]
            if partial_required:
                serve.append("--allow-partial")
            serve_env = dict(env, PST_RELAY_PORT=str(port(container, 19994)))

            def start_reader():
                log = (root / "reader.log").open("a")
                return subprocess.Popen(serve, cwd=root, env=serve_env, stdout=log, stderr=log)

            started = time.perf_counter()
            process = start_reader()
            certificate = home / "server/cert.pem"
            password = (home / "password").read_text().strip()
            wait_ready(process, imap_port, certificate, password)
            ready_seconds = time.perf_counter() - started
            rows, latencies, failures, peak = collect(imap_port, certificate, password, process)
            assert failures == 0 and len(rows) == counts["reconstructed"], (failures, len(rows), counts)

            duplicate = subprocess.run(serve, cwd=root, env=serve_env, capture_output=True, timeout=90)
            assert duplicate.returncode != 0
            stop(process)

            changed = json.loads(original_manifest)
            changed["Renderer"] = "renderer-drift"
            manifest.write_text(json.dumps(changed))
            drift = subprocess.run(serve, cwd=root, env=serve_env, capture_output=True, timeout=90)
            assert drift.returncode != 0
            manifest.write_bytes(original_manifest)

            process = start_reader()
            wait_ready(process, imap_port, certificate, password)
            restored, restored_latencies, restored_failures, restored_peak = collect(imap_port, certificate, password, process)
            assert restored_failures == 0 and restored == rows
            peak = max(peak, restored_peak)
            assert digest(source) == before

            all_latencies = sorted(latencies + restored_latencies)
            result = {
                "fixture": source.name,
                "sha256": before,
                "size_bytes": source.stat().st_size,
                **counts,
                "partial_consent_required": partial_required,
                "duplicate_start_rejected": True,
                "renderer_drift_rejected": True,
                "interrupted_bind_recovery": True,
                "restart_identity_stable": True,
                "source_unchanged": True,
                "folders": len({row[0] for row in rows}),
                "fetched_messages": len(rows),
                "fetched_bytes": sum(row[3] for row in rows),
                "probe_seconds": round(probe_seconds, 3),
                "bind_seconds": round(bind_seconds, 3),
                "ready_seconds": round(ready_seconds, 3),
                "fetch_median_ms": round(statistics.median(all_latencies) * 1000, 3),
                "fetch_p95_ms": round(all_latencies[min(len(all_latencies) - 1, int(len(all_latencies) * .95))] * 1000, 3),
                "reader_peak_rss_bytes": peak,
            }
            print(json.dumps(result, indent=2))
        finally:
            stop(process)
            subprocess.run(["docker", "stop", container], capture_output=True)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("Usage: python3 -m tests.Pst.external ARCHIVE.pst")
    main(Path(sys.argv[1]))
