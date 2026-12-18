# 第 3 章 通信与协议

这一章说清包怎么排、协议号怎么分段、表和命令表在哪、超了和慢了会怎样。

## 3.1 包头 {#s-3-1}

每条报文是 16 字节包头加负载（`Packet.cs:24`）。

| 偏移 | 长度 | 字段 | 含义 |
| --- | --- | --- | --- |
| 0 | 8 | Id | 消息编号，回包原样带回 |
| 8 | 2 | Type | 协议号，见 3.3 |
| 10 | 2 | Flags | 位 0 为 1 表示负载已加密 |
| 12 | 4 | Length | 负载字节数，不含包头 |
| 16 | Length | Data | 负载，按 UTF-8 解释 |


<img src="../img/fig-3-1.png" alt="图 3-1 包头十六字节与负载">

<p class="figcap">图 3-1 包头十六字节与负载</p>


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

## 3.2 协议号规则 {#s-3-2}

协议号是五位十进制：前两位是段，后三位是段内序号（`Protocol.cs:3-6`）。

举例：`04004` 读作第 04 段第 4 号，常量名 `FriendMsgReceipt`。

常量值写成十进制 `4004`。C# 里 `04004` 是八进制，等于 2052（`Protocol.cs:15`）。

常量定义只有一份，三端共用（`Protocol.cs:3-4`）。业务代码读常量，不写数字。

现在共 88 条协议，另有 1 条段起点标记，合计 89 个常量声明。

段起点标记是 `BusinessFrom = 4000`（`Protocol.cs:415`）。它与 `FriendMsg = 4000`（`Protocol.cs:40`）同值。

段起点不是协议，它只标出「业务包从这里开始」（`Protocol.cs:414`）。

业务包发送时会自动记一条 clients.log，因为段起点这条标记就为这个用途存在。

## 3.3 协议码表 {#s-3-3}


| 码 | 常量 | 发 → 收 | 载荷结构 | 含义 | 定义位置 |
| --- | --- | --- | --- | --- | --- |
| 1000 | SOnline | ZXMS → ZXMOS |  | ZXMS → ZXMOS:子服务端上线(握手) | Protocol.cs:20 |
| 1001 | SBack | ZXMOS → ZXMS |  | ZXMOS → ZXMS:收到 | Protocol.cs:21 |
| 2000 | ServerIdent | 服务端 → 对方 | ZXMS" / "ZXMOS | 服务端 → 对方:我是谁( | Protocol.cs:24 |
| 2001 | ServerName | 服务端 → 对方 | 显示名 | 服务端 → 对方:服务端名称( | Protocol.cs:25 |
| 3000 | Conline | ZXMC → 服务端 | ZXMC:<模式> | ZXMC → 服务端:客户端上线( | Protocol.cs:28 |
| 3001 | CBack | 服务端 → ZXMC |  | 服务端 → ZXMC:收到 | Protocol.cs:29 |
| 3080 | SessionHello | ZXMC → ZXMS | 客户端 ECDH 公钥 | ZXMC → ZXMS:客户端 ECDH 公钥 | Protocol.cs:32 |
| 3081 | SessionHelloAck | ZXMS → ZXMC | 服务端 ECDH 公钥 | ZXMS → ZXMC:服务端 ECDH 公钥 | Protocol.cs:33 |
| 4000 | FriendMsg | ZXMC → ZXMS | 对方完整ID\t消息编号\t正文 | 负载 `对方完整ID\t消息编号\t正文` | Protocol.cs:40 |
| 4001 | FriendMsgAck | ZXMC → ZXMS | ok\|消息编号\|序号 | 负载 `ok\|消息编号\|序号` 表示消息已收下并分配了序号, `ok\|消息编号\|序号\|dup` 表示这条之前就收过(重发,没有重复落盘), `err\|原因` 表示没发出去(不是好友 / 目标不对 / 对方不在线且没落盘) | Protocol.cs:47 |
| 4002 | FriendMsgHistory | ZXMC → ZXMS | 对方完整ID\t起点序号 | 要一段聊天记录 | Protocol.cs:53 |
| 4003 | FriendMsgHistoryReply | ZXMS → ZXMC | 序号\t时间\tdirection\t正文 | 聊天记录 | Protocol.cs:59 |
| 4004 | FriendMsgReceipt | 服务端 → 客户端 | 对端完整ID\t消息编号或序号\t状态 | 负载 `对端完整ID\t消息编号或序号\t状态`, 状态 = `delivered`(对方客户端收到了) 或 `read`(对方打开聊天窗看到了) | Protocol.cs:65 |
| 4005 | FriendReadMark | ZXMC → ZXMS | 对端完整ID\t已读到第几号 | 负载 `对端完整ID\t已读到第几号`,服务端据此算未读数并转给对方 | Protocol.cs:70 |
| 5000 | Notice | 服务端 → 客户端 | 消息卡片 | `种类\|标题\|正文\|来源\|主动作\|次动作\|选项` | Protocol.cs:77 |
| 5001 | Push | 服务端 → 客户端 | 目标账号\|卡片 | 命中才投,不命中静默丢弃 | Protocol.cs:83 |
| 6000 | AccountLogin | ZXMC → ZXMS | 名称\|密码密文\|等级\|端\|机器码\|\|nonce\|proof\|版本\|免登录标记 | 登录 | Protocol.cs:93 |
| 6001 | AccountLoginAck | ZXMS → ZXMC | ok\|名称\|ID\|等级\|完整ID | ZXMS → ZXMC:"ok\|名称\|ID\|等级\|完整ID" 或 "err\|原因"(第五段是本服完整ID,老服务端不发时客户端只用编号) | Protocol.cs:94 |
| 6002 | AccountRegister | ZXMC → ZXMS | 名称\|密码密文 | ZXMC → ZXMS:注册, | Protocol.cs:95 |
| 6003 | AccountRegisterAck | ZXMS → ZXMC | ok\|名称\|ID\|等级\|完整ID | ZXMS → ZXMC:"ok\|名称\|ID\|等级\|完整ID" 或 "err\|原因"(第五段同 601) | Protocol.cs:96 |
| 6004 | AccountAvatarReq | ZXMC → ZXMS | （空） | ZXMC → ZXMS:要当前账号的头像( | Protocol.cs:97 |
| 6005 | AccountAvatarAck | ZXMS → ZXMC | ok | ZXMS → ZXMC:图片字节(空 = 没头像);设置头像时回 "ok" / "err\|原因" | Protocol.cs:98 |
| 6006 | AccountAvatarSet |  |  |  | Protocol.cs:99 |
| 6007 | FriendAvatarReq | ZXMC → ZXMS | 对方完整ID\|账户名 | 要一个好显示的头像 | Protocol.cs:105 |
| 6008 | FriendAvatarAck | ZXMS → ZXMC | 账户名\|base64 | 头像 | Protocol.cs:108 |
| 6013 | UserListUp | ZXMS → ZXMOS | ID\|名称\|等级 | 本服账号表(6013 上报) | Protocol.cs:114 |
| 6014 | UserListDown | ZXMOS → ZXMS | 归属服完整ID\|ID\|名称\|等级 | 全网账号表(6014 下发),整份替换 | Protocol.cs:121 |
| 6015 | FriendRelay |  | 来源完整ID\|目标完整ID\|动作\|附加 | 跨服中转(ZNMS 之间经 ZXMOS) | Protocol.cs:127 |
| 6016 | FriendPresence |  | 完整ID\|online\|offline | 好友上下线广播 | Protocol.cs:130 |
| 6017 | ServerNameReport | ZXMS → ZXMOS | 服务端ID\|显示名 | 上报本服显示名 | Protocol.cs:133 |
| 6018 | ServerNameMap | ZXMOS → ZXMS | 服务端ID\t显示名 | 全服显示名表 | Protocol.cs:136 |
| 6048 | AvatarRelay | ZXMS → ZXMOS | 目标服务端ID\|账户名\|请求者完整ID | 跨服要头像 | Protocol.cs:142 |
| 6049 | AvatarRelayAck | ZXMS → ZXMOS | 账户名\|base64\|请求者完整ID | 跨服头像回执 | Protocol.cs:145 |
| 6050 | FriendListQuery | ZXMC → ZXMS | （空） | 要好友列表 | Protocol.cs:150 |
| 6051 | FriendListReply | ZXMS → ZXMC | 。 | 好友列表 | Protocol.cs:153 |
| 6054 | FriendRequest | ZXMC → ZXMS | 完整ID\|验证消息 | 发好友申请 | Protocol.cs:156 |
| 6055 | FriendRequestAck | ZXMS → ZXMC | ok\| | 好友申请回执 | Protocol.cs:159 |
| 6056 | FriendRequestsQuery | ZXMC → ZXMS | （空） | 要"别人发给我的好友申请"列表 | Protocol.cs:162 |
| 6057 | FriendRequestsReply | ZXMS → ZXMC | 申请者完整ID\t验证消息\t时间 | 好友申请列表 | Protocol.cs:165 |
| 6058 | FriendAnswer | ZXMC → ZXMS | 申请者完整ID\|yes\|no | 回答一个申请 | Protocol.cs:168 |
| 6059 | FriendAnswerAck | ZXMS → ZXMC | ok\| | 回答回执 | Protocol.cs:171 |
| 6060 | FriendRemove | ZXMC → ZXMS | 完整ID | 删好友 | Protocol.cs:174 |
| 6061 | FriendRemoveAck | ZXMS → ZXMC | ok\| | 删好友回执 | Protocol.cs:177 |
| 6062 | FriendEvent | ZXMS → ZXMC | 事件\|完整ID | 好友事件推送 | Protocol.cs:180 |
| 6063 | FriendSearch | ZXMC → ZXMS | 关键词 | 搜好友 | Protocol.cs:187 |
| 6064 | FriendSearchReply | ZXMS → ZXMC | 完整ID\|名称\|等级\|来源服 | 搜索结果 | Protocol.cs:194 |
| 6065 | FriendRemark | ZXMC → ZXMS | 对方完整ID\t备注 | ZXMC → ZXMS：设置好友备注 | Protocol.cs:197 |
| 6066 | FriendRemarkAck | ZXMS → ZXMC | ok | ZXMS → ZXMC：设置好友备注的回执 | Protocol.cs:200 |
| 6070 | ServerListReq | ZXMC → ZXMS | （空） | 多服数据分离:ZXMC → ZXMS 要已登记的服务器列表( | Protocol.cs:203 |
| 6071 | ServerList | ZXMS → ZXMC | 空 = 一台都没登记 | ZXMS → ZXMC 服务器列表 | Protocol.cs:208 |
| 6072 | ServerSwitchReq | ZXMC → ZXMS | 目标服务器 ID,十进制 | ZXMC → ZXMS 切换当前服务器( | Protocol.cs:211 |
| 6073 | ServerSwitchAck | ZXMS → ZXMC | ok\|ID | `ok\|ID` 或 `err\|原因` | Protocol.cs:214 |
| 6080 | ConsoleCommand | ZXMC → ZXMS | 服务器ID\|命令 | 控制台:ZXMC → ZXMS 发一条命令 | Protocol.cs:217 |
| 6081 | ConsoleResult | ZXMS → ZXMC | 序号\|ok\|文本 | 控制台:ZXMS → ZXMC 命令结果 | Protocol.cs:220 |
| 6082 | ConsoleOutput | ZXMS → ZXMC | 服务器ID\|一行文本 | 控制台:ZXMS → ZXMC 持续输出推送(桥接模式开着监听时才有) | Protocol.cs:223 |
| 6083 | ConsoleTap | ZXMC → ZXMS | 服务器ID\|1 | 控制台:ZXMC → ZXMS 开关持续输出 | Protocol.cs:226 |
| 6084 | ConsoleServersReq | ZXMC → ZXMS | （空） | 控制台:ZXMC → ZXMS 要能用的服务器清单( | Protocol.cs:229 |
| 6085 | ConsoleServers | ZXMS → ZXMC | ID\|名称\|控制台模式\|桥接在线\|RCON在线 | 控制台:ZXMS → ZXMC 服务器清单 | Protocol.cs:235 |
| 6010 | AccountMigrate | ZXMOS → ZXMS | 名称\|密文\|等级" 每行一条 | 把某些用户账号移交给子服务端(拉黑前先移交,别让玩家丢号) | Protocol.cs:238 |
| 6011 | AccountRename | ZXMS → ZXMOS | 旧名\|新名\|新密文\|机器码\|服务端码 | 改本端子服务端账号的名字(顺带改密码),由控制台 osuser 命令发起 | Protocol.cs:241 |
| 6012 | AccountRenameAck | ZXMOS → ZXMS | ok\|新名 | 改名回执,"ok\|新名" 或 "err\|原因" | Protocol.cs:244 |
| 5002 | CardAction | ZXMC → 服务端 | 动作\|输入\|原卡片 | 玩家点了消息卡片上的按钮 / 选了下拉框 | Protocol.cs:253 |
| 5003 | CardActionAck | 服务端 → ZXMC | ok\|提示文本 | 卡片动作回执,`ok\|提示文本` 或 `err\|原因` | Protocol.cs:256 |
| 5004 | MessageHistory | 服务端 → 客户端 |  | 补发的一条历史消息(一条消息一个包, | Protocol.cs:265 |
| 5005 | MessageHistoryReq | 客户端 → 服务端 | client | 把我还缺的服务端消息给我 | Protocol.cs:272 |
| 5006 | MessageHistoryDone | 服务端 → 客户端 | 补发条数 | 这批补发完了( | Protocol.cs:275 |
| 5007 | MessageAck |  | 消息号,空格分隔 | 507 客户端回执:告诉服务端"这几条我已经收下并落盘了" | Protocol.cs:278 |
| 5008 | MegBackReq | ZXMS → ZXMOS | 查询参数原文 | 要官方端的玩家返回记录(msg backget ... -os) | Protocol.cs:281 |
| 5009 | MegBackAck | ZXMOS → ZXMS |  | 玩家返回记录的查询结果(纯文本,一行一条;err\| 开头表示失败) | Protocol.cs:284 |
| 5010 | ChatHello | ZXMS → ZXMC | 端口\ttoken\t本服完整ID\t自己的账号编号 | 好友聊天后端的端口与凭据(登录成功后发一次) | Protocol.cs:292 |
| 6020 | LoginRequest | ZXMM → ZXMS | 玩家名\|玩家IP | 6020 LoginRequest:ZXMM → ZXMS | Protocol.cs:300 |
| 6021 | LoginAsk | ZXMS → ZXMC | 请求ID\|玩家名\|玩家IP\|归属地 | 6021 LoginAsk:ZXMS → ZXMC | Protocol.cs:306 |
| 6022 | LoginAnswer | ZXMC → ZXMS | 请求ID\|yes | 622 LoginAnswer:ZXMC → ZXMS | Protocol.cs:309 |
| 6023 | LoginResult | ZXMS → ZXMM | 请求ID\|ok\|no\|timeout\|玩家名\|ZXM账号名\|ZXM账号ID | 6023 LoginResult:ZXMS → ZXMM | Protocol.cs:314 |
| 6024 | LoginTimeout | ZXMS → ZXMC | 请求ID\|玩家名 | 624 LoginTimeout:ZXMS → ZXMC | Protocol.cs:317 |
| 6025 | BindNotice | ZXMM → ZXMS | 绑定码\|玩家名 | 625 BindNotice:ZXMM → ZXMS | Protocol.cs:320 |
| 6026 | BindApply | ZXMC → ZXMS | 绑定码 | 626 BindApply:ZXMC → ZXMS | Protocol.cs:323 |
| 6027 | BindAck | ZXMS → ZXMC | pending\|确认令牌\|玩家名 | 校验码通过但还没绑时回 `pending\|确认令牌\|玩家名`, 用户二次确认后回 `ok\|玩家名`,其它失败 `err\|原因` | Protocol.cs:329 |
| 6028 | Unbind | ZXMC → ZXMS | 要解绑的 MC 玩家名 | `ok\|玩家名,玩家名` 或 `err\|原因` | Protocol.cs:336 |
| 6029 | BindQuery | ZXMM → ZXMS | 玩家名 | 6029 BindQuery:ZXMM → ZXMS | Protocol.cs:342 |
| 6030 | BindList | ZXMS → ZXMM | 玩家名=ZXM账号名 | 6030 BindList:ZXMS → ZXMM / ZXMC | Protocol.cs:348 |
| 6031 | BindConfirm | ZXMC → ZXMS | 确认令牌 | 6031 BindConfirm:ZXMC → ZXMS | Protocol.cs:354 |
| 6032 | ClientIpReport | ZXMC → ZXMS | IP 文本 | ZXMC 经 frp 隧道连进来时,ZXMS 侧看到的连接地址是隧道对端(127.0.0.1), 登录弹窗里给玩家看的 IP 与归属地都失去意义 | Protocol.cs:366 |
| 6033 | ClientIpAsk | ZXMS → ZXMC | （空） | 玩家进服不能卡在客户端回包上,这次没赶上就下一次进服生效 | Protocol.cs:373 |
| 6034 | ClientTooOld | ZXMS → ZXMC | 给玩家看的一句话 | 版本不够时重连一百次也还是被踢,只会刷日志 | Protocol.cs:383 |
| 2002 | ServerConfig | 服务端 → 客户端 | 按行 | 服务端配置(客户端连上后下发一次), | Protocol.cs:400 |
| 5020 | OfficialChallenge |  | 32 位十六进制 nonce | 要一张"你确实是官方服务端"的证明(官方验证第二层) | Protocol.cs:403 |
| 5021 | OfficialProof |  | Base64 | 证明自己 | Protocol.cs:412 |
| 4000 | BusinessFrom |  |  | 业务包起始编号:4xx 及以上算业务包,发送时会自动记 clients.log | Protocol.cs:415 |

共 89 行：88 条协议（含 1 条与段起点同值）；全部取自 Protocol.cs；载荷结构缺 7 条（源码注释没写，留空）。


## 3.4 码表怎么读 {#s-3-4}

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

## 3.5 命令表 {#s-3-5}

网络黑名单有三条命令（`Command\ZxmsCommands.cs:136-142`），输出前缀都是 `[网络]`：

- `net blacklist list`：打印当前黑名单，每行一个地址；为空回 `[网络] 网络黑名单为空`（`:1219-1238`）。
- `net blacklist add <ip>`：加入手动黑名单。新增后由守卫通知聊天宿主；已在名单里也算成功并再次推送策略（`:1261-1270`）。两种结果都会断开主端口上同 IP 的旧连接（`TcpServer.CloseConnectionsByIpAsync`，`:1266-1267`、`:1291-1301`）；聊天宿主收到策略后按 `NetChatConnectionRegistry.AbortByIp` 中止这些连接。三条命令紧跟在 `net close` 之后注册（`:132-142`），是独立命令，不是 `net` 的子分发；`add` 与 `remove` 共用一个处理函数，只差 `remove` 标志（`:1240-1241`）。
- `net blacklist remove <ip>`：只移出黑名单并刷新策略，不恢复被断开的连接（`:1272-1274`）。

返回文案：新增 `已加入网络黑名单：{ip}`，重复 `网络黑名单已有该 IP：{ip}`，移除 `已移出网络黑名单：{ip}`，不在名单 `网络黑名单没有该 IP：{ip}`，非法输入 `IP 无效，请填写 IPv4 或 IPv6 地址`，落盘失败 `保存 NetConnect.dat 失败，请检查写入权限`（`:1263-1284`）。参数个数不对回用法 `[网络] 用法：net blacklist add <ip>` 或 `remove` 版本（`:1243-1247`）。守卫未启动时回 `[网络] 网络守卫未启动，启动后重试`（`:1227-1231`、`:1250-1254`）。

手动黑名单与自动封禁统一存在进程当前工作目录的 `NetConnect.dat`：不在 `Data\` 下，`Program.cs:281` 定义常量，`:1879` 用 `Path.GetFullPath` 解析，`NetConnectStore.cs:37-40` 的相对路径按当前工作目录解析；聊天宿主启动时接收 ZXMS 传入的同一绝对路径（`Chat\ChatStartup.cs:70`）。它与账号封禁 `bans.json` 是两份文件；见 [6.1](./06-data.md#s-6-1)。


| 程序 | 命令 | 定义位置 |
| --- | --- | --- |
| ZXMS 子服务端 | zxmm connect | ZincXManagerServer/Command/ZxmsCommands.cs:100 |
| ZXMS 子服务端 | zxmm status | ZincXManagerServer/Command/ZxmsCommands.cs:104 |
| ZXMS 子服务端 | zxmm config | ZincXManagerServer/Command/ZxmsCommands.cs:111 |
| ZXMS 子服务端 | net status | ZincXManagerServer/Command/ZxmsCommands.cs:115 |
| ZXMS 子服务端 | net clients | ZincXManagerServer/Command/ZxmsCommands.cs:119 |
| ZXMS 子服务端 | net reconnect | ZincXManagerServer/Command/ZxmsCommands.cs:123 |
| ZXMS 子服务端 | net close | ZincXManagerServer/Command/ZxmsCommands.cs:132 |
| ZXMS 子服务端 | net blacklist list | ZincXManagerServer/Command/ZxmsCommands.cs:136 |
| ZXMS 子服务端 | net blacklist add | ZincXManagerServer/Command/ZxmsCommands.cs:138 |
| ZXMS 子服务端 | net blacklist remove | ZincXManagerServer/Command/ZxmsCommands.cs:141 |
| ZXMS 子服务端 | user list | ZincXManagerServer/Command/ZxmsCommands.cs:145 |
| ZXMS 子服务端 | user reg | ZincXManagerServer/Command/ZxmsCommands.cs:149 |
| ZXMS 子服务端 | user del | ZincXManagerServer/Command/ZxmsCommands.cs:153 |
| ZXMS 子服务端 | user rep | ZincXManagerServer/Command/ZxmsCommands.cs:157 |
| ZXMS 子服务端 | user rel | ZincXManagerServer/Command/ZxmsCommands.cs:161 |
| ZXMS 子服务端 | wl add | ZincXManagerServer/Command/ZxmsCommands.cs:168 |
| ZXMS 子服务端 | wl rm | ZincXManagerServer/Command/ZxmsCommands.cs:172 |
| ZXMS 子服务端 | wl on | ZincXManagerServer/Command/ZxmsCommands.cs:176 |
| ZXMS 子服务端 | wl off | ZincXManagerServer/Command/ZxmsCommands.cs:180 |
| ZXMS 子服务端 | wl | ZincXManagerServer/Command/ZxmsCommands.cs:184 |
| ZXMS 子服务端 | bind list | ZincXManagerServer/Command/ZxmsCommands.cs:189 |
| ZXMS 子服务端 | bind | ZincXManagerServer/Command/ZxmsCommands.cs:193 |
| ZXMS 子服务端 | unbind | ZincXManagerServer/Command/ZxmsCommands.cs:197 |
| ZXMS 子服务端 | info | ZincXManagerServer/Command/ZxmsCommands.cs:202 |
| ZXMS 子服务端 | name | ZincXManagerServer/Command/ZxmsCommands.cs:206 |
| ZXMS 子服务端 | osuser | ZincXManagerServer/Command/ZxmsCommands.cs:210 |
| ZXMS 子服务端 | msgdays | ZincXManagerServer/Command/ZxmsCommands.cs:214 |
| ZXMS 子服务端 | srvmsgdays | ZincXManagerServer/Command/ZxmsCommands.cs:226 |
| ZXMS 子服务端 | msg notice | ZincXManagerServer/Command/ZxmsCommands.cs:241 |
| ZXMS 子服务端 | msg push | ZincXManagerServer/Command/ZxmsCommands.cs:245 |
| ZXMS 子服务端 | msg backget | ZincXManagerServer/Command/ZxmsCommands.cs:249 |
| ZXMS 子服务端 | srv show | ZincXManagerServer/Command/ZxmsCommands.cs:277 |
| ZXMS 子服务端 | config | ZincXManagerServer/Command/ZxmsCommands.cs:281 |
| ZXMS 子服务端 | #list | ZincXManagerServer/Command/ZxmsCommands.cs:296 |
| ZXMS 子服务端 | #help | ZincXManagerServer/Command/ZxmsCommands.cs:304 |
| ZXMS 子服务端 | #grouplist | ZincXManagerServer/Command/ZxmsCommands.cs:315 |
| ZXMS 子服务端 | module | ZincXManagerServer/Command/ZxmsCommands.cs:327 |
| ZXMS 子服务端 | module list | ZincXManagerServer/Command/ZxmsCommands.cs:331 |
| ZXMS 子服务端 | module on | ZincXManagerServer/Command/ZxmsCommands.cs:335 |
| ZXMS 子服务端 | module full | ZincXManagerServer/Command/ZxmsCommands.cs:339 |
| ZXMS 子服务端 | module half | ZincXManagerServer/Command/ZxmsCommands.cs:343 |
| ZXMS 子服务端 | module off | ZincXManagerServer/Command/ZxmsCommands.cs:347 |
| ZXMS 子服务端 | ban add | ZincXManagerServer/Command/ZxmsCommands.cs:1075 |
| ZXMS 子服务端 | ban user | ZincXManagerServer/Command/ZxmsCommands.cs:1079 |
| ZXMS 子服务端 | ban del | ZincXManagerServer/Command/ZxmsCommands.cs:1083 |
| ZXMS 子服务端 | ban purge | ZincXManagerServer/Command/ZxmsCommands.cs:1087 |
| ZXMS 子服务端 | ban list | ZincXManagerServer/Command/ZxmsCommands.cs:1091 |
| ZXMOS 官方服务端 | #list | ZincXManagerOServer/Command/ZxmosCommands.cs:80 |
| ZXMOS 官方服务端 | ban add | ZincXManagerOServer/Command/ZxmosCommands.cs:100 |
| ZXMOS 官方服务端 | ban user | ZincXManagerOServer/Command/ZxmosCommands.cs:120 |
| ZXMOS 官方服务端 | ban del | ZincXManagerOServer/Command/ZxmosCommands.cs:124 |
| ZXMOS 官方服务端 | ban purge | ZincXManagerOServer/Command/ZxmosCommands.cs:128 |
| ZXMOS 官方服务端 | ban list | ZincXManagerOServer/Command/ZxmosCommands.cs:132 |
| ZXMOS 官方服务端 | net status | ZincXManagerOServer/Command/ZxmosCommands.cs:134 |
| ZXMOS 官方服务端 | net clients | ZincXManagerOServer/Command/ZxmosCommands.cs:138 |
| ZXMOS 官方服务端 | net close | ZincXManagerOServer/Command/ZxmosCommands.cs:142 |
| ZXMOS 官方服务端 | user list | ZincXManagerOServer/Command/ZxmosCommands.cs:146 |
| ZXMOS 官方服务端 | user reg | ZincXManagerOServer/Command/ZxmosCommands.cs:150 |
| ZXMOS 官方服务端 | user del | ZincXManagerOServer/Command/ZxmosCommands.cs:154 |
| ZXMOS 官方服务端 | user rep | ZincXManagerOServer/Command/ZxmosCommands.cs:158 |
| ZXMOS 官方服务端 | user rel | ZincXManagerOServer/Command/ZxmosCommands.cs:162 |
| ZXMOS 官方服务端 | srv list | ZincXManagerOServer/Command/ZxmosCommands.cs:167 |
| ZXMOS 官方服务端 | srv reg | ZincXManagerOServer/Command/ZxmosCommands.cs:171 |
| ZXMOS 官方服务端 | srv del | ZincXManagerOServer/Command/ZxmosCommands.cs:175 |
| ZXMOS 官方服务端 | srv rep | ZincXManagerOServer/Command/ZxmosCommands.cs:179 |
| ZXMOS 官方服务端 | msgdays | ZincXManagerOServer/Command/ZxmosCommands.cs:184 |
| ZXMOS 官方服务端 | msg notice | ZincXManagerOServer/Command/ZxmosCommands.cs:196 |
| ZXMOS 官方服务端 | msg push | ZincXManagerOServer/Command/ZxmosCommands.cs:208 |
| ZXMOS 官方服务端 | msg backget | ZincXManagerOServer/Command/ZxmosCommands.cs:230 |
| ZXMOS 官方服务端 | srv ban | ZincXManagerOServer/Command/ZxmosCommands.cs:245 |
| ZXMOS 官方服务端 | srv unban | ZincXManagerOServer/Command/ZxmosCommands.cs:279 |
| ZXMOS 官方服务端 | srv blacklist | ZincXManagerOServer/Command/ZxmosCommands.cs:291 |


## 3.6 流控与超时 {#s-3-6}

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

## 3.7 已废弃协议号 {#s-3-7}

6020 已废弃。定义还在，收到只记一条 Debug（`LoginConfirmModule.cs:19-23`、`Protocol.cs:300`）。

废弃原因：确认改由服务端主动发起 6021，客户端不再需要「申请进服」这一步。

6023 只剩一处用法：登录确认超时时通知模组（`Program.cs:2480`）。

模组改走 21200 文本行协议后，6023 不再作常规回执。新代码不要依赖它。

模组那条通道的形状见 [ZXMM 通道章](../zxmm/02-channel.md#s-2-4)。

## 3.8 连接接入守卫 {#s-3-8}

ZXMS 主端口在建连时判定来源（`TcpServer.cs:154-159`）：先规范化远端地址，再调 `IsRemoteAllowed`，它转给 `_netGuard.Evaluate`，拒绝时直接释放 socket（`TcpServer.cs:206-213`）。连接登记后再复检一次，防止首次判定之后恰好被封禁的地址漏进来；复检不过就注销并关闭（`:174-180`）。

判定顺序、fail-closed 条件与聊天口的同一套规则见 [1.5](./01-overview.md)。按声明负载三档处置见本章 3.1。

<!-- generated from tools/docgen/arch/zxms/03-protocol.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
