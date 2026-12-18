# 子服务端部署

<!-- 本页为手写源，生成器跳过（prep_arch_md.py 对 guide 组直接 continue），清空重建 arch-src 时务必保留。 -->

这一篇从拿到 ZIP 开始，把 ZXMS 配好、跑起来，并接上客户端与 MC 服。

## 目录里有什么

解压后新建的目录就是服务端根目录，运行期会多出这些：

| 路径 | 内容 |
| --- | --- |
| `ZincXManagerServer.exe` | 主程序 |
| `config.ini` | 配置，首次启动生成 |
| `Data\` | 账号、登录记录、消息、聊天库；`Data\Plugin\` 是插件数据根目录，启动自动创建 |
| `Plugin\` | 插件包根目录（zip 或目录），启动自动创建 |
| `Config\` | 插件配置，`Config\<插件id>.ini` |
| `logs\` | 日志，未指定时落在程序目录的 `logs` 子目录（`Logger.cs:84-92`）；插件日志在 `logs\plg\<插件id>\<插件id>-<时间>.log` |
| `Temp\` | 插件编译缓存 `Temp\.cache` 与契约程序集副本 `Temp\.tools`，首次编译时创建，整个删掉安全；`Temp\.tools` 不可写时向主日志记 Warning `[plugin] Temp/.tools 不可写，改用宿主目录：…`，契约程序集副本回落到宿主目录（`AppContext.BaseDirectory`）仍可用；两处都不可用报 `E130` |

多服共用一个 ZXMS 时，`data-separation=1` 按 MC 服分目录存（`Program.cs:307`）。

## 首次启动

1. 双击 `ZincXManagerServer.exe`。
2. 控制台打 banner 与版本行（`Program.cs:1573-1580`）。
3. 按提示输入账号名：2–32 个字符、不能带空格；回车用机器名（`Program.cs:2790-2793`），长度在 `:2802-2805` 校验。
4. 生成 `config.ini`，开始监听客户端端口。
5. 用 `net status` 看官方端连接与本服信息。

账号名就是本服在官方端的身份，之后用 `name` 改（`ZxmsCommands.cs`）。

## config.ini 逐项

分组与取值范围由程序定义（`Program.cs:279-315`），中文名与提示会随首次生成写入文件。改完需要重启的项在备注里写明。

### [zxms] 本端

| 键 | 含义 | 范围 / 说明 |
| --- | --- | --- |
| `czport` | 客户端端口 | 1–65535，改完重启 |
| `ozip` | 官方端地址 | ZXMOS 的 IP 或域名 |
| `ozport` | 官方端端口 | 1–65535 |
| `osuser` | 官方账号名 | 最多 32 字符 |
| `squarename` | 广场名称 | 最多 24 字符，客户端广场卡片名 |
| `osname` | 官方端名称 | 最多 32 字符，只读 |
| `servercode` | 服务端码 | 最多 64 字符，只读 |
| `configver` | 配置版本 | 最多 8 字符，只读 |
| `chatport` | 聊天端口 | 1–65535，默认 `czport` + 300（21000 → 21300），自动生成 |

### [msg] 消息

| 键 | 含义 | 范围 |
| --- | --- | --- |
| `msgdays` | 消息保留天数 | 1–365，下发给客户端 |
| `srvmsgdays` | 存档保留天数 | 1–365 |
| `backgetcount` | 返回查询条数 | 1–1000，`msg backget` 上限 |

### [guard] 校验

| 键 | 含义 | 取值 |
| --- | --- | --- |
| `packetrate` | 包速率上限 | 0–10000，0 = 不限 |
| `loginrate` | 登录失败上限 | 0–10000，0 = 不限 |
| `officialcheck` | 对端校验 | 1 = 非官方断开 |
| `forceupdate` | 强制更新 | 1 = 旧版拒绝登录 |
| `minversion` | 最低版本 | 留空 = 跟本端一致 |

### [machine] / [bind] / [account]

| 键 | 含义 | 取值 |
| --- | --- | --- |
| `machine.require` | 机器码必填 | 1 = 取不到就拒绝 |
| `bindmax` | 绑定上限 | 0–1000，0 = 不限 |
| `persistdays` | 免确认天数 | 0–3650，0 = 不限期 |
| `confirmalways` | 每次都要确认 | 1 = 不看持久登录表 |
| `account.maxper` | 每机账号上限 | 0–65535，0 = 不限；改完重启 |
| `oshash` | 官方账号密文 | 下次连接生效 |
| `chatsecret` | 聊天密钥 | 自动生成，不要乱改 |

### [data] / [zxmm] / [fn.plugin]

| 键 | 含义 | 取值 |
| --- | --- | --- |
| `data-separation` | 多服数据分离 | 1 = 按 MC 服分目录 |
| `data-separation-list` | 分离数据键 | 如 `4,1`，改完重启 |
| `zxmmapi` | ZXMM 接口地址 | 默认只连回环 |
| `zxmmtoken` | ZXMM 令牌（对端 `api.token`） | 模组填了才校验，须一致；只填本键不校验，只填模组侧连不上 |
| `zxmm.reconnect` | 重连间隔 | 0–25565 分钟，0 = 不自动重连 |
| `plugin.deadloop` | 死循环检测范围 | `whole` 全文扫，`enter` 只扫 Enter |

## 端口

| 端口 | 用途 |
| --- | --- |
| `21000` | 客户端接入（`czport`） |
| `25565` | MC 服务端本体 |
| `21200` | ZXMS 与 ZXMM 专用通道，只绑 127.0.0.1 |
| `chatport` | 聊天服务，取值与默认见上面的 [zxms] 表 |

对外只需放行 `21000` 与 MC 端口；客户端跨机聊天还要放行 `chatport`；`21200` 留在本机。

## 接上客户端

1. 客户端填本机 IP 与 `czport`。
2. 服务端 `net clients` 看到连接。
3. 客户端注册后，服务端 `user list` 能看到账号。
4. 客户端「管理 → 服务器管理」选 MC 服。

## 控制台命令

命令都是裸名，不带前缀（`ZxmsCommands.cs`）：

| 组 | 命令 |
| --- | --- |
| 网络 | `net status`、`net clients`、`net reconnect`、`net close` |
| 账号 | `user list`、`user reg`、`user del`、`user rep`、`user rel` |
| 白名单 | `wl`、`wl add`、`wl rm`、`wl on`、`wl off` |
| 绑定 | `bind`、`bind list`、`unbind` |
| 本端 | `info`、`name`、`osuser`、`srv show` |
| 消息 | `msg notice`、`msg push`、`msg backget`、`msgdays`、`srvmsgdays` |
| 配置 | `config`、`#help`、`#grouplist`、`#list` |
| 模块 | `module`、`module list`、`module on`、`module full`、`module half`、`module off` |
| 封禁 | `ban add`、`ban user`、`ban del`、`ban purge`、`ban list` |
| ZXMM | `zxmm connect`、`zxmm status`、`zxmm config` |

`config` 进全局配置模式，`config <插件ID>` 进该插件配置；`#list` 打印配置项，`#list <分组>` 只看一组；`#help` 列出配置模式的四条专属指令（`#grouplist`、`#help`、`#list`、`#list <分组名>`），排版同正常 help；`#grouplist` 按组列出配置项数量，形如 `msg 3个配置项`，数量含只读与敏感项，模块禁用或半加载的组整组隐藏，无可见组回「没有配置项」。`#help`、`#grouplist` 在正常命令模式也能用，带参数只回用法；插件配置模式不支持，`#` 行按插件配置键处理。

## 接 ZXMM

1. MC 服装好 ZXMM，模组监听 `21200`，只绑回环。
2. 服务端 `zxmmapi` 填 `127.0.0.1:21200`。
3. 令牌校验只在模组侧：模组 `api.token` 填了，ZXMS 的 `zxmmtoken` 必须与之一致，否则连接被拒（`ZxmmApi.java:176`、`:185-188`；`ZxmmApi.cs:198`）。只填 ZXMS 侧 → 模组不校验，本机任意程序都能连进来下发踢人；只填模组侧 → ZXMS 不发 `hello`，连不上。
4. `zxmm connect` 手动连，`zxmm status` 看状态。
5. 断线按 `zxmm.reconnect` 自动重连；设 0 就不自动重连。

ZXMM 共 12 个方法、上报 3 类事件（进服 `joined`、登录 `joining`、控制台 `console`）；ZXMS 实际只调 5 个：`kick`、`console`、`config`、`console.tap`、`ping`，其中 `inv`、`give`、`take`、`list`、`info`、`online`、`say` 无调用方。判断都在 ZXMS。踢不到人时模组必须回错误，不会假成功。

## 强制更新

1. `forceupdate=1` 打开。
2. `minversion` 填最低可登录版本；留空则跟本端版本一致。
3. 客户端低于门槛时登录被拒，提示升级。

发版前先把 `minversion` 改成新版本，再让客户端更新。

## 备份与升级

**备份**：停服后整份复制 `Data\`、`config.ini`、`Plugin\`、`Config\`、`logs\`、`countdataseparationkey.ini`（键号对照表，`DataSeparation.cs:24`）。`Data\` 里有账号、绑定、消息、聊天库与 `Data\Plugin\` 插件数据，缺了要重新注册。`Temp\` 可删可不备，插件下次启动会重新编译。

**升级**：停服 → 解压新包 → 把旧 `Data\`、`config.ini`、`Plugin\`、`Config\`、`countdataseparationkey.ini` 覆盖回新目录 → 启动。`configver` 不同会自动补缺键，已有值不改。`countdataseparationkey.ini` 是键号对照表，缺失时会按默认七键重建；旧数据在分离子目录（`Data\SS-*`）里时，升级前要把它和 `Data\` 一起备份。`Temp\` 不要从旧目录带过来。

## 常见问题

**启动就退出**
看控制台最后一行。端口被占用时换 `czport`；配置写坏时删掉对应键重启，会按缺省值补齐。

**官方端一直连不上**
查 `ozip` / `ozport` 与 `osuser`；`net status` 会打出目标与错误。

**客户端能连但登录失败**
`forceupdate` 与本端版本、或 `loginrate` 被触发；日志里有拒绝原因。

**玩家每次进服都要确认**
`confirmalways=1`，或 `persistdays=0`；按需要改。

**多服数据混在一起**
打开 `data-separation=1`，用 `data-separation-list` 指定要分离的键，改完重启。

## 依据

- 配置键与范围：`ZincXManagerServer/Program.cs:279-315`
- 启动 banner 与版本：`ZincXManagerServer/Program.cs:1573-1580`
- 首启账号名规则：`ZincXManagerServer/Program.cs:2790-2805`（回车取机器名 `:2790-2793`、长度校验 `:2802-2805`）
- 日志目录：`ZincXManagerShared/Logging/Logger.cs:84-92`
- 插件落盘目录与启动创建：`ZincXManagerServer/Plugins/PluginRegistry.cs:26`、`:154`、`:165`；`ZincXManagerServer/Plugins/PluginDataStore.cs:17-26`、`:171`、`:181-185`；`ZincXManagerServer/Plugins/PluginCompiler.cs:878-900`（`Temp/.tools` 不可写回落宿主目录，两处都不可用报 `E130`）；`ZincXManagerServer/Plugins/API/PluginLog.cs:20`；`ZincXManagerServer/Program.cs` 的 `OpenLog()` 之后紧接 `PluginDataStore.EnsureRoots()`
- 命令注册：`ZincXManagerServer/Command/ZxmsCommands.cs:96-1057`
- 公告注册：`ZincXManagerServer/Command/ZxmsCommands.cs:229`
