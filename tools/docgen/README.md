# docgen：架构文档生成与构建

`tools\docgen` 把 `arch\` 下的手写 Markdown 生成 VitePress 站点，输出到 `ZXMWeb\arch`。本目录只负责架构文档，不碰主站其他页面。

两处不要弄反：**`arch\` 是三端章节的手写源**（改内容改这里）；**`arch-src\` 是构建工程与生成物**（`.vitepress\`、生成出来的 `*.md`、`img\`、`public\`，重跑生成器即覆盖；`guide\` 下三篇使用教程是手写页，不经生成器）。

## 目录与文件

| 路径 | 作用 |
| --- | --- |
| `arch\landing.md` | 入口页源，生成 `arch-src\index.md`（`prep_arch_md.py:422-425`） |
| `arch\zxms\` | 服务端 9 章，文件形如 `01-overview.md`（`prep_arch_md.py:432-449`） |
| `arch\zxmc\` | 客户端 6 章（同上） |
| `arch\zxmm\` | 模组 5 章（同上） |
| `docs-internal\plugins\` | 插件五篇源，只读（`prep_arch_md.py:24-35`） |
| `prep_arch_md.py` | 生成器；`--verify` 只比对不写入（`prep_arch_md.py:481-500`） |
| `check_arch.py` | 校验侧栏、锚点、链接、编码、来源标记（`check_arch.py:66-200`） |
| `gen-arch.py` | 被生成器 import，提供协议、命令、模块扫描与图注；生成前校验官方仓存在（`prep_arch_md.py:66-72`，`gen-arch.py:26-32`，`gen-arch.py:38-44`，`gen-arch.py:116-205`） |
| `arch-src\package.json` | npm 脚本（`package.json:5-12`） |
| `arch-src\.vitepress\config.mts` | 站点配置：`base`、`outDir`、导航（`config.mts:10-13`，`config.mts:34-40`） |
| `arch-src\.vitepress\theme\` | 默认主题加 `custom.css` 配色（`theme\index.ts:1-4`） |
| `arch-src\img\fig-*.png` | 图源（`prep_arch_md.py:17`，`prep_arch_md.py:412-421`） |
| `arch-src\public\*.html` | 9 个旧地址跳转桩（`prep_arch_md.py:327-337`，`prep_arch_md.py:458-459`） |
| `draw-arch-figs.py` | 画图到 `arch-src\img`（`draw-arch-figs.py:12`，`draw-arch-figs.py:286-293`） |
| `capture.ps1` | 抓 chrome 窗口截图，人工核对用，不参与构建（`capture.ps1:1-7`） |

生成物在 `arch-src` 根目录，不在 `arch-src\docs`：`index.md`、`zxms\*.md`、`zxmc\*.md`、`zxmm\*.md`、`plugins\*.md`、`.vitepress\sidebar.json`、`public\*.html`、`img\*.png`、`public\img\*.png`。生成的 md 末尾带 `<!-- generated from … -->` 标记（`prep_arch_md.py:288-290`）；`guide\` 下三篇使用教程是手写页，不带该标记（`check_arch.py:19-20`，`check_arch.py:35-37`）。

## 构建

前置条件：`py -3` 可用；Node.js 与 npm 可用；`arch-src\node_modules` 已安装（`package.json:13-17`）。

npm 对 `docs:<x>` 会先跑 `predocs:<x>`（存在时）。当前 `predocs:dev` 与 `predocs:build` 都跑生成器（`package.json:6`，`package.json:9`）。

| 命令 | 做什么 |
| --- | --- |
| `npm run docs:dev` | 先重新生成，再起本地开发服务（`package.json:6-7`） |
| `npm run docs:build` | 先重新生成，再构建到 `ZXMWeb\arch`（`package.json:9-10`） |
| `npm run docs:check` | 跑 `check_arch.py`，不重新生成（`package.json:8`） |
| `npm run docs:preview` | 预览已构建产物，不生成（`package.json:11`） |

从仓库根目录执行：

```bat
py -3 tools\docgen\prep_arch_md.py
cd tools\docgen\arch-src
npm run docs:build
```

也可只跑构建命令，`predocs:build` 会先跑一次生成器（`package.json:9`）：

```bat
cd tools\docgen\arch-src
npm run docs:build
```

预期结果：

- 生成器逐行打印 `写入 <相对路径>（N 字）`，清理过期页时打印 `删除过期页 <相对路径>`，每端再打印章节目录统计（`prep_arch_md.py:293-298`，`prep_arch_md.py:396-411`，`prep_arch_md.py:447-449`）。
- 生成器最后打印 `生成问题：N`。N 大于 0 且 `ARCH_STRICT=1` 时退出 1，否则仍退出 0（`prep_arch_md.py:516-518`）。
- VitePress 退出码 0，产物写入 `ZXMWeb\arch`（`config.mts:13`）。
- `ZXMWeb\arch` 187 个文件（实测）；assets 带哈希，数量随构建变化；页面数以 `check_arch.py` 输出的 `pages` 为准。
- 图源目录不存在时生成器直接失败，提示 `图源目录不存在：…`（`prep_arch_md.py:412-413`）。构建前先确认 `arch-src\img` 有图。

**打包**：`pwsh -NoProfile -File tools\docgen\pack_arch_site.ps1`（`pack_arch_site.ps1:1-4`）。

**产物**：默认 `$SiteRoot=E:\report\ZincXManager\ZXMWeb`、`$OutDir=E:\report\ZincXManager\publish`（`pack_arch_site.ps1:2-3`）；输出 `arch-deploy-<时间戳>.tar.gz` 与同名 `.sha256`，并打印 `PACK=… SIZE=… SHA256=… FILES=…`（`pack_arch_site.ps1:13-24`）。

## 生成与过期页清理

生成器先算本次应有的页面清单：各端章节、插件五篇、`plugins\index.md`，有入口页时再加 `index.md`（`prep_arch_md.py:390-394`）。

清理分两步（`prep_arch_md.py:396-411`）：

1. 遍历 `arch-src\zxms`、`zxmc`、`zxmm`、`plugins` 四个目录，删除清单外的 `.md`。
2. 删除 `arch-src` 根级匹配 `^\d+-.*\.md$` 的旧页。

清理只删文件，空目录保留。每删一个打印 `删除过期页 <相对路径>`。

## 文档源写法

- 标题锚点自动加。`## 1.1 标题` 生成 `{#s-1-1}`，`### 1.1.1 标题` 生成 `{#s-1-1-1}`（`prep_arch_md.py:137-146`）。
- 源里已手写 `{#…}` 的标题原样保留，不重复追加（`prep_arch_md.py:140-141`）。VitePress 渲染时会把这个标记从标题文本里去掉。
- 链接写 `#s-1-4`，示例见 `arch\landing.md:37`。
- 表格占位符在生成时展开。支持 `{{TABLE:protocol}}`、`{{TABLE:protocol:client}}`、`{{TABLE:commands}}`、`{{TABLE:modules}}`（`prep_arch_md.py:125-134`）。现有用例见 `arch\zxms\03-protocol.md:47` 与 `:72`。
- 图占位符 `{{FIG:n-n}}` 展开为 `<img>` 与图注（`prep_arch_md.py:117-123`）。图注取自 `gen-arch.py:38-44` 的 `FIG_CAPTIONS`。当前 4 处：`arch\zxms\01-overview.md:38`、`arch\zxms\02-session.md:5`、`arch\zxms\02-session.md:42`、`arch\zxms\03-protocol.md:17`。
- 插件五篇从 `docs-internal\plugins` 读取，生成 `plugins\quickstart.md`、`manifest.md`、`author.md`、`contract.md`、`ops.md`（`prep_arch_md.py:24-35`，`prep_arch_md.py:315-324`）。每篇加 frontmatter；把文档名改成同目录相对链接（围栏代码块内不动），把代码之外的 `<` 转义成 `&lt;`；没有手写锚点的 `##` 标题自动加 `p-<key>-N` 锚点（`prep_arch_md.py:274-285`，`prep_arch_md.py:253-271`，`prep_arch_md.py:301-312`）。`PLUGIN_REWRITES` 目前为空（`prep_arch_md.py:63`）；以后加条目，每条原文必须命中一次，命中 0 次或多次即退出 1（`prep_arch_md.py:278-283`）。
- `plugins\index.md` 由生成器内置模板 `PLUGIN_INDEX` 生成（`prep_arch_md.py:177-250`，`prep_arch_md.py:323`）。

## 旧地址兼容

旧路径 `/arch/01-intro.html` 到 `/arch/09-appendix.html` 不能断。生成器为这 9 个地址各写一个跳转桩（`prep_arch_md.py:327-337`），落到 `arch-src\public\<旧名>.html`（`prep_arch_md.py:458-459`），构建时复制到 `ZXMWeb\arch`。

跳转目标由 `SITE_BASE` 加相对页路径拼成（`prep_arch_md.py:340-346`）。`SITE_BASE` 默认取 `config.mts` 的 `base`，环境变量 `ARCH_BASE` 优先（`prep_arch_md.py:43-52`）。

跳转用 meta refresh 加 `location.replace`，保留 hash（`prep_arch_md.py:342-345`）。产物示例见 `ZXMWeb\arch\01-intro.html:3-5`。

新页路径规则是 `/arch/<端>/<章>.html`，例如 `/arch/zxms/03-protocol.html`。来源：`base` 为 `/arch/`（`config.mts:10`），`cleanUrls` 为 false（`config.mts:11`），文件名带章号。

保留跳转桩的原因：线上旧链接与搜索索引仍指向这些 `.html` 地址，删掉会出现 404。

## 校验

```bat
py -3 tools\docgen\check_arch.py
```

也可在 `arch-src` 下跑 `npm run docs:check`（`package.json:8`）。

检查范围（`check_arch.py:3`）：

- 侧栏：必须是对象且包含 4 个必备键 `/zxms/`、`/zxmc/`、`/zxmm/`、`/plugins/`（`check_arch.py:18`）；可多出分组（如 `/guide/`），但每个顶层分组的节点列表不能为空（`check_arch.py:109-116`）。组节点不得带链接（`check_arch.py:131-133`）。
- 链接与锚点：非组节点必须有链接，页面与 `#s-*` 锚点必须存在（`check_arch.py:120-152`）；相对链接、跳转桩目标也要存在（`check_arch.py:163-192`）。
- 编码：不得有 BOM，不得非 UTF-8（`check_arch.py:80-87`）。
- 来源标记：每个生成的 md 末尾必须有 `generated from`，且来源文件存在（`check_arch.py:93-98`）；`guide\` 下的手写页豁免（`check_arch.py:19-20`，`check_arch.py:35-37`）。

输出一行计数字段（`check_arch.py:72-73`，`check_arch.py:199`）：

```text
entries=… linked=… bare=… deadlink=… badanchor=… pages=… bom=… redirects=… relative=… malformed=…
```

字段口径：

| 字段 | 含义 | 出处 |
| --- | --- | --- |
| `entries` | 侧栏节点总数，含 6 个组节点 | `check_arch.py:125` |
| `linked` | depth 大于 0 且有链接的节点数 | `check_arch.py:138` |
| `bare` | depth 大于 0 但无链接的节点数，及格式错误的节点数 | `check_arch.py:126-136` |
| `deadlink` | 侧栏、相对链接、跳转桩目标里不存在的页面数 | `check_arch.py:145-147`，`check_arch.py:179-181`，`check_arch.py:190-192` |
| `badanchor` | `#s-*` 锚点不存在的侧栏链接数 | `check_arch.py:148-150` |
| `pages` | `ZXMWeb\arch` 下 `.html` 数量 | `check_arch.py:159-162` |
| `bom` | 带 BOM 的 md 文件数 | `check_arch.py:80-82` |
| `redirects` | 通过 meta refresh 与 base 检查的跳转桩数，当前应为 9 | `check_arch.py:163-181`（计数在 `:178`） |
| `relative` | 实际校验的相对链接条数，是分母，不是通过数 | `check_arch.py:189` |
| `malformed` | `</a>](` 这类损坏链接的出现次数 | `check_arch.py:89-92` |

通过条件：`errors` 为空时退出码 0（`check_arch.py:200`）。`deadlink`、`badanchor`、`malformed`、`bare`、`bom` 必须为 0，且 `linked` 等于 `entries` 减组节点数（当前 6 个：使用教程、ZXMS、ZXMC、ZXMM、插件参考、框架文档）。侧栏缺必备分组、分组为空、组节点带链接、缺来源标记或来源不存在、非 UTF-8、构建目录没有 HTML 也会记错误。

构建目录不存在时默认算错误、退出 1（`check_arch.py:195-196`，退出码见 `:200`）。加 `--allow-missing-site` 才跳过产物检查（`check_arch.py:193-194`）：

```bat
py -3 tools\docgen\check_arch.py --allow-missing-site
```

生成漂移检查：

```bat
py -3 tools\docgen\prep_arch_md.py --verify
```

在临时目录重新生成，按 `managed_files` 清单逐文件比对现有产物（`guide\` 手写页与 `node_modules` 等不参与；`prep_arch_md.py:463-478`，`prep_arch_md.py:481-500`）。打印 `差异：<路径>` 与 `生成物差异文件：N`；N 为 0 表示无漂移，N 大于 0 时返回 1。整体退出码还受 `生成问题` 与 `ARCH_STRICT` 影响（`prep_arch_md.py:516-518`）。

## 配置项

| 变量 | 作用 | 默认值 | 出处 |
| --- | --- | --- | --- |
| `ARCH_STRICT` | 设为 `1` 时生成问题导致退出 1 | 未设，只打印 | `prep_arch_md.py:517-518` |
| `ARCH_BASE` | 站点 `base`，生成器与校验器都从 `config.mts` 读默认值，环境变量优先 | `/arch/` | `config.mts:10`，`prep_arch_md.py:43-52`，`check_arch.py:45-50` |
| `ZXM_FIG_SRC` | 生成时复制的图源目录 | `<arch-src>\img` | `prep_arch_md.py:17` |
| `ZXM_FIG_OUT` | `draw-arch-figs.py` 的输出目录 | `arch-src\img` | `draw-arch-figs.py:12` |

改 `ARCH_BASE` 时三处保持同源：`config.mts` 直接读环境变量覆盖 `base`；`prep_arch_md.py` 与 `check_arch.py` 用同一正则读 `config.mts` 的默认值，并让环境变量优先（`config.mts:10`，`prep_arch_md.py:43-52`，`check_arch.py:45-50`）。

## 常见问题

1. 页面改了不生效：三端章节只改 `arch\` 下的源；使用教程三篇直接改 `arch-src\guide\`（手写页，不被生成器覆盖）。其余 `arch-src` 下的生成 md 重跑即覆盖（`prep_arch_md.py:288-290`，`prep_arch_md.py:463-478`）。
2. 不要手改 `sidebar.json`。生成器每次重写（`prep_arch_md.py:456-457`），且校验要求 4 个必备键都在、分组非空，允许额外分组（`check_arch.py:109-116`）。
3. `npm run docs:dev` 会先重新生成（`package.json:6`）。改完源直接起开发服务即可，不必手动再跑一次。
4. 构建失败先看生成器退出码。`predocs:build` 在前，失败即中止，VitePress 不会启动。普通异常（含缺官方仓）打印 `生成失败：…`（`prep_arch_md.py:520-522`）；缺图源、改写不命中等直接以 `SystemExit` 退出并带自己的提示。
5. 生成只打印问题、不失败：默认退出 0。要把缺章、缺端当失败，设 `ARCH_STRICT=1`（`prep_arch_md.py:516-518`）。
6. 校验报“构建目录不存在”：先跑一次 `npm run docs:build`；只查源不查产物时加 `--allow-missing-site`（`check_arch.py:193-196`）。
7. 插件页报“改写原文命中 N 次”：`PLUGIN_REWRITES` 目前为空（`prep_arch_md.py:63`），只有加了条目才会触发；每条原文必须命中一次，命中 0 次或多次即退出 1（`prep_arch_md.py:278-283`）。
8. 图片 404：先跑 `draw-arch-figs.py` 生成 `arch-src\img`，再构建（`prep_arch_md.py:412-421`）。
9. 旧地址 404：确认 `arch-src\public` 下有 9 个 `.html`，且 `ARCH_BASE` 与部署前缀一致；校验会把 base 不符与目标缺失记为错误（`check_arch.py:163-181`）。

## 历史脚本

- `gen-arch.py`：旧版整页生成器，直接运行会报已退役并退出 1（`gen-arch.py:424-429`）。当前只被 `prep_arch_md.py` import，用 `require_official`、`scan_protocol`、`scan_commands`、`scan_modules` 与 `FIG_CAPTIONS`（`prep_arch_md.py:66-72`，`gen-arch.py:26-32`，`gen-arch.py:38-44`，`gen-arch.py:116-205`）。
- `draw-arch-figs.py`：画 5 张图（2-1 到 3-2），输出 `arch-src\img\fig-<编号>.png`（`draw-arch-figs.py:3-5`，`draw-arch-figs.py:286-293`）。
- `capture.ps1`：用 GDI 抓标题匹配的 chrome 窗口，供人工核对页面（`capture.ps1:1-7`）。
