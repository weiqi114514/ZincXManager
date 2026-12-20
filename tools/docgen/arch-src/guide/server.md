# 子服务端部署

<!-- 本页为手写源，生成器跳过（prep_arch_md.py 对 guide 组直接 continue），清空重建 arch-src 时务必保留。 -->

这一篇从拿到 ZIP 开始，把 ZXMS 配好、跑起来，并接上客户端与 MC 服。

## 目录里有什么

解压后新建的目录就是服务端根目录，运行期会多出这些：

| 路径 | 内容 |
| --- | --- |
| `ZincXManagerServer.exe` | 主程序 |
| `config.ini` | 配置，首次启动生成 |
| `Data\` | 账号、登录记录、消息、聊天库；`Data\Plugin\` 是插件数据根目录，启动自动创建；`Data\GeoLite2-Country.mmdb` 是离线国家库，随发布包提供，缺失或损坏时拒绝公网连接 |
| `NetConnect.dat`（进程当前工作目录） | 网络黑名单：手动条目与 ≥200 MiB 大包自动封禁条目，与账号封禁 `bans.json` 分开；不在 `Data\` 下，ZXMS 按当前工作目录解析绝对路径（`Program.cs:283`、`:2018`；`NetConnectStore.cs:37-40`） |
| `Plugin\` | 插件包根目录（zip 或目录），启动自动创建 |
| `Config\` | 插件配置，`Config\<插件id>.ini` |
| `logs\` | 日志，未指定时落在程序目录的 `logs` 子目录（`Logger.cs:84-92`）；插件日志在 `logs\plg\<插件id>\<插件id>-<时间>.log` |
| `Temp\` | 插件编译缓存 `Temp\.cache` 与契约程序集副本 `Temp\.tools`，首次编译时创建，整个删掉安全；`Temp\.tools` 不可写时向主日志记 Warning `[plugin] Temp/.tools 不可写，改用宿主目录：…`，契约程序集副本回落到宿主目录（`AppContext.BaseDirectory`）仍可用；两处都不可用报 `E130` |

多服共用一个 ZXMS 时，`data-separation=1` 按 MC 服分目录存（`Program.cs:315`）。

## 首次启动

1. 双击 `ZincXManagerServer.exe`。
2. 控制台打 banner 与版本行（`Program.cs:1717-1725`）。
3. 按提示输入账号名：2–32 个字符、不能带空格；回车用机器名（`Program.cs:2992-3000`），长度在 `:3010-3012` 校验。
4. 生成 `config.ini`，开始监听客户端端口。
5. 用 `net status` 看官方端连接与本服信息。

账号名就是本服在官方端的身份，之后用 `name` 改（`ZxmsCommands.cs`）。

## config.ini 逐项

分组与取值范围由程序定义（`Program.cs:286-324`），共 36 个键、10 个组；中文名与提示会随首次生成写入文件。改完需要重启的项在备注里写明。

控制台 `config` 模式可直接设置除只读 3 键（`ozname`、`servercode`、`configver`）外的全部 33 个键：36 键中 32 键走 `SetConfigItem` 的 `case`（`Program.cs:3546-4033`），`modules` 由命令单独处理（`Command\ConfigMode.cs:256-261`）。设置成功立即写盘，回执对 `oshash`、`chatsecret`、`netcontrolsecret`、`zxmmtoken` 打码（空值显示「空」）；六个补齐键（`zxmmapi`、`zxmmtoken`、`plugin.deadloop`、`chatport`、`chatsecret`、`netcontrolsecret`）写盘后重启 ZXMS 生效，不热更新。只读键与未注册的键不能在 config 模式设置：只读键回「只读项，不能改」；表里没有的键名回「没有这个配置项:{name}(只能改表里已有的,不能新增;…)」，`SetConfigItem` 的 `default` 回「没有这个配置项:{key}(不能新增)」（`Program.cs:4030-4031`）。

### [zxms] 本端

| 键 | 含义 | 范围 / 说明 |
| --- | --- | --- |
| `czport` | 客户端端口 | 1–65535，改完重启 |
| `ozip` | 官方端地址 | ZXMOS 的 IP 或域名 |
| `ozport` | 官方端端口 | 1–65535 |
| `osuser` | 官方账号名 | 最多 32 字符 |
| `squarename` | 广场名称 | 最多 24 字符，客户端广场卡片名 |
| `ozname` | 官方端名称 | 最多 32 字符，只读 |
| `servercode` | 服务端码 | 最多 64 字符，只读 |
| `configver` | 配置版本 | 最多 8 字符，只读 |
| `chatport` | 聊天端口 | 1–65535，默认 `czport` + 300（21000 → 21300），自动生成；config 模式可改，写盘后重启 ZXMS 生效 |

### [msg] 消息

| 键 | 含义 | 范围 |
| --- | --- | --- |
| `msgdays` | 消息保留天数 | 1–365，下发给客户端 |
| `srvmsgdays` | 存档保留天数 | 1–365 |
| `backgetcount` | 返回查询条数 | 1–1000，`msg backget` 上限 |

### [net] 连接

| 键 | 含义 | 范围 / 说明 |
| --- | --- | --- |
| `netconnectarea` | 连接地区 | `%string`，ISO 3166-1 Alpha-2 二字母代码，逗号分隔；新装默认 `CN`；默认值定义在 `AreaList.cs:7`，键定义在 `Program.cs:304` |

`netconnectarea` 管公网来源 IP 的接入地区。ZXMS 主端口 21000 与聊天口 21300 都按同一份名单判定，判定顺序是「黑名单 → 内网与回环放行 → 地区名单」：

- 新装默认 `CN`，只放行归属地为中国的公网 IP；内网与回环地址直接放行，黑名单优先于放行。
- 旧扁平配置或缺 `[net]` 组的配置升级时写入空占位 `netconnectarea=`，不继承旧值、不默认放行；空名单拒绝所有非内网连接（fail-closed，`NetPolicyBootstrap.cs:67-69`、`NetConnectionPolicy.cs:82-96`）。升级后按需手动填入地区码并重启，或填 `CN`。
- 地区码非法（不是 ISO 官方二字母码）、`[net]` 组内重复写 `netconnectarea`、离线国家库 `Data\GeoLite2-Country.mmdb` 缺失或损坏时，拒绝公网连接并写告警日志（`Program.cs:2005`、`:2015`、`NetPolicyBootstrap.cs:52-53`、`IpCountryDb.cs:33-37`）。
- 控制台 `config` 模式可热改：写入后校验地区码 → 写盘 → 回读 → 更新守卫名单 → 推送聊天宿主（`Program.cs:3548-3568`、`NetGuardService.cs:185-190`、`Program.cs:2019`、`ChatStartup.cs:91-96`）；写盘失败或回读不一致时不宣称生效。键不在 `[net]` 组时拒绝。
- 日志关键字：`[网络] 连接地区配置无效`、`[网络] 国家库不可用`、`[NetGuard] 拒绝聊天连接`、`[NetGuard] 国家库缺失或无法打开`。离线国家库取自 MaxMind GeoLite2，许可说明随包 `Data\NOTICE-GeoLite2.txt`。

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
| `chatsecret` | 聊天密钥 | 自动生成，不要乱改；config 模式可改：至少 16 个字符，不能与当前 `netcontrolsecret` 相同，写盘后重启 ZXMS 生效，回执打码 |
| `netcontrolsecret` | 控制口密钥 | 自动生成，改完重启；config 模式可改：至少 32 个字符（`NetControlAuth.MinimumSecretLength`），不能与当前 `chatsecret` 相同，写盘后重启 ZXMS 生效，回执打码 |

### [data] / [zxmm] / [fn.plugin]

| 键 | 含义 | 取值 |
| --- | --- | --- |
| `data-separation` | 多服数据分离 | 1 = 按 MC 服分目录 |
| `data-separation-list` | 分离数据键 | 如 `4,1`，改完重启 |
| `zxmmapi` | ZXMM 接口地址 | 默认 `127.0.0.1:21200`（只连回环）。config 模式可改：纯端口（如 `21200`）补成 `127.0.0.1:21200` 写盘；可填 `主机:端口`、裸主机名/IPv4、`[IPv6]`、`[IPv6]:端口`（省略端口按 21200）；拒绝 `http://…`、`:21200`、`127.0.0.1:abc`、`a:b`、端口越界、裸 IPv6（`::1:21200`）、`[::1]x`。写盘后重启 ZXMS 生效 |
| `zxmmtoken` | ZXMM 令牌（对端 `api.token`） | 模组填了才校验，须一致；只填本键不校验，只填模组侧连不上。可留空（空值写盘，启动时不发 `hello`）；非空不能含空白或 `|`；config 模式可改，回执打码，写盘后重启 ZXMS 生效 |
| `zxmm.reconnect` | 重连间隔 | 0–25565 分钟，0 = 不自动重连 |
| `plugin.deadloop` | 死循环检测范围 | `whole` 全文扫，`enter` 只扫 Enter；不区分大小写，config 模式写盘转小写，其它值拒绝；读取时空值取 `whole` 且不告警；非空非法值记 `Warn` 并取 `whole`（`Program.cs:263-266`）；写盘后重启 ZXMS 生效 |

## 端口

| 端口 | 用途 |
| --- | --- |
| `21000` | 客户端接入（`czport`） |
| `25565` | MC 服务端本体 |
| `21200` | ZXMS 与 ZXMM 专用通道，只绑 127.0.0.1 |
| `chatport` | 聊天服务，取值与默认见上面的 [zxms] 表；受聊天连接门卫保护（黑名单 → 内网放行 → 离线国家库地区名单） |
| `chatport+1` | 聊天宿主回环控制口，仅绑 `127.0.0.1`；ZXMS 经它推网络策略（`/_net/health`、`/_net/policy`）；默认值 = `chatport` + 1，`chatport` 为 65535 时取 65534（`ChatHostRunner.cs:88`）；仅本机，不对外放行 |

对外只需放行 `21000` 与 MC 端口；客户端跨机聊天还要放行 `chatport`；`21200` 与 `chatport+1` 留在本机，不对外放行。自定义 `chatport` 时，`chatport` 与 `chatport+1` 两个端口都需可用：控制口被占用时聊天宿主探活失败，ZXMS 日志报「聊天宿主控制端口未就绪」。`21000` 与 `chatport` 的接入都先过网络接入守卫，见上面 `[net]` 一节。

## 接上客户端

1. 客户端填本机 IP 与 `czport`。
2. 服务端 `net clients` 看到连接。
3. 客户端注册后，服务端 `user list` 能看到账号。
4. 客户端「管理 → 服务器管理」选 MC 服。

## 控制台命令

命令都是裸名，不带前缀（`ZxmsCommands.cs`）：

| 组 | 命令 |
| --- | --- |
| 网络 | `net status`、`net clients`、`net reconnect`、`net close`、`net blacklist list`、`net blacklist add <ip>`、`net blacklist remove <ip>` |
| 账号 | `user list`、`user reg`、`user del`、`user rep`、`user rel` |
| 白名单 | `wl`、`wl add`、`wl rm`、`wl on`、`wl off` |
| 绑定 | `bind`、`bind list`、`unbind` |
| 本端 | `info`、`name`、`osuser`、`srv show` |
| 消息 | `msg notice`、`msg push`、`msg backget`、`msgdays`、`srvmsgdays` |
| 配置 | `config`、`#help`、`#grouplist`、`#list` |
| 模块 | `module`、`module list`、`module on`、`module full`、`module half`、`module off` |
| 封禁 | `ban add`、`ban user`、`ban del`、`ban purge`、`ban list` |
| ZXMM | `zxmm connect`、`zxmm status`、`zxmm config` |

`net blacklist list` 列出手动条目与自动封禁条目（每行一个 IP）；`net blacklist add <ip>` 写入当前工作目录的 `NetConnect.dat` 并立即断开同 IP 的旧连接（ZXMS 主端口与聊天宿主都踢；IP 已在名单也重新踢）；`net blacklist remove <ip>` 只解封，不断开已有连接。单包声明长度 ≥200 MiB 的连接会被断开并自动写入同一名单；大于 10 MiB 且小于 200 MiB 只断开不封禁（`NetGuardLimits.cs:18-29`、`ZxmsCommands.cs:136-142`）。

`config` 进全局配置模式，`config <插件ID>` 进该插件配置；`#list` 打印配置项，`#list <分组>` 只看一组；`#help` 列出配置模式的四条专属指令（`#grouplist`、`#help`、`#list`、`#list <分组名>`），排版同正常 help；`#grouplist` 按组列出配置项数量，形如 `msg 3个配置项`，数量含只读与敏感项，模块禁用或半加载的组整组隐藏，无可见组回「没有配置项」。`#help`、`#grouplist` 在正常命令模式也能用，带参数只回用法；插件配置模式不支持，`#` 行按插件配置键处理。全局配置模式可设置的键见上文「config.ini 逐项」一节（除只读 3 键外的 33 键）：`ozname`、`servercode`、`configver` 回「只读项，不能改」，表里没有的键名回「没有这个配置项:{name}(只能改表里已有的,不能新增;…)」。设置成功回执显示实际值；`zxmmtoken`、`chatsecret`、`netcontrolsecret` 打码 `******`，空值显示「已设置为 空」；`[ConfigSet] >` 的明文输入回显是既有行为。

## 接 ZXMM

1. MC 服装好 ZXMM，模组监听 `21200`，只绑回环。
2. 服务端 `zxmmapi` 填 `127.0.0.1:21200`。
3. 令牌校验只在模组侧：模组 `api.token` 填了，ZXMS 的 `zxmmtoken` 必须与之一致，否则连接被拒（`ZxmmApi.java:196-205`；`ZxmmApi.cs:202-204`）。只填 ZXMS 侧 → 模组不校验，本机任意程序都能连进来下发踢人；只填模组侧 → ZXMS 不发 `hello`，连不上。
4. `zxmm connect` 手动连，`zxmm status` 看状态。
5. 断线按 `zxmm.reconnect` 自动重连；设 0 就不自动重连。

ZXMM 共 12 个方法、上报 3 类事件（进服 `joined`、登录 `joining`、控制台 `console`）；ZXMS 实际只调 5 个：`kick`、`console`、`config`、`console.tap`、`ping`，其中 `inv`、`give`、`take`、`list`、`info`、`online`、`say` 无调用方。判断都在 ZXMS。踢不到人时模组必须回错误，不会假成功。

## 强制更新

1. `forceupdate=1` 打开。
2. `minversion` 填最低可登录版本；留空则跟本端版本一致。
3. 客户端低于门槛时登录被拒，提示升级。

发版前先把 `minversion` 改成新版本，再让客户端更新。

## 备份与升级

**备份**：停服后整份复制 `Data\`、`config.ini`、`Plugin\`、`Config\`、`logs\`、`countdataseparationkey.ini`（键号对照表，`DataSeparation.cs:24`），以及进程当前工作目录的 `NetConnect.dat`（网络黑名单，不在 `Data\` 下，漏备会丢失手动与自动封禁条目）。`Data\` 里有账号、绑定、消息、聊天库与 `Data\Plugin\` 插件数据，缺了要重新注册。`Temp\` 可删可不备，插件下次启动会重新编译。

**升级**：停服 → 解压新包 → 把旧 `Data\`、`config.ini`、`Plugin\`、`Config\`、`countdataseparationkey.ini` 以及进程当前工作目录的 `NetConnect.dat` 覆盖回新目录 → 启动。`configver` 不同会自动补缺键，已有值不改。`countdataseparationkey.ini` 是键号对照表，缺失时会按默认七键重建；旧数据在分离子目录（`Data\SS-*`）里时，升级前要把它和 `Data\` 一起备份。`Temp\` 不要从旧目录带过来。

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

- 配置键与范围：`ZincXManagerServer/Program.cs:286-324`（`netconnectarea` 在 `:304`）；六个补齐键的校验与写盘在 `:3920-4028`，`zxmmapi` 归一化在 `:930-1006`
- 启动 banner 与版本：`ZincXManagerServer/Program.cs:1717-1725`
- 首启账号名规则：`ZincXManagerServer/Program.cs:2992-3012`（回车取机器名 `:2992-3000`、长度校验 `:3010-3012`）
- 日志目录：`ZincXManagerShared/Logging/Logger.cs:84-92`
- 插件落盘目录与启动创建：`ZincXManagerServer/Plugins/PluginRegistry.cs:26`、`:154`、`:165`；`ZincXManagerServer/Plugins/PluginDataStore.cs:17-26`、`:171`、`:181-185`；`ZincXManagerServer/Plugins/PluginCompiler.cs:878-900`（`Temp/.tools` 不可写回落宿主目录，两处都不可用报 `E130`）；`ZincXManagerServer/Plugins/API/PluginLog.cs:20`；`ZincXManagerServer/Program.cs` 的 `OpenLog()` 之后紧接 `PluginDataStore.EnsureRoots()`
- 命令注册：`ZincXManagerServer/Command/ZxmsCommands.cs:100-1093`
- 网络接入守卫：`ZincXManagerShared/Security/NetGuard/`（`NetGuardLimits.cs:18-29`、`NetConnectionPolicy.cs:82-96`、`NetPolicyBootstrap.cs:19-71`、`NetConnectStore.cs:38`、`IpCountryDb.cs:19`）；主程序接线 `ZincXManagerServer/Program.cs:1998-2023`、`:2391`、`:2442`、`:2522-2523`、`:2677`；聊天宿主门卫与控制面 `ZincXManagerChat/NetChatConnectionGate.cs:27-59`、`NetChatPolicyEndpoints.cs:20-51`、`Program.cs:51-56`、`:118-124`；`Data\GeoLite2-Country.mmdb` 由 `ZincXManagerShared/ZincXManagerShared.csproj:39-41` 复制到输出 `Data\`
- 公告注册：`ZincXManagerServer/Command/ZxmsCommands.cs:241-243`（处理函数 `CmdNotice`）
