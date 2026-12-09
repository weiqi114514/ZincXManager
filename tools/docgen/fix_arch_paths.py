"""把构建产物里的根绝对路径改成相对路径。

VitePress 的 base 只能是绝对路径（如 / 或 /arch/），产物里会出现 href="/assets/…"。
站点将来要搬进主仓的 ZXMWeb 目录，路径必须能跟着走，所以构建后统一改写成 ./。

所有页面都在同一层目录，因此 ./ 等价于「本页所在目录」。
"""

import os
import re

DOCS = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))), "docs", "arch")

PATTERNS = [
    (re.compile(r'(?<=href=")/(?!/)'), './'),
    (re.compile(r'(?<=src=")/(?!/)'), './'),
    (re.compile(r"(?<=href=')/(?!/)"), './'),
    (re.compile(r"(?<=src=')/(?!/)"), './'),
]

def main():
    changed = 0
    files = 0
    for name in sorted(os.listdir(DOCS)):
        if not name.endswith('.html'):
            continue
        path = os.path.join(DOCS, name)
        with open(path, 'r', encoding='utf-8') as f:
            text = f.read()
        before = text
        for pat, rep in PATTERNS:
            text = pat.sub(rep, text)
        if text != before:
            with open(path, 'w', encoding='utf-8', newline='') as f:
                f.write(text)
            changed += 1
        files += 1
    print(f'改写 {changed} 个页面，共检查 {files} 个')


if __name__ == '__main__':
    main()