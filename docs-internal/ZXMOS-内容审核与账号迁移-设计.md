# ZXMOS 整改设计（机器码 / 账号迁移 / 内容审核 / 广场占位 / 申诉）

- 文档版本：v0.5（设计稿，五个决策已定，未实施）
- 日期：2026-11-19
- 决策记录：2026-11-19 用户确定五个未决问题，结论已并入 2.3 / 2.3.1 / 2.6 正文
- 决策记录（v0.4）：迁移范围收紧为「只迁本服替玩家注册的账号」，即 ZXMOS `Users` 表里 `Owner` 等于本服接入账号名的账号；ZXMOS 原生用户、OOS 模式直连注册的账号、`Servers` 表子服接入账号一律不迁、不删、不动
- v0.3 变更：按「全搬 + 写死值转换」新增 2.4 字段映射与 2.5 转换清单；第 4 节补 ZXMS 落地路径；第 6 节补转换、落盘、回校验三步与顺序约束；第 10 节只留未决问题
- v0.4 变更：2.2 迁移范围重写并列出三类不迁对象；2.4 等级与服务端码两行按新范围改写；2.5 删去等级转换条目、其余重编号；第 4 / 6 节筛选条件统一为 `Owner` 匹配；2.1 机器码改为仅主板序列号
- v0.5 变更：2.4 Owner 行去掉死分支；第 4 节补 Users/Servers 目录对照；第 8 节补越界防护用例；第 10 节 ok 语义定稿
- 需求来源：`G:\桌面\新建 文本文档 (2).txt` 五条，加用户口头澄清十问十答
- 状态：等用户确认后按第 9 节顺序实施

## 1. 范围与边界

- 判断全部放在服务端：内容审核与封禁统计在 ZXMOS，处置阶梯与策略在 ZXMS。
- ZXMM 只执行被调用的动作（踢人、发提示），不加任何判断、不缓存、不落盘。
- ZXMC 只显示：收到警告或公告后弹提示，不做判断。
- 广场 / 帖子 / 资源：本期只留接口与空实现，不写界面、不写存储实现。
- 申诉走官网网页，不在客户端或控制台里做表单。

## 2. 需求逐条落地

### 2.1 机器码改成仅主板序列号的 SHA256

现状（`ZincXManagerShared\Account\MachineCode.cs:20-30`）：**已实现**仅主板序列号的 SHA256 —— 三平台取法齐全（:20-22），取不到写占位符 `noboard`（:29-30），`:24-25` 注释写明「四个端共用这一份实现,不允许再有第二份副本」。改动前的输入是 `机器名|首块网卡MAC|系统卷序列号|OSVersion`，已换掉。

目标（已完成，余下只有发布公告）：

- 输入串只用 `主板序列号`，算 SHA256，输出 64 位小写十六进制。
- 不含 CPU 序列号：消费级主板固件的 CPU 序列号字段普遍是 `To Be Filled By O.E.M.` 这类占位串（本机实测如此），取出来无意义；主板序列号已能唯一标识整机。
- 取不到主板序列号时写占位符 `noboard`，并记一条 Warn 日志（沿用现有 `nomac` / `novolume` 的写法）。
- 三平台取法：

| 平台 | 主板序列号 |
| --- | --- |
| Windows | WMI `Win32_BaseBoard.SerialNumber` |
| Linux | `/sys/class/dmi/id/board_serial` |
| macOS | `ioreg -rd1 -c IOPlatformExpertDevice` 的 `IOPlatformSerialNumber` |

- 两份实现已合并成一份：`ZincXManagerClient\MachineCode.cs` 已删除（客户端两处取值点改用 Shared 的 `MachineCode.ValueForLogin`，见 §5），客户端一律引用 Shared 的那份。历史上两份算法不一致（一个按 MAC 排序、一个不排），多网卡机器两端会算出不同的值。
- 换掉后的影响，要在发布公告里写清：
  - 现有按机器码记的封禁记录全部失效，只能按账号与 IP 保留。
  - 官方端拿机器码当改名凭据（`ZincXManager-Official\ZincXManagerOServer\Program.cs:400-431`，`case Protocol.AccountRename` 里校验机器码 / 服务端码与登记一致），换算法后老记录对不上，改名会要求重新登记。
  - 持久登录（免确认进服）按机器码判定的部分需要重新确认一次。

### 2.2 账号数据迁移（30 天）

迁移范围只有一类：本服替玩家注册、现在挂在 ZXMOS `Users` 表里、`Owner` 等于本服接入账号名的账号。判定式：`Owner == 本服接入账号名`，且该账号在本服 `Users` 表里。

三类账号不迁、不删、不动：

| 不迁对象 | 判定依据 | 为什么不迁 |
| --- | --- | --- |
| ZXMOS 原生用户 | `Owner` 为空串 | 本来就在 ZXMOS 注册，与本服无关 |
| OOS 模式直接在 ZXMOS 注册的账号 | `Owner` 为空串 | 玩家自己注册，不属于任何子服 |
| `Servers` 表里的子服接入账号 | 在 `Servers` 表且等级为 `-` | 那是 ZXMS 自己的接入凭据，见 2.5 第 ⑤ 条 |

`Owner` 是唯一的归属标记：ZXMS 替玩家注册时官方端把 `owner` 写成当前连接登录的 ZXMS 账号名（`ZincXManager-Official\ZincXManagerOServer\Program.cs:439-476`），`ServerCode` 在 relay 分支不写，所以迁入账号的 `ServerCode` 本来就是空串。官方端的管理员（`Admin` / `System`）只可能是原生账号或子服接入账号，都不会出现在迁移对象里。

时间线与动作：

1. D0：ZXMOS 按 `Owner` 扫一遍 `Users` 表，给每个在线 ZXMS 发 `6035 MigrateNotice`，负载含截止日期、受影响账号数（只算 `Owner` 等于该服接入账号名的记录）、允许迁移的最低软件版本。
2. 旧版 ZXMS：只收到公告与更新提示，回 `6036 MigrateAck` 状态 `needupdate`，不接收数据。玩家侧看到的是「服务端需要更新后才能完成账号迁移」。
3. 最新版 ZXMS：回 `6036 MigrateAck` 状态 `ready`，ZXMOS 开始分批推送 `6010 AccountMigrate`。
4. 分批规则：单包不超过 8 MB（协议上限），一个账号一条记录，包尾用 `EOF|1` 标记本批结束；ZXMS 每批完成转换、落盘、回校验后回 `6036 MigrateAck` 状态 `ok` 并带已收条数。
5. 全部批次收完：ZXMS 落盘并回 `6036 MigrateAck` 状态 `done` 与账号总数；ZXMOS 把该服标记为已迁移。
6. D+30 未收到 `done`：ZXMOS 再发一次 `6035 MigrateNotice`（第二次提醒），状态字段标记为最后警告。
7. 第二次提醒后 7 天仍未完成：删除该服名下 `Owner` 等于该服接入账号名的账号数据，记一条审计（时间、服码、删除账号数与名单哈希）。原生用户、OOS 直连注册的账号、`User/Data/Servers/{Id}.json` 子服接入账号都不删。

迁移的数据项（每账号）：账号名、密码密文、等级、原 Id、注册 IP、最后 IP、机器码、ServerCode、头像 PNG（`avatars/账号名.png`，上限 512 KB）。逐字段迁到哪、怎么转见 2.4；写死在 ZXMOS、搬到 ZXMS 用不了的值怎么换见 2.5。

密码兼容：ZXMOS 存的是客户端 SHA-256 密文再经 `PasswordHash.Protect` 加盐迭代。ZXMS 收下后必须能用原密码验证，因此 Shared 里要提供一份兼容校验方法（密文 + 明文字符串 → 是否匹配），两端共用，不许各写一份。

### 2.3 内容审核

拦截面（ZXMOS 上真正流经的内容）：

| 内容 | 入口 | 是否审核 |
| --- | --- | --- |
| 跨服私聊与好友申请（6015 中转；原文写 615，本仓协议号一律四位，据 `Protocol.cs:127` `FriendRelay=6015` 订正） | `CrossRelay.cs` | 是 |
| 官方公告与推送（500 / 501） | `Program.cs` | 是 |
| 广场帖子（未实施） | 预留 | 将来是 |
| 同服私聊（400 直连） | 不经 ZXMOS | 可选：由 ZXMS 用本地词库审核，开关见 2.3.1 |

审核时机：入站包解析后、转发前。命中即不转发，落到命中记录，再按 2.6 处置。

匹配方式：本地词库 + DFA 多模式匹配，先做归一化（全角转半角、繁体转简体、大小写统一、去掉零宽字符与重复分隔符），再做子串匹配。

词库来源（本地文件，随程序分发）：

| 词库 | 许可 | 用途 |
| --- | --- | --- |
| Konsheng/Sensitive-lexicon | MIT | 主词库，分类分级，2024 年起持续更新 |
| adlered/DangerousSpamWords | MIT | 补充轻量词表，误报率低 |
| cjh0613/tencent-sensitive-words | AGPL-3.0 | 不采用，与本项目分发许可冲突 |

词库落盘：`dict/` 下一类一个 txt，文件名即分类（政治、色情、暴恐、违法、广告）。启动时全部加载；文件变动后允许热重载（控制台命令触发）。

更新方式（已定）：

- 手动更新为主：放新词库文件进 `dict/`，控制台执行 `dict reload` 重新加载。
- 也可以用网上的词库：`dict pull <https 地址>` 拉一份纯文本词表落地。限制三条：只接受 https；内容必须是纯文本；单文件上限 2 MB。落地前去掉空行与重复行。
- 不自动定时更新，避免线上判定结果随时间漂移而没人知道。

命中记录：`Moderation/hits.json`，一行一条：时间、来源服码、频道、命中分类、命中词哈希、原文截断 200 字、内容哈希。原文保留 30 天用于取证，之后自动清理。

#### 2.3.1 同服私聊审核（ZXMS 可选）

同服私聊走 400 直连，不流经 ZXMOS，因此审核只能放在 ZXMS 自己身上。

- 开关：`moderation.local.enabled`，默认 `false`。
- 命中后按 ZXMS 本地策略处置（`moderation.action`），只记本地记录 `Data/Moderation/records.json`。
- **不上报 ZXMOS，不参与官方违规计数**——没流经官方端的内容不该计入官方统计。
- 词库同一套（`dict/`），与官方端一致，避免两边判定结果不同。

### 2.4 迁移字段映射（逐字段表）

`Account` 九个字段一个不漏，逐条给出落点与转换规则。左列是 ZXMOS 账号文件里的字段（ZXMOS 与 ZXMS 的 `AccountStore.cs` 副本字段完全一致）。

| ZXMOS 字段 | 迁到 ZXMS 的落点 | 转换规则 | 说明 |
| --- | --- | --- | --- |
| `Name` | 账号表 `Name` | 原样搬，落盘前过一遍 `IsNameTextOk`：2-24 字符，禁竖线、制表符、换行与 `\ / : * ? " < >` 与控制字符 | 校验不过的不落盘，记冲突进审计清单 |
| `Password` | 账号表 `Password` | 原样搬，不重新加盐 | 两仓 `PasswordHash` 参数相同（Iterations 100000、SaltBytes 16、DigestBytes 32、Prefix `pbkdf2-sha256`），玩家用原密码登录 |
| `Level` | 账号表 `Level` | 恒为 `Player`，不做等级映射 | 迁入账号在 ZXMOS 侧一律是 `Player`（`Users.RegisterLevel`），ZXMS 侧也是 `Player`；`Admin` / `System` 只出现在不迁的账号上 |
| `Id` | 不落点，丢弃 | 由 ZXMS `AllocateId()` 重新分配，编号只往上加不回收 | 旧编号写进 `Data/Migrate/records.json` 的 `from`；好友档与聊天频道按编号指向人 |
| `Ip` | 账号表 `Ip` | 原样搬 | ZXMOS 上这一列记的是归属子服，玩家账号本来为空 |
| `LastIp` | 账号表 `LastIp` | 原样搬 | 封禁时连带封 IP 仍可用 |
| `Machine` | 账号表 `Machine` | 原样搬 | 机器码算法已换代（P1：仅主板序列号 SHA-256），旧值只作历史留档，不参与封禁匹配 |
| `ServerCode` | 账号表 `ServerCode` | 原样写入，无需清空 | 替玩家注册时 `SetServerCode` 不执行（`Program.cs:466-471` 只在 `!relayed` 分支调用），迁入账号这一列本来就是空串 |
| `Owner` | 账号表 `Owner` | 原样搬 | 它本来就是本服接入账号名，迁进本服后语义不变；空 `Owner` 的账号属于不迁对象，见 2.2，所以这里不存在空值分支 |

重名冲突的判定口径：同一个 `Name` 在 ZXMS 侧已存在（不区分大小写）即算冲突。冲突时不覆盖 ZXMS 现有账号，迁移项整条跳过，进 `Data/Migrate/records.json` 的 `conflicts` 与审计清单，由服主人工决定后续处理。

### 2.5 写死值的转换清单

下面五类值写在 ZXMOS 上成立，搬到 ZXMS 直接用会出错。每条给出「迁移前预检 → 迁移时转换 → 迁移后校验」三个动作；已经没有值可转的（服务端码）只留结论与预检，防止以后有人凭旧印象再补一段转换逻辑。

① 自增编号

- 为什么用不了：ZXMOS 与 ZXMS 各有一份 `nextid.txt`，两套编号互不相干。好友档存在 `User/Friend/<本服ID>/<账号编号>/Friends.dat` 与 `Requests.dat`，条目里的好友用完整 `PlayerId` 字符串（形如 `ZXMS-登录名-编号`），`FriendStore.AreFriends(owner, other)` 比的是 `other.Full`；绑定表 `Data/BindUser.txt` 一行 `账号ID=MC玩家名`，这里的账号ID也是本地编号。编号一变，指向它的那段全部失效。
- 迁移前预检：导出「账号名 → 原编号」对照表；再扫本机 `User/Friend/<本服ID>/` 下的每个好友档与 `Data/BindUser.txt`，列出指向这些旧编号的条目，留一份原始副本用于对账。
- 迁移时转换：新编号由 `AllocateId()` 分配；按对照表把好友档条目里的旧 ID 换成新 ID，好友档目录本身也按新编号改名；绑定行按新编号重写。
- 迁移后校验：逐条用 `FriendStore.AreFriends` 复查双向可见；绑定表按新编号能查到同一个 MC 玩家；`nextid.txt` 里的水位大于本批分配出的全部新编号。

② 服务端码 `ServerCode`

- 结论：本就没值，无需转换。替玩家注册走 relay 分支，官方端只在 `!relayed` 时才调 `SetServerCode`（`Program.cs:466-471`），所以这类账号落盘时这一列就是空串，不存在「ZXMOS 的码搬到 ZXMS 指向错」的问题。
- 迁移前预检：统计本批 `ServerCode` 非空的条数，正常应为 0；出现非空说明来源不是 relay 注册或包被改过，先查清再迁。
- 迁移时转换：不做任何处理，原样写入空串。
- 迁移后校验：按 `ServerCode` 非空复查，本批应为 0 条。这一条留着只为占位，避免以后有人凭「外来账号带服务端码」的旧印象再补一段清空逻辑。

③ 机器码

- 为什么用不了：机器码算法已换代（P1：仅主板序列号 SHA-256），旧值既算不出来也匹配不上，拿它做封禁匹配等于永久不命中；旧机器码统一作废，迁移后执行 `ban purge machine` 清理。
- 迁移前预检：统计 `bans.json` 里 `machine` 类的条数，把条数写进迁移日志并在服主侧提示「这些记录迁移后失效」。
- 迁移时转换：`Machine` 字段原样搬，只作历史留档，不写入任何匹配逻辑。`user` 类封禁存的是账号名，账号名不变，迁移后原样生效；`ip` 类按 IP 比对，同样照常生效；只清 `machine` 类。
- 迁移后校验：执行 `ban purge machine`（`ZxmsCommands.cs:657` 已实现）清掉 `machine` 类记录；复查 `BanStore.Check(user, ip, machine)` 只按账号与 IP 命中，`machine` 类条数为 0。

④ 头像

- 为什么用不了：头像按账号名命名 `avatars/<账号名>.png`（`AvatarStore.PathOf`），不按编号；账号名重名时两张图会落到同一个文件名，后写的覆盖先写的。
- 迁移前预检：拿本批账号名与 ZXMS 现有账号表比对，列出重名清单；同时校验每张图不超过 `AvatarStore.MaxBytes`（512 KB）。
- 迁移时转换：无重名的直接写 `avatars/<账号名>.png`；重名的保留 ZXMS 现有图，迁移项这张图不落盘并记冲突；超过 512 KB 的整张拒收并记冲突，不截断。
- 迁移后校验：逐条 `AvatarStore.Load(账号名)` 能读到非空字节；冲突项在 `records.json` 的 `conflicts` 里查得到，且 ZXMS 原图未被改动。

⑤ `User/Data/Servers/{Id}.json`（子服接入账号）

- 不迁，更不能删。这类记录是某台 ZXMS 接入 ZXMOS 时登记的服务端账号，等级字段是占位符 `Protocol.ServerAccountLevel = "-"`，存在 `Servers` 表里，不属于用户数据。
- 它是 ZXMS 自己的接入凭据：删掉等于把这台子服从官方端摘出去，之后 6035 / 6010 / 6037 / 6039 一条都收不到，本服玩家的登录链路直接断。
- 迁移前预检：数一遍 `Servers` 表条数并记进迁移日志，作为迁移后比对的基准。
- 迁移时转换：不做处理。这类记录在 `Servers` 表、不在 `Users` 表，按 `Owner` 过滤时扫不到；这里再写一遍，是因为「等级 `-` 的账号看起来可以跳过」容易被当成可选项，实际是红线。
- 迁移后校验：`Servers` 表条数与迁移前一致，本服接入账号仍能正常连上 ZXMOS。

### 2.6 处置阶梯（ZXMOS 侧状态机）

按「同一来源服 + 同一内容哈希」判定重复。状态存在 `Moderation/servers.json`，每服一条：违规次数、当前状态、状态到期时间、累计内容哈希（滚动 30 天）。

| 次数 | ZXMOS 动作 | 发给 ZXMS 的包 |
| --- | --- | --- |
| 第 1 次 | 拦截并丢弃该条内容 | `6037 ModerationWarn`，等级 1 |
| 第 2 次（30 天内） | 拦截 + 断连 30 分钟（期间拒连） | `6037 ModerationWarn`，等级 2，标注「最后警告」 |
| 第 3 次 | 永久封禁该服码，写入封禁统计，生成申诉工单号 | `6039 ModerationBlock` |

ZXMS 侧收到 6037 / 6039 后按本地配置自行处置，配置项 `moderation.action` 取值 `warn` / `disconnect` / `ban` / `ignore`，默认 `warn`。ZXMS 的处置不改变 ZXMOS 的计数。

断连语义（已定）：ZXMOS 断开的只是 ZXMS 与 ZXMOS 之间的长连接；ZXMS 收到断连后，**立即踢掉本服所有在线玩家**（经 ZXMM 通道的 kick），并在 30 分钟内拒绝与 ZXMOS 重连。玩家侧看到的是被踢出服务器并提示「本服与官方连接已中断」。

踢人由 ZXMS 执行，ZXMOS 不直接操作游戏。ZXMM 仍只是执行器：ZXMS 调它的 kick，它踢完回结果。

报警与提供信息：代码里只做「导出证据包」（命中记录 + 时间线 + 服码 + 账号），导出后由人决定是否报警，程序不自动对外发送。

### 2.7 广场 / 帖子 / 资源（本期只留占位）

在 Shared 加 `Plaza` 命名空间，只放契约：

| 类型 | 内容 |
| --- | --- |
| `IPlazaStore` | `ReadAsync(频道, 游标, 条数)`、`PostAsync(帖子)`、`ModerateAsync(帖子号, 结果)` |
| `PostRecord` | 帖子号、作者账号、频道、标题、正文、发布时间、状态（待审 / 通过 / 退回） |
| `PlazaChannel` | 频道枚举占位，先只有「综合」 |

ZXMOS 侧放 `PlazaService` 空实现，所有方法抛 `NotSupportedException`，并在注释写明「本期未实施」。协议预留 `692–699`，不实现、不发送。

### 2.8 申诉

- 入口：官网网页 `/appeal`，表单字段为服码、工单号、联系邮箱、说明。
- 工单号由 ZXMOS 在永久封禁时生成，格式 `AP-YYYYMMDD-XXXX`，随 `6039 ModerationBlock` 下发给 ZXMS。
- ZXMS 控制台新增 `appeal` 命令，打印申诉链接与工单号，方便服主转发给玩家。
- 处理结果人工写入 `Moderation/appeals.json`；解封用控制台命令，不自动解。

## 3. 协议改动

全部加在 `ZincXManagerShared\Network\Protocol.cs`。本仓协议号一律四位 `6xxx`（实测 89 个 ushort 常量，6000–6085 段连续），下表编号已按实际分配：`6010` 沿用既有 `AccountMigrate`（`Protocol.cs:238`，现有负载 `名称\|密文\|等级` 每行一条，本设计只是往后扩段），`6035–6039` 是 `Protocol.cs` 当前空位（`6034` 之后、`6048` 之前无占用），`6067–6069` 亦空，实施前再核一次。

| 码 | 常量名 | 方向 | 负载 | 说明 |
| --- | --- | --- | --- | --- |
| 6010 | `AccountMigrate` | ZXMOS → ZXMS | `名称\|密文\|等级\|原Id\|注册IP\|最后IP\|机器码\|头像Base64\|内容哈希`，一行一账号，末尾 `EOF\|1` | 既有包扩展（`Protocol.cs:238`），老 ZXMS 只读前三段 |
| 6035 | `MigrateNotice` | ZXMOS → ZXMS | `截止日期\|受影响账号数\|最低软件版本\|第几次提醒` | 新包 |
| 6036 | `MigrateAck` | ZXMS → ZXMOS | `状态\|已收条数\|原因`，状态取值 `ready` / `needupdate` / `ok` / `done` / `err` | 新包；`ok` 表示本批已转换落盘并通过回校验 |
| 6037 | `ModerationWarn` | ZXMOS → ZXMS | `等级\|分类\|命中词哈希\|内容哈希\|时间\|说明` | 新包 |
| 6038 | `ModerationWarnAck` | ZXMS → ZXMOS | `处置\|说明`，处置取值 `warn` / `disconnect` / `ban` / `ignore` | 新包 |
| 6039 | `ModerationBlock` | ZXMOS → ZXMS | `服码\|工单号\|时间\|申诉链接` | 新包 |

字段里的竖线在发送前替换成 `/`，与 ZXMM 通道的约定一致。

两仓共用主仓 Shared：官方仓 `ZincXManagerShared` 目录已删除，`ZincXManager-Official\ZincXManagerOServer\ZincXManagerOServer.csproj:19` 直接引用主仓 `..\..\ZincXManager\ZincXManagerShared\ZincXManagerShared.csproj`，不存在第二份副本，无需两仓比对。

## 4. 数据结构

ZXMOS：

| 路径 | 内容 |
| --- | --- |
| `User/Data/{Id}.json` | 账号主数据，字段不变 |
| `Moderation/hits.json` | 命中记录，保留 30 天 |
| `Moderation/servers.json` | 每服违规计数与状态 |
| `Moderation/bans.json` | 永久封禁与工单号 |
| `Moderation/appeals.json` | 申诉处理结果 |
| `dict/*.txt` | 分类词库 |

ZXMOS 两张账号表在磁盘上分目录存放：

| ZXMOS 表 | 磁盘位置 | 本轮是否迁 |
| --- | --- | --- |
| `Users`（玩家与原生账号） | `User/Data/{Id}.json` | 只迁 `Owner == 本服接入账号名` 的 |
| `Servers`（子服接入账号） | `User/Data/Servers/{Id}.json` | 不迁、不删 |

ZXMS：

| 路径 | 内容 |
| --- | --- |
| `Data/Moderation/records.json` | 本地收到的警告与处置记录 |
| `Data/Moderation/config` | `moderation.action` 与其余审核配置项 |

迁移落地（ZXMS 侧）：

| 路径 | 内容 |
| --- | --- |
| `User/Data/{Id}.json` 与 `nextid.txt` | 只落 `Owner == 本服接入账号名` 的账号（判定见 2.2）；`Id` 由 `AllocateId()` 重新分配，水位随每次分配落盘 |
| `avatars/<账号名>.png` | 头像按账号名命名，不按编号；重名按 2.5 第 ④ 条处置 |
| `Data/Migrate/records.json` | 审计记录，一账号一条：`from`（原 ZXMOS 编号）、`to`（ZXMS 新编号）、`name`、`at`（ISO 时间）、`conflicts` |
| `Data/Migrate/state.json` | 迁移进度水位：`noticeAt`（首次提醒时间）、`remindAt`（二次提醒）、`deleteAt`（删除时间）、`servers`（每台 ZXMS 的完成情况，由 ZXMOS 随 6035 / 6036 下发，本地留一份） |

## 5. 四端改动清单

| 仓 | 位置 | 改动 |
| --- | --- | --- |
| Shared | `Account\MachineCode.cs` | 已完成：仅主板序列号 SHA256，三平台取法（`MachineCode.cs:20-30`） |
| Shared | `Network\Protocol.cs` | 新增 6035–6039 常量与负载说明；6010 为扩展 |
| Shared | `Account\PasswordHash.cs` | 增加兼容校验方法 |
| Shared | `Plaza\*`（新） | 只放契约与 DTO |
| Client | `MachineCode.cs` | 已完成：文件已删除，改引用 Shared |
| Client | 登录与引导两处 | 已完成：取值点为 Shared 的 `MachineCode.ValueForLogin`（`LoginViewModel.cs:315`、`OobeViewModel.cs:471`） |
| Server | `Program.cs` 登录路径 | 机器码改动后老封禁按账号与 IP 兜底 |
| Server | 迁移接收 | 处理 6035 / 6010 / 6036，落盘并适配本地账号表 |
| Server | 审核处置 | 处理 6037 / 6039，按 `moderation.action` 处置 |
| Server | 控制台 | 新增 `appeal`、`moderation` 两个命令 |
| OServer | `CrossRelay.cs` | 转发前过审核 |
| OServer | 公告推送路径 | 发送前过审核 |
| OServer | 迁移调度（新） | 30 天计时、分批推送、到期删除 |
| OServer | `Moderation/*`（新） | 命中、计数、封禁、申诉、词库加载 |
| Mod | 无改动 | ZXMM 不参与判断 |
| 官网 | `/appeal` 页面（新） | 申诉表单 |

## 6. 迁移时序（文字版）

1. ZXMS 连上 ZXMOS 并完成登录。
2. ZXMOS 按 `Owner` 查该服名下账号数量（只算 `Owner` 等于该服接入账号名的 `Users` 记录），发 6035。
3. ZXMS 比对自身软件版本与 6035 里的最低版本：低于门槛回 `needupdate` 并提示更新；达到门槛回 `ready`。
4. ZXMOS 按批发 6010，每批以 `EOF|1` 收尾。
5. ZXMS 按 `Owner` 过滤每一批：只留 `Owner` 等于本服接入账号名的记录，其余排除并把条数记进 `Data/Migrate/records.json`。这一步防一台 ZXMS 把别家的账号搬走。
6. ZXMS 对过滤后的每一批做三步，顺序不能反：
   - 转换：按 2.4 逐字段映射，按 2.5 重写编号与好友档、重写绑定行、落头像。
   - 落盘：账号写 `User/Data/{Id}.json`，头像写 `avatars/<账号名>.png`，审计写 `Data/Migrate/records.json`，进度写 `Data/Migrate/state.json`。
   - 回校验：按 2.5 每条列的校验动作复查一遍。
7. 三步全过才回 6036 `ok`（本批落盘成功的回执）；任一步失败回 6036 `err` 并带原因，这一批下次重收。
8. 全部批次收完，ZXMS 回 6036 `done` 与账号总数。
9. ZXMOS 只在收到成功回执后才把该账号标为已迁；没收到就不标，下次重试。
10. ZXMOS 侧删除只在 `deleteAt` 到点且该账号状态为已迁时执行；未迁的账号照常重试，不删。
11. 未完成的服在 D+30 收到第二次 6035；再 7 天未完成即删除数据并记审计。

顺序反过来会丢账号：ZXMOS 先标已迁、ZXMS 却没落盘成功，重试就不会再推，到了 `deleteAt` 两边都没有这份数据。所以「ZXMS 落盘成功」在前，「ZXMOS 标记已迁」在后，中间只靠 6036 的回执串起来。

## 7. 兼容与回滚

- 老 ZXMS 不认识 6035 / 6037 / 6039：按协议惯例直接丢弃未知包，不影响原有功能；ZXMOS 侧照常记录未迁移与违规计数。
- 6010 从三段扩到九段：老 ZXMS 只读前三段即可完成最小迁移（名称、密文、等级），其余段落被忽略。
- 机器码换算法不可回滚，只能靠公告；实现上不保留旧算法分支，避免两套值混用。
- 审核模块可整体关闭：配置 `moderation.enabled=false` 时全部放行，只记 Warn 日志，便于出问题时先止血。

## 8. 测试计划（按七项验收线）

1. 逐功能：机器码三平台取值；词库命中与不命中；归一化（全角、繁体、零宽字符）；6010 分批边界（正好 8 MB、超 8 MB）；6036 各状态；6037 / 6039 处置四种分支。
2. 逐流程：ZXMS 连接 → 6035 → ready → 6010 分批 → done 全链路；违规三次走到永久封禁；申诉工单号生成与链接可打开；旧版 ZXMS 收到 6035 后不被踢线。
3. 实机验证：起 ZXMS + ZXMOS 两进程，真发一条含词内容，看 ZXMOS 日志拦截、ZXMS 收到 6037 并按配置处置。
4. 仿真测试：本机回环跑两个 ZXMS 与一个 ZXMOS，脚本按协议发 6015（原文写 615，据 `Protocol.cs:127` `FriendRelay=6015` 订正）与 6010。
5. 模拟测试：半包与粘包、超 8 MB 负载、断线重连期间的 30 分钟封禁、重复内容哈希、未知包丢弃；越界防护：构造一批 6010 包，其中混入 `Owner` 属于另一台 ZXMS 的账号，ZXMS 必须把这类记录排除、不落盘，并把排除条数记进 `Data/Migrate/records.json`；本服账号照常落盘。
6. 代码审查：审核在主线程还是后台、词库加载的内存占用、迁移大数据是否阻塞连接、封禁状态是否落盘、异常是否吞掉。
7. 全量回归：tests 项目全跑，另加本设计新增的套件。

## 9. 分阶段实施

| 阶段 | 内容 | 可独立交付 |
| --- | --- | --- |
| P1 | 机器码改仅主板序列号，合并两份实现 | 是 |
| P2 | 迁移协议（6035 / 6036 / 6010 扩展）与 30 天计时 | 是 |
| P3 | 审核（词库、匹配、命中记录）与处置阶梯 | 是 |
| P4 | 申诉（工单、官网页面、控制台命令） | 依赖 P3 |
| P5 | 广场占位（只放契约与空实现） | 是 |

建议按 P1 → P2 → P3 → P4 → P5 走，每阶段单独发版。

## 10. 未决问题与默认值

2026-11-19 已定的五个问题不再单列，结论已在正文：断连连带踢玩家见 2.6，同服私聊审核见 2.3.1，永久封禁人工解封见 2.8，词库更新方式见 2.3，报警不自动见 2.6。本节只留没有定下来的。

| 序号 | 问题 | 当前默认 | 待谁确认 |
| --- | --- | --- | --- |
| 1 | 好友档里指向别的服的条目怎么处理 | 指向本服的按新编号重写；指向别的 ZXMS 或 ZXMOS 的保持原字符串不动 | 用户 |
| 2 | 聊天历史是否随迁移搬 | 不搬：旧编号失效后历史按新编号接不上 | 用户 |
| 3 | 6036 是否另立 `batch` 表示「分批」语义 | 回执状态词统一用 `ok`（与第 3 节负载表一致）；若后续要实现「分批」语义再另起状态词，不复用 `ok` | 用户 |

实施时按以下默认值执行，用户未单独提出时不另行确认：

- 违规计数的滚动窗口 30 天，与内容哈希去重窗口一致。
- 同服私聊命中只记本地，不上报 ZXMOS，不参与官方计数。
- 证据包导出到 `Moderation/exports/<时间戳>/`，含命中记录、涉及账号、处置时间线，不含玩家闲聊原文之外的内容。
- 解封走控制台命令，解封后状态回「正常」，累计违规次数保留。
