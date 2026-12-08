"""Win32 消息驱动 WinForms 界面的测试 helper（legacy V5 standalone UI）。"""

import ctypes
import time
from ctypes import wintypes

u = ctypes.windll.user32
u.FindWindowW.restype = wintypes.HWND
u.FindWindowW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR]
BM_CLICK = 0xF5
WM_SETTEXT = 0xC
WM_GETTEXT = 0xD
WM_KEYDOWN = 0x100
WM_KEYUP = 0x101
WM_CLOSE = 0x10
VK_RETURN = 0xD
GWL_STYLE = -16
ES_READONLY = 0x800


def find(title, cls=None):
    return u.FindWindowW(cls, title) or None


def children(hwnd):
    out = []
    cb = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def f(h, _):
        n = u.GetWindowTextLengthW(h)
        b = ctypes.create_unicode_buffer(n + 1)
        u.GetWindowTextW(h, b, n + 1)
        cn = ctypes.create_unicode_buffer(128)
        u.GetClassNameW(h, cn, 128)
        out.append((h, cn.value, b.value))
        return True

    u.EnumChildWindows(hwnd, cb(f), 0)
    return out


def button(hwnd, text):
    for h, cn, t in children(hwnd):
        if "BUTTON" in cn.upper() and t == text:
            return h
    return None


def edits(hwnd):
    return [(h, t) for h, cn, t in children(hwnd) if "EDIT" in cn.upper()]


def port_edit(hwnd):
    for h, t in edits(hwnd):
        if not (u.GetWindowLongW(h, GWL_STYLE) & ES_READONLY) and len(t) <= 6:
            return h
    return None


def readonly_edit(hwnd):
    for h, t in edits(hwnd):
        if u.GetWindowLongW(h, GWL_STYLE) & ES_READONLY:
            return h
    return None


def click(h):
    # 异步：按钮 handler 可能开模态对话框，同步 SendMessage 会被模态循环挂住
    u.PostMessageW(h, BM_CLICK, 0, 0)


def set_text(h, s):
    u.SendMessageW(h, WM_SETTEXT, 0, ctypes.c_wchar_p(s))


def get_text(h):
    n = u.SendMessageW(h, 0xE, 0, 0)  # WM_GETTEXTLENGTH（跨进程 EDIT 的 GetWindowTextLengthW 恒 0）
    b = ctypes.create_unicode_buffer(n + 1)
    u.SendMessageW(h, WM_GETTEXT, n + 1, b)
    return b.value


def enter(h):
    u.SendMessageW(h, WM_KEYDOWN, VK_RETURN, 0)
    u.SendMessageW(h, WM_KEYUP, VK_RETURN, 0)


def wait(pred, timeout=20):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if pred():
            return True
        time.sleep(0.3)
    return False


def error_dialog():
    h = find("启动失败", "#32770")
    if not h:
        return None
    texts = [t for _, cn, t in children(h) if cn == "Static"]
    u.SendMessageW(h, WM_CLOSE, 0, 0)
    return " ".join(texts)
