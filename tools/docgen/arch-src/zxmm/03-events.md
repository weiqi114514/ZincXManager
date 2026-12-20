# 第 3 章 上报的三个事件

这一章说清模组什么时候开口，每条事件带什么。

另有 ZXMS → 模组 的 `joinok|玩家名` 放行回执，不是上报事件，见 §3.2 与 [2.2](./02-channel.md#s-2-2)。

## 3.1 evt|joined {#s-3-1}

玩家进服后立刻上报。入口是 `PlayerLoggedInEvent`（`ZxmmMod.java:75`）。

只有 `check.enabled` 为真才发（`ZxmmMod.java:80`）。

IP 只取纯地址，不带 `/地址:端口` 的形态（`ZxmmMod.java:97-107`）。

ZXMS 收到后 2 秒内同名同 IP 只处理一次（`ZxmmApi.cs:363-389`）。

处理逻辑在 `HandlePlayerJoinedAsync`（`Program.cs:1276`），模组不参与判定。

## 3.2 evt|joining {#s-3-2}

玩家还在连接阶段就先问 ZXMS，模组等一句结论再决定放不放。

任务注册在 `onRegisterTasks`（`LoginCheckFeature.java:37`）。`check.enabled` 关掉就不注册。

等结论的时长是 3 秒（`LoginCheckFeature.java:30`）。

表 3-1 四种结局

| 情况 | 模组怎么做 | 位置 |
| --- | --- | --- |
| ZXMS 判放行（回 `joinok\|玩家名`） | 立刻放行，不踢，不等满 3 秒 | `ZxmmApi.java:136-146`、`:249-253` |
| 收到理由 | 断开连接，理由显示给玩家 | `LoginCheckFeature.java:96-100` |
| 3 秒没结论 | 按 `check.offline` 处置 | `LoginCheckFeature.java:101-110` |
| 没连上 ZXMS | 按 `check.offline` 处置 | `LoginCheckFeature.java:71-83` |

`check.offline` 只在 ZXMS 没连上，或连上后 3 秒内没收到 `joinok` 或拒绝理由时生效。为 `0` 放行并告警；为 `1` 踢出：没连上说「账号验证服务不可用」，3 秒没结论说「账号验证服务无响应」（`ZxmmConfig.java:48-49`、`LoginCheckFeature.java:77`、`:106`）。收到拒绝理由直接断开，不读 `check.offline`（`LoginCheckFeature.java:96-100`）；未连上是当场判定（`:71-83`），不是等满 3 秒。

默认是 `1`，也就是宁可拒绝，不放错人（`ZxmmConfig.java:49`）。

注释记了这次取舍的来历：2026-11-01 定的是断链放行。2026-12-08 改成默认拒绝（`LoginCheckFeature.java:72-73`）。

等待期间 ZXMS 可以用 `kick` 提前收尾。模组认识这条登录，直接完成等待（`ZxmmApi.java:437-442`）。判定放行走 `joinok`，不走 `kick`，也不回任何行。

## 3.3 evt|console {#s-3-3}

控制台输出默认不发。订阅之后才发（`ConsoleBridge.java:115`）。

订阅入口是 `console.tap`，按连接订阅。别的连接拿不到输出（`ZxmmApi.java:313-317`）。

每条日志行单独发一条，不截断、不拼行（`ConsoleBridge.java:208-222`）。

含 `[ZXMM]` 的行跳过，避免自己的回执再被转发（`ConsoleBridge.java:213`）。

不跳过就会自己喂自己：一次投递产生一条日志，日志又触发一次投递。

连接断开时订阅一起取消。不取消的话日志会一直写向死 socket（`ZxmmApi.java:1006-1008`）。

<!-- generated from tools/docgen/arch/zxmm/03-events.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
