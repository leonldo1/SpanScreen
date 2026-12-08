"""独立的端口占用查询（GetExtendedTcpTable），不依赖 psutil。"""

import ctypes
from ctypes import wintypes

AF_INET = 2
TCP_TABLE_OWNER_PID_LISTENER = 3
ERROR_INSUFFICIENT_BUFFER = 122


class MIB_TCPROW_OWNER_PID(ctypes.Structure):
    _fields_ = [
        ("dwState", wintypes.DWORD),
        ("dwLocalAddr", wintypes.DWORD),
        ("dwLocalPort", wintypes.DWORD),
        ("dwRemoteAddr", wintypes.DWORD),
        ("dwRemotePort", wintypes.DWORD),
        ("dwOwningPid", wintypes.DWORD),
    ]


_GetExtendedTcpTable = ctypes.windll.iphlpapi.GetExtendedTcpTable
_GetExtendedTcpTable.argtypes = [
    ctypes.c_void_p,
    ctypes.POINTER(wintypes.DWORD),
    wintypes.BOOL,
    wintypes.ULONG,
    ctypes.c_int,
    wintypes.ULONG,
]
_GetExtendedTcpTable.restype = wintypes.DWORD


def _table():
    size = wintypes.DWORD(0)
    ret = _GetExtendedTcpTable(None, ctypes.byref(size), False, AF_INET,
                               TCP_TABLE_OWNER_PID_LISTENER, 0)
    if ret != ERROR_INSUFFICIENT_BUFFER:
        return None
    buf = ctypes.create_string_buffer(size.value)
    ret = _GetExtendedTcpTable(buf, ctypes.byref(size), False, AF_INET,
                               TCP_TABLE_OWNER_PID_LISTENER, 0)
    if ret != 0:
        return None
    count = ctypes.cast(buf, ctypes.POINTER(wintypes.DWORD))[0]
    rows = ctypes.cast(ctypes.byref(buf, 4), ctypes.POINTER(MIB_TCPROW_OWNER_PID))
    return count, rows


def port_owner_pid(port):
    t = _table()
    if not t:
        return None
    count, rows = t
    for i in range(count):
        row = rows[i]
        local = ((row.dwLocalPort & 0xFF) << 8) | ((row.dwLocalPort >> 8) & 0xFF)
        if row.dwState == 2 and local == port:
            return int(row.dwOwningPid)
    return None


def is_listening(port):
    return port_owner_pid(port) is not None
