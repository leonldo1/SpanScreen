"""独立的 TLS + RFB(VNC 认证) 客户端，用于验收。"""

import socket
import ssl

import vnccrypto


def _recv_exact(sock, n):
    buf = b""
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("连接已关闭")
        buf += chunk
    return buf


def auth_check_tls(host, port, password, timeout=8, server_name="newlanvnc.local"):
    sock = None
    try:
        raw = socket.create_connection((host, port), timeout)
        ctx = ssl.create_default_context()
        ctx.check_hostname = False
        ctx.verify_mode = ssl.CERT_NONE
        sock = ctx.wrap_socket(raw, server_hostname=server_name)
        sock.settimeout(timeout)

        version = _recv_exact(sock, 12)
        if not version.startswith(b"RFB "):
            return False, "非 RFB 协议: %r" % version
        sock.sendall(b"RFB 003.008\n")

        count = _recv_exact(sock, 1)[0]
        if count == 0:
            length = int.from_bytes(_recv_exact(sock, 4), "big")
            reason = _recv_exact(sock, length).decode("utf-8", errors="replace")
            return False, "服务端拒绝: " + reason
        types = list(_recv_exact(sock, count))
        if 2 not in types:
            return False, "无 VNC 密码认证: %r" % types

        sock.sendall(b"\x02")
        challenge = _recv_exact(sock, 16)
        sock.sendall(vnccrypto.rfb_response(password, challenge))
        result = int.from_bytes(_recv_exact(sock, 4), "big")
        return result == 0, ("TLS / VNC auth OK" if result == 0 else "认证失败 result=%d" % result)
    except OSError as e:
        return False, "连接异常: %s" % e
    finally:
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass
