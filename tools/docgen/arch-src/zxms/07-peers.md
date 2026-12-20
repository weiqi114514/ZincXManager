# 第 7 章 邻居：官方端、模组通道、聊天宿主

这一章说清服务端外的四类对端：官方端 ZXMOS、模组 ZXMM、聊天宿主、许可证工具。

## 7.1 五个程序谁连谁 {#s-7-1}

| 程序 | 角色 | 谁主动连 | 端口 |
|---|---|---|---|
| ZXMC | 客户端 | ZXMC → ZXMS | `czport`，默认 21000 |
| ZXMS | 子服端，本章主角 | 同时是服务端与客户端 | 听 `czport`；主动连聊天宿主回环控制口 `chatport` 加 1（探活与推策略） |
| ZXMOS | 官方端 | ZXMS → ZXMOS | 默认 25000 |
| ZXMM | NeoForge 模组 | ZXMS → ZXMM | 21200，默认只听回环 |
| 聊天宿主 | 独立进程 `ZincXManagerChat.dll` | ZXMS 拉起；ZXMC 走 HTTP | `chatport`，默认 21300（绑 `0.0.0.0`，受聊天连接门卫保护）；回环控制口 `chatport` 加 1，默认 21301，仅绑 `127.0.0.1` |

三条连接都由 ZXMS 主动发起：ZXMS → ZXMOS、ZXMS → ZXMM、ZXMS → 聊天宿主（拉起进程，再由 ZXMC 直连）。

ZXMS 听的 `czport` 在 `Program.cs:2303` 建服务端（传入网络守卫），`:2383` 开始监听；日志写 `[ZXMS] 已开始监听 0.0.0.0:{czport}(czport,ZXMC/ZXMM 从这里接入)`，见 `:2384`。

## 7.2 官方端 ZXMOS {#s-7-2}

官方端是独立仓库：`E:\report\ZincXManager-Official`。ZXMS 这一侧的对接文件在主仓。

### 文件归属

| 文件 | 仓 | 干什么 |
|---|---|---|
| `ZincXManagerOServer\Program.cs`（1985 行） | 官方仓 | 主循环、配置、许可守卫 |
| `ZincXManagerOServer\Blacklist.cs`（9121 B，225 行） | 官方仓 | 子服黑名单 |
| `ZincXManagerOServer\CrossRelay.cs`（10927 B，214 行） | 官方仓 | 跨服消息转发 |
| `ZincXManagerOServer\CrossServer.cs`（4046 B，113 行） | 官方仓 | 跨服寻址 |
| `ZincXManagerOServer\MessageArchive.cs` | 官方仓 | 消息存档，落 `messages.json` |
| `ZincXManagerOServer\Command\ZxmosCommands.cs`（30030 B，714 行） | 官方仓 | 官方端控制台命令 25 条 |
| `ZincXManagerServer\Program.cs` | 主仓 | ZXMS 侧的连接与登录编排 |
| `ZincXManagerShared\Verify\OfficialLicense.cs` | 主仓 | 许可证解析与验签 |
| `ZincXManagerShared\Verify\OfficialHandshake.cs` | 主仓 | 第二层证明 |
| `ZincXManagerShared\Network\Protocol.cs` | 主仓 | 两端共用的协议号 |

### 承担的四件事

1. **账号**：玩家账号存 `User/Data`，子服务端账号存 `User/Data/Servers`：`Program.cs:108`、`:115`。ZXMS 用 `osuser` + `oshash` 登录，没注册过就顺手注册。
2. **头像**：`AccountAvatarReq` / `AccountAvatarAck` / `AccountAvatarSet` 三个号段转发到 `AvatarStore`：`Program.cs:847-875`。跨服取头像走 `AvatarRelay`（`:674`）与 `AvatarRelayAck`（`:687`）。
3. **消息分发**：子服上线发 `SOnline`（1000），官方端回 `SBack`（1001）；客户端上线发 `Conline`（3000），回 `CBack`（3001）；两端自我介绍用 `ServerIdent`（2000）。常量在 `ZincXManagerShared\Network\Protocol.cs:20-29`。存档保留天数由官方端 `msgdays` 控制。
4. **黑名单与封禁**：封禁表落 `bans.json`：`Program.cs:101`。子服的黑名单查询走 `srv blacklist` 命令，实现在 `Blacklist.cs`。

### 端口与启动顺序

`Program.cs:1326-1343` 的顺序固定：

1. 打日志 `[官方验证] 本机机器码:{机器码}`（`:1324`）。
2. 调 `OfficialGuard.RequireOfficial()`（`:1329`）。不通过就退出，退出码 2。
3. 监听 `0.0.0.0:{port}`（`:1332`）。失败退出码 1（`:1337`）。
4. 注册控制台命令（`:1343`）。

端口默认 25000：`Program.cs:26`。

### 控制台命令（25 条）

`ZxmosCommands.cs` 注册 25 条，分六组：

| 组 | 命令 |
|---|---|
| 配置 | `#list`（`:80`） |
| 封禁 | `ban add`、`ban user`、`ban del`、`ban purge`、`ban list`（`:100-132`） |
| 连接 | `net status`、`net clients`、`net close`（`:134-142`） |
| 玩家 | `user list`、`user reg`、`user del`、`user rep`、`user rel`（`:146-162`） |
| 子服 | `srv list`、`srv reg`、`srv del`、`srv rep`、`srv ban`、`srv unban`、`srv blacklist`（`:167-291`） |
| 消息 | `msgdays`、`msg notice`、`msg push`、`msg backget`（`:184-230`） |

配置 6 个键：`name`、`port`、`configver`、`msgdays`、`backget`、`account.maxper`（`Program.cs:75-83`）。

### 端到端加密与两层验证

- 传输层：ZXMS ↔ ZXMOS 走会话加密，密钥协商与包格式见 [第 3 章 协议](./03-protocol.md#s-3-3)。
- 第一层：本机 `official.lic` 必须合法，否则官方端不提供服务：`OfficialGuard.cs:42`、`:57`。
- 第二层：握手时带一次性证明，内容为 `Base64(许可证原文)|nonce|HMAC-SHA256(pepper,nonce)`：`OfficialHandshake.cs:12-20`，ZXMS 侧发起点在 `Program.cs:2687-2715`。
- 调试用绕过口只有环境变量 `ZXM_ALLOW_UNOFFICIAL=1`：`Program.cs:1327-1328`。生产环境不许开。

## 7.3 模组通道（ZXMS 侧） {#s-7-3}

通道只有一条：ZXMS 主动连 ZXMM 的 21200，长连接，一直保持。定义在 `ZincXManagerServer\Zxmm\ZxmmApi.cs`，文件头说明在 `:12-25`。

### 行格式

文本行协议，UTF-8，一行一条，无二进制包头。

| 方向 | 行 | 说明 |
|---|---|---|
| ZXMS → ZXMM | `hello\|令牌` | 模组配了令牌才有这一步（`:17`、发送在 `:202-206`） |
| ZXMM → ZXMS | `id\|本服编号\|本服名称` | 模组连上后先报身份（`:295-310`） |
| ZXMM → ZXMS | `evt\|joined\|玩家名\|IP` | 玩家进服（`:363-389`） |
| ZXMM → ZXMS | `evt\|joining\|玩家名\|IP` | 玩家还在登录阶段（`:325-342`） |
| ZXMM → ZXMS | `evt\|console\|文本` | 控制台持续输出（`:344-360`） |
| ZXMS → ZXMM | `joinok\|玩家名` | 连接阶段放行回执，不是请求方法：登录数组命中、持久登录同 IP 命中、登录确认模块关闭三条正常放行分支发这一行，模组收到立刻放行，不回行（`:403-438`；识别 `ZxmmApi.java:249-253`） |
| ZXMS → ZXMM | `req\|id\|方法\|参数…` | 调方法（`:19`） |
| ZXMM → ZXMS | `res\|id\|ok\|结果` | 调用成功 |
| ZXMM → ZXMS | `res\|id\|err\|原因` | 调用失败 |

四条实现约定：

1. 参数里的竖线发送前换成 `/`，回车换行换成空格：`ZxmmApi.cs:545`。
2. 回执超时 10 秒：`:561`。
3. 30 秒一次 `ping` 探活，没回 `pong` 就断开重连：`:266`、`:278`。
4. `evt|joined` 在 2 秒内同名同 IP 只算一次，防重连重叠：`:369-375`。

文件头注释列了 `hello`、`evt|joined`、`req`、`res` 与 `joinok`（`:17-22`）；`evt|joining` 与 `evt|console` 不在头注释里，照样处理（`:325`、`:344`）。放行回执 `joinok` 在拆字段前单独识别，不进请求分派；不发回执、不回请求行（`ZxmmApi.java:136-146`、`:249-253`）。

### 连接参数

| 参数 | 来源 | 说明 |
|---|---|---|
| 地址 | `zxmmapi` | 默认 `127.0.0.1:21200`（`Program.cs:146`）；config 模式可改：纯端口补成 `127.0.0.1:端口`，可填 `主机:端口`、裸主机名/IPv4、`[IPv6]`、`[IPv6]:端口`，重启生效（`:930-1006`、`:3920-3934`） |
| 令牌 | `zxmmtoken` | 空串表示不校验；可留空（空串写盘，启动时不发 `hello`），非空不能含空白或 `|`，config 模式回执打码，重启生效（`:3936-3950`） |
| 重连间隔 | `zxmm.reconnect` | 单位分钟，`0` = 不自动重连（`Program.cs:155`、`:158`） |

重连策略在 `ZxmmApi.cs:47-51`：断开后等配置的分钟数再试，一次失败只发一次连接，不并发重试。间隔为 0 时日志写 `[ZXMM] 重连间隔为 0,不自动重连;要重连执行控制台命令:zxmm connect`（`:238-241`）。手动重连命令 `zxmm connect` 会打断等待，立刻试一次（`Reconnect()` 在 `:104-135`；`SetReconnectMinutes` 在 `:99-101`）。

多台 MC 服的连接表在 `Data\ZXMMC.dat`，9 段：`Zxms\ZxmmRegistry.cs:58`、`:79-86`。收到模组身份行后自动登记或更新：`ZxmmRegistry.RegisterFromIdentity`（`Zxms\ZxmmRegistry.cs:212-271`）。默认通道在 `CreateZxmmApi` 订阅 `ServerIdentified` 登记，host、port 取 `zxmmapi` 配置（`Program.cs:910-920`）；按登记表逐台建连的通道也订阅，host、port 取该登记项的 Host 与 Port（`Program.cs:1095-1106`）。同 Id 原地只改名称、Host、Port，保留 Token、ConsoleMode、RconHost、RconPort、RconPassword；新 Id 追加一项，Token 为空、ConsoleMode 为 0、RconHost 为空、RconPort 为 25575、RconPassword 为空。编号不大于 0、端口不在 1-65535、名称清洗后为空都丢弃；Host 为空取 127.0.0.1；字段里的 `|` 换成 `/`，换行换成空格。无变化不写盘、不打日志。

### 方法封装与调用点

`ZxmmApi` 对 12 个方法都有封装，ZXMS 侧用上了 5 个：

| 方法 | 封装 | ZXMS 是否调用 |
|---|---|---|
| `kick` | `:393` | 是，`Program.cs:687` |
| `list` | `:484` | 未接线 |
| `info` | `:493` | 未接线 |
| `say` | `:507` | 未接线 |
| `online` | `:500` | 未接线 |
| `console` | `:518` | 是，`Zxms\ConsoleRouter.cs:149` |
| `config` | `:526` | 是，`Zxms\ConsoleRouter.cs:156` |
| `console.tap` | `:522` | 是，`Program.cs:885` |
| `inv` | `:445` | 未接线（C# 名 `InventoryAsync`） |
| `give` | `:457` | 未接线 |
| `take` | `:474` | 未接线 |
| `ping` | `:511` | 是，探活直呼 `CallAsync("ping")`（`:278`），不经 `PingAsync` |

**方法都可用**：「未接线」指 ZXMS 侧当前没有调用方，不等于不能用，也不代表可以删；要用得先在 ZXMS 里补调用方。`PingAsync`（`:511`）本身也零调用，探活直呼的是 `CallAsync`。完整方法表见 [2.4 方法表](../zxmm/02-channel.md#s-2-4)。

踢人不成功必须回 `err`，不能当成功：`KickAsync` 返回 `Ok=false` 表示人不在线或没连上（`:392` 注释）。

模组侧的监听、事件上报、主线程约束、配置项见 [模组通道](../zxmm/02-channel.md) 与 [模组事件](../zxmm/03-events.md)。

## 7.4 聊天宿主 {#s-7-4}

聊天宿主是独立进程，跑 `ZincXManagerChat.dll`，与 ZXMS 用同一份 `chatsecret`：一份密钥管两件事，令牌验签管业务鉴权，策略推送的 HMAC 管控制面。来源拦截在门卫，业务身份在令牌，两者分开。

### 拉起与端口

- ZXMS 启动时拉起子进程：`Chat\ChatStartup.cs:56-83`。
- 可执行文件路径键 `chatexe`，默认 `BaseDirectory\ZincXManagerChat.dll`：`:33`、`:60-64`。
- 端口键 `chatport`，缺省值 = `czport + 300`：`:27`、`:36`。所以 21000 时是 21300。缺失或非法时按偏移算并写回配置（`:113-130`），偏移结果超过 65535 取 65235。
- 数据目录 `Data\chat`：`:66`。
- 拉起成功日志：`[聊天] 聊天宿主已拉起:端口 {port},数据 {data}`：`:82`。
- 拉起失败日志：`[聊天] 聊天宿主控制端口未就绪，请查看启动日志`：`:72`；ZXMS 侧 `Chat\ChatHostRunner.cs:139-149` 在探活失败时记 `[聊天] 聊天宿主控制端口 {ControlPort} 未通过探活`（`:142-144`），有宿主报错时在 `,宿主报错:` 之后追加宿主的 stderr 尾部（`:144`）。
- 探活 `GET http://127.0.0.1:{controlPort}/_net/health`，200 才算在服务：`Chat\ChatHostRunner.cs:246-258`（URL 在 `:250`）。
- 控制端口：`Chat\ChatHostRunner.cs:79` 在未指定时取 `port + 1`，`port` 不小于 65535 时取 65534；聊天宿主自己的默认值同样是 `port == 65535 ? 65534 : port + 1`（`ZincXManagerChat\Program.cs:53`）。入口可用 `--control-port` 覆盖（`:34`、`:53`）；控制端口等于聊天端口时宿主拒绝启动，退出码 2（`:70-74`）。
- 自定义 `chatport` 时 `chatport` 与 `chatport + 1` 都要能监听：聊天口绑 `IPAddress.Any, port`，控制口绑 `IPAddress.Loopback, controlPort`（`ZincXManagerChat\Program.cs:122-123`）。任一不可用，ZXMS 探活控制口失败并停掉宿主（`ChatHostRunner.cs:139-150`、`ChatStartup.cs:69-74`）。

### 启动时的策略来源

- 宿主参数由 ZXMS 组装：`--port`、`--data`、`--control-port`、`--zxms-config`（传 `config.ini` 绝对路径）、`--net-file`（传 `NetConnect.dat` 绝对路径）、`--defer-policy`（`ChatHostRunner.cs:104-114`、`ChatStartup.cs:69-70`）。密钥走环境变量 `ZXM_CHAT_SECRET`（`ChatHostRunner.cs:117`），不放在命令行里（`ZincXManagerChat\Program.cs:57`）。
- 宿主密钥优先读环境变量 `ZXM_CHAT_SECRET`，不足 16 字符再读 `--secret`；仍不足 16 字符写 stderr（行首带 `[Error] [HH:mm:ss] ` 前缀），核心文案 `[Chat] 缺少签名密钥(环境变量 ZXM_CHAT_SECRET 或 --secret),拒绝启动`，并退出 2（`ZincXManagerChat\Program.cs:58-68`，文案在 `:66`）。
- 带 `--defer-policy` 启动：初始地区名单为空，状态「等待宿主推送策略，推送前拒绝非内网连接」，等 ZXMS 推第一条策略（`ZincXManagerChat\Program.cs:76-81`、`ChatHostRunner.cs:114`）。
- 不带 `--defer-policy`：启动时用 `NetPolicyBootstrap.Load` 读 `--zxms-config` 指向的 `config.ini` 里的 `[net] netconnectarea`；无效则名单为空并记 Error `[NetGuard] 连接地区配置无效：{原因}；已拒绝非内网连接，请修正 {路径} 的 [net] netconnectarea 后重启。`（`ZincXManagerChat\Program.cs:82-94`，日志在 `:93`）。
- 黑名单从 `--net-file` 指向的 `NetConnect.dat` 读一次快照（`:97`）；该文件位于 ZXMS 进程当前工作目录，ZXMS 用 `Path.GetFullPath` 转成绝对路径传入（`ChatStartup.cs:70`、`Program.cs:281`、`:1879`），宿主侧的相对路径也按自己的工作目录解析（`NetConnectStore.cs:37-40`）。`--country-db` 缺省 `Data\GeoLite2-Country.mmdb`（`:37`、`:56`、`IpCountryDb.cs:19`）。国家库不可用时记 `[NetGuard] 国家库缺失或无法打开，公网连接将被拒绝。检查文件后重启：{路径}`（`:98`、`:105`）。
- 启动摘要日志：`[NetGuard] 聊天端口={port}，控制端口={controlPort}，{策略状态}，黑名单={n}，国家库可用={bool}。`（`:103`）。
- `--defer-policy` 下策略只来自 ZXMS 推送；不带它时宿主先读配置，之后仍可被 ZXMS 推送覆盖。

### ZXMS 推策略

- ZXMS 拉起宿主并探活控制口成功后，建 `ChatNetPolicyClient(runner.ControlPort, secret, guard.Snapshot)` 并立即推一次（`ChatStartup.cs:77-81`）。
- 此后守卫策略变化回调 `PushChatNetPolicy`（`ChatStartup.cs:85-86`、绑定在 `Program.cs:1880`）；`config` 模式改了 `netconnectarea` 经 `guard.ReplaceAreas` 触发；`net blacklist add` 重复封禁时显式调用委托变量 `refreshChatNetPolicy?.Invoke()`（`ZxmsCommands.cs:91`、`:1241`、`:1270`）；该委托绑定到实现 `ChatStartup.RefreshChatNetPolicy`（`ChatStartup.cs:88-90`，绑定点 `Program.cs:2539`）。
- 客户端只有一条有界通道，容量 1，满时丢最旧（`ChatNetPolicyClient.cs:20-25`）；每条出队时取发送时刻的最新快照（`:45-76` 的 `:61`），连续多次变更最终推的是最新策略。
- 发送：端点 `http://127.0.0.1:{controlPort}/_net/policy`（`:37`）；`HttpClient` 不走代理、不跟随重定向、超时 2 秒（`:47-50`）；方法是 POST，`Content-Type: application/json`（`:96-100`）；请求体 `{"areas":[...],"blacklist":[...]}`（`:82-93`）。
- 头部：`X-ZXM-Timestamp` 为发送时刻 Unix 秒（`:95`、`:101`）；`X-ZXM-Signature` 为 `NetControlAuth.Sign(secret, "POST", "/_net/policy", timestamp, body)`（`:102`）。
- 签名算法（`NetControlAuth.cs`）：规范串 `METHOD大写\nPATH\nunixSeconds\nsha256hex(body)`（`:33-37`），对规范串用密钥 `chatsecret` 的 UTF-8 字节做 HMAC-SHA256，输出小写十六进制（`:14-15`、`:36-37`）。校验时要求密钥非空、签名 64 字符十六进制、时间戳与当前时间差的绝对值不超过 300 秒（`:11`、`:18-31`），用固定时间比较（`:30`）。
- 失败只记日志不抛：401 记 `[网络] 聊天策略推送失败：HTTP 401，请核对 chatsecret`（`:104-105`）；其他非 200 记 `[网络] 聊天策略推送失败：HTTP {状态码}`（`:106-107`）；2 秒超时记 `[网络] 聊天策略推送超时：2 秒内未收到响应，名单变更后重试`（`:115`）；连接失败记 `[网络] 聊天策略推送失败：{HttpRequestError}`（`:119`）。

### 控制面端点与门卫

- 路径常量：健康 `/_net/health`、策略 `/_net/policy`（`NetChatPolicyEndpoints.cs:13-14`）；签名为 `X-ZXM-Timestamp`、`X-ZXM-Signature`（`:15-16`）；请求体上限 1 MiB（`:17`）。中间件注册在路由之前（`ZincXManagerChat\Program.cs:135-137`）。
- 公网聊天口不暴露控制面：中间件先看本地端口，不等于控制端口时，路径以 `/_net` 开头（不区分大小写）直接回 404；其他路径原样放行到聊天路由（`NetChatPolicyEndpoints.cs:25-30`）。控制端口本身只绑回环（`ZincXManagerChat\Program.cs:123`），公网也到不了。
- 控制端口上只服务回环来源：`GET /_net/health` 回 `text/plain` 的 `ok`（`NetChatPolicyEndpoints.cs:33-41`）；`POST /_net/policy` 交给 `ApplyPolicyAsync`（`:44-47`）；其他方法与路径回 404（`:50`）。
- `POST /_net/policy` 的校验顺序（`ApplyPolicyAsync`，`:54-124`）：时间戳头与签名头各恰好 1 个、签名 64 字符、时间戳可解析为整数，否则 401（`:57-64`）；声明长度或流式读取超过 1 MiB 回 413（`:66-81`）；验签失败 401，记 Warning `[NetGuard] 拒绝策略更新，签名校验失败。`（`:88-90`、`:140-144`）；JSON 不是含 `areas`、`blacklist` 两个字符串数组的对象回 400（`:94-111`）；应用失败回 400 `text/plain` 原因（`:113-116`）；成功回 200 `application/json` 的 `{"ok":true}`，记 Info `[NetGuard] 已应用 ZXMS 聊天连接策略。`（`:121-123`）。
- 应用前校验（`NetChatGuardState.ApplyPolicy`，`NetChatGuardState.cs:26-54`）：地区码逐个须为 ISO 官方二字母码，否则「地区名单含无效地区码，只能填写 ISO 官方二字母码。」（`:31`）；黑名单交给 `NetConnectionPolicy` 构造校验，否则「黑名单含无效地址，只填 IPv4 或 IPv6 地址。」（`:40-43`）。无效输入保留原策略（`:25`）。有效时锁内替换策略后，按整份新黑名单调 `NetChatConnectionRegistry.AbortByIp`（`:49-50`）：登记表里同 IP 的连接逐个 `connection.Abort()`（`NetChatConnectionRegistry.cs:18-34`）。空地区名单是合法策略，效果是拒绝全部公网、黑名单照常踢人。
- 门卫（`NetChatConnectionGate.HandleAsync`，`NetChatConnectionGate.cs:27-59`）：挂在聊天口监听上（`ZincXManagerChat\Program.cs:122` 的 `listener.Use(gate.Wrap)`），HTTP 处理之前动手。规范化远端地址，失败按 `InvalidRemote` 拒绝（`:29-33`）；`Evaluate` 不通过就中止连接（`:36-39`、`:61-64`）；通过则登记（`:43`），再 `Evaluate` 复检（`:47`），不通过撤销登记并中止（`:48-50`）；都通过才交给下一环（`:53`），`finally` 里注销（`:55-58`）。
- 门卫判定顺序与主端口同一套（`NetConnectionPolicy.cs:82-96`）：黑名单 → 内网与回环放行 → 地区名单。名单为空按配置无效拒绝，国家库不可用或查不到地区拒绝，地区码在名单内才放行。
- 拒绝日志节流：每秒最多一条 Warning `[NetGuard] 拒绝聊天连接，来源={地址或未知}，原因={原因}。`（`NetChatConnectionGate.cs:12`、`:61-68`）。

### 监听与鉴权

- 宿主聊天口监听 `0.0.0.0:{port}`：`ZincXManagerChat\Program.cs:122`（`IPAddress.Any`），启动日志在 `:139`。来源由聊天连接门卫管，业务鉴权靠 `ChatToken` 令牌。
- 路由前缀 `/chat`：`options.RoutePrefix`，见 `:126-130`。
- 令牌从两处取，先 query 后头：`access_token`（`:186`）、`Authorization: Bearer `（`:189-193`），取不到按匿名，由 BareChat 回 401（`:183-195`）。
- 验签在 `ChatToken.TryVerify`：`:201`，失败返回匿名（`:199-204`）。签名算法 HMAC-SHA256，密钥是 `chatsecret`；校验器 `TokenChatAuthProvider` 注册在 `:132`（类定义 `:175-212`）。
- 令牌最长有效期 7 天：上限常量 `ChatToken.MaxLifetimeSeconds`（`ZincXManagerShared\Chat\ChatToken.cs:18`），签发时截断（`:41`），校验时过期时刻超过当前时间加 7 天也判畸形（`:99`）。聊天宿主 `ZincXManagerChat\Program.cs:41` 另有同值的私有常量 `MaxTokenLifetimeSeconds`（名称不同，仅声明、未用于校验）。

### 频道命名

- 私聊频道名固定 `dm-`，两个编号小的在前：`Chat\ChatChannel.cs:11`、`:16-20`。形如 `dm-2-22`。
- ZXMS 侧拼 URL 用 `http://127.0.0.1:{port}`：`Chat\ChatChannels.cs:62`、`:109`、`:132`。

两端口径必须一致：ZXMS 按本服编号建房，客户端必须用同一个编号算频道名。编号来源见 [第 3 章 协议](./03-protocol.md#s-3-3)。

## 7.5 许可证工具 {#s-7-5}

工具是 ZXMTL，工程在 `E:\report\ZincXManager-Official\ZincXManagerLicTool\`。

| 动作 | 说明 | 位置 |
|---|---|---|
| 签发 | 用私钥签 `official.lic` | `Program.cs:83-137`，`OfficialLicense.Sign` 在 `:130` |
| 校验 | 按公钥验签并检查字段 | `:140-161`，`OfficialLicense.Verify` 在 `:154` |
| 用法 | 控制台打印参数说明（`:181` 提示天数与输出后缀） | `:171-184` |

- 签发：`sign <私钥> <名称> <天数> <输出.lic> [序列号] [--pass <口令>]`；新证只写 `product`、`serial`、`issued`、`name`（`OfficialLicense.cs:179-198`）。
- 校验：`verify <公钥> <official.lic>`。
- `--pass <口令>` 可放在任意位置，按对剔除（`:187-209`）；缺值报 `--pass 缺少口令`（`:195-199`）。口令也可用环境变量 `ZXM_LIC_PASS` 提供（`:211-227`）。
- 签发位置参数只能 4 个或 5 个，否则按用法错退出码 2（`:90-93`）。天数必须是 1-365000 的整数，否则报 `天数必须是 1-365000 的整数:<值>`（`:97-102`）。输出须以 `.lic` 结尾（不区分大小写），否则报 `输出文件必须以 .lic 结尾:<路径>`（`:104-108`）。
- 可选序列号不能为空（`序列号不能为空`，`:114-117`），不能含 `/`、`\` 或以 `.lic` 结尾（`序列号不能像文件路径:<值>`，`:119-122`）；以 `--` 开头时自动生成 `ZX-<yyyyMMddHHmmss>`（`:110-125`）。
- 签发校验失败退出码 2，不写许可证文件（`:294-299`，写盘在 `:131`）。
- `help` 提示 `天数须为 1-365000 的整数,输出须以 .lic 结尾。`（`:181`）；校验位置参数必须正好 2 个，多于或少于 2 个按用法错退出码 2（`:142-150`）。

校验口径（`ZincXManagerShared\Verify\OfficialLicense.cs`）：

- 只读 `official.lic`：先取环境变量 `ZXM_LICENSE`，未设置时读工作目录下的 `official.lic`（`:147-176`）。文件名常量在 `:36`。
- 必需字段只有 `product`，值须为 `ZXMOS`（不区分大小写，`:115-127`）。`serial`、`name`、`issued` 可带，用于展示与审计；旧证里的多余字段忽略，仍可通过验证。
- 失败码与逐字文案：

| 失败码 | 文案 | 位置 |
|---|---|---|
| `no-file` | `没找到许可证 {路径}(把官方签发的 official.lic 放到 exe 同目录)` | `:159-167` |
| `expired` | `许可证已于 yyyy-MM-dd 到期` | `:93-104` |
| `bad-signature` | `签名对不上(许可证被改过,或者不是官方签发的)` | `:107-112` |
| `bad-format` | `许可证是空的`、`许可证解析失败:{原因}`、`许可证校验失败:{原因}`、`许可证缺字段(product 必须有)`、`许可证是给 {product} 的,不是 ZXMOS`、`读许可证失败:{原因}` | `:54-57`、`:65-72`、`:84-87`、`:119-127`、`:172-175` |
| `no-key` | `内置公钥读取失败` | `:59-62` |

消费方有两处：

1. ZXMOS 启动即校验，缺证退出码 2：`ZincXManagerOServer\Program.cs:1329`。
2. ZXMS 的第二层握手校验：`ZincXManagerShared\Verify\OfficialHandshake.cs:12-20`，发起点 `Program.cs:2687-2715`。

许可证字段、签发流程、换机器怎么办，见 [发布与许可](./08-release.md)。

<!-- generated from tools/docgen/arch/zxms/07-peers.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
