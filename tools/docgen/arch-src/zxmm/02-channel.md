# 第 2 章 专用通道 21200

这一章讲清 21200 上的行协议、12 个方法与失败约定。

## 2.1 为什么是文本行协议 {#s-2-1}

两端不是同一种语言：模组是 Java，ZXMS 是 C#。

模组不引用任何 C# 程序集。`build.gradle` 里连 `dependencies` 块都没有（`build.gradle:1-35`）。

.NET 两端用的二进制包头是 `Id|Type|Flags|Length|Data`，Java 侧解析不了。

两端唯一共用的东西就是这串文本行，靠两边注释各自维护。

所以这条通道没有协议号表。方法名就是字符串（`ZxmmApi.java:263-266`）。

一行一条，竖线分隔字段，编码 UTF-8（`ZxmmApi.java:189-191`、`:226-227`）。

同一条 TCP 连接双向跑请求与事件。

## 2.2 九种行格式 {#s-2-2}

表 2-1 行格式

| # | 行 | 方向 | 说明 |
| --- | --- | --- | --- |
| 1 | `hello\|令牌` | ZXMS → 模组 | 配了令牌才要，5 秒内必须发到（`ZxmmApi.java:196-208`） |
| 2 | `id\|本服编号\|本服名称` | 模组 → ZXMS | 连上第一行就报身份（`ZxmmApi.java:213`） |
| 3 | `evt\|joined\|玩家名\|IP` | 模组 → ZXMS | 玩家已进服（`ZxmmApi.java:105-113`） |
| 4 | `evt\|joining\|玩家名\|IP` | 模组 → ZXMS | 玩家连接中，等放行（`ZxmmApi.java:149-155`） |
| 5 | `joinok\|玩家名` | ZXMS → 模组 | 连接阶段放行回执，不是请求方法：ZXMS 判定放行后在同一条连接上发，模组收到立刻放行；不带请求 id，不回任何行（`ZxmmApi.java:136-146`、`:249-253`） |
| 6 | `evt\|console\|文本` | 模组 → ZXMS | 控制台一行，订阅后才发（`ConsoleBridge.java:220`） |
| 7 | `req\|id\|方法\|参数…` | ZXMS → 模组 | 要求执行一个方法（`ZxmmApi.java:255-260`） |
| 8 | `res\|id\|ok\|结果` | 模组 → ZXMS | 成功，结果段不转义（`ZxmmApi.java:401-403`） |
| 9 | `res\|id\|err\|原因` | 模组 → ZXMS | 失败，原因原样给用户看（`ZxmmApi.java:406-408`） |

`joinok|玩家名` 在拆字段之前单独识别（`ZxmmApi.java:249-253`）；模组只按玩家名找到等待中的登录并放行，不回行（`ZxmmApi.java:136-146`）。其余字段少于 3 个、或第一段不是 `req` 的行，模组当没看见，不回错误（`ZxmmApi.java:255-260`）。

`id` 由 ZXMS 生成，模组原样带回。两边靠它配对（`ZxmmApi.cs:530-562`）。

结果段里再出现竖线不再拆字段，ZXMS 只取前几段，剩下整段拼回（`ZxmmApi.cs:313-319`）。

## 2.3 监听、连接、令牌 {#s-2-3}

模组是监听方。默认只听 `127.0.0.1:21200`（`ZxmmConfig.java:34`、`ZxmmApi.java:60`；监听在 `:160-162`）。

ZXMS 是连接方，反向连进来（`ZxmmApi.cs:190-191`）。

`bind` 或 `accept` 失败，3 秒后重来，不会一直哑着（`ZxmmApi.java:173-181`）。

同时存在两条连接也不会错乱，事件按连接逐个投递（`ZxmmApi.java:961-972`）。

校验只看模组侧：`api.token` 非空才要 `hello`；空着则本机任何程序都能连进来下发任务（`ZxmmApi.java:196-209`）。ZXMS 的 `zxmmtoken` 非空才发 `hello`，只填模组侧会连不上（`ZxmmApi.cs:202-206`）。

配了令牌就必须先收到 `hello|令牌`，否则断开并告警（`ZxmmApi.java:196-208`）。

把 `api.host` 改成 `0.0.0.0` 又不填令牌，等于把踢人接口开到公网（`ZxmmConfig.java:105`）。

本服编号 9 位，首次启动生成后写回配置（`ZxmmConfig.java:81-85`）。

身份行只报编号与名称，`console.mode` 不在行里（`ZxmmApi.java:213`）。

## 2.4 方法表 {#s-2-4}

十二个方法，一行一个：5 个 ZXMS 侧有调用方，7 个未接线。分派实现在 `ZxmmApi.java:248-398`，走 `switch` 表达式；`joinok` 在进入 `switch` 之前单独处理，不是方法。

表 2-2 方法表

| 方法 | 参数 | 回什么 | 回主线程 | ZXMS 是否调用 |
| --- | --- | --- | --- | --- |
| `kick` | 玩家名、原因 | ok `已踢出`；err `没有这个在线玩家` | 是 | 是，`Program.cs:687` |
| `list` | 无 | ok 逗号分隔的玩家名，没人给空串 | 是 | 未接线（封装 `ZxmmApi.cs:484`） |
| `info` | 玩家名 | ok `名\|维度\|X\|Y\|Z`，不在线给空串 | 是 | 未接线（封装 `:493`） |
| `say` | 内容 | ok `已广播`；内容空回 err | 是 | 未接线（封装 `:507`） |
| `online` | 玩家名 | ok `1` 或 `0` | 是 | 未接线（封装 `:500`） |
| `console` | 命令行 | ok 执行期间的输出，空输出给 `已执行` | 是 | 是，`Zxms\ConsoleRouter.cs:149` |
| `config` | 文件相对路径、键、值 | ok 改之前的值 | 否 | 是，`Zxms\ConsoleRouter.cs:156` |
| `console.tap` | `1` 或 `0` | ok `持续输出已开` 或 `已关` | 否 | 是，`Program.cs:885` |
| `inv` | 玩家名 | ok 背包 JSON，36 格 | 是 | 未接线（封装 `:445`，C# 名 `InventoryAsync`） |
| `give` | 玩家名、物品 ID、数量、可选格子 | ok JSON；err 说明没给出去 | 是 | 未接线（封装 `:457`） |
| `take` | 玩家名、物品 ID、数量、可选格子 | ok JSON；err 说明没取走 | 是 | 未接线（封装 `:474`） |
| `ping` | 无 | ok `pong` | 否 | 是，心跳直呼 `CallAsync("ping")`（`ZxmmApi.cs:278`） |

表里没有的方法回 `没有这个方法: 方法名`（`ZxmmApi.java:393`）。

**方法都可用**：标「未接线」的 7 个是 `list`、`info`、`say`、`online`、`inv`、`give`、`take`。「未接线」指 ZXMS 侧当前没有调用方，不等于不能用，也不代表可以删。要用得先在 ZXMS 里补调用方。

复核：`git grep -n 'CallAsync("' ZincXManagerServer/Zxmm/ZxmmApi.cs`

`ping` 不走封装：心跳里直接 `CallAsync("ping")`（`ZxmmApi.cs:278`），封装 `PingAsync`（`:511`）零调用。

`config` 的值段可以为空，空等于清空该键，所以它逐段取，不用 `rest`（`ZxmmApi.java:300-312`）。

`console` 的回执是执行期间的输出：多行用 `⏎` 拼成一行，超过 2000 字截断并标出总长度（`ConsoleBridge.java:32`、`:35`、`:191-198`）。

## 2.5 主线程执行 {#s-2-5}

玩家表、坐标、背包都是主线程独占的。API 线程直接读会撞异常（`ZxmmApi.java:937-943`）。

碰这些数据的活一律 `mc.submit` 回主线程，最多等 3 秒（`ZxmmApi.java:943-959`）。

3 秒没做完就返回 null，`execute` 把它翻成 err（`ZxmmApi.java:271`、`:327`）。

理由说的是任务性质，不带异常内容：`服务器主线程忙，踢人没执行`。

`config` 与 `console.tap` 不碰世界，直接在 API 线程做完（`ZxmmApi.java:300-317`）。

## 2.6 超时、心跳、重连 {#s-2-6}

表 2-3 时间参数

| 项 | 值 | 位置 |
| --- | --- | --- |
| 单次调用等回执 | 10 秒 | `ZxmmApi.cs:561` |
| 心跳 | 30 秒一次 `ping`，回 `pong` 才算活 | `ZxmmApi.cs:260-287` |
| 令牌握手 | 5 秒 | `ZxmmApi.java:198` |
| 重连间隔 | ZXMS 配置的分钟数，默认 1 分钟 | `ZxmmApi.cs:90` |
| 重连次数 | 不设上限，每轮连一次 | `ZxmmApi.cs:245-250` |
| 关掉自动重连 | 分钟数填 0 | `ZxmmApi.cs:239-243` |
| 重连间隔键 | `zxmm.reconnect`，默认 1 分钟，范围 0–25565 | `Program.cs:155`、`:158`、`:322` |
| 连接目标键 | `zxmmapi`，默认 `127.0.0.1:21200` | `Program.cs:143`、`:146` |
| 令牌键 | `zxmmtoken`，空 = 不发 `hello` | `Program.cs:149` |
| 进服事件去重 | 同名同 IP 2 秒内只算一次 | `ZxmmApi.cs:363-389` |

分钟数填 0 之后要人工连，命令是 `zxmm connect`（`ZxmsCommands.cs:765`，注册在 `:96`）。

心跳失败会主动断开，读循环跟着重连。不主动断的话，半开连接会让踢人一直等到 10 秒超时（`ZxmmApi.cs:23`）。

## 2.7 失败约定 {#s-2-7}

踢不到人必须回 err（`ZxmmApi.java:271-273`）。

回 ok 会让 ZXMS 以为踢掉了。玩家还在服里，日志与事实相反。

解析不通过的命令也必须 err，不能混在 ok 的输出里（`ZxmmApi.java:284-295`）。

参数里的竖线在发送前换成 `/`（`ZxmmApi.cs:545`）。不换的话对面会拆成两个字段。

模组回写控制台行时，换行与竖线都清掉，竖线换成全角 `／`（`ConsoleBridge.java:171-173`）。

异常没做单行化，`getMessage()` 原样回，多行会带进 err（`ZxmmApi.java:395-396`）。

## 2.8 断链行为 {#s-2-8}

一条连接都没有时，`pushJoined` 直接返回，不攒队列（`ZxmmApi.java:105-108`）。

`pushJoining` 同样处理（`ZxmmApi.java:149-155`）。

掉线瞬间正在等的回执全部置失败，理由是 `专用通道已断开`（`ZxmmApi.cs:232-235`）。

不攒的理由：进服事件过期就没意义。补发只会让 ZXMS 认错人。

ZXMS 判定放行时在同一条 21200 连接上回 `joinok|玩家名`，模组收到立刻放行，不等 3 秒（`ZxmmApi.java:136-146`、`:249-253`）。ZXMS 没连上，或连上后 3 秒内没收到 `joinok` 或拒绝理由，才按 `check.offline` 兜底；收到拒绝理由直接断开（`LoginCheckFeature.java:96-100`），见 [3.2](./03-events.md#s-3-2)。

内部资料里「最多攒 200 条」的说法与代码不符，以本节为准。

<!-- generated from tools/docgen/arch/zxmm/02-channel.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
