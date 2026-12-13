#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""从分端 Markdown 源生成 VitePress 页面，并检查生成物漂移。"""
import argparse
import html
import importlib.util
import json
import os
import re
import shutil
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, 'arch')
PROJ = os.path.join(HERE, 'arch-src')
FIGSRC = os.environ.get('ZXM_FIG_SRC') or os.path.join(PROJ, 'img')
CHAPTER_RE = re.compile(r'^\d+-.*\.md$')
ROOT = os.path.dirname(os.path.dirname(HERE))
PLUGIN_SRC = os.path.join(ROOT, 'docs-internal', 'plugins')

# 插件四篇：源在 docs-internal（只读），页面写进 arch-src/plugins/。
PLUGIN_DOCS = [
    dict(key='author', src='AUTHOR.md', title='插件作者指南',
         lead='从零写一个插件：包结构、plugin.json、入口类、生命周期、配置与数据落点。'),
    dict(key='contract', src='CONTRACT.md', title='插件契约参考',
         lead='宿主承诺的完整口径：清单字段、五道门、契约形态、注入调用与错误码。'),
    dict(key='design', src='DESIGN.md', title='插件设计说明',
         lead='为什么这么定：总体结构、主要取舍、被否方案与已知风险。'),
    dict(key='ops', src='OPS.md', title='插件运维手册',
         lead='面向服主：插件放哪、怎么开关、命令与状态文案、配置模式与排错。'),
]
DOC_KEYS = {'AUTHOR': 'author', 'CONTRACT': 'contract',
            'DESIGN': 'design', 'OPS': 'ops'}
DOC_CODE_RE = re.compile(r'`(AUTHOR|CONTRACT|DESIGN|OPS)\.md`')
DOC_BARE_RE = re.compile(r'(?<![\[`])(AUTHOR|CONTRACT|DESIGN|OPS)\.md(?!\]\()')
problems = 0


def site_base():
    config = os.path.join(PROJ, '.vitepress', 'config.mts')
    with open(config, encoding='utf-8') as fp:
        match = re.search(r"^\s*base:\s*(?:process\.env\.ARCH_BASE\s*\|\|\s*)?['\"]([^'\"]+)['\"]", fp.read(), re.M)
    if not match:
        raise ValueError('config.mts 缺 base 默认值。')
    return (os.environ.get('ARCH_BASE') or match.group(1)).rstrip('/') + '/'


SITE_BASE = site_base()


def report_problem(message):
    global problems
    problems += 1
    print(message)

# 内部引用改写：源只读，发布页在这里替换。每条的原文必须命中一次。
PLUGIN_REWRITES = {
    'CONTRACT.md': [
        ('`_qa/decisions-2026-11-22.md`（裁决 1–70）', '内部裁决记录（不随文档发布）'),
    ],
    'OPS.md': [
        ('`ZincXManagerServer.csproj:15` 是 `PublishAot=false`，`_publish-aot.ps1:278`（Linux）与 `:378`（Windows）按项目名算 `$aotFlag`，`:383` 的 Windows 发布命令显式传 `-p:PublishAot=$aotFlag`。',
         '服务端 csproj 里是 `PublishAot=false`，发布脚本对 ZXMS 按项目名显式传 `-p:PublishAot=false`（Windows 与 Linux 两个分支都已改）。'),
        ('以 `_qa\\m2-cfg\\logs\\stdout.txt`（2026-11-28 21:36）的 `⚠ 已关闭但未回收` 行为准；排版对着 `PluginRegistry.PrintMemory`（`PluginRegistry.cs:943`）核对过。',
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


def table_protocol(g, client=False):
    rows = g.scan_protocol()
    if client:
        rows = [r for r in rows if '客户端' in r['direction'] or 'ZXMC' in r['direction']]
        if not rows:
            raise SystemExit('客户端协议表为空：direction 字段未匹配 客户端 或 ZXMC。')
    body = [[('%04d' % r['code']), r['name'], r['direction'], r['payload'],
             r['meaning'], r['where']] for r in rows]
    miss = [r for r in rows if not r['payload']]
    uniq = len({r['code'] for r in rows})
    extra = '' if uniq == len(rows) else '（含 %d 条与段起点同值）' % (len(rows) - uniq)
    tip = ('共 %d 行：%d 条协议%s；全部取自 Protocol.cs；载荷结构缺 %d 条（源码注释没写，留空）。'
           % (len(rows), uniq, extra, len(miss)))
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


def render_body(text, g, image_prefix='./img'):
    def fig(m):
        code = m.group(1)
        cap = g.FIG_CAPTIONS.get(code, '')
        return ('\n<img src="%s/fig-%s.png" alt="图 %s %s">\n\n'
                '<p class="figcap">图 %s %s</p>\n'
                % (image_prefix, code, code, cap, code, cap))
    text = re.sub(r'\{\{FIG:([\d-]+)\}\}', fig, text)

    def tbl(m):
        name = m.group(1)
        if name == 'protocol:client':
            result = table_protocol(g, client=True)
        else:
            build = {'protocol': table_protocol, 'commands': table_commands,
                     'modules': table_modules}[name]
            result = build(g)
        return '\n' + result + '\n'
    return re.sub(r'\{\{TABLE:(protocol:client|protocol|commands|modules)\}\}', tbl, text)


def add_anchors(text):
    def sec(m):
        heading = m.group(0)
        if re.search(r'\{#[^{}]*\}\s*$', heading):
            return heading
        num = m.group(1)
        return '%s {#s-%s}' % (heading.rstrip(), num.replace('.', '-'))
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
        ch = {'text': ctitle, 'link': '/' + num, 'collapsed': True, 'items': []}
        cur = None
        for line in lines:
            m2 = re.match(r'^## (\d+\.\d+) (.+?) \{#s-([\d-]+)\}$', line)
            if m2:
                cur = {'text': '%s %s' % (m2.group(1), m2.group(2)),
                       'link': '/%s#s-%s' % (num, m2.group(3)),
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

清单字段、五道门、契约形态、注入调用与错误码，宿主承诺的完整口径。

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


def generated_text(text, source):
    source = os.path.relpath(source, ROOT).replace(os.sep, '/')
    return text.rstrip() + '\n\n<!-- generated from %s；手改无效，重跑 prep_arch_md.py 覆盖 -->\n' % source


def write_text(output, relative, text):
    path = os.path.join(output, relative)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8', newline='\n') as fp:
        fp.write(text)
    print('  写入 %s（%d 字）' % (relative.replace(os.sep, '/'), len(text)))


def add_plugin_anchors(text, key):
    sections = []

    def section(match):
        heading = match.group(1).rstrip()
        existing = re.search(r'\s*\{#([^{}]+)\}\s*$', heading)
        anchor = existing.group(1) if existing else 'p-%s-%d' % (key, len(sections) + 1)
        title = heading[:existing.start()].rstrip() if existing else heading
        sections.append({'text': title, 'link': '/plugins/%s#%s' % (key, anchor)})
        return match.group(0) if existing else '## %s {#%s}' % (heading, anchor)

    return re.sub(r'^## (.+)$', section, text, flags=re.M), sections


def build_plugin_pages(output):
    items = []
    for doc in PLUGIN_DOCS:
        text, sections = add_plugin_anchors(plugin_page_text(doc), doc['key'])
        text = generated_text(text, os.path.join(PLUGIN_SRC, doc['src']))
        write_text(output, os.path.join('plugins', doc['key'] + '.md'), text)
        items.append({'text': doc['title'], 'link': '/plugins/%s' % doc['key'],
                      'collapsed': True, 'items': sections})
    write_text(output, os.path.join('plugins', 'index.md'), generated_text(PLUGIN_INDEX, __file__))
    return items


LEGACY_PAGES = {
    '01-intro': 'index.html',
    '02-overview': 'zxms/01-overview.html',
    '03-protocol': 'zxms/03-protocol.html',
    '04-programs': 'zxms/07-peers.html',
    '05-modules': 'zxms/04-modules.html',
    '06-plugins': 'zxms/05-plugins.html',
    '07-data': 'zxms/06-data.html',
    '08-release': 'zxms/08-release.html',
    '09-appendix': 'zxms/09-appendix.html',
}


def redirect_text(relative):
    target = SITE_BASE + relative
    return ('<!doctype html>\n<html lang="zh-CN"><head><meta charset="utf-8">\n'
            '<meta http-equiv="refresh" content="0;url=%s">\n'
            '<title>文档已迁移</title>\n<script>location.replace(%s + location.hash);</script>\n'
            '</head><body><a href="%s">打开文档</a></body></html>\n'
            % (html.escape(target, quote=True), json.dumps(target), html.escape(target, quote=True)))


def expected_documents():
    # 导航提供缺失目录的诊断线索；实际端清单仍从源目录扫描。
    config = os.path.join(PROJ, '.vitepress', 'config.mts')
    if not os.path.isfile(config):
        return []
    with open(config, encoding='utf-8') as fp:
        return sorted(set(re.findall(r"link:\s*['\"]/([^/]+)/01-overview['\"]", fp.read())))


def discover_documents():
    if not os.path.isdir(SRC):
        report_problem('缺源目录：%s' % SRC)
        return []
    names = sorted(name for name in os.listdir(SRC)
                   if os.path.isdir(os.path.join(SRC, name)))
    for name in expected_documents():
        if name not in names:
            report_problem('缺文档目录：%s（缺第 1 章及后续章节）' % os.path.join(SRC, name))
    documents = []
    for name in names:
        path = os.path.join(SRC, name)
        files = sorted(f for f in os.listdir(path)
                       if CHAPTER_RE.match(f) and os.path.isfile(os.path.join(path, f)))
        if not files:
            report_problem('缺章节：%s（缺第 1 章及后续章节）' % path)
            documents.append((name, []))
            continue
        numbers = {int(f.split('-', 1)[0]) for f in files}
        missing = sorted(set(range(1, max(numbers) + 1)) - numbers)
        if missing:
            report_problem('缺章节 %s：%s' % ('、'.join(map(str, missing)), path))
        documents.append((name, files))
    if not names:
        report_problem('缺分端章节目录：%s' % SRC)
    return documents


def generate(output):
    g = load_gen()
    documents = discover_documents()
    landing = os.path.join(SRC, 'landing.md')
    expected = {os.path.join(doc, name) for doc, files in documents for name in files}
    expected.update(os.path.join('plugins', doc['key'] + '.md') for doc in PLUGIN_DOCS)
    expected.add(os.path.join('plugins', 'index.md'))
    if os.path.isfile(landing):
        expected.add('index.md')
    os.makedirs(output, exist_ok=True)
    for folder in ('zxms', 'zxmc', 'zxmm', 'plugins'):
        directory = os.path.join(output, folder)
        if not os.path.isdir(directory):
            continue
        for current, _, names in os.walk(directory):
            for name in sorted(names):
                path = os.path.join(current, name)
                relative = os.path.relpath(path, output)
                if name.endswith('.md') and relative not in expected:
                    os.remove(path)
                    print('  删除过期页 %s' % relative.replace(os.sep, '/'))
    for name in os.listdir(output):
        path = os.path.join(output, name)
        if CHAPTER_RE.match(name) and os.path.isfile(path):
            os.remove(path)
            print('  删除过期页 %s' % name)
    if not os.path.isdir(FIGSRC):
        raise SystemExit('图源目录不存在：%s（用 ZXM_FIG_SRC 指定，或先跑 draw-arch-figs.py）' % FIGSRC)
    for name in sorted(os.listdir(FIGSRC)):
        if name.endswith('.png') and os.path.isfile(os.path.join(FIGSRC, name)):
            source = os.path.join(FIGSRC, name)
            for folder in ('img', os.path.join('public', 'img')):
                destination = os.path.join(output, folder, name)
                os.makedirs(os.path.dirname(destination), exist_ok=True)
                if os.path.abspath(source) != os.path.abspath(destination):
                    shutil.copyfile(source, destination)
    if os.path.isfile(landing):
        with open(landing, encoding='utf-8') as fp:
            text = add_anchors(render_body(fp.read(), g))
        write_text(output, 'index.md', generated_text(text, landing))
    else:
        report_problem('缺入口页：%s' % landing)
    sidebar = {}
    # 使用教程是手写页（guide/ 下），不由 SRC 生成，sidebar 在这里固定声明。
    sidebar['/guide/'] = [{'text': '使用教程', 'collapsed': False, 'items': [{'text': '安装与连接', 'link': '/guide/install'}, {'text': '客户端使用', 'link': '/guide/client'}, {'text': '子服务端部署', 'link': '/guide/server'}]}]
    references = []
    for doc, files in documents:
        pages = []
        for name in files:
            source = os.path.join(SRC, doc, name)
            with open(source, encoding='utf-8') as fp:
                text = add_anchors(render_body(fp.read(), g, '../img'))
            write_text(output, os.path.join(doc, name), generated_text(text, source))
            pages.append((doc + '/' + name[:-3], text))
        chapters = build_sidebar(pages)
        title = doc.upper() + ' 框架'
        first = '/' + pages[0][0] if pages else '/index'
        sidebar['/%s/' % doc] = [{'text': title,
                                 'collapsed': False, 'items': chapters}]
        if pages:
            references.append({'text': title, 'link': first})
        print('%s：%d 章 · %d 节 · %d 子节' % (
            title, len(chapters), sum(len(c['items']) for c in chapters),
            sum(len(s['items']) for c in chapters for s in c['items'])))
    plugin_items = build_plugin_pages(output)
    sidebar['/plugins/'] = [
        {'text': '插件参考', 'collapsed': False,
         'items': [{'text': '插件文档总览', 'link': '/plugins/index'}] + plugin_items},
        {'text': '框架文档', 'collapsed': False, 'items': references},
    ]
    write_text(output, os.path.join('.vitepress', 'sidebar.json'),
               json.dumps(sidebar, ensure_ascii=False, indent=2) + '\n')
    for name, target in LEGACY_PAGES.items():
        write_text(output, os.path.join('public', name + '.html'), redirect_text(target))
    return sidebar


def managed_files(folder):
    files = set()
    if not os.path.isdir(folder):
        return files
    for directory, dirs, names in os.walk(folder):
        dirs[:] = [d for d in dirs if d not in ('node_modules', '.git', '__pycache__')
                   and not (os.path.basename(directory) == '.vitepress' and d in ('cache', 'dist'))]
        for name in names:
            relative = os.path.relpath(os.path.join(directory, name), folder)
            parts = relative.split(os.sep)
            if parts[0] == 'guide':
                continue   # 手写教程，不归生成器管
            if (name.endswith('.md') or relative == os.path.join('.vitepress', 'sidebar.json')
                    or parts[0] in ('img', 'public')):
                files.add(relative)
    return files


def verify():
    with tempfile.TemporaryDirectory(prefix='zxm-arch-') as output:
        generate(output)
        expected = managed_files(output)
        actual = managed_files(PROJ)
        changed = []
        for relative in sorted(expected | actual):
            if relative not in expected or relative not in actual:
                changed.append(relative)
                continue
            with open(os.path.join(output, relative), 'rb') as fp:
                new = fp.read()
            with open(os.path.join(PROJ, relative), 'rb') as fp:
                old = fp.read()
            if new != old:
                changed.append(relative)
        for relative in changed:
            print('差异：%s' % relative.replace(os.sep, '/'))
        print('生成物差异文件：%d' % len(changed))
        return int(bool(changed))


def main():
    global problems
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    problems = 0
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--verify', action='store_true', help='临时生成并比对现有产物，不写 arch-src')
    args = parser.parse_args()
    try:
        if args.verify:
            result = verify()
        else:
            generate(PROJ)
            result = 0
        print('生成问题：%d' % problems)
        if problems and os.environ.get('ARCH_STRICT') == '1':
            raise SystemExit(1)
        return result
    except (OSError, UnicodeError, ValueError) as error:
        print('生成失败：%s' % error, file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())