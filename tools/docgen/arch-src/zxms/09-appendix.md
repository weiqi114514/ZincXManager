# 第 9 章 附录

这一章是两张表：源码在哪，出错先看哪。

## 9.1 源码地图 {#s-9-1}

仓分三个，职责不同：

| 仓 | 本地路径 | 分支 | 内容 |
| --- | --- | --- | --- |
| 主仓 | `E:\report\ZincXManager` | `master` | ZXMS、ZXMC、Shared（含插件契约）、tests、文档站、打包脚本 |
| 官方仓 | `E:\report\ZincXManager-Official` | `main` | ZXMOS、ZXMTL |
| 模组工程 | `E:\report\ZincXManagerMod` | 无 git | ZXMM（NeoForge） |

### 主仓 · ZXMS

| 目录 | 关键类 | 看什么 |
| --- | --- | --- |
| 根 | `Program.cs`、`Program.ModuleHandlers.cs`、`MessageArchive.cs` | 启动、配置表、报文分派 |
| `Plugins\` | `PluginGate`、`PluginRegistry`、`PluginHost`、`PluginCompiler`、`PluginLoadContext`、`PluginDataStore`、`PluginConfigStore` | 插件全链路，见[第 5 章](./05-plugins.md) |
| `Plugins\API\` | `PluginData`、`PluginLog`（公开）；`PluginStorage`（`internal static class`） | `Map`、`WriteMode` 是 `PluginData.cs` 里的公开枚举；`PluginStorage` 为内部 id 校验，不是公开 API；整目录链接进契约程序集 `ZincXManagerShared.dll` |
| `Modules\` | 16 个 .cs（14 个业务模块 + 基类 `ServerModule` + 注册表 `ModuleRegistry`） | 模块开关与分组归属 |
| `Command\` | `ZxmsCommands`、`ConfigMode`、`ZxmmConfigMode` | 控制台命令与配置模式 |
| `Zxms\` | `ConsoleRouter`、`RconHub`、`ZxmmRegistry`、`DataSeparation`、`SeparationMigration`、`Servers` | 控制台转发、ZXMM 连接表、数据分离 |
| `Zxmm\` | `ZxmmApi` | 21200 通道客户端 |
| `Chat\` | `ChatStartup`、`ChatHostRunner`、`ChatNetPolicyClient`、`ChatChannels`、`ChatLog` | 聊天宿主拉起、健康检查、把网络策略推到聊天宿主回环控制口 |
| `ZincXManagerChat\`（同仓聊天宿主） | `Program`、`NetChatConnectionGate`、`NetChatConnectionRegistry`、`NetChatGuardState`、`NetChatPolicyEndpoints` | 21300 连接门卫、活动连接表、`/_net/health` 与 `/_net/policy` 回环控制面 |
| `Friends\` | 9 个 `Friend*` | 好友列表、消息、请求、头像、备注 |
| `Login\` | `AutoLoginGuard`、`GeoLookup`、`ReportedClientIp` | 自动登录与来源 IP |

ZXMS 的协议号全在 `ZincXManagerShared\Network\Protocol.cs`。业务代码不写死数字。

### 主仓 · ZXMC

| 目录 | 关键类 | 看什么 |
| --- | --- | --- |
| 根 | `App.axaml.cs`、`AppWindows.cs`、`ClientSession.cs` | 启动、窗口路由、会话 |
| `Modules\` | `ModuleRegistry`、`SectionModule`、`CardModule`、`Cards*` | 功能卡片与分组 |
| `ViewModels\`、`Views\` | `MainViewModel`、`ChatWindow` 等 | 界面绑定 |
| `Chat\` | `ChatApi`、`ChatBridge` | 聊天 HTTP 与 400 通道 |
| `Services\` | `MirrorSettingsStore`、`MirrorSpeedConfig` | 镜像与限速设置 |
| `Logging\` | `UiLogSink`、`LiveLog` | 界面日志 |

### 主仓 · Shared 与契约

| 目录 | 关键类 |
| --- | --- |
| `Account\` | `AvatarStore`、`LoginProof`、`WhitelistStore`、`PasswordHash`、`MachineQuota` |
| `Chat\` | `ChatChannel`、`ChatToken` |
| `Config\` | `ZxmConfigSyntax` |
| `FileIO\` | `ZFile` |
| `Friend\` | `PlayerId`、`ChatLog`、`FriendStore` |
| `History\` | `CardResponses`、`MegBackCommand` |
| `Logging\` | `ILogger`、`StreamLogger`、`LogLevel` |
| `Login\` | `LoginStore` |
| `Modules\` | `ModuleModes`、`ModuleRules` |
| `Network\` | `Protocol`、`TcpServer`、`TcpClient`、`PacketDispatcher`、`RconClient` |
| `Security\` | `SessionCrypto` |
| `Security\NetGuard\` | `NetGuardLimits`、`NetConnectionPolicy`、`NetConnectStore`、`IpCountryDb`、`AreaList`、`NetPolicyBootstrap`、`NetGuardService`、`NetControlAuth`、`IpAddressUtil` | 负载分档上限、来源判定、黑名单读写、离线国家库、地区名单解析、配置装载、策略签名 |
| `Update\` | `VersionRules`、`MirrorDownloader`、`MirrorSpeedPolicy` |
| `Verify\` | `OfficialLicense`、`OfficialGuard`、`OfficialKey`、`OfficialHandshake` |

契约接口与标注特性在 `ZincXManagerShared\Plugins\`：`IZxmPlugin.cs`、`ZxmAttributes.cs`、`PluginIdentity.cs`、`Failures.cs`。公开类型 `PluginData`、`PluginLog`、`Map`、`WriteMode` 的源码在 `ZincXManagerServer\Plugins\API\`，由 `ZincXManagerShared.csproj` 用 `Compile Include="..\ZincXManagerServer\Plugins\API\**\*.cs"` 链接编进同一份 `ZincXManagerShared.dll`；同目录的 `PluginStorage` 是 `internal static class`，为内部 id 校验，不是公开 API。命名空间 `ZincXManager.PluginApi`。

### 官方仓 · ZXMOS 与 ZXMTL

| 文件 | 看什么 |
| --- | --- |
| `ZincXManagerOServer\Program.cs`（1985 行） | 主循环、配置、许可证校验 |
| `ZincXManagerOServer\CrossRelay.cs`（10927 B，214 行） | 跨服消息转发 |
| `ZincXManagerOServer\CrossServer.cs`（4046 B，113 行） | 跨服寻址 |
| `ZincXManagerOServer\Blacklist.cs`（9121 B，225 行） | 子服黑名单 |
| `ZincXManagerOServer\MessageArchive.cs` | 消息存档，落 `messages.json` |
| `ZincXManagerOServer\Command\ZxmosCommands.cs`（30030 B，714 行） | 官方端命令 25 条 |
| `ZincXManagerLicTool\Program.cs` | `sign` 与 `verify` 子命令 |

### 其他目录

| 路径 | 内容 | 注意 |
| --- | --- | --- |
| `tests\ZincXManagerTests\` | 全量回归，按套件分组 | 当前基线 2723 通过 / 0 失败 / 51 套件（2026-12-19 实测） |
| `tools\docgen\arch\`、`arch-src\` | 架构文档源码 | 本文件所在处 |
| `ZXMWeb\` | 文档站源码 | 打包脚本 `_qa\_pack_site.py` |
| `docs-internal\plugins\` | 插件五篇权威文档 | 第 5 章的细节都指向这里 |
| `_qa\` | 打包与回归小脚本 | 被 `.gitignore` 忽略 |
| `_qa\publish-modes\` | `aot-src\`、`libsrc\` 两份镜像 | 副本，不是源码，别改 |
| `obj\`、`_gen\`、`_zxtest-artifacts\` | 生成物 | 不读不引 |

## 9.2 出错先查 {#s-9-2}

先看日志。ZXMS 的日志在 `logs\MLog`，客户端在 `logs\CClient`，命令记录在 `logs\Cmd`（`Program.cs:404`、`:411`、`:412`）。

| 症状 | 先看哪 | 常见原因 |
| --- | --- | --- |
| 进程起一下就退，没有横幅之后的行 | 控制台首行；`Program.cs:1756-1772` | 配置有重复键，程序拒绝加载 |
| 客户端连不上，提示目标计算机积极拒绝 | `logs\MLog` 搜「监听失败」 | 端口被占，退出码 1（`Program.cs:2391-2392`） |
| 监听成功但客户端仍连不上 | `czport` 配置与防火墙 | 端口改过没同步客户端 |
| 首启很慢 | 搜「首启耗时」（`Program.cs:2386-2387`） | 预算 300–900 ms，超了查插件数量 |
| 插件列表为空 | 控制台敲 `plugins` | ZXMS 恒非 AOT（`_pack-zip.ps1:38`），这条风险不成立 |
| 插件没加载 | `plugins errors` | 环形缓冲最近 20 条门禁记录 |
| 插件状态是「未通过检查」 | `plugins info <id>` 加 `plugins errors` | 看错误码，表在[第 5 章](./05-plugins.md#s-5-6) |
| 插件提示缺前置 | `plugins` 末尾的状态行 | 启动期拦截落 `WaitingDeps` |
| 插件进入时才报 E111 | 同上 | 运行期取不到前置，状态是「编译失败：E111」 |
| 模组报错但服务端无感 | `Data\ZXMMC.dat`（`Zxms\ZxmmRegistry.cs:58`） | 连接表 9 段格式，后 4 段可省；收到身份行自动登记或更新（`:212-271`），同 Id 保留令牌与 RCON 配置 |
| 控制台命令没反应 | `Zxms\ConsoleRouter.cs:137` | 控制台模式 0 走 ZXMM，1 走 RCON |
| 好友聊天发不出 | 搜「聊天宿主」两条日志（`Chat\ChatStartup.cs:56-83`） | 宿主没起来或端口没在听 |
| 公网客户端全被拒 | `config.ini` 的 `[net] netconnectarea`；搜 ZXMS 日志 `[网络] 连接地区配置无效`、`[网络] 国家库不可用`，搜聊天宿主日志 `[NetGuard] 连接地区配置无效`、`[NetGuard] 国家库缺失或无法打开`；查当前工作目录的 `NetConnect.dat`（不在 `Data\` 下） | 地区名单为空或非法、国家库缺失或损坏、来源 IP 命中的黑名单或地区不在名单；内网与回环不受地区名单限制，黑名单优先 |
| 聊天 21300 被拒或控制端口未就绪 | 搜 `[NetGuard]` 日志；查 `[net] netconnectarea`、国家库、当前工作目录的 `NetConnect.dat`；查 `chatport` 与 `chatport+1` 是否都可用（`chatport=65535` 时控制端口实际取 65534：`ChatHostRunner.cs:79`、`ZincXManagerChat\Program.cs:53`） | 门卫拒绝（黑名单、地区名单为空或非法、国家库不可用、来源地区不在名单）；控制端口冲突或被占用 |
| 聊天 401 | 查 `chatsecret` | 密钥改过，客户端要重新登录 |
| 玩家进服卡约 3 秒 | 搜 `evt\|joining` 相关日志 | ZXMS 判定放行会回 `joinok`（`ZxmmApi.cs:403-438`），模组收到立刻放行；ZXMS 没连上，或连上后 3 秒内没收到 `joinok` 或拒绝理由，才按 `check.offline` 兜底：1 拒、0 放行；收到拒绝理由直接断开，不读 `check.offline`（`ZxmmApi.java:437-442`、`LoginCheckFeature.java:67-116`） |
| 玩家被踢且提示版本旧 | `forceupdate` 与 `minversion` 配置 | 门槛按 `VersionRules` 比（`VersionRules.cs:54`） |
| 官方端起不来，退出码 2 | 官方端控制台 | 缺 `official.lic`（`Program.cs:1329`） |
| ZXMS 连不上官方端 | `ozip`、`ozport`、`officialcheck` | 对端校验开启时非官方端会断开 |
| 数据串到别的服 | `data-separation` 与 `data-separation-list` | 分离键要列全，改完重启 |
| 配置写进去但重启才生效 | 见[第 6 章](./06-data.md#s-6-6) | 部分键明确要求重启 |
| 手改配置文件丢中文名 | 看 `&` 是否被删 | 值里不许出现「空格 + &」 |

三条容易混的事实：

1. `plugins errors` 是带 `s` 的命令名，裸名不带 `/zxm` 前缀。
2. 插件错误码是 22 个，从 E101 到 E164，不连续。
3. 官方端与子服端是两套程序，官方端不读子服的 `config.ini`。

<!-- generated from tools/docgen/arch/zxms/09-appendix.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
