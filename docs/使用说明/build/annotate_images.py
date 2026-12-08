# -*- coding: utf-8 -*-
"""把 --docshot 产出的界面截图裁剪、加红框/编号/箭头，输出到 docs/使用说明/images。"""
import json
import math
import os
from PIL import Image, ImageDraw, ImageFont

BASE = os.path.dirname(os.path.abspath(__file__))
CAP = os.path.join(BASE, "captures")
OUT = os.path.abspath(os.path.join(BASE, "..", "images"))
os.makedirs(OUT, exist_ok=True)

RED = (229, 72, 77)
BG = (233, 237, 243)
WHITE = (255, 255, 255)
FONT_BD = "C:/Windows/Fonts/msyhbd.ttc"

ANN = 1.5          # 工作台/聊天截图的放大倍数（与 --docshot 一致）


def font(size):
    return ImageFont.truetype(FONT_BD, size)


def load(name):
    return Image.open(os.path.join(CAP, name)).convert("RGB")


def rects(name, scale=1.0):
    with open(os.path.join(CAP, name), "r", encoding="utf-8-sig") as f:
        data = json.load(f)
    return {k: [v[0] * scale, v[1] * scale, v[2] * scale, v[3] * scale]
            for k, v in data.items()}


def union(*rs):
    x0 = min(r[0] for r in rs)
    y0 = min(r[1] for r in rs)
    x1 = max(r[0] + r[2] for r in rs)
    y1 = max(r[1] + r[3] for r in rs)
    return [x0, y0, x1 - x0, y1 - y0]


def crop(img, rect, margin=18):
    x, y, w, h = rect
    box = (max(0, int(x - margin)), max(0, int(y - margin)),
           min(img.width, int(x + w + margin)), min(img.height, int(y + h + margin)))
    return img.crop(box).copy()


def pad(img, margin=20, bg=BG):
    canvas = Image.new("RGB", (img.width + margin * 2, img.height + margin * 2), bg)
    canvas.paste(img, (margin, margin))
    return canvas


def badge(draw, cx, cy, num, r=13):
    draw.ellipse((cx - r - 2, cy - r - 2, cx + r + 2, cy + r + 2), fill=WHITE)
    draw.ellipse((cx - r, cy - r, cx + r, cy + r), fill=RED)
    text = str(num)
    f = font(15)
    tw = draw.textbbox((0, 0), text, font=f)[2]
    th = draw.textbbox((0, 0), text, font=f)[3]
    draw.text((cx - tw / 2, cy - th / 2 - 2), text, font=f, fill=WHITE)


def box(draw, rect, radius=10, width=4):
    x, y, w, h = rect
    draw.rounded_rectangle((x, y, x + w, y + h), radius=radius,
                           outline=RED, width=width)


def arrow(draw, x0, y0, x1, y1, width=3):
    draw.line((x0, y0, x1, y1), fill=WHITE, width=width + 4)
    draw.line((x0, y0, x1, y1), fill=RED, width=width)
    ang = math.atan2(y1 - y0, x1 - x0)
    for da in (2.55, -2.55):
        draw.line((x1, y1, x1 + 10 * math.cos(ang + da), y1 + 10 * math.sin(ang + da)),
                  fill=RED, width=width)


def boxes_only(img, rects_list, margin=20):
    """只画红框，编号放到图注里（适合卡片/表单这种密集界面）。"""
    canvas = pad(img, margin)
    d = ImageDraw.Draw(canvas)
    for r in rects_list:
        box(d, [r[0] + margin, r[1] + margin, r[2], r[3]])
    return canvas


def with_numbers(img, items, margin=18, badge_x=None):
    """items: [{rect:[x,y,w,h], n:int}]，编号放在左侧留白并用箭头指向红框。"""
    canvas = pad(img, margin)
    d = ImageDraw.Draw(canvas)
    for it in items:
        r = it["rect"]
        rect = [r[0] + margin, r[1] + margin, r[2], r[3]]
        box(d, rect)
        if badge_x is not None:
            bx = badge_x + margin
            by = rect[1] + rect[3] / 2
            badge(d, bx, by, it["n"])
            arrow(d, bx + 13, by, rect[0] - 3, by)
    return canvas


def save(img, name):
    path = os.path.join(OUT, name)
    img.save(path, "PNG", optimize=True)
    print("saved", path, img.size)


# ---------------- 图 1：工作台总览 ----------------
img = load("workbench-running.png")
r = rects("workbench-running-rects.json", ANN)
save(boxes_only(img, [r["cardLeft"], r["cardRight"], r["hostGrid"], r["settings"]], 14),
     "fig01-workbench-overview.png")

# ---------------- 图 2：左侧协助卡 ----------------
lc = r["cardLeft"]
limg = crop(img, lc, 22)
lr = {k: [v[0] - (lc[0] - 22), v[1] - (lc[1] - 22), v[2], v[3]] for k, v in r.items()}
addr = union(lr["addr"], lr["port"])
pwd = union(lr["pw"], lr["rand"])
save(boxes_only(limg, [lr["main"], addr, pwd, lr["copyAll"]], 26), "fig02-assist-card.png")

# ---------------- 图 3：地址/密码/一键复制放大 ----------------
share = union(r["addr"], r["port"], r["pw"], r["rand"], r["copyAll"])
share = [share[0] - 10, share[1] - 18, share[2] + 8, share[3] + 36]
simg = crop(img, share, 12)
sr = {k: [v[0] - (share[0] - 12), v[1] - (share[1] - 12), v[2], v[3]] for k, v in r.items()}
saddr = union(sr["addr"], sr["port"])
spwd = union(sr["pw"], sr["rand"])
save(boxes_only(simg, [saddr, spwd, sr["copyAll"]], 22), "fig03-share-zoom.png")

# ---------------- 图 4：右侧连接卡 ----------------
rc = r["cardRight"]
rimg = crop(img, rc, 22)
rr = {k: [v[0] - (rc[0] - 22), v[1] - (rc[1] - 22), v[2], v[3]] for k, v in r.items()}
save(boxes_only(rimg, [rr["connectAddr"], rr["connectPw"], rr["connectBtn"], rr["paste"]], 26),
     "fig04-connect-card.png")

# ---------------- 图 5：常用设备 ----------------
dev = [r["hostGrid"][0] - 8, r["hostGrid"][1] - 30, r["hostGrid"][2] + 16, r["hostGrid"][3] + 40]
dimg = crop(img, dev, 8)
dr = {k: [v[0] - (dev[0] - 8), v[1] - (dev[1] - 8), v[2], v[3]] for k, v in r.items()}
c1 = [dr["hostGrid"][0] + 14, dr["hostGrid"][1] + 22, 200 * ANN, 174 * ANN]
c2 = [c1[0] + 212 * ANN, c1[1], 200 * ANN, 174 * ANN]
save(boxes_only(dimg, [c1, c2], 22), "fig05-devices.png")

# ---------------- 图 6：远程控制窗工具栏 ----------------
vimg = load("viewer-toolbar.png")
vr = rects("viewer-toolbar-rects.json")
bar_rect = union(vr["fit"], vr["one"], vr["zoom"], vr["kbd"], vr["clip"], vr["sas"],
                 vr["chat"], vr["quick1"], vr["quick2"], vr["mode"], vr["full"],
                 vr["more"], vr["disconnect"])
bar_rect = [bar_rect[0] - 10, bar_rect[1] - 6, bar_rect[2] + 20, bar_rect[3] + 12]
bar = crop(vimg, bar_rect, 4)
canvas = Image.new("RGB", (bar.width + 40, bar.height + 76), BG)
canvas.paste(bar, (20, 60))
d = ImageDraw.Draw(canvas)
groups = [("fit", "one"), ("zoom",), ("kbd",), ("clip",), ("sas",), ("chat",),
          ("quick1", "quick2"), ("mode",), ("full", "more"), ("disconnect",)]
for i, g in enumerate(groups, 1):
    rs = []
    for k in g:
        v = vr[k]
        rs.append([v[0] - (bar_rect[0] - 4) + 20, v[1] - (bar_rect[1] - 4) + 60, v[2], v[3]])
    u = union(*rs)
    box(d, u)
    bx = u[0] + u[2] / 2
    badge(d, bx, 26, i)
    arrow(d, bx, 40, u[0] + u[2] / 2, u[1] - 3)
save(canvas, "fig06-toolbar.png")

# ---------------- 图 7：更多菜单 ----------------
mimg = load("viewer-more.png")
mr = rects("viewer-more-rects.json")
menu = mr["menu"]
cb = [menu[0] - 78, 0, menu[2] + 96, menu[1] + menu[3] + 20]
m = crop(mimg, cb, 0)
mm = [menu[0] - cb[0], menu[1], menu[2], menu[3]]
rows = [
    [mm[0] + 4, mm[1] + 6, mm[2] - 8, 30],     # 刷新画面
    [mm[0] + 4, mm[1] + 42, mm[2] - 8, 60],    # 画质 + 两个档位
    [mm[0] + 4, mm[1] + 116, mm[2] - 8, 26],   # 连接信息与统计
    [mm[0] + 4, mm[1] + 146, mm[2] - 8, 26],   # 快捷键
]
items = [{"rect": rows[0], "n": 1}, {"rect": rows[1], "n": 2}]
save(with_numbers(m, items, margin=14, badge_x=6), "fig07-more-menu.png")

# ---------------- 图 8：模式菜单 ----------------
modeimg = load("viewer-mode.png")
mr2 = rects("viewer-mode-rects.json")
menu2 = mr2["menu"]
cb2 = [menu2[0] - 78, 0, menu2[2] + 96, menu2[1] + menu2[3] + 20]
m2 = crop(modeimg, cb2, 0)
mm2 = [menu2[0] - cb2[0], menu2[1], menu2[2], menu2[3]]
rows2 = [
    [mm2[0] + 4, mm2[1] + 22, mm2[2] - 8, 27],  # 普通远程
    [mm2[0] + 4, mm2[1] + 50, mm2[2] - 8, 27],  # 副屏只读
    [mm2[0] + 4, mm2[1] + 78, mm2[2] - 8, 28],  # 作为扩展屏
]
items2 = [{"rect": rr, "n": i} for i, rr in enumerate(rows2, 1)]
save(with_numbers(m2, items2, margin=14, badge_x=6), "fig08-mode-menu.png")

# ---------------- 图 9：聊天窗 ----------------
chat = load("chat.png")
chat_boxes = [
    [24, 770, 1020, 62],   # 输入框
    [1035, 770, 100, 62],  # 发送
    [24, 846, 130, 34],    # 发送文件
    [163, 846, 155, 34],   # 打开接收文件夹
]
save(boxes_only(chat, chat_boxes, 18), "fig09-chat.png")

print("DONE")
