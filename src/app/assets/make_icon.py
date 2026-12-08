# -*- coding: utf-8 -*-
"""生成SpanScreen 应用图标（蓝底 + 白色显示器）。"""
import os
from PIL import Image, ImageDraw

BASE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(BASE, "spanscreen.ico")
S = 256

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
# 对角蓝色渐变
grad = Image.new("RGB", (S, S))
p = grad.load()
for y in range(S):
    for x in range(S):
        t = (x + y) / (2.0 * (S - 1))
        r = int(0x4C + (0x2F - 0x4C) * t)
        g = int(0x86 + (0x65 - 0x86) * t)
        b = int(0xEA + (0xCC - 0xEA) * t)
        p[x, y] = (r, g, b)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle((0, 0, S - 1, S - 1), radius=58, fill=255)
img.paste(grad, (0, 0), mask)

d = ImageDraw.Draw(img)
W = 13
# 显示器
d.rounded_rectangle((52, 56, 204, 166), radius=14, outline=(255, 255, 255, 255), width=W)
# 底座
d.line((116, 166, 116, 196), fill=(255, 255, 255, 255), width=W)
d.line((140, 166, 140, 196), fill=(255, 255, 255, 255), width=W)
d.line((88, 196, 168, 196), fill=(255, 255, 255, 255), width=W)
# 屏幕里的简要内容线
d.rounded_rectangle((82, 86, 174, 96), radius=5, fill=(255, 255, 255, 210))
d.rounded_rectangle((82, 112, 150, 120), radius=4, fill=(255, 255, 255, 170))

img.save(OUT, format="ICO", sizes=[(16, 16), (24, 24), (32, 32), (48, 48),
                                   (64, 64), (128, 128), (256, 256)])
print("SAVED", OUT)
