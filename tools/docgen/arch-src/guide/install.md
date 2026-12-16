# 安装与连接

<!-- 本页为手写源，生成器跳过（prep_arch_md.py 对 guide 组直接 continue），清空重建 arch-src 时务必保留。 -->

这一篇从下载开始，把客户端和子服务端都跑起来，并让客户端真正连上。

## 这套软件由什么组成

| 组件 | 作用 | 谁需要装 |
| --- | --- | --- |
| ZXMC 客户端 | 你操作的窗口：登录、消息、好友、商店、终端 | 每个玩家 |
| ZXMS 子服务端 | 管账号、绑定、消息、权限、控制台命令 | 开服的人 |
| ZXMOS 官方端 | 账号注册与校验、头像与名称 | 只装一台，大家共用 |
| ZXMM 模组 | 装进 MC 服务端，上报进服事件、执行踢人与控制台 | 有 MC 服的人 |

客户端不会直接连 MC，它连的是 ZXMS；ZXMS 再去连 ZXMOS 和 ZXMM。

## 装之前

- Windows 10 / 11，64 位；官网另发 Linux / macOS 包（`_pack-zip.ps1:30`）。
- 客户端与子服务端都是独立可执行程序，不依赖另装运行时。
- 想连别人的服，只需要装客户端；自己开服才装 ZXMS。

## 下载

1. 打开官网下载页：`http://zxm.zincms.top/download.html`。
2. 选 MSI 安装包或免安装 ZIP。
3. 历史版本在 GitHub Releases，页面底部有入口。

当前版本号 `b0.6.0`。

## 装客户端

**MSI**：双击安装包，按向导下一步，装完从开始菜单启动。

**ZIP**：解压到任意目录，双击 `ZincXManagerClient.exe`。

第一次启动会在程序目录生成 `config.ini`（`ClientConfig.cs:93`），界面偏好、连接地址、更新设置都存在这里。

## 第一次启动客户端：向导

第一次启动会进向导窗口（`OobeWindow.axaml`），按步骤走：

1. 选连接方式。三种（`ConnectViewModel.cs:136-139`）：
   - `SAOS`：子服务端和官方端都连，默认。
   - `OS`：只连子服务端。
   - `OOS`：只连官方服务端。
2. 填地址和端口。子服默认 `127.0.0.1:21000`（`ConnectViewModel.cs:143`、`:147`）。
3. 点「连接」。连上后按钮提示「数据源已连接」（`OobeWindow.axaml.cs:218`）。
4. 注册或登录账号。账号名 2–32 个字符，不能带空格（服务端同一规则，`Program.cs:2802-2805`）。

没走完向导也可以随时在「设置 → 数据源连接」改地址。

## 装子服务端

1. 把 ZIP 解压到一个空目录，路径不要和客户端混在一起。
2. 双击 `ZincXManagerServer.exe`。
3. 控制台先打 banner 和版本（`Program.cs:1573-1580`）：
   ```
   欢迎使用ZincXManager子服务端
   当前版本为 ZXMS-b0.6.0
   ```
4. 首次启动会要求输入账号名：2–32 个字符、不能带空格；直接回车用机器名（`Program.cs:2790-2793`），长度在 `:2802-2805` 校验。
5. 输入完成后生成 `config.ini`，服务端开始监听客户端端口。

看到版本行和监听日志就算启动成功。

## 让客户端连上子服务端

1. 客户端「设置 → 数据源连接」，子服地址填 ZXMS 所在机器的 IP。
2. 端口填 `21000`（改成别的要和服务端 `czport` 一致）。
3. 保存后回登录页，登录。
4. 登录成功后到「管理 → 服务器管理」选要进的 MC 服。

服务端侧用 `net clients` 能看到在线客户端。

## 权限等级

账号等级有四档：`Player`、`LAdmin`、`HAdmin`、`System`。

`LAdmin` / `HAdmin` / `System` 算管理账号（`Protocol.cs:448`），左侧多出「服务器管理、功能、ZXM 管理、查询统计」四类入口；普通玩家只看到玩家端六个分区和设置。

## 验证清单

装完按顺序跑这三条，都通过就算装好了：

1. 服务端控制台 `net status`：显示官方端连接状态与本服信息。
2. 服务端控制台 `user list`：能看到刚注册的账号。
3. 客户端登录后进「设置」，数据源显示已连接的主机与端口。

## 常见问题

**客户端连不上子服务端**
先确认 ZXMS 控制台有监听日志；再确认客户端填的 IP 和 `czport` 一致；最后查防火墙是否放行该端口。

**登录被拒，提示版本过低**
服务端开了强制更新（`forceupdate=1`），把客户端升级到不低于 `minversion` 的版本。

**连上就断，日志写对端校验失败**
服务端 `officialcheck=1`，要求对端是官方端；换成官方地址，或把这项改成 `0`。

**每次进服都要确认**
`confirmalways=1` 时忽略持久登录表；改回 `0`，并保证 `persistdays` 大于 0。

## 依据

- 连接方式三项：`ZincXManagerClient/ClientConfig.cs:28`
- 客户端配置落在程序目录：`ZincXManagerClient/ClientConfig.cs:93`
- 连接成功提示：`ZincXManagerClient/Views/OobeWindow.axaml.cs:218`
- 启动 banner 与版本行：`ZincXManagerServer/Program.cs:1573-1580`
- 首启账号名校验：`ZincXManagerServer/Program.cs:2790-2805`
- 管理账号判定：`ZincXManagerShared/Network/Protocol.cs:448`
