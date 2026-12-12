#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""画架构文档的 5 张图。当前批次 5 张（2-1 拓扑 / 2-2 全链路 / 2-3 分层 / 3-1 包头 / 3-2 加密）。

输出：arch-src/img/fig-<编号>.png（用 ZXM_FIG_OUT 可改）
"""
import os
from PIL import Image, ImageDraw, ImageFont

TOOLS = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(TOOLS))
OUT = os.environ.get('ZXM_FIG_OUT') or os.path.join(TOOLS, 'arch-src', 'img')

BG = (15, 18, 22)
PANEL = (22, 27, 34)
PANEL2 = (27, 34, 48)
LINE = (38, 48, 61)
FG = (216, 224, 234)
FG2 = (159, 176, 195)
MUTED = (116, 132, 154)
ACCENT = (74, 163, 255)
GREEN = (86, 190, 130)
WARN = (224, 160, 58)

FONT_DIR = r'C:\Windows\Fonts'
REG = os.path.join(FONT_DIR, 'msyh.ttc')
BOLD = os.path.join(FONT_DIR, 'msyhbd.ttc')


def font(size, bold=False):
    return ImageFont.truetype(BOLD if bold else REG, size)


def canvas(w, h):
    img = Image.new('RGB', (w, h), BG)
    return img, ImageDraw.Draw(img)


def tw(d, text, f):
    box = d.textbbox((0, 0), text, font=f)
    return box[2] - box[0], box[3] - box[1]


def center(d, xy, text, f, fill=FG):
    w, h = tw(d, text, f)
    d.text((xy[0] - w / 2, xy[1] - h / 2 - f.size * 0.18), text, font=f, fill=fill)


def wrap(d, text, f, width):
    lines, cur = [], ''
    for ch in text:
        if tw(d, cur + ch, f)[0] > width and cur:
            lines.append(cur)
            cur = ch
        else:
            cur += ch
    if cur:
        lines.append(cur)
    return lines


def box(d, x, y, w, h, title, sub='', color=ACCENT, fill=PANEL, tsize=17, ssize=13):
    d.rounded_rectangle([x, y, x + w, y + h], radius=8, fill=fill, outline=color, width=2)
    ft, fs = font(tsize, True), font(ssize)
    if sub:
        center(d, (x + w / 2, y + h / 2 - 11), title, ft)
        lines = wrap(d, sub, fs, w - 18)
        yy = y + h / 2 + 8
        for ln in lines:
            center(d, (x + w / 2, yy), ln, fs, FG2)
            yy += 18
    else:
        center(d, (x + w / 2, y + h / 2), title, ft)


def arrow(d, p1, p2, color=LINE, width=2, label=None, lsize=12, dash=False):
    if dash:
        import math
        x1, y1 = p1
        x2, y2 = p2
        dist = math.hypot(x2 - x1, y2 - y1)
        steps = max(int(dist // 10), 1)
        for i in range(steps):
            if i % 2:
                continue
            a = (x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps)
            b = (x1 + (x2 - x1) * (i + 1) / steps, y1 + (y2 - y1) * (i + 1) / steps)
            d.line([a, b], fill=color, width=width)
    else:
        d.line([p1, p2], fill=color, width=width)
    # 箭头尖
    import math
    ang = math.atan2(p2[1] - p1[1], p2[0] - p1[0])
    L, sp = 11, math.pi / 7
    d.polygon([p2,
               (p2[0] - L * math.cos(ang - sp), p2[1] - L * math.sin(ang - sp)),
               (p2[0] - L * math.cos(ang + sp), p2[1] - L * math.sin(ang + sp))], fill=color)
    if label:
        f = font(lsize)
        mx, my = (p1[0] + p2[0]) / 2, (p1[1] + p2[1]) / 2
        w, h = tw(d, label, f)
        d.rectangle([mx - w / 2 - 4, my - h / 2 - 2, mx + w / 2 + 4, my + h / 2 + 3], fill=BG)
        center(d, (mx, my), label, f, MUTED)


def title(d, text, sub=''):
    center(d, (600, 34), text, font(22, True))
    if sub:
        center(d, (600, 62), sub, font(13), MUTED)


# ------------------------------------------------------------------ 2-1 拓扑

def fig_2_1():
    img, d = canvas(1200, 620)
    title(d, '连接拓扑', '箭头表示谁主动连谁，数据双向流动')

    box(d, 60, 110, 190, 90, '玩家', '游戏客户端 + 客户端界面', MUTED)
    box(d, 330, 110, 240, 90, 'ZXMC 客户端', '读 config.ini 的 czip/czport')
    box(d, 660, 110, 240, 110, 'ZXMS 子服务端', '监听 21000', GREEN)
    box(d, 980, 110, 190, 110, 'ZXMOS 官方端', '默认 25000', WARN)

    box(d, 330, 330, 240, 90, 'MC 服务端', '25565 游戏端口', MUTED)
    box(d, 660, 330, 240, 90, 'ZXMM 模组', '跑在 MC 进程里，只绑 127.0.0.1', GREEN)
    box(d, 980, 330, 190, 90, '聊天宿主', '21300', MUTED)

    # 玩家 → 客户端
    arrow(d, (250, 140), (330, 140), ACCENT, 2, '打开')
    # 玩家 → MC（折线）
    d.line([(150, 200), (150, 375), (330, 375)], fill=ACCENT, width=2)
    import math
    d.polygon([(330, 375), (319, 370), (319, 380)], fill=ACCENT)
    f = font(12)
    d.text((196, 356), '进游戏 25565', font=f, fill=MUTED)
    # 客户端 → 子服
    arrow(d, (570, 155), (660, 155), ACCENT, 2, '连 21000')
    # 子服 ↔ 模组
    arrow(d, (790, 220), (790, 330), GREEN, 2, 'req/res 21200')
    # 子服 → 官方端
    arrow(d, (900, 155), (980, 155), WARN, 2, '主动连、自动重连')
    # 子服 → 聊天宿主
    arrow(d, (900, 190), (980, 355), MUTED, 2, '21300')

    center(d, (600, 520), '模组与子服之间走文本行协议，其余连接走二进制报文。',
           font(13), MUTED)
    center(d, (600, 548), '客户端也连 21300 拉聊天数据，图里省略这一条线。',
           font(13), MUTED)
    return img


# -------------------------------------------------------------- 2-2 全链路

def fig_2_2():
    img, d = canvas(1200, 800)
    title(d, '一次完整链路', '从客户端上线到玩家进服，共八步')

    xs = {'ZXMC': 150, 'ZXMS': 480, 'ZXMOS': 800, 'ZXMM': 1080}
    top, bottom = 150, 640
    for name, x in xs.items():
        color = MUTED if name in ('ZXMOS', 'ZXMM') else ACCENT
        d.rounded_rectangle([x - 70, top - 42, x + 70, top - 4], radius=6, fill=PANEL, outline=color, width=2)
        center(d, (x, top - 23), name, font(15, True))
        d.line([(x, top), (x, bottom)], fill=LINE, width=2)

    steps = [
        ('ZXMC', 'ZXMS', '1 上线 3000 / 3001'),
        ('ZXMC', 'ZXMS', '2 换密钥 3080 / 3081'),
        ('ZXMC', 'ZXMS', '3 登录 6000 / 6001'),
        ('ZXMS', 'ZXMC', '4 下发模块开关'),
        ('ZXMS', 'ZXMOS', '5 上线握手 1000 / 1001'),
        ('ZXMM', 'ZXMS', '6 evt|joined 上报进服'),
        ('ZXMS', 'ZXMC', '7 弹登录确认'),
        ('ZXMS', 'ZXMM', '8 放行或踢人 req/res'),
    ]
    y = top + 40
    for a, b, text in steps:
        x1, x2 = xs[a], xs[b]
        d.line([(x1, y), (x2, y)], fill=ACCENT if a == 'ZXMC' else GREEN, width=2)
        # 箭头
        sign = 1 if x2 > x1 else -1
        d.polygon([(x2, y), (x2 - 11 * sign, y - 5), (x2 - 11 * sign, y + 5)],
                  fill=ACCENT if a == 'ZXMC' else GREEN)
        mid = (x1 + x2) / 2
        f = font(12, False)
        w, h = tw(d, text, f)
        d.rectangle([mid - w / 2 - 5, y - h / 2 - 3, mid + w / 2 + 5, y + h / 2 + 4], fill=BG)
        center(d, (mid, y), text, f, FG2)
        y += 56

    center(d, (600, 700), '第 5 步与第 6 步之间，玩家的游戏客户端已经连上 25565',
           font(13), MUTED)
    return img


# -------------------------------------------------------------- 2-3 分层

def fig_2_3():
    img, d = canvas(1200, 600)
    title(d, '五层职责与边界', '箭头表示调用方向，反向调用一律禁止')

    rows = [
        ('客户端 ZXMC', '界面、交互、调协议', '不读写服务端文件、不做业务规则', ACCENT),
        ('共享库 ZincXManagerShared', '协议、加密、日志、存储、历史', '不做业务判断、不画界面', GREEN),
        ('子服务端 ZXMS', '全部业务决策', '不画界面、不操作 MC 世界', WARN),
        ('官方端 ZXMOS', '账号、头像、跨服转发', '不实现子服专属逻辑', ACCENT),
        ('模组 ZXMM', '上报事件、执行动作', '不判断、不缓存、不落盘', GREEN),
    ]
    y = 105
    for name, do, dont, color in rows:
        d.rounded_rectangle([70, y, 1130, y + 78], radius=8, fill=PANEL, outline=color, width=2)
        d.text((100, y + 12), name, font=font(17, True), fill=FG)
        d.text((100, y + 44), '做：' + do, font=font(12), fill=FG2)
        d.text((620, y + 44), '不做：' + dont, font=font(12), fill=(224, 140, 130))
        y += 96
    center(d, (600, 560), '共同底座：协议常量、会话加密、日志与历史都在共享库',
           font(13), MUTED)
    return img


# -------------------------------------------------------------- 3-1 包头

def fig_3_1():
    img, d = canvas(1200, 420)
    title(d, '包头十六字节与负载', '字段偏移固定，全部大端')

    x, y, h = 60, 150, 80
    segs = [('Id', 8, 480, '消息编号'), ('Type', 2, 120, '类型'),
            ('Flags', 2, 120, '标志'), ('Length', 4, 240, '负载字节数')]
    for name, size, width, note in segs:
        d.rounded_rectangle([x, y, x + width, y + h], radius=6, fill=PANEL2, outline=ACCENT, width=2)
        center(d, (x + width / 2, y + h / 2 - 10), name, font(17, True))
        center(d, (x + width / 2, y + h / 2 + 18), note, font(12), FG2)
        center(d, (x + width / 2, y + h + 20), '%d 字节' % size, font(12), MUTED)
        x += width
    payload_x = x
    d.rounded_rectangle([payload_x + 10, y, payload_x + 380, y + h], radius=6,
                        fill=PANEL, outline=GREEN, width=2)
    center(d, (payload_x + 195, y + h / 2 - 10), 'Data', font(17, True))
    center(d, (payload_x + 195, y + h / 2 + 18), 'UTF-8 文本，≤ 8 MB', font(12), FG2)
    center(d, (payload_x + 195, y + h + 20), 'Length 字节', font(12), MUTED)

    d.text((60, y + 130), '偏移：0 / 8 / 10 / 12 / 16', font=font(13), fill=FG)
    d.text((60, y + 158), 'Flags 位 0 = 1 表示负载已加密，其余位保留。', font=font(13), fill=FG2)
    d.text((60, y + 186), '先读 Length 再读 Data，长度对不上直接断连。', font=font(13), fill=FG2)
    return img


# -------------------------------------------------------------- 3-2 加密

def fig_3_2():
    img, d = canvas(1200, 640)
    title(d, '会话握手与密钥派生', 'ECDH P-256 交换公钥，HKDF 派生出两把 AES-256 密钥')

    box(d, 70, 120, 300, 96, 'ZXMC 客户端', '生成 P-256 密钥对', ACCENT)
    box(d, 830, 120, 300, 96, 'ZXMS 子服务端', '收到公钥后也生成一对', ACCENT)

    arrow(d, (370, 150), (830, 150), ACCENT, 2, '3080 公钥（明文）')
    arrow(d, (830, 196), (370, 196), GREEN, 2, '3081 公钥（明文）')

    box(d, 70, 300, 300, 90, '算共享密钥', '自己私钥 + 对方公钥', GREEN)
    box(d, 830, 300, 300, 90, '算共享密钥', '两边算出的值相同', GREEN)
    arrow(d, (220, 216), (220, 300), LINE, 2, '')
    arrow(d, (980, 216), (980, 300), LINE, 2, '')

    box(d, 400, 300, 400, 90, 'HKDF 派生', '盐 zxm-session-v1 · 上下文 zxmc-zxms', WARN)
    arrow(d, (370, 345), (400, 345), LINE, 2, '')
    arrow(d, (830, 345), (800, 345), LINE, 2, '')

    box(d, 330, 440, 540, 96, '两把 AES-256-GCM 密钥', '一把发、一把收，方向由 isServer 决定', ACCENT)
    arrow(d, (600, 390), (600, 440), LINE, 2, '')

    box(d, 70, 560, 480, 60, '报文负载：[nonce 12][密文][tag 16]', '', GREEN, PANEL, 14)
    box(d, 660, 560, 470, 60, 'nonce 带递增计数器，同密钥下不重复', '', MUTED, PANEL, 14)
    return img


FIGS = {
    '2-1': fig_2_1,
    '2-2': fig_2_2,
    '2-3': fig_2_3,
    '3-1': fig_3_1,
    '3-2': fig_3_2,
}


def main():
    os.makedirs(OUT, exist_ok=True)
    for key in sorted(FIGS):
        img = FIGS[key]()
        path = os.path.join(OUT, 'fig-%s.png' % key)
        img.save(path, optimize=True)
        print('图 %s → %s (%d B, %dx%d)' % (key, os.path.basename(path),
                                            os.path.getsize(path), img.width, img.height))


if __name__ == '__main__':
    main()
