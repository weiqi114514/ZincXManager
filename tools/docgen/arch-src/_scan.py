import io, re, glob

FILES = sorted(glob.glob('*.md')) + sorted(glob.glob('plugins/*.md'))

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
