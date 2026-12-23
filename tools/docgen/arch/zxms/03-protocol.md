# 第 3 章 通信与协议

这一章说清包怎么排、协议号怎么分段、表和命令表在哪、超了和慢了会怎样。

## 3.1 包头

每条报文是 16 字节包头加负载（`Packet.cs:22`）。

| 偏移 | 长度 | 字段 | 含义 |
| --- | --- | --- | --- |
| 0 | 8 | Id | 消息编号，回包原样带回 |
| 8 | 2 | Type | 协议号，见 3.3 |
| 10 | 2 | Flags | 位 0 为 1 表示负载已加密 |
| 12 | 4 | Length | 负载字节数，不含包头 |
| 16 | Length | Data | 负载，按 UTF-8 解释 |

{{FIG:3-1}}

所有多字节整数一律大端（`Packet.cs:69-78`）。写成小端不报错，只会读出一串离谱的数字。

Flags 只用位 0（`SessionCrypto.cs:55`）。其余位保留，加新位之前先确认对端能忽略。

负载上限 8 MB，即 8 388 608 字节（`Packet.cs:25`）。超限直接断开，不分包（`Packet.cs:96-99`）。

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

- 2000 到 2002 在明文阶段发，客户端还没密钥（`Program.cs:2253-2259`）。
- 3080 与 3081 本身是明文，它们就是用来换密钥的（`Program.cs:1329-1336`）。
- 6000 起必须有密钥，否则回 `err|客户端版本过旧…`（`Program.cs:1342-1348`）。

号段含义与模块开关的关系见 [第 4 章模块](./04-modules.md#s-4-4)。

## 3.5 命令表

{{TABLE:commands}}

## 3.6 流控与超时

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

## 3.7 已废弃协议号

6020 已废弃。定义还在，收到只记一条 Debug（`LoginConfirmModule.cs:19-23`、`Protocol.cs:300`）。

废弃原因：确认改由服务端主动发起 6021，客户端不再需要「申请进服」这一步。

6023 只剩一处用法：登录确认超时时通知模组（`Program.cs:2414`）。

模组改走 21200 文本行协议后，6023 不再作常规回执。新代码不要依赖它。

模组那条通道的形状见 [ZXMM 通道章](../zxmm/02-channel.md#s-2-4)。

## 3.8 设备身份信封（zxdi）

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
