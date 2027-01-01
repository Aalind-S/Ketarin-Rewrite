"""Disabled setup steps must not trigger update-first transfers or block unrelated installs."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from subprocess import run
from tempfile import TemporaryDirectory
from threading import Thread
from uuid import uuid4
import xml.etree.ElementTree as ET

dll = Path(__file__).resolve().parents[1] / "Ketarin.Cli/bin/Release/net10.0/Ketarin.Cli.dll"


class Origin(BaseHTTPRequestHandler):
    def do_GET(self):
        self.server.requests.append(self.path)
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b"fixture")


with TemporaryDirectory() as temp, ThreadingHTTPServer(("127.0.0.1", 0), Origin) as server:
    folder = Path(temp)
    xml = folder / "list.xml"
    server.requests = []
    Thread(target=server.serve_forever, daemon=True).start()
    root = ET.Element("Jobs")
    members = ET.SubElement(ET.SubElement(root, "InstallLists"), "List", Name="Selected")
    for name in ("inactive", "active"):
        job = ET.SubElement(root, "ApplicationJob", Guid=str(uuid4()))
        ET.SubElement(members, "Job").text = job.get("Guid")
        ET.SubElement(job, "Name").text = name
        ET.SubElement(job, "FixedDownloadUrl").text = f"http://127.0.0.1:{server.server_port}/{name}"
        ET.SubElement(job, "TargetPath").text = str(folder / (name + ".bin"))
        step = ET.SubElement(ET.SubElement(job, "SetupInstructions"), "SetupInstruction",
                             {"{http://www.w3.org/2001/XMLSchema-instance}type": "CopyFileInstruction"})
        ET.SubElement(step, "Enabled").text = "false" if name == "inactive" else "true"
        ET.SubElement(step, "Target").text = name + ".installed"
    ET.ElementTree(root).write(xml)
    try:
        command = ["dotnet", dll, "setup-list", xml, "Selected"]
        result = run([*command, "--execute", "--update-first"], capture_output=True, timeout=25)
        assert "/inactive" not in server.requests, (server.requests, result)
        assert result.returncode == 0 and not (folder / "inactive.bin").exists(), result
        installed = folder / "active.installed"
        assert installed.read_bytes() == b"fixture"
        installed.unlink()
        for options in ([], ["--execute"]):
            result = run([*command, *options], capture_output=True, timeout=20)
            assert result.returncode == 0, result
        assert installed.read_bytes() == b"fixture" and not (folder / "inactive.installed").exists()
        # A skipped prerequisite must not count as a successful installation.
        installed.unlink()
        saved = ET.parse(xml)
        inactive, active = saved.findall("ApplicationJob")
        ET.SubElement(ET.SubElement(active, "InstallDependencies"), "Job").text = inactive.get("Guid")
        saved.write(xml)
        result = run([*command, "--execute"], capture_output=True, timeout=20)
        assert result.returncode == 1 and b"dependency" in result.stderr and not installed.exists(), result
    finally:
        server.shutdown()
