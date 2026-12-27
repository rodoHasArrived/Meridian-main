#!/usr/bin/env python3
"""Time a Meridian host from process start to its first answered request (Linux only).

Each run starts the built host with an empty data root, waits until /healthz answers, records the
timings and stops it. "listening" is when the port accepts a connection. "first request" is how
long that first /healthz call took, which includes any endpoint building still to do.

The host migrates the database it is given, so only a loopback PostgreSQL is accepted. Use a
disposable database whose Security Master capability floor is active; the README under
benchmarks/results/host-startup-2026-12-24 has the setup statements.

Example:
  python3 benchmarks/run-host-startup-probe.py --database probe --user bench \\
      --label after --runs 5 src/Meridian/bin/Release/net10.0/Meridian.dll

--round-trip-ms adds that delay to every database round trip, to stand in for a remote server.
--first-request-after waits that many seconds after process start before the first request.
Set PGPASSWORD if the role needs a password. Compare builds on the same machine, alternating them.
"""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import http.client
import json
import os
from pathlib import Path
import re
import signal
import socket
import statistics
import subprocess
import sys
import tempfile
import threading
import time

SAMPLE_CONFIG = Path(__file__).resolve().parents[1] / "config" / "appsettings.sample.json"
START_LIMIT_SECONDS = 90


def free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


async def _pump(reader: asyncio.StreamReader, writer: asyncio.StreamWriter, delay: float) -> None:
    """Forward bytes after a fixed delay, keeping order and not limiting throughput."""
    loop = asyncio.get_running_loop()
    queue: asyncio.Queue[tuple[float, bytes]] = asyncio.Queue()

    async def send() -> None:
        while True:
            due, data = await queue.get()
            if not data:
                writer.close()
                return
            await asyncio.sleep(max(0.0, due - loop.time()))
            writer.write(data)

    sender = asyncio.create_task(send())
    with contextlib.suppress(ConnectionError):
        while data := await reader.read(65536):
            queue.put_nowait((loop.time() + delay, data))
    queue.put_nowait((0.0, b""))
    await sender


def start_delay_proxy(target_port: int, round_trip_ms: float) -> int:
    port = free_port()
    ready = threading.Event()

    async def handle(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        server_reader, server_writer = await asyncio.open_connection("127.0.0.1", target_port)
        half = round_trip_ms / 2000
        await asyncio.gather(_pump(reader, server_writer, half), _pump(server_reader, writer, half))

    async def serve() -> None:
        server = await asyncio.start_server(handle, "127.0.0.1", port)
        ready.set()
        await server.serve_forever()

    threading.Thread(target=lambda: asyncio.run(serve()), daemon=True).start()
    ready.wait(10)
    return port


def cpu_ms(pid: int) -> float:
    fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
    return (int(fields[11]) + int(fields[12])) * 1000 / os.sysconf("SC_CLK_TCK")


def run_once(host: Path, database: str, first_request_after: float) -> dict[str, float]:
    port = free_port()
    with tempfile.TemporaryDirectory(prefix="meridian-startup-") as root:
        text = SAMPLE_CONFIG.read_text(encoding="utf-8")
        text = text.replace('"DataRoot": "data"', f'"DataRoot": "{root}/data"')
        text = re.sub(r'"http://localhost:8080"', f'"http://127.0.0.1:{port}"', text)
        config = Path(root, "appsettings.json")
        config.write_text(text, encoding="utf-8")
        log_path = Path(root, "host.log")
        env = dict(os.environ, MDC_SYNTHETIC_MODE="1", MERIDIAN_DATABASE_URL=database)
        with log_path.open("w", encoding="utf-8") as log:
            started = time.perf_counter()
            process = subprocess.Popen(
                ["dotnet", str(host), "--config", str(config), "--mode", "desktop"],
                cwd=root, env=env, stdout=log, stderr=subprocess.STDOUT,
            )
            try:
                time.sleep(first_request_after)
                while True:
                    if process.poll() is not None or time.perf_counter() - started > START_LIMIT_SECONDS:
                        tail = log_path.read_text(encoding="utf-8", errors="replace")[-3000:]
                        raise SystemExit(f"The host did not start:\n{tail}")
                    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=60)
                    try:
                        connection.connect()
                    except OSError:
                        time.sleep(0.01)
                        continue
                    connected = time.perf_counter()
                    connection.request("GET", "/healthz")
                    response = connection.getresponse()
                    response.read()
                    answered = time.perf_counter()
                    connection.close()
                    if response.status != 200:
                        raise SystemExit(f"/healthz answered {response.status}")
                    break
                return {
                    "listening ms": (connected - started) * 1000,
                    "first request ms": (answered - connected) * 1000,
                    "healthy ms": (answered - started) * 1000,
                    "process CPU ms": cpu_ms(process.pid),
                }
            finally:
                if process.poll() is None:
                    process.send_signal(signal.SIGTERM)
                    try:
                        process.wait(40)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()


def under_load(workflow: Path, host: Path, database: str, delay: float) -> dict[str, float]:
    """Start only after the mixed probe has prepared fixtures and reached its workload barrier."""
    with subprocess.Popen(
        ["dotnet", "exec", "--runtimeconfig", str(host.with_suffix(".runtimeconfig.json")),
         str(workflow.resolve()), "--workflow", "--signal"],
        stdout=subprocess.PIPE, text=True,
    ) as process:
        assert process.stdout is not None
        try:
            for line in process.stdout:
                if line.strip() == "workflow-started":
                    break
            else:
                raise SystemExit("Workflow did not reach the load barrier")
            result = run_once(host, database, delay)
            output, _ = process.communicate(timeout=180)
            print(output, end="")
            if process.returncode not in (0, 1) or not output.strip():
                raise SystemExit("Competing workflow failed")
            report = json.loads(output.strip().splitlines()[-1])
            result["workflow failures"] = len(report["failures"])
            result["mixed load ms"] = report["overlapMs"]
            return result
        finally:
            if process.poll() is None:
                process.terminate()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("host", type=Path, help="built Meridian.dll")
    parser.add_argument("--database", required=True, help="disposable database on this machine")
    parser.add_argument("--user", required=True)
    parser.add_argument("--port", type=int, default=5432, help="PostgreSQL port on 127.0.0.1")
    parser.add_argument("--workflow", type=Path, help="run competing Meridian.Benchmarks.dll workflow during startup")
    parser.add_argument("--label", default="host")
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--round-trip-ms", type=float, default=0)
    parser.add_argument("--first-request-after", type=float, default=0, metavar="SECONDS")
    args = parser.parse_args()
    if not sys.platform.startswith("linux"):
        parser.error("this probe reads /proc and runs on Linux only")

    port = start_delay_proxy(args.port, args.round_trip_ms) if args.round_trip_ms > 0 else args.port
    database = f"Host=127.0.0.1;Port={port};Database={args.database};Username={args.user}"
    if password := os.environ.get("PGPASSWORD"):
        database += f";Password={password}"

    results = [
        under_load(args.workflow, args.host.resolve(), database, args.first_request_after)
        if args.workflow else run_once(args.host.resolve(), database, args.first_request_after)
        for _ in range(args.runs)
    ]
    print(f"{args.label}: {args.runs} runs, round trip +{args.round_trip_ms:g} ms")
    for name in results[0]:
        values = [result[name] for result in results]
        print(f"  {name:18} median {statistics.median(values):8.0f}  min {min(values):8.0f}  max {max(values):8.0f}")
    if any(result.get("workflow failures") for result in results):
        raise SystemExit("Competing workflow exceeded its budget")


if __name__ == "__main__":
    main()
