# ZXM 全量测试（ZincXManagerTests）

> C# 写的命令行回归，共 52 个套件。通过 ProjectReference 引用同仓 Shared / Server / Generator，按需起真实 ZXMS、ZXMOS、ZXMC 进程，走真实协议。

## 怎么跑

1. 进目录：`cd E:\report\ZincXManager\tests\ZincXManagerTests`
2. 设口令：`$env:ZXM_LIC_PASS='<私钥口令>'`。套件 5 用这个变量签真实许可证；未设置时只有「签证实入口令可用」1 条红，随后提前返回、其余用例不跑，属假失败（`OfficialLicenseCases.cs:72-79`）。ZXMTL 命令行也可用 `--pass <口令>` 传口令。
3. 全量：`dotnet run -c Debug`。改过源码先构建；只跑不建加 `--no-build`。
4. 单套件：`dotnet run -c Debug --no-build -- --only 46`；子集：`dotnet run -c Debug --no-build -- --only 45,46,47`。
5. 看总表末行「合计:通过 N / 失败 M　套件 K」。

退出码（`Program.cs:21`、`:1335`）：

| 码 | 含义 |
|---|---|
| 0 | 全部通过 |
| 1 | 至少一条失败（Fatal 也计一条） |
| 2 | `--only` 参数缺失或套件号越界（`Program.cs:21`、`:1363-1367`、`:1383-1394`） |

前置条件：

- 目标框架 net10.0（`ZincXManagerTests.csproj:5`）。
- 套件按硬编码路径取 Debug 产物：ZXMS、ZXMC、ZXMOS、LicTool、Chat（`Program.cs:7-10`、`:940`）。跑全量之前先构建这五个工程。套件 47 另需探针 exe：`dotnet build tests\ZincXManagerLockProbe\ZincXManagerLockProbe.csproj -c Debug`（不在上面的数组里，套件按 slnx 产物路径自己找）。
- 临时目录固定写到 `G:\文档\deepseek-harness\default-workspace\_zxt\<套件>`（`Ws` 常量，`Program.cs:6`、`:27`）。换机器先改这个常量。
- `--only 39m` 是生成器矩阵探针，不走套件编号（`Program.cs:14-18`、`GeneratorSuite.cs:32`）。

## 套件注册约定

- 套件号 = `Program.cs` 里 `if (SuiteFilter.Want())` 块的出现顺序，每块产出一条 `SuiteResult`。
- `Want()` 不管执行与否都推进序号，子集编号不会串位（`Program.cs:1402-1406`）。
- 新增套件块必须同步 `SuiteFilter.TotalSuites`（当前 52，`Program.cs:1343`）。`--only` 接受的套件号范围是 1 到 52；漏改后果：`--only` 把新套件判成越界（`Program.cs:1383-1386`）。
- 套件显示名带编号前缀，便于总表和 `--only` 对照。
- 子集运行会在总表前打印「（子集：第 N 套件）」（`Program.cs:1323`、`:1352`）。

## 套件清单

| # | 套件 | 覆盖 |
|---|---|---|
| 1 | 冒烟 | ZXMS 起服、3080/3081 加密协商、2000/2001 身份包 |
| 2 | 注册 / 登录 | 注册、登录、错密码被拒、users.json 记机器码与 IP |
| 3 | 公告 / 推送 / 补发 | notice、push、卡片分段、不在线忽略、断线重连补收 |
| 4 | 封禁 / 解封 / 踢线 | bans.json 机器码封禁、ban del 解封、ban user 踢线 |
| 5 | 官方验证 | 许可证签发与校验（进程内 + ZXMTL 命令行）、只认 `official.lic`、旧格式带 keyhash 的证仍放行、`official.key` / `ZXM_KEY` 干扰不生效、缺证 / 过期 / 篡改 / 坏格式 / 缺 product / 错 product 退出码 2、5021 证明验签、`ZXM_LIC_PASS` |
| 6 | 消息存档 | messages.json 结构、过期不补发、未过期照常补发 |
| 7 | 改名 | 2001 下发、info 展示、config 落盘 |
| 8 | 身份码 | 32 位服务端码生成、64 位机器码、重启不变 |
| 9 | AOT 冒烟 | 四个交付包单文件、ZXMS 能起、ZXMOS 无证退出、客户端出窗 |
| 10 | MSI | 体积、数字签名；msiserver 不可用时跳过安装（环境备注） |
| 11 | GUI 注入 | 起客户端、摆窗、Win32 点击 / 键盘注入通道 |
| 12 | 官网 | `ZXMWeb` 根页面清单 10 个、静态资源、站内死链、`arch/index.html` 按 `/arch/` 构建、旧口令页已清除 |
| 13 | ZXMM 链路 | 踢人 / 绑定 / 登录 / 解绑 / 令牌，走 ZXMM 专用通道 |
| 14 | 更新与镜像 | 更新包解析、镜像、注入开窗 |
| 15 | 官方账号绑定 | 绑定、621 在线同意、改绑踢旧玩家 |
| 16 | 白名单与持久登录 | 存储单测：白名单表、持久登录表 |
| 17 | 好友功能 | 编解码、好友档、聊天档，纯存储单测 |
| 18 | 限速器 | 令牌桶，纯内存单测 |
| 19 | 登录失败封禁 | 真起 ZXMS，用错密码连试触发封禁 |
| 20 | 密码密文 | 随机盐 + 迭代，纯内存单测 |
| 21 | 局域网地址上报 | 6032/6033、6021 第五段，真起 ZXMS |
| 22 | 强制更新 | forceupdate / minversion 比对、634 踢线 |
| 23 | 聊天频道号一致 | 510 第四段、好友私聊真收发，起 ZXMOS / ZXMS / 聊天宿主 |
| 24 | 绑定上限 | bindmax 配置、超限拦截、解绑列表，真起 ZXMS + 假 ZXMM |
| 25 | 管理员界面 | 等级判定，纯函数 |
| 26 | 多服数据分离（共享层） | 协议号、分区路径、AsyncLocal |
| 27 | 多服数据分离（端到端） | 真起 ZXMS，走 6070/6071/6072/6073 与配置键 |
| 28 | net close | 连接查找、断开、已离线判定，进程内 |
| 29 | 控制台 | 连接表、RCON 客户端、选路、命令日志，进程内 |
| 30 | 模块系统 | 装配、开关、关闭即不加载，真起 ZXMS |
| 31 | 插件包来源 | zip / 目录、编码、包含库 |
| 32 | 插件运行时 | ALC、宿主、Log、Track |
| 33 | 插件门禁 | 五道门、版本范围 |
| 34 | 依赖图 | 拓扑序、拒收 |
| 35 | 插件编译 | 限额、引用集、诊断文案、缓存 |
| 36 | 插件注入测试 | 边界与敌意输入 |
| 37 | decl 契约 | 导出标记、形态、注入、using |
| 38 | 插件注册表 | 发现、依赖图、启动顺序、停止 |
| 39 | 插件生成器 | 服务包装、跨插件代理、依赖通道 |
| 40 | 配置文件写面 | 只改值、元数据、拒写 |
| 41 | 管理账号免登录 | 记录规则、同机校验，真起 ZXMS |
| 42 | 插件死循环扫描 | whole / enter 两档 |
| 43 | 机器码注册限制 | 每机账号上限、空值补值、换机改写 |
| 44 | 配置项按分组写入 | 新键落位、旧键不搬、拒写不变；31 条，纯进程内 |
| 45 | ZFile 跨进程锁 | config.ini 排队、日志不加锁、超时放弃；21 条，纯进程内 |
| 46 | 插件缺陷回归 | 跨文件契约 / 配置标记 / 残留账目 / 引用集；108 条，纯进程内 |
| 47 | ZFile 锁探针 | 真 4 进程并发写、写读撕裂、外部进程持锁；20 条，进程外 exe |
| 48 | ZFile 写入语义 | 段位边界、替换保真、编码、拒写；40 条，纯进程内 |
| 49 | config 模式专属指令 | #help 列配置模式专属指令、#grouplist 逐行「组名 N个配置项」与 #list 一致、异常参数与退出；29 条，真起 ZXMS |
| 50 | 网络安全 NetGuard | 黑白名单 / 地区 / 限额 / 聊天策略 / 控制口；真起进程 + 真 Socket，纯逻辑进程内 |
| 51 | 插件数据与日志 | PluginLog / PluginData、API 边界、路径越界、并发、启动目录；203 条，纯进程内 + 真起 ZXMS |
| 52 | Config mode 六键设置 | 真起 ZXMS 走 `config` 模式设 `zxmmapi` / `zxmmtoken` / `plugin.deadloop` / `chatport` / `chatsecret` / `netcontrolsecret`，核对回执、落盘、元数据、打码与拒绝矩阵；重启后验连接与令牌；116 条，`ConfigModeSixKeysSuite.cs` |

## 基础设施（Infra.cs）

- `Svc`：整目录复制 Debug 产物、起进程、轮询端口直到就绪、发控制台命令、按 GBK 收集输出。
- `Probe`：纯 C# 探针，做 ECDH 3080/3081 握手、上线、注册、登录（nonce/proof）、收包与等待指定协议号。
- `SuiteResult`：收集断言，`Pass` / `Fail` 分别计数；Fatal 记一条失败；`Note` 只进环境备注，不计分（`Infra.cs:19-31`）。
- 服务端数据目录取 exe 同目录，必须整目录复制，不能只改工作目录（`Infra.cs:61-64`）。

## 套件 44 / 45

- 44 `ZFileGroupSuite`：验配置项按分组写入。新键落位（平文件只追加、已有段插段尾、段缺失在文件末尾新建段）、旧键不搬回、拒写时字节不变；31 条（`ZFileGroupSuite.cs:12-27`）。
- 45 `ZFileLockSuite`：验 ZFile 跨进程锁。加锁后读写、同进程两实例交替写、嵌套读、白名单外文件不加锁、日志不加锁、外部持锁约 2 秒放弃；21 条（`ZFileLockSuite.cs:12-26`、`:105-114`）。纯进程内模拟外部持锁；真多进程探针在 `tests\ZincXManagerLockProbe`，已由套件 47 接入全量。

## 套件 46

- 46 `PluginDefectSuite`：验本轮插件缺陷修复的回归面。跨文件契约 E160、配置 `&` 中文名与拒写守卫、`Stop` 后残留可见、单文件宿主 dll 不进引用集、`enable` 不绕过依赖判定、缺前置与上游不可用时各入口一律拒绝且存活重载保留宿主；108 条断言（运行期记录数，`r.Add` 调用点 50 处），临时插件目录写盘 + `ghost` 前置夹具，不起服务端、不占端口（`PluginDefectSuite.cs`）。

## 套件 47

- 47 `ZFileLockProbeSuite`：起进程外探针 `tests\ZincXManagerLockProbe`（真 4 子进程各写 200 键 / 写读撕裂 / 外部进程持锁 / 超时放弃 / 释放恢复 / 无坏行），解析它的退出码与输出判绿，120 秒超时杀进程树；20 条（`ZFileLockProbeSuite.cs`）。
- 探针 exe 缺失或比源码旧都判红，不自动构建；手工跑 `dotnet run --project tests\ZincXManagerLockProbe -c Debug`。
- 约 11 秒、4–5 个进程，**别和全量回归并行跑**。

## 套件 48

- 48 `ZFileProbeSuite`：验 ZFile 写入语义边界（段位边界 / 替换保真 / 编码 / 拒写）。临时目录 `%TEMP%\zxm-zprobe-<pid>-<ticks>`，纯进程内，不起服务端、不占端口；40 条（`ZFileProbeSuite.cs:10-27`）。

## 套件 49

- 49 `ConfigModeSuite`：验 ZXMS config 模式（全局配置模式，输入 `config` 进入）的专属指令 `#help` 与 `#grouplist`，真起 ZXMS 发控制台命令。默认配置进程用端口 21820、目录 `Ws\_zxt\config-mode`；关模块+半加载进程用端口 21821、目录 `Ws\_zxt\config-mode-off`，`modules=nav.friends,wd.bind,msg,fn.plugin:half`；29 条，文件 540 行（`ConfigModeSuite.cs:21-22`、`:80`、`:262-264`）。
- 回执抓取按组件筛选：只认 `ZxmsCommands` / `CommandHandler` / `ConfigMode` 打出的回执，其他组件的后台日志（如 ZxmmApi、TcpServer、Program 等）一律跳过（`ConfigModeSuite.cs:24-27`、`:384-433`）。返工前审查席 20 次复跑有 3 次假红（回执被后台重连日志挤掉）；返工后测试席连续 20 次 `--only 49` 全绿（29 通过 / 0 失败，EXIT 0，单次约 13.7–29.4 秒）。
- 正常链路：普通 `help` 全文抓作排版基线（首行「可用命令:」、顶层命令两空格缩进、说明列显示宽度 22、末尾空行 + 「输入 help <命令> 查看具体用法」）；`config` 进入；`#help` 正文逐字 7 行（`可用命令:` / `#grouplist` / `#help` / `#list` / `#list <分组名>` / 空行 / `输入 exitc 退出配置模式`，`ConfigModeSuite.cs:30-37`），且与普通 help 同排版（首行相同、两空格缩进、说明列显示宽度 22、末尾空行 + 尾行提示）。
- `#grouplist` 与同次 `#list` 对照：每行 `组名 N个配置项`；组名序列 == `#list` 组头序列；每组 N == 该组 `#list` 数据行数（敏感项与只读项都算）。`#list <首组>` 只含该组头尾与数据行，不含其他组头。
- 排序与空组独立锚点：`#grouplist` 含 `zxms` 组且排在最后；其余组顺序 == 同次 config.ini 各段首次出现顺序（`ConfigModeSuite.cs:152-161`、`:439-465`）；`#list zxms` 只解析出 1 组，数据行数 == `#grouplist` 里 `zxms N个配置项` 的 N，且 N 大于 0（`ConfigModeSuite.cs:188-201`）。
- 异常路径：`#help extra` / `#grouplist extra` 回 Warning「用法:#help（不带参数）」「用法:#grouplist（不带参数）」且不打正文；`#grouplist` 尾随空格按无参处理，正文与正常调用逐字相同；`#nosuch` 回既有未知命令提示「[Command] 未知命令: #nosuch 输入 help 查看可用命令」；`#list 没有这个组名` 回「没有这个分组:没有这个组名（#list 看全部）」；`exitc` 退出，退出后两次 `#grouplist` 正文一致且与配置模式内一致；查询前后 config.ini 字节不变（共享读）。
- 关模块+半加载进程：`msg` 与 `fn.plugin` 两组同时从 `#grouplist` 组名和 `#list` 组头消失；其余组序列 == 默认进程去掉 `msg`、`fn.plugin` 后逐项一致（`ConfigModeSuite.cs:294-309`）。
- 29 条构成：默认进程 23 条 + 关模块+半加载进程 6 条。返工新增 3 条独立锚点断言（zxms 排序、config.ini 段序、`#list zxms`），删去 3 条重复断言（合计相等、掩码单独计数、默认含 msg / 关后不含），总数不变。
- 未覆盖：无可见组时回「没有配置项」仅静态确认（`ConfigMode.cs:313`）；全程控制台指令，无 GUI 操作步骤。

## 套件 50

- 50 `NetGuardSuite`：网络安全线（黑白名单 / 地区 / 限额 / 聊天策略 / 控制口），377 条断言（运行期记录数，2026-12-20 全量实测）。
- 文件：`NetGuardSuite.cs`（入口与纯逻辑段，550 行）、`NetGuardSuite.Startup.cs`（启动配置与迁移，697 行）、`NetGuardSuite.Zxms.cs`（真实 ZXMS 与聊天宿主，520 行）、`NetGuardSuite.Chat.cs`（独立聊天宿主，716 行）、`NetGuardKit.cs`（进程 / HTTP / 原始 TCP 辅助，238 行；独立 NetGuardKit，不依赖 `Infra.cs`）。
- 三条线（`NetGuardSuite.cs:10-15`）：正常与异常行为走真实进程、真实 Socket；纯逻辑（地区名单 / 地址归类 / 限额 / 策略 / 签名 / 存储 / 守卫）进程内直测；易用性量操作步数。只读被测对象，自起临时目录与临时端口，结束清理。
- 纯逻辑段 `RunPureAsync`：249 个官方地区码、`cn, us` 规范化保序去重、非法码与空项拒绝、默认 `CN`；内网与公网地址边界、IPv4 映射 IPv6 归一；`NormalPayloadLimit` 10 MiB 与 `AutoBanPayloadLength` 200 MiB、`Classify` 边界（Allow / Disconnect / AutoBan）；`Packet` 头全大端与往返；策略判定、控制面签名、`NetConnect.dat` 存取、守卫发布与订阅。
- 独立聊天宿主段（`NetGuardSuite.Chat.cs`）：正常启动与策略控制口 `/_net/health`、`/_net/policy`；控制口验签、格式、限额；聊天自身 HTTP 令牌鉴权不受 NetGuard 影响；拉黑回环后旧连接被 Abort、新连接被拒、控制口仍活；旧启动参数 / 缺密钥 / 缺国家库 / 端口冲突；地区配置 fail-closed 与 `--defer-policy` / 推送切换。
- 真实 ZXMS + 聊天宿主段（`NetGuardSuite.Zxms.cs`）：控制口与公网口对照；真实加密握手 + 注册 + 登录；易用性发现路径；控制台黑名单增删查；config 模式热更新；LAN 源地址黑名单拦截、旧连接断开、回环不受影响；真实 LAN 连接发大包头触发限额；正常退出；重启后 `NetConnect.dat` 持久封禁生效；只杀 ZXMS 时 Job 带走聊天子进程。
- 启动配置与迁移段（`NetGuardSuite.Startup.cs`）：`netconnectarea=ZZ` fail-closed 拒外网且不改写配置，config 修正后恢复并推送；`us, cn` 规范化写回 `US,CN` 并生效；旧扁平配置带 `netconnectarea=US` 迁移丢弃旧值、只建 `[net]` 空占位、fail-closed，同进程 config 设 `CN` 热恢复并重启保留；旧扁平不含该键只给 `[net]` 空占位（不是新装，不写 `CN`），首启后不重启即可 config 设 `CN`；已有分组与 `&` 元数据的旧配置升级补空占位仍 fail-closed，config 设 `CN` 热恢复并重启保留。
- 证据：`DumpLogs` 把套件证据日志与临时目录日志副本写到 `_qa\sec-r2\logs\netguard-suite-evidence.log`；`_qa\` 不入库。

## 套件 51

- 51 `PluginDataSuite`：验插件 API 的数据与日志面、启动目录。日志、API 边界、ctx 日志、PluginData 读写接口、路径边界与并发为纯进程内；启动目录由真起 ZXMS 的进程用例覆盖。203 条断言（Windows 运行期记录数；非 Windows 跳过尾点别名一条，为 202 条），文件 1111 行（`PluginDataSuite.cs`）。
- 日志（`RunLogCases`）：`PluginLog` 写 `logs\plg\<id>\<id>-yyyy-MM-dd_HH-mm-ss.log`；构造不建目录、不提前给文件路径；首次写入后 `FilePath` 指向真实文件；行格式 `[等级] [时分秒] [类/线程] [<id>] 消息`（日志等级 Debug / Trace / Info / Warn / Error / Fatal，`Write` 的 Warning 记为 Warn）；同 id 多实例共用一个文件并追加；与主日志分写互不串；不同 id 分目录。
- API 边界（`RunApiBoundaryCases`）：外部动态程序集调 `Logger.Log`、`Logger.EchoToConsole`、`PluginLog.Log` 必须编译失败，派生 `Logger` 调 `Emit` 报 CS0122；`PluginLog` 与 `PluginData` 的实例入口可用；`PluginLoadContext.IsHostAssembly` 与 `BuildLibMap` 排除 9 个宿主 / 契约程序集名（7 个友元 + 现行契约 + 旧契约名 `ZincXManager.PluginApi`），保留正常自定义库，含冒名 dll 的目录包可打开。
- ctx 日志（`RunHostCtxLogCase`）：`PluginHost.TryEnter` 注入的 `ctx.Logger.Info` 与 `ctx.Log` 写同一份插件日志（行内类名分别为插件类与 `PluginHost`）；`ctx.Log(null)` 记 `(null)`；超长行按 `PluginHost.LogMaxChars` 截断并以省略号结尾；与直接 `new PluginLog(id)` 共享文件内容。
- 数据基础（`RunDataBasicsCase`）：静态与实例入口并存且同用 `Data\Plugin\<id>`；`Directory` 为绝对路径；新实例 `OldLine` 为 0；`CreateDat` / `CreateFolder` 的新建、已存在与嵌套；空文件、缺失文件、缺失目录与非法 UTF-8 的错误码；CRLF 与 LF 混合读出三行且行内不带 `\r`，写回 UTF-8 无 BOM、行尾统一 `Environment.NewLine`；非法 UTF-8 写入前读取失败返回 `ReadFailed` 且字节不变；失败路径写插件日志（`ReadFailed` 为 Error）。
- `WriteTextLine`（`RunWriteTextLineCase`）：五种模式（NewLine / Overwrite / Append / Prepend / Replace）在空白行、非空白行、空文件上的落位与 `OldLine`；数字行号越界按末行写；`UP` / `DOWN` 大小写不敏感；行号 `0` / 负数 / 空串 / 非数字、非法 `WriteMode`、`Replace` 缺 `ContentToReplace` 的返回码且文件与 `OldLine` 不变；空白行 `Replace` 返回 `LineIsSpace` 并记 Warn。
- `WriteTextMultiline`（`RunMultilineCase`）：空白目标行原位替换、非空白行后插、`up` / `down`、越界数字追加到末行后、空文件；空数组与 `null` 返回 `WriteSucceeded` 且不写文件；行号 `0` 与负数报 `ValueOutOfRange`。
- `WriteTextReplace`（`RunReplaceCase`）：全文件所有匹配行按模式替换，`OldLine` 为最后写入的物理行；`NewLine` 在原始匹配行后插入且插入行不再参与匹配；`SearchTextNotFound`、`ContentToReplaceNotFound`、匹配空白行 `LineIsSpace`（整次失败，文件不变）、文件不存在 `FileNotFound` 的返回值与日志。
- 键值 Map（`RunMapCase`）：`ReadMapGroup` 组名 Trim 忽略大小写，返回 0 基组头行号与原始行；`ReadMapValue` / `ReadMapKey` 严格 Ordinal，重复键取首行，右侧只裁前导空白；`WriteMap` 的 Write / Del 覆盖全文、指定组、同名多组只动首组、按键值双匹配、只给值、缺键缺值与非法 `Map` 的返回值、落位与 `OldLine`。
- 路径边界（`RunPathBoundaryCase`）：`..`、反斜杠 `..\`、绝对路径 / 盘符、UNC、盘符相对、Windows 尾点别名、`Directory` 越界、静态非法 pluginId 均返回 `PathOutOfRange` 或 `false`；越界不落盘，实例越界写 `[Error]` 插件日志。非 Windows 跳过尾点别名一条并记环境备注。
- 并发（`RunConcurrencyCaseAsync`）：6 线程经两个实例向同一文件追加 180 行，无丢行、无重复、无损坏，并发读取只见完整快照；4 线程写 4 个不同文件各 20 行无串写；同文件两实例共享路径队列，按进入票据先后落盘（`BASE` / `A` / `B`）。
- 根目录与启动（`RunRootLayoutCase`、`RunStartupProcessCases`）：`PluginDataStore.EnsureRoots` 建出 `Plugin\` 与 `Data\Plugin\`；插件配置路径仍为 `Config\<id>.ini`；真起 ZXMS 两次——模块开（端口 21960）与模块关（`modules=nav.friends,wd.bind,msg`，端口 21961）——均监听端口并输出「启动成功」，自动创建 `Plugin\` 与 `Data\Plugin\`。
- 未覆盖：`Temp\.cache` 与 `Temp\.tools` 的实际落盘、不可写回退与告警由套件 35 覆盖，本套件不重复。

## 套件 52

- 52 `ConfigModeSixKeysSuite`：验 config 模式设置六键 `zxmmapi` / `zxmmtoken` / `plugin.deadloop` / `chatport` / `chatsecret` / `netcontrolsecret`，真起 ZXMS 发控制台命令并核对回执、落盘值与元数据。116 条，文件 1013 行（`ConfigModeSixKeysSuite.cs:22`、`:51-77`）。单跑 `--only 52` 实测 116 通过 / 0 失败（约 45 秒，含多次起 ZXMS；日志 `_qa\zxmmapi-config-test\sixkeys\only52-2.log`）。
- 进程与端口：临时目录 `Ws\_zxt\config-sixkeys`，ZXMS 客户端接入端口 21841；首启聊天端口 23141，`zxmmapi` 先写旧值 `127.0.0.1:21971`（`ConfigModeSixKeysSuite.cs:24-32`、`:61-63`、`:761-770`）。P1 结束前写 `chatport 23144`、`zxmmapi 21200`（落盘 `127.0.0.1:21200`）、非空 `zxmmtoken`，P2/P3 重启读取；重启时假 ZXMM TCP 接收端绑 `127.0.0.1:21200`（`:539-559`、`:650-666`、`:947-1012`）。
- P1 正常链路：六键启动后自动补全并带元数据；`config` 一次进入配置模式；`zxmmapi 21200` 回执与落盘为 `127.0.0.1:21200`，日志带「重启 ZXMS 后生效」（`:97-149`）。`zxmmapi` 接受矩阵 12 项：裸端口 `0080` → `127.0.0.1:80`、`1`、`65535`，`地址:端口`、主机名、IPv4、`[IPv6]`、`[IPv6]:port`；拒绝矩阵 22 项（含非法端口、裸 IPv6、方括号 IPv4、竖线、空格、超长主机名），拒绝时回设置失败、原值与文件字节不变（`:151-226`）。
- 六键规则：`zxmmtoken` 可设非空，也可留空（回执「已设置为 空」、落盘 `zxmmtoken=`），拒空格与 `|`；`plugin.deadloop` 只接受 whole / enter，大小写不敏感并写小写；`chatport` 取 1 到 65535，重复设置只留一行最新值；`chatsecret` 至少 16 字符，`netcontrolsecret` 至少 32 字符，两者不能相同（互查拒绝）；所有成功写入保留 `&` 元数据（`:228-419`）。
- 异常路径：缺参数的五个键回用法提示；只读键 `ozname` / `servercode` / `configver` 与不存在键仍拒绝且不改文件；`exitc` 后直接输设置命令不生效，重新 `config` 可继续；`config.ini.lock` 被占用时回设置失败并明说保存失败，等锁超时后返回（实测不短于 1.5 秒、小于 8 秒），文件字节不变、进程不崩，释放锁后重试成功；连发两条 `chatport` 两条回执都成功、最终值为第二条且文件单行（`:421-537`）。
- 回执与打码：敏感键非空成功回执为 `******`，空 `zxmmtoken` 回「已设置为 空」；`#list` 六键显示规范化值与三个 `******`；令牌/密钥命令与 `#list` 的非回显输出、P1 磁盘日志（除 `[ConfigSet] > ` 输入回显行）不含 7 个敏感值明文；P2 启动输出不含令牌明文（`:561-643`、`:685-686`）。
- 重启生效（P2/P3）：启动日志读出「专用通道地址:127.0.0.1:21200」，假 TCP 接收端收到连接；`zxmmtoken` 非空时收到 `hello|令牌`。P2 里再把令牌留空后 P3 重启不发 hello，日志为「令牌校验:关」；手工把 `plugin.deadloop` 写成 `bogus` 后 P3 启动告警「按 whole 使用」、配置表显示 whole，再设 `ENTER` 修正为 enter 并保留元数据（`:650-755`）。
- 易用性观察：正常 `help` 列出 `config` 入口；按表中中文名「ZXMM 接口地址 21200」输入被当未知键（中文名含空格），只记录不阻断（`:111-114`、`:593-602`）。

## 回归基线

2026-12-20 全量（六键修复合入后）：通过 3065 / 失败 1 / 套件 52 / 约 885 秒；唯一失败在套件 5「官方验证(证书/证明)」：`OfficialLicense.Sign` 抛 `[致命] InvalidCipherTextException: pad block corrupted`（`OfficialLicenseCases.cs:96`），属私钥口令环境红，与六键修复无关；套件 5 恢复后预计 3076 通过 / 0 失败 / 52 套件。日志 `_qa\zxmmapi-config-test\sixkeys\full-regression.log`（本地留存，`_qa\` 不入库）。
2026-12-19 全量（两线合入后）：通过 2723 / 失败 0 / 套件 51 / EXIT 0 / 耗时未记录（日志无计时行）；日志 `_qa\sec-r2\final-full.txt`（本地留存，`_qa\` 不入库）。
2026-12-18 23:06 全量（旧基线，返工后测试二进制）：通过 2274 / 失败 0 / 套件 49 / EXIT 0 / 约 9 分 25 秒。
2026-12-13 20:57 全量（旧基线）：通过 2233 / 失败 0 / 套件 48 / EXIT 0 / 约 10 分钟。
2026-12-13 00:16 全量：通过 2193 / 失败 0 / 套件 47 / EXIT 0 / 约 9 分钟。
2026-12-13 00:07 同一套源码漏设 `ZXM_LIC_PASS`：2184 / 4 / 47，4 条全是套件 5 签证假失败（旧测试代码；现行口径见「怎么跑」第 2 步）。
2026-12-12 全量（旧基线）：通过 2191 / 失败 0 / 套件 47 / EXIT 0 / 约 9 分钟。

需可交互桌面：套件 11 GUI 基线的窗口注入在无桌面或窗口被遮挡时失败（实测 2189 / 2），属环境依赖，非回归失败。

接入套件 46 / 47 / 48 之前的 45 套件基线（历史对照）：
2026-12-11 21:29 全量：通过 2061 / 失败 0 / 套件 45 / EXIT 0 / 461.2 秒。

当前基线：3065 通过 / 1 失败 / 52 套件（2026-12-20 实测，约 885 秒；唯一失败为套件 5 私钥口令环境红，与本轮无关；套件 5 恢复后预计 3076 通过 / 0 失败 / 52 套件）；以后以最近一次真实全量回归为准，别照抄旧数字。
2723/51、2274/49 与 2233/48 都是旧基线：2723/51 是接入套件 52 之前的最后一轮全量，2274/49 是接入套件 50 / 51 之前的最后一轮全量，2233/48 为 48 套件时的旧基线；并入后的全量数字以实跑为准。

## 踩过的坑（别重复）

| 坑 | 结论 |
|---|---|
| 数据目录 | ZXMS / ZXMOS 的 config.ini 与 logs 在 exe 同目录，必须整目录复制再起 |
| 控制台编码 | 服务端控制台是 GBK（936），stdin/stdout 都按 GBK |
| 包头 | Id 是 8 字节大端；Type / Flags / Length 也大端 |
| 握手时序 | 收到 381 后要 Task.Delay(150) 再发加密包 |
| 首包 | 服务端连上会先推 2000/2001/2002，要缓存下来 |
| 命令名 | 封禁命令是 ban add / ban user / ban del / ban list |
| 卡片格式 | 种类\|标题\|正文\|来源\|…，种类在第 0 段 |
| 配置覆盖 | 重启不要再用 ini 覆盖，否则 servercode 被重置 |
| 文件占用 | 服务端运行时读 config.ini 要 FileShare.ReadWrite |
| 临时目录 | 不在仓库内，固定写到 `Ws\_zxt`（`Program.cs:6`），换机先改常量 |
| 套件 12 站点根 | 站点根是 `ZXMWeb`，根页面 10 个；`arch/index.html` 必须按 `/arch/` 绝对路径构建（`Program.cs:1041-1104`） |
| 套件 44 并发 | ZFile 无文件锁时，两实例并发写同一缺失键可能各插一行；只记环境备注，不计失败（`ZFileGroupSuite.cs:308-336`） |
| 静树判据 | 全量前除了查 `ZincXManagerTests` / `ZincXManagerServer` / 探针进程，还要 `dotnet build-server shutdown` 关掉 `/nodemode:1` 的 MSBuild 常驻节点；只查进程名会漏掉持句柄的构建节点 |
