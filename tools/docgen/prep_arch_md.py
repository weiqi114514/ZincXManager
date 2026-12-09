#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把 tools/docgen/arch/*.md 转成 VitePress 的页面。

做四件事：
1. {{FIG:x-y}} → 图片 + 图题（图片从 arch-src/img 拷到 arch-src/public/img）
2. {{TABLE:protocol|commands|modules}} → Markdown 表格（数据现从源码扫，不手抄）
3. 给 ##/### 标题补自定义锚点 {#s-x-y}，sidebar 链接才稳定
4. 生成 .vitepress/sidebar.json（章 → 节 → 条目三层，节默认收起）
"""
import importlib.util
import json
import os
import re
import shutil

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, 'arch')
PROJ = os.path.join(HERE, 'arch-src')
PUBIMG = os.path.join(PROJ, 'public', 'img')
FIGSRC = os.environ.get('ZXM_FIG_SRC') or os.path.join(PROJ, 'img')
if not os.path.isdir(FIGSRC):
    raise SystemExit('图源目录不存在：%s（用 ZXM_FIG_SRC 指定，或先跑 draw-arch-figs.py）' % FIGSRC)
TABLES = None
ROOT = os.path.dirname(os.path.dirname(HERE))
PLUGIN_SRC = os.path.join(ROOT, 'docs-internal', 'plugins')
PLUGIN_OUT = os.path.join(PROJ, 'plugins')

# 插件四篇：源在 docs-internal（只读），页面写进 arch-src/plugins/。
PLUGIN_DOCS = [
    dict(key='author', src='AUTHOR.md', title='插件作者指南',
         lead='从零写一个插件：包结构、plugin.json、入口类、生命周期、配置与数据落点。'),
    dict(key='contract', src='CONTRACT.md', title='插件契约参考',
         lead='宿主承诺的完整口径：清单字段、四道门、契约形态、注入调用与错误码。'),
    dict(key='design', src='DESIGN.md', title='插件设计说明',
         lead='为什么这么定：总体结构、主要取舍、被否方案与已知风险。'),
    dict(key='ops', src='OPS.md', title='插件运维手册',
         lead='面向服主：插件放哪、怎么开关、命令与状态文案、配置模式与排错。'),
]
DOC_KEYS = {'AUTHOR': 'author', 'CONTRACT': 'contract',
            'DESIGN': 'design', 'OPS': 'ops'}
DOC_CODE_RE = re.compile(r'`(AUTHOR|CONTRACT|DESIGN|OPS)\.md`')
DOC_BARE_RE = re.compile(r'(?<!\[`)(AUTHOR|CONTRACT|DESIGN|OPS)\.md(?!\]`)')

# 内部引用改写：源只读，发布页在这里替换。每条的原文必须命中一次。
PLUGIN_REWRITES = {
    'CONTRACT.md': [
        ('`_qa/decisions-2026-11-22.md`（裁决 1–70）', '内部裁决记录（不随文档发布）'),
    ],
    'OPS.md': [
        ('`ZincXManagerServer.csproj:15` 是 `PublishAot=false`，`_publish-aot.ps1:277`（Windows）与 `:244`（Linux）已按项目名显式传 `-p:PublishAot=false`。',
         '服务端 csproj 里是 `PublishAot=false`，发布脚本对 ZXMS 按项目名显式传 `-p:PublishAot=false`（Windows 与 Linux 两个分支都已改）。'),
        ('以 `_qa\\m2-cfg\\logs\\stdout.txt`（2026-11-28 21:36）的 `⚠ 已关闭但未回收` 行为准；排版对着 `PluginRegistry.cs:705` 核对过。',
         '以本轮真机日志（2026-11-28 21:36）的 `⚠ 已关闭但未回收` 行为准；排版对着 `PluginRegistry` 的残留提示核对过。'),
        ('原文（`_qa/m2-cfg/logs/stdout.txt`，2026-11-28 21:36 那轮）：',
         '原文（2026-11-28 21:36 那轮真机日志）：'),
        ('zip 形态同一套（`_qa/m2-docs2` 与 `_qa/m2-cfg` 各跑过，',
         'zip 形态同一套（本轮两处实测，'),
    ],
    'AUTHOR.md': [
        ('`03-示例包` 的 `qqbot` 契约', '示例包的 `qqbot` 契约'),
    ],
}


def load_gen():
    spec = importlib.util.spec_from_file_location('gen_arch', os.path.join(HERE, 'gen-arch.py'))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def cell(text):
    return str(text if text is not None else '').replace('|', '\\|').replace('\n', ' ')


def md_table(headers, rows):
    out = ['| ' + ' | '.join(headers) + ' |',
           '| ' + ' | '.join(['---'] * len(headers)) + ' |']
    for r in rows:
        out.append('| ' + ' | '.join(cell(c) for c in r) + ' |')
    return '\n'.join(out)


def table_protocol(g):
    rows = g.scan_protocol()
    body = [[('%04d' % r['code']), r['name'], r['direction'], r['payload'],
             r['meaning'], r['where']] for r in rows]
    miss = [r for r in rows if not r['payload']]
    tip = ('共 %d 条，全部取自 Protocol.cs；载荷结构缺 %d 条（源码注释没写，留空）。'
           % (len(rows), len(miss)))
    return md_table(['码', '常量', '发 → 收', '载荷结构', '含义', '定义位置'], body) + '\n\n' + tip


def table_commands(g):
    rows = g.scan_commands()
    return md_table(['程序', '命令', '定义位置'],
                    [[r['program'], r['name'], r['where']] for r in rows])


def table_modules(g):
    rows = g.scan_modules()
    return md_table(['模块编号', '标题', '父分区', '默认开'],
                    [[r['id'], r['title'], r['parent'] or '—',
                      '是' if r['defaultOn'] else '否'] for r in rows])


def render_body(text, g):
    def fig(m):
        code = m.group(1)
        cap = g.FIG_CAPTIONS.get(code, '')
        # 用相对路径的原始 img：站点搬到子目录（例如 ZXMWeb/arch/）也照样能显示
        return ('\n<img src="./img/fig-%s.png" alt="图 %s %s">\n\n'
                '<p class="figcap">图 %s %s</p>\n'
                % (code, code, cap, code, cap))
    text = re.sub(r'\{\{FIG:([\d-]+)\}\}', fig, text)

    def tbl(m):
        name = m.group(1)
        build = {'protocol': table_protocol, 'commands': table_commands,
                 'modules': table_modules}[name]
        return '\n' + build(g) + '\n'
    return re.sub(r'\{\{TABLE:(\w+)\}\}', tbl, text)


def add_anchors(text):
    def sec(m):
        num = m.group(1)
        return '%s {#s-%s}' % (m.group(0), num.replace('.', '-'))
    text = re.sub(r'^## (\d+\.\d+) .*$', sec, text, flags=re.M)
    text = re.sub(r'^### (\d+\.\d+\.\d+) .*$', sec, text, flags=re.M)
    return text


def build_sidebar(pages):
    tree = []       # 章
    for num, text in pages:
        lines = text.splitlines()
        chapters = [l for l in lines if l.startswith('# ')]
        if not chapters:
            continue
        ctitle = chapters[0][2:].strip()
        ch = {'text': ctitle, 'collapsed': False, 'items': []}
        cur = None
        for line in lines:
            m2 = re.match(r'^## (\d+\.\d+) (.+?) \{#s-([\d-]+)\}$', line)
            if m2:
                cur = {'text': '%s %s' % (m2.group(1), m2.group(2)),
                       'collapsed': True, 'items': []}
                ch['items'].append(cur)
                continue
            m3 = re.match(r'^### (\d+\.\d+\.\d+) (.+?) \{#s-([\d-]+)\}$', line)
            if m3 and cur is not None:
                cur['items'].append({
                    'text': '%s %s' % (m3.group(1), m3.group(2)),
                    'link': '/%s#s-%s' % (num, m3.group(3)),
                })
        tree.append(ch)
    return tree


PLUGIN_INDEX = '''---
title: 插件开发文档
description: 插件作者、契约、设计与运维四份文档的入口。
outline: false
---

# 插件开发文档

四篇按「写插件 → 对契约 → 懂取舍 → 会运维」排列。第一次写插件先读作者指南，发布前对一遍契约参考。

<div class="plugin-cards">

<section class="plugin-card">

<span class="n">01</span>

### [插件作者指南](./author)

包结构、plugin.json、入口类与生命周期，从零写一个能跑起来的插件。

[开始阅读 →](./author)

</section>

<section class="plugin-card">

<span class="n">02</span>

### [插件契约参考](./contract)

清单字段、四道门、契约形态、注入调用与错误码，宿主承诺的完整口径。

[开始阅读 →](./contract)

</section>

<section class="plugin-card">

<span class="n">03</span>

### [插件设计说明](./design)

为什么这么定：总体结构、主要取舍、被否方案与已知风险。

[开始阅读 →](./design)

</section>

<section class="plugin-card">

<span class="n">04</span>

### [插件运维手册](./ops)

面向服主：插件放哪、怎么开关、命令与状态文案、配置模式与排错。

[开始阅读 →](./ops)

</section>

</div>
'''


def linkify_docs(text):
    """把四份文档名改成同目录相对链接；围栏代码块内不动。"""
    def link(m):
        return '[%s.md](%s)' % (m.group(1), DOC_KEYS[m.group(1)])
    parts = re.split(r'(```.*?```)', text, flags=re.S)
    for i in range(0, len(parts), 2):
        parts[i] = DOC_BARE_RE.sub(link, DOC_CODE_RE.sub(link, parts[i]))
    return ''.join(parts)


def escape_angle(text):
    """把代码之外的 < 转义：文档里的 <id>、Service<T> 会被 Vue 当标签解析。"""
    parts = re.split(r'(```.*?```)', text, flags=re.S)
    for i in range(0, len(parts), 2):
        cells = re.split(r'(`[^`\n]*`)', parts[i])
        for j in range(0, len(cells), 2):
            cells[j] = cells[j].replace('<', '&lt;')
        parts[i] = ''.join(cells)
    return ''.join(parts)


def plugin_page_text(doc):
    path = os.path.join(PLUGIN_SRC, doc['src'])
    with open(path, encoding='utf-8') as fp:
        text = fp.read()
    for old, new in PLUGIN_REWRITES.get(doc['src'], []):
        hits = text.count(old)
        if hits != 1:
            raise SystemExit('%s 改写原文命中 %d 次（应为 1 次）：%s'
                             % (doc['src'], hits, old[:48]))
        text = text.replace(old, new)
    fm = '---\ntitle: %s\ndescription: %s\n---\n\n' % (doc['title'], doc['lead'])
    return fm + escape_angle(linkify_docs(text))


def build_plugin_pages():
    """四篇 + 入口页写进 arch-src/plugins/，返回左树条目。"""
    os.makedirs(PLUGIN_OUT, exist_ok=True)
    items = []
    for doc in PLUGIN_DOCS:
        text = plugin_page_text(doc)
        with open(os.path.join(PLUGIN_OUT, doc['key'] + '.md'),
                  'w', encoding='utf-8') as fp:
            fp.write(text)
        items.append({'text': doc['title'], 'link': '/plugins/%s' % doc['key']})
        print('  写入 plugins/%s.md（%d 字）' % (doc['key'], len(text)))
    with open(os.path.join(PLUGIN_OUT, 'index.md'),
              'w', encoding='utf-8') as fp:
        fp.write(PLUGIN_INDEX)
    print('  写入 plugins/index.md（%d 字）' % len(PLUGIN_INDEX))
    return items


def main():
    g = load_gen()
    os.makedirs(PUBIMG, exist_ok=True)
    os.makedirs(os.path.join(PROJ, 'img'), exist_ok=True)
    os.makedirs(os.path.join(PROJ, '.vitepress'), exist_ok=True)
    for name in sorted(os.listdir(FIGSRC)):
        if name.endswith('.png'):
            # 两份：img/ 供 VitePress 打包，public/img/ 落在产物 arch/img/ 下供直接取用
            src = os.path.join(FIGSRC, name)
            for dst in (os.path.join(PROJ, 'img', name), os.path.join(PUBIMG, name)):
                if os.path.abspath(src) != os.path.abspath(dst):
                    shutil.copyfile(src, dst)
    files = sorted(f for f in os.listdir(SRC) if re.match(r'^\d+-.*\.md$', f))
    pages = []
    for name in files:
        stem = name[:-3]          # 01-intro：站内路径就是 /01-intro.html
        text = open(os.path.join(SRC, name), encoding='utf-8').read()
        out = add_anchors(render_body(text, g))
        with open(os.path.join(PROJ, name), 'w', encoding='utf-8') as fp:
            fp.write(out)
        pages.append((stem, out))
        print('  写入 %s（%d 字）' % (name, len(out)))
    arch = build_sidebar(pages)
    plugin_items = build_plugin_pages()
    sidebar = [
        {'text': '架构', 'collapsed': False, 'items': arch},
        {'text': '插件参考', 'collapsed': False,
         'items': [{'text': '插件文档总览', 'link': '/plugins/index'}] + plugin_items},
    ]
    with open(os.path.join(PROJ, '.vitepress', 'sidebar.json'), 'w', encoding='utf-8') as fp:
        json.dump(sidebar, fp, ensure_ascii=False, indent=2)
    print('架构 %d 章 · %d 节 · %d 条目；插件参考 %d 篇'
          % (len(arch), sum(len(c['items']) for c in arch),
             sum(len(s['items']) for c in arch for s in c['items']),
             len(plugin_items)))


if __name__ == '__main__':
    main()