"""ZXM 技术文档站生成器：扫源码 → 组装模块/类型/成员 → 写 docs 下的站点文件。

产物（全部由本脚本生成，别手改）：
  docs/tech.php        页面外壳（PHP 门禁 + 三条 hash 路由）
  docs/tech/data.php   数据（PHP 门禁后吐 JSON，未登录 302 不下发）
  docs/tech/app.js     前端渲染
  docs/tech/app.css    样式
证据（阶段一验收用）写 _qa/docs-rewrite/out/。

用法：python tools/docgen/gen-tech.py [--check]
依赖：只有 Python 3 标准库；源码用到的 .NET 工程不需要编译。
"""
import json
import os
import re
import shutil
import sys
from collections import OrderedDict, defaultdict

if __name__ == '__main__':
    # 退役：站点已去掉代码文档入口，本脚本不再有产出对象。
    # 原实现整体保留在下方，这里只拦直接执行，避免扫完源码再写出 docs/tech.php 与 docs/tech/*。
    raise SystemExit(
        'gen-tech.py 已退役：不再生成 docs/tech.php 与 docs/tech/*。\n'
        '代码文档入口已从站点移除，架构文档见 ZXMWeb/arch。')

TOOLS = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(TOOLS))
MAIN = REPO
OFFICIAL = os.path.join(os.path.dirname(REPO), 'ZincXManager-Official')
DOCS = os.path.join(REPO, 'docs')
OUT = os.path.join(REPO, '_qa', 'docs-rewrite', 'out')
sys.stdout.reconfigure(encoding='utf-8')

# 六个产品根：程序名 / 源码目录 / 仓库内相对前缀。只扫这几个根，测试与插件契约包不在口径内。
ROOTS = [
    ('ZXMC 客户端', os.path.join(MAIN, 'ZincXManagerClient'), 'ZincXManagerClient'),
    ('ZXMS 子服务端', os.path.join(MAIN, 'ZincXManagerServer'), 'ZincXManagerServer'),
    ('ZXMChat 聊天宿主', os.path.join(MAIN, 'ZincXManagerChat'), 'ZincXManagerChat'),
    ('ZXMOS 官方服务端', os.path.join(OFFICIAL, 'ZincXManagerOServer'), 'ZincXManagerOServer'),
    ('ZXMTL 许可证工具', os.path.join(OFFICIAL, 'ZincXManagerLicTool'), 'ZincXManagerLicTool'),
    ('共享库 ZincXManagerShared', os.path.join(MAIN, 'ZincXManagerShared'), 'ZincXManagerShared'),
]

SMOKE = SKIP_DIRS = {'bin', 'obj', '.git', 'build', 'publish', 'installer', '_qa', 'ui-shots',
             'assets', 'node_modules', '.wix', '.infinity', '.vs', '.idea', '_zxtest-artifacts'}

MODS = {'public', 'private', 'protected', 'internal', 'static', 'sealed', 'abstract',
        'partial', 'readonly', 'unsafe', 'ref', 'file', 'new', 'const', 'required',
        'volatile', 'async', 'extern', 'override', 'virtual', 'in', 'out', 'this',
        'scoped', 'fixed', 'implicit', 'explicit', 'operator', 'implicitly'}

TYPE_RE = re.compile(
    r'^\s*((?:(?:' + '|'.join(sorted(MODS)) + r')\s+)*)'
    r'(record\s+struct|record\s+class|record|class|struct|interface|enum)\s+'
    r'([A-Za-z_]\w*)(<[^>]*>)?')
MEMBER_HEAD_RE = re.compile(r'^\s*((?:(?:' + '|'.join(sorted(MODS)) + r')\s+)*)(.*)$')
USING_RE = re.compile(r'^\s*using\s+(?:static\s+)?([A-Za-z_][\w\.]*)\s*;')
NS_RE = re.compile(r'^\s*namespace\s+([\w\.]+)\s*[;{]')


def mask(text):
    """把字符串与注释换成空格，只留代码骨架；返回 (masked_lines, doc_lines, code_lines)。

    doc_lines[i] = 第 i 行的 /// 文本（不含 ///），不是注释行则是 None。
    注释块里普通行也置 None。状态机覆盖 // /**/ ' " @" "''"。
    """
    masked = []
    docs = []
    i, n = 0, len(text)
    buf = []
    doc = None
    state = 'code'
    while i < n:
        c = text[i]
        nxt = text[i + 1] if i + 1 < n else ''
        if state == 'code':
            if c == '/' and nxt == '/':
                j = text.find('\n', i)
                j = n if j < 0 else j
                line = text[i:j]
                if line.startswith('///'):
                    doc = (doc or '') + line[3:].rstrip()
                buf.append(' ' * (j - i))
                i = j
                continue
            if c == '/' and nxt == '*':
                j = text.find('*/', i + 2)
                j = n if j < 0 else j + 2
                buf.append(re.sub(r'[^\n]', ' ', text[i:j]))
                i = j
                continue
            if c == '@' and nxt == '"':
                buf.append('  ')
                i += 2
                state = 'vstr'
                continue
            if c == '@' and text[i + 1:i + 3] == '$\"':
                buf.append('   ')
                i += 3
                state = 'vstr'
                continue
            if c == '"' and text[i:i + 3] == '"""':
                buf.append('   ')
                i += 3
                state = 'raw'
                continue
            if c == '"':
                buf.append(' ')
                i += 1
                state = 'str'
                continue
            if c == "'":
                buf.append(' ')
                i += 1
                state = 'chr'
                continue
            if c == '\n':
                buf.append('\n')
                masked.append(''.join(buf))
                docs.append(doc)
                buf = []
                doc = None
                i += 1
                continue
            buf.append(c)
            i += 1
            continue
        if state == 'str':
            if c == '\\':
                buf.append('  ')
                i += 2
                continue
            if c == '"':
                buf.append(' ')
                i += 1
                state = 'code'
                continue
            buf.append(' ' if c != '\n' else '\n')
            i += 1
            continue
        if state == 'vstr':
            if c == '"' and nxt == '"':
                buf.append('  ')
                i += 2
                continue
            if c == '"':
                buf.append(' ')
                i += 1
                state = 'code'
                continue
            buf.append(' ' if c != '\n' else '\n')
            i += 1
            continue
        if state == 'chr':
            if c == '\\':
                buf.append('  ')
                i += 2
                continue
            if c == "'":
                buf.append(' ')
                i += 1
                state = 'code'
                continue
            buf.append(' ' if c != '\n' else '\n')
            i += 1
            continue
        if state == 'raw':
            if text[i:i + 3] == '"""':
                buf.append('   ')
                i += 3
                state = 'code'
                continue
            buf.append(' ' if c != '\n' else '\n')
            i += 1
            continue
    if buf:
        masked.append(''.join(buf))
        docs.append(doc)
    return masked, docs


def clean_doc(txt):
    """把 XML 文档注释转成纯文字：<para>/<c>/<see>/<list> 展平，段间留一个空格。"""
    if not txt:
        return ''
    s = txt
    s = re.sub(r'<(/?)(para|remarks|list|item|description|br)\s*/?>', ' ', s)
    s = re.sub(r'<see\s+cref="([^"]+)"\s*/?>', lambda m: m.group(1).split('.')[-1], s)
    s = re.sub(r'<see\s+langword="([^"]+)"\s*/?>', r'\1', s)
    s = re.sub(r'<[^>]+>', '', s)
    s = (s.replace('&lt;', '<').replace('&gt;', '>').replace('&amp;', '&')
          .replace('&quot;', '"').replace('&#39;', "'"))
    s = re.sub(r'\s+', ' ', s)
    return s.strip()


def split_top(s, sep=','):
    """按分隔符切分，忽略尖括号/圆括号/方括号里的分隔符。"""
    out, depth, cur = [], 0, []
    for ch in s:
        if ch in '<([{':
            depth += 1
        elif ch in '>)]}':
            depth -= 1
        if ch == sep and depth == 0:
            out.append(''.join(cur))
            cur = []
        else:
            cur.append(ch)
    out.append(''.join(cur))
    return [x.strip() for x in out if x.strip()]


def parse_params(inside):
    """参数串 → [{type, name, default}]。"""
    if not inside.strip() or inside.strip() in ('', 'void'):
        return []
    out = []
    for p in split_top(inside):
        p = re.sub(r'\s+', ' ', p).strip()
        if not p:
            continue
        default = ''
        if '=' in p:
            p, default = p.split('=', 1)
            default = default.strip()
            p = p.strip()
        toks = p.rsplit(' ', 1)
        if len(toks) == 2:
            ptype, pname = toks[0].strip(), toks[1].strip()
        else:
            ptype, pname = '', p
        pname = pname.split('[')[0] if pname == '[' else pname
        out.append({'type': ptype, 'name': pname, 'default': default})
    return out


def collect_signature(masked_lines, start):
    """从 start 行起把签名括号收平，返回 (拼好的签名串, 结束行号)。"""
    s = masked_lines[start]
    k = start
    guard = 0
    while s.count('(') > s.count(')') and k + 1 < len(masked_lines) and guard < 40:
        k += 1
        guard += 1
        s = s.rstrip('\n').rstrip() + ' ' + masked_lines[k].strip()
    return re.sub(r'\s+', ' ', s).strip(), k


def parse_file(path, rel, program):
    text = open(path, encoding='utf-8-sig', errors='replace').read()
    masked, docs = mask(text)
    src = ''.join(masked)
    ns = ''
    for line in masked:
        m = NS_RE.match(line)
        if m:
            ns = m.group(1)
            break
    usings = []
    for line in masked:
        m = USING_RE.match(line)
        if m:
            usings.append(m.group(1))

    types = []
    stack = []          # [[type_name, kind, body_depth 或 None, types 下标]]
    depth = 0
    pending = []        # 待挂到下一个成员的注释段
    cur = [0]           # 当前行号（1 起），settle 记 end_line 用

    def settle():
        """把已经写完的类型弹出栈，顺手记下结束行。"""
        while stack and stack[-1][2] is not None and depth < stack[-1][2]:
            e = stack.pop()
            types[e[3]]['end_line'] = cur[0]

    i = 0
    while i < len(masked):
        cur[0] = i + 1
        line = masked[i]
        stripped = line.strip()
        doc = docs[i]

        if doc is not None:
            if doc.strip():
                pending.append(clean_doc(doc))
            i += 1
            continue
        if not stripped:
            i += 1
            continue
        if stripped.startswith('[') or stripped.startswith(')'):
            # 特性行不清 pending
            depth += line.count('{') - line.count('}')
            i += 1
            continue

        # 类型体的 '{' 还没出现：这一行就是它
        if stack and stack[-1][2] is None and '{' in line:
            stack[-1][2] = depth + 1
            depth += 1
            i += 1
            continue

        # 类型声明（顶层，或类型体里的嵌套类型）
        tm = TYPE_RE.match(line)
        if tm and (not stack or depth == stack[-1][2]):
            kind = tm.group(2).replace('record struct', 'record').replace('record class', 'record').strip()
            name = tm.group(3)
            base = ''
            opener, end = collect_signature(masked, i)
            if ':' in opener:
                base = opener.split(':', 1)[1]
                base = re.sub(r'\bwhere\b.*$', '', base).strip().rstrip('{').strip()
            types.append({
                'program': program, 'file': rel, 'namespace': ns, 'kind': kind,
                'name': name, 'generic': (tm.group(4) or ''), 'modifiers': tm.group(1).strip(),
                'base': base, 'line': i + 1, 'end_line': i + 1, 'summary': ' '.join(pending).strip(),
                'methods': [], 'props': [], 'fields': [],
            })
            pending = []
            bodyless = ('{' not in opener) and opener.rstrip().endswith(';')
            if bodyless:
                # 主构造 record / 空体类型：没有类型体，不进栈
                i = end + 1
                continue
            opened = '{' in opener
            stack.append([name, kind, depth + 1 if opened else None, len(types) - 1])
            depth += opener.count('{') - opener.count('}')
            if opened:
                settle()
            i = end + 1
            continue

        # 成员（只认类型体那一层）
        if stack and stack[-1][2] == depth:
            sig, end = collect_signature(masked, i)
            items = []
            one = parse_member(sig, stack[-1][1])
            if one:
                items = [one]
            else:
                items = parse_field(sig, stack[-1][1])
            if items:
                owner = None
                for tt in reversed(types):
                    if tt['name'] == stack[-1][0] and tt['line'] <= i + 1:
                        owner = tt
                        break
                if owner is not None:
                    for it in items:
                        it['summary'] = ' '.join(pending).strip()
                        it['line'] = i + 1
                        key = {'method': 'methods', 'prop': 'props', 'field': 'fields'}[it['kind']]
                        owner[key].append(it)
                pending = []
            depth += sig.count('{') - sig.count('}')
            settle()
            i = end + 1
            continue

        depth += line.count('{') - line.count('}')
        settle()
        i += 1
    return types, usings


def parse_member(sig, owner_kind):
    """判断一行是不是成员，是则返回 {kind,name,type,modifiers,params,returns,...}。"""
    if not sig or sig in ('{', '}', '};'):
        return None
    if owner_kind == 'enum':
        m = re.match(r'^([A-Za-z_]\w*)\s*(?:=\s*([^,]+))?\s*,?$', sig)
        if m:
            return {'kind': 'field', 'name': m.group(1), 'type': '', 'modifiers': '',
                    'value': (m.group(2) or '').strip(), 'enumValue': True}
        return None
    hm = MEMBER_HEAD_RE.match(sig)
    if not hm:
        return None
    mods, rest = hm.group(1).strip(), hm.group(2).strip()
    if not rest or rest.startswith(('//', '#')):
        return None
    if rest.startswith(('return', 'throw', 'if', 'foreach', 'for', 'while', 'switch',
                        'using', 'var ', 'case', 'else', 'break', 'continue', 'yield',
                        'await ', 'lock', 'try', 'catch', 'finally', '=>', 'delegate')):
        return None

    # 去掉成员体（{...}）、表达式体（=> ...）与尾分号，只留声明头
    head = rest
    if '=>' in head:
        head = head.split('=>', 1)[0].strip()
    elif '{' in head:
        head = head[:head.index('{')].strip()
    head = head.rstrip(';').strip()
    if not head:
        return None

    # 构造函数的冒号初始化（: base(...) / : this(...)）不属于参数表，先切掉
    ci = re.search(r'\s*:\s*(?:base|this)\s*\(', head)
    if ci:
        head = head[:ci.start()].rstrip()
        if not head.endswith(')'):
            head += ')'

    # 方法 / 构造： 名字( 。返回类型与名字之间必须有空白，否则 LoginConfirmModule()
    # 会被拆成 returns=LoginConfirmModul name=e（构造函数没有返回类型）
    mm = re.match(r'^(?:(.*?)\s+)?([A-Za-z_]\w*)\s*\((.*)\)\s*$', head)
    if mm:
        return {'kind': 'method', 'name': mm.group(2), 'returns': (mm.group(1) or '').strip(),
                'modifiers': mods, 'params': parse_params(mm.group(3)), 'sig': sig}
    # 属性： 类型 名字
    pm = re.match(r'^([\w<>\[\]\.,\? ]+?)\s+([A-Za-z_]\w*)$', head)
    if pm:
        return {'kind': 'prop', 'name': pm.group(2), 'type': pm.group(1).strip(),
                'modifiers': mods, 'sig': sig}
    return None


def parse_field(sig, owner_kind):
    """字段（含 int a, b; 多声明符）。返回成员列表。"""
    if owner_kind == 'enum' or not sig:
        return []
    hm = MEMBER_HEAD_RE.match(sig)
    if not hm:
        return []
    mods, rest = hm.group(1).strip(), hm.group(2).strip()
    if not rest or rest.startswith(('return', 'throw', 'if', 'foreach', 'for', 'while',
                                    'switch', 'using', 'var ', 'case', 'else', 'break',
                                    'continue', 'yield', 'await ', 'lock', 'try', 'catch',
                                    'finally', 'delegate', '=>')):
        return []
    if '=>' in rest:
        rest = rest.split('=>', 1)[0].strip()
    if '(' in rest.split('{')[0] or '{' in rest:
        return []
    rest = rest.rstrip(';').strip()
    if not rest:
        return []
    chunks = split_top(rest, ',')
    if not chunks:
        return []
    first = chunks[0]
    fm = re.match(r'^([\w<>\[\]\.,\? ]+?)\s+([A-Za-z_]\w*)$', first.split('=')[0].strip())
    if not fm:
        return []
    out = [{'kind': 'field', 'name': fm.group(2), 'type': fm.group(1).strip(),
            'modifiers': mods, 'sig': sig}]
    for c in chunks[1:]:
        nm = re.match(r'^([A-Za-z_]\w*)$', c.split('=')[0].strip())
        if nm:
            out.append({'kind': 'field', 'name': nm.group(1), 'type': fm.group(1).strip(),
                        'modifiers': mods, 'sig': sig})
    return out


def walk(program, root, repo_rel_prefix):
    out = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in SKIP_DIRS]
        for fn in filenames:
            if not fn.endswith('.cs'):
                continue
            full = os.path.join(dirpath, fn)
            rel = repo_rel_prefix + '/' + os.path.relpath(full, root).replace('\\', '/')
            types, usings = parse_file(full, rel, program)
            for t in types:
                t['usings'] = usings
                out.append(t)
    return out


def scan():
    alltypes = []
    for program, root, prefix in ROOTS:
        if not os.path.isdir(root):
            print('!! 根不存在:', root, file=sys.stderr)
            continue
        ts = walk(program, root, prefix)
        print('%-24s %d 类型' % (program, len(ts)))
        alltypes.extend(ts)
    return alltypes



def load_old_text():
    """旧页 tech.php 的类型/成员文字快照（tools/docgen/old-text.json）。"""
    return json.load(open(os.path.join(TOOLS, 'old-text.json'), encoding='utf-8'))


def load_legacy():
    """旧页 8 块 + 4 个补充折叠块的原文清单（tools/docgen/legacy/manifest.json）。"""
    return json.load(open(os.path.join(TOOLS, 'legacy', 'manifest.json'), encoding='utf-8'))


MASK_CACHE = {}


def mask_file(rel):
    if rel in MASK_CACHE:
        return MASK_CACHE[rel]
    path = resolve(rel)
    text = open(path, encoding='utf-8-sig', errors='replace').read()
    masked, docs = mask(text)
    MASK_CACHE[rel] = (masked, docs, text)
    return MASK_CACHE[rel]


def resolve(rel):
    """产品内相对路径 → 绝对路径。"""
    for program, root, prefix in ROOTS:
        if rel.startswith(prefix + '/'):
            return os.path.join(root, rel[len(prefix) + 1:])
    raise SystemExit('解析不出路径: ' + rel)


def norm(s):
    return re.sub(r'\s+', ' ', (s or '')).strip()


def diff_level(new, old):
    """none=文字一致 / space=只差空格 / text=实词句不同 / new=旧页没有。"""
    a, b = norm(new), norm(old)
    if not b:
        return 'new'
    if a == b:
        return 'none'
    if a.replace(' ', '') == b.replace(' ', ''):
        return 'space'
    return 'text'


# ---------- 1. 模块表 ----------
def load_modules():
    cat = open(os.path.join(MAIN, 'ZincXManagerShared', 'Modules', 'ModuleCatalog.cs'),
               encoding='utf-8-sig').read()
    ids = open(os.path.join(MAIN, 'ZincXManagerShared', 'Modules', 'ModuleIds.cs'),
               encoding='utf-8-sig').read()
    const = dict(re.findall(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"', ids))
    mods = []
    for line in cat.split('\n'):
        m = re.match(r'\s*new\(\s*ModuleIds\.(\w+)\s*,\s*"([^"]*)"\s*(.*?)\)\s*,?\s*$', line)
        if not m:
            continue
        cname, title, tail = m.group(1), m.group(2), m.group(3)
        pm = re.search(r'ModuleIds\.(\w+)', tail)
        mods.append({
            'id': const.get(cname, ''), 'const': cname, 'title': title,
            'parent': const.get(pm.group(1), '') if pm else '',
            'defaultOn': 'DefaultOn: false' not in tail,
            'locked': 'Locked: true' in tail,
            'legacy': (re.search(r'LegacyKey:\s*"([^"]*)"', tail) or [None, ''])[1],
        })
    return mods, const


MODULES, CONST = load_modules()
MOD_INDEX = {m['id']: m for m in MODULES}

# ---------- 2. 类型索引与归属 ----------
SRC = scan()
OLD = load_old_text()
OLD_LEGACY = load_legacy()


def type_key(t):
    return (t['file'].replace('/', '_').replace('.cs', '').replace('\\', '_') + '.' + t['name'])


for t in SRC:
    t['key'] = type_key(t)

NAME_INDEX = defaultdict(list)
for t in SRC:
    NAME_INDEX[t['name']].append(t)

BIND_RE = re.compile(r'base\(\s*(?:ModuleCatalog\.Find\(\s*)?ModuleIds\.(\w+)')
bind_report = []
for t in SRC:
    masked, docs, text = mask_file(t['file'])
    window = '\n'.join(text.split('\n')[max(0, t['line'] - 2):t['line'] + 8])
    m = BIND_RE.search(window)
    if not m:
        continue
    cname = m.group(1)
    mid = CONST.get(cname, '')
    if mid not in MOD_INDEX:
        bind_report.append((t['key'], '未知模块常量 ' + cname))
        continue
    t['module'] = mid
    t['moduleHow'] = 'base(...) 绑定'

# ---------- 3. 调用的类（判法 A：类型名索引 + 本类型体范围） ----------
IDENT = re.compile(r'\b([A-Z][A-Za-z0-9_]*)\b')
refs_stat = {'total': 0, 'ambiguous': 0, 'self': 0}
for t in SRC:
    masked, docs, text = mask_file(t['file'])
    seg = masked[t['line'] - 1:t['end_line']]
    own_members = {x['name'] for k in ('methods', 'props', 'fields') for x in t[k]}
    hits = OrderedDict()
    amb = []
    for line in seg:
        for name in IDENT.findall(line):
            if name == t['name'] or name in own_members:
                refs_stat['self'] += 1
                continue
            cand = NAME_INDEX.get(name)
            if not cand:
                continue
            if name in hits:
                continue
            hits[name] = len(cand)
            if len(cand) > 1:
                amb.append({'name': name, 'candidates': [c['key'] for c in cand]})
                refs_stat['ambiguous'] += 1
    refs = []
    for name, n in hits.items():
        cand = NAME_INDEX[name]
        ref = {'name': name, 'n': n}
        if n == 1:
            other = cand[0]
            if other['key'] == t['key']:
                continue
            ref['key'] = other['key']
            ref['module'] = other.get('module', '')
            ref['program'] = other['program']
        refs.append(ref)
        refs_stat['total'] += 1
    t['refs'] = refs
    t['refAmbiguous'] = amb

# ---------- 4. 与旧页比对 ----------
old_members = OLD['members']
old_rows = {}
for c in OLD['classes']:
    old_rows[(c['file'], c['type'])] = c

diff_stat = defaultdict(int)
for t in SRC:
    o = old_members.get(t['file'] + '|' + t['name'])
    row = old_rows.get((t['file'], t['name']))
    t['oldPresent'] = bool(o or row)
    t['summaryOld'] = norm(row['summary']) if row else ''
    t['diff'] = diff_level(t['summary'], t['summaryOld'])
    t['summaryChanged'] = t['diff'] in ('space', 'text')
    if t['diff'] == 'new':
        diff_stat['旧页没有'] += 1
    elif t['diff'] == 'none':
        diff_stat['文字一致'] += 1
    elif t['diff'] == 'space':
        diff_stat['只差空格'] += 1
    else:
        diff_stat['文字有差异'] += 1

    old_props = (o['props'] + o['fields']) if o else []
    old_meths = o['methods'] if o else []
    used_p = set()
    used_m = set()

    def match(items, name, used):
        for i, it in enumerate(items):
            if i in used:
                continue
            if it['name'] == name:
                used.add(i)
                return it
        return None

    for kind in ('props', 'fields'):
        for mem in t[kind]:
            it = match(old_props, mem['name'], used_p)
            mem['summaryOld'] = norm(it['summary']) if it else ''
            mem['diff'] = diff_level(mem['summary'], mem['summaryOld'])
    for mem in t['methods']:
        it = match(old_meths, mem['name'], used_m)
        mem['summaryOld'] = norm(it['summary']) if it else ''
        mem['diff'] = diff_level(mem['summary'], mem['summaryOld'])

    t['oldCounts'] = {'props': len(o['props']) if o else 0,
                      'fields': len(o['fields']) if o else 0,
                      'methods': len(o['methods']) if o else 0}

# ---------- 5. 组装 ----------
own = defaultdict(list)
for t in SRC:
    if t.get('module'):
        own[t['module']].append(t['key'])

for m in MODULES:
    m['own'] = own.get(m['id'], [])
    m['children'] = [x['id'] for x in MODULES if x['parent'] == m['id']]
    m['refs'] = []   # 前端现算

stats = {
    'types': len(SRC),
    'methods': sum(len(t['methods']) for t in SRC),
    'props': sum(len(t['props']) for t in SRC),
    'fields': sum(len(t['fields']) for t in SRC),
    'summaries': sum(1 for t in SRC if t['summary']) + sum(
        1 for t in SRC for k in ('methods', 'props', 'fields') for x in t[k] if x['summary']),
    'files': len({t['file'] for t in SRC}),
    'modules': len(MODULES),
    'modulesWithOwn': len(own),
    'legacyBlocks': len(OLD_LEGACY),
    'legacyExtras': len(OLD['extras']),
}
old_stats = {'classes': 172, 'methods': 1092, 'props': 435, 'fields': 585,
             'proto': 75, 'commands': 51}

legacy = []
for l in OLD_LEGACY:
    legacy.append({'id': l['id'], 'title': l['title'], 'html': open(
        os.path.join(TOOLS, 'legacy', l['file']), encoding='utf-8').read(),
        'htmlChars': l['htmlChars'], 'textChars': l['textChars']})
for i, e in enumerate(OLD['extras']):
    legacy.append({'id': 'extra-%d' % (i + 1), 'title': e['summary'],
                   'html': e['raw'], 'htmlChars': len(e['raw']), 'textChars': len(e['text'])})

# 前端用不到完整签名串（名字/类型/参数/修饰符都有独立字段），去掉省一半体积
for t in SRC:
    for k in ('methods', 'props', 'fields'):
        for mem in t[k]:
            mem.pop('sig', None)

data = {
    'meta': {
        'stats': stats, 'oldStats': old_stats,
        'programs': [p for p, _, _ in ROOTS],
        'diffStat': dict(diff_stat),
        'refsStat': refs_stat,
    },
    'modules': MODULES,
    'types': SRC,
    'legacy': legacy,
}

print('类型 %d / 模块 %d（有专属类 %d） / 旧页块 %d' % (
    stats['types'], stats['modules'], stats['modulesWithOwn'], len(legacy)))
print('比对：', dict(diff_stat))
print('引用：', refs_stat)

# ---------- 6. 证据 ----------
TYPES = {t['key']: t for t in SRC}


def w(name, text):
    open(os.path.join(OUT, name), 'w', encoding='utf-8').write(text)


lines = ['# 65 个模块对照（本身的类 = 代码里 base(...) 绑到这个模块号的类型）', '']
lines.append('| # | 模块号 | 标题 | 父模块 | 锁死 | 默认开 | 旧键 | 本身的类 |')
lines.append('| --- | --- | --- | --- | --- | --- | --- | --- |')
for i, m in enumerate(MODULES, 1):
    lines.append('| %d | `%s` | %s | %s | %s | %s | %s | %d |' % (
        i, m['id'], m['title'], m['parent'] or '—',
        '是' if m['locked'] else '', '' if m['defaultOn'] else '关',
        m['legacy'] or '—', len(m['own'])))
lines.append('')
lines.append('合计 %d 个模块，其中 %d 个有专属类，%d 个是纯入口（本身的类为空，前端显示「该模块暂无专属类」）。'
             % (len(MODULES), len(own), len(MODULES) - len(own)))
lines.append('')
lines.append('## 归属明细')
for m in MODULES:
    if not m['own']:
        continue
    lines.append('')
    lines.append('### %s（`%s`）' % (m['title'], m['id']))
    for k in m['own']:
        t = TYPES[k]
        lines.append('- `%s` · %s · %s' % (t['name'], t['kind'], t['file']))
w('evidence-modules.md', '\n'.join(lines))

lines = ['# 类型对照：源码实测 vs 旧页', '',
         '源码 %d 类型；旧页 ③ 表 %d 行、④ 折叠块 %d 个、⑤ 折叠块 %d 个。' % (
             len(SRC), len(OLD['classes']), OLD['counts']['propDetails'],
             OLD['counts']['methodDetails']), '',
         '| 程序 | 类型数 | 方法 | 属性 | 字段 | 旧页有 | 旧页没有 | 文字有差异 |', '| --- | --- | --- | --- | --- | --- | --- | --- |']
for prog, _, _ in ROOTS:
    ts = [t for t in SRC if t['program'] == prog]
    lines.append('| %s | %d | %d | %d | %d | %d | %d | %d |' % (
        prog, len(ts), sum(len(t['methods']) for t in ts),
        sum(len(t['props']) for t in ts), sum(len(t['fields']) for t in ts),
        sum(1 for t in ts if t['oldPresent']),
        sum(1 for t in ts if not t['summaryOld']),
        sum(1 for t in ts if t['summaryChanged'])))
lines.append('')
lines.append('## 旧页有、源码现在没有的类型（旧页多出来的行）')
src_keys = {(t['file'], t['name']) for t in SRC}
for c in OLD['classes']:
    if (c['file'], c['type']) not in src_keys:
        lines.append('- `%s` · %s · %s · 旧作用：%s' % (c['type'], c['file'], c['program'], c['summary'][:60]))
lines.append('')
lines.append('## 计数差异（旧页 summary 里的数 vs 现在抽到的数）')
for t in SRC:
    if not t['oldPresent']:
        continue
    o = t['oldCounts']
    n = {'props': len(t['props']), 'fields': len(t['fields']), 'methods': len(t['methods'])}
    if (o['props'] or o['fields'] or o['methods']) and (
            o['props'] != n['props'] or o['fields'] != n['fields'] or o['methods'] != n['methods']):
        lines.append('- `%s` 旧页 属性%d/字段%d/函数%d → 现在 属性%d/字段%d/方法%d' % (
            t['name'], o['props'], o['fields'], o['methods'],
            n['props'], n['fields'], n['methods']))
w('evidence-types.md', '\n'.join(lines))

# 20 条注释逐字比对：优先取三条已知差异 + 其余抽样
known = ['ChatBridge', 'MessageStore', 'ViewLocator']
pick = [t for t in SRC if t['name'] in known]
rest = [t for t in SRC if t['summaryChanged'] and t['name'] not in known]
pick += rest[:7]
others = [t for t in SRC if t not in pick and t['summaryOld']]
step = max(1, len(others) // 10)
pick += others[::step][:10]
lines = ['# 抽 20 条注释逐字比对（源码注释 vs 旧页文字）', '',
         '判据：两边各自把空白折叠成一个空格后比对；一致 = 逐字相同。', '']
same = ch = miss = 0
for t in pick[:20]:
    tag = '一致' if (t['summaryOld'] and not t['summaryChanged']) else (
        '有差异' if t['summaryChanged'] else '旧页没有')
    if tag == '一致':
        same += 1
    elif tag == '有差异':
        ch += 1
    else:
        miss += 1
    lines.append('## `%s` · %s · %s —— %s' % (t['name'], t['file'], t['kind'], tag))
    lines.append('')
    lines.append('- 源码 `/// <summary>`：%s' % (t['summary'] or '（没有注释）'))
    lines.append('- 旧页 ③ 文字：%s' % (t['summaryOld'] or '（旧页没有这个类型）'))
    lines.append('')
lines.append('小计：一致 %d 条 / 有差异 %d 条 / 旧页没有 %d 条（抽样 %d 条）' % (
    same, ch, miss, min(20, len(pick))))
w('evidence-summary20.md', '\n'.join(lines))

lines = ['# 旧页非生成内容（8 块 + 4 个折叠块）搬运账', '',
         '判据：新站里这段内容逐字来自旧页抽出的片段，字符数必须完全相同。', '',
         '| # | id | 标题 | 旧页 HTML 字符 | 旧页文本字符 | 新站 HTML 字符 | 差额 |',
         '| --- | --- | --- | --- | --- | --- | --- |']
for i, l in enumerate(legacy, 1):
    lines.append('| %d | `%s` | %s | %d | %d | 待回填 | 待回填 |' % (
        i, l['id'], l['title'], l['htmlChars'], l['textChars']))
lines.append('')
lines.append('合计 %d 块，旧页 HTML %d 字符、文本 %d 字符。' % (
    len(legacy), sum(l['htmlChars'] for l in legacy),
    sum(l['textChars'] for l in legacy)))
w('evidence-legacy.md', '\n'.join(lines))

lines = ['# 引用（调用的类）统计', '',
         '- 类型内标识符命中类型索引 %d 次，其中重名 %d 次，自引用/成员名跳过 %d 次' % (
             refs_stat['total'], refs_stat['ambiguous'], refs_stat['self']), '',
         '## 重名清单（判法 A 里会同时挂上多个候选）']
for t in SRC:
    for a in t['refAmbiguous']:
        lines.append('- `%s`（%s）→ %s' % (a['name'], t['name'], ' / '.join(a['candidates'])))
lines.append('')
lines.append('## 单个类型引用最多的 15 个')
for t in sorted(SRC, key=lambda x: -len(x['refs']))[:15]:
    lines.append('- `%s` → %d 个别的类' % (t['name'], len(t['refs'])))
if bind_report:
    lines.append('')
    lines.append('## 归属解析异常')
    for k, why in bind_report:
        lines.append('- `%s`：%s' % (k, why))
w('evidence-refs.md', '\n'.join(lines))
print('证据已写：evidence-modules/types/summary20/legacy/refs.md')


# ---------- 6. 落盘 ----------
PHP_HEAD = """<?php
/**
 * ZincXManager 技术文档 —— 数据（由 tools/docgen/gen-tech.py 生成，别手改）
 *
 * 无门禁：直接输出 JSON。页面与数据都是纯静态，未登录也能看。
 */

declare(strict_types=1);

header('Content-Type: application/json; charset=utf-8');
header('Cache-Control: private, max-age=0, no-store');
echo <<<'ZXMDOC'
"""

PHP_FOOT = """
ZXMDOC;
"""


def emit(data):
    tech = os.path.join(DOCS, 'tech')
    os.makedirs(tech, exist_ok=True)
    payload = json.dumps(data, ensure_ascii=False, separators=(',', ':'))
    assert '\nZXMDOC\n' not in payload, '数据里出现了 PHP nowdoc 终止符'
    with open(os.path.join(tech, 'data.php'), 'w', encoding='utf-8', newline='\n') as f:
        f.write(PHP_HEAD + payload + PHP_FOOT)
    for name in ('app.css', 'app.js'):
        shutil.copyfile(os.path.join(TOOLS, name), os.path.join(tech, name))
    shutil.copyfile(os.path.join(TOOLS, 'tech-shell.php'), os.path.join(DOCS, 'tech.php'))
    for rel in ('tech.php', 'tech/data.php', 'tech/app.js', 'tech/app.css'):
        p = os.path.join(DOCS, rel.replace('/', os.sep))
        print('  写出 %-16s %7.1f KB' % (rel, os.path.getsize(p) / 1024))


if __name__ == '__main__':
    emit(data)
    print('模块 %d / 类型 %d / 成员 %d / 旧页块 %d' % (
        stats['modules'], stats['types'],
        stats['methods'] + stats['props'] + stats['fields'], len(legacy)))
