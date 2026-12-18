# 架构文档站构建与发布

源在 `tools\docgen\arch\`，三步命令产出 `ZXMWeb\arch\`，9 个旧地址保留跳转。线上地址 `http://zxm.zincms.top/arch/index.html`。

## 1 源与产物

### 1.1 源

本套文档的手写源有三处：`tools\docgen\arch\`、`docs-internal\plugins\` 下五篇（QUICKSTART、MANIFEST、AUTHOR、CONTRACT、OPS）与 `tools\docgen\arch-src\guide\` 下三篇教程（install、client、server）。其余 `arch-src\` 下的 md 都是生成物。

| 目录 | 章数 | 章节文件 |
| --- | --- | --- |
| `zxms\` | 9 | 01-overview、02-session、03-protocol、04-modules、05-plugins、06-data、07-peers、08-release、09-appendix |
| `zxmc\` | 6 | 01-overview、02-ui、03-protocol、04-local、05-build、06-appendix |
| `zxmm\` | 5 | 01-overview、02-channel、03-events、04-config、05-appendix |
| `plugins\` | 6 | index、quickstart、manifest、author、contract、ops |
| `landing.md` | 1 | 站点首页 |

- 插件页的五篇正文源在 `docs-internal\plugins\`（QUICKSTART、MANIFEST、AUTHOR、CONTRACT、OPS）；索引页 `plugins\index.md` 由生成器内置模板 `PLUGIN_INDEX` 生成。生成器只读这五篇，不写回。
- 图源目录由环境变量 `ZXM_FIG_SRC` 指定，默认 `tools\docgen\arch-src\img`；目录不存在时生成器直接退出。
- 章节编号必须从 1 起连续。跳号时生成器报「缺章节」，但不中断。

### 1.2 生成物

`tools\docgen\arch-src\` 除 `guide\` 三篇使用教程外，全部由生成器写：

- `index.md`、`zxms\*.md`、`zxmc\*.md`、`zxmm\*.md`、`plugins\` 下 6 篇（含 index.md）
- `.vitepress\sidebar.json`：校验脚本读它算 `entries`
- `public\` 下 9 个旧地址桩
- 每个文件末尾带一行 `<!-- generated from <源>；手改无效… -->`，校验脚本按它核对来源文件是否存在

### 1.3 站点产物

`ZXMWeb\arch\`：40 个 html。

| 组成 | 数量 |
| --- | --- |
| 首页 `index.html` | 1 |
| `404.html` | 1 |
| zxms 章节 | 9 |
| zxmc 章节 | 6 |
| zxmm 章节 | 5 |
| guide 教程 | 3 |
| plugins | 6 |
| 旧地址桩 | 9 |

同目录另有 `assets\`、`hashmap.json`、`vp-icons.css`。

### 1.4 线上

`http://zxm.zincms.top/arch/index.html`。站点只开 80。

## 2 三步命令

在仓库根 `E:\report\ZincXManager` 执行。

1. 生成：`py -3 tools\docgen\prep_arch_md.py`
2. 构建：`cd tools\docgen\arch-src`，`npm run docs:build`
3. 校验：回到仓库根，`py -3 tools\docgen\check_arch.py`

| npm 脚本 | 位置 | 跑什么 |
| --- | --- | --- |
| `predocs:build` | `arch-src\package.json:9` | `prep_arch_md.py`；构建前自动跑一次 |
| `docs:build` | `arch-src\package.json:10` | `vitepress build`；输出目录见 `config.mts:13` |
| `predocs:dev` | `arch-src\package.json:6` | `prep_arch_md.py`；本地预览前自动跑 |
| `docs:dev` | `arch-src\package.json:7` | `vitepress dev` |
| `docs:check` | `arch-src\package.json:8` | 只跑 `check_arch.py`，不做漂移比对 |

`npm run docs:build` 自带一次生成，第 1 步可省。显式跑第 1 步能在构建前看到生成问题。

### 2.1 漂移比对

```powershell
py -3 tools\docgen\prep_arch_md.py --verify
```

在临时目录重新生成一遍，与现有 `arch-src` 逐字节比对，打印 `生成物差异文件：N`。只读，不改工作区。

比对范围是 md 文件、`.vitepress\sidebar.json`、`img\`、`public\`；`guide\` 三篇手写教程、`node_modules` 与 `.vitepress\cache|dist` 排除在外。

`ARCH_STRICT=1` 把生成问题从提示变成退出码 1：

```powershell
$env:ARCH_STRICT = '1'; py -3 tools\docgen\prep_arch_md.py
```

上线前与自动化都用这一条。

### 2.2 一次跑完

```powershell
py -3 tools\docgen\prep_arch_md.py
Push-Location tools\docgen\arch-src; npm run docs:build; Pop-Location
py -3 tools\docgen\check_arch.py
```

三条全绿再进第 6 节。

## 3 base 与地址

- `base` 只在 `.vitepress\config.mts:10` 定义，默认 `/arch/`。挂到别的子目录时用环境变量 `ARCH_BASE` 覆盖，不改这一行。
- `cleanUrls: false`（`config.mts:11`）：地址带 `.html`。
- 输出目录 `config.mts:13`：`../../../ZXMWeb/arch`，相对 `arch-src`。
- 页面地址形如 `/arch/zxms/03-protocol.html`、`/arch/plugins/author.html`。
- 新增一章：在对应端目录放 `NN-<名>.md`，编号从 1 连续，重跑生成器就进侧栏。新增一整端要改两处：`check_arch.py:18` 的 `EXPECTED_KEYS`（必备分组 4 键，缺一个报「侧栏缺分组」；额外分组允许存在但不能为空，见 `check_arch.py:109-118`）与 `config.mts:34-40` 的 nav。侧栏条目按扫描结果生成（`prep_arch_md.py:440`，`build_sidebar` 定义在 `:149-174`），写到 `.vitepress\sidebar.json`（`:456-457`），不用手改。

`config.mts:40` 的「文档中心」写的是 `http://zxm.zincms.top/help.html`。站点只开 80 时该链接打不开，改之前先在浏览器点一次确认。

## 4 旧地址 9 个桩

旧手写页的 9 个地址保留为跳转桩：

| 旧地址 | 新地址 |
| --- | --- |
| `/arch/01-intro.html` | `/arch/index.html` |
| `/arch/02-overview.html` | `/arch/zxms/01-overview.html` |
| `/arch/03-protocol.html` | `/arch/zxms/03-protocol.html` |
| `/arch/04-programs.html` | `/arch/zxms/07-peers.html` |
| `/arch/05-modules.html` | `/arch/zxms/04-modules.html` |
| `/arch/06-plugins.html` | `/arch/zxms/05-plugins.html` |
| `/arch/07-data.html` | `/arch/zxms/06-data.html` |
| `/arch/08-release.html` | `/arch/zxms/08-release.html` |
| `/arch/09-appendix.html` | `/arch/zxms/09-appendix.html` |

- 映射表在 `prep_arch_md.py:327-337`（`LEGACY_PAGES`），生成到 `arch-src\public\`（`prep_arch_md.py:458-459`），构建时复制进 `ZXMWeb\arch\`。
- 桩是 6 行 html：一条 meta refresh 加一句 `location.replace(目标 + location.hash)`（`prep_arch_md.py:340-346`）。hash 跟着跳，`#s-x-x` 锚点仍可用。
- 改映射只改 `LEGACY_PAGES`。手改 `public\` 或 `ZXMWeb\arch\` 下的桩会被下次生成覆盖。

## 5 校验输出字段

```powershell
py -3 tools\docgen\check_arch.py
```

输出一行 10 个计数；有错误时退出码 1。

```text
entries=170 linked=164 bare=0 deadlink=0 badanchor=0 pages=40 bom=0 redirects=9 relative=83 malformed=0
```

| 字段 | 含义 | 正常值 |
| --- | --- | --- |
| `entries` | 侧栏节点总数，含分组 | 170 |
| `linked` | 挂了链接的节点 | 164 |
| `bare` | depth 大于 0 但没有链接的节点（顶层组不计）；格式错误的节点也计入 | 0 |
| `deadlink` | 死链：页面不存在、桩目标不存在、相对链接断 | 0 |
| `badanchor` | `#s-` 锚点找不到对应标题 | 0 |
| `pages` | `ZXMWeb\arch` 下 html 数 | 40 |
| `bom` | 带 BOM 的 md 数；非 UTF-8 只报错，不进这个计数 | 0 |
| `redirects` | 通过 base 检查的旧地址桩（目标缺失另记 `deadlink`） | 9 |
| `relative` | 检查过的相对链接数 | 83 |
| `malformed` | 形如 `</a>](` 的损坏链接 | 0 |

计数之外还有单独报错行：侧栏格式、生成来源缺失或不存在、链接嵌套损坏、构建目录缺失。任一条出现就退出 1。

上面是 2026-12-19 两线合入后重算的实测值（新增 §1.5 与 §3.8 两个标题，`entries` / `linked` / `relative` 随之变化；`pages`、`redirects` 与各零值不变）。

没构建过 `ZXMWeb\arch` 时加 `--allow-missing-site`，只查 md 与侧栏，跳过产物检查。

改页数或改章数后，`entries`、`linked`、`pages`、`relative` 会跟着变；`bare`、`deadlink`、`badanchor`、`bom`、`malformed` 必须保持 0，`redirects` 保持 9。

## 6 上线

本地三步全绿后再上线。服务器站点目录 `/www/wwwroot/zxm.zincms.top`，属主 `www:www`。

### 6.1 打包

```powershell
pwsh -NoProfile -File tools\docgen\pack_arch_site.ps1
```

原来手写的三行 `tar -czf` 已由 `tools\docgen\pack_arch_site.ps1` 取代（UTF-8 无 BOM，30 行）：下面的 PACK 输出是 2026-12-11 的历史样本（当时 FILES=175）。文件总数：两线合入后 2026-12-19 重新构建（npm run docs:build）实测为 187 个文件（40 个 html 含 9 个旧地址桩、140 个 assets 文件（递归）、`hashmap.json`、`vp-icons.css`、`img\` 下 5 张图）。

- 参数默认值：`$SiteRoot` = `E:\report\ZincXManager\ZXMWeb`、`$OutDir` = `E:\report\ZincXManager\publish`，可传参覆盖。
- `:8-11` 校验 `arch\index.html` 存在，缺则 exit 1。
- `:12` 建输出目录。
- `:13-15` 生成 `arch-deploy-<yyyyMMdd-HHmmss>.tar.gz`，跑 `tar.exe -czf … -C $SiteRoot arch`；`:16-19` tar 退出码非 0 时 exit 1。
- `:20-24` 写同名 `.sha256`，打印一行 `PACK=… SIZE=… SHA256=… FILES=…`。

```text
PACK=E:\report\ZincXManager\publish\arch-deploy-20261211-234830.tar.gz SIZE=2603272 SHA256=291727ec3d9565bfbddc74e2c3ccdc04a89908acb4ba94d8626b0b3816a02efc FILES=175
```

只打包 `arch\` 一个目录。站点是静态文件，替换后不用 reload nginx。上传到服务器后先 `sha256sum arch-deploy-<时间戳>.tar.gz` 与 `.sha256` 里的值比对，一致再进 §6.4 替换。

后面小节的 `$TS` 要自己填，脚本不导出变量：

```powershell
$TS = (Get-ChildItem publish\arch-deploy-*.tar.gz | Sort-Object LastWriteTime -Descending)[0].Name -replace '^arch-deploy-','' -replace '\.tar\.gz$',''
```

### 6.2 上传

```powershell
scp -i "$env:USERPROFILE\.ssh\rainyun-rcs-ZincWebServer.pem" "publish\arch-deploy-$TS.tar.gz" root@zxm.zincms.top:/root/
```

### 6.3 备份

```bash
TS=<同一个时间戳>
mkdir -p /root/backup
tar -czf /root/backup/zxm.zincms.top-$TS.tar.gz -C /www/wwwroot zxm.zincms.top
```

备份整个站点，回滚时连 nginx 配置与证书一起拿得回。

### 6.4 替换

```bash
cd /www/wwwroot/zxm.zincms.top
mv arch arch.old-$TS
mkdir -p /tmp/arch-new-$TS
tar -xzf /root/arch-deploy-$TS.tar.gz -C /tmp/arch-new-$TS
mv /tmp/arch-new-$TS/arch arch
chown -R www:www arch
find arch -type d -exec chmod 755 {} \;
find arch -type f -exec chmod 644 {} \;
```

必须整目录换。只传几页会让 `hashmap.json` 里的 hash 与实际文件名对不上，其余页面白屏。

### 6.5 验收

```bash
curl -s -o /dev/null -w '%{http_code}\n' http://zxm.zincms.top/arch/index.html
curl -s -o /dev/null -w '%{http_code}\n' http://zxm.zincms.top/arch/01-intro.html
curl -s -o /dev/null -w '%{http_code}\n' http://zxm.zincms.top/arch/zxms/01-overview.html
```

三条都应为 200。再验静态资源：

```bash
curl -s -o /dev/null -w '%{http_code}\n' http://zxm.zincms.top/arch/assets/app.<新版 hash>.js
```

新版 hash 的文件名从本地 `ZXMWeb\arch\` 下任意 html 或 `hashmap.json` 取。同一条命令换一个旧版 hash 应为 404，说明旧文件已清。

浏览器再点三处：`/arch/01-intro.html` 跳到首页且 hash 保留；左栏四级菜单在；本地搜索能出结果。

### 6.6 回滚

```bash
cd /www/wwwroot/zxm.zincms.top
rm -rf arch
mv arch.old-$TS arch
chown -R www:www arch
```

确认新站正常后删 `arch.old-$TS` 与 `/root/backup` 里过期的包。

## 7 注意

1. 手写源是 `tools\docgen\arch\`、`docs-internal\plugins\` 五篇与 `tools\docgen\arch-src\guide\` 三篇教程（install、client、server）。其余 `arch-src\` 下的 md 是生成物，`ZXMWeb\arch\` 是构建产物，手改会被下次生成或构建覆盖。
2. 尖括号只在插件五篇转义：`prep_arch_md.py:285` 对插件页调用 `escape_angle`。`arch\` 源不走这一层，正文写标签一律用行内代码包起来。
3. 版本精确锁：`vitepress` 1.6.4、`mermaid` 11.17.2、`vitepress-plugin-mermaid` 2.0.17（`arch-src\package.json:13-17`）。升级前先跑一次构建，再在浏览器看一张 Mermaid 图。
4. 旧桩只做跳转，不含原文。旧手写页原件（`tech.html`）与旧 `docs\` 站点已随目录删除；回滚用的是 `publish\arch-deploy-*.tar.gz` 与 `publish\zxmweb-deploy-*.zip`，别无其它旧站归档。
5. 这一套的构建细节以 `tools\docgen\README.md` 为准；本页记校验与发布。
6. `tools\docgen\gen-arch.py` 已退役：直接跑它 EXIT=1（护栏在 `:424-429`）并提示改用 `prep_arch_md.py`；表格扫描函数仍被 `prep_arch_md.py:66-72` 的 `load_gen()` import（`:71` 还会先跑 `require_official()`），别删、也别单独跑。

## 8 出处

| 结论 | 文件:行 |
| --- | --- |
| 源目录与图源 | `tools\docgen\prep_arch_md.py:15-17` |
| 插件五篇只读源 | `tools\docgen\prep_arch_md.py:20`、`:24-35` |
| 端清单从源目录扫描 | `tools\docgen\prep_arch_md.py:358-383` |
| 旧地址映射 9 条 | `tools\docgen\prep_arch_md.py:327-337` |
| 桩内容与 hash 保留 | `tools\docgen\prep_arch_md.py:340-346` |
| 桩写盘 | `tools\docgen\prep_arch_md.py:458-459` |
| 漂移比对 | `tools\docgen\prep_arch_md.py:481-500` |
| 严格模式 | `tools\docgen\prep_arch_md.py:517-518` |
| 尖括号转义：定义与调用点 | `tools\docgen\prep_arch_md.py:263`、`:285` |
| base、cleanUrls、outDir | `tools\docgen\arch-src\.vitepress\config.mts:10-13` |
| nav 与文档中心链接 | `tools\docgen\arch-src\.vitepress\config.mts:34-40` |
| npm 脚本 | `tools\docgen\arch-src\package.json:5-12` |
| 精确版本 | `tools\docgen\arch-src\package.json:13-17` |
| 计数初始化 | `tools\docgen\check_arch.py:72-73` |
| 桩检查 | `tools\docgen\check_arch.py:164-181` |
| 相对链接检查 | `tools\docgen\check_arch.py:182-192` |
| 整行输出与退出码 | `tools\docgen\check_arch.py:199`、`:200` |
| arch 单目录替换与回滚 | `_qa\web-version2\现场核查.md` 附三 |
| 备份、chown、chmod | `_qa\zineweb-ship\进度.md` |

`_qa\` 不入库（`.gitignore:386`），路径仅供本仓读者核对。
