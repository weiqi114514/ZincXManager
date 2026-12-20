# 第 1 章 这一端在链路里负责什么

这一章说清 ZXMS 排在第几层、占哪个端口、按什么顺序起来、越界会怎样。

## 1.1 服务端负责什么 {#s-1-1}

ZXMS 子服端（`ZincXManagerServer`）是链路上唯一做判定的进程。客户端问「能不能进、看得到什么」，答案都在这里出。

| 职责 | 管什么 | 代码坐标 |
| --- | --- | --- |
| 账号 | 登录、注册、头像读取与设置 | `Program.cs:1345-1407`、`Program.ModuleHandlers.cs:108-200` |
| 登录判定 | 白名单、封禁、登录数组、持久登录表、机器码配额 | `Program.cs:1022-1134` |
| 模块清单 | 连上后下发 2002，决定客户端显示哪些入口 | `Program.ModuleHandlers.cs:61-83` |
| 消息路由 | 好友私聊与消息历史按归属服转发 | `ModuleRules.cs:63-145` |
| 插件宿主 | 每插件一个可回收加载上下文，热重载在运行期 | `Program.cs:2272-2286` |
| 落盘 | 配置、账号库、插件数据、消息存档 | `Program.cs:2248`、`Program.cs:2251` |
| 网络接入守卫 | 主端口与聊天口按来源 IP 判定：黑名单、内网与回环放行、离线国家库地区名单 | `Program.cs:1859-1884`、`TcpServer.cs:206-213`、`ZincXManagerChat\Program.cs:97-135` |

同一层还有三个进程，各自管一摊。

- ZXMOS 官方端（`ZincXManagerOServer`）：官方账号、头像、消息分发。
- 聊天宿主（`ZincXManagerChat`）：独立进程，HTTP 服务，给客户端拉聊天数据。
- 许可证工具（`ZincXManagerLicense`）：签发与校验 `official.lic`。

ZXMM 模组不属于这一层。它只上报事件、只执行被调用的方法，判断一律回 ZXMS（`ZxmmApi.cs:23-24`）。

## 1.2 进程与端口 {#s-1-2}

平台自己监听四个端口（含一个仅回环的控制口），另有两个端口是别人的。

| 端口 | 谁监听 | 谁连进来 | 用途 |
| --- | --- | --- | --- |
| 21000 | ZXMS | ZXMC 客户端 | 客户端接入，键名 `czport` |
| 21200 | ZXMM 模组 | ZXMS | 专用通道，默认只绑回环 |
| 21300 | 聊天宿主 | ZXMC 客户端 | 聊天数据，默认等于 `czport` 加 300，键名 `chatport` |
| 21301 | 聊天宿主（仅回环） | ZXMS | 聊天回环控制口，默认 `chatport` 加 1；`chatport=65535` 时取 65534 |
| 25575 | MC 服务端 RCON | ZXMS（控制台模式 1） | 往 MC 发命令 |
| 25565 | MC 服务端 | 玩家客户端 | 游戏本体连接，平台不碰 |


<img src="../img/fig-2-1.png" alt="图 2-1 连接拓扑：客户端连子服，子服连官方端与模组">

<p class="figcap">图 2-1 连接拓扑：客户端连子服，子服连官方端与模组</p>


21000 的默认值是 21000（`Program.cs:169`），监听地址是 `IPAddress.Any`（`Program.cs:2303`），启动日志写 `0.0.0.0:{czport}`（`Program.cs:2384`）。

21200 由模组监听，ZXMS 是发起方。默认目标 `127.0.0.1:21200`（`Program.cs:146`、`ZxmmApi.cs:90`），键名 `zxmmapi`；`config` 模式可改，写盘后重启 ZXMS 生效。

21300 的默认值来自偏移：`czport` 加 300（`ChatStartup.cs:36` 的 `ChatPortOffset`）。聊天宿主先看 `chatport`，值在 1 到 65535 之间就用它；缺失或非法时按偏移算并写回配置（`ChatStartup.cs:113-130`，写回在 `:127`），偏移结果超过 65535 时取 65235（`:123-126`）。

21301 是聊天回环控制口。`ChatHostRunner` 未显式收到控制端口时取 `port + 1`，`port` 不小于 65535 时取 65534（`ChatHostRunner.cs:88`）；聊天宿主自己的默认值同样如此（`ZincXManagerChat\Program.cs:53`），且拒绝控制端口等于聊天端口（`:70-74`）。控制口只绑 `IPAddress.Loopback`，聊天口绑 `IPAddress.Any`（`:122-123`）。自定义 `chatport` 时，`chatport` 与控制口都要能监听：ZXMS 拉起后探活控制口，未通过即报 `聊天宿主控制端口 {ControlPort} 未通过探活` 并停掉宿主（`ChatHostRunner.cs:139-150`、`ChatStartup.cs:69-74`）。

25575 是 MC 默认 RCON 端口，写在每台服的一行里（`ZxmmRegistry.cs:64`）。控制台模式 1 才用 RCON，模式 0 走 ZXMM 桥接（`ConsoleRouter.cs:12`、`ConsoleRouter.cs:137`）。

25565 不归平台管。平台既不监听游戏端口，也不知道游戏端口是多少。

## 1.3 启动顺序与自检 {#s-1-3}

`Main` 的顺序固定，改之前先看这几步的依赖（`Program.cs:2239-2444`）。

1. 打印横幅，开日志（`Program.cs:2245-2247`）。
2. 建插件数据根目录（`PluginDataStore.EnsureRoots`，`Program.cs:2248`）。
3. 读 `config.ini`，缺项就地提问（`Program.cs:2251`、`Program.cs:1988`）。
4. 初始化网络接入守卫（`InitializeNetGuard`，`Program.cs:2252`；定义在 `:1859-1884`）。
5. 注册进程退出钩子：停聊天宿主、停网络守卫（`Program.cs:2253-2257`）。
6. 建命令表（`Program.cs:2260`）。
7. 按 `modules=` 装配模块，关掉的不 new（`Program.cs:2267`）。
8. 插件系统启用时启动插件：扫描、编译、装配（`Program.cs:2272-2283`，`PluginRegistry.Start` 在 `:2282`）。
9. 注册插件命令（`Program.cs:2286`）。
10. 拉起 ZXMM 专用通道并连上（`Program.cs:2296-2299`）。
11. 建 TCP 服务端并传入网络守卫，挂收包总入口（`Program.cs:2303`、`Program.cs:2379`）。
12. 开始监听 `0.0.0.0:{czport}`（`Program.cs:2383`）。
13. `connectOS=1` 时连官方端（`Program.cs:2397-2399`）。

自检有四处。

- 监听失败直接 Fatal 并退出，退出码 1（`Program.cs:2392`）。
- 首启耗时写进日志，方便判断冷启动是否正常（`Program.cs:2386`）。
- 每条连接一个收包队列，慢 handler 只堵自己那条连接（`TcpServer.cs:36-37`）。
- 握手看门狗默认不限时，ZXMS 建服务端时没传超时（`TcpServer.cs:44-53`、`Program.cs:2303`）。

连上之后先发三个包：2000 报身份、2001 报名称、2002 报配置（`Program.cs:2319-2325`）。

## 1.4 越界代价 {#s-1-4}

服务端只做判定。越界有三种，代价各不相同。

- 直接改 MC 世界：服务端没有方块 API。改方块要在 MC 主线程执行，只有模组能做（`ZxmmApi.cs:23-24`）。绕过去的代价是区块被改写却不触发事件，两端状态对不上。
- 出 UI：服务端是控制台进程。远程机器没有桌面会话，窗口画不出来。
- 让判定散到模组：模组是纯执行器，一加判断就无法统一审计（`ZxmmApi.cs:23-24`）。

反过来，客户端不许读写服务端文件，也不许自己决定登录结果。判定只有一个出口，就是这里。

## 1.5 网络接入守卫 {#s-1-5}

安全线新增的接入守卫管两个入口：ZXMS 主端口 21000（`TcpServer` 接受连接时判定，见 `TcpServer.cs:155`、`:175`、`:206-213`）与聊天宿主 21300（Kestrel 连接门卫在读取 HTTP 前判定，见 `ZincXManagerChat\Program.cs:122`、`NetChatConnectionGate.cs:25-59`）。

两个入口共用同一套判定，实现在 `NetConnectionPolicy.Evaluate`（`NetConnectionPolicy.cs:82-96`）：

1. 规范化远端地址；无效地址拒绝（`:84-85`）。
2. 命中黑名单拒绝（`:86`）。
3. 内网与回环放行（`:87`）。
4. 地区名单为空按配置无效拒绝（`:88`）。
5. 离线国家库不可用拒绝（`:90-91`）；查不到地区拒绝（`:92`）。
6. 地区码在名单内放行，否则拒绝（`:93-95`）。

守卫是 fail-closed：地区名单为空、升级缺键写空占位、国家库缺失或损坏时，公网连接一律拒绝，内网与回环仍放行。主端口包声明的负载超过 10 MiB 时按声明长度三档处置，详见 [第 3 章 3.1 节](./03-protocol.md)。配置键 `netconnectarea` 见 [6.4](./06-data.md#s-6-4)，聊天宿主与回环控制面的契约见 [7.4](./07-peers.md#s-7-4)。

<!-- generated from tools/docgen/arch/zxms/01-overview.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
