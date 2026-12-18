# 第 3 章 通信与协议

这一章说清包怎么排、协议号怎么分段、表和命令表在哪、超了和慢了会怎样。

## 3.1 包头

每条报文是 16 字节包头加负载（`Packet.cs:24`）。

| 偏移 | 长度 | 字段 | 含义 |
| --- | --- | --- | --- |
| 0 | 8 | Id | 消息编号，回包原样带回 |
| 8 | 2 | Type | 协议号，见 3.3 |
| 10 | 2 | Flags | 位 0 为 1 表示负载已加密 |
| 12 | 4 | Length | 负载字节数，不含包头 |
| 16 | Length | Data | 负载，按 UTF-8 解释 |

{{FIG:3-1}}

所有多字节整数一律大端（`Packet.cs:71-80`）。写成小端不报错，只会读出一串离谱的数字。

Flags 只用位 0（`SessionCrypto.cs:55`）。其余位保留，加新位之前先确认对端能忽略。

负载读取上限 10 MiB，即 10 485 760 字节（`NetGuardLimits.cs:18`、`Packet.cs:26-27`）。断言声明长度之前不分配负载缓冲：`Packet.ReadAsync` 读完 16 字节包头就按 Length 判定，超过上限抛 `PacketPayloadTooLargeException`，不带负载（`Packet.cs:98-101`、`PacketPayloadTooLargeException.cs:10-13`）。不分包，也不尝试读完再丢。

超过 10 MiB 时按声明长度分三档（`NetGuardLimits.Classify`，`NetGuardLimits.cs:24-29`，阈值在 `:18`、`:21`）：

| 声明 Length | 处置 | 行为 | 代码坐标 |
| --- | --- | --- | --- |
| 不大于 10 MiB | Allow | 读入负载 | `NetGuardLimits.cs:26` |
| 大于 10 MiB，小于 200 MiB | Disconnect | 只断开当前连接，不封禁；记日志「声明负载 … 超过上限，已断开」 | `NetGuardLimits.cs:27`、`TcpServer.cs:292-306`（日志在 `:303`） |
| 不小于 200 MiB | AutoBan | 断开并自动封禁来源 IP，写入 `NetConnect.dat`，同时踢掉同一 IP 的其他连接 | `NetGuardLimits.cs:28`、`TcpServer.cs:295-300`、`NetGuardService.cs:51-67` |

200 MiB 即 209 715 200 字节。自动封禁走 `NetGuardService.BanOversize`：调 `NetConnectStore.AddAutomatic` 落到进程当前工作目录的 `NetConnect.dat`（`Program.cs:281`、`:1879`；与手动黑名单同一份文件），再刷新策略并通知订阅方（`NetGuardService.cs:61-65`），日志写 `[网络] 自动封禁 {ip}，声明负载 {n} 字节，状态 {Status}。`（`:64`）。写盘失败返回状态 `PersistFailed`：条目仍留在内存并照常生效，重启后丢失（`NetConnectStore.cs:56-57`、`:107-111`、`NetGuardService.cs:51-66`）。

过上限的历史原因：把整张历史消息表塞进一条报文。要传大批数据就分页拉取。

## 3.2 协议号规则

协议号是五位十进制：前两位是段，后三位是段内序号（`Protocol.cs:3-6`）。

举例：`04004` 读作第 04 段第 4 号，常量名 `FriendMsgReceipt`。

常量值写成十进制 `4004`。C# 里 `04004` 是八进制，等于 2052（`Protocol.cs:15`）。

常量定义只有一份，三端共用（`Protocol.cs:3-4`）。业务代码读常量，不写数字。

现在共 88 条协议，另有 1 条段起点标记，合计 89 个常量声明。

段起点标记是 `BusinessFrom = 4000`（`Protocol.cs:415`）。它与 `FriendMsg = 4000`（`Protocol.cs:40`）同值。

段起点不是协议，它只标出「业务包从这里开始」（`Protocol.cs:414`）。

业务包发送时会自动记一条 clients.log，因为段起点这条标记就为这个用途存在。

## 3.3 协议码表

{{TABLE:protocol}}

## 3.4 码表怎么读

表里的「发」是拥有方。方向写错，代码就会对着不该收的一端发。

| 段 | 号段 | 谁在用 | 说明 |
| --- | --- | --- | --- |
| 01 | 1000 | ZXMS ↔ ZXMOS | 子服上线与回执 |
| 02 | 2000 | 任一服务端 → 对端 | 身份、名称、配置 |
| 03 | 3000 | ZXMC ↔ ZXMS | 上线，3080 起是会话加密 |
| 04 | 4000 | ZXMC ↔ ZXMS | 好友私聊、回执、已读 |
| 05 | 5000 | ZXMC ↔ ZXMS，另含官方校验 | 消息、卡片、历史、补发、聊天门牌 |
| 06 | 6000 | ZXMC ↔ ZXMS | 账号、好友数据、服务器列表、控制台 |

加密要求按阶段分三档。

- 2000 到 2002 在明文阶段发，客户端还没密钥（`Program.cs:2319-2325`）。
- 3080 与 3081 本身是明文，它们就是用来换密钥的（`Program.cs:1335-1342`）。
- 6000 起必须有密钥，否则回 `err|客户端版本过旧…`（`Program.cs:1348-1354`）。

号段含义与模块开关的关系见 [第 4 章模块](./04-modules.md#s-4-4)。

## 3.5 命令表

网络黑名单有三条命令（`Command\ZxmsCommands.cs:136-142`），输出前缀都是 `[网络]`：

- `net blacklist list`：打印当前黑名单，每行一个地址；为空回 `[网络] 网络黑名单为空`（`:1219-1238`）。
- `net blacklist add <ip>`：加入手动黑名单。新增后由守卫通知聊天宿主；已在名单里也算成功并再次推送策略（`:1261-1270`）。两种结果都会断开主端口上同 IP 的旧连接（`TcpServer.CloseConnectionsByIpAsync`，`:1266-1267`、`:1291-1301`）；聊天宿主收到策略后按 `NetChatConnectionRegistry.AbortByIp` 中止这些连接。三条命令紧跟在 `net close` 之后注册（`:132-142`），是独立命令，不是 `net` 的子分发；`add` 与 `remove` 共用一个处理函数，只差 `remove` 标志（`:1240-1241`）。
- `net blacklist remove <ip>`：只移出黑名单并刷新策略，不恢复被断开的连接（`:1272-1274`）。

返回文案：新增 `已加入网络黑名单：{ip}`，重复 `网络黑名单已有该 IP：{ip}`，移除 `已移出网络黑名单：{ip}`，不在名单 `网络黑名单没有该 IP：{ip}`，非法输入 `IP 无效，请填写 IPv4 或 IPv6 地址`，落盘失败 `保存 NetConnect.dat 失败，请检查写入权限`（`:1263-1284`）。参数个数不对回用法 `[网络] 用法：net blacklist add <ip>` 或 `remove` 版本（`:1243-1247`）。守卫未启动时回 `[网络] 网络守卫未启动，启动后重试`（`:1227-1231`、`:1250-1254`）。

手动黑名单与自动封禁统一存在进程当前工作目录的 `NetConnect.dat`：不在 `Data\` 下，`Program.cs:281` 定义常量，`:1879` 用 `Path.GetFullPath` 解析，`NetConnectStore.cs:37-40` 的相对路径按当前工作目录解析；聊天宿主启动时接收 ZXMS 传入的同一绝对路径（`Chat\ChatStartup.cs:70`）。它与账号封禁 `bans.json` 是两份文件；见 [6.1](./06-data.md#s-6-1)。

{{TABLE:commands}}

## 3.6 流控与超时

收包是每连接一条队列，队列内严格串行（`PacketDispatcher.cs:53-77`）。

不同连接互不阻塞。慢 handler 只堵它自己那条连接（`TcpServer.cs:36-37`）。

队列容量 256 条，满了让发送方暂停，不丢包（`PacketDispatcher.cs:27`、`PacketDispatcher.cs:30-35`）。

handler 不许等用户。登录确认不阻塞等待，先把人踢下线再等回答（`Program.cs:1124-1133`）。

handler 也不许慢 HTTP 或慢网络。每处外部调用都有上限。

| 调用 | 上限 | 代码坐标 |
| --- | --- | --- |
| 模组方法调用 | 10 秒 | `ZxmmApi.cs:513-514` |
| 聊天宿主 HTTP | 8 秒 | `ChatChannels.cs:29` |
| 归属地查询 | 5 秒 | `GeoLookup.cs:29` |
| RCON 连接 | 3 秒 | `RconHub.cs:20` |
| 登录确认等回答 | 5 分钟 | `Program.cs:2462-2484` |

包速率是令牌桶，默认每秒 30 个（`Program.cs:191`、`RateLimiter.cs:41-53`）。

桶最多攒 2 秒额度，闲久了的桶 10 分钟清掉（`RateLimiter.cs:16`、`RateLimiter.cs:19`）。

速率可在 `packetrate` 改，0 表示不限（`Program.cs:303`）。

超速的包直接丢掉并计数，不回 err（`Program.cs:1294-1300`）。

## 3.7 已废弃协议号

6020 已废弃。定义还在，收到只记一条 Debug（`LoginConfirmModule.cs:19-23`、`Protocol.cs:300`）。

废弃原因：确认改由服务端主动发起 6021，客户端不再需要「申请进服」这一步。

6023 只剩一处用法：登录确认超时时通知模组（`Program.cs:2480`）。

模组改走 21200 文本行协议后，6023 不再作常规回执。新代码不要依赖它。

模组那条通道的形状见 [ZXMM 通道章](../zxmm/02-channel.md#s-2-4)。

## 3.8 连接接入守卫 {#s-3-8}

ZXMS 主端口在建连时判定来源（`TcpServer.cs:154-159`）：先规范化远端地址，再调 `IsRemoteAllowed`，它转给 `_netGuard.Evaluate`，拒绝时直接释放 socket（`TcpServer.cs:206-213`）。连接登记后再复检一次，防止首次判定之后恰好被封禁的地址漏进来；复检不过就注销并关闭（`:174-180`）。

判定顺序、fail-closed 条件与聊天口的同一套规则见 [1.5](./01-overview.md)。按声明负载三档处置见本章 3.1。
