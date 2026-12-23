# 第 3 章 通信与协议

这一章说清包怎么排、协议号怎么分段、表和命令表在哪、超了和慢了会怎样。

## 3.1 包头 {#s-3-1}

每条报文是 16 字节包头加负载（`Packet.cs:22`）。

| 偏移 | 长度 | 字段 | 含义 |
| --- | --- | --- | --- |
| 0 | 8 | Id | 消息编号，回包原样带回 |
| 8 | 2 | Type | 协议号，见 3.3 |
| 10 | 2 | Flags | 位 0 为 1 表示负载已加密 |
| 12 | 4 | Length | 负载字节数，不含包头 |
| 16 | Length | Data | 负载，按 UTF-8 解释 |


<img src="../img/fig-3-1.png" alt="图 3-1 包头十六字节与负载">

<p class="figcap">图 3-1 包头十六字节与负载</p>


所有多字节整数一律大端（`Packet.cs:69-78`）。写成小端不报错，只会读出一串离谱的数字。

Flags 只用位 0（`SessionCrypto.cs:55`）。其余位保留，加新位之前先确认对端能忽略。

负载上限 8 MB，即 8 388 608 字节（`Packet.cs:25`）。超限直接断开，不分包（`Packet.cs:96-99`）。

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

- 2000 到 2002 在明文阶段发，客户端还没密钥（`Program.cs:2253-2259`）。
- 3080 与 3081 本身是明文，它们就是用来换密钥的（`Program.cs:1329-1336`）。
- 6000 起必须有密钥，否则回 `err|客户端版本过旧…`（`Program.cs:1342-1348`）。

号段含义与模块开关的关系见 [第 4 章模块](./04-modules.md#s-4-4)。

## 3.5 命令表 {#s-3-5}


| 程序 | 命令 | 定义位置 |
| --- | --- | --- |
| ZXMS 子服务端 | zxmm connect | ZincXManagerServer/Command/ZxmsCommands.cs:96 |
| ZXMS 子服务端 | zxmm status | ZincXManagerServer/Command/ZxmsCommands.cs:100 |
| ZXMS 子服务端 | zxmm config | ZincXManagerServer/Command/ZxmsCommands.cs:107 |
| ZXMS 子服务端 | net status | ZincXManagerServer/Command/ZxmsCommands.cs:111 |
| ZXMS 子服务端 | net clients | ZincXManagerServer/Command/ZxmsCommands.cs:115 |
| ZXMS 子服务端 | net reconnect | ZincXManagerServer/Command/ZxmsCommands.cs:119 |
| ZXMS 子服务端 | net close | ZincXManagerServer/Command/ZxmsCommands.cs:128 |
| ZXMS 子服务端 | user list | ZincXManagerServer/Command/ZxmsCommands.cs:133 |
| ZXMS 子服务端 | user reg | ZincXManagerServer/Command/ZxmsCommands.cs:137 |
| ZXMS 子服务端 | user del | ZincXManagerServer/Command/ZxmsCommands.cs:141 |
| ZXMS 子服务端 | user rep | ZincXManagerServer/Command/ZxmsCommands.cs:145 |
| ZXMS 子服务端 | user rel | ZincXManagerServer/Command/ZxmsCommands.cs:149 |
| ZXMS 子服务端 | wl add | ZincXManagerServer/Command/ZxmsCommands.cs:156 |
| ZXMS 子服务端 | wl rm | ZincXManagerServer/Command/ZxmsCommands.cs:160 |
| ZXMS 子服务端 | wl on | ZincXManagerServer/Command/ZxmsCommands.cs:164 |
| ZXMS 子服务端 | wl off | ZincXManagerServer/Command/ZxmsCommands.cs:168 |
| ZXMS 子服务端 | wl | ZincXManagerServer/Command/ZxmsCommands.cs:172 |
| ZXMS 子服务端 | bind list | ZincXManagerServer/Command/ZxmsCommands.cs:177 |
| ZXMS 子服务端 | bind | ZincXManagerServer/Command/ZxmsCommands.cs:181 |
| ZXMS 子服务端 | unbind | ZincXManagerServer/Command/ZxmsCommands.cs:185 |
| ZXMS 子服务端 | info | ZincXManagerServer/Command/ZxmsCommands.cs:190 |
| ZXMS 子服务端 | name | ZincXManagerServer/Command/ZxmsCommands.cs:194 |
| ZXMS 子服务端 | osuser | ZincXManagerServer/Command/ZxmsCommands.cs:198 |
| ZXMS 子服务端 | msgdays | ZincXManagerServer/Command/ZxmsCommands.cs:202 |
| ZXMS 子服务端 | srvmsgdays | ZincXManagerServer/Command/ZxmsCommands.cs:214 |
| ZXMS 子服务端 | msg notice | ZincXManagerServer/Command/ZxmsCommands.cs:229 |
| ZXMS 子服务端 | msg push | ZincXManagerServer/Command/ZxmsCommands.cs:233 |
| ZXMS 子服务端 | msg backget | ZincXManagerServer/Command/ZxmsCommands.cs:237 |
| ZXMS 子服务端 | srv show | ZincXManagerServer/Command/ZxmsCommands.cs:265 |
| ZXMS 子服务端 | config | ZincXManagerServer/Command/ZxmsCommands.cs:269 |
| ZXMS 子服务端 | #list | ZincXManagerServer/Command/ZxmsCommands.cs:284 |
| ZXMS 子服务端 | module | ZincXManagerServer/Command/ZxmsCommands.cs:293 |
| ZXMS 子服务端 | module list | ZincXManagerServer/Command/ZxmsCommands.cs:297 |
| ZXMS 子服务端 | module on | ZincXManagerServer/Command/ZxmsCommands.cs:301 |
| ZXMS 子服务端 | module full | ZincXManagerServer/Command/ZxmsCommands.cs:305 |
| ZXMS 子服务端 | module half | ZincXManagerServer/Command/ZxmsCommands.cs:309 |
| ZXMS 子服务端 | module off | ZincXManagerServer/Command/ZxmsCommands.cs:313 |
| ZXMS 子服务端 | ban add | ZincXManagerServer/Command/ZxmsCommands.cs:1041 |
| ZXMS 子服务端 | ban user | ZincXManagerServer/Command/ZxmsCommands.cs:1045 |
| ZXMS 子服务端 | ban del | ZincXManagerServer/Command/ZxmsCommands.cs:1049 |
| ZXMS 子服务端 | ban purge | ZincXManagerServer/Command/ZxmsCommands.cs:1053 |
| ZXMS 子服务端 | ban list | ZincXManagerServer/Command/ZxmsCommands.cs:1057 |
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

不同连接互不阻塞。慢 handler 只堵它自己那条连接（`TcpServer.cs:35-36`）。

队列容量 256 条，满了让发送方暂停，不丢包（`PacketDispatcher.cs:27`、`PacketDispatcher.cs:30-35`）。

handler 不许等用户。登录确认不阻塞等待，先把人踢下线再等回答（`Program.cs:1118-1127`）。

handler 也不许慢 HTTP 或慢网络。每处外部调用都有上限。

| 调用 | 上限 | 代码坐标 |
| --- | --- | --- |
| 模组方法调用 | 10 秒 | `ZxmmApi.cs:513-514` |
| 聊天宿主 HTTP | 8 秒 | `ChatChannels.cs:29` |
| 归属地查询 | 5 秒 | `GeoLookup.cs:29` |
| RCON 连接 | 3 秒 | `RconHub.cs:20` |
| 登录确认等回答 | 5 分钟 | `Program.cs:2396-2418` |

包速率是令牌桶，默认每秒 30 个（`Program.cs:190`、`RateLimiter.cs:41-53`）。

桶最多攒 2 秒额度，闲久了的桶 10 分钟清掉（`RateLimiter.cs:16`、`RateLimiter.cs:19`）。

速率可在 `packetrate` 改，0 表示不限（`Program.cs:297`）。

超速的包直接丢掉并计数，不回 err（`Program.cs:1288-1294`）。

## 3.7 已废弃协议号 {#s-3-7}

6020 已废弃。定义还在，收到只记一条 Debug（`LoginConfirmModule.cs:19-23`、`Protocol.cs:300`）。

废弃原因：确认改由服务端主动发起 6021，客户端不再需要「申请进服」这一步。

6023 只剩一处用法：登录确认超时时通知模组（`Program.cs:2414`）。

模组改走 21200 文本行协议后，6023 不再作常规回执。新代码不要依赖它。

模组那条通道的形状见 [ZXMM 通道章](../zxmm/02-channel.md#s-2-4)。

## 3.8 设备身份信封（zxdi） {#s-3-8}

新客户端在登录、注册、重登的负载末尾追加一个字段，形如 `zxdi=1;来源:哈希;来源:哈希…`（`DeviceIdentity.cs:65-77`）。

前缀固定 `zxdi=`，版本固定 `1`，版本后跟一个分号，之后是若干 `来源:哈希` 项，项与项之间用分号分隔（`DeviceIdentity.cs:138-219`）。

- 来源号只能是 `1` 到 `5`，同一个来源只许出现一次。
- 哈希是 64 位小写十六进制。
- 本机没有可用来源时发空信封 `zxdi=1;`，合法。
- 信封只出现在最后一个 `|` 之后。旧字段一个不动，旧服务端把它当多余尾字段忽略。

### 来源 1~5

| 来源号 | 名称 | 客户端读什么 | 上传什么 |
| --- | --- | --- | --- |
| 1 | 主板序列号 | Windows 读 SMBIOS Type 2 偏移 `0x07`；Linux 读 `/sys/class/dmi/id/board_serial`，读不到退 `product_serial`；macOS 用 ioreg 读 `IOPlatformSerialNumber` | 原始序列号的 SHA-256，纯 64 位小写十六进制，不带域前缀（沿用旧机器码算法） |
| 2 | 已验证云实例 ID | 各云厂商链路本地元数据端点（见下表） | `SHA-256("ZincXManager.DeviceIdentity/v1/2/" + 规范化实例 ID)` |
| 3 | 系统 UUID | Windows 读 SMBIOS Type 1 的 UUID；Linux 读 `/sys/class/dmi/id/product_uuid`；macOS 用 ioreg 读 `IOPlatformUUID` | `SHA-256("ZincXManager.DeviceIdentity/v1/3/" + 规范化 UUID)` |
| 4 | 操作系统安装 ID | Windows 读注册表 `HKLM\SOFTWARE\Microsoft\Cryptography` 的 `MachineGuid`；Linux 读 `/etc/machine-id`，读不到退 `/var/lib/dbus/machine-id` | `SHA-256("ZincXManager.DeviceIdentity/v1/4/" + 规范化安装 ID)` |
| 5 | 应用持久随机 GUID | `%LOCALAPPDATA%\ZincXManager\device.id`；缺失或损坏时生成新 GUID 落盘 | `SHA-256("ZincXManager.DeviceIdentity/v1/5/" + 规范化 GUID)` |

来源 2~5 的哈希输入是常量前缀 `ZincXManager.DeviceIdentity/v1/` 加「来源号 + `/`」再加规范化原值，结果取小写十六进制（`DeviceIdentity.cs:77`、`:376-377`）。

原始标识不上传，客户端只上传哈希。取不到主板序列号时，旧机器码字段写空串，信封不包含来源 1。

来源 2 的探测只访问链路本地元数据端点，不走系统代理（`CloudInstanceId.cs`）：

| 云厂商 | 请求 | 响应校验 |
| --- | --- | --- |
| 阿里云 ECS | `GET http://100.100.100.200/latest/meta-data/instance-id` | 以 `i-` 开头 |
| 腾讯云 CVM | `GET http://169.254.0.23/latest/meta-data/instance-id` | 以 `ins-` 开头 |
| 华为云 / OpenStack | `GET http://169.254.169.254/openstack/latest/meta_data.json`，取 `uuid`；无效或缺时试 `instance_id` | GUID |
| AWS EC2 IMDSv2 | 先 `PUT http://169.254.169.254/latest/api/token`（头 `X-aws-ec2-metadata-token-ttl-seconds: 21600`），再 `GET http://169.254.169.254/latest/meta-data/instance-id`（头 `X-aws-ec2-metadata-token`） | 以 `i-` 开头 |
| Azure IMDS | `GET http://169.254.169.254/metadata/instance/compute/vmId?api-version=2021-02-01&format=text`，头 `Metadata: true` | GUID |
| Google Cloud | `GET http://169.254.169.254/computeMetadata/v1/instance/id`，头 `Metadata-Flavor: Google`，并要求响应带同值头 | 纯数字 |

单次请求超时 500 毫秒，整个探测总预算 1600 毫秒，到点取消在途请求（`CloudInstanceId.cs`）。客户端采集细节见 [ZXMC 第 4 章 4.5](../zxmc/04-local.md#s-4-5)。

### 服务端选择规则

登录与注册共用同一套判定：`TryResolveDeviceMachine`（`Program.DeviceIdentity.cs:18-65`，登录调用在 `Program.cs:1394-1400`，注册调用在 `Program.ModuleHandlers.cs:143-148`）。

服务端在 `machine.trust` 列出的可信来源里，取来源号最小且客户端本次提供的那个，交给 `DeviceIdentity.SelectMachineToken`（`DeviceIdentity.cs:231-254`）。

- `machine.trust` 默认 `1,2,3`，取值是 1~5 的逗号列表或 `none`（一个都不信），config 模式改完立刻生效。详见 [第 6 章 6.4](./06-data.md#s-6-4)。
- 选中的 token 用于封禁、每机账号上限（`account.maxper`）、免登录基线、设备绑定。
- 来源 1 的 token 是纯 64 位哈希；来源 2~5 的 token 形如 `zxid:v1:<来源>:<哈希>`（`DeviceIdentity.cs:259-265`）。
- 客户端不读 `machine.trust`。本机可用的来源都会随信封发送，默认配置下来源 4、5 也会传输，但服务端不采用。
- 信封存在时，服务端绝不回退去用旧 machine 字段。
- 可信名单里没有可用来源时：`machine.require=0` 宽松放行，不绑定设备身份（token 写空串）；`machine.require=1` 拒绝，回 `err|本服没有可用的可信设备身份来源;请确认本机设备身份信息完整,或联系服主调整 machine.trust`（`Program.DeviceIdentity.cs:45-64`）。
- 无信封且旧 machine 字段为空时，`machine.require=1` 仍回旧文案 `取不到主板序列号…`（`Program.DeviceIdentity.cs:48-55`）。

服务端日志会打 `[设备身份] 可信来源:…`（`Program.cs:2097-2098`）与 `[设备身份] 登录/注册 …采用来源N(名称)`（`Program.DeviceIdentity.cs:40-41`）。

### 畸形信封

最后一个字段以 `zxdi=` 开头但解析失败时，整次登录或注册被拒绝，回 `err|设备身份信息无效:<原因>`（`Program.DeviceIdentity.cs:25-32`）。

判坏的情形（`DeviceIdentity.TryParseEnvelope`，`DeviceIdentity.cs:138-203`）：

- `zxdi=` 后缺版本分隔符 `;`；
- 版本不是 `1`；
- 候选项缺少冒号、来源号或哈希为空；
- 来源号超出 1~5，或写法不是规范十进制；
- 同一来源重复出现；
- 哈希不是 64 位小写十六进制。

### 旧客户端兼容

没有信封的旧客户端只有旧格式机器码可认（`DeviceIdentity.IsLegacyMachineCode`，`DeviceIdentity.cs:256-257`）。

旧字段去掉首尾空白后必须是 64 位小写十六进制哈希，才被当作来源 1 的 token（旧客户端 `MachineCode.ValueForLogin` 的真实输出）。

其它任何字符串都不再被当作来源 1 的 token，视为不可信来源。默认信任名单 `1,2,3` 不变，合法旧客户端照常登录。

省略信封即走旧格式来源 1，见下面的安全边界。

### 转发 ZXMOS 前剥离

ZXMS 把账号请求转发给 ZXMOS 前，用 `DeviceIdentity.StripEnvelopeFromPayload` 剥掉包尾信封，恢复旧字段布局（`Program.cs:3128-3129`、`DeviceIdentity.cs:359-366`）。

剥离只看最后一个 `|` 之后的字段，且只认精确小写前缀 `zxdi=`；没有信封时负载原样转发。OOS 直连 ZXMOS 的客户端不附加信封。

### 安全边界

`machine.trust` 只是来源选择与采信，不是身份认证。

所有来源的哈希与旧机器码都由客户端自行上报，可被改过的客户端伪造或省略；省略信封即走旧格式来源 1。

它提高普通用户改机的门槛，不能防住有意绕过者，不能当作密码学认证或账号安全边界。

<!-- generated from tools/docgen/arch/zxms/03-protocol.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
