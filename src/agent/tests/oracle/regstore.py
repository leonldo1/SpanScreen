"""读取引擎/服务配置（独立于 C# RegStore）。"""

import winreg

import vnccrypto

DEFAULT_PASSWORD = "12345678"
# 与 C# 侧 ServicePaths.DefaultPort / RegStore.DefaultPort 一致（原来是 V4 的 15900，已漂移）。
DEFAULT_PORT = 16000

# 新引擎（专用命名）优先，其次兼容旧 TightVNC 键。
ENGINE_KEYS = [
    (winreg.HKEY_LOCAL_MACHINE, r"Software\NewLanVNC\Engine"),
    (winreg.HKEY_LOCAL_MACHINE, r"Software\TightVNC\Server"),
    (winreg.HKEY_CURRENT_USER, r"Software\TightVNC\Server"),
]
SERVICE_KEY = r"Software\NewLanVNC"


def _read(root, path, name):
    try:
        with winreg.OpenKey(root, path) as k:
            value, _ = winreg.QueryValueEx(k, name)
            return value
    except OSError:
        return None


def read_password():
    for root, path in ENGINE_KEYS:
        blob = _read(root, path, "Password")
        if isinstance(blob, (bytes, bytearray)) and len(blob) == 8:
            try:
                return vnccrypto.deobfuscate(blob)
            except Exception:
                pass
    return None


def read_service_password():
    blob = _read(winreg.HKEY_LOCAL_MACHINE, SERVICE_KEY, "Password")
    if isinstance(blob, (bytes, bytearray)) and len(blob) == 8:
        try:
            return vnccrypto.deobfuscate(blob)
        except Exception:
            pass
    return None


def read_public_port():
    value = _read(winreg.HKEY_LOCAL_MACHINE, SERVICE_KEY, "Port")
    if isinstance(value, int):
        return value
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\TightVNC\Server") as k:
            for name in ("WrapperPort", "RfbPort"):
                try:
                    v, _ = winreg.QueryValueEx(k, name)
                    if isinstance(v, int):
                        return v
                except OSError:
                    continue
    except OSError:
        pass
    return DEFAULT_PORT


def read_engine_port():
    value = _read(winreg.HKEY_LOCAL_MACHINE, r"Software\NewLanVNC\Engine", "RfbPort")
    if isinstance(value, int):
        return value
    value = _read(winreg.HKEY_LOCAL_MACHINE, r"Software\TightVNC\Server", "RfbPort")
    return value if isinstance(value, int) else None
