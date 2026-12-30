"""Exercise the real update queue with one download slot and a loopback link resolver."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory
from threading import Event, Thread
from time import sleep
from xml.etree.ElementTree import Element, SubElement, ElementTree


class Origin(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/first":
            self.send_response(200)
            self.send_header("Content-Length", "196608")
            self.end_headers()
            self.wfile.write(b"a" * 65536)
            self.wfile.flush()
            sleep(0.85)
            self.wfile.write(b"b" * 65536)
            self.wfile.flush()
            link_seen.wait(4 if expect_early else 0.4)
            events.append("last chunk")
            self.wfile.write(b"c" * 65536)
            return
        if self.path == "/link":
            events.append("link")
            link_seen.set()
            if fail_once and events.count("link") == 1:
                self.send_error(404)
                return
            self.send_response(200)
            self.send_header("Set-Cookie", "ticket=ready; Path=/")
            self.end_headers()
            self.wfile.write((base + "/package").encode())
            return
        if self.path != "/package" or self.headers.get("Cookie") != "ticket=ready":
            self.send_error(403)
            return
        events.append("package")
        self.send_response(200)
        self.send_header("Content-Length", "4")
        self.end_headers()
        self.wfile.write(b"pass")


dll = Path(__file__).resolve().parents[1] / "Ketarin.Cli/bin/Release/net10.0/Ketarin.Cli.dll"
with ThreadingHTTPServer(("127.0.0.1", 0), Origin) as server, TemporaryDirectory() as tmp:
    Thread(target=server.serve_forever, daemon=True).start()
    base = f"http://127.0.0.1:{server.server_port}"
    try:
        for mode in ("default", "enabled", "exclusive", "failure"):
            root = Path(tmp) / mode
            root.mkdir()
            events, link_seen = [], Event()
            expect_early, fail_once = mode in ("enabled", "failure"), mode == "failure"
            jobs = Element("Jobs")
            settings = SubElement(jobs, "DownloadSettings")
            SubElement(settings, "ThreadCount").text = "1"
            SubElement(settings, "RetryCount").text = "0"
            if mode != "default":
                SubElement(settings, "PrefetchLinks").text = "true"
            for name, url in (("first", base + "/first"), ("second", "{url}")):
                job = SubElement(jobs, "ApplicationJob")
                SubElement(job, "Name").text = name
                SubElement(job, "FixedDownloadUrl").text = url
                SubElement(job, "TargetPath").text = str(root / (name + ".bin"))
            if mode == "exclusive":
                SubElement(job, "ExclusiveDownload").text = "true"
            field = SubElement(SubElement(job, "Variables"), "item")
            SubElement(SubElement(field, "key"), "string").text = "url"
            var = SubElement(SubElement(field, "value"), "UrlVariable")
            SubElement(var, "VariableType").text = "RegularExpression"
            SubElement(var, "Url").text = base + "/link"
            SubElement(var, "Regex").text = "(http://.+)"
            xml = root / "jobs.xml"
            ElementTree(jobs).write(xml)
            result = run(["dotnet", str(dll), "update-profile", str(xml)], capture_output=True, text=True, timeout=20)
            expected = (["link"] if expect_early else []) + ["last chunk"]
            if not expect_early or fail_once:
                expected.append("link")
            assert result.returncode == 0 and events == expected + ["package"], (mode, events, result)
            assert (root / "second.bin").read_bytes() == b"pass"
    finally:
        server.shutdown()
