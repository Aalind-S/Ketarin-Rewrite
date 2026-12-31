"""Run Update in separate processes against interrupted single-stream responses."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory
from threading import Thread
from xml.sax.saxutils import escape
import socket

dll = Path(__file__).resolve().parents[1] / "Ketarin.Cli/bin/Release/net10.0/Ketarin.Cli.dll"
data = bytes(range(256)) * 8192
cut = 512 * 1024 + 3

class Origin(BaseHTTPRequestHandler):
    def do_HEAD(self):
        self.send_response(200)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()

    def do_GET(self):
        first = not self.server.requests
        second_cut = self.path == "/twice" and len(self.server.requests) == 2
        request = self.headers.get("Range")
        self.server.requests.append((request, self.headers.get("If-Range")))
        changed = self.path == "/changed" and not first
        body = b"Z" * len(data) if changed else data
        tag = '"new"' if changed else '"original"'
        if request and self.path != "/ignored":
            self.send_response(206)
            start = int(request.split("=")[1].split("-")[0]) + (self.path == "/wrong-offset")
            self.send_header("Content-Range", f"bytes {start}-{len(data)-1}/{len(data)}")
            if self.path == "/wrong-tag":
                tag = '"different"'
            body = data[start:] if self.path in ("/resume", "/retry", "/twice") else b"X" * (len(data)-cut)
        else:
            self.send_response(200)
        self.send_header("ETag", tag)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body[:cut] if first or second_cut else body)
            if first or second_cut:
                self.connection.shutdown(socket.SHUT_WR)
        except ConnectionError:
            pass

with ThreadingHTTPServer(("127.0.0.1", 0), Origin) as server, TemporaryDirectory() as scratch:
    Thread(target=server.serve_forever, daemon=True).start()
    try:
        for case in ("resume", "twice", "changed", "ignored", "wrong-offset", "wrong-tag", "damaged", "retry"):
            server.requests = []
            folder = Path(scratch) / case
            folder.mkdir()
            target = folder / "image.bin"
            jobs = folder / "jobs.xml"
            jobs.write_text(f"""<Jobs><DownloadSettings><SegmentCount>1</SegmentCount>
                <RetryCount>{int(case == 'retry')}</RetryCount></DownloadSettings>
                <ApplicationJob Guid="bb20ebdf-a44c-403a-81d8-35bd9202bb40">
                <Name>Fixture</Name><SourceType>FixedUrl</SourceType>
                <FixedDownloadUrl>http://127.0.0.1:{server.server_port}/{case}</FixedDownloadUrl>
                <TargetPath>{escape(str(target))}</TargetPath></ApplicationJob></Jobs>""")
            def update():
                return run(["dotnet", str(dll), "update-profile", str(jobs)],
                           capture_output=True, text=True, timeout=30)
            result = update()
            if case != "retry":
                assert not target.exists() and "Saved " in result.stdout, result
                parts = list(folder.glob("Ketarin-*.partial"))
                assert len(parts) == 1, (parts, result)
                partial = parts[0]
                assert partial.read_bytes()[:cut] == data[:cut], result
                if case == "damaged":
                    partial.write_bytes(b"unrelated file" * 12)
                result = update()
            if case == "twice":
                assert not target.exists() and partial.read_bytes()[:2*cut] == data[:2*cut], result
                result = update()
            assert result.returncode == 0, result
            assert target.read_bytes() == (b"Z" * len(data) if case == "changed" else data), result
            ranges = [row for row in server.requests if row[0]]
            expected = [] if case in ("changed", "damaged") else [(f"bytes={cut}-{len(data)-1}", '"original"')]
            if case == "twice":
                expected.append((f"bytes={2*cut}-{len(data)-1}", '"original"'))
            assert ranges == expected, (case, server.requests, result)
            if case == "damaged":
                assert partial.read_bytes() == b"unrelated file" * 12
            else:
                assert not list(folder.glob("*.partial")), result
            assert not list(folder.glob("*.tmp")), result
            print("PASS", case)
    finally:
        server.shutdown()
