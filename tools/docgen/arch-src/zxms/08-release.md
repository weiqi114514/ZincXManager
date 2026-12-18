# 第 8 章 版本、打包、发布

这一章说清一件事：一次发布要改哪几个版本号、跑哪个脚本、产出哪些包。

## 8.1 版本号来源与同步 {#s-8-1}

版本号只有一个源头：`ZincXManagerServer.csproj` 的 `<InformationalVersion>`。

打包脚本只读不回填。`Resolve-ZxmVersion`（`_pack-common.ps1:93-124`）读 7 个工程的该字段，以 ZXMS 的值为准，其余不一致的列进 `Drift`；没带 `-AllowVersionDrift` 就抛「版本号不一致」。

| 位置 | 字段 | 当前值 | 来源 |
| --- | --- | --- | --- |
| `ZincXManagerServer.csproj:7-9` | `Version` / `FileVersion` / `InformationalVersion` | `0.6.0` / `0.6.0.0` / `b0.6.0` | 主仓，版本源头 |
| 其余 6 个 csproj | 同上三字段 | 同上 | 手改 |
| `neoforge.mods.toml:9` | `version` | `0.6.0` | 手改，必须纯数字 |
| `neoforge.mods.toml:10` | `displayName` | `ZincXManager 登录验证 (ZXMM) b0.6.0` | 手改，带 `b` 前缀 |

三个字段都在 csproj 里手写：`Version` 为 `0.6.0`、`FileVersion` 为 `0.6.0.0`、`InformationalVersion` 为 `b0.6.0`（见上表）。打包脚本只读 `InformationalVersion`：`Get-ProjectInformationalVersion`（`_pack-common.ps1:84-90`）只匹配该元素，不读 `Version` 与 `FileVersion`；`Resolve-ZxmVersion` 在 `_pack-common.ps1:122` 用 `$numeric = $version -replace '^[a-z]+',''` 从 `b0.6.0` 得到数值版 `0.6.0`，只用于打包日志（`_pack-zip.ps1:174`）。

模组另有两道检查：`_pack-zxmm.ps1:32-46` 比对 `build.gradle` 的 `version`；`neoforge.mods.toml` 的 `version` 不是纯数字就告警「NeoForge 会拒绝加载」（`:48-54`）。`neoforge.mods.toml:8` 的注释写明：写 `b0.1.0` 会崩服。

脚本覆盖的 7 个工程（`_pack-common.ps1:96-104`）：Client、Server、Shared、Chat、`tests\ZincXManagerTests`，以及官方仓的 `ZincXManagerOServer` 与 `ZincXManagerLicTool`。

契约程序集现在就是 `ZincXManagerShared`，版本不再单独维护：`ZincXManagerShared.csproj:12-14` 三个字段齐全，上面 7 个工程里已含 Shared（`_pack-common.ps1:99`），契约跟着 Shared 的版本走。

## 8.2 打包脚本真实链路 {#s-8-2}

打包入口是 `_pack\打包全部.bat`，它依次调三个脚本；仓根目录已经不存在 `_publish-aot.ps1`。

| 脚本 | 干什么 |
| --- | --- |
| `_pack\打包全部.bat` | 串起下面三个，额外参数原样透传给 zip |
| `_pack\_pack-zip.ps1` | 六平台 zip 矩阵，主流程 |
| `_pack\_pack-msi.ps1` | ZXMC 的 win-x64 安装包（WiX） |
| `_pack\_pack-zxmm.ps1` | Gradle 构建 ZXMM 并出 jar |
| `_pack\_pack-common.ps1` | 公共函数，被前三个点源载入，不单独运行 |

`_pack-zip.ps1` 的主流程（`:169-344`）：

| 步 | 位置 | 干什么 |
| --- | --- | --- |
| 1 | `:170-172` | 前置检查：`Assert-Toolchain` 查 dotnet 与主仓，`Assert-DotnetIdle` 等已有 dotnet 进程退出 |
| 2 | `:173-180` | 定版本 `Resolve-ZxmVersion`；无 `-AllowVersionDrift` 时有差异直接抛错 |
| 3 | `:182-184` | 建 `_pack\out\<版本>\` |
| 4 | `:186-200` | 选要打的产品；全量跑时先整个删掉对应 Fastout 目录 |
| 5 | `:202-332` | 逐 RID × 产品：publish → 后处理 → 打 zip → 镜像 Fastout |
| 6 | `:334-344` | 写 `SHA256.txt`、打结果表、按失败数 `exit` |

平台矩阵是 `$ALL_RIDS`（`:30`）：win-x64、win-arm64、linux-x64、linux-arm64、osx-x64、osx-arm64。Tests 只出 win-x64；CHAT 也只出 win-x64，并进 ZXMS 目录（`:45-55`）。

三条容易踩的实现约束：

1. **ZXMS 不走 AOT**（`:38`）：插件靠 ALC 加载，只认 JIT/R2R，所以 ZXMS 按 R2R 编并开单文件。AOT 只有 ZXMOS、ZXMC、ZXMTL（`:35`、`:41`、`:44`）。
2. **AOT 只在同构平台上做**（`:227-237`）：arm64 没有 MSVC 交叉链接器、macOS 也不能在 Windows 上编原生码，这两档把 AOT 产品降成单文件自包含；linux-x64 的 AOT 进 WSL 编。
3. **AOT 失败可降级**（`:248-255`）：带 `-AllowNoAotFallback` 时 AOT 编失败会退回自包含再编一次，结果状态记「降级」。

模组 jar 由 `_pack-zxmm.ps1` 自己编：先找 JDK 21（`:67-75`，`-JavaHome` 或 `JDK21_HOME`/`JAVA_HOME`/`JAVA_HOME_21_X64`），再找 gradle（`:77-90`，PATH → `GRADLE_HOME` → 工程 `gradlew.bat`），跑 `cmd /c gradle clean build --console=plain -x test`（`:99`）。不能直接 `& gradle.bat`：守护进程会继承 stdout 管道，等不到 EOF 就卡住，所以输出落临时文件（`:93-105`）。

MSI 版本要换算：`ConvertTo-MsiVersion`（`_pack-msi.ps1:23-32`）把 `x.y.z` 映射成 `x.y.(z*100+修正字母序号)`，三段上限 255.255.65535。

准出靠结果表加退出码：`Write-ResultsTable`（`_pack-common.ps1:456-472`）逐行列出状态，有失败项就让 `_pack-zip.ps1` 非 0 退出。旧脚本那套硬校验段与 `-SkipPackCheck` 随 `_publish-aot.ps1` 一起没了。

## 8.3 文档站发布 {#s-8-3}

文档站的打包脚本是 `_qa\_pack_site.py`。 `_qa\` 不入库（`.gitignore:386`），路径仅供本仓读者核对。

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

zip 名由 `Get-BundleName`（`_pack-common.ps1:141-155`）统一拼：`<产品>-<版本>-<平台>-<架构>.zip`，平台标签只有 `win` / `linux` / `macOS`（`:127-139`）。ZXMC 的 win-x64 包名特意保留 `portable` 字样，客户端更新器只认它（`:144-147`）。

| 端 | 产物 | 形态 | 关键依赖 |
| --- | --- | --- | --- |
| ZXMS | `ZincXManagerServer.exe` | 单文件 + R2R | 同目录 `lib\` 提供 Roslyn 引用（`_pack-zip.ps1:63-72` 的 `Add-ZxmsRuntimeLib`） |
| ZXMS | `ZincXManagerChat.exe` | 非 AOT，自包含单文件 | 与 ZXMS 同目录，随 ZXMS 包一起发（`:50-55`） |
| ZXMS | `ZincXManagerShared.dll` | 契约程序集，不并进 exe | 打包时单独留在根目录 |
| ZXMC | `ZincXManagerClient.exe` + MSI + 便携 zip | AOT 单文件（arm64 与 macOS 降级为非 AOT） | MSI 由 `installer\zxmc.wxs` 生成（`_pack-msi.ps1:49`） |
| ZXMM | `ZXMM-<版本>.jar` | NeoForge 模组 | 取自模组工程的 `build\libs`（`_pack-zxmm.ps1:60`） |
| ZXMOS | `ZincXManagerOServer.exe` | AOT 单文件 | 需 `official.lic` 才能起 |
| ZXMTL | `ZincXManagerLicTool.exe` | AOT 单文件 | 许可证签发与校验 |

桌面「产物」样式由 Fastout 镜像提供，编号目录在 `_pack-zip.ps1:33-45` 的 `Fast` 字段与 `_pack-zxmm.ps1:125`：

| 目录 | 内容 |
| --- | --- |
| `1-官方服务端 ZXMOS` | ZXMOS 产物 |
| `2-子服务端 ZXMS` | ZXMS 产物 |
| `3-客户端 ZXMC` | 客户端与 `UpdateLog.MD`（`_pack-zip.ps1:154-159`） |
| `4-许可证工具 ZXMTL` | 许可证工具 |
| `5-全量测试 ZincXManagerTests` | 测试程序 |
| `6-模组 ZXMM` | `mods\` 里的 jar 与 `config\zxmm.properties` 模板（`:124-136`） |

每个编号目录下再按平台分一层：`Copy-Fastout` 用 `Get-PlatformDir` 得到 `win` / `linux` / `macOS`（`_pack-zip.ps1:137-167`）。Fastout 只存最新——全量跑时先把要重建的目录整个删掉（`:192-200`）。

`SHA256.txt` 落在产物目录，只算本次的 `.zip`、`.msi`、`.jar`：`Write-Sha256File`（`_pack-common.ps1:474-484`）。

## 8.5 端口与网络约束 {#s-8-5}

| 端口 | 谁监听 | 绑定 | 谁连进来 |
| --- | --- | --- | --- |
| 25565 | MC 服务端 | 由 MC 决定 | 玩家客户端 |
| 21000 | ZXMS | `0.0.0.0`（`Program.cs:2384`） | ZXMC、ZXMM |
| 21300 | 聊天宿主 | `0.0.0.0`（`ZincXManagerChat\Program.cs:122`），受聊天连接门卫保护 | ZXMC |
| 21301 | 聊天宿主回环控制口 | 仅 `127.0.0.1`（`ZincXManagerChat\Program.cs:123`）；默认聊天端口 +1，聊天端口为 65535 时取 65534（`Chat\ChatHostRunner.cs:79`） | ZXMS |
| 21200 | ZXMM | 只绑回环 | 由 ZXMS 主动连 |
| 25000 | ZXMOS | `0.0.0.0`（官方端 `Program.cs:26` 默认端口、`:1312` 的 `IPAddress.Any`） | ZXMS |
| 25575 | MC RCON | 由 MC 决定 | ZXMS（控制台模式 1） |

端口不是写死的常数：

- `czport` 默认 21000，配置项 `%1~65535`，改完重启（`Program.cs:289`）。
- 聊天端口未配置 `chatport` 时取 `czport + 300` 并写回配置（`Chat\ChatStartup.cs:113-130`），上限 65535 − 300；改 `czport` 会连带改聊天端口。配置 `chatport`（`%1~65535`）时直接使用该端口，控制端口取聊天端口 + 1（`ChatHostRunner.cs:79`）。
- 自定义 `chatport` 时，端口 `chatport` 与 `chatport+1` 都需可用：控制端口被占用时聊天宿主探活失败，ZXMS 报「控制端口未就绪」。`chatport=65535` 时控制端口取 65534。
- ZXMM 通道默认 `127.0.0.1:21200`（`Program.cs:144`）。模组侧只绑回环。

公网暴露面只有三个：`czport`、聊天端口、官方端端口。21200、21301 与 RCON 属于本机面；21301 只绑回环，不对外放行。

聊天宿主绑 `0.0.0.0`（`ZincXManagerChat\Program.cs:122`）：门卫管来源，令牌管业务鉴权。门卫在 Kestrel 连接阶段、读取 HTTP 前按「黑名单 → 内网放行 → 地区名单」判定，地区名单为空或国家库不可用时拒绝非内网连接（`NetChatConnectionGate.cs:9`、`:25-27`、`ZincXManagerChat\Program.cs:122`）。策略由 ZXMS 经回环控制口推送（`ChatNetPolicyClient.cs`），`/_net/*` 只在控制端口服务回环来源，公网聊天口不暴露（`NetChatPolicyEndpoints.cs:25-50`）。控制端口不得与聊天端口相同（`ChatHostRunner.cs:79`、`ZincXManagerChat\Program.cs:70-74`）。令牌鉴权在 `ZincXManagerChat\Program.cs:175-212`，`TokenChatAuthProvider` 在 `:132` 注册。

## 8.6 启动自检 {#s-8-6}

### 打包前自检

`Assert-Toolchain`（`_pack-common.ps1:78-81`）查两件事：

1. `dotnet` 在 PATH 里，没有就抛「找不到 dotnet，PATH 里没有 .NET SDK」。
2. 主仓目录存在。

`Assert-DotnetIdle`（`:65-77`）再等已有的 dotnet 进程结束：还有 dotnet 在跑就先等 20 秒再看，最多 `-WaitMinutes` 分钟（默认 10，`_pack-zip.ps1:21`），超时抛错而不是硬上——两个构建并行会互相覆盖 `obj\`。

模组脚本另有两道：找不到 `build.gradle` 直接抛错（`_pack-zxmm.ps1:29`），找不到 JDK 21 抛「找不到 JDK 21：设 -JavaHome 或环境变量 JAVA_HOME」（`:73`）。

### 服务端启动自检

`Program.Main`（`Program.cs:2239` 起）的顺序即自检顺序：

| 步 | 动作 | 失败表现 |
| --- | --- | --- |
| 1 | 打印横幅与版本（`:2245`、`:1583`） | 无 |
| 2 | 开日志文件（`:2247`） | 无 |
| 3 | 建插件数据根目录 `PluginDataStore.EnsureRoots`（`:2248`） | 目录不可写时启动失败 |
| 4 | 读配置（`:2251`） | 重复键直接退出 |
| 5 | 初始化网络接入守卫 `InitializeNetGuard`（`:2252`）；注册进程退出钩子：停聊天宿主、停网络守卫（`:2253-2257`） | 地区配置或国家库无效时拒绝非内网连接，不退出 |
| 6 | 注册模块（`:2267`） | 模块关掉只打告警 |
| 7 | 插件闸（`:2272-2283`） | 死循环检测范围写日志 |
| 8 | 注册命令（`:2286`）；本端命令在 `cmd.RegisterZxmsCommands`（`:2495`）挂上 | 无 |
| 9 | 连 ZXMM（`:2296-2299`） | 连不上只影响控制台 |
| 10 | 起 TCP 监听（`:2303` 构造门卫，`:2383-2384` 打开） | 端口占用退出码 1 |

配置有重复键时拒绝启动（`Program.cs:1617-1634`），退出码 1，提示删掉其中一行再启动。写侧本来就拒写重复键，读侧此前静默覆盖，这条自检是 2026-12 补的。

官方端多一道许可证检查。`OfficialGuard.RequireOfficial()` 在 `server.Open()` 之前跑（官方端 `Program.cs:1329`），不通过退出码 2。调试可设 `ZXM_ALLOW_UNOFFICIAL=1` 放行。

端口占用导致监听失败时退出码 1（`Program.cs:2391-2392`）。客户端看到的是「目标计算机积极拒绝」。

### 打包产物自检

旧 `_publish-aot.ps1` 的 `7.5/8` 硬校验段已随之作废，现在靠三样东西兜：

1. 结果表：`Write-ResultsTable`（`_pack-common.ps1:456-472`）逐行列产品、RID、包名、体积、条目数、状态（成功 / 降级 / 失败 / 未做）。
2. 退出码：`_pack-zip.ps1:341-344` 按失败条数 `exit`，非 0 就是有包没打成。
3. `SHA256.txt`：只覆盖本次产物，拿来核对发出去的文件。

「降级」不等于失败：它明确表示这一档是单文件自包含而不是 AOT。

<!-- generated from tools/docgen/arch/zxms/08-release.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
