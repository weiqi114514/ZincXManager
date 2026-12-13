#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""检查架构文档的侧栏、锚点、编码与生成来源。"""
import argparse
import glob
import html
import json
import os
import posixpath
import re
import sys
from urllib.parse import unquote, urlsplit

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
PROJ = os.path.join(HERE, 'arch-src')
SITE = os.path.join(ROOT, 'ZXMWeb', 'arch')
EXPECTED_KEYS = {'/zxms/', '/zxmc/', '/zxmm/', '/plugins/'}
# 手写页：不经 prep_arch_md.py 生成，也就没有来源标记。生成器同样跳过这些目录（见其 managed_files）。
HANDWRITTEN_DIRS = {'guide'}
MARKER_RE = re.compile(r'<!-- generated from ([^\r\n]+?)；手改无效，重跑 prep_arch_md\.py 覆盖 -->\s*\Z')
LINK_RE = re.compile(r'\]\(\s*(?:<([^>\n]+)>|([^\s)]+))(?:\s+[^)]*)?\)')
REFRESH_RE = re.compile(r'<meta\b(?=[^>]*http-equiv\s*=\s*[\'\"]refresh[\'\"])[^>]*\bcontent\s*=\s*[\'\"]\s*\d+\s*;\s*url=([^\'\"]+)[\'\"]', re.I)


def markdown_files():
    for directory, dirs, names in os.walk(PROJ):
        dirs[:] = [d for d in dirs if d not in
                   ('node_modules', '.vitepress', '.git', '__pycache__', 'public', 'img')]
        for name in sorted(names):
            if name.endswith('.md'):
                yield os.path.join(directory, name)


def handwritten(relative):
    parts = relative.split('/')
    return len(parts) > 1 and parts[0] in HANDWRITTEN_DIRS


def source_exists(source):
    path = os.path.abspath(os.path.join(ROOT, source.replace('/', os.sep)))
    return os.path.commonpath((ROOT, path)) == ROOT and os.path.isfile(path)


def site_base():
    with open(os.path.join(PROJ, '.vitepress', 'config.mts'), encoding='utf-8') as fp:
        match = re.search(r'^\s*base:\s*(?:process\.env\.ARCH_BASE\s*\|\|\s*)?[\'\"]([^\'\"]+)[\'\"]', fp.read(), re.M)
    if not match:
        raise ValueError('config.mts 缺 base 默认值。')
    return (os.environ.get('ARCH_BASE') or match.group(1)).rstrip('/') + '/'


def built_file(relative):
    relative = posixpath.normpath(relative)
    if relative == '..' or relative.startswith('../') or relative.startswith('/'):
        return None
    if relative.endswith('.md'):
        relative = relative[:-3] + '.html'
    elif relative == '.':
        relative = 'index.html'
    elif not posixpath.splitext(relative)[1]:
        relative += '/index.html' if os.path.isdir(os.path.join(PROJ, relative)) else '.html'
    return os.path.join(SITE, *relative.split('/'))


def main():
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--allow-missing-site', action='store_true', help='构建目录缺失时跳过产物检查')
    args = parser.parse_args()
    errors = []
    counts = dict(entries=0, linked=0, bare=0, deadlink=0, badanchor=0, pages=0,
                  bom=0, redirects=0, relative=0, malformed=0)
    anchors = {}
    links = []
    for path in markdown_files():
        relative = os.path.relpath(path, PROJ).replace(os.sep, '/')
        with open(path, 'rb') as fp:
            data = fp.read()
        if data.startswith(b'\xef\xbb\xbf'):
            counts['bom'] += 1
            errors.append('BOM：' + relative)
        try:
            text = data.decode('utf-8')
        except UnicodeDecodeError:
            errors.append('非 UTF-8：' + relative)
            continue
        anchors['/' + relative[:-3]] = set(re.findall(r'\{#(s-[\w-]+)\}', text))
        malformed = text.count('</a>](')
        counts['malformed'] += malformed
        if malformed:
            errors.append('链接嵌套损坏：%s（%d 处）' % (relative, malformed))
        marker = MARKER_RE.search(text)
        if not marker:
            if not handwritten(relative):
                errors.append('缺生成来源：' + relative)
        elif not source_exists(marker.group(1)):
            errors.append('生成来源不存在：%s → %s' % (relative, marker.group(1)))
        prose = re.sub(r'(`{3,}|~{3,})[^\n]*\n.*?\n\1[^\n]*', '', text, flags=re.S)
        prose = re.sub(r'`[^`\n]*`', '', prose)
        links.extend((relative, match.group(1) or match.group(2))
                     for match in LINK_RE.finditer(prose))
    try:
        with open(os.path.join(PROJ, '.vitepress', 'sidebar.json'), encoding='utf-8') as fp:
            sidebar = json.load(fp)
    except (OSError, UnicodeError, ValueError) as error:
        errors.append('侧栏读取失败：%s' % error)
        sidebar = None
    if isinstance(sidebar, dict):
        # 必备分组一个不能少；额外分组允许存在（如手写教程 /guide/），但不能是空组。
        missing = sorted(EXPECTED_KEYS - set(sidebar))
        if missing:
            errors.append('侧栏缺分组：' + ' '.join(missing))
        for key, nodes in sidebar.items():
            if isinstance(nodes, list) and not nodes:
                errors.append('侧栏分组为空：%s' % key)
    elif sidebar is not None:
        errors.append('侧栏必须为对象。')

    def visit(nodes, depth=0):
        if not isinstance(nodes, list):
            errors.append('侧栏节点列表格式错误。')
            return
        for node in nodes:
            counts['entries'] += 1
            if not isinstance(node, dict):
                counts['bare'] += 1
                errors.append('侧栏节点格式错误。')
                continue
            link = node.get('link')
            if depth == 0:
                if 'link' in node:
                    errors.append('组节点含链接：%s' % node.get('text', ''))
            elif not isinstance(link, str) or not link.strip():
                counts['bare'] += 1
                errors.append('无链接：%s' % node.get('text', ''))
            else:
                counts['linked'] += 1
                parsed = urlsplit(link)
                path = unquote(parsed.path)
                if path.endswith('.html'):
                    path = path[:-5]
                if path.endswith('/'):
                    path += 'index'
                if parsed.scheme or parsed.netloc or path not in anchors:
                    counts['deadlink'] += 1
                    errors.append('页面不存在：' + link)
                elif parsed.fragment.startswith('s-') and unquote(parsed.fragment) not in anchors[path]:
                    counts['badanchor'] += 1
                    errors.append('锚点不存在：' + link)
            if 'items' in node:
                visit(node['items'], depth + 1)

    if isinstance(sidebar, dict):
        for nodes in sidebar.values():
            visit(nodes)
    elif isinstance(sidebar, list):
        visit(sidebar)
    if os.path.isdir(SITE):
        counts['pages'] = sum(name.endswith('.html') for _, _, files in os.walk(SITE) for name in files)
        if not counts['pages']:
            errors.append('构建目录没有 HTML 页面。')
        base = site_base()
        for path in sorted(glob.glob(os.path.join(PROJ, 'public', '0[0-9]-*.html'))):
            name = os.path.basename(path)
            with open(path, encoding='utf-8') as fp:
                match = REFRESH_RE.search(fp.read())
            if not match:
                errors.append('跳转桩缺 meta refresh：' + name)
                continue
            target = html.unescape(match.group(1).strip())
            parsed = urlsplit(target)
            route = unquote(parsed.path)
            if parsed.scheme or parsed.netloc or not route.startswith(base):
                errors.append('跳转桩 base 不符：%s → %s' % (name, target))
                continue
            destination = built_file(route[len(base):])
            counts['redirects'] += 1
            if not destination or not os.path.isfile(destination):
                counts['deadlink'] += 1
                errors.append('跳转目标不存在：%s → %s' % (name, target))
        for source, link in links:
            parsed = urlsplit(html.unescape(link))
            route = unquote(parsed.path)
            if parsed.scheme or parsed.netloc or not route or route.startswith('/'):
                continue
            relative = posixpath.join(posixpath.dirname(source), route)
            destination = built_file(relative)
            counts['relative'] += 1
            if not destination or not os.path.isfile(destination):
                counts['deadlink'] += 1
                errors.append('相对链接目标不存在：%s → %s' % (source, link))
    elif args.allow_missing_site:
        print('构建页数跳过：%s 不存在。' % SITE)
    else:
        errors.append('构建目录不存在：%s' % SITE)
    for error in errors:
        print(error)
    print(' '.join('%s=%d' % (key, value) for key, value in counts.items()))
    return int(bool(errors))


if __name__ == '__main__':
    try:
        sys.exit(main())
    except (OSError, UnicodeError, ValueError) as error:
        print('检查失败：%s' % error, file=sys.stderr)
        sys.exit(1)
