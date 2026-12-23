# 第 2 章 会话：谁连上服务端，怎么建立

这一章说清谁连进来、会话怎么加密、登录判到哪一步、断了怎么回来、服务端记着什么。


<img src="../img/fig-2-2.png" alt="图 2-2 一次完整链路：从客户端上线到玩家进服">

<p class="figcap">图 2-2 一次完整链路：从客户端上线到玩家进服</p>


## 2.1 谁连上服务端 {#s-2-1}

连接方向不一样，别混。
| 对端 | 谁发起 | 端口 | 通道形态 |
| --- | --- | --- | --- |
| ZXMC 客户端 | 客户端 | 21000 | 包头协议长连接，加密 |
| ZXMOS 官方端 | ZXMS | `ozport` | 包头协议长连接，加密 |
| ZXMM 模组 | ZXMS | 21200 | 文本行协议长连接 |
| 聊天宿主 | ZXMS 起进程 | 21300 | HTTP |

ZXMS 监听 21000，客户端连进来（`Program.cs:2237`、`Program.cs:2318`）。

ZXMS 主动连官方端，地址端口取 `ozip`、`ozport`（`Program.cs:3751-3756`）。连上后先发 1000 上线，收到 1001 才算通（`Protocol.cs:20-21`）。

ZXMS 主动连模组 21200，模组不反过来连 ZXMS（`ZxmmApi.cs:86`、`ZxmmApi.cs:13`）。

ZXMWeb 不在这条链路上。它既不连 21000，也不由 ZXMS 启动。

## 2.2 会话建立 {#s-2-2}

连上之后按四步走。

1. 服务端先发 2000 报身份，2001 报名称，2002 报配置（`Program.cs:2253-2259`）。
2. 客户端发 3000，负载 `ZXMC:<模式>`，服务端记身份并回 3001，负载 `301`（`Program.cs:1314-1326`）。
3. 客户端发 3080 带自己的 ECDH 公钥，服务端回 3081 带自己的公钥（`Protocol.cs:32-33`、`Program.cs:1329-1336`）。
4. 之后双方所有包都加密。

密钥怎么算：ECDH P-256 交换公开点，HKDF-SHA256 拉出 64 字节（`SessionCrypto.cs:23-47`）。

对官方端也走同一套。ZXMS 主动发 3080，收到 3081 后装密钥（`Program.cs:4066-4073`）。

前 32 字节给客户端发，后 32 字节给服务端发，两边各用各的方向键（`SessionCrypto.cs:43-47`）。

负载加密用 AES-256-GCM，12 字节 nonce，16 字节 tag（`SessionCrypto.cs:57-58`、`SessionCrypto.cs:78-79`）。


<img src="../img/fig-3-2.png" alt="图 3-2 会话加密握手与密钥派生">

<p class="figcap">图 3-2 会话加密握手与密钥派生</p>


加密包把 Flags 位 0 置 1，收包方看这一位决定解不解（`SessionCrypto.cs:55`、`Packet.cs:69-78`）。

明文包与加密包可能同批到达。收包方遇到加密标志却还没有密钥时，最多等 2 秒（`TcpServer.cs:214-230`）。

2 秒后仍没有密钥，这条连接直接断开，日志写「收到加密包,但会话密钥尚未协商」（`TcpServer.cs:218-221`）。

登录必须带密钥。没密钥就收到 6000 时，服务端回 `err|客户端版本过旧…`，不给登录（`Program.cs:1342-1348`）。

## 2.3 登录与身份 {#s-2-3}

6000 的负载按段排：名称、密码密文、等级、side、机器码、空位、loginNonce、proof、客户端版本、autoLogin（`Program.cs:1339-1401`）。

新客户端在登录、注册、重登的负载末尾追加 `zxdi=1;…` 设备身份信封；服务端按 `machine.trust` 从可信来源里选一个（`Program.DeviceIdentity.cs:18-65`）。信封格式、来源定义与选择规则见 [3.8 设备身份信封](./03-protocol.md#s-3-8)。转发 ZXMOS 前服务端会剥掉信封，恢复旧字段布局（`Program.cs:3128-3129`）。

服务端回 6001，五段：`ok|名称|账号编号|等级|本服完整ID`（`Program.cs:1459-1460`）。

两个编号不是一回事，这是最容易写错的地方。

- 第三段是账号编号，来自账号库，可能由 ZXMOS 镜像下来。
- 第五段是本服完整 ID，形态 `ZXMS-登录名-官方编号-本地编号`（`PlayerId.cs:4`、`PlayerId.cs:89`）。

客户端该用第五段。好友、聊天频道、语音路由都按本服完整 ID 认人（`FriendShared.cs:51-55`、`ChatStartup.cs:197-198`）。

第三段只在需要找官方账号时用。拿它当本服编号拼频道，会把私聊频道号算错。

本服完整 ID 的服前缀由 618 给出（`FriendShared.cs:39-48`）。服前缀还没拿到时，本服完整 ID 返回空串（`FriendShared.cs:51-55`）。

## 2.4 模块清单下发 {#s-2-4}

2002 的负载按行写 `键=值`，客户端不认识的行忽略（`Protocol.cs:396-400`）。

一共四行：`msgdays`、`squarename`、`modules`、`half`（`Program.ModuleHandlers.cs:61-83`）。

`modules` 列的是关闭的模块编号，`half` 列的是半加载的模块编号。

两边都空时写 `none`（`ModuleModes.cs:35`）。

服务端只给清单，不管界面。客户端按清单隐藏入口、关窗口。

模块编号与三态的解释见 [第 4 章模块](./04-modules.md#s-4-2)。

## 2.5 登录确认与绑定 {#s-2-5}

玩家进服时先做本地判定，判完才决定要不要问（`Program.cs:1016-1128`）。

6021 LoginAsk 给账号：`请求ID|玩家名|连接IP|归属地`（`Program.cs:622-630`）。

第五段是客户端上报的局域网 IP，有值才追加。老客户端只读四段。

6022 LoginAnswer 回来：`请求ID|yes|no`（`Program.ModuleHandlers.cs:546-595`）。

只有被问的那个账号能答。别的账号答同一请求号，记一条安全日志后忽略（`Program.ModuleHandlers.cs:562-569`）。

答同意就进登录数组 5 分钟，同时写持久登录表（`Program.cs:1244-1247`、`Program.ModuleHandlers.cs:583-587`）。

答拒绝就踢人（`Program.ModuleHandlers.cs:593`）。

6024 LoginTimeout 是超时通知：5 分钟没答就通知账号，再把玩家踢掉（`Program.cs:2396-2421`）。

620 已废弃。收到只记一条 Debug，不做任何处理（`LoginConfirmModule.cs:19-23`、`Protocol.cs:300`）。

623 只剩超时通知这一处用法（`Program.cs:2414`）。模组改走 21200 后，它不再作常规回执。

绑定系列按功能分五步走。

| 包 | 方向 | 干什么 |
| --- | --- | --- |
| 6025 BindNotice | 服务端 → 账号 | 通知有人要绑 |
| 6026 BindApply | 账号 → 服务端 | 申请绑定，回 6027 |
| 6031 BindConfirm | 账号 → 服务端 | 确认绑定，回 6027 |
| 6028 Unbind | 账号 → 服务端 | 解绑，顺便踢人 |
| 6029 BindQuery | 账号 → 服务端 | 查绑定表，回 6030 |

实现都在 `Program.ModuleHandlers.cs:344-540`。

绑定码 6 位，字符集去掉了易混字符（`Program.cs:1250-1260`）。

未绑定玩家会被踢去绑定。持久登录表命中时免二次确认（`Program.cs:1078-1097`）。

绑定与会话的关系见 [第 3 章协议](./03-protocol.md#s-3-4) 与 [ZXMC 协议章](../zxmc/03-protocol.md#s-3-3)。

## 2.6 断线重连 {#s-2-6}

21000 是常驻连接。断线后由客户端自己重连，服务端只做清理（`Program.cs:2270-2310`）。

ZXMC 的重连最多试 5 次，界面上显示「正在重连 n/5」（`ZincXManagerClient/Views/MainWindow.axaml.cs:1668`）。

ZXMS 连官方端：`connectOS=1` 时每 5 秒试一轮，通了就停（`Program.cs:2336-2341`）。

ZXMS 连模组：间隔按 `zxmm.reconnect` 分钟算，0 表示不自动重连（`ZxmmApi.cs:43-47`、`ZxmmApi.cs:91`）。

模组通道 30 秒一次 ping 探活。不探就发现不了半开连接，踢人会一直等到超时（`ZxmmApi.cs:24`、`ZxmmApi.cs:262`）。

`Connected` 只读 socket 状态，不能当在线判据（`ZxmmApi.cs:79`）。判在线看心跳结果。

重连等于新会话。连接编号变了，角色、账号、版本都要重新上报一次（`ClientRegistry.cs:126`）。

## 2.7 会话内存表 {#s-2-7}

服务端为每条连接留一行 `ClientInfo`，只存内存不落盘（`ClientRegistry.cs:14-50`）。

| 字段 | 含义 |
| --- | --- |
| Id | 连接编号，重连就变 |
| Role | 对方是谁：ZXMC、ZXMOS、ZXMM、未识别 |
| Mode | 客户端模式 OS、OOS、SAOS，其它端写 `-` |
| User | 登录后的账号名 |
| AccountId | 账号编号 |
| Level | 等级：Player、LAdmin、HAdmin、System |
| Version | 客户端版本 |
| Ip、Port | 对端地址 |
| OnlineAt | 连上的时刻 |
| Packets | 收到的包数 |
| Online | 是否在线 |

`net clients` 打的就是这张表（`ClientRegistry.cs:140-155`）。

除这张表，服务端还挂了几张连接级旁挂表。

- 当前服编号：每条连接选的服务器，切换或断开时清（`Program.ModuleHandlers.cs:620-641`、`Program.cs:2277`）。
- 控制台订阅：哪条连接开了持续监听（`Program.cs:2270-2310`）。

玩家级的表另有三个，不随连接走。

- 待答确认：`PendingLogins`，按请求号存（`Program.cs:83`）。
- 登录数组：5 分钟内免二次确认（`Program.cs:1246`）。
- 包速率桶：按连接编号记令牌（`Program.cs:358`）。

<!-- generated from tools/docgen/arch/zxms/02-session.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
