# 第 3 章 客户端怎么连

这一章说清客户端从连上到登录、发消息、掉线重连的全过程，以及每一步的上限秒数。

协议号只有一份真源：`ZincXManagerShared\Network\Protocol.cs`。本章的数字全部取自该文件。

## 3.1 上线与握手 {#s-3-1}

连上服务端之后立刻换密钥，再报身份，最后才许登录。

| 步骤 | 客户端发 | 客户端收 | 负载 |
| --- | --- | --- | --- |
| 1 | TCP 连接 | — | 连 `czip:czport`，或 `ozip:ozport` |
| 2 | `3080` SessionHello | — | ECDH P-256 公钥 |
| 3 | — | `3081` SessionHelloAck | 服务端公钥，最迟 5 秒 |
| 4 | `3000` Conline | — | `ZXMC:<模式>` |
| 5 | — | `2000` ServerIdent | `ZXMS` 或 `ZXMOS` |
| 6 | 业务包 | — | 全部带加密标志 |

依据：`ZincXManagerClient\ViewModels\ConnectViewModel.cs:403`（发 `3080`）、`:405`（5000 毫秒上限）、`:408`（装上密钥）、`:422`（发 `3000`）。协议号见 `Protocol.cs:32`、`:33`、`:28`、`:24`。

第 3 步拿不到 `3081` 时不中断连接。客户端记一条警告，按旧版服务端处理，凭据以明文哈希发出。这段在 `ConnectViewModel.cs:411`。

第 5 步是身份校验。模式要求的端类型写死在 `ConnectViewModel.cs:173`。

| 模式 | 要求对方 | 不符时 |
| --- | --- | --- |
| `SAOS` | `ZXMS` | 断开并标红 |
| `OS` | `ZXMS` | 断开并标红 |
| `OOS` | `ZXMOS` | 断开并标红 |

不符的报错文案是「模式与目标不匹配,已断开」，见 `ConnectViewModel.cs:461`。

握手包与加密包存在竞态。服务端可能先把加密包发出来，客户端还没算完密钥。

处理办法：收包时遇到加密标志而密钥为空，最多每 50 毫秒看一次，共看 40 次，合 2 秒。这段在 `ZincXManagerShared\Network\TcpClient.cs:142`。

两秒还拿不到密钥就按非法包处理。这条不是可选优化，去掉会在真实网络下偶尔丢首包。

加密算法是 ECDH P-256 加 AES-256-GCM。方向由「谁是服务端」决定，两端不会用错。

## 3.2 登录 {#s-3-2}

登录包是 `6000` AccountLogin。回执是 `6001`，负载用竖线分段。

| 段 | 内容 | 客户端用途 |
| --- | --- | --- |
| 1 | `ok` 或 `err` | 判成败 |
| 2 | 名称 | 写进 `ClientSession.User` |
| 3 | 编号 | 写进 `ClientSession.UserId` |
| 4 | 等级 | 写进 `ClientSession.Level` |
| 5 | 本服完整 ID | 写进 `ClientSession.FullId` |

解析在 `ZincXManagerClient\ViewModels\LoginViewModel.cs:386` 与 `:396`。协议注释见 `Protocol.cs:94`。

第 3 段是官方编号，不是本服编号。两种登录路径都一样：

- 直连官方端 `OOS`：第 3 段取自官方账号表。
- 经 ZXMS 中转 `OS` 与 `SAOS`：第 3 段由 ZXMS 从官方账号带过来，第 5 段才是本服完整 ID。

本服编号写在完整 ID 的末段，形如 `ZXMS-登录名-编号`。要取编号得从第 5 段切。

聊天频道不能用第 3 段，必须用本服编号。取值顺序写在共享库里，客户端照调：

1. 优先取 `510` 负载第四段。
2. 其次取令牌里签进去的编号。
3. 最后才退回会话编号。

依据：`ZincXManagerShared\Chat\ChatHello.cs:14`（第四段的下标）、`:25`（判定顺序）、`ZincXManagerClient\Chat\ChatBridge.cs:51`（调用点）。

频道号由这一对编号算出：`ZincXManagerClient\Views\ChatWindow.axaml.cs:217`。

用错编号的症状是每条请求都 404。服务端没建过那个频道，报错还只是警告。

登录回执最多 4 秒，超时提示「服务端没有回应」。见 `LoginViewModel.cs:341`。

登录成功后客户端做三件事：要一次头像（`6004`）、拉一次待补消息（`5005`）、直连官方时验一次官方身份（`5020`）。

## 3.3 登录确认弹窗 {#s-3-3}

服务端把登录请求弹给绑定的客户端账号。这条是 `6021` LoginAsk。

| 段 | 内容 |
| --- | --- |
| 1 | 请求 ID |
| 2 | 玩家名 |
| 3 | 来源 IP |
| 4 | 归属地 |
| 5 | 局域网 IP |

负载解析在 `ZincXManagerClient\Views\MainWindow.axaml.cs:939`。弹窗是 `LoginRequestWindow`。

用户点「允许」或「拒绝」，客户端回 `6022` LoginAnswer。负载是 `请求ID|yes` 或 `请求ID|no`。

回复写法在 `MainWindow.axaml.cs:685`。协议注释见 `Protocol.cs:309`。

五分钟没人点，服务端回 `6024` LoginTimeout。客户端弹一次「登录超时」。

超时文案是「超过 5 分钟未确认,已作废」，见 `MainWindow.axaml.cs:953`。

弹窗期间登录请求只记在内存。客户端不按请求 ID 判重，同一条请求弹两次就弹两个窗。

## 3.4 好友消息发送与补发 {#s-3-4}

好友消息有两条路，走哪条看对方是不是本服的人。

| 情况 | 通道 | 报文 |
| --- | --- | --- |
| 同在本服 | 聊天宿主 HTTP | `POST /chat/...` |
| 跨服 | ZXMS 中转 | `4000` FriendMsg |
| 未知 | 先试 HTTP，404 才转跨服 | 两条都发 |

发送入口在 `ZincXManagerClient\Views\ChatWindow.axaml.cs:949`。跨服时消息编号取 `Guid` 前 12 位，见 `:1021`。

回执是 `4001` FriendMsgAck，带序号。重复发送时界面标「已发送(重发)」，见 `ChatWindow.axaml.cs:472`。

断线补发按序号走。客户端记住 `_lastSeq`，连上后拉 `4002` FriendMsgHistory。

| 报文 | 方向 | 作用 |
| --- | --- | --- |
| `4002` | 客户端 → 服务端 | 要 `afterSeq` 之后的历史 |
| `4003` | 服务端 → 客户端 | 逐条回历史 |
| `4004` | 双方 | 送达回执 |
| `4005` | 客户端 → 服务端 | 已读到哪一条 |

`afterSeq` 不大于 `_lastSeq` 的历史直接跳过，见 `ChatWindow.axaml.cs:421`。这样补发不会重复上屏。

消息面板另有一套补发，走 `5005` 请求、`5004` 逐条、`5006` 收尾。路径在 `ZincXManagerClient\ViewModels\MainViewModel.cs:808`。

面板的去重键是「来源 + 消息号」，见 `MainViewModel.cs:663`。同一份消息补两遍也只上屏一次。

面板要确认的包回 `5007` 回执，见 `MainViewModel.cs:741`。服务端没收就不算送达，下次补发还会带出来。

好友消息面板的补发规则与服务端侧一致，见 [ZXMS 协议章](../zxms/03-protocol.md#s-3-2)。

## 3.5 与官方端 {#s-3-5}

客户端只在 `OOS` 模式直连官方端。另外两个模式的官方那一段由 ZXMS 自己连。

| 事情 | 直连官方时 | 经 ZXMS 时 |
| --- | --- | --- |
| 登录 | 客户端发 `6000` 给 ZXMOS | 客户端发 `6000` 给 ZXMS，ZXMS 再中转 |
| 头像 | 客户端发 `6004` | 同样发给 ZXMS |
| 官方身份 | 客户端发 `5020` 验 `5021` | 不验 |

账号来源：玩家账号先查官方端。管理账号只能在服务端注册，见 `ZincXManagerClient\Models\AccountLevels.cs:6`。

头像三包：`6004` 请求、`6005` 回执（图片字节或 `ok`）、`6006` 设置。见 `Protocol.cs:97`。

官方身份校验最多 5 秒，超时记为 `timeout`。见 `ConnectViewModel.cs:702`。

只有连到官方端才发 `5020`。其它情况直接返回未验证，见 `ConnectViewModel.cs:681`。
官方端默认地址在 `ZincXManagerClient\OfficialServer.cs:16`。这一处改了，全客户端生效。

## 3.6 超时、心跳、重连 {#s-3-6}

每条报文都有自己的上限。超时值都写在客户端，不留默认值给系统。

| 动作 | 上限 | 代码位置 |
| --- | --- | --- |
| 会话密钥协商 | 5 秒 | `ConnectViewModel.cs:405` |
| 登录回执 | 4 秒 | `LoginViewModel.cs:341` |
| 重连后自动重登 | 5 秒 | `ConnectViewModel.cs:579` |
| 官方身份校验 | 5 秒 | `ConnectViewModel.cs:702` |
| 单次写入 | 10 秒 | `TcpClient.cs:43` |
| 聊天宿主请求 | 10 秒 | `Chat\ChatApi.cs:25` |
| 消息回执 | 5 秒 | `MainWindow.axaml.cs:537` |

单次写入超时按断线处理。对端不读数据时缓冲会满，不设上限会永久挂住。见 `TcpClient.cs:40`。

心跳是 5 秒一次。它不发 ping 包，只看连接标志。

```text
每 5 秒：LinkAlive 真 → 重置计数并返回
        LinkAlive 假 → 计一次，重连；满 5 次切回连接页
```

`isConnected()` 只是假象。它读的是本地三个字段，不探测 socket：

- 流不为空。
- 没关闭过。
- 接收循环没退出。

依据：`TcpClient.cs:54`。对端掉线、网线拔掉、防火墙掐断，本端都不立刻知道。

假象什么时候破：下一次写入失败，或接收循环报错置位。所以断开提示会晚几秒。

重连靠心跳那个 5 秒定时器，没有单独的退避算法。每次触发试一次。

满 5 次仍连不上，客户端停心跳、切回连接页，并把最近一次错误弹出来。见 `MainWindow.axaml.cs:1668`。

重连成功后自动重登。不重登的话绑定与头像这类功能会报「请先登录」。见 `MainWindow.axaml.cs:1690`。

服务端开启强制更新时回 `6034`。客户端停心跳，提示更新后断开，见 `MainWindow.axaml.cs:1618`。

本机存了什么见 [第 4 章](./04-local.md#s-4-1)。打包与版本号见 [第 5 章](./05-build.md#s-5-3)。

<!-- generated from tools/docgen/arch/zxmc/03-protocol.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
