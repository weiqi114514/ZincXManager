# 第 2 章 专用通道 21200

这一章讲清 21200 上的行协议、12 个方法与失败约定。

## 2.1 为什么是文本行协议 {#s-2-1}

两端不是同一种语言：模组是 Java，ZXMS 是 C#。

模组不引用任何 C# 程序集。`build.gradle` 里连 `dependencies` 块都没有（`build.gradle:1-35`）。

.NET 两端用的二进制包头是 `Id|Type|Flags|Length|Data`，Java 侧解析不了。

两端唯一共用的东西就是这串文本行，靠两边注释各自维护。

所以这条通道没有协议号表。方法名就是字符串（`ZxmmApi.java:240`）。

一行一条，竖线分隔字段，编码 UTF-8（`ZxmmApi.java:170-171`）。

同一条 TCP 连接双向跑请求与事件。

## 2.2 八种行格式 {#s-2-2}

表 2-1 行格式

| # | 行 | 方向 | 说明 |
| --- | --- | --- | --- |
| 1 | `hello\|令牌` | ZXMS → 模组 | 配了令牌才要，5 秒内必须发到（`ZxmmApi.java:176-188`） |
| 2 | `id\|本服编号\|本服名称` | 模组 → ZXMS | 连上第一行就报身份（`ZxmmApi.java:193`） |
| 3 | `evt\|joined\|玩家名\|IP` | 模组 → ZXMS | 玩家已进服（`ZxmmApi.java:106`） |
| 4 | `evt\|joining\|玩家名\|IP` | 模组 → ZXMS | 玩家连接中，等放行（`ZxmmApi.java:134`） |
| 5 | `evt\|console\|文本` | 模组 → ZXMS | 控制台一行，订阅后才发（`ConsoleBridge.java:220`） |
| 6 | `req\|id\|方法\|参数…` | ZXMS → 模组 | 要求执行一个方法（`ZxmmApi.java:232`） |
| 7 | `res\|id\|ok\|结果` | 模组 → ZXMS | 成功，结果段不转义（`ZxmmApi.java:376`） |
| 8 | `res\|id\|err\|原因` | 模组 → ZXMS | 失败，原因原样给用户看（`ZxmmApi.java:381`） |

字段少于 3 个、或第一段不是 `req` 的行，模组当没看见，不回错误（`ZxmmApi.java:232-234`）。

`id` 由 ZXMS 生成，模组原样带回。两边靠它配对（`ZxmmApi.cs:482-520`）。

结果段里再出现竖线不再拆字段，ZXMS 只取前几段，剩下整段拼回（`ZxmmApi.cs:309-319`）。

## 2.3 监听、连接、令牌 {#s-2-3}

模组是监听方。默认只听 `127.0.0.1:21200`（`ZxmmConfig.java:34`、`ZxmmApi.java:56`）。

ZXMS 是连接方，反向连进来（`ZxmmApi.cs:187`）。

`bind` 或 `accept` 失败，3 秒后重来，不会一直哑着（`ZxmmApi.java:153-157`）。

同时存在两条连接也不会错乱，事件按连接逐个投递（`ZxmmApi.java:936-946`）。

校验只看模组侧：`api.token` 非空才要 `hello`；空着则本机任何程序都能连进来下发任务（`ZxmmApi.java:176`）。ZXMS 的 `zxmmtoken` 非空才发 `hello`，只填模组侧会连不上（`ZxmmApi.cs:198`）。

配了令牌就必须先收到 `hello|令牌`，否则断开并告警（`ZxmmApi.java:185-188`）。

把 `api.host` 改成 `0.0.0.0` 又不填令牌，等于把踢人接口开到公网（`ZxmmConfig.java:105`）。

本服编号 9 位，首次启动生成后写回配置（`ZxmmConfig.java:81-85`）。

身份行只报编号与名称，`console.mode` 不在行里（`ZxmmApi.java:193`）。

## 2.4 方法表 {#s-2-4}

十二个方法，一行一个：5 个 ZXMS 侧有调用方，7 个未接线。分派实现在 `ZxmmApi.java:240-368`，走 `switch` 表达式。

表 2-2 方法表

| 方法 | 参数 | 回什么 | 回主线程 | ZXMS 是否调用 |
| --- | --- | --- | --- | --- |
| `kick` | 玩家名、原因 | ok `已踢出`；err `没有这个在线玩家` | 是 | 是，`Program.cs:690` |
| `list` | 无 | ok 逗号分隔的玩家名，没人给空串 | 是 | 未接线（封装 `ZxmmApi.cs:436`） |
| `info` | 玩家名 | ok `名\|维度\|X\|Y\|Z`，不在线给空串 | 是 | 未接线（封装 `:445`） |
| `say` | 内容 | ok `已广播`；内容空回 err | 是 | 未接线（封装 `:459`） |
| `online` | 玩家名 | ok `1` 或 `0` | 是 | 未接线（封装 `:452`） |
| `console` | 命令行 | ok 执行期间的输出，空输出给 `已执行` | 是 | 是，`Zxms\ConsoleRouter.cs:149` |
| `config` | 文件相对路径、键、值 | ok 改之前的值 | 否 | 是，`Zxms\ConsoleRouter.cs:156` |
| `console.tap` | `1` 或 `0` | ok `持续输出已开` 或 `已关` | 否 | 是，`Program.cs:876` |
| `inv` | 玩家名 | ok 背包 JSON，36 格 | 是 | 未接线（封装 `:397`，C# 名 `InventoryAsync`） |
| `give` | 玩家名、物品 ID、数量、可选格子 | ok JSON；err 说明没给出去 | 是 | 未接线（封装 `:409`） |
| `take` | 玩家名、物品 ID、数量、可选格子 | ok JSON；err 说明没取走 | 是 | 未接线（封装 `:426`） |
| `ping` | 无 | ok `pong` | 否 | 是，心跳直呼 `CallAsync("ping")`（`ZxmmApi.cs:274`） |

表里没有的方法回 `没有这个方法: 方法名`（`ZxmmApi.java:367`）。

**方法都可用**：标「未接线」的 7 个是 `list`、`info`、`say`、`online`、`inv`、`give`、`take`。「未接线」指 ZXMS 侧当前没有调用方，不等于不能用，也不代表可以删。要用得先在 ZXMS 里补调用方。

复核：`git grep -n 'CallAsync("' ZincXManagerServer/Zxmm/ZxmmApi.cs`

`ping` 不走封装：心跳里直接 `CallAsync("ping")`（`ZxmmApi.cs:274`），封装 `PingAsync`（`:463`）零调用。

`config` 的值段可以为空，空等于清空该键，所以它逐段取，不用 `rest`（`ZxmmApi.java:274-285`）。

`console` 的回执是执行期间的输出：多行用 `⏎` 拼成一行，超过 2000 字截断并标出总长度（`ConsoleBridge.java:32`、`:35`、`:191-198`）。

## 2.5 主线程执行 {#s-2-5}

玩家表、坐标、背包都是主线程独占的。API 线程直接读会撞异常（`ZxmmApi.java:911-915`）。

碰这些数据的活一律 `mc.submit` 回主线程，最多等 3 秒（`ZxmmApi.java:917-933`）。

3 秒没做完就返回 null，`execute` 把它翻成 err（`ZxmmApi.java:245`、`:333`）。

理由说的是任务性质，不带异常内容：`服务器主线程忙，踢人没执行`。

`config` 与 `console.tap` 不碰世界，直接在 API 线程做完（`ZxmmApi.java:274-291`）。

## 2.6 超时、心跳、重连 {#s-2-6}

表 2-3 时间参数

| 项 | 值 | 位置 |
| --- | --- | --- |
| 单次调用等回执 | 10 秒 | `ZxmmApi.cs:513` |
| 心跳 | 30 秒一次 `ping`，回 `pong` 才算活 | `ZxmmApi.cs:256-283` |
| 令牌握手 | 5 秒 | `ZxmmApi.java:178` |
| 重连间隔 | ZXMS 配置的分钟数，默认 1 分钟 | `ZxmmApi.cs:86` |
| 重连次数 | 不设上限，每轮连一次 | `ZxmmApi.cs:241-247` |
| 关掉自动重连 | 分钟数填 0 | `ZxmmApi.cs:234-239` |
| 重连间隔键 | `zxmm.reconnect`，默认 1 分钟，范围 0–25565 | `Program.cs:152`、`:155`、`:313` |
| 连接目标键 | `zxmmapi`，默认 `127.0.0.1:21200` | `Program.cs:140`、`:143` |
| 令牌键 | `zxmmtoken`，空 = 不发 `hello` | `Program.cs:146` |
| 进服事件去重 | 同名同 IP 2 秒内只算一次 | `ZxmmApi.cs:364-374` |

分钟数填 0 之后要人工连，命令是 `zxmm connect`（`ZxmsCommands.cs:765`，注册在 `:96`）。

心跳失败会主动断开，读循环跟着重连。不主动断的话，半开连接会让踢人一直等到 10 秒超时（`ZxmmApi.cs:23`）。

## 2.7 失败约定 {#s-2-7}

踢不到人必须回 err（`ZxmmApi.java:245-247`）。

回 ok 会让 ZXMS 以为踢掉了。玩家还在服里，日志与事实相反。

解析不通过的命令也必须 err，不能混在 ok 的输出里（`ZxmmApi.java:268`）。

参数里的竖线在发送前换成 `/`（`ZxmmApi.cs:497`）。不换的话对面会拆成两个字段。

模组回写控制台行时，换行与竖线都清掉，竖线换成全角 `／`（`ConsoleBridge.java:171-173`）。

异常没做单行化，`getMessage()` 原样回，多行会带进 err（`ZxmmApi.java:369-371`）。

## 2.8 断链行为 {#s-2-8}

一条连接都没有时，`pushJoined` 直接返回，不攒队列（`ZxmmApi.java:101-104`）。

`pushJoining` 同样处理（`ZxmmApi.java:129-132`）。

掉线瞬间正在等的回执全部置失败，理由是 `专用通道已断开`（`ZxmmApi.cs:228-231`）。

不攒的理由：进服事件过期就没意义。补发只会让 ZXMS 认错人。

断链期间的进服判定交给 `check.offline`，见 [3.2](./03-events.md#s-3-2)。

内部资料里「最多攒 200 条」的说法与代码不符，以本节为准。

<!-- generated from tools/docgen/arch/zxmm/02-channel.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
