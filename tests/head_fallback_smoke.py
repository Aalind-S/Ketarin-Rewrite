"""Check a fixed-name download on a server that only permits GET."""
import gzip
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory
from threading import Thread
from xml.etree.ElementTree import Element, SubElement, ElementTree

DLL = Path(__file__).resolve().parents[1] / "Ketarin.Cli/bin/Release/net10.0/Ketarin.Cli.dll"


class Origin(BaseHTTPRequestHandler):
    def do_HEAD(self):
        self.send_error(403)

    def do_GET(self):
        if self.server.size is None:
            encoded = gzip.compress(b"package")
            if self.headers.get("Range"):
                self.send_response(206)
                self.send_header("Content-Encoding", "gzip")
                self.send_header("Content-Range", f"bytes 0-0/{len(encoded)}")
                body = encoded[:1]
            else:
                self.send_response(200)
                body = b"package"
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        if self.headers.get("Range") != "bytes=0-0":
            self.send_error(400)
            return
        self.send_response(206)
        self.send_header("Content-Range", f"bytes 0-0/{self.server.size}")
        self.send_header("Content-Length", "1")
        self.end_headers()
        self.wfile.write(b"p")


with TemporaryDirectory() as scratch, ThreadingHTTPServer(("127.0.0.1", 0), Origin) as server:
    Thread(target=server.serve_forever, daemon=True).start()
    try:
        profile = Path(scratch) / "jobs.xml"
        output = Path(scratch) / "package.bin"
        output.write_bytes(b"package")
        root = Element("Jobs")
        job = SubElement(root, "ApplicationJob", Guid="3bbcc6b8-14ce-490e-8b0e-5f1d4ffb0bce")
        SubElement(job, "Name").text = "Fixture"
        SubElement(job, "FixedDownloadUrl").text = f"http://127.0.0.1:{server.server_port}/package.bin"
        SubElement(job, "TargetPath").text = str(output)
        SubElement(job, "PreviousLocation").text = str(output)
        ElementTree(root).write(profile)
        for size, expected in [(7, "No change"), (8, "Update available"), (None, "No change")]:
            server.size = size
            result = run(["dotnet", str(DLL), "check", str(profile), "Fixture"],
                         capture_output=True, text=True, timeout=25)
            assert result.returncode == 0 and expected in result.stdout, result
            assert output.read_bytes() == b"package"
        print("PASS: HEAD 403 fallback compares the complete package size from a one-byte GET")
    finally:
        server.shutdown()
