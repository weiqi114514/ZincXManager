import json, io, re, os, sys

sb = json.load(io.open('.vitepress/sidebar.json', encoding='utf-8'))
anchors = {}
for f in sorted(os.listdir('.')):
    if f.endswith('.md'):
        anchors['/' + f[:-3]] = set(re.findall(r'\{#(s-[0-9a-z-]+)\}', io.open(f, encoding='utf-8').read()))
    d = os.path.join('.', 'plugins')
    if os.path.isdir(d):
        for f in sorted(os.listdir(d)):
            if f.endswith('.md'):
                anchors['/plugins/' + f[:-3]] = set(re.findall(r'\{#(s-[0-9a-z-]+)\}', io.open(os.path.join(d, f), encoding='utf-8').read()))

bad = 0
total = 0
chapter_no_anchor = []
for g in sb:
    for ch in g['items']:
        if ch.get('link'):
            continue
        total += 1
        if not any(k.startswith('/第') for k in []):
            pass
for g in sb:
    for ch in g['items']:
        for it in ch.get('items') or []:
            lk = it.get('link')
            if not lk:
                print('BARE', it['text'])
                bad += 1
                continue
            total += 0
            path, _, frag = lk.partition('#')
            total += 1
            if path not in anchors:
                print('NO-PAGE', lk, it['text'])
                bad += 1
                continue
            if frag and frag not in anchors[path]:
                print('NO-ANCHOR', lk, it['text'])
                bad += 1
print('links checked: %d, bad: %d' % (total, bad))
