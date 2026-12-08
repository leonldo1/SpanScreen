# -*- coding: utf-8 -*-
"""生成《SpanScreen 跨屏 使用指南 6.0.0》docx。"""
import os
from docx import Document
from docx.shared import Pt, Cm, RGBColor
from docx.enum.text import WD_ALIGN_PARAGRAPH, WD_LINE_SPACING
from docx.enum.table import WD_TABLE_ALIGNMENT, WD_ALIGN_VERTICAL
from docx.enum.section import WD_SECTION
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.enum.text import WD_BREAK

BASE = os.path.dirname(os.path.abspath(__file__))
IMAGES = os.path.abspath(os.path.join(BASE, "..", "images"))
OUT = os.path.abspath(os.path.join(BASE, "..", "SpanScreen_使用说明_v6.0.0.docx"))

BLUE = RGBColor(0x12, 0x84, 0xBA)
BLUE_DARK = RGBColor(0x1D, 0x20, 0x25)
GRAY = RGBColor(0x60, 0x68, 0x72)
LIGHT = RGBColor(0x8A, 0x92, 0x9C)
ACCENT = "1284BA"
HEAD_FILL = "EAF3FA"
CALL_FILL = "F1F7FC"

doc = Document()
cp = doc.core_properties
cp.author = "SpanScreen Authors"
cp.last_modified_by = "SpanScreen Authors"
cp.title = "SpanScreen 跨屏 使用指南"
cp.subject = "局域网远程协助与扩展屏幕"

# ---------------- 基础样式 ----------------
styles = doc.styles
normal = styles["Normal"]
normal.font.name = "Calibri"
normal.font.size = Pt(10.5)
normal.font.color.rgb = RGBColor(0x1D, 0x20, 0x25)
normal.paragraph_format.line_spacing = 1.3
normal.paragraph_format.space_after = Pt(4)
normal._element.rPr.rFonts.set(qn("w:eastAsia"), "Microsoft YaHei")

for name, size, color, before, after in [
    ("Heading 1", 16, BLUE_DARK, 10, 8),
    ("Heading 2", 12.5, BLUE, 10, 5),
    ("Heading 3", 11, BLUE_DARK, 8, 4),
]:
    st = styles[name]
    st.font.name = "Calibri"
    st.font.size = Pt(size)
    st.font.bold = True
    st.font.color.rgb = color
    st.paragraph_format.space_before = Pt(before)
    st.paragraph_format.space_after = Pt(after)
    st.paragraph_format.keep_with_next = True
    st._element.rPr.rFonts.set(qn("w:eastAsia"), "Microsoft YaHei")

sec = doc.sections[0]
sec.page_width = Cm(21)
sec.page_height = Cm(29.7)
sec.top_margin = Cm(2.2)
sec.bottom_margin = Cm(2.0)
sec.left_margin = Cm(2.2)
sec.right_margin = Cm(2.2)

CONTENT_W = 16.6  # cm


def p(text="", size=10.5, color=None, bold=False, align=None, space_after=4,
      space_before=0, line=1.3, keep=False):
    par = doc.add_paragraph()
    par.paragraph_format.space_after = Pt(space_after)
    par.paragraph_format.space_before = Pt(space_before)
    par.paragraph_format.line_spacing = line
    par.paragraph_format.keep_with_next = keep
    if align is not None:
        par.alignment = align
    if text:
        r = par.add_run(text)
        r.font.size = Pt(size)
        r.bold = bold
        if color is not None:
            r.font.color.rgb = color
    return par


def run(par, text, size=10.5, color=None, bold=False):
    r = par.add_run(text)
    r.font.size = Pt(size)
    r.bold = bold
    if color is not None:
        r.font.color.rgb = color
    return r


def bullet(text, size=10.5):
    par = doc.add_paragraph(style="List Bullet")
    par.paragraph_format.space_after = Pt(2)
    par.paragraph_format.line_spacing = 1.25
    r = par.add_run(text)
    r.font.size = Pt(size)
    return par


def step(n, title, body):
    par = doc.add_paragraph()
    par.paragraph_format.space_before = Pt(6)
    par.paragraph_format.space_after = Pt(2)
    par.paragraph_format.keep_with_next = True
    run(par, "步骤 %d  " % n, 10, BLUE, True)
    run(par, title, 11.5, BLUE_DARK, True)
    p(body, size=10.5, space_after=6)


def set_cell_bg(cell, hex_fill):
    tcPr = cell._tc.get_or_add_tcPr()
    shd = OxmlElement("w:shd")
    shd.set(qn("w:val"), "clear")
    shd.set(qn("w:color"), "auto")
    shd.set(qn("w:fill"), hex_fill)
    tcPr.append(shd)


def set_cell_border(cell, left=None, top=None, bottom=None, right=None):
    tcPr = cell._tc.get_or_add_tcPr()
    borders = tcPr.first_child_found_in("w:tcBorders")
    if borders is None:
        borders = OxmlElement("w:tcBorders")
        tcPr.append(borders)
    for edge, spec in (("left", left), ("top", top), ("bottom", bottom), ("right", right)):
        if spec is None:
            continue
        el = OxmlElement("w:" + edge)
        el.set(qn("w:val"), "single")
        el.set(qn("w:sz"), str(spec[0]))
        el.set(qn("w:space"), "0")
        el.set(qn("w:color"), spec[1])
        borders.append(el)


def callout(text, title=None, tone="info"):
    table = doc.add_table(rows=1, cols=1)
    table.alignment = WD_TABLE_ALIGNMENT.CENTER
    table.autofit = False
    cell = table.cell(0, 0)
    cell.width = Cm(CONTENT_W)
    set_cell_bg(cell, CALL_FILL if tone == "info" else "FFF6E8")
    set_cell_border(cell, left=(18, ACCENT), top=(4, "D6E6F2"),
                    bottom=(4, "D6E6F2"), right=(4, "D6E6F2"))
    cell.vertical_alignment = WD_ALIGN_VERTICAL.CENTER
    cp = cell.paragraphs[0]
    cp.paragraph_format.space_before = Pt(6)
    cp.paragraph_format.space_after = Pt(6)
    cp.paragraph_format.line_spacing = 1.25
    if title:
        r = cp.add_run(title + "  ")
        r.bold = True
        r.font.size = Pt(9.5)
        r.font.color.rgb = BLUE
    r = cp.add_run(text)
    r.font.size = Pt(9.5)
    r.font.color.rgb = RGBColor(0x33, 0x3A, 0x43)
    # 不再追加空段落：表格/提示框后的空段落落到页尾会把下一页顶成空白页。


def table(headers, rows, widths, font_size=9.5, header_fill=HEAD_FILL):
    t = doc.add_table(rows=1, cols=len(headers))
    t.style = "Table Grid"
    t.alignment = WD_TABLE_ALIGNMENT.CENTER
    t.autofit = False
    hdr = t.rows[0]
    trPr = hdr._tr.get_or_add_trPr()
    tblHeader = OxmlElement("w:tblHeader")
    tblHeader.set(qn("w:val"), "true")
    trPr.append(tblHeader)
    for i, h in enumerate(headers):
        c = hdr.cells[i]
        c.width = Cm(widths[i])
        set_cell_bg(c, header_fill)
        c.vertical_alignment = WD_ALIGN_VERTICAL.CENTER
        par = c.paragraphs[0]
        par.alignment = WD_ALIGN_PARAGRAPH.LEFT
        r = par.add_run(h)
        r.bold = True
        r.font.size = Pt(font_size)
        r.font.color.rgb = BLUE_DARK
    for row in rows:
        cells = t.add_row().cells
        trPr2 = t.rows[-1]._tr.get_or_add_trPr()
        cant = OxmlElement("w:cantSplit")
        cant.set(qn("w:val"), "true")
        trPr2.append(cant)
        for i, val in enumerate(row):
            cells[i].width = Cm(widths[i])
            cells[i].vertical_alignment = WD_ALIGN_VERTICAL.CENTER
            par = cells[i].paragraphs[0]
            par.paragraph_format.space_after = Pt(1)
            par.paragraph_format.line_spacing = 1.15
            r = par.add_run(val)
            r.font.size = Pt(font_size)
    return t


def figure(name, width_cm, caption):
    path = os.path.join(IMAGES, name)
    par = doc.add_paragraph()
    par.alignment = WD_ALIGN_PARAGRAPH.CENTER
    par.paragraph_format.space_before = Pt(4)
    par.paragraph_format.space_after = Pt(2)
    par.paragraph_format.keep_with_next = True
    par.add_run().add_picture(path, width=Cm(width_cm))
    cap = doc.add_paragraph()
    cap.alignment = WD_ALIGN_PARAGRAPH.CENTER
    cap.paragraph_format.space_after = Pt(8)
    r = cap.add_run(caption)
    r.font.size = Pt(9)
    r.font.color.rgb = GRAY


def page_break():
    # 不用空段落插分页：段落本身落在新页会产生空白页。
    # 统一由 h1(new_page=True) 给标题设置 page_break_before。
    pass


def h1(text, new_page=True):
    par = doc.add_heading(text, level=1)
    if new_page:
        par.paragraph_format.page_break_before = True
    return par


def add_page_field(par):
    run1 = par.add_run()
    f1 = OxmlElement("w:fldChar"); f1.set(qn("w:fldCharType"), "begin")
    it = OxmlElement("w:instrText"); it.set(qn("xml:space"), "preserve"); it.text = " PAGE "
    f2 = OxmlElement("w:fldChar"); f2.set(qn("w:fldCharType"), "end")
    run1._r.append(f1); run1._r.append(it); run1._r.append(f2)


# ================= 封面（R1 左对齐 / CM-2 浅色） =================
p("", size=20, space_after=0)
p("SPANSCREEN   USER GUIDE", size=9, color=BLUE, bold=True, space_after=2)
line = doc.add_paragraph()
line.paragraph_format.space_after = Pt(26)
pPr = line._p.get_or_add_pPr()
pbdr = OxmlElement("w:pBdr")
bottom = OxmlElement("w:bottom")
bottom.set(qn("w:val"), "single"); bottom.set(qn("w:sz"), "20")
bottom.set(qn("w:space"), "1"); bottom.set(qn("w:color"), ACCENT)
pbdr.append(bottom); pPr.append(pbdr)

p("SpanScreen 跨屏", size=34, color=BLUE, bold=True, space_after=0, line=1.1)
p("使用指南", size=30, color=BLUE_DARK, bold=True, space_after=10, line=1.1)
p("一个程序，既能请人帮忙，也能帮别人", size=13, color=GRAY, space_after=36)

meta = [
    "版 本    6.0.0",
    "适 用    Windows 10 / 11（64 位）",
    "日 期    2026 年 12 月",
]
for m in meta:
    par = doc.add_paragraph()
    par.paragraph_format.space_after = Pt(8)
    par.paragraph_format.left_indent = Cm(0.2)
    pPr = par._p.get_or_add_pPr()
    pbdr = OxmlElement("w:pBdr")
    left = OxmlElement("w:left")
    left.set(qn("w:val"), "single"); left.set(qn("w:sz"), "18")
    left.set(qn("w:space"), "8"); left.set(qn("w:color"), ACCENT)
    pbdr.append(left); pPr.append(pbdr)
    r = par.add_run(m)
    r.font.size = Pt(10.5)
    r.font.color.rgb = GRAY

p("", size=10, space_after=60)
p("本手册中的地址、密码和设备名均为演示数据，不包含任何真实连接信息。",
  size=9, color=LIGHT, space_after=2)
p("SpanScreen 跨屏  ·  局域网远程协助与扩展屏幕", size=9, color=LIGHT, space_after=0)

# ================= 正文节 =================
body = doc.add_section(WD_SECTION.NEW_PAGE)
body.top_margin = Cm(2.2)
body.bottom_margin = Cm(2.0)
body.left_margin = Cm(2.2)
body.right_margin = Cm(2.2)

# 页眉 / 页脚
body.header.is_linked_to_previous = False
hp = body.header.paragraphs[0]
hp.text = ""
run(hp, "SpanScreen 跨屏  使用指南", 9, GRAY)
run(hp, "                                                   ", 9)
run(hp, "6.0.0", 9, GRAY)
hp.paragraph_format.space_after = Pt(4)

body.footer.is_linked_to_previous = False
fp = body.footer.paragraphs[0]
fp.alignment = WD_ALIGN_PARAGRAPH.CENTER
run(fp, "— ", 9, LIGHT)
add_page_field(fp)
run(fp, " —", 9, LIGHT)

# ---------------- 第 1 页：一分钟上手 ----------------
h1("一分钟上手", False)
p("SpanScreen 跨屏 只有一条安装包、一个程序。打开后左边管“让别人连我”，右边管“我连别人”。",
  size=10.5, space_after=8)

table(
    ["我想…", "怎么做"],
    [
        ["请同事帮我", "点左边「启动协助」→ 把显示的地址和密码发给对方 → 对方连进来。"],
        ["帮同事看电脑", "在右边填对方发来的地址和密码 → 点「连接」。"],
    ],
    [4.2, 12.0],
)

doc.add_heading("工作台总览", level=2)
figure("fig01-workbench-overview.png", 15.6,
       "图 1  工作台：左卡「允许远程协助」、右卡「发起远程协助」、下方常用设备、右上角设置")
p("红框从左到右依次是：左侧协助卡、右侧连接卡、常用设备区、设置按钮。", size=9.5, color=GRAY)
callout("一个程序两种身份，不需要分别安装“被控端”和“控制端”。界面平时是普通权限，只有点「启动协助 / 停止协助」时才会弹一次管理员授权。")

doc.add_heading("常用设备", level=2)
bullet("连接成功过的电脑会自动出现在工作台下方，按最近连接时间排序。")
bullet("每张卡片底部有「连接 / 切换到窗口 / 重试」和「更多」；双击卡片也可直连。")
bullet("设备区支持「全部 / 在线 / 离线」筛选和按最近连接 / 名称 / 地址排序；「添加设备」可手动保存。")
bullet("设备列表和密码只保存在当前 Windows 用户目录（DPAPI 加密），不会上传。")

# ---------------- 第 2 页：让别人连我 ----------------
h1("让别人连我（被控端）")
p("同事需要远程帮你看电脑时，用左边这张卡。")
step(1, "点「启动协助」", "Windows 会弹出管理员授权；首次启动会自动安装协助服务。")
step(2, "把地址和密码发给对方", "启动后左卡显示地址、端口、密码和有效期。对方在另一台电脑上输入这些信息即可连接。")
step(3, "点「复制邀请信息」", "一次复制地址、端口、密码和有效期，按钮会短暂显示「已复制」；直接粘贴到聊天工具发给对方。")
step(4, "需要时停止", "点「停止协助」，所有远程连接立即断开；停止前会二次确认。")

figure("fig02-assist-card.png", 12.8,
       "图 2  协助卡红框：① 启动/停止协助  ② 地址+端口  ③ 密码+随机  ④ 复制邀请信息")
callout("密码只发给信任的人。关闭工作台只是缩到托盘，协助仍在运行；要真正停止，请点「停止协助」或托盘菜单里的「停止协助」。", "注意", "warn")

doc.add_heading("协助期间还能做什么", level=2)
bullet("延长 24 小时：有效期快到时点「延长 24 小时」，每次会话只能延长一次。")
bullet("随机密码：点「随机」生成新密码，下次启动协助时生效。")
bullet("扩展屏：对方在「扩展屏」药丸里允许后，才能把这台电脑当作他的第二块屏。")

# ---------------- 第 3 页：连接别人 ----------------
h1("连接别人（控制端）")
p("同事把地址和密码发给你后，用右边这张卡发起连接。")
step(1, "填地址和密码", "地址格式是 IP:端口，例如 10.2.2.7:16000；不写端口默认 16000。密码框右侧的眼睛可以临时显示明文。")
step(2, "或者点「粘贴」", "把对方发来的整段连接信息粘进来，地址、密码、有效期会自动填好；也支持 spanscreen:// 链接（兼容旧 newlanvnc://）。")
step(3, "点「连接」", "首次连接会核对证书指纹；如果指纹发生变化，先和对方确认再信任。")

figure("fig04-connect-card.png", 12.8,
       "图 4  连接卡红框：① 地址  ② 密码+眼睛  ③ 连接  ④ 粘贴连接信息")

doc.add_heading("连不上时先看这四条", level=2)
table(
    ["现象", "先检查"],
    [
        ["提示连接超时", "对方有没有点「启动协助」；地址和端口是否一致。"],
        ["密码错误", "对方是否点过「随机」换了密码；重新复制一次连接信息。"],
        ["端口被占用", "对方端口是否被其他程序占用；停止协助后换一个端口再启动。"],
        ["证书指纹变化", "对方是否重装过系统或更换过证书；确认无误后再信任。"],
    ],
    [4.0, 12.2],
)

# ---------------- 第 5 页：远程控制窗工具栏 ----------------
h1("远程控制窗：工具栏")
p("连接成功后打开远程控制窗。鼠标移到窗口顶部，工具栏会浮出来；离开一会儿自动隐藏。")
figure("fig06-toolbar.png", 16.2,
       "图 6  远程控制窗工具栏；编号与下表对应")
table(
    ["编号", "按钮", "作用"],
    [
        ["1", "适应 / 1:1", "适应窗口，或按原始像素显示（1:1 最清晰）。"],
        ["2", "缩放", "点 − / + 或直接输入 25%–400%；Ctrl+滚轮也可以。"],
        ["3", "键盘", "键盘是否被远端捕获；Ctrl+Alt+Shift+F12 可快速释放。"],
        ["4", "剪贴板", "双向剪贴板同步，默认关闭；打开后本机复制的内容会同步到远端。"],
        ["5", "Ctrl+Alt+Del", "让远端发送安全键；服务模式下可进入登录/锁屏界面。"],
        ["6", "聊天", "打开聊天/传文件窗口。"],
        ["7", "快捷 1 / 快捷 2", "左键执行配置好的网址或共享路径；右键或右侧下拉箭头打开「执行 / 设置… / 清空」。未设置时左键直接弹设置。"],
        ["8", "模式", "普通远程 / 副屏只读 / 作为扩展屏；当前模式带勾选。"],
        ["9", "全屏 / 更多", "全屏（F11）；「更多」里有刷新画面、画质、连接信息和快捷键。"],
        ["10", "断开", "断开当前远程连接；红色，避免误点。"],
    ],
    [1.4, 4.0, 10.8],
    font_size=9,
    header_fill=HEAD_FILL,
)
callout("1:1 显示时画面最清晰；全屏下如果远端分辨率不小于本机屏幕，进入全屏会自动切到 1:1。")

doc.add_heading("远程控制窗小提示", level=2)
bullet("键盘被捕获时，本机快捷键会优先发给远端；按 Ctrl+Alt+Shift+F12 可释放。")
bullet("剪贴板同步默认关闭；需要复制粘贴时再点工具栏的「剪贴板」。")
bullet("「断开」只断开当前远程窗口，不影响工作台里的协助服务。")

# ---------------- 第 6 页：更多菜单与模式 ----------------
h1("更多菜单与画质")
p("点工具栏最右侧的「…」打开更多菜单。")
figure("fig07-more-menu.png", 8.2,
       "图 7  更多菜单：① 刷新画面  ② 画质（高清/流畅）；下方还有连接信息与快捷键")
table(
    ["菜单项", "什么时候用"],
    [
        ["刷新画面", "画面有残留、花屏或长时间暂停后，让远端重发整屏。"],
        ["画质：高清（无损）", "文字、表格、设计稿优先；始终无损，最清晰。"],
        ["画质：流畅", "网络较慢或拖动卡顿时；拖动时用 JPEG，停手 1 秒自动补清。"],
        ["连接信息与统计", "查看加密方式、分辨率、编码、帧率、带宽和证书指纹。"],
        ["快捷键", "查看 F11、Ctrl+滚轮等快捷键。"],
    ],
    [4.6, 11.6],
)

doc.add_heading("显示模式（工具栏「模式」）", level=2)
table(
    ["模式", "说明"],
    [
        ["普通远程", "常规整屏查看与操作。"],
        ["副屏只读", "只看不操作：在缩略桌面上框选一块区域，键鼠不会发过去。"],
        ["作为扩展屏", "把远端电脑当作本机的第二块屏；需要对方在「扩展屏」里允许。"],
        ["清晰优先", "只在扩展屏横幅上开关；扩展屏期间优先保证文字清晰，占用更多带宽。"],
    ],
    [4.2, 12.0],
)
callout("第一次使用扩展屏，远端可能需要安装虚拟显示驱动并重启；按提示操作即可。")

# ---------------- 第 7 页：聊天与传文件 ----------------
h1("聊天与传文件")
p("点工具栏的「聊天」建立聊天通道，远端会同时弹出聊天窗。")
figure("fig09-chat.png", 14.6,
       "图 9  聊天窗红框：① 输入框  ② 发送  ③ 发送文件  ④ 打开接收文件夹")
table(
    ["操作", "说明"],
    [
        ["发送文字", "在输入框输入，Enter 发送，Shift+Enter 换行。"],
        ["发送文件 / 文件夹", "点「发送文件…」选择；也可以直接把文件拖进聊天窗。"],
        ["发图片", "直接拖入图片，或 Ctrl+V 粘贴截图。"],
        ["接收文件", "自动保存到「下载\\LAN-VNC接收」；聊天卡片上可直接打开。"],
        ["拖到远程画面", "把本机文件拖进远程控制窗，文件会落到对方光标位置。"],
        ["从远程拖出", "在远程画面里拖拽文件到本机；或复制后在本地 Ctrl+V。"],
    ],
    [4.6, 11.6],
)
callout("聊天和文件传输需要对方已经登录 Windows；锁屏或登录界面下不可用，但看屏、键鼠和 Ctrl+Alt+Del 不受影响。")

# ---------------- 第 8 页：设置、托盘与安全 ----------------
h1("设置、托盘与安全")
doc.add_heading("设置", level=2)
p("点工作台右上角的齿轮打开设置。常用项：主题（跟随系统/浅色/深色）、协助有效期、默认画质、缩略图缓存、剪贴板邀请识别、接收文件夹、其他本机地址、日志目录和卸载服务。", size=10.5)
table(
    ["设置项", "说明"],
    [
        ["主题", "跟随系统 / 浅色 / 深色；整个软件统一生效。"],
        ["协助有效期", "24 小时 / 72 小时 / 7 天 / 不限期 / 自定义。"],
        ["默认画质", "流畅省带宽；高清更清晰，连接后可在远程窗口的「更多」菜单里切换。"],
        ["缩略图缓存", "关闭后设备卡片不再显示上次画面。"],
        ["剪贴板邀请识别", "关闭后不再自动识别剪贴板里的连接信息。"],
        ["接收文件夹", "聊天和传文件的默认保存位置。"],
    ],
    [4.2, 12.0],
    font_size=9.2,
)

doc.add_heading("托盘", level=2)
bullet("关闭工作台窗口只是缩到托盘，协助不会停止。")
bullet("右键托盘图标：打开工作台 / 停止协助 / 退出。")
bullet("要完全退出程序，请用托盘菜单的「退出」，不要只关窗口。")

doc.add_heading("安全", level=2)
bullet("连接全程 TLS 加密；首次连接会记录证书指纹，指纹变化会提醒。")
bullet("密码只发给信任的人；不需要协助时立即点「停止协助」。")
bullet("副屏只读模式下，远端只能看，不能操作你的电脑。")
bullet("标准 VNC（明文）仅用于兼容旧设备，不要在不信任的网络使用。")

callout("本软件仅支持 64 位 Windows 10/11；Win7 或 32 位系统请继续使用旧版。")

# ---------------- 第 9 页：常见问题与快捷键 ----------------
h1("常见问题与快捷键")
doc.add_heading("常见问题", level=2)
table(
    ["问题", "处理"],
    [
        ["双击没反应 / 只看到托盘", "程序可能已经最小化到托盘；右键托盘图标选「打开工作台」。"],
        ["启动协助没有反应", "管理员授权被取消；再点一次「启动协助」，允许 UAC。"],
        ["对方连不上", "确认协助已启动、地址端口一致、防火墙放行。"],
        ["画面很模糊", "点「1:1」或进入全屏；「更多 → 画质」选「高清（无损）」。"],
        ["键盘打不进远端", "点一下远程画面重新捕获键盘；或按 Ctrl+Alt+Shift+F12 释放后重点。"],
        ["扩展屏失败", "确认对方已允许；首次使用按提示安装驱动并重启。"],
        ["怎么彻底退出", "托盘右键 →「退出」；只关窗口不会退出。"],
    ],
    [5.0, 11.2],
    font_size=9.2,
)

doc.add_heading("快捷键", level=2)
table(
    ["快捷键", "作用"],
    [
        ["F11", "全屏 / 退出全屏"],
        ["Ctrl + 滚轮", "缩放画面"],
        ["Ctrl + Alt + Shift + F12", "释放键盘捕获"],
        ["Enter（缩放框）", "提交输入的缩放比例"],
        ["Esc", "取消远端拖放 / 还原缩放"],
    ],
    [6.2, 10.0],
    font_size=9.2,
)
p("", size=6)
p("版本 6.0.0  ·  SpanScreen 跨屏  ·  2026 年 12 月", size=9, color=LIGHT,
  align=WD_ALIGN_PARAGRAPH.CENTER)
p("日志位置：%LOCALAPPDATA%\\NewLanVNC（viewer.log / app.log / assist.log）；服务日志在 C:\\ProgramData\\NewLanVNC\\logs。",
  size=9, color=GRAY)

doc.save(OUT)
print("SAVED", OUT)
