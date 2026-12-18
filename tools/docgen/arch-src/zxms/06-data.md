# 第 6 章 数据与配置

这一章说清四件事：服务端落哪些文件、`ZFile` 怎么写盘、配置文件长什么样、改完什么时候生效。

## 6.1 文件清单 {#s-6-1}

路径都是相对进程工作目录。

| 路径 | 内容 | 谁在用 |
|---|---|---|
| `config.ini` | 本服配置，34 个键（见本章 6.4） | `Program.cs:1681`、`:1840`、打开在 `:1700` |
| `countdataseparationkey.ini` | 键号→数据名对照表 | `Zxms\DataSeparation.cs:24` |
| `Data\separation-state.ini` | 多服分离的迁移状态 | `Zxms\SeparationMigration.cs:19` |
| `Data\SS-<服ID>\` | 分离后的每服数据目录 | `Zxms\SeparationMigration.cs:430` |
| `Data\ZXMMC.dat` | ZXMM 连接表，9 段表头 | `Zxms\ZxmmRegistry.cs:58` |
| `Data\chat\` | 聊天宿主数据目录 | `Chat\ChatStartup.cs:63` |
| `Plugin\` | 插件包（zip 或目录），`.dis` 为关闭态；启动自动创建 | `Plugins\PluginRegistry.cs:26`、`:154`、`:165` |
| `Data\Plugin\<id>\` | 插件数据目录，按传入的插件 id 定位（API 不校验调用方身份，不提供跨插件隔离）；`Data\Plugin` 启动自动创建，`<id>` 子目录首次调用 `CreateDat` 或 `CreateFolder` 时创建 | `Plugins\PluginDataStore.cs:17-26`、`:171`、`Plugins\API\PluginData.cs:236-249` |
| `Config\<id>.ini` | 插件配置 | `Plugins\PluginDataStore.cs:21-22` |
| `Temp\.cache` | 插件编译产物 | `Plugins\PluginCompiler.cs:171`、`:878-879` |
| `Temp\.tools` | 契约程序集副本；不可写时回落到宿主目录（`AppContext.BaseDirectory`）并在主日志记 Warning `[plugin] Temp/.tools 不可写，改用宿主目录：…`，两处都不可用报 `E130` | `Plugins\PluginCompiler.cs:888`、`:895-906` |
| `logs\plg\<id>\` | 插件日志，文件名 `<id>-<yyyy-MM-dd_HH-mm-ss>.log` | `Plugins\API\PluginLog.cs:20` |
| `logs\MLog\` | 服务端日志，文件名 `ZXMS<yyyy-MM-dd_HH-mm-ss>.log` | `Program.cs:404` |
| `logs\CClient\` | 客户端接入日志 | `Program.cs:405` |
| `logs\Cmd\` | 控制台命令日志 | `Program.cs:406` |

业务数据文件：

| 文件 | 内容 | 坐标 |
|---|---|---|
| `Friends.dat` | 好友表 | `Friends\FriendStore.cs:25` |
| `Requests.dat` | 好友申请 | `FriendStore.cs:28` |
| `Cursors.dat` | 消息游标 | `FriendStore.cs:228` |
| `PendingRemarks.dat` | 待确认备注 | `FriendStore.cs:305` |
| `UserList.dat` | 玩家名单 | `Friends\FriendShared.cs:339` |
| `<账户目录>\Ch\<对方>.dat` | 私聊记录 | `Chat\ChatLog.cs:42` |

旧版连接表在 `Data\Servers.txt`，启动时迁移到 `Data\ZXMMC.dat`：`Zxmm\ZxmmRegistry.cs:61`。

## 6.2 ZFile 读写语义 {#s-6-2}

`ZFile` 在 `ZincXManagerShared\FileIO\ZFile.cs`。写入入口有五个，区别只在行尾元数据怎么处理。

| 入口 | 行尾元数据 | 键不存在时 | 行 |
|---|---|---|---|
| `WriteFileMap(key, value)` | 保留原有 | 追加 | `:485` |
| `SetFileMap(key, value, addIfMissing)` | 保留原有 | 看参数，默认不追加 | `:497` |
| `ZXMWriteFileMap(…, policy)` | 按 `policy`，默认 `Fill` | 追加 | `:511` |
| `ZXMWriteFileMap(…, policy, group)` | 按 `policy` | 追加并归到 `group` | `:525` |
| `WriteFileMapRaw(key, value)` | 整行重写 | 追加 | `:528` |

三种策略在 `ZxmConfigSyntax.cs:127-137`：

- `Keep`：文件里有元数据就原样保留，参数只在没有元数据时使用。
- `Fill`：文件里有就留，缺哪段补哪段。
- `Replace`：完全按参数覆盖，用于迁移与修复。

四条硬规则：

1. 键已存在，只换「=」之后、元数据起点之前的文本：`ZFile.cs:586-590`、元数据按 policy 处理在 `:621-627`、写回该行在 `:629-632`。
2. 同一个键写了两行，整次写入作废：

   ```
   [zFile]writeFileMap:同一个键 {key} 写了不止一次(第 {a} 行与第 {b} 行),没有写入
   ```

   见 `:577-583`。

3. 值里不能有「空格 + `&`」与「空格 + `%`」，值也不能以 `&` 或 `%` 开头：

   ```
   [zFile]writeFileMap:值里不能有「空格 + &」或「空格 + %」,{key} 没有写入
   ```

   见 `:558-562`，判据在 `ZxmConfigSyntax.cs:415-418`。

4. 行尾写了 `&` 却没写中文名，该行拒写：`:593-598`。范围写错则照写值、保留原范围，并留一条告警：`:601-605`。

新键往哪写，看文件自己有没有分组：`InsertNewKeyLine`，`:714-767`（调用在 `:639`）。

| 情况 | 落点 |
|---|---|
| 没给分组，或分组名非法 | 追加到文件末尾（`:730-734`，归一化在 `:726-727`） |
| 文件里一个 `[组名]` 都没有 | 追加到文件末尾（`:736-741`） |
| 有分组但目标组头不存在 | 空一行，新建 `[组名]`，再写该键（`:752-758`） |
| 目标组头存在 | 插在该组最后一个非注释行之后（`:760-766`） |

已写错组的旧行不会自动搬回：`:713` 注释原话「已写错组的旧行有意不搬回，搬动要重排用户文件」。

整份写盘带文件锁，读改写一次完成：`:540-542`（锁）、`:633`、`:640`（回写），整份落盘在 `WriteAllCore` `:1293-1308`。

## 6.3 配置怎么写 {#s-6-3}

文件里只有一种分组写法：`[组名]`。屏幕上的 `---组名---` 是渲染出来的，不落盘：`ZxmConfigSyntax.cs:120-124`。

一行一项，格式固定：

```
键=值 &中文名 %范围 说明
```

拼装函数在 `ZxmConfigSyntax.cs:426-449`。四段含义：

| 段 | 起始标记 | 说明 |
|---|---|---|
| 值 | `=` 之后 | 原样存，宿主不解析 |
| 中文名 | 空白后的 `&` | 控制台表格的显示名 |
| 范围 | 中文名后的 `%` | 取值约束，见下表 |
| 说明 | 范围之后 | 一句提示，给人看 |

- 中文名标记用 `&`，不用 `#`。`#` 与 `;` 只用于整行注释：`Program.cs:1635`。
- 元数据起点只认「行首或空白之后的 `&`」：`ZxmConfigSyntax.cs:174-183`。
- 只写 `%范围` 不写中文名也认：`:206-219`。

### 范围五种写法

| 写法 | 含义 | 示例 |
|---|---|---|
| `%0~1` | 整数区间 | `officialcheck=1 &对端校验 %0~1 1 = 非官方断开` |
| `%-10~10` | 整数区间，可带负号 | 负号写在数值前 |
| `%a~b/f` | 浮点区间 | `%0.5~2.5/f` |
| `%string` | 不限长文本 | `%string` |
| `%string/30c` | 文本最多 30 字符 | `%string/32c` |
| `%hex` | 十六进制串 | `%hex` |

区间分隔符只用 `~`，`-` 只当负号：`ZxmConfigSyntax.cs:154`。旧文档里的 `%1-65535` 不匹配任何范围，见 `:294` 的注释原话。

### 校验与显示

- 校验文案由 `ValidateRange` 生成：`:336-379`。整数写 `{名称}要 {min}-{max} 的整数`（`:371`），文本写 `{名称}最多 N 个字符`（`:354`）。
- 类型列由 `RenderType` 生成：`:384-411`。`0~1` 显示成「开关」（`:408`），整数显示 `min~max`（`:410`），文本显示「文本 N 字内」（`:399`），范围看不懂则显示原文加 ` ⚠`（`:389`）。

### config 模式与配置指令

- 启动时扫一次配置文件生成配置项列表，进 config 模式不再扫：`Command\ZxmsCommands.cs:283`。
- `#list` 打印全部配置项，`#list <分组名>` 只打印一组：`Command\ZxmsCommands.cs:284-290`。
- 表格渲染在 `Command\ConfigMode.cs:325-372`：

| 元素 | 形态 | 行 |
|---|---|---|
| 组头 | `---<组名>---` | `:353` |
| 表头 | 中文名 16 列 / 键名 17 列 / 当前值 34 列 / 类型 18 列 / 说明 | `:354` |
| 组尾 | `---<组名>-END---` | `:363` |
| 敏感键 | 当前值显示 `******`；键表在 `:78-83` | `:359` |

- 分组顺序：空组名归 `zxms`，组按 config.ini 段首次出现的行号排，`zxms` 固定最后：`Command\ConfigMode.cs:313-317`。
- `#help` 列出配置模式四条专属指令，排版同正常 help：`Command\ZxmsCommands.cs:292-301`、`Command\ConfigMode.cs:23-41`、`:289-301`。四条依次为 `#grouplist`、`#help`、`#list`、`#list <分组名>`；首行「可用命令:」，两空格缩进，命令列补到 20 列，空行后是「输入 exitc 退出配置模式」。
- `#grouplist` 逐行列出 `<组名> <数量>个配置项`：`Command\ZxmsCommands.cs:303-312`、`Command\ConfigMode.cs:303-311`。数量含只读项与敏感项；模块禁用或半加载的组整组隐藏（`:319-321`）；无可见组回「没有配置项」。
- `#help`、`#grouplist` 注册在全局命令表，正常命令模式也能用。带参数只回用法：`#help extra` 回 `[Warn] 用法:#help（不带参数）`，`#grouplist extra` 回 `[Warn] 用法:#grouplist（不带参数）`，不打正文（`Command\ZxmsCommands.cs:294-298`、`:305-309`）。插件配置模式（`config <插件ID>`）不支持四条 `#` 指令，按插件配置键处理（`:431-462`）。
- 模块没开启的组不显示：`Command\ConfigMode.cs:342-345`。
- 分组名写错：`没有这个分组:xxx（#list 看全部）`，见 `:329-335`。
- 指定组被模块关掉：`分组 xxx 的模块没开启,现在不显示:#list 看全部`，见 `:366-369`。

插件配置沿用同一套配置项规则，分组由插件开发者自定；上述四条 `#` 指令只在正常命令模式与全局配置模式可用，插件配置模式不支持。插件配置的落盘位置见 [第 5 章 5.7](./05-plugins.md#s-5-7)。

## 6.4 配置键全表 {#s-6-4}

34 个键，9 个组。定义在 `Program.cs:279-314`（数组声明在 `:279`，34 条在 `:281-314`），记录结构是 `ConfigSpec(Key, Group, Cn, Range, Note, DefaultValue)`（`:277`）。

| 组 | 键数 | 管什么 |
|---|---|---|
| `zxms` | 13 | 本端身份、端口、模块开关 |
| `msg` | 3 | 消息与存档保留 |
| `guard` | 5 | 速率、对端校验、强制更新 |
| `machine` | 1 | 机器码必填 |
| `bind` | 3 | 绑定上限、免确认 |
| `account` | 3 | 每机账号上限、官方账号密文、聊天密钥 |
| `data` | 2 | 多服数据分离 |
| `zxmm` | 3 | 模组通道 |
| `fn.plugin` | 1 | 插件死循环检测 |

### zxms 组（13）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `name` | 服务端名称 | `%string/32c` | 玩家看到的名称 |
| `linkname` | 名称联动 | `%0~1` | 1 = 名称与官方账号名一致（默认 1） |
| `connectOS` | 连接官方端 | `%0~1` | 启动时连 ZXMOS |
| `czport` | 客户端端口 | `%1~65535` | 重启生效 |
| `ozip` | 官方端地址 | `%string` | ZXMOS 的 IP 或域名 |
| `ozport` | 官方端端口 | `%1~65535` | 与 `ozip` 成对 |
| `osuser` | 官方账号名 | `%string/32c` | 本端在 ZXMOS 的账号 |
| `squarename` | 广场名称 | `%string/24c` | 客户端广场卡片名 |
| `modules` | 模块开关 | `%string` | 禁用名单；改完重启 |
| `ozname` | 官方端名称 | `%string/32c` | 只读 |
| `servercode` | 服务端码 | `%string/64c` | 只读 |
| `configver` | 配置版本 | `%string/8c` | 只读 |
| `chatport` | 聊天端口 | `%1~65535` | 自动生成 |

### msg 组（3）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `msgdays` | 消息保留天数 | `%1~365` | 下发给客户端（默认 7） |
| `srvmsgdays` | 存档保留天数 | `%1~365` | 本服存档留多久 |
| `backgetcount` | 返回查询条数 | `%1~1000` | `msg backget` 上限 |

### guard 组（5）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `packetrate` | 包速率上限 | `%0~10000` | 0 = 不限 |
| `loginrate` | 登录失败上限 | `%0~10000` | 0 = 不限 |
| `officialcheck` | 对端校验 | `%0~1` | 1 = 非官方断开（默认 1） |
| `forceupdate` | 强制更新 | `%0~1` | 1 = 旧版拒绝登录 |
| `minversion` | 最低版本 | `%string` | 留空 = 跟本端一致 |

### machine 组（1）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `machine.require` | 机器码必填 | `%0~1` | 1 = 取不到就拒绝 |

### bind 组（3）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `bindmax` | 绑定上限 | `%0~1000` | 0 = 不限 |
| `persistdays` | 免确认天数 | `%0~3650` | 0 = 不限期 |
| `confirmalways` | 每次都要确认 | `%0~1` | 1 = 不看持久登录表 |

### account 组（3）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `account.maxper` | 每机账号上限 | `%0~65535` | 0 = 不限；改完重启 |
| `oshash` | 官方账号密文 | `%hex` | 下次连接生效 |
| `chatsecret` | 聊天密钥 | `%string` | 自动生成，不要乱改 |

### data 组（2）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `data-separation` | 多服数据分离 | `%0~1` | 1 = 按 MC 服分目录 |
| `data-separation-list` | 分离数据键 | `%string` | 如 `4,1`；改完重启 |

### zxmm 组（3）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `zxmmapi` | ZXMM 接口地址 | `%string` | 默认 `127.0.0.1:21200` |
| `zxmmtoken` | ZXMM 令牌 | `%string` | 与模组侧一致 |
| `zxmm.reconnect` | 重连间隔（分钟） | `%0~25565` | 0 = 不自动重连 |

### fn.plugin 组（1）

| 键 | 中文名 | 范围 | 说明 |
|---|---|---|---|
| `plugin.deadloop` | 死循环检测范围 | `%string/16c` | `whole` = 全文扫；`enter` = 只扫 `Enter` 方法体 |

`plugin.deadloop` 的取值解析在 `Program.cs:241-274`。写错时按 `whole` 使用，并告警 `[配置] plugin.deadloop 值无效，按 whole 使用`。

配置里有重复键时拒绝启动：

```
[CONFIG]配置里有重复的键 {key}(第 {a} 行与第 {b} 行),拒绝加载:删掉其中一行再启动
```

见 `Program.cs:1611-1627`，随后退出进程。

## 6.5 多服分离 {#s-6-5}

一个 ZXMS 带多个 MC 服时，可把部分数据按服分目录，避免同名玩家数据互相覆盖。

- 总开关 `data-separation`，键号列表 `data-separation-list`：`Zxms\DataSeparation.cs:18`、`:21`。
- 键号对照表写在 `countdataseparationkey.ini`，与 `config.ini` 同级：`:24`、`:159`。
- 默认分离 7 项：1 金币、2 银行、3 商店、4 绑定、5 仓库、6 QQ 绑定、7 组织：`:30-39`。
- 目录前缀固定 `SS-`：`:27`。实际路径形如 `Data\SS-<服ID>\<文件名>`：`SeparationMigration.cs:430`。
- 启动日志一次性说明结果：`[数据分离] 加载完成 → 开启|关闭，分离键 […]`，见 `DataSeparation.cs:64-73`。
- 迁移状态存 `Data\separation-state.ini`，键 `enabled` 与 `keys`：`SeparationMigration.cs:19`、`:24-25`。
- 检测到旧数据时询问是否合并，没回答就保持现状：`:206-246`。

## 6.6 落盘时机 {#s-6-6}

| 动作 | 何时落盘 | 何时生效 |
|---|---|---|
| 启动读配置 | 启动读一次，运行期不重读 | 当次启动 |
| 缺项自动补 | 启动时问一次并写回 | 当次启动 |
| `config` 模式改一项 | 改完立即写盘 | 能立刻生效的立刻生效 |
| `module on/off/half/full` | 只改 `config.ini` | 重启后 |
| 插件文件名变化 | 命令当场处理 | 当场 |

三条落地规则：

1. 手工改配置文件必须先停进程。`ZFile` 把文件整份读进内存（`:572`），写盘是整份回写（`:1295-1307`）。运行期手改会被下一次回写覆盖。
2. 端口与模块开关改完要重启。`czport` 的说明写「重启生效」，`modules` 写「改完重启」：`Program.cs:284`、`:289`。
3. `account.maxper` 改完要重启：`Program.cs:304`。登录与注册各有一处判定，文案分别是 `MachineQuota.LoginDenied` 与 `MachineQuota.RegisterDenied`（`Program.cs:1450`、`Program.ModuleHandlers.cs:161`）。

插件配置文件另走一套：整份读进内存，写盘先落 `.tmp` 再改名：`Plugins\PluginConfigStore.cs:12`。

## 6.7 官方端落盘 {#s-6-7}

文件都在 `E:\report\ZincXManager-Official\ZincXManagerOServer\`。

| 路径 | 内容 | 坐标 |
|---|---|---|
| `config.ini` | 官方端配置，6 个键 | `Program.cs:75-83` |
| `User/Data` | 玩家账号表 | `Program.cs:108` |
| `User/Data/Servers` | 子服务端账号表 | `Program.cs:115` |
| `bans.json` | 封禁表 | `Program.cs:101` |
| `messages.json` | 消息存档 | `MessageArchive.cs:20` |
| `official.lic` | 许可证 | `ZincXManagerShared\Verify\OfficialLicense.cs:38` |
| `official.key` | 授权码，与许可证同目录 | 同上，检查在 `:69-176` |

官方端配置只有 6 个键：

| 键 | 中文名 | 范围 |
|---|---|---|
| `name` | 服务端名称 | `%string/32c` |
| `port` | 监听端口 | `%1~65535` |
| `configver` | 配置结构版本 | `%string/8c` |
| `msgdays` | 消息保留天数 | `%1~3650` |
| `backget` | 返回查询条数 | `%1~1000` |
| `account.maxper` | 每机账号上限 | `%0~65535` |

官方端不落临时文件。头像由 `AvatarStore` 管，ZXMOS 只转发请求：`Program.cs:847-875`。

许可证缺失时官方端不提供服务，退出码 2：`ZincXManagerOServer\Program.cs:1326-1329`，判定在 `ZincXManagerShared\Verify\OfficialGuard.cs:42`、`:57`。

<!-- generated from tools/docgen/arch/zxms/06-data.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
