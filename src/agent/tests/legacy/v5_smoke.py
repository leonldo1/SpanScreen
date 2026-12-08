"""Legacy V5 standalone-agent UI smoke test (historical, not used by merged build).

Targets the pre-merge agent WinForms window. Requires a V5 agent build under
src/agent/dist and an elevated PowerShell. The merged SpanScreen build is covered
by src/app/tests.
"""

import ctypes
import socket
import ssl
import sys
import time
import winreg
from ctypes import wintypes
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "oracle"))
sys.path.insert(0, str(HERE))
import netinfo
import regstore
import vnccrypto
import win32ui as w

if not ctypes.windll.shell32.IsUserAnAdmin():
    print("ABORT: 请用管理员身份运行（服务安装/启停需要管理员）")
    sys.exit(2)

TITLE = "新LAN-VNC 局域网远程协助（被控端）"
DIST = HERE.parents[1] / "dist"
PORT = 16000
results = []

advapi32 = ctypes.windll.advapi32
advapi32.OpenSCManagerW.restype = wintypes.HANDLE
advapi32.OpenSCManagerW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.DWORD]
advapi32.OpenServiceW.restype = wintypes.HANDLE
advapi32.OpenServiceW.argtypes = [wintypes.HANDLE, wintypes.LPCWSTR, wintypes.DWORD]
advapi32.CloseServiceHandle.argtypes = [wintypes.HANDLE]


class SERVICE_STATUS(ctypes.Structure):
    _fields_ = [
        ("dwServiceType", wintypes.DWORD),
        ("dwCurrentState", wintypes.DWORD),
        ("dwControlsAccepted", wintypes.DWORD),
        ("dwWin32ExitCode", wintypes.DWORD),
        ("dwServiceSpecificExitCode", wintypes.DWORD),
        ("dwCheckPoint", wintypes.DWORD),
        ("dwWaitHint", wintypes.DWORD),
    ]


def _default_exe():
    for name in ("新LAN-VNC被控端.exe", "新LAN-VNC.exe"):
        if (DIST / name).exists():
            return DIST / name
    return DIST / "新LAN-VNC被控端.exe"


EXE = Path(sys.argv[1]) if len(sys.argv) > 1 else _default_exe()


def check(name, ok, extra=""):
    results.append(ok)
    print(("PASS " if ok else "FAIL ") + name + (" " + extra if extra else ""))


def svc_state(name):
    if name not in ("NewLanVncTunnel", "NewLanVncEngine", "tvnserver"):
        raise ValueError("unexpected service name")
    scm = advapi32.OpenSCManagerW(None, None, 0x0001)
    if not scm:
        return "Missing"
    svc = advapi32.OpenServiceW(scm, name, 0x0004)
    if not svc:
        advapi32.CloseServiceHandle(scm)
        return "Missing"
    st = SERVICE_STATUS()
    advapi32.QueryServiceStatus(svc, ctypes.byref(st))
    advapi32.CloseServiceHandle(svc)
    advapi32.CloseServiceHandle(scm)
    if st.dwCurrentState == 4:
        return "Running"
    if st.dwCurrentState == 1:
        return "Stopped"
    return "Other"


def svc_image_path(name):
    if name not in ("NewLanVncTunnel", "NewLanVncEngine", "tvnserver"):
        raise ValueError("unexpected service name")
    try:
        key = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                             "SYSTEM\\CurrentControlSet\\Services\\" + name)
        try:
            value, _ = winreg.QueryValueEx(key, "ImagePath")
        finally:
            winreg.CloseKey(key)
        return (value or "").replace("/", "\\").lower()
    except OSError:
        return ""


def recv_exact(sock, n):
    buf = b""
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("closed")
        buf += chunk
    return buf


def open_authenticated(port, password):
    raw = socket.create_connection(("127.0.0.1", port), 8)
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    sock = ctx.wrap_socket(raw, server_hostname="newlanvnc.local")
    sock.settimeout(8)
    version = recv_exact(sock, 12)
    if not version.startswith(b"RFB "):
        raise RuntimeError("non-RFB: %r" % version)
    sock.sendall(b"RFB 003.008\n")
    count = recv_exact(sock, 1)[0]
    types = list(recv_exact(sock, count))
    if 2 not in types:
        raise RuntimeError("no VNC auth: %r" % types)
    sock.sendall(b"\x02")
    challenge = recv_exact(sock, 16)
    sock.sendall(vnccrypto.rfb_response(password, challenge))
    result = int.from_bytes(recv_exact(sock, 4), "big")
    if result != 0:
        raise RuntimeError("auth failed")
    return sock


def main():
    if w.find(TITLE) or netinfo.port_owner_pid(PORT) is not None:
        print("ABORT: instance or port already in use")
        sys.exit(2)

    proc = __import__("subprocess").Popen([str(EXE)])
    ok = w.wait(lambda: w.find(TITLE) is not None, 30)
    check("window opened", ok)
    if not ok:
        return
    mh = w.find(TITLE)
    check("default idle (port closed)", netinfo.port_owner_pid(PORT) is None)

    w.click(w.button(mh, "启动协助"))
    ok = w.wait(lambda: svc_state("NewLanVncTunnel") == "Running"
                and netinfo.port_owner_pid(PORT) is not None, 60)
    check("start assistance", ok)
    check("engine service running", svc_state("NewLanVncEngine") == "Running")
    check("engine image path",
          "\\newlanvnc\\engine\\tvnserver.exe" in svc_image_path("NewLanVncEngine"))
    check("engine registry port",
          regstore.read_engine_port() == PORT + 10,
          "RfbPort=%s" % regstore.read_engine_port())

    pw = regstore.read_service_password() or regstore.read_password() or regstore.DEFAULT_PASSWORD
    sock = None
    try:
        sock = open_authenticated(PORT, pw)
        check("tls rfb auth", True)
    except Exception as e:
        check("tls rfb auth", False, str(e))
    if sock is not None:
        try:
            sock.close()
        except OSError:
            pass

    w.click(w.button(mh, "停止协助"))
    ok = w.wait(lambda: svc_state("NewLanVncTunnel") == "Stopped"
                and svc_state("NewLanVncEngine") == "Stopped"
                and netinfo.port_owner_pid(PORT) is None, 30)
    check("stop assistance", ok)

    ctypes.windll.user32.SendMessageW(mh, w.WM_CLOSE, 0, 0)
    proc.wait(timeout=20)
    check("closed cleanly", netinfo.port_owner_pid(PORT) is None)
    print("%d/%d passed" % (sum(results), len(results)))
    sys.exit(0 if all(results) else 1)


if __name__ == "__main__":
    main()
