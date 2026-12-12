import io, re, glob, collections, os

HERE = os.path.dirname(os.path.abspath(__file__))
PATTERNS = ('*.md', 'plugins/*.md', 'zxm*/*.md',
            '../arch/zxms/*.md', '../arch/zxmc/*.md', '../arch/zxmm/*.md',
            '../arch/landing.md')
FILES = sorted({f for pattern in PATTERNS for f in glob.glob(os.path.join(HERE, pattern))})


def strip_code(s):
    s = re.sub(r'`[^`]*`', 'X', s)          # inline code -> 1 char placeholder
    s = re.sub(r'\[([^\]])\]\([^)]*\)', 'X', s)  # markdown link -> 1 char
    return s


per = collections.Counter()
rows = []
for f in FILES:
    lines = io.open(f, encoding='utf-8').read().split('\n')
    inblock = False
    for i, l in enumerate(lines, 1):
        if l.startswith('```'):
            inblock = not inblock
            continue
        if inblock:
            continue
        s = l.strip()
        if not s or s.startswith('|') or s.startswith('<'):
            continue
        body = strip_code(s)
        for piece in re.split(r'\u3002', body):
            piece = piece.strip()
            if len(piece) > 40:
                per[f] += 1
                rows.append((f, i, len(piece), piece))

out = io.open('scan-report.txt', 'w', encoding='utf-8')
for f, i, n, t in rows:
    out.write('%s:%d\tlen=%d\t%s\n' % (f, i, n, t))
out.close()
for f, n in per.most_common():
    print('%-22s %d' % (f, n))
print('total', sum(per.values()))
