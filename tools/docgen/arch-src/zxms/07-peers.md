# 第 7 章 邻居：官方端、模组通道、聊天宿主

这一章说清服务端外的四类对端：官方端 ZXMOS、模组 ZXMM、聊天宿主、许可证工具。

## 7.1 五个程序谁连谁 {#s-7-1}

| 程序 | 角色 | 谁主动连 | 端口 |
|---|---|---|---|
| ZXMC | 客户端 | ZXMC → ZXMS | `czport`，默认 21000 |
| ZXMS | 子服端，本章主角 | 同时是服务端与客户端 | 听 `czport`；听 `chatport` 的健康检查 |
| ZXMOS | 官方端 | ZXMS → ZXMOS | 默认 25000 |
| ZXMM | NeoForge 模组 | ZXMS → ZXMM | 21200，默认只听回环 |
| 聊天宿主 | 独立进程 `ZincXManagerChat.dll` | ZXMS 拉起；ZXMC 走 HTTP | `chatport`，默认 21300 |

三条连接都由 ZXMS 主动发起：ZXMS → ZXMOS、ZXMS → ZXMM、ZXMS → 聊天宿主（拉起进程，再由 ZXMC 直连）。

ZXMS 听的 `czport` 在 `Program.cs:2237`，日志写 `[ZXMS] 已开始监听 0.0.0.0:{czport}(czport,ZXMC/ZXMM 从这里接入)`，见 `:2318`。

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
- 第二层：握手时带一次性证明，内容为 `Base64(许可证原文)|nonce|HMAC-SHA256(pepper,nonce)`：`OfficialHandshake.cs:12-20`，ZXMS 侧发起点在 `Program.cs:2570`。
- 调试用绕过口只有环境变量 `ZXM_ALLOW_UNOFFICIAL=1`：`Program.cs:1327-1328`。生产环境不许开。

## 7.3 模组通道（ZXMS 侧） {#s-7-3}

通道只有一条：ZXMS 主动连 ZXMM 的 21200，长连接，一直保持。定义在 `ZincXManagerServer\Zxmm\ZxmmApi.cs`，文件头说明在 `:12-25`。

### 行格式

文本行协议，UTF-8，一行一条，无二进制包头。

| 方向 | 行 | 说明 |
|---|---|---|
| ZXMS → ZXMM | `hello|令牌` | 模组配了令牌才有这一步（`:17`、发送在 `:200`） |
| ZXMM → ZXMS | `id|本服编号|本服名称` | 模组连上后先报身份（`:291-295`） |
| ZXMM → ZXMS | `evt|joined|玩家名|IP` | 玩家进服（`:359-385`） |
| ZXMM → ZXMS | `evt|joining|玩家名|IP` | 玩家还在登录阶段（`:322-338`） |
| ZXMM → ZXMS | `evt|console|文本` | 控制台持续输出（`:341-355`） |
| ZXMS → ZXMM | `req|id|方法|参数…` | 调方法（`:19`） |
| ZXMM → ZXMS | `res|id|ok|结果` | 调用成功 |
| ZXMM → ZXMS | `res|id|err|原因` | 调用失败 |

四条实现约定：

1. 参数里的竖线发送前换成 `/`，回车换行换成空格：`ZxmmApi.cs:497`。
2. 回执超时 10 秒：`:513`。
3. 30 秒一次 `ping` 探活，没回 `pong` 就断开重连：`:255`、`:262`。
4. `evt|joined` 在 2 秒内同名同 IP 只算一次，防重连重叠：`:364-371`。

文件头注释只列了 `evt|joined` 一条事件，实际还处理 `evt|joining` 与 `evt|console`：`:322`、`:341`。

### 连接参数

| 参数 | 来源 | 说明 |
|---|---|---|
| 地址 | `zxmmapi` | 默认 `127.0.0.1:21200`（`Program.cs:143`） |
| 令牌 | `zxmmtoken` | 空串表示不校验 |
| 重连间隔 | `zxmm.reconnect` | 单位分钟，`0` = 不自动重连（`:151`） |

重连策略在 `ZxmmApi.cs:43-44`：断开后等配置的分钟数再试，一次失败只发一次连接，不并发重试。间隔为 0 时日志写 `[ZXMM] 重连间隔为 0,不自动重连;要重连执行控制台命令:zxmm connect`（`:237`）。手动重连命令 `zxmm connect` 会打断等待，立刻试一次（`:99-120`）。

多台 MC 服的连接表在 `Data\ZXMMC.dat`，9 段：`Zxms\ZxmmRegistry.cs:58`、`:79-86`。

### 方法封装与调用点

`ZxmmApi` 对 12 个方法都有封装，ZXMS 侧用上了 5 个：

| 方法 | 封装 | ZXMS 是否调用 |
|---|---|---|
| `kick` | `:389` | 是，`Program.cs:690` |
| `list` | `:436` | 未接线 |
| `info` | `:445` | 未接线 |
| `say` | `:459` | 未接线 |
| `online` | `:452` | 未接线 |
| `console` | `:470` | 是，`Zxms\ConsoleRouter.cs:149` |
| `config` | `:478` | 是，`Zxms\ConsoleRouter.cs:156` |
| `console.tap` | `:474` | 是，`Program.cs:876` |
| `inv` | `:397` | 未接线（C# 名 `InventoryAsync`） |
| `give` | `:409` | 未接线 |
| `take` | `:426` | 未接线 |
| `ping` | `:463` | 是，探活直呼 `CallAsync("ping")`（`:274`），不经 `PingAsync` |

**方法都可用**：「未接线」指 ZXMS 侧当前没有调用方，不等于不能用，也不代表可以删；要用得先在 ZXMS 里补调用方。`PingAsync`（`:463`）本身也零调用，探活直呼的是 `CallAsync`。完整方法表见 [2.4 方法表](../zxmm/02-channel.md#s-2-4)。

踢人不成功必须回 `err`，不能当成功：`KickAsync` 返回 `Ok=false` 表示人不在线或没连上（`:388` 注释）。

模组侧的监听、事件上报、主线程约束、配置项见 [模组通道](../zxmm/02-channel.md) 与 [模组事件](../zxmm/03-events.md)。

## 7.4 聊天宿主 {#s-7-4}

聊天宿主是独立进程，跑 `ZincXManagerChat.dll`，与 ZXMS 用同一份 `chatsecret` 验签。

### 拉起与端口

- ZXMS 启动时拉起子进程：`Chat\ChatStartup.cs:53-75`。
- 可执行文件路径键 `chatexe`，默认 `BaseDirectory\ZincXManagerChat.dll`：`:31`、`:60`。
- 端口键 `chatport`，缺省值 = `czport + 300`：`:24`、`:34`。所以 21000 时是 21300。
- 数据目录 `Data\chat`：`:63`。
- 拉起成功日志：`[聊天] 聊天宿主已拉起:端口 {port},数据 {data}`：`:73`。
- 拉起失败日志：`[聊天] 聊天宿主启动失败:起不来或端口 {port} 没在听 {exe}(好友聊天不可用)`：`:67-71`。
- 健康检查 `GET http://127.0.0.1:{port}/chat/api/capabilities`：`Chat\ChatHostRunner.cs:192`。

### 监听与鉴权

- 宿主监听 `0.0.0.0:{port}`：`ZincXManagerChat\Program.cs:82`。注释在 `:79-81` 说明理由：只听回环时跨机全是「目标计算机积极拒绝」，鉴权靠令牌，不靠监听地址。
- 路由前缀 `/chat`：`:70`。
- 令牌从两处取，先 query 后头：`access_token`（`:131`）、`Authorization: Bearer `（`:135`）。
- 验签在 `ChatToken.TryVerify`：`:146`。签名算法 HMAC-SHA256，密钥是 `chatsecret`（32 字符）。
- 令牌最长有效期 7 天：`:31`。

### 频道命名

- 私聊频道名固定 `dm-`，两个编号小的在前：`Chat\ChatChannel.cs:11`、`:16-20`。形如 `dm-2-22`。
- ZXMS 侧拼 URL 用 `http://127.0.0.1:{port}`：`Chat\ChatChannels.cs:62`、`:109`、`:132`。

两端口径必须一致：ZXMS 按本服编号建房，客户端必须用同一个编号算频道名。编号来源见 [第 3 章 协议](./03-protocol.md#s-3-3)。

## 7.5 许可证工具 {#s-7-5}

工具是 ZXMTL，工程在 `E:\report\ZincXManager-Official\ZincXManagerLicTool\`。

| 动作 | 说明 | 位置 |
|---|---|---|
| 签发 | 用私钥签 `official.lic` | `Program.cs:101` |
| 校验 | 按公钥验签并检查字段 | `:115-120` |
| 用法 | 控制台打印参数说明 | `:144` |

两个文件必须放在同一目录：`official.lic` 与 `official.key`。

- 文件名常量 `official.lic`：`ZincXManagerShared\Verify\OfficialLicense.cs:38`。
- 必需字段 `product` 与 `keyhash`：`:42-50`。
- 失败文案（逐字）：`许可证是空的`、`许可证解析失败:`、`许可证已于 {date} 到期`、`签名对不上(许可证被改过,或者不是官方签发的)`、`许可证缺字段(product / keyhash 必须有)`、`没找到授权码 official.key(和 official.lic 放同一个目录)`、`授权码和许可证不匹配`：`:69-176`。

消费方有两处：

1. ZXMOS 启动即校验，缺证退出码 2：`ZincXManagerOServer\Program.cs:1326-1329`。
2. ZXMS 的第二层握手校验：`ZincXManagerShared\Verify\OfficialHandshake.cs:12-20`，发起点 `Program.cs:2570`。

许可证字段、签发流程、换机器怎么办，见 [发布与许可](./08-release.md)。

<!-- generated from tools/docgen/arch/zxms/07-peers.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
