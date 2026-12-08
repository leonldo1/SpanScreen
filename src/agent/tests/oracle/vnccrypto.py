"""独立实现的 VNC 加密原语（DES），用于和控制端 C# 实现交叉验证。"""

from Crypto.Cipher import DES

FIXED_KEY = bytes([0x17, 0x52, 0x6B, 0x06, 0x23, 0x4E, 0x58, 0x07])


def bitrev(b):
    r = 0
    for _ in range(8):
        r = (r << 1) | (b & 1)
        b >>= 1
    return r


def bitrev_all(data):
    return bytes(bitrev(b) for b in data)


ENGINE_KEY = bitrev_all(FIXED_KEY)


def _des_ecb(key, data, encrypt):
    c = DES.new(key, DES.MODE_ECB)
    return c.encrypt(data) if encrypt else c.decrypt(data)


def _pw8(pw):
    return pw.encode("ascii", errors="ignore")[:8].ljust(8, b"\0")


def obfuscate(pw):
    """与服务端 VncCrypto.Obfuscate 相同：DES-ECB(固定密钥, 密码)。"""
    return _des_ecb(ENGINE_KEY, _pw8(pw), True)


def deobfuscate(blob):
    p = _des_ecb(ENGINE_KEY, bytes(blob)[:8], False)
    return p.rstrip(b"\0").decode("ascii", errors="replace")


def rfb_response(pw, challenge):
    """VNC 认证响应：DES-ECB(按位反转的密码, 16 字节挑战)。"""
    if len(challenge) != 16:
        raise ValueError("challenge must be 16 bytes")
    return _des_ecb(bitrev_all(_pw8(pw)), challenge, True)
