"""Tests ClipVault's sync: three pretend PCs in one program, with the built ClipVault.exe, the real server and a real MySQL.

    python test/sync/run.py [--shots folder]

Needs the My Apps project (github.com/arafeh94/myapps) with its cloud/ packages installed, Node and mysqld. Everything happens in
a temporary folder; windows open far off the screen. The ClipVault you use is not touched. Run build.ps1 first.
"""
import argparse, ctypes, json, os, shutil, subprocess, sys, tempfile, urllib.request
from pathlib import Path
o = argparse.ArgumentParser(); o.add_argument("--shots", type=Path); o = o.parse_args()
HERE = Path(__file__).resolve().parent; REPO = HERE.parents[1]; MYAPPS = Path(os.environ.get("MYAPPS") or Path.home() / "AndroidStudioProjects/MyApps")
FW = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319"
work = Path(tempfile.mkdtemp(prefix="clipvault-sync-")); server = None; code = 1

def with_own_clipboard(args, seconds):
    """Runs a program on a window station of its own. That has another clipboard, so the one of whoever uses this PC is not touched."""
    from ctypes import wintypes as w
    u, k = ctypes.WinDLL("user32", use_last_error=True), ctypes.WinDLL("kernel32", use_last_error=True)
    class Startup(ctypes.Structure): _fields_ = [("cb", w.DWORD), ("r", w.LPWSTR), ("desktop", w.LPWSTR), ("title", w.LPWSTR), *[(f"n{i}", w.DWORD) for i in range(8)], ("show", w.WORD), ("cb2", w.WORD), ("r2", w.LPVOID), ("i", w.HANDLE), ("o", w.HANDLE), ("e", w.HANDLE)]
    class Process(ctypes.Structure): _fields_ = [("process", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]
    for f in (u.CreateWindowStationW, u.GetProcessWindowStation, u.CreateDesktopW): f.restype = w.HANDLE
    u.CreateWindowStationW.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, w.LPVOID]; u.SetProcessWindowStation.argtypes = [w.HANDLE]; u.CreateDesktopW.argtypes = [w.LPCWSTR, w.LPVOID, w.LPVOID, w.DWORD, w.DWORD, w.LPVOID]
    u.GetUserObjectInformationW.argtypes = [w.HANDLE, ctypes.c_int, w.LPVOID, w.DWORD, w.LPVOID]
    def ok(x): return x or (_ for _ in ()).throw(ctypes.WinError(ctypes.get_last_error()))
    here = u.GetProcessWindowStation(); station = ok(u.CreateWindowStationW(None, 0, 0x37F, None)); name = ctypes.create_unicode_buffer(200); ok(u.GetUserObjectInformationW(station, 2, name, 400, None))
    ok(u.SetProcessWindowStation(station))
    try: ok(u.CreateDesktopW("clipvault-test", None, None, 0, 0x1FF, None))
    finally: u.SetProcessWindowStation(here)
    s = Startup(desktop=name.value + "\\clipvault-test"); s.cb = ctypes.sizeof(s); p = Process(); ok(k.CreateProcessW(None, ctypes.create_unicode_buffer(subprocess.list2cmdline(map(str, args))), None, None, False, 0x08000000, None, None, ctypes.byref(s), ctypes.byref(p)))
    if k.WaitForSingleObject(w.HANDLE(p.process), seconds * 1000): k.TerminateProcess(w.HANDLE(p.process), 1)
    done = w.DWORD(); k.GetExitCodeProcess(w.HANDLE(p.process), ctypes.byref(done)); return done.value

try:
    shutil.copy(REPO / "bin/ClipVault.exe", work)
    refs = [f"-r:{FW}/WPF/{x}.dll" for x in ("PresentationCore", "PresentationFramework", "WindowsBase")] + [f"-r:{FW}/System.Xaml.dll", f"-r:{work}/ClipVault.exe", "-r:System.Web.Extensions.dll", "-r:System.Drawing.dll"]
    subprocess.run([FW / "csc.exe", "-nologo", "-codepage:65001", "-langversion:5", f"-out:{work}/test.exe", *refs, HERE / "Test.cs"], check=True)
    code = with_own_clipboard([work / "test.exe", work, "clipboard", work / "clipboard.txt"], 60); print((work / "clipboard.txt").read_text(encoding="utf-8") if (work / "clipboard.txt").exists() else "The clipboard test did not start", flush=True)
    if code: sys.exit(code)
    code = 1; server = subprocess.Popen(["node", MYAPPS / "cloud/test/sdk-windows/serve.js"], stdout=subprocess.PIPE, text=True)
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
