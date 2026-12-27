"""Tests ClipVault's sync: three pretend PCs in one program, with the built ClipVault.exe, the real server and a real MySQL.

    python test/sync/run.py [--shots folder]

Needs the My Apps project (github.com/arafeh94/myapps) with its cloud/ packages installed, Node and mysqld. Everything happens in
a temporary folder; windows open far off the screen. The ClipVault you use is not touched. Run build.ps1 first.
"""
import argparse, json, os, shutil, subprocess, sys, tempfile, urllib.request
from pathlib import Path
o = argparse.ArgumentParser(); o.add_argument("--shots", type=Path); o = o.parse_args()
HERE = Path(__file__).resolve().parent; REPO = HERE.parents[1]; MYAPPS = Path(os.environ.get("MYAPPS") or Path.home() / "AndroidStudioProjects/MyApps")
FW = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319"
work = Path(tempfile.mkdtemp(prefix="clipvault-sync-")); server = None; code = 1
try:
    shutil.copy(REPO / "bin/ClipVault.exe", work)
    refs = [f"-r:{FW}/WPF/{x}.dll" for x in ("PresentationCore", "PresentationFramework", "WindowsBase")] + [f"-r:{FW}/System.Xaml.dll", f"-r:{work}/ClipVault.exe", "-r:System.Web.Extensions.dll", "-r:System.Drawing.dll"]
    subprocess.run([FW / "csc.exe", "-nologo", "-codepage:65001", "-langversion:5", f"-out:{work}/test.exe", *refs, HERE / "Test.cs"], check=True)
    server = subprocess.Popen(["node", MYAPPS / "cloud/test/sdk-windows/serve.js"], stdout=subprocess.PIPE, text=True)
    at = json.loads(server.stdout.readline() or sys.exit("The server did not start"))
    if o.shots: o.shots.mkdir(parents=True, exist_ok=True)
    code = subprocess.run([work / "test.exe", work, at["server"], at["control"], *([o.shots.resolve()] if o.shots else [])], timeout=300).returncode
    log = work / "log.txt"
    if log.exists() and code: print(log.read_text(encoding="utf-8")[-3000:])
finally:
    if server:
        try: urllib.request.urlopen(at["control"] + "/quit", timeout=5).read(); server.wait(30)
        except Exception: server.kill()
    shutil.rmtree(work, ignore_errors=True)
sys.exit(code)
