from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from collections import Counter
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread
import hashlib, json, subprocess, xml.etree.ElementTree as ET
DLL=Path(__file__).resolve().parents[1]/'Ketarin.Cli/bin/Release/net10.0/Ketarin.Cli.dll'
hits=Counter()
class Origin(BaseHTTPRequestHandler):
    def send(self, body):
        hits[self.path]+=1
        if self.path == "/rotate":
            self.send_response(302)
            self.send_header("Location", f"http://127.0.0.1:{Origin.destination}/image")
            self.end_headers()
            return
        if self.path == "/image":
            if getattr(self.server, "down", False):
                self.send_response(503)
                self.end_headers()
                return
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            if self.server.tag:
                self.send_header("ETag", self.server.tag)
            self.send_header("Last-Modified", "Mon, 28 Dec 2026 16:56:37 GMT")
            self.send_header("Content-Length", "7")
            self.end_headers()
            if body: self.wfile.write(self.server.payload)
            return
        if self.path in ('/failed.pad', '/working.pad'):
            target = "absent" if self.path == "/failed.pad" else "valid"
            pad = ("<XML_DIZ_INFO><Program_Version>99.9</Program_Version>"
                   f"<Primary_Download_URL>http://127.0.0.1:{self.server.server_port}/{target}</Primary_Download_URL>"
                   "</XML_DIZ_INFO>").encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/xml")
            self.send_header("Content-Length", str(len(pad)))
            self.end_headers()
            if body: self.wfile.write(pad)
            return
        if self.path=='/denied': self.send_response(403); self.end_headers(); return
        if self.path=='/absent': self.send_response(404); self.end_headers(); return
        payload=b'bad' if self.path=='/corrupt' else b'package'
        self.send_response(200); self.send_header('Content-Length',str(len(payload))); self.send_header('Content-Type','application/octet-stream'); self.end_headers()
        if body: self.wfile.write(payload)
    def do_GET(self): self.send(True)
    def do_HEAD(self): self.send(False)
with ThreadingHTTPServer(('127.0.0.1',0),Origin) as server, TemporaryDirectory() as tmp:
    Thread(target=server.serve_forever,daemon=True).start(); base=f'http://127.0.0.1:{server.server_port}'
    folder=Path(tmp); db=folder/'jobs.xml'; output=folder/'saved.bin'
    root=ET.fromstring('<Jobs><DownloadSettings><RetryCount>0</RetryCount></DownloadSettings><ApplicationJob Guid="9a7089ef-b9cb-424f-8689-17440798b2cc"><Name>Mirror</Name><FixedDownloadUrl/><TargetPath/><HashType>Sha256</HashType><HashVariable>{hash}</HashVariable><Variables/></ApplicationJob></Jobs>')
    job=root.find('ApplicationJob'); job.find('TargetPath').text=str(output)
    def variable(name,value):
        item=ET.SubElement(job.find('Variables'),'item'); ET.SubElement(ET.SubElement(item,'key'),'string').text=name
        v=ET.SubElement(ET.SubElement(item,'value'),'UrlVariable'); ET.SubElement(v,'VariableType').text='Textual'; ET.SubElement(v,'TextualContent').text=value
    variable('hash',hashlib.sha256(b'package').hexdigest()); variable('primary',base+'/denied'); variable('mirror',base+'/valid')
    def run(command,*args,expected=0):
        p=subprocess.run(['dotnet',str(DLL),command,str(db),*args],capture_output=True,text=True,timeout=20)
        assert p.returncode==expected,p
        return p.stdout+p.stderr
    def configure(text):
        job.find('FixedDownloadUrl').text=text; ET.ElementTree(root).write(db)
    configure('{primary} / {mirror}'); log=run('update-profile'); assert 'Trying mirror' in log and output.read_bytes()==b'package',log
    output2=folder/'explicit.bin'; configure(base+'/corrupt / '+base+'/valid'); log=run('download','Mirror',str(output2)); assert 'Trying mirror' in log and output2.read_bytes()==b'package',log
    configure('{missing} / '+base+'/valid'); assert 'Trying mirror' in run('preview-target','Mirror')
    configure(base+'/valid / '+base+'/absent'); output3=folder/'lazy.bin'; before=hits['/absent']; run('download','Mirror',str(output3)); assert hits['/absent']==before
    configure(base+'/absent / '+base+'/denied'); run('download','Mirror',str(output3),expected=1); assert output3.read_bytes()==b'package'
    print('PASS: lazy mirror resolution, 403 fallback, checksum fallback, missing source, all-failed preservation')
    # A failed PAD package must not label the fallback binary with its version.
    fallback = folder / "fallback.bin"
    job.find("TargetPath").text = str(fallback)
    configure(base + "/failed.pad / " + base + "/valid")
    log = run("update-profile")
    assert "Trying mirror" in log and fallback.read_bytes() == b"package", log
    saved = ET.parse(db).find("ApplicationJob")
    assert saved.findtext("CachedPadFileVersion") != "99.9", ET.tostring(saved)
    assert saved.findtext("DownloadedVersion") != "99.9"
    assert saved.find("./DownloadedVersions/File").get("version") != "99.9"
    job.find("TargetPath").text = str(folder / "working.bin")
    configure(base + "/absent / " + base + "/working.pad")
    run("update-profile")
    assert ET.parse(db).findtext("./ApplicationJob/DownloadedVersion") == "99.9"
    print("PASS: only the successful mirror supplied the downloaded PAD version")
    with ThreadingHTTPServer(("127.0.0.1", 0), Origin) as alternate:
        Thread(target=alternate.serve_forever, daemon=True).start()
        server.tag, alternate.tag = '"one"', '"two"'
        server.payload = alternate.payload = b"package"
        job.remove(job.find("HashVariable"))
        job.remove(job.find("HashType"))
        for mode in ("rotate", "failover"):
            target = folder / (mode + ".bin")
            job.find("TargetPath").text = str(target)
            Origin.destination = server.server_port
            server.down = False
            alternate.tag, alternate.payload = '"two"', b"package"
            configure(base + "/rotate" if mode == "rotate" else
                      base + "/image / http://127.0.0.1:" + str(alternate.server_port) + "/image")
            run("update-profile")
            assert target.read_bytes() == b"package"
            if mode == "rotate":
                original = db.read_bytes()
                older = ET.parse(db)
                state = older.find("ApplicationJob/DownloadState")
                data = json.loads(state.text)
                del data["Mirrors"]
                state.text = json.dumps(data)
                older.write(db)
                Origin.destination = alternate.server_port
                for tag, expected in [('"one"', "Size and ETag"), (None, "Size and Last-Modified"),
                                      ('"different"', "ETags differ")]:
                    alternate.tag = tag
                    log = run("check", "Mirror")
                    assert expected in log, log
                alternate.tag = None
                for saved, reason in [("2026-12-27T16:56:37+00:00", "Last-Modified differs"),
                                      (None, "no comparable ETag or Last-Modified")]:
                    data["LastModified"] = saved
                    state.text = json.dumps(data)
                    older.write(db)
                    log = run("check", "Mirror")
                    assert "Update status unknown" in log and reason in log, log
                alternate.tag = '"two"'
                db.write_bytes(original)
            def switch(backup):
                Origin.destination = alternate.server_port if backup else server.server_port
                server.down = mode == "failover" and backup
            switch(True)
            log = run("check", "Mirror")
            assert "Update status unknown" in log and "no verified metadata" in log, log
            log = run("update-profile")
            assert "same SHA-256" in log and target.read_bytes() == b"package", log
            for backup in (False, True):
                switch(backup)
                log = run("check", "Mirror")
                assert "No change found" in log and "verified mirror" in log, log
                log = run("update-profile")
                assert "same SHA-256" not in log and target.read_bytes() == b"package", log
            alternate.tag, alternate.payload = '"three"', b"changed"
            log = run("check", "Mirror")
            assert "remote ETag changed" in log, log
            run("update-profile")
            assert target.read_bytes() == b"changed"
            switch(False)
            log = run("check", "Mirror")
            assert "Update status unknown" in log, log
        alternate.shutdown()
    print("PASS: alternating redirects, offline primary, verified mirror reuse and changed file invalidation")
    server.shutdown()
