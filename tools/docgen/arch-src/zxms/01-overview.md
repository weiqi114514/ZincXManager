# 第 1 章 这一端在链路里负责什么

这一章说清 ZXMS 排在第几层、占哪个端口、按什么顺序起来、越界会怎样。

## 1.1 服务端负责什么 {#s-1-1}

ZXMS 子服端（`ZincXManagerServer`）是链路上唯一做判定的进程。客户端问「能不能进、看得到什么」，答案都在这里出。

| 职责 | 管什么 | 代码坐标 |
| --- | --- | --- |
| 账号 | 登录、注册、头像读取与设置 | `Program.cs:1339-1401`、`Program.ModuleHandlers.cs:108-200` |
| 登录判定 | 白名单、封禁、登录数组、持久登录表、机器码配额 | `Program.cs:1016-1128` |
| 模块清单 | 连上后下发 2002，决定客户端显示哪些入口 | `Program.ModuleHandlers.cs:61-83` |
| 消息路由 | 好友私聊与消息历史按归属服转发 | `ModuleRules.cs:63-145` |
| 插件宿主 | 每插件一个可回收加载上下文，热重载在运行期 | `Program.cs:2205-2220` |
| 落盘 | 配置、账号库、插件数据、消息存档 | `Program.cs:2190`、`Program.cs:2215` |

同一层还有三个进程，各自管一摊。

- ZXMOS 官方端（`ZincXManagerOServer`）：官方账号、头像、消息分发。
- 聊天宿主（`ZincXManagerChat`）：独立进程，HTTP 服务，给客户端拉聊天数据。
- 许可证工具（`ZincXManagerLicense`）：签发与校验 `official.lic`。

ZXMM 模组不属于这一层。它只上报事件、只执行被调用的方法，判断一律回 ZXMS（`ZxmmApi.cs:23-24`）。

## 1.2 进程与端口 {#s-1-2}

平台自己监听三个端口，另有两个端口是别人的。

| 端口 | 谁监听 | 谁连进来 | 用途 |
| --- | --- | --- | --- |
| 21000 | ZXMS | ZXMC 客户端 | 客户端接入，键名 `czport` |
| 21200 | ZXMM 模组 | ZXMS | 专用通道，默认只绑回环 |
| 21300 | 聊天宿主 | ZXMC 客户端 | 聊天数据，等于 `czport` 加 300 |
| 25575 | MC 服务端 RCON | ZXMS（控制台模式 1） | 往 MC 发命令 |
| 25565 | MC 服务端 | 玩家客户端 | 游戏本体连接，平台不碰 |


<img src="../img/fig-2-1.png" alt="图 2-1 连接拓扑：客户端连子服，子服连官方端与模组">

<p class="figcap">图 2-1 连接拓扑：客户端连子服，子服连官方端与模组</p>


21000 的默认值是 21000（`Program.cs:168`），监听地址是 `IPAddress.Any`（`Program.cs:2237`），启动日志写 `0.0.0.0:{czport}`（`Program.cs:2318`）。

21200 由模组监听，ZXMS 是发起方。默认目标 `127.0.0.1:21200`（`Program.cs:143`、`ZxmmApi.cs:86`），键名 `zxmmapi`。

21300 是固定偏移：`czport` 加 300（`ChatStartup.cs:34` 的 `ChatPortOffset`）。聊天宿主先看 `chatport`，缺失时按偏移算并写回配置（`ChatStartup.cs:97-114`，写回在 `:111`）。

25575 是 MC 默认 RCON 端口，写在每台服的一行里（`ZxmmRegistry.cs:64`）。控制台模式 1 才用 RCON，模式 0 走 ZXMM 桥接（`ConsoleRouter.cs:12`、`ConsoleRouter.cs:137`）。

25565 不归平台管。平台既不监听游戏端口，也不知道游戏端口是多少。

## 1.3 启动顺序与自检 {#s-1-3}

`Main` 的顺序固定，改之前先看这几步的依赖（`Program.cs:2179-2378`）。

1. 打印横幅，开日志（`Program.cs:2185-2187`）。
2. 读 `config.ini`，缺项就地提问（`Program.cs:2190`、`Program.cs:1928`）。
3. 建命令表（`Program.cs:2193`）。
4. 按 `modules=` 装配模块，关掉的不 new（`Program.cs:2200`）。
5. 插件根目录就绪，启动插件（`Program.cs:2215-2216`）。
6. 注册插件命令（`Program.cs:2220`）。
7. 拉起 ZXMM 专用通道并连上（`Program.cs:2230-2233`）。
8. 建 TCP 服务端，挂收包总入口（`Program.cs:2237`、`Program.cs:2313`）。
9. 开始监听 `0.0.0.0:{czport}`（`Program.cs:2317`）。
10. `connectOS=1` 时连官方端（`Program.cs:2331-2333`）。

自检有四处。

- 监听失败直接 Fatal 并退出，退出码 1（`Program.cs:2326`）。
- 首启耗时写进日志，方便判断冷启动是否正常（`Program.cs:2320`）。
- 每条连接一个收包队列，慢 handler 只堵自己那条连接（`TcpServer.cs:35-36`）。
- 握手看门狗默认不限时，ZXMS 建服务端时没传超时（`TcpServer.cs:43-49`、`Program.cs:2237`）。

连上之后先发三个包：2000 报身份、2001 报名称、2002 报配置（`Program.cs:2253-2259`）。

## 1.4 越界代价 {#s-1-4}

服务端只做判定。越界有三种，代价各不相同。

- 直接改 MC 世界：服务端没有方块 API。改方块要在 MC 主线程执行，只有模组能做（`ZxmmApi.cs:23-24`）。绕过去的代价是区块被改写却不触发事件，两端状态对不上。
- 出 UI：服务端是控制台进程。远程机器没有桌面会话，窗口画不出来。
- 让判定散到模组：模组是纯执行器，一加判断就无法统一审计（`ZxmmApi.cs:23-24`）。

反过来，客户端不许读写服务端文件，也不许自己决定登录结果。判定只有一个出口，就是这里。

<!-- generated from tools/docgen/arch/zxms/01-overview.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
