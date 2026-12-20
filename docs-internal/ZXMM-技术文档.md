# ZXMM 模组端技术文档

> 适用版本：ZXMM **b0.6.0**（toml 机器版 `0.6.0`）/ MC **1.21.1** / NeoForge **21.1.264** / JDK **21**
> 最后更新：2026-12-19（同步回归基线：2723 通过 / 0 失败 / 51 套件，EXIT=0，2026-12-19 实测；正文沿用 2026-10-25 全链路修 bug + 实机验证后的内容）
> 基线复跑：`cd tests\ZincXManagerTests` → `dotnet run -c Debug`（先设 `$env:ZXM_LIC_PASS`），末行应为 `合计:通过 2723 / 失败 0   套件 51`；回归日志 `_qa\sec-r2\final-full.txt` 只在本地留存，`_qa\` 不入库（`.gitignore:386`）。

---

## 1. 定位

ZXMM 是跑在 **Minecraft 服务端**里的模组，是整条链路里唯一接触游戏世界的一端，但它**不做任何判断**。

| 它做什么 | 它**不**做什么 |
|---|---|
| 把「玩家进服」报到 ZXMS（`evt|joined`） | 不查登录数组、不建缓存、不查绑定关系 |
| 提供执行接口给 ZXMS 调用（踢人 / 列表 / 信息 / 广播 / 探活） | 不决定"放不放行"，不自己踢人 |

所有业务决策（登录数组、持久登录表、绑定码、账号主人确认）都在 **ZXS** 侧。模组越权做判断 = 架构建反。

> 这张边界表是项目里唯一一份（原 `规范.txt` 里的那份已并入本节），改边界以这里为准。

---

## 2. 拓扑与端口

```
        ┌──── 专用长连接 21200（只听 127.0.0.1）────┐
        │                                          │
  ZXMS ─┤ hello|令牌                    → 模组校验身份
   │     │ joinok|玩家名                  → 模组放行回执
   │     │ evt|joined|玩家名|IP          ← 模组上报进服
   │     │ req|id|方法|参数…             → 模组执行
   │     └ res|id|ok/err|结果            ← 模组回执
   │
   └── 21000 ← ZXMC（玩家管理面板）
```

| 端口 | 方向 | 绑定地址 | 说明 |
|---|---|---|---|
| `21200` | ZXMS → ZXMM | **`api.host`，默认 `127.0.0.1`** | 专用通道，ZXMM 监听、ZXMS 反向连入；断了按 `zxmm.reconnect` 分钟重连，默认 1 |
| `25565` | MC 客户端 → 服务端 | `*` | 玩家进服；模组在 `PlayerLoggedInEvent` 里上报 |

> 不要把 `api.host` 改成 `0.0.0.0`：执行接口能踢人、能全服广播，暴露到公网等于后门。要跨机部署就配 `api.token` 并用防火墙只放行 ZXMS 的 IP。

---

## 3. 部署

1. 把 `ZXMM-b0.6.0.jar` 放进**服务端**的 `mods/`（客户端不需要装）。（这是自己构建得到的产物名；官网下载包名以官网为准）
2. 启动一次，生成 `config/zxmm.properties`（见 §4）。
3. 在 ZXMS 的 `config.ini` 里配两个键：

   ```ini
   zxmmapi=127.0.0.1:21200     ; 模组专用通道地址，支持 [::1]:21200
   zxmmtoken=              ; 与模组 api.token 一致；两边都空 = 不校验
   ```

4. 启动顺序有讲究：ZXMS 先起时按 `zxmm.reconnect` 分钟重连（默认 1）；ZXMM 先起时进服事件直接丢弃，不存队列（见 §7）。

启动日志应看到：

```
[ZXMM] 已加载 b0.6.0，专用通道 127.0.0.1:21200，校验开，令牌未启用，控制台桥接，断链拒绝登录
[ZXMM] 与 ZXMS 的专用通道已启动，监听 127.0.0.1:21200，令牌未启用
[ZXMM] ZXMS 已连上专用通道: /127.0.0.1:xxxxx        ← ZXMS 连进来时
```

---

## 4. 配置（`config/zxmm.properties`）

| 键 | 默认 | 说明 |
|---|---|---|
| `server.id` | 首次生成 | 本服编号，9 位正整数；缺或非正数会重新生成 |
| `server.name` | 空 | 本服名称；空则用编号显示 |
| `api.host` | `127.0.0.1` | 监听地址。**默认只听本机** |
| `api.port` | `21200` | 专用通道端口 |
| `api.token` | 空 | 与 ZXMS 的 `zxmmtoken` 一致的共享令牌。填了就必须收到 `hello\|令牌`，5 秒没有即断连；空 = 不校验 |
| `check.enabled` | `true` | 总开关。`false` = 不上报进服事件（只有执行接口还活着，调试用） |
| `check.offline` | `1` | ZXMS 没连上或 3 秒内没收到 `joinok` 或拒绝理由：`0` 放行（未验证），`1` 拒绝。解析为整数 `0` 才放行；缺项、非数字、其它值按 `1` |
| `console.mode` | `0` | 控制台走哪条路；模组只读不用，也不上报 |

**旧键已删除，且不迁移**：`zxms.host`、`zxms.port`、`check.remember`、`check.failopen`、`check.grace` 五个（`ZxmmConfig.java:24-25`）。模组启动时若发现旧键，按当前生效值重写一份带中文注释的文件；旧键里写的值不会被搬过来。

---

## 5. 专用通道协议（21200，UTF-8 文本行）

> **别和 .NET 端的包头混了**：`Id(u64) | Type(u16) | Flags(u16) | Length(u32) | Data` 那套 16 字节大端包头只用于 ZXMC ↔ ZXMS ↔ ZXMOS 之间；ZXMM 走的是这里的**文本行**协议，两者不通用，Java 侧没有 `Protocol.cs` 那样的协议号表。

| 行 | 方向 | 说明 |
|---|---|---|
| `hello\|令牌` | ZXMS → ZXMM | 仅当模组配了 `api.token`。**5 秒内没收到就断开**，令牌不符也断开 |
| `id\|本服编号\|本服名称` | ZXMM → ZXMS | 连上后先发这一行报身份，ZXMS 读到的第一行永远是它 |
| `evt\|joined\|玩家名\|IP` | ZXMM → ZXMS | 进服事件。**IP 是纯地址**（不带 `/`、不带端口） |
| `evt\|joining\|玩家名\|IP` | ZXMM → ZXMS | 玩家还在连接阶段，问 ZXMS 放不放 |
| `joinok\|玩家名` | ZXMS → ZXMM | 连接阶段放行回执，不是请求方法。ZXMS 判定放行后在同一条 21200 连接上发；不带请求 id，模组不回任何行（`ZxmmApi.java:249-253`） |
| `evt\|console\|一行输出` | ZXMM → ZXMS | 订阅了 `console.tap` 才推；每行一条，不截断、不拼行 |
| `req\|id\|方法\|参数…` | ZXMS → ZXMM | 下发任务，`id` 由 ZXMS 自增 |
| `res\|id\|ok\|结果` | ZXMM → ZXMS | 任务成功 |
| `res\|id\|err\|原因` | ZXMM → ZXMS | 任务失败。**ZXMS 以 `ok`/`err` 判定这件事有没有真的做成** |

### 5.1 执行方法

| 方法 | 参数 | 返回 | ZXMS 是否调用 |
|---|---|---|---|
| `kick` | 玩家名, 理由 | `ok`=`已踢出`；`err`=`没有这个在线玩家` / `服务器主线程忙，踢人没执行` | 是，`Program.cs:687` |
| `list` | — | `ok`=逗号分隔在线名单（空服给空串） | 未接线（封装 `ZxmmApi.cs:484`） |
| `info` | 玩家名 | `ok`=`名\|维度\|X\|Y\|Z`；不在线给空串 | 未接线（封装 `:493`） |
| `online` | 玩家名 | `ok`=`1`/`0` | 未接线（封装 `:500`） |
| `say` | 文本 | `ok`=`已广播`；空内容回 `err` | 未接线（封装 `:507`） |
| `ping` | — | `ok`=`pong` | 是，心跳直呼 `CallAsync("ping")`（`ZxmmApi.cs:278`） |
| `console` | 命令行 | `ok`=执行期间的输出（多行用 `⏎` 拼一行，超 2000 字截断并标总长度），空输出给 `已执行`；解析不过回 `err` | 是，`Zxms\ConsoleRouter.cs:149` |
| `config` | 文件相对路径, 键, 值 | `ok`=改之前的值；路径越界回 `err` | 是，`Zxms\ConsoleRouter.cs:156` |
| `console.tap` | `1`/`0` | `ok`=`持续输出已开`/`已关` | 是，`Program.cs:885` |
| `inv` | 玩家名 | `ok`=背包 JSON，36 格 | 未接线（封装 `:445`，C# 名 `InventoryAsync`） |
| `give` | 玩家名, 物品 ID, 数量, 可选格子 | `ok`=JSON；`err` 说明没给出去 | 未接线（封装 `:457`） |
| `take` | 玩家名, 物品 ID, 数量, 可选格子 | `ok`=JSON；`err` 说明没取走 | 未接线（封装 `:474`） |
| 其它 | — | `err`=`没有这个方法: x` | 不适用 |

约定：

- **理由/广播里的 `|` 不会被截断**：ZXMS 发送前把 `|`、换行替换成 `/` 和空格；模组侧把第 4 段之后的**全部**拼回去。
- **碰游戏状态的活都在服务器主线程**：`kick`、`list`、`info`、`online`、`say`、`console`、`inv`、`give`、`take` 统一 `mc.submit(...)` 回主线程执行，最多等 3 秒；`config`、`console.tap`、`ping` 不碰世界，在 API 线程直接做完。直接跨线程读玩家表会撞 `ConcurrentModificationException`。
- **新增方法要同时改两端**：Java `ZxmmApi.execute` 的 `switch` + C# `ZxmmApi` 的封装 + 测试套件 13。
- **方法都可用**：标「未接线」的 7 个是 `list`、`info`、`online`、`say`、`inv`、`give`、`take`。「未接线」指 ZXMS 侧当前没有调用方，不等于不能用，也不代表可以删；要用得先在 ZXMS 里补调用方。
- **复核**：`git grep -n 'CallAsync("' ZincXManagerServer/Zxmm/ZxmmApi.cs`
- **`ping` 不走封装**：心跳里直接 `CallAsync("ping")`（`ZxmmApi.cs:278`），封装 `PingAsync`（`:511`）零调用。

### 5.2 连接维护

| 机制 | 行为 |
|---|---|
| 重连（ZXMS 侧） | 断开后按 `zxmm.reconnect` 分钟重连，默认 1；填 0 = 不自动重连，要人工执行 `zxmm connect`（`Program.cs:155`、`:158`、`:322`） |
| 重连（模组侧） | 监听 bind/accept 失败每 3 秒重试一次，不会一辈子哑掉（`ZxmmApi.java:173-181`） |
| 探活 | ZXMS 每 30 秒发一次 `ping`，没回 `pong` 就主动断开重连（半开连接不能只靠 10 秒超时发现） |
| keepalive | 两端都开 `SO_KEEPALIVE`，对端进程被强杀时能尽快发现 |
| 去重 | 重连重叠期同一条事件可能投两遍：连接层 2 秒内按「玩家名+IP」去重；ZXMS 侧再按"同一玩家已有待确认请求"去重 |

---

## 6. 进服判定流程（**全部在 ZXMS**）

```
玩家进服 → 模组上报 evt|joined
   ├ ① 登录数组（内存，5 分钟）命中        → 放行，不做事
   ├ ② PersistentLogin.txt 命中            → 写登录数组 → 放行
   ├ ③ 未绑定                            → 生成 6 位绑定码（去掉 0/O/1/I）
   │      → kick("请先绑定账号。绑定码：XXXXXX —— 在 ZXMC 的「小功能组 → 绑定/解绑」里输入这 6 位")
   └ ④ 已绑定                            → 6021 弹给账号的 ZXMC
          ├ 同意   → 登录数组 + 持久登录表（同一玩家只留一行）→ 放行
          ├ 拒绝   → kick("账号主人拒绝了这次登录")
          └ 5 分钟未答 → 6024 通知客户端 + kick("登录确认超时(5 分钟)，请重新进入服务器")
```

补充规则（都踩过坑）：

- **只有被问的那个账号能回答 6022**。别的账号抢答会被记 `[安全] 越权回答登录请求 …` 并忽略，且不会吃掉请求。
- **改绑要清旧玩家**：账号从 A 改绑到 B 时，清 A 的登录数组 + 持久登录表 + 把在线的 A 踢掉，否则 A 不在任何账号名下却还能免确认进服。
- **解绑同理**：删绑定 → 删持久登录 → 清登录数组 → 踢人。
- **踢人不要 `await`**：报文处理是串行的，等踢人回执会把这条连接后面的包堵到 10 秒超时。

---

## 7. 断链行为（不能变成免验证通道）

断链时模组不攒事件、不补报：进服事件没人收就丢了，判定交给连接阶段的 `check.offline`。

连接阶段的正常放行由 `joinok|玩家名` 回执：ZXMS 判定放行后立即在同一条 21200 连接上发，模组收到就放行，不等 3 秒（`ZxmmApi.java:136-146`、`:249-253`）。

| 场景 | 行为 |
|---|---|
| 进服时 ZXMS 没连上 | 连接阶段没连上按 `check.offline` 处置：`1`（默认）立即断开，理由「账号验证服务不可用，请稍后再试」；`0` 放行并告警（`LoginCheckFeature.java:71-83`）。`pushJoining` 在没连接时直接丢弃事件返回（`ZxmmApi.java:149-155`），不放行也不发踢人；`evt\|joined` 没连上直接丢弃（`ZxmmApi.java:105-108`），不攒队列、不提示 |
| ZXMS 判定放行 | 发 `joinok\|玩家名`：登录数组命中、持久登录同 IP 命中、登录确认模块关闭三条分支（`Program.cs:1217`、`:1224`、`:1249`）。模组收到立刻放行（`ZxmmApi.java:136-146`）。`confirmalways=1` 时持久登录分支不命中 |
| ZXMS 判定拒绝 | 只发 `kick`，不发 `joinok`：白名单、封禁、未绑定、已绑定待确认（`Program.cs:1175-1211`、`:1229-1241`、`:1253-1272`）。模组把踢出理由写进等待，登录处收到非空理由直接断开，不读 `check.offline`（`ZxmmApi.java:437-442`、`LoginCheckFeature.java:96-100`） |
| 玩家名为空白 | 直接忽略，不发 `kick` 和 `joinok`（`Program.cs:1160-1163`）；模组 3 秒后按 `check.offline` 处置（`LoginCheckFeature.java:101-110`） |
| 玩家还在连接阶段，ZXMS 没连上 | `check.offline=1`（默认）→ 断开，理由「账号验证服务不可用，请稍后再试」；`0` → 放行并告警（`LoginCheckFeature.java:71-83`） |
| ZXMS 连上了但 3 秒没结论 | `check.offline=1` → 断开，理由「账号验证服务无响应，请稍后再试」；`0` → 放行并告警（`LoginCheckFeature.java:101-110`） |
| 收到理由 | 直接断开，理由显示给玩家（`LoginCheckFeature.java:96-100`） |

ZXMS 发回执走收到这次 `evt|joining` 的那条通道：玩家名去首尾空白，`|` 换 `/`，回车换行换空格，空名不发；写超时 2 秒，写失败记日志并返回 false；未连上、空名直接返回 false，不打日志（`ZxmmApi.cs:403-438`：未连上 `:405-409`、空名 `:412-415`、写失败日志 `:433-437`；调用在 `Program.cs:1129-1147`）。旧 ZXMS 不发 `joinok`、旧 ZXMM 不认 `joinok`，两端都要升级（`ZxmmApi.cs:27-28`、`ZxmmApi.java:54-55`）。

`check.offline` 只在 ZXMS 没连上，或连上后 3 秒内没收到 `joinok` 或拒绝理由时生效：`1` 拒、`0` 放行；收到拒绝理由直接断开，不读 `check.offline`（`LoginCheckFeature.java:71-83`、`:96-100`、`:101-110`）。未连上是当场判定，不是等满 3 秒。解析为整数 `0` 才放行；缺项、非数字、其它值按 `1` 处理（`ZxmmConfig.java:73-74`）。

---

## 8. 排障对照表

| 日志 | 含义 | 处置 |
|---|---|---|
| `专用通道监听 127.0.0.1:21200 失败(…)，3 秒后重试` | 端口被占用或无权限绑定 | `netstat -ano \| findstr 21200` 查占用；确认 `api.host` 是本机地址 |
| `拒绝未通过令牌校验的连接` | 对端没发 `hello`/令牌不对 | 两边令牌必须一致；ZXMS 侧键名是 `zxmmtoken` |
| `连接 … 5 秒内没上报令牌，已断开` | 有程序连上 21200 但不自报身份 | 正常现象（端口扫描/误连）；若 ZXMS 一直连不上，检查它的 `zxmmtoken` |
| `下发踢人任务 X → 没有这个在线玩家` | 人已经走了，踢不到 | 正常，不用处理 |
| `下发踢人任务 X → 专用通道没连上` | 通道断了 | 看 ZXMS 的重连日志与 21200 监听 |
| 进服没触发判定、ZXMS 也没记录 | ZXMS 没连上，事件被直接丢弃（不攒队列） | 看 ZXMS 日志里的 `专用通道已连上`；确认 `zxmmapi=` 地址端口 |
| `登录请求 … 被非绑定账号回答，已忽略` | 有人用别的账号抢答 | 安全拦截生效，顺藤查那台 ZXMC |

---

## 9. 版本与产物

| 位置 | 要求 |
|---|---|
| `neoforge.mods.toml` 的 `version` | **`0.6.0`**（纯数字。写成 `b0.6.0` 会崩服——唯一例外） |
| `neoforge.mods.toml` 的 `displayName` | 含 **`b0.6.0`**（用户可见） |
| `build.gradle` 的 `version` | **`b0.6.0`**（决定产物名 `ZXMM-b0.6.0.jar`，用户可见） |
| 代码里的版本常量 | `ZxmmMod.VERSION = "b0.6.0"`，启动日志用它；改版本要改 build.gradle 的 version、toml 的 version 与 displayName、ZxmmMod.VERSION，共 3 个文件 4 处 |
| 产物 | `build/libs/ZXMM-b0.6.0.jar`（约 40 KB） |
| 依赖 | `modId="neoforge" versionRange="[21.1.0,)"`；`modId="minecraft" versionRange="[1.21.1,1.22)"`；`side=SERVER` |
| modid 三处一致 | `gradle.properties` 的 `mod_id`、`@Mod(ZxmmMod.MODID)`、`neoforge.mods.toml` 的 `modId` |

**版本号规则**（模块 / 三端统一）：

| 场合 | 写什么 | 说明 |
|---|---|---|
| 用户能看到的：界面 / 启动日志 / 产物名 / `displayName` | **`b0.6.0`** | 用户侧必须显示完整版本号 |
| `neoforge.mods.toml` 的 `version` | `0.6.0` | 纯数字硬要求，写 b 会崩服 |
| C# 三端对照 | `<Version>` = `0.6.0`、`<FileVersion>` = `0.6.0.0`、`<InformationalVersion>` = `b0.6.0` | 同一条规则的另一半 |
| 启动日志 | `[ZXMM] 已加载 b0.6.0，专用通道 127.0.0.1:21200，校验开，令牌未启用，控制台桥接，断链拒绝登录` | 由 `ZxmmMod.VERSION` 提供 |

构建：`gradlew.bat build`（JDK 21，`org.gradle.java.home=G:/jdk21`）。
本机无代理时 `maven.neoforged.net` 会卡在 `:createMinecraftArtifacts`，按 `gradle.properties` 注释开代理。

---

## 10. 测试覆盖

回归套件 **13 ZXMM 链路**（`tests/ZincXManagerTests/ZxmmChain.cs`，54 项）用一个「假 ZXMM」替身 + 协议探针，覆盖：

- 未绑定 → 下发 kick（理由带 6 位码）→ 踢人失败被如实记成 `err`
- 绑定码绑定 → 已绑定 → 收到 6021 → 同意 → 写持久登录（纯 IP、单行）
- 持久登录命中不再弹窗；同 IP / 换端口两种重复上报都被拦
- 越权回答 6022 被拒且不吃掉请求
- 改绑 → 旧玩家免登录清掉且被要求重新绑定；解绑 → 踢人 + 持久表清空 + 要重新绑码
- 配了 `zxmmtoken` 后 ZXMS 先发 `hello|令牌`

---

## 11. 开发约定（仅 ZXMM / Java 侧）

> 摘自项目规范 `规范.txt`，只保留与**这个 Java 仓库**相关的条目；ZXMS / ZXMC / ZXMOS / Shared 的 C# 条目不在本页。

### 11.1 注释

- 短，但不能丢信息；写成**活人话**，别写成模板腔。
- 变量注释只写它**表示什么**，一句话就够：

  ```java
  private static int port;      //表示监听端口
  private static String token;  //表示共享令牌
  ```

  反例（太长、等于复述代码）：`//ZXMM 令牌变量存储，用于验证登录流程`。
- 方法、常量同理：一句话说清"干什么"或"什么意思"，不写"这个方法的作用是…"。
- **import 行尾注明用到了里面的什么**（规范第 8 条的 Java 版）：

  ```java
  import java.util.List;                     //导入List(列表接口)
  import java.nio.charset.StandardCharsets;  //导入StandardCharsets(UTF_8)
  import net.minecraft.network.chat.Component; //导入Component(踢人理由)
  ```

  用到的是静态成员时，把它点出来（`//导入StandardCharsets(UTF_8)`），别只写"导入工具类"。

### 11.2 改代码的范围

- **只做被要求的事**，一步不许多做；觉得哪里该顺手改，先问，不许先做再汇报。
- 动手前先找成熟实现（GitHub / CSDN / 官方文档）再落笔，不要凭记忆写 API。
- 需求有歧义必须问；对话话题跨度过大也要先确认。

### 11.3 构建与超时

- 构建统一 `gradlew.bat build`（JDK 21，`org.gradle.java.home=G:/jdk21`），**超时 10 分钟**（规范：JAVA 构建 10 分钟、其他 30 秒、AOT 打包 60 秒）。
- 首次构建要下 NeoForm 反编译，慢是正常的；卡在 `:createMinecraftArtifacts` 就按 `gradle.properties` 注释开代理。
- **已有工具 / 插件优先**（规范第 6 条）：构建走 DSH 的 `mc_gradle` 插件（它会调项目自带 wrapper），链路测试走 `tests/ZincXManagerTests`；有现成插件或脚本能做的，不许再写一套。

### 11.4 测试

- 每写完一个功能必须自测，不能"看起来对"就交。
- 用户说"全量测试"= **全部函数 / 全部类 / 全部功能**都跑，不是抽测。
- 图形界面一律用注入方式操控测试，不要手点。

### 11.5 危险动作要先拿到授权

- 删除文件、AOT 打包、推送、发 Release —— 必须用户明确发话才做。
- 打包是**四端一起**（ZXMS / ZXMC / ZXMM / ZXMOS）；发 Release 时要写更新日志并更新官网技术文档（本页就是"Java 那部分"，不同语言的内容分开写）。

### 11.6 仓库与文档入口

| 项 | 值 |
|---|---|
| 模组工程 | `E:\report\ZincXManager\ZincXManagerMod`（已在主仓内，`ZincXManager.slnx` 的 `/ZincXManagerMod/` 文件夹挂着源码与构建脚本；构建走 `gradlew build`，`dotnet build` 不连带） |
| 技术文档 | 本文件 + `ZXMWeb/arch/zxmm/` 五章（官网可见，入口 `http://zxm.zincms.top/arch/zxmm/01-overview.html`） |
| 主仓（C# 三端 + 模组 + tests + docs） | `E:\report\ZincXManager` |
| 官方端 | `E:\report\ZincXManager-Official` |

动手前先查文档，不要凭记忆写 API。
