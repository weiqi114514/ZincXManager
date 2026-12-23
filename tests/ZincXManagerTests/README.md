# ZXM 全量测试（ZincXManagerTests）

> C# 写的命令行回归，共 49 个套件。通过 ProjectReference 引用同仓 Shared / Server / Generator，按需起真实 ZXMS、ZXMOS、ZXMC 进程，走真实协议。

## 怎么跑

1. 进目录：`cd E:\report\ZincXManager\tests\ZincXManagerTests`
2. 设口令：`$env:ZXM_LIC_PASS='ZincXManager-Official-Key'`。套件 5 用这个变量签证；未设置时 4 条红（签证入口令可用 / ZXMTL 签出一张证 / 带证启动并监听 21406 / 日志记了序列号），都是假失败（`Program.cs:497-500`）。
3. 全量：`dotnet run -c Debug`。改过源码先构建；只跑不建加 `--no-build`。
4. 单套件：`dotnet run -c Debug --no-build -- --only 46`；子集：`dotnet run -c Debug --no-build -- --only 45,46,47`。
5. 看总表末行「合计:通过 N / 失败 M　套件 K」。

退出码（`Program.cs:29`、`:1410`）：

| 码 | 含义 |
|---|---|
| 0 | 全部通过 |
| 1 | 至少一条失败（Fatal 也计一条） |
| 2 | `--only` 参数缺失或套件号越界（`Program.cs:1436-1441`、`:1458-1461`） |

前置条件：

- 目标框架 net10.0（`ZincXManagerTests.csproj:5`）。
- 套件按路径取 Debug 产物：ZXMS、ZXMC、ZXMOS、LicTool、Chat（`Program.cs:14-18`）。默认路径都能用环境变量覆盖：`ZXM_TEST_WS`（临时根目录）、`ZXM_TEST_DEBUG_MS`（ZXMS）、`ZXM_TEST_DEBUG_OS`（ZXMOS）、`ZXM_TEST_LIC_TOOL`（LicTool exe）、`ZXM_TEST_DEBUG_CHAT`（聊天宿主）（`Program.cs:6-18`）；套件 11 的客户端目录仍硬编码 `E:\report\ZincXManager\ZincXManagerClient\bin\Debug\net10.0`（`Program.cs:1029-1031`）。跑全量之前先构建这些工程。套件 47 另需探针 exe：`dotnet build tests\ZincXManagerLockProbe\ZincXManagerLockProbe.csproj -c Debug`（不在上面的数组里，套件按 slnx 产物路径自己找）。
- 临时目录默认写到 `G:\文档\deepseek-harness\default-workspace\_zxt\<套件>`（`Ws`，`Program.cs:14`）。换机器设环境变量 `ZXM_TEST_WS` 覆盖，不用改源码（`Program.cs:8-14`）。
- `--only 39m` 是生成器矩阵探针，不走套件编号（`Program.cs:22-26`、`GeneratorSuite.cs:32`）。

## 套件注册约定

- 套件号 = `Program.cs` 里 `if (SuiteFilter.Want())` 块的出现顺序，每块产出一条 `SuiteResult`。
- `Want()` 不管执行与否都推进序号，子集编号不会串位（`Program.cs:1477-1482`）。
- 新增套件块必须同步 `SuiteFilter.TotalSuites`（当前 49，`Program.cs:1418`）。漏改后果：`--only` 把它判成越界（`Program.cs:1458-1461`）。
- 套件显示名带编号前缀，便于总表和 `--only` 对照。
- 子集运行会在总表前打印「（子集：第 N 套件）」（`Program.cs:1398`、`:1427`）。

## 套件清单

| # | 套件 | 覆盖 |
|---|---|---|
| 1 | 冒烟 | ZXMS 起服、3080/3081 加密协商、2000/2001 身份包 |
| 2 | 注册 / 登录 | 注册、登录、错密码被拒、users.json 记机器码与 IP |
| 3 | 公告 / 推送 / 补发 | notice、push、卡片分段、不在线忽略、断线重连补收 |
| 4 | 封禁 / 解封 / 踢线 | bans.json 机器码封禁、ban del 解封、ban user 踢线 |
| 5 | 官方验证 | ZXMTL 机器码 / 签证、无证退出码 2、5021 证明验签、`ZXM_LIC_PASS` |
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
| 48 | ZFile 写入语义探针 | 段位边界、替换保真、编码、拒写；40 条，纯进程内 |
| 49 | 设备身份兜底 | 可信来源 1,2,3、`machine.trust` 热更新、宽松模式、旧客户端与旧账号、封禁与每机名额；218 条，真起 ZXMS |

## 基础设施（Infra.cs）

- `Svc`：整目录复制 Debug 产物、起进程、轮询端口直到就绪、发控制台命令、按 GBK 收集输出。
- `Probe`：纯 C# 探针，做 ECDH 3080/3081 握手、上线、注册、登录（nonce/proof）、收包与等待指定协议号。
- `SuiteResult`：收集断言，`Pass` / `Fail` 分别计数；Fatal 记一条失败；`Note` 只进环境备注，不计分（`Infra.cs:20-31`）。
- 服务端数据目录取 exe 同目录，必须整目录复制，不能只改工作目录（`Infra.cs:63-69`）。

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

- 48 `ZFileProbeSuite`：验 ZFile 写入语义边界，补套件 40 / 44 没覆盖的部分（`ZFileProbeSuite.cs:10-21`）：段位边界、替换保真、编码、拒写与缺陷面。40 条（P01–P40，`ZFileProbeSuite.cs`），纯进程内，不起服务端、不占端口。
- 临时目录 `%TEMP%\zxm-zprobe-<pid>-<ticks>`（`ZFileProbeSuite.cs:27`）。

## 套件 49

- 49 `DeviceIdentitySuite`：验多来源设备身份（`DeviceIdentitySuite.cs:15-19`）。纯逻辑段覆盖来源信任解析、zxdi 信封严格解析与构建、优先级屏蔽与不回退、持久 ID、包尾剥离；另验机器码读取缓存：SMBIOS 表与 ioreg 输出进程内只读一次（`DeviceIdentitySuite.cs:297-366`），冷缓存下异步入口立即返回未完成的 Task，16 路并发冷缓存共享同一信封（`DeviceIdentitySuite.cs:579-599`）。
- 来源 2 六家云元数据（阿里云 / 腾讯云 / AWS / Azure / GCP / 华为云）用假传输，不发真实网络：总预算 1600ms 取消在途请求、AWS 先取 IMDSv2 令牌再取实例 ID（`DeviceIdentitySuite.cs:395-545`）。单请求 500ms 超时只在生产传输 `HttpCloudMetadataTransport`（`CloudInstanceId.cs:69`、`:95`），测试用假传输，不经过它。
- 真起 ZXMS 五段，各用独立目录 `Ws\_zxt\device-default` / `device-hot` / `device-lax` / `device-policy` / `device-legacy-ban`，端口 21570 到 21574（`DeviceIdentitySuite.cs:23-27`、`:713`、`:805`、`:876`、`:933`、`:983`）。五段分别验：缺省 `machine.trust` 写入 `1,2,3` 并生效；`machine.trust` 在 config 模式热改即生效（`:810-864`），重复项规范化，非法值拒绝且不改文件与内存名单；`none` 加 `machine.require=0` 宽松模式，`machine.require` 热改回 `1` 与回 `0`（`:871-924`）；封禁与每机名额只认选中 token（`:928-974`）；合法旧客户端 64 位小写 hex 机器码的封禁与每机名额（`:978-1021`）。不依赖 `ZXM_LIC_PASS` 或官方密钥。
- 218 条（运行期记录数），覆盖旧客户端 64 位小写 hex 机器码的兼容、封禁、每机名额，`machine.require` 热改，畸形信封被拒后账号文件不变，16 路并发冷缓存，SMBIOS / ioreg 只读一次与 null 缓存，慢传输与 AWS 第二次请求被取消；真起服务端的五段依赖 `ZXM_TEST_DEBUG_MS` 指向的 ZXMS Debug 产物。

## 回归基线

2026-12-23 19:50 全量（PR #3 修复轮，test-01 实测，日志 r2-final/full.log）：通过 2410 / 失败 18 / 套件 50 / EXIT 1 / 约 4.5 分钟（实测 269 秒）。
18 项失败都是环境缺失：套件 5 缺官方私钥文件（`official-private.pem` / `official-public.pem`）与 ZXMTL 签出的证（5 项）；套件 9 缺 ZXMOS 交付 exe（1 项）；套件 10 没有 MSI（1 项）；套件 23 聊天宿主缺 `ZXM_NET_CONTROL_SECRET`（两行各 5 项，共 10 项）；套件 47 没找到 LockProbe exe（1 项）。套件 47 先 `dotnet build tests\ZincXManagerLockProbe\ZincXManagerLockProbe.csproj -c Debug`，再 `--only 47`，实测 20 通过 / 0 失败。
总表把套件 23 打印了两行：`ChatChannelSuite.cs` 有三处 `results.Add(r)`，`:127`（聊天宿主 exe 缺失提前 return）、`:202`（510 段数不对提前 return，`:199-204`）、`:276`（finally）；前两处提前 return 仍会走 finally，同一份结果加两次。本次基线走的是 `:202` 加 `:276`（日志里「510 是四段」段数=1，进入该提前返回）。合计行才写「套件 50」，实际是 49 个套件；看套件号，不要按行数数。

需可交互桌面：套件 11 GUI 基线的窗口注入在无桌面或窗口被遮挡时失败，属环境依赖，非回归失败。

以后以最近一次真实全量回归为准，别照抄旧数字。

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
| 临时目录 | 不在仓库内，默认写到 `Ws\_zxt`（`Program.cs:14`），换机用 `ZXM_TEST_WS` 覆盖（`Program.cs:8-14`） |
| 套件 12 站点根 | 站点根是 `ZXMWeb`，根页面 10 个；`arch/index.html` 必须按 `/arch/` 绝对路径构建（`Program.cs:1125-1208`） |
| 套件 44 并发 | ZFile 无文件锁时，两实例并发写同一缺失键可能各插一行；只记环境备注，不计失败（`ZFileGroupSuite.cs:308-336`） |
| 静树判据 | 全量前除了查 `ZincXManagerTests` / `ZincXManagerServer` / 探针进程，还要 `dotnet build-server shutdown` 关掉 `/nodemode:1` 的 MSBuild 常驻节点；只查进程名会漏掉持句柄的构建节点 |
