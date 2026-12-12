# 第 8 章 版本、打包、发布

这一章说清一件事：一次发布要改哪几个版本号、跑哪个脚本、产出哪些包。

## 8.1 版本号四处一致 {#s-8-1}

版本号只有一个源头：`ZincXManagerServer.csproj` 的 `<InformationalVersion>`。

`_publish-aot.ps1:146-172` 的 `Sync-Versions` 把版本写进 7 个工程。脚本先读该字段当默认版本（`:205-211`），再按 `$Version` 回填全部工程。

| 位置 | 字段 | 当前值 | 来源 |
| --- | --- | --- | --- |
| `ZincXManagerServer.csproj:7-9` | `Version` / `FileVersion` / `InformationalVersion` | `0.5.0` / `0.5.0.0` / `b0.5.0` | 主仓，版本源头 |
| 其余 6 个 csproj | 同上三字段 | 同上 | 脚本回填 |
| `neoforge.mods.toml:9` | `version` | `0.5.0` | 手改，必须纯数字 |
| `neoforge.mods.toml:10` | `displayName` | `ZincXManager 登录验证 (ZXMM) b0.5.0` | 手改，带 `b` 前缀 |

回填规则在 `_publish-aot.ps1:148-163`：

- `Version` 与 `FileVersion` 用去掉前导字母的数字版（`b0.5.0` → `0.5.0`）。
- `InformationalVersion` 原样写，保留 `b` 前缀。
- 改文件时沿用原 BOM 状态（`:164-168`）。

模组不在这套回填里。`neoforge.mods.toml:8` 的注释写明：`version` 写 `b0.1.0` 会崩服。玩家看到的版本来自 `displayName` 与启动日志。

`Sync-Versions` 覆盖的 7 个工程（`:149-157`）：Client、Server、Shared、Chat、`tests\ZincXManagerTests`，以及官方仓的 `ZincXManagerOServer` 与 `ZincXManagerLicTool`。

契约程序集现在就是 `ZincXManagerShared`，版本不再单独维护：`ZincXManagerShared.csproj:12-14` 三个字段齐全（`Version` / `FileVersion` / `InformationalVersion`），`Sync-Versions` 的 7 个工程里已含 Shared（`_publish-aot.ps1:149-157`），契约跟着 Shared 的版本走。

## 8.2 打包脚本真实链路 {#s-8-2}

打包只有一个入口：仓库根目录的 `_publish-aot.ps1`。

任务书里提到的 `_refresh-desktop.ps1` 与 `_build-installer.ps1` 在仓里不存在。刷新桌面目录与生成安装包都是这个脚本内部的步骤，见 `:835` 与 `:606`。

脚本分 9 段，段名就是日志里的 `N/7` 前缀：

| 段 | 行号 | 干什么 |
| --- | --- | --- |
| 0/7 | `:186-200` | 前置自检 |
| 1/7 | `:202-239` | 解析版本、同步版本、列出参与构建的端 |
| 2/7 | `:241-513` | Windows 各端编译，Linux job 并行开跑 |
| 2.5/7 | `:395-418` | 聊天宿主（非 AOT，自包含单文件） |
| 2.6/7 | `:419-513` | ZXMS 的 `lib\` 装配 |
| 3/7 | `:514-528` | 等 Linux job 收尾 |
| 4/7 | `:529-575` | macOS 两端 |
| 5/7 | `:576-605` | 模组 jar 与客户端更新日志 |
| 6/7 | `:606-834` | MSI、便携 zip、Linux tar.gz、macOS tar.gz |
| 7/7 | `:835-900` | 刷新桌面交付目录、写 SHA256 |
| 7.5/8 | `:900-956` | 硬校验交付包 |

三条容易踩的实现约束：

1. **ZXMS 不走 AOT**。理由写在 `:375`：插件靠 ALC 加载，只能在 JIT/R2R 下工作。脚本把该端按 R2R 编译，并加 `-p:PublishSingleFile=true`（`:382`）。
2. **ZXMS 单文件会丢框架引用**。`:420-423` 记录：单文件下 TPA 指向 exe 内部，Roslyn 拿不到框架程序集，插件全报 CS0518。做法是另发一份带 `IncludeAllContentForSelfExtract` 的副本跑一次，从解包目录取框架 dll 放进 `lib\`（`:435-436`）。
3. **正式 exe 不能带解包开关**。`:423` 写明：带了运行期把 `AppContext.BaseDirectory` 搬到 `%TEMP%`，`plugins\` 与 `logs\` 全跑偏。

模组 jar 不在脚本里编译。脚本只去 `build\libs` 取现成产物，找不到就抛错（`:579-587`）。

MSI 版本要换算。`Get-MsiVersion`（`:174-184`）把 `x.y.z` 映射成 `x.y.(z*100+修正字母序号)`，三段上限 255.255.65535。

硬校验段是这套脚本的准出闸。每个端只认自己的主 exe 名（`:921-927`），比对 `ProductVersion`。对不上就让打包失败，不靠人记。要跳过校验显式传 `-SkipPackCheck`（`:904`）。

## 8.3 文档站发布 {#s-8-3}

文档站的打包脚本是 `_qa\_pack_site.py`。

`pack-docs.ps1` 与 `_pack-site.ps1` 全仓不存在，旧文写这两个名字是错的。`docs` 目录已改名 `docs-internal`，站点源码在 `ZXMWeb`。

脚本做的事：

- 源目录 `ZXMWeb`，输出目录 `publish`（`:9-11`）。
- `os.walk` 整个目录（`:19`）。
- 跳过 `.user.ini`、`.DS_Store`、`Thumbs.db`（`:13`），跳过 `node_modules`、`.vitepress`、`.git`（`:14`）。
- 用 `ZIP_DEFLATED`，压缩级别 9（`:35`）。
- 产物名 `zxmweb-deploy-<时间戳>.zip`，同名 `.manifest.txt` 记录每个文件的 sha256（`:31-32`、`:47-51`）。
- 写完自检：`testzip` 报 OK 或 BAD（`:54-55`）。

约定：zip 根即站点根（文件头注释 `:1`）。

## 8.4 产物 {#s-8-4}

| 端 | 产物 | 形态 | 关键依赖 |
| --- | --- | --- | --- |
| ZXMS | `ZincXManagerServer.exe` | 单文件 + R2R | 同目录 `lib\` 提供 Roslyn 引用（`:419-513`） |
| ZXMS | `ZincXManagerChat.exe` | 非 AOT，自包含单文件 | `IncludeNativeLibrariesForSelfExtract`（`:403`） |
| ZXMS | `ZincXManagerShared.dll` | 契约程序集，不并进 exe | 刷新桌面时特意保留（`:852-858`） |
| ZXMC | `ZincXManagerClient.exe` + MSI + 便携 zip | AOT 单文件 | MSI 由 `installer\zxmc.wxs` 生成（`:626`） |
| ZXMM | `ZXMM-<版本>.jar` | NeoForge 模组 | 取自 `build\libs`（`:582`） |
| ZXMOS | `ZincXManagerOServer.exe` | AOT 单文件 | 需 `official.lic` 才能起 |
| ZXMTL | `ZincXManagerLicTool.exe` | AOT 单文件 | 许可证签发与校验 |

桌面交付目录由 `$map`（`:838-844`）决定：

| 目录 | 内容 |
| --- | --- |
| `1-官方服务端 ZXMOS` | ZXMOS 产物 |
| `2-子服务端 ZXMS` | ZXMS 产物 |
| `3-客户端 ZXMC` | 客户端与 `UpdateLog.MD` |
| `4-许可证工具 ZXMTL` | 许可证工具 |
| `5-全量测试 ZincXManagerTests` | 测试程序 |
| `6-模组 ZXMM` | 模组 jar（`:880-887`） |

拷贝只做顶层加 `lib\` 整目录（`:851`）。老写法递归拷贝会把 `lib\` 里的 dll 摊回根目录，单文件形态就废了。

ZXMS 刷新前会清掉根目录残留的 dll 与 pdb，只留契约程序集（`:852-858`）。

安装包目录写 `SHA256.txt`，只算本次生成的包（`:889-898`）。

## 8.5 端口与网络约束 {#s-8-5}

| 端口 | 谁监听 | 绑定 | 谁连进来 |
| --- | --- | --- | --- |
| 25565 | MC 服务端 | 由 MC 决定 | 玩家客户端 |
| 21000 | ZXMS | `0.0.0.0`（`Program.cs:2318`） | ZXMC、ZXMM |
| 21300 | 聊天宿主 | `0.0.0.0`（`ZincXManagerChat\Program.cs:82`） | ZXMC |
| 21200 | ZXMM | 只绑回环 | 由 ZXMS 主动连 |
| 25000 | ZXMOS | `0.0.0.0`（官方端 `Program.cs:47`） | ZXMS |
| 25575 | MC RCON | 由 MC 决定 | ZXMS（控制台模式 1） |

端口不是写死的常数：

- `czport` 默认 21000，配置项 `%1~65535`，改完重启（`Program.cs:284`）。
- 聊天端口取 `czport + 300`（`Chat\ChatStartup.cs:34`）。改 `czport` 会连带改聊天端口。
- ZXMM 通道默认 `127.0.0.1:21200`（`Program.cs:143`）。模组侧只绑回环。

公网暴露面只有三个：`czport`、聊天端口、官方端端口。21200 与 RCON 属于本机面。

聊天宿主绑 `0.0.0.0` 的代价要写清：它不校验来源 IP。跨机可用全靠防火墙放行加令牌（`ZincXManagerChat\Program.cs:79-84`）。令牌鉴权在 `:120-156`。

## 8.6 启动自检 {#s-8-6}

### 打包前自检

`0/7` 段（`:186-200`）依次查四件事：

1. PowerShell 7 以上。低版本直接抛错，`ForEach-Object -Parallel` 依赖它。
2. `dotnet` 在 PATH 里。
3. 脚本目录存在。
4. 需要 Linux 或 macOS 产物时 `wsl.exe` 可用。跳过用 `-SkipLinux -SkipMac`。

### 服务端启动自检

`Program.Main`（`Program.cs:2179-2237`）的顺序即自检顺序：

| 步 | 动作 | 失败表现 |
| --- | --- | --- |
| 1 | 打印横幅与版本（`:2185`、`:1577`） | 无 |
| 2 | 开日志文件（`:2187`） | 无 |
| 3 | 读配置（`:2190`） | 重复键直接退出 |
| 4 | 注册模块（`:2200`） | 模块关掉只打告警 |
| 5 | 插件闸（`:2205-2217`） | 死循环检测范围写日志 |
| 6 | 注册命令（`:2220`） | 无 |
| 7 | 连 ZXMM（`:2230-2233`） | 连不上只影响控制台 |
| 8 | 起 TCP 监听（`:2237`） | 端口占用退出码 1 |

配置有重复键时拒绝启动（`Program.cs:1611-1627`），退出码 1，提示删掉其中一行再启动。写侧本来就拒写重复键，读侧此前静默覆盖，这条自检是 2026-12 补的。

官方端多一道许可证检查。`OfficialGuard.RequireOfficial()` 在 `server.Open()` 之前跑（官方端 `Program.cs:1329`），不通过退出码 2。调试可设 `ZXM_ALLOW_UNOFFICIAL=1` 放行。

端口占用导致监听失败时退出码 1（`Program.cs:2326`）。客户端看到的是「目标计算机积极拒绝」。

### 打包产物自检

`7.5/8` 段（`:900-956`）在交付包目录里逐端比对主 exe 的 `ProductVersion`。交付包目录按仓库相对位置找（`:52-64`），也可用环境变量 `ZXM_AOT_PACK` 指定。

<!-- generated from tools/docgen/arch/zxms/08-release.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
