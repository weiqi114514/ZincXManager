---
title: 插件运维手册
description: 面向服主：插件放哪、怎么开关、命令与状态文案、配置模式与排错。
---

# ZXM 插件运维手册

> 面向服主：看完能独立装、关、换、查。机制契约见 [CONTRACT.md](contract)，写插件见 [AUTHOR.md](author)。
> 本文的命令、文案、目录名、错误码全部取自当前代码；代码里没有的能力在对应条目里写明。

## 一、插件放在哪 {#p-ops-1}

1. 目录固定为 `<ZincXManagerServer.exe 所在目录>/plugins`。`PluginRegistry.Start` 取 `AppContext.BaseDirectory`，不看 `config.ini`、不看当前工作目录。
2. 可以不建：不存在时只记 `[plugin] 没有插件目录：{路径}，按空目录处理（不创建目录）`；存在时记 `[plugin] 插件目录：{路径}`。
3. 一个包两种形态，二选一：
   - zip：扩展名 `.zip`（大小写不敏感），`plugin.json` 必须在 zip 根，多套一层目录直接 E101。
   - 目录：`plugins` 下任意子目录都算一个包，`plugin.json` 放该目录根。
4. 只扫一层：`CollectPackages` 用 `EnumerateFileSystemInfos` 枚举，不递归；名字以 `.` 开头的条目直接跳过。
5. 包内容分两条通道：`files[]` 声明的源码（`.cs`，宿主编译）与 `lib/` 下的 `.dll`（自带库，编译引用集与运行期加载都取包内那份字节，zip 与目录两种形态都支持）。两条通道不能混用：把 `lib/` 里的 dll 写进 `files[]` 报 E144。与宿主或契约同名的 dll 不生效（宿主优先）：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerShared`、旧契约名 `ZincXManager.PluginApi`（仅用于挡旧插件包 `lib/` 里的副本，新插件不要再用）一律用宿主那份，打包时也被 `_pack\_pack-common.ps1` 的 `New-ZxmsLibSet` 从 `lib/` 滤掉（`:206-212`），滤完不足 150 个 dll 直接抛错（`:213`）。
6. `files[]` 里的相对路径以 `plugin.json` 所在目录为基准；清单只认包根，所以基准恒等于包根：写 `src/Hello.cs` 就对应包内 `src/Hello.cs`，写错路径报 E101 `清单里声明的 {路径} 不在包内`。
7. 两个以点开头的目录由宿主自用，别往里放插件：
   - `.cache/`：编译缓存，文件名 `<id>-<源码哈希前8位>.dll`，随时可整个删掉。
   - `.tools/`：宿主把 `ZincXManagerShared.dll` 落在这里供编译引用；不可写时记 `[plugin] plugins/.tools 不可写，改用宿主目录：{原因}` 并回落宿主目录。
8. 插件自己的两个落点都在宿主目录下，路径由宿主保证：
   - `Config/<id>.ini`：插件配置，与全局 `config.ini` 同形（一行 `键=值`，值后可选 ` &中文名`）。`ctx.Config.Get/Set` 与 `config <id>` 读写同一份文件、同一份内存视图（见 §四）。`Set` 不收会被当成元数据的值：以 `&` 或 `%` 开头、含「空白 + `&`」、含「空白 + `%`」、含「空白 + `#` + 汉字」（旧写法 `#中文名` 的形态）→ 记 Warn 后丢弃，不抛、不截断、不落盘；键名另有一道守卫：含 `=`、以 `#` 或 `;` 开头、首字符或末字符是空白，一律拒写（值侧守卫 `PluginConfigStore.ContainsMetadataShape`，`PluginConfigStore.cs:201-245`；键侧 `PluginConfigStore.TrySet` 的键检查，`:171-181`；日志原文见 [CONTRACT.md](contract) 第七节 Config 条）；旧文件里的 `键=值 #中文名` 仍读回中文名，`color=base #fff` 这类纯 ASCII 尾巴按值处理。
   - `Data/plugins/<id>/`：插件数据目录。`ctx.Data.Directory` 给绝对路径，第一次取时创建。
   `IPluginContext` 共七个成员：`Self`、`Config`、`Data`、`Log` 四面，加 `Require`、`Service<T>` 依赖通道与 `Track`。

## 二、开关 {#p-ops-2}

1. **手动改名不是开关**。发现阶段只认 `.zip` 与目录，任何别的后缀都让包从发现结果里消失，不产生状态行、不记日志。
   `plugins/qqbot.zip.dis` 只在 `plugins disable` 之后出现，是关闭的结果，不是手写的开关。**只有 `.dis` 算关闭**；改成 `.off` / `.disabled` 之类只是让包不被发现，`plugins enable` 也装不回来，只能手改名。
   开+关并存（`qqbot.zip` 与 `qqbot.zip.dis` 同时在）按错误处理：开的那份拒收，状态「未通过检查：E103」，日志点名两个文件名 —— 删掉一个才恢复。
2. 运行期开关是命令，改的是包名与内存态：
   - 关：`plugins disable <id>`；zip 改名为 `<原名>.dis`，目录形态只记内存态（改不了名）。重启后 zip 形态仍是关闭的。
   - 开：`plugins enable <id>`；装回原名、清内存标记、重新过门禁并载入。
   - 强制关：`plugins disable <id> -f`，跳过作者 `Exit`/`Dispose`/`Track`，直接卸装配上下文。
3. 手动让某个包彻底不出现，三种做法（都不产生关闭状态）：
   - 移出 `plugins/`（推荐，日志也不留噪音）。
   - 名字前加点：`plugins/.qqbot.zip`、`plugins/.off_qqbot/`，被 `StartsWith('.')` 跳过。
   - 改掉 `.zip` 扩展名（如 `.off`、`.disabled`），同样不被发现；这不是关闭，别当成开关。
4. 真正的总开关是模块 `fn.plugin`（模块清单里叫「插件系统」，父模块是「功能」`nav.admin-function`）。
   `config.ini` 的 `modules=` 是**禁用名单**，写编号即表示禁用：
   - 关：`modules=fn.plugin`；半加载：`modules=fn.plugin:half`（对插件系统，半加载等同关闭）。
   - 开：不写它，或整行 `modules=none`（`none` 表示一个都没关）。
   - 旧写法 `plugins.xxx` 启动时被清洗，并记 `[模块] {原值} 已失效，请改用文件名 fn.plugin`。
5. 关掉后的行为：`Program.cs` 判 `!IsDisabled("fn.plugin") && !IsHalf("fn.plugin")` 才启动，关着就**不扫目录、不编译、不装配**，零条 `[plugin]` 日志。
   `plugins` 与 `reload` 照样能敲（注册在判据之外），子命令固定输出 `[plugin] 插件系统未启用（模块 fn.plugin 关闭）`。
   关「功能」（`nav.admin-function`）会连带关它，日志 `[模块] 父模块「功能」已关闭,连带关闭「插件系统」(fn.plugin)`。
6. 改模块开关用命令，别手改文件：`module list`、`module off fn.plugin`、`module on fn.plugin`、`module half fn.plugin`。这些只写 `config.ini`，必须重启 ZXMS 才生效。

## 三、安装与升级 {#p-ops-3}

1. 装一个新包，三选一：
   1) 重启装：把 `xxx.zip` 或目录 `xxx/` 放进 `plugins/`，重启 ZXMS。日志有 `[plugin] 插件目录：…`、可能的 `[plugin] {id} 未通过检查：{码} {详情}`、收尾 `[plugin] 本次启动：发现 {n} 个包，运行 {m} 个，其余见 plugins 命令`。
   2) 不重启装：包放进 `plugins/` 后敲 `reload`，全量重扫会重新枚举目录，新包一并发现并加载。
   3) 目录形态开发期：改完 `.cs` 敲 `reload <id>`，只重编重载这一个；包要 `hotReload: true` 才允许。
2. 升级 = 换包 + `reload <id>`（或 `reload`）。`OpenZip` 读完立刻关归档、不留句柄，覆盖文件本身没有锁；`reload` 会重开包读盘，所以改过的源码能生效。
3. 目录形态给开发期用：门禁、依赖图、编译、加载与 zip 形态完全一致。
4. 同 id 多份一律全拒：按清单里的 `id` 判，不管形态组合（zip / 目录 / 任何一份的 `.dis` 关了也算出现），报 `E103` `出现多份：chat.zip（开）、chat-backup.zip（开）`，一个都不进。想只留一份就先删掉多余的包。
5. 卸载 = `plugins disable <id>`（运行期）或移出 `plugins/` + 重启。前者留状态行，后者什么都不留。

## 四、看状态 {#p-ops-4}

命令全部是裸名：在控制台提示符后直接敲 `plugins`。`CommandHandler.Dispatch` 只做「按空格切分 + 最长前缀匹配」，**没有 `/zxm` 前缀剥离**，敲 `/zxm plugins` 只会得到 `[Command] 未知命令: /zxm 输入 help 查看可用命令`。
每行输入都会先回显 `[Command] > {原文}`（配置模式下回显 `[ConfigSet] > {原文}`，整行由 `LineInterceptor` 接管，不再当命令分发）。`PluginRegistry.RegisterCommands` 注册两条：`plugins` 与 `reload`，同级，子命令按空白切分后取第一个词匹配（大小写不敏感）：

| 敲什么 | 打出来看到什么 |
|---|---|
| `plugins` | 每个插件一行 `[plugin] {id} {版本} {状态文案}`，版本取自清单，未过门禁显示 `-`；清单里 `hotReload` 是 false 的行尾再多一个 ` (不热更)`（读不到清单的插件不加）；没有包时 `[plugin] 没有发现插件`；模块关着时 `[plugin] 插件系统未启用（模块 fn.plugin 关闭）` |
| `plugins info <id>` | 八项正文，见下 |
| `plugins mem` | 只列「有宿主」或「装配上下文还活着」的插件：首行 `插件内存`、空行，每行 `  {id}` + 体积（`{id}` 左对齐 12 格；不满足上面两条的插件不列、也不计合计），末行 `合计 {体积}`。行尾有三种附注：有上下文但没宿主 → `⚠ 已关闭但未回收`；运行中但磁盘上已没有包 → `⚠ 磁盘已无此包，实例仍在运行`；热重载换下的旧实例不在状态表里，按残留账目补一行，行尾带 `⚠ 已关闭但未回收`，该 id 现在还有运行实例时再带 `（旧实例）`，体积一样计入合计。合计里含磁盘已无包的实例时，合计后补一句 `其中 {体积} 属于磁盘已无包的实例`。全都没有时 `[plugin] 没有占着内存的插件`；没有包时 `[plugin] 没有发现插件`。体积不足 0.05 MB 打 KB（至多一位小数，`.0` 省略），否则打 MB（固定一位小数）（`PluginRegistry.cs:1039-1047`） |
| `plugins errors` | 读环形缓冲（最近 20 条），每条四件套：`[{id}] {码} {中文名}`、位置缩两格、源码行缩四格加脱字符、`Message` 的非空行每行缩两格；超出时末尾补 `（累计 {n} 次失败，这里只列最近 {m} 次）`；没有失败记录时 `[plugin] 没有失败记录` |
| `reload` | 全量重扫：卸掉全部再重新发现，收尾 `[plugin] 重扫完成：发现 {n} 个包，运行 {m} 个`，再打一遍 `plugins` 列表 |
| `reload <id>` | 只重编重载一个，先编后卸；任一步失败都记「旧实例继续服役」，成功记 `[plugin] {id} 已重新加载（编译 {n} ms，旧实例{已卸载\|卸载残留}）` |
| `plugins disable <id>` / `plugins disable <id> -f` | 当场关闭：zip 改名为 `{原名}.dis`，目录形态只记内存态；随后卸宿主、沿 `requires` 级联下游。`-f` 走 `ForceExit()`，跳过作者 `Exit`/`Dispose`/`Track`。装配上下文没回收时收尾日志追加「但装配上下文未回收」，状态落 `卸载残留`（`PluginRegistry.cs:1264-1265`） |
| `plugins enable <id>` / `plugins enable <id> -f` | 装回原名（目录形态清内存标记）→ 重新过门禁 → 编译载入 → 一次拓扑传播拉起等待中的下游；`-f` 跳过死循环扫描，加载成功后第二行记 `[plugin] {id} 已按强制请求加载（跳过死循环检测）`（`PluginRegistry.cs:1348-1351`）。`hotReload` 为 false 的包在改名之前就被拒，`-f` 到不了（`:1308-1314`） |
| `config` | 进全局配置模式，打出配置项表格（中文名 / 键名 / 当前值 / 类型 / 作用），末尾 `已进入配置模式:输入 <键名\|中文名> <键值> 修改,输入 exitc 退出` |
| `config <插件ID>` | 进该插件的配置模式，操作对象换成 `Config/<id>.ini`。表格五列同名，但作用列恒打 `-`、类型按值推断（数字 / 开关 / 字符串）；输入只认 `exitc` 与 `<键名\|中文名> <键值>`，敲命令名回「配置模式下不能用命令 …，先输入 exitc」，未知键回「没有这个配置项」，空值回用法一行；没有只读项、没有空值白名单、没有分组开关门、没有 `%范围` 校验、不脱敏（`ZxmsCommands.cs:409-529`）；id 大小写不敏感，找不到打 `没有这个插件:{id}(输入 plugins 看插件清单)` |
| `module list` | **已实现**，打印全部模块的编号 / 名称 / 状态 / 说明 |
| `help plugins` | **已实现**，打印 `命令: plugins` / `用途: 列出插件与状态（info / errors / mem / disable / enable）` / `用法: plugins [info <id> \| errors \| mem \| disable <id> [-f] \| enable <id> [-f]]` |
| `help reload` | **已实现**，打印 `命令: reload` / `用途: 重扫插件目录并全量重算；带 id 只重编重载一个` / `用法: reload [<id>]` |

子命令缺 id 时打用法一行 `[plugin] 用法：plugins [info <id> | errors | mem | disable <id> [-f] | enable <id> [-f]]`；id 打错打 `[plugin] 没有这个插件：{id}`，后面紧跟整份列表。

`#list` 与 `#list <分组名>` 也在这张命令表里：正常命令模式打印配置项表（可只打一个分组），进插件配置模式后不可用，敲它按未知键回「没有这个配置项」（`ZxmsCommands.cs:283-290`、`:409-458`）。

### `config <插件ID>` 的插件配置模式

```
插件配置项(pinme;只能改已有的键,不能增删):
  中文名          键名             当前值                            类型              作用
  ---------------------------------------------------------------------------------------
  服务端口        端口             9000                              数字              -
                  名字             群机器人                          字符串            -
已进入插件配置模式(pinme):输入 <键名|中文名> <键值> 修改,输入 exitc 退出
```

插件配置模式复用了原版 `config` 的表格列名与两条输入（`<键名|中文名> <键值>`、`exitc` 退出），同样不能增删键。差别不止文件：作用列恒 `-`、类型按值推断，没有只读项、空值白名单、分组开关门、`%范围` 校验与脱敏，操作的文件换成该插件的 `Config/<id>.ini`，并多认一个行尾中文名。

1. 表格列名与原版 `config` 相同：中文名 / 键名 / 当前值 / 类型 / 作用五列，但作用列恒打 `-`（插件配置没有这项来源，留占位符），类型按值推断成数字 / 开关 / 字符串；中文名取该行行尾的 ` &中文名`，没写就空着。
2. 改键与退出只认两条：`<键名|中文名> <键值>` 与 `exitc`；敲命令名回「配置模式下不能用命令 …，先输入 exitc」，未知键回「没有这个配置项」，空值回用法一行；文件里没有的键不能新增，删键要在插件里调 `ctx.Config.Set(key, null)`。
3. 配置文件格式与 `config.ini` 相同：一行 `键=值`，值后面可以跟 ` &中文名`；`#` 或 `;` 开头的整行是注释，空行跳过。
4. 值与 `config.ini` 一样是原样文本，宿主不解析成数字或布尔、不加引号、不转义。写盘整份重写，先落 `.tmp` 再改名覆盖。

### `plugins info <id>` 的八项

```
QQ 机器人（示例）（qqbot）

简介       示例前置插件：对外导出 QqBot 契约。作者：ZXM 示例
版本       0.3.1
加载器版本 1.0
热重载     允许

前置
  无

后置
  welcome      >=0.3.0

包含库
  无
```

1. 第一段 `{清单 name}（{插件 id}）`。段内每行是 `标签` + 定长空格 + 值：`简介` 7 个、`版本` 7 个、`加载器版本` 1 个、`热重载` 5 个。
2. `加载器版本` 取清单 `loader` 数组，整数 N 映射成 `N.0`，多个用 ` / ` 连接。
3. 三段固定标题 `前置`（本包 `requires` 点名的上游）、`后置`（`requires` 点名本包的下游）、`包含库`（包内 `lib/` 登记的 dll）。
   前置与后置的条目行是两个空格 + `{id}` + 六个空格 + `{清单里写的版本要求}`；包含库的条目行是两个空格 + `{包内路径}`。空段打两个空格 + `无`，段间空行保留。
4. `热重载` 打 `允许` / `不允许`，取自清单 `hotReload`。
5. 后置段尾巴可能带 ` (已禁用)`：该下游自身状态是 `已关闭`、`已关闭（强制）`、`临时禁用：…`、`未通过检查：…`、`编译失败：…` 之一就加；`运行中`、`待编译`、`卸载残留` 不加。

`plugins disable qqbot` 之后同一条命令，后置段变：

```
后置
  welcome      >=0.3.0 (已禁用)
```

`plugins errors` 读的是环形缓冲，不是状态表：最近 20 条，记满丢最旧的。每条自成一段，位置、源码行与脱字符都由记录点带进来，不在打印时重拼：

```text
[{id}] {码} {中文名}
  {位置}
    {源码行}
    {脱字符}
  {Message 非空行, 逐行缩两格}
```

`Message` 整段按 `\n` 拆开，非空行一行一条全部打出（可多行，不截断，不像位置那样只取第一行）。记录点五处：编译失败、门禁与依赖拒收、进入失败、卸载残留、服务调用失败（E162，`PluginHost.ObservedService.Invoke` 捕获后记一条再重抛）。插件后来修好或被移走，那条记录仍在。累计条数超过缓冲时末尾补 `（累计 {n} 次失败，这里只列最近 {m} 次）`。

一行完整日志的形如 `[Info] [13:00:00] [PluginRegistry/Main] [plugin] qqbot 0.3.1 运行中`，格式由 `Logger.Log` 统一拼：`[等级] [时分秒] [类名/线程] 正文`——时间只有时分秒、不带日期（`Logger.cs:143-144`）。

## 五、状态文案对照 {#p-ops-5}

文案逐字取自 `PluginState.Describe()`：

| 内部状态 | 文案 |
|---|---|
| `Running` | `运行中` |
| `CompileFailed` | `编译失败：E1xx`（错误码缺省 `E130`） |
| `Compiling` | `待编译` |
| `Stopped` | `已关闭` |
| `StoppedForced` | `已关闭（强制）` |
| `Rejected` | `未通过检查：E1xx`（错误码缺省 `E102`） |
| `WaitingDeps` | 见下表 |
| `Residue` | `卸载残留（内存未释放，重启后彻底卸载）` |
| 其它（含 `Discovered`） | `待编译` |

`WaitingDeps` 按原因分支：

| 原因 | 文案 |
|---|---|
| `MissingUpstream` | `临时禁用：缺前置 {上游id}` |
| `UpstreamClosed` | `临时禁用：上游已关闭 {上游id}` |
| `VersionMismatch` | `临时禁用：前置 {上游id} 版本 {上游版本}，要求 {要求版本}` |
| `UpstreamCompileFailed` | `临时禁用：上游编译失败 {上游id}（E130）` |
| `UpstreamTemporarilyDisabled` | `临时禁用：上游未就绪 {上游id}` |
| `Unspecified` | `临时禁用：上游已关闭 {上游id}` |

等待依赖六档文案在运行期都能出现，产出点：缺前置 / 版本不符走 `DependencyGraph` 拒绝（E111 / E112）；上游已关闭见 `PluginRegistry.cs:1529`、`:1968`、`:2010`、`:2131`；上游未就绪见 `:1974`、`:1989`、`:2009`；上游编译失败见 `:2008`。
这四个原因值不带 `ErrorCode`（`UpstreamClosed`、`UpstreamTemporarilyDisabled`、`UpstreamCompileFailed`、`Unspecified`；`Unspecified` 只有枚举与文案，无赋值点），`E130` 只出现在文案里，`plugins errors` 不会为它们记条。

## 六、错误码速查 {#p-ops-6}

| 码 | 含义 | 服主该做什么 |
|---|---|---|
| E101 | 包结构或编码坏：zip 解不开、清单或源码非 UTF-8 无 BOM、多套一层包装目录 | 重打包：`plugin.json` 放 zip 根，文本存成 UTF-8 无 BOM |
| E102 | 清单非法：JSON 语法错、字段多了或少了、`requires` 缺 `version`、`files` 为空、包内重复条目 | 按 [CONTRACT.md](contract) 的九个字段逐条核对 |
| E103 | id 非法、同 id 多份、或 id 撞内置模块编号 | 改成 `^[a-z][a-z0-9_]{1,31}$`；删掉重复那份；换一个 id |
| E104 | `zxm` 范围不含当前版本，或 `loader` 不是 1 | 改 `zxm`（如 `>=0.5.0`）或 `loader:[1]` |
| E110 | 依赖成环，涉及的一组一个都不加载 | 按日志里 `a → b → c → a` 断开其中一条 `requires` |
| E111 | `requires` 点名的前置不在本次发现结果里 | 把前置包也放进 `plugins/`，或删掉该条 |
| E112 | 前置自身版本不满足 `requires` 写的范围 | 升级前置，或改 `requires` 的 `version` |
| E113 | `requires` 指向自己 | 删掉指向自己的那条 |
| E114 | 同一个前置在同一条 `requires` 里写了两遍 | 删掉重复项 |
| E122 | 导出标记缺失、标记的命名空间不存在、导出命名空间第一段不等于插件 id | 检查 `[assembly: Export("Ns")]`，第一段必须是插件 id |
| E130 | 编译失败，C# 诊断原样转述（绝对路径已剔除） | 按日志里的 CS 编号改源码 |
| E141 | 找不到入口：没有类实现 `IZxmPlugin`，或 `files` 一个 `.cs` 都没声明 | 写入口类并写进 `files[]` |
| E142 | 实现 `IZxmPlugin` 的公开类多于一个 | 只留一个，其余改 `internal` 或删掉 |
| E143 | 入口不可实例化：没有公开无参构造，或本身是程序（`Main` / 顶层语句） | 补公开无参构造，删掉 `Main` 与顶层语句 |
| E144 | `files[]` 里把程序集（`.dll`）当源码声明，与包内 `lib/` 通道混用 | 把 `.dll` 从 `files[]` 删掉，放进 `lib/` |
| E145 | `[ZxmService]` 与实现对不上（双向：有标记没实现、有实现没标记） | 补标记或删实现，两边严格一致 |
| E146 | 源码里有不会退出的循环（默认全文扫）：扫描拒收 | 删掉循环；确要强启用 `plugins enable <id> -f` |
| E160 | 契约形态违规：导出命名空间里放了实现类，或消费者用了未导出的命名空间 | 契约命名空间只放 interface / enum / sealed 纯数据 / delegate |
| E161 | 用了某个前置的导出命名空间，却没在 `requires` 声明它 | 补上 `requires` |
| E162 | `Invoke` 抛异常 | `ObservedService.Invoke` 捕获后记一条诊断（E162）再重抛；抛一次记一条 |
| E163 | `Enter` 抛异常 | 看 `[plugin:qqbot] Enter 抛异常：` 后面的异常类型名与消息 |
| E164 | `Unload` 后装配上下文仍存活 | 记录并重启，重启后该插件被彻底卸载 |

## 七、热重载与级联 {#p-ops-7}

1. `hotReload` 是清单第 7 个字段，缺省 `false`，非布尔值直接拒（`hotReload 必须是 true 或 false`）。
2. 它只管**加法**：`reload <id>` 与 `plugins enable <id>` 在 `false` 时直接拒，包不动、状态不变，提示 `请重启 ZXMS`。
3. **减法不受限**：`plugins disable <id>` 不读 `hotReload`，`hotReload` 为 `false` 的包照样关得掉，这正是它的用途。
4. 消费者共四处：`ReloadOne`（拒 reload）、`EnablePlugin`（拒 enable）、`PrintInfo`（`热重载` 打 `允许`/`不允许`）、`PrintStatus`（行尾打 ` (不热更)`）。
5. 级联有两向：
   - 向下：关掉前置 → 沿 `requires` 把下游逐个停下，落成 `临时禁用：上游已关闭 {上游id}`，记 `[plugin] {id}：临时禁用：上游已关闭 {上游id}`。
   - 向上：启用前置 → 一次拓扑传播，把因此可用的下游重新拉起。
6. 启动期被拦下的下游落 `WaitingDeps`，不进编译、不进加载；来源：缺前置（E111）、前置版本不符（E112）、上游已关闭。进入阶段 `ctx.Require` / `ctx.Service<T>` 取不到前置时抛 `PluginDependencyException`，宿主记 E111、状态落 `编译失败：E111`，进程不崩。
7. 依赖图阶段的拒绝照常生效：成环（E110，整组不加载）、前置不在发现结果里（E111）、前置版本不满足（E112）。被上游拖累的下游沿用上游码，说明写 `上游不可用：{上游id}（{上游码}）`。
8. 声明顺序不决定加载顺序：拓扑分层，同层按 id 字典序。依赖判定只存内存，一个字都不落盘，下次启动重算。

## 八、常见问题 {#p-ops-8}

1. **出现「卸载残留」**：入口有两处，都走 `PluginHost`：
   - `Exit()` 走完仍未回收装配上下文 → `Residue`（E164），同一次退出还打 `[plugin:qqbot] 退出但装配上下文未回收`。
   - `ForceExit()`（`disable -f`）跳过作者代码，仍未回收 → 同样是 `Residue`（E164），Detail 是 `强制关闭后内存仍未释放，重启后彻底卸载`。
   全量 `reload` 走 `Stop(preserveClosed: true)`（`PluginRegistry.Stop`，`PluginRegistry.cs:563`）：全部宿主按 `Exit()` 收一遍，状态表、清单、来源、门禁结果与装配上下文一起清空，重扫后按新结果重建。旧实例的「卸载残留」状态行不会留到重扫之后；没回收的上下文仍在残留账目里，`plugins` 末尾补一行 `[plugin] {id} {版本} ⚠ 已关闭但未回收（旧实例，{体积}）`，该 id 现在还有运行实例时体积前多一段 `仍在运行`，写成 `（旧实例，仍在运行，{体积}）`；`plugins mem` 也照列。
   进程级停止（`Stop(preserveClosed: false)`）才清空残留账目；重启 ZXMS 后账目与实例一起消失。
2. **插件卡在「临时禁用」**：先看上游在 `plugins` 列表里是不是 `运行中`。上游是 `未通过检查：E1xx` 或 `编译失败：E1xx` 就先修上游；上游根本没装就补包（E111）。
3. **缓存什么时候失效、能不能删**：缓存键是 `SHA256` 八段拼接（`PluginCompiler.ComputeSourceHash`）：`files[]` 里的源码内容、注入的契约文本、包内 `lib/` 每个 dll 的字节哈希、清单原文、契约程序集指纹（`contractResult.Fingerprint`）、`PluginGate.LoaderVersion`、宿主版本、Roslyn 编译器版本；段间有显式分隔符（`--files--`、`--decl--`、`--libs--`、`--manifest--`、`--contract--`、`--loader--`、`--host--`、`--compiler--`），任一段变了哈希就变、自动未命中。
   没有过期判断，但有收敛：每次写完缓存就删掉同 id 的其它产物，只留刚写好的这一份（`PluginCompiler.cs:517-562`）；`.cache/` 整个删掉也是安全的，代价是下次启动重新编译。命中记 `[plugin:qqbot] 编译缓存命中，耗时 {ms} ms`，未命中记 `[plugin:qqbot] 编译完成，{n} 字节，耗时 {ms} ms`。
   启动时先并发预热：`[plugin] 开始预热：{n} 个包，并发 4`，逐个 `[plugin] {id} 预热完成：cache hit|cache miss，{n} 字节，{ms} ms`，收尾 `[plugin] 预热结束：cache hit {n}，cache miss {n}，编译失败 {n}`；预热只编译不进入，进入顺序仍按依赖拓扑，进入完记 `[plugin] {id} 已进入（{ms} ms）`。
4. **包坏了怎么查**，按信息量从大到小：
   1) 敲 `plugins`，找那行的 `未通过检查：E1xx` / `编译失败：E1xx`；显示 `-` 表示连清单都没过门。
   2) 日志搜 `[plugin] qqbot 未通过检查：`（带码与详情）和 `[plugin] qqbot 编译失败：`（带码、详情、耗时）。
   3) 日志前缀有两种写法，别混：`[plugin] qqbot …` 由 `PluginRegistry` 写（未通过检查、编译失败、临时禁用、本次启动）；
      `[plugin:qqbot] …`（带冒号）由 `PluginCompiler` 与 `PluginHost` 写（编译缓存命中、编译完成、已进入、Enter 失败、Enter 抛异常、已退出并卸载）。
   4) 详情里的位置是合成路径：zip 形态 `{id}.zip!{包内路径}`，目录形态 `{id}/!{包内路径}`，本机绝对路径不出现。
5. **`plugins` 打出「插件系统未启用」**：不是没有插件，是模块 `fn.plugin` 关着或半加载。用 `module list` 确认后 `module on fn.plugin` 再重启。

## 九、边界与未验证项 {#p-ops-9}

下面逐条列出发布与库加载的边界，写在这里是为了让人知道边界在哪，不是已知缺陷；第 4 条是原文写错的更正项。

1. 发布环节：`ZincXManagerServer.csproj:15` 是 `PublishAot=false`，打包脚本对 ZXMS 固定传 `PublishAot=false`（`_pack-zip.ps1:38`）。ZXMS 的发布形态是三件套：R2R composite 单文件 exe（`csproj:21-27`）、留在 exe 旁的 `ZincXManagerShared.dll`（`csproj:34` 的 `ExcludeFromSingleFile`）、exe 旁 `lib\` 里不少于 150 个 dll（`_pack-common.ps1:194-215`）。
   发布形态已定：ZXMS 不走 AOT，`PublishAot=true` 的只剩 ZXMOS / ZXMC / ZXMTL 与不带插件系统的 Tests（`_pack-zip.ps1:32-48`），「打包后插件列表变空」这条风险不成立。
2. `lib/*.dll` 三段路由（`PluginLoadContext.Load`，`PluginLoadContext.cs:201-219`）：宿主与契约程序集名回 `null`，用默认上下文那份；包内 `lib/` 有同名 dll 的按字节 `LoadFromStream`；其余回 `null`。同名以包内为准（宿主与契约同名的五个除外，见 §一第 5 条）；包内同名多份（`lib/A.dll` 与 `lib/sub/A.dll`）按文件名先登记者胜（库表在 `PluginLoadContext.BuildLibMap`，`PluginLoadContext.cs:157`、`:165`）。
3. E162 有产码点：`PluginHost` 的 `ObservedService.Invoke` 捕获异常后记诊断再重抛（2026-11-29 `a882a77` 补上，此前只有常量定义）。
4. `plugins mem` 的残留行尾 `⚠ 已关闭但未回收`：`disable` 之后装配上下文未必回收——插件自己起线程、留着委托或静态字段时，
   `PluginLoadContext.VerifyCollected` 判存活，残留行照实显示。真机跑出过这一支，
   以 `_qa\m2-cfg\logs\stdout.txt`（2026-11-28 21:36）的 `⚠ 已关闭但未回收` 行为准；排版对着 `PluginRegistry.PrintMemory`（`PluginRegistry.cs:950`）核对过。 `_qa\` 不入库（`.gitignore:386`），路径仅供本仓读者核对。

### 上一轮标为未验证、本轮已补齐的：插件配置模式

目录形态跑过一遍，原文（2026-11-28 21:36 那轮真机日志）：

```
> config pinme
插件配置项(pinme;只能改已有的键,不能增删):
  中文名          键名             当前值                            类型              作用
  ---------------------------------------------------------------------------------------
  服务端口        端口             9000                              数字              -
                  名字             群机器人                          字符串            -
已进入插件配置模式(pinme):输入 <键名|中文名> <键值> 修改,输入 exitc 退出
> 端口 9090
[plugin:pinme] 配置项「端口」已写入 pinme.ini
端口(服务端口)已设置为 9090
> exitc
已退出插件配置模式,回到正常命令模式
```

改完落盘 `Config/pinme.ini`：

```
端口=9090 &服务端口
名字=群机器人
```

zip 形态同一套（本轮两处实测，`config libdemo` → `greeting hi` 后落盘 `greeting=hi`）。

<!-- generated from docs-internal/plugins/OPS.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
