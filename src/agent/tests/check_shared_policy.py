# -*- coding: utf-8 -*-
"""
比对两端 NeedsConfirm 策略。

被控端 ChatHub.cs 的 ChatFiles.NeedsConfirm 与控制端 ChatProtocol.cs 的
同名方法是一份策略的两份拷贝（两端目录要能独立分发，所以不共用源文件）。
本脚本只比对"扩展名清单"和"大小阈值"，任何一边改了没同步就会报错。

用法：python check_shared_policy.py
退出码：0 = 一致，1 = 漂移
"""
import io
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
SERVER = os.path.join(ROOT, "src", "agent", "ChatHub.cs")
VIEWER = os.path.join(ROOT, "src", "viewer", "Chat", "ChatProtocol.cs")


def extract(path):
    if not os.path.isfile(path):
        raise SystemExit("找不到文件：" + path)
    with io.open(path, encoding="utf-8") as f:
        src = f.read()
    idx = src.find("NeedsConfirm")
    if idx < 0:
        raise SystemExit("找不到 NeedsConfirm：" + path)
    start = src.find("{", idx)
    if start < 0:
        raise SystemExit("找不到方法体：" + path)
    depth = 0
    pos = start
    while pos < len(src):
        ch = src[pos]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                break
        pos += 1
    body = src[start:pos]
    exts = set(re.findall(r'case\s+"(\.\w+)"', body))
    m = re.search(r"size\s*>\s*(\d+)L?\s*\*\s*1024\s*\*\s*1024", body)
    limit = int(m.group(1)) if m else -1
    return exts, limit


def main():
    server_exts, server_limit = extract(SERVER)
    viewer_exts, viewer_limit = extract(VIEWER)
    ok = True
    if server_exts != viewer_exts:
        ok = False
        print("扩展名清单不一致：")
        print("  仅被控端有：" + ", ".join(sorted(server_exts - viewer_exts)))
        print("  仅控制端有：" + ", ".join(sorted(viewer_exts - server_exts)))
    if server_limit != viewer_limit:
        ok = False
        print("大小阈值不一致：被控端 %dMB / 控制端 %dMB" % (server_limit, viewer_limit))
    if ok:
        print("POLICY_OK（%d 项，%dMB）" % (len(server_exts), server_limit))
        return 0
    print("POLICY_MISMATCH")
    return 1


if __name__ == "__main__":
    sys.exit(main())
