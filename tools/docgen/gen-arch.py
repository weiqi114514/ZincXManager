#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""生成架构技术文档站点。

输入：tools/docgen/arch/*.md（正文源）、源码（协议表/命令表/模块表）
输出：docs/arch.php（外壳，带门禁）、docs/arch/data.php（数据，带门禁）、
      docs/arch/app.js、docs/arch/app.css、docs/arch/img/*.png（由 draw-arch-figs.py 产出）

表格一律从源码生成，不手抄。
"""
import html
import json
import os
import re

TOOLS = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(TOOLS))
MAIN = REPO
OFFICIAL = os.path.join(os.path.dirname(REPO), 'ZincXManager-Official')


class OfficialRepoMissing(ValueError):
    """官方仓缺失：官方端那部分表格会整段消失，不能静默继续。"""


def require_official():
    """确认官方仓存在，缺了报出路径与少掉的内容。"""
    if os.path.isdir(OFFICIAL):
        return
    raise OfficialRepoMissing(
        '缺官方仓：%s 不存在，因此少了官方端命令表（ZXMOS 的 Register 命令行）；'
        '补上该仓后重跑。' % OFFICIAL)

DOCS = os.path.join(MAIN, 'docs')
ARCH_OUT = os.path.join(DOCS, 'arch')
SRC = os.path.join(TOOLS, 'arch')

FIG_CAPTIONS = {
    '2-1': '连接拓扑：客户端连子服，子服连官方端与模组',
    '2-2': '一次完整链路：从客户端上线到玩家进服',
    '2-3': '五层职责与它的边界',
    '3-1': '包头十六字节与负载',
    '3-2': '会话加密握手与密钥派生',
}


def esc(text):
    return html.escape(text, quote=False)


def read(path):
    with open(path, 'r', encoding='utf-8') as fp:
        return fp.read()


# ---------------------------------------------------------------- 表格数据

END_RE = re.compile(
    r'([A-Za-z]+|服务端|客户端|对方|官方端)\s*→\s*([A-Za-z]+|服务端|客户端|对方|官方端)')
LOAD_RE = re.compile(r'负载\s*[=:：]?\s*(.{1,90})')
CTAG_RE = re.compile(r'&lt;c&gt;(.+?)&lt;/c&gt;')


TAG_RE = re.compile(
    r'</?(?:c|para|b|i|summary|remarks|list|item|code|see|example|returns|param|'
    r'typeparam|inheritdoc|br)\b[^>]*>', re.I)


def clean_doc(text):
    """剥 XML 标签但留下 <c> 里的内容，再把 <c> 标回成反引号好抽载荷。

    只剥已知的文档标签：像 <模式> 这种占位符是真内容，不能被当标签吃掉。
    """
    text = re.sub(r'<c>(.*?)</c>', r'`\1`', text, flags=re.S)
    text = re.sub(r'<see[^>]*>([^<]*)</see>', r'\1', text)
    text = re.sub(r'<see[^/]*/>', '', text)
    text = TAG_RE.sub('', text)
    return text.strip()


def pick_payload(text):
    """从注释里抽载荷结构：优先「负载 …」，再看 <c> 与引号里的带竖线/制表符片段。"""
    cands = []
    m = LOAD_RE.search(text)
    if m:
        cands.append(m.group(1))
    cands += re.findall(r'`([^`]+)`', text)
    cands += re.findall(r'"([^"]+)"', text)
    cands += re.findall(r'“([^”]+)”', text)
    for raw in cands:
        got = raw.strip().strip('`"“” ')
        if not got or not ('|' in got or '\\t' in got or '\t' in got
                           or LOAD_RE.match('负载 ' + got)):
            continue
        for stop in ('。', '；', '，', ';', ')', '）', '（', '(', '`', '\t'):
            idx = got.find(stop)
            if idx > 0:
                got = got[:idx]
        got = got.strip('` "“”.')
        got = re.sub(r'[，,]?\s*见\s*[:：]?\s*$', '', got).strip()
        if got in ('空', '（空）'):
            return '（空）'
        if '|' not in got and '\\t' not in got and len(got) > 18:
            continue          # 抽到的其实是说明句子，当抽不到
        if got:
            return got
    # 没写「负载」也没写带竖线的片段：只有冒号后是数据名词短语才算载荷，
    # 免得把「收到」「上线(握手)」这种说明当成载荷。
    tail = text.rsplit(':', 1)[-1].strip() if ':' in text else ''
    if tail and len(tail) <= 30 and re.search(
            r'公钥|密文|卡片|名称|编号|列表|内容|文本|路径|地址|版本|JSON|字段', tail):
        return tail
    return ''


def scan_protocol():
    path = os.path.join(MAIN, 'ZincXManagerShared', 'Network', 'Protocol.cs')
    rows = []
    pending = []
    for num, line in enumerate(read(path).splitlines(), 1):
        s = line.strip()
        if s.startswith('///'):
            pending.append(s.lstrip('/').strip())
            continue
        m = re.match(r'public\s+const\s+ushort\s+(\w+)\s*=\s*(\d+)\s*;', s)
        if m:
            name, value = m.group(1), int(m.group(2))
            inline = s[m.end():].strip()
            inline = inline.lstrip('/').strip()
            body = clean_doc(' '.join(pending))
            tail = clean_doc(inline) if inline else ''
            text = (body + ' ' + tail).strip()
            end = END_RE.search(text)
            direction = ''
            if end:
                direction = '%s → %s' % (end.group(1), end.group(2))
            meaning = re.sub(r'^(?:.*?→.*?:)?\s*', '', body) if body else ''
            meaning = meaning or text
            for stop in ('。', '负载'):
                idx = meaning.find(stop)
                if idx > 0:
                    meaning = meaning[:idx]
            # 下一条常量不继承上一条的文档块：/// 块只管紧随其后的那一个常量。
            pending = []
            rows.append({'code': value, 'name': name, 'meaning': meaning.strip(),
                         'direction': direction, 'payload': pick_payload(text),
                         'where': 'Protocol.cs:%d' % num,
                         'seg': '%02d' % (value // 1000)})
        elif s and not s.startswith('//'):
            pending = []
        else:
            # 空行、普通 // 分节注释：文档块到此结束，不能留给下一个常量。
            pending = []
    return rows


REGISTER_RE = re.compile(r'Register\(\s*"([^"]+)"')


def scan_commands():
    require_official()
    roots = [
        ('ZXMS 子服务端', os.path.join(MAIN, 'ZincXManagerServer', 'Command'), 'ZincXManagerServer'),
        ('ZXMOS 官方服务端', os.path.join(OFFICIAL, 'ZincXManagerOServer', 'Command'), 'ZincXManagerOServer'),
        ('ZXMChat 聊天宿主', os.path.join(MAIN, 'ZincXManagerChat'), 'ZincXManagerChat'),
    ]
    rows = []
    for program, root, prefix in roots:
        if not os.path.isdir(root):
            continue
        for base, dirs, files in os.walk(root):
            dirs[:] = [d for d in dirs if d not in ('bin', 'obj')]
            for name in sorted(files):
                if not name.endswith('.cs'):
                    continue
                full = os.path.join(base, name)
                rel = os.path.relpath(full, MAIN if program != 'ZXMOS 官方服务端' else OFFICIAL)
                rel = rel.replace('\\', '/')
                for num, line in enumerate(read(full).splitlines(), 1):
                    m = REGISTER_RE.search(line)
                    if m:
                        rows.append({'program': program, 'name': m.group(1),
                                     'where': '%s:%d' % (rel, num)})
    return rows


def scan_modules():
    path = os.path.join(MAIN, 'ZincXManagerShared', 'Modules', 'ModuleCatalog.cs')
    text = read(path)
    ids = dict(re.findall(r'public const string (\w+)\s*=\s*"([^"]+)"',
                          read(os.path.join(MAIN, 'ZincXManagerShared', 'Modules', 'ModuleIds.cs'))))
    const_titles = dict(re.findall(r'\bpublic const string (\w+)\s*=\s*"([^"]+)"', text))
    rows = []
    for m in re.finditer(r'new\s*\(\s*ModuleIds\.(\w+)\s*,\s*"([^"]+)"([^)]*)\)', text):
        const, title, tail = m.group(1), m.group(2), m.group(3)
        parent = re.search(r'ModuleIds\.(\w+)', tail)
        rows.append({
            'const': const,
            'id': ids.get(const, const_titles.get(const, '')),
            'title': title,
            'parent': ids.get(parent.group(1), parent.group(1)) if parent else '',
            'defaultOn': not re.search(r'DefaultOn\s*:\s*false', tail),
            'locked': bool(re.search(r'Locked\s*:\s*true', tail)),
        })
    return rows


def table_protocol():
    rows = scan_protocol()
    out = ['<table class="tbl"><thead><tr>',
           '<th>码</th><th>常量</th><th>发 → 收</th><th>载荷结构</th><th>含义</th>'
           '<th>定义位置</th></tr></thead><tbody>']
    for r in rows:
        out.append('<tr><td class="mono">%04d</td><td class="mono">%s</td>'
                   '<td class="mono">%s</td><td class="mono">%s</td><td>%s</td>'
                   '<td class="mono muted">%s</td></tr>'
                   % (r['code'], esc(r['name']), esc(r['direction']),
                      esc(r['payload']), esc(r['meaning']), esc(r['where'])))
    out.append('</tbody></table>')
    miss_dir = [r for r in rows if not r['direction']]
    miss_pay = [r for r in rows if not r['payload']]
    out.append('<p class="note">共 %d 条，全部取自 Protocol.cs；'
               '「发 → 收」缺 %d 条、「载荷结构」缺 %d 条（源码注释没写，留空）。</p>'
               % (len(rows), len(miss_dir), len(miss_pay)))
    return '\n'.join(out)


def table_commands():
    rows = scan_commands()
    out = ['<table class="tbl"><thead><tr>',
           '<th>程序</th><th>命令</th><th>定义位置</th></tr></thead><tbody>']
    for r in rows:
        out.append('<tr><td>%s</td><td class="mono">%s</td><td class="mono muted">%s</td></tr>'
                   % (esc(r['program']), esc(r['name']), esc(r['where'])))
    out.append('</tbody></table>')
    out.append('<p class="note">共 %d 条，按源码里的注册语句抽取。</p>' % len(rows))
    return '\n'.join(out)


def table_modules():
    rows = scan_modules()
    out = ['<table class="tbl"><thead><tr><th>编号</th><th>标题</th><th>上级</th>'
           '<th>默认</th><th>锁定</th></tr></thead><tbody>']
    for r in rows:
        out.append('<tr><td class="mono">%s</td><td>%s</td><td class="mono muted">%s</td>'
                   '<td>%s</td><td>%s</td></tr>'
                   % (esc(r['id']), esc(r['title']), esc(r['parent'] or '—'),
                      '开' if r['defaultOn'] else '关', '是' if r['locked'] else ''))
    out.append('</tbody></table>')
    out.append('<p class="note">共 %d 条，取自 ModuleCatalog.cs。</p>' % len(rows))
    return '\n'.join(out)


TABLES = {'protocol': table_protocol, 'commands': table_commands, 'modules': table_modules}


# ---------------------------------------------------------------- Markdown

def inline(text):
    text = re.sub(r'`([^`]+)`', r'<code>\1</code>', text)
    text = re.sub(r'\*\*([^*]+)\*\*', r'<strong>\1</strong>', text)
    return text


def render_md(md):
    """把一章的 Markdown 渲染成 HTML 片段（不含 h1）。"""
    lines = md.splitlines()
    out = []
    i = 0
    while i < len(lines):
        line = lines[i]
        s = line.strip()
        if not s:
            i += 1
            continue
        if s.startswith('### ') or s.startswith('## ') or s.startswith('# '):
            i += 1
            continue                     # 标题由路由层输出
        fig = re.fullmatch(r'\{\{FIG:([\d-]+)\}\}', s)
        if fig:
            key = fig.group(1)
            cap = FIG_CAPTIONS.get(key, '')
            out.append('<figure><img src="arch/img/fig-%s.png" alt="%s">'
                       '<figcaption>图 %s %s</figcaption></figure>'
                       % (key, esc(cap), key, esc(cap)))
            i += 1
            continue
        tbl = re.fullmatch(r'\{\{TABLE:(\w+)\}\}', s)
        if tbl:
            name = tbl.group(1)
            if name not in TABLES:
                raise SystemExit('未知表格占位: ' + name)
            out.append(TABLES[name]())
            i += 1
            continue
        if s.startswith('|') and i + 1 < len(lines) and set(lines[i + 1].strip()) <= set('|- '):
            head = [c.strip() for c in s.strip('|').split('|')]
            i += 2
            body = []
            while i < len(lines) and lines[i].strip().startswith('|'):
                body.append([c.strip() for c in lines[i].strip().strip('|').split('|')])
                i += 1
            out.append('<table class="tbl"><thead><tr>' +
                       ''.join('<th>%s</th>' % inline(esc(c)) for c in head) +
                       '</tr></thead><tbody>')
            for row in body:
                out.append('<tr>' + ''.join('<td>%s</td>' % inline(esc(c)) for c in row) + '</tr>')
            out.append('</tbody></table>')
            continue
        if s.startswith('- '):
            items = []
            while i < len(lines) and lines[i].strip().startswith('- '):
                items.append(lines[i].strip()[2:])
                i += 1
            out.append('<ul>' + ''.join('<li>%s</li>' % inline(esc(x)) for x in items) + '</ul>')
            continue
        buf = []
        while i < len(lines) and lines[i].strip() and not lines[i].strip().startswith(
                ('|', '- ', '#', '{{')):
            buf.append(lines[i].strip())
            i += 1
        out.append('<p>%s</p>' % inline(esc(''.join(buf))))
    return '\n'.join(out)


def build():
    files = sorted(f for f in os.listdir(SRC) if f.endswith('.md'))
    tree = []
    pages = {}
    for name in files:
        md = read(os.path.join(SRC, name))
        m = re.match(r'#\s+(.+?)\s*$', md.splitlines()[0])
        if not m:
            raise SystemExit('%s 第一行必须是 # 章标题' % name)
        chapter_title = m.group(1)
        cm = re.match(r'第\s*(\d+)\s*章', chapter_title)
        if not cm:
            raise SystemExit('%s 章标题要写成「第 N 章 标题」' % name)
        cnum = int(cm.group(1))
        body = md.split('\n', 1)[1]

        parts = re.split(r'^## ', body, flags=re.M)
        node = {'num': cnum, 'title': chapter_title, 'pages': []}
        for part in parts[1:]:
            head, _, rest = part.partition('\n')
            pm = re.match(r'(\d+\.\d+)\s+(.+)', head.strip())
            if not pm:
                raise SystemExit('%s 里有无法识别的 ## 标题: %s' % (name, head[:40]))
            pid, ptitle = pm.group(1), pm.group(2)
            sub = re.split(r'^### ', rest, flags=re.M)
            intro = render_md(sub[0])
            items = []
            for chunk in sub[1:]:
                ihead, _, irest = chunk.partition('\n')
                im = re.match(r'(\d+\.\d+\.\d+)\s+(.+)', ihead.strip())
                if not im:
                    raise SystemExit('%s 里有无法识别的 ### 标题: %s' % (name, ihead[:40]))
                items.append({'id': im.group(1), 'title': im.group(2),
                              'html': render_md(irest)})
            if not items:
                raise SystemExit('%s 里 %s 没有条目' % (name, pid))
            pages[pid] = {'id': pid, 'chapter': cnum, 'title': ptitle,
                          'intro': intro, 'items': items}
            node['pages'].append({'id': pid, 'title': ptitle,
                                  'items': [{'id': x['id'], 'title': x['title']} for x in items]})
        tree.append(node)

    data = {
        'meta': {
            'title': 'ZincXManager 架构技术文档',
            'version': read_version(),
            'chapters': len(tree),
            'pages': len(pages),
            'items': sum(len(p['items']) for p in pages.values()),
            'protocols': len(scan_protocol()),
            'commands': len(scan_commands()),
            'modules': len(scan_modules()),
        },
        'tree': tree,
        'pages': pages,
    }
    return data


def read_version():
    path = os.path.join(MAIN, 'ZincXManagerShared', 'ZincXManagerShared.csproj')
    m = re.search(r'<InformationalVersion>([^<]+)<', read(path))
    return m.group(1).strip() if m else ''


PHP_HEAD = ("<?php\n"
            "require __DIR__ . '/auth.php';\n"
            "zxm_require();\n"
            "header('Content-Type: application/json; charset=utf-8');\n"
            "echo <<<'ZXMDOC'\n")


def emit():
    data = build()
    payload = json.dumps(data, ensure_ascii=False, separators=(',', ':'))
    if '\nZXMDOC' in payload:
        raise SystemExit('数据里出现了 nowdoc 终止符，得换一个')

    os.makedirs(ARCH_OUT, exist_ok=True)
    with open(os.path.join(ARCH_OUT, 'data.php'), 'w', encoding='utf-8', newline='\n') as fp:
        fp.write(PHP_HEAD + payload + '\nZXMDOC;\n')

    for name in ('app.js', 'app.css'):
        with open(os.path.join(SRC, name), 'r', encoding='utf-8') as src, \
                open(os.path.join(ARCH_OUT, name), 'w', encoding='utf-8', newline='\n') as dst:
            dst.write(src.read())

    shell = read(os.path.join(SRC, 'arch-shell.php'))
    with open(os.path.join(DOCS, 'arch.php'), 'w', encoding='utf-8', newline='\n') as fp:
        fp.write(shell)

    m = data['meta']
    print('章节 %d / 节 %d / 条目 %d' % (m['chapters'], m['pages'], m['items']))
    print('协议 %d 条 · 命令 %d 条 · 模块 %d 条' % (m['protocols'], m['commands'], m['modules']))
    print('data.php %.1f KB' % (os.path.getsize(os.path.join(ARCH_OUT, 'data.php')) / 1024))
    print('docs/arch.php %.1f KB' % (os.path.getsize(os.path.join(DOCS, 'arch.php')) / 1024))


if __name__ == '__main__':
    # 退役：旧 PHP 文档站已随 docs/ 下线，arch.php 与 arch/data.php 不再有页面加载。
    # 表格扫描函数仍被 prep_arch_md.py import 使用，护栏只拦直接执行。
    raise SystemExit(
        'gen-arch.py 已退役：不再生成 docs/arch.php 与 docs/arch/data.php。\n'
        '架构文档改由 prep_arch_md.py + npm run docs:build 生成到 ZXMWeb/arch。')