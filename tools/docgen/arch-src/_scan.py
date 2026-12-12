import io, re, glob, os

HERE = os.path.dirname(os.path.abspath(__file__))
PATTERNS = ('*.md', 'plugins/*.md', 'zxm*/*.md',
            '../arch/zxms/*.md', '../arch/zxmc/*.md', '../arch/zxmm/*.md',
            '../arch/landing.md')
FILES = sorted({f for pattern in PATTERNS for f in glob.glob(os.path.join(HERE, pattern))})

for f in FILES:
    lines = io.open(f, encoding='utf-8').read().split('\n')
    inblock = False
    for i, l in enumerate(lines, 1):
        if l.startswith('```'):
            inblock = not inblock
            continue
        if inblock:
            continue
        if re.match(r'^\s*-+\s*$', l) or l.startswith('| ---') or l.startswith('|--'):
            continue
        if '{#' in l or '<img' in l or 'figcap' in l:
            continue
        # digit-digit range with optional spaces, both sides digits
        for m in re.finditer(r'(\d)\s?-\s?(\d)', l):
            s = max(0, m.start() - 18)
            print('%s:%d: ...%s...' % (f, i, l[s:m.end() + 18]))
