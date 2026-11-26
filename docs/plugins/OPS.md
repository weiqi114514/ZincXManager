# ZXM 插件运维手册

> 面向服主：看完能独立装、关、换、查。机制契约见 `CONTRACT.md`，写插件见 `AUTHOR.md`。
> 本文的命令、文案、目录名、错误码全部取自当前代码；代码里没有的能力逐条写明「当前未实现」。

## 一、插件放在哪

1. 目录固定为 `<ZincXManagerServer.exe 所在目录>/plugins`。`PluginRegistry.Start` 取 `AppContext.BaseDirectory`，不看 `config.ini`、不看当前工作目录。
2. 可以不建：不存在时只记 `[plugin] 没有插件目录：{路径}，按空目录处理（不创建目录）`；存在时记 `[plugin] 插件目录：{路径}`。
3. 一个包两种形态，二选一：
   - zip：扩展名 `.zip`（大小写不敏感），`plugin.json` 必须在 zip 根，多套一层目录直接 E101。
   - 目录：`plugins` 下任意子目录都算一个包，`plugin.json` 放该目录根。
4. 只扫一层：`CollectPackages` 用 `EnumerateFileSystemInfos` 枚举，不递归；名字以 `.` 开头的条目直接跳过。
5. 包内只收 `.cs` 与 `.json`；`lib/` 下的 `.dll` 只登记路径，不读内容、不参与编译。
6. `files[]` 里的相对路径以 `plugin.json` 所在目录为基准；清单只认包根，所以基准恒等于包根：写 `src/Hello.cs` 就对应包内 `src/Hello.cs`，写错路径报 E101 `清单里声明的 {路径} 不在包内`。
7. 两个以点开头的目录由宿主自用，别往里放插件：
   - `.cache/`：编译缓存，文件名 `<id>-<源码哈希前8位>.dll`，随时可整个删掉。
   - `.tools/`：宿主把 `ZincXManager.PluginApi.dll` 落在这里供编译引用；不可写时记 `[plugin] plugins/.tools 不可写，改用宿主目录：{原因}` 并回落宿主目录。
8. `Config/<id>.json`、`Data/plugins/<id>/` **没有任何实现**：`IPluginContext` 只有 `Self`、`Require`、`Service<T>`、`Track`、`Log` 五个成员。

## 二、开关

1. **文件名不是开关**。代码里没有任何关闭后缀：`.dis`、`.disabled`、`.off` 全部不认，`PluginSource`、`PluginGate`、`PluginRegistry` 无一处按后缀判断。
   `plugins/qqbot.zip.dis` 的真实后果是被当成不认识的条目静默忽略——在服主眼里就是「包没了」。
2. 想让某个包不加载，只能重启后动手，三种做法：
   - 移出 `plugins/`（推荐，日志也不留噪音）。
   - 名字前加点：`plugins/.qqbot.zip`、`plugins/.off_qqbot/`，被 `StartsWith('.')` 跳过。
   - 改掉 `.zip` 扩展名（如 `.zip.dis`），同样被忽略。
3. 真正的总开关是模块 `fn.plugin`（模块清单里叫「插件系统」，父模块是「功能」`nav.admin-function`）。
   `config.ini` 的 `modules=` 是**禁用名单**，写编号即表示禁用：
   - 关：`modules=fn.plugin`；半加载：`modules=fn.plugin:half`（对插件系统，半加载等同关闭）。
   - 开：不写它，或整行 `modules=none`（`none` 表示一个都没关）。
   - 旧写法 `plugins.xxx` 启动时被清洗，并记 `[模块] {原值} 已失效，请改用文件名 fn.plugin`。
4. 关掉后的行为：`Program.cs` 判 `!IsDisabled("fn.plugin") && !IsHalf("fn.plugin")` 才启动，关着就**不扫目录、不编译、不装配**，零条 `[plugin]` 日志。
   `plugins` 命令照样能敲（注册在判据之外），固定输出 `[plugin] 插件系统未启用（模块 fn.plugin 关闭）`。
   关「功能」（`nav.admin-function`）会连带关它，日志 `[模块] 父模块「功能」已关闭,连带关闭「插件系统」(fn.plugin)`。
5. 改开关用命令，别手改文件：`module list`、`module off fn.plugin`、`module on fn.plugin`、`module half fn.plugin`。这些只写 `config.ini`，必须重启 ZXMS 才生效。

## 三、安装与升级

1. 装一个新包，四步：
   1) 把 `xxx.zip` 或目录 `xxx/` 放进 `plugins/`。
   2) 重启 ZXMS（当前没有安装命令，也不支持运行期加载）。
   3) 看日志：`[plugin] 插件目录：…`、可能的 `[plugin] {id} 未通过检查：{码} {详情}`、收尾 `[plugin] 本次启动：发现 {n} 个包，运行 {m} 个，其余见 plugins 命令`。
   4) 敲 `plugins`，逐个核对版本与状态文案（见第五章）。
2. 升级 = 换包 + 重启。`OpenZip` 读完立刻关归档、不留句柄，覆盖文件本身没有锁；必须重启的原因是宿主只在启动时枚举一次目录、不监听文件变化。
3. 目录形态给开发期用：改完 `.cs` 直接重启，不必重新打包。门禁、依赖图、编译、加载与 zip 形态完全一致。
4. **同 id 时没有「目录优先」**。代码只有「按路径 `StringComparer.Ordinal` 排序，排在前面的先占 id」，后到的那份报 `E103` `id 已被占用：{id}`。
   目录名没有扩展名，`String.CompareOrdinal("qqbot","qqbot.zip")` 为负，所以目录确实排在 zip 前面——这是排序巧合，不是规则。换形态请先删掉另一份。
5. 卸载 = 移出 `plugins/` + 重启。当前没有 `plugins disable`，也没有运行时卸载命令。

## 四、看状态

命令全部是裸名：在控制台提示符后直接敲 `plugins`。`CommandHandler.Dispatch` 只做「按空格切分 + 最长前缀匹配」，**没有 `/zxm` 前缀剥离**，敲 `/zxm plugins` 只会得到 `[Command] 未知命令: /zxm 输入 help 查看可用命令`。
每行输入都会先回显 `[Command] > {原文}`。`PluginRegistry.RegisterCommands` 只注册了一条 `plugins`：

| 敲什么 | 打出来看到什么 |
|---|---|
| `plugins` | 每个插件一行 `[plugin] {id} {版本} {状态文案}`，版本取自清单，未过门禁显示 `-`；没有包时 `[plugin] 没有发现插件`；模块关着时 `[plugin] 插件系统未启用（模块 fn.plugin 关闭）` |
| `plugins info <id>` | **当前未实现**：`plugins info` 不是独立命令，最长前缀只命中 `plugins`，`info qqbot` 被 `_ => PrintStatus()` 当参数丢弃，实际输出整份插件列表，不报错也不提示 |
| `plugins mem` | **当前未实现**，同上，实际输出整份插件列表 |
| `plugins errors` | **当前未实现**，同上，实际输出整份插件列表 |
| `reload` / `reload <id>` | **当前未实现**，命令表里没有它的子命令，走未命中分支，输出 `[Command] 未知命令: reload 输入 help 查看可用命令` |
| `plugins disable <id>` / `plugins disable <id> -f` | **当前未实现**，命中 `plugins`，输出整份插件列表 |
| `plugins enable <id>` | **当前未实现**，同上 |
| `config` | **已实现**，进全局配置模式，打出配置项表格（中文名 / 键名 / 当前值 / 类型 / 作用），末尾 `已进入配置模式:输入 <键名|中文名> <键值> 修改,输入 exitc 退出` |
| `config <插件ID>` | **当前未实现**，注册时是 `cmd.Register("config", _ => enterConfig(), …)`，参数被忽略，行为与 `config` 完全相同；配置项表里也没有任何插件键 |
| `module list` | **已实现**，打印全部模块的编号 / 名称 / 状态 / 说明 |
| `help plugins` | **已实现**，打印 `命令: plugins` / `用途: 列出插件与状态` / `用法: plugins` |

一行完整日志的形如 `[Info] [2026-11-26 13:00:00] [PluginRegistry/Main] [plugin] qqbot 0.3.1 运行中`，格式由 `Logger.Log` 统一拼：`[等级] [时间] [类名/线程] 正文`。

## 五、状态文案对照

文案逐字取自 `PluginState.Describe()`：

| 内部状态 | 文案 |
|---|---|
| `Running` | `运行中` |
| `CompileFailed` | `编译失败：E1xx`（错误码缺省 `E130`） |
| `Compiling` | `待编译` |
| `Stopped` | `已关闭（物理）` |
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
| `UpstreamTemporarilyDisabled` | `临时禁用：上游临时禁用 {上游id}` |
| `Unspecified` | `临时禁用：上游已关闭 {上游id}` |

**运行期只会出现第二行**：全仓只有 `PluginRegistry.Launch` 一个产码点设置 `WaitingReason`，固定填 `UpstreamClosed`；`DeclContract.Resolve` 拦下时给的文案也恒为「临时禁用：上游已关闭 x」。其余四类只有测试覆盖。

## 六、错误码速查

| 码 | 含义 | 服主该做什么 |
|---|---|---|
| E101 | 包结构或编码坏：zip 解不开、清单或源码非 UTF-8 无 BOM、多套一层包装目录 | 重打包：`plugin.json` 放 zip 根，文本存成 UTF-8 无 BOM |
| E102 | 清单非法：JSON 语法错、字段多了或少了、`requires` 缺 `version`、`files` 为空、包内重复条目 | 按 `CONTRACT.md` 的九个字段逐条核对 |
| E103 | id 非法、同 id 多份、或 id 已被先发现的包占用 | 改成 `^[a-z][a-z0-9_]{1,31}$`；删掉重复那份 |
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
| E144 | 源码文件与 `lib/` 里的同名声明撞车 | 两条通道二选一 |
| E145 | `[ZxmService]` 与实现对不上（双向：有标记没实现、有实现没标记） | 补标记或删实现，两边严格一致 |
| E160 | 契约形态违规：导出命名空间里放了实现类，或消费者用了未导出的命名空间 | 契约命名空间只放 interface / enum / sealed 纯数据 / delegate |
| E161 | 用了某个前置的导出命名空间，却没在 `requires` 声明它 | 补上 `requires` |
| E162 | `Invoke` 抛异常 | **当前无产码点**：常量已定义，产品代码里没有一处使用 |
| E163 | `Enter` 抛异常 | 看 `[plugin:qqbot] Enter 抛异常：` 后面的异常类型名与消息 |
| E164 | `Unload` 后装配上下文仍存活 | 记录并重启，重启后该插件被彻底卸载 |

## 七、热重载与级联

1. `hotReload` 是清单第 7 个字段，缺省 `false`，非布尔值直接拒（`hotReload 必须是 true 或 false`）。
2. 它**当前只被解析、不被任何运行期逻辑读取**：全仓除清单解析与测试外没有消费者。
3. 所以「`true` 允许什么 / `false` 禁止什么」这一档现在不存在。`reload`、`reload <id>`、`plugins enable`、`plugins disable` 都**当前未实现**；
   `disable -f` 的语义（跳过 `Exit`/`Dispose`/`Track`、只做 `Unload`）与状态文案「已关闭（物理，强制）」也都没有代码。
4. 级联现在只有一种：前置没起来或不在，下游在启动阶段被拦下，落成 `WaitingDeps`，记 `[plugin] {id}：临时禁用：上游已关闭 {上游id}`，不进编译、不进加载。
5. 依赖图阶段的三类拒绝照常生效：成环（E110，整组不加载）、前置不在发现结果里（E111）、前置版本不满足（E112）。被上游拖累的下游沿用上游码，说明写 `上游不可用：{上游id}（{上游码}）`。
6. 声明顺序不决定加载顺序：拓扑分层，同层按 id 字典序。依赖判定只存内存，一个字都不落盘，下次启动重算。

## 八、常见问题

1. **出现「卸载残留」**：只有 `PluginHost.Exit()` 走完仍未回收装配上下文才记 `Residue`（E164），同一次退出还打 `[plugin:qqbot] 退出但装配上下文未回收`。
   但产品代码里 `PluginRegistry.Stop()` **没有调用方**（只有测试调它），正常跑不会进这条路径。真出现就重启 ZXMS，之后不会再出现。
2. **插件卡在「临时禁用」**：先看上游在 `plugins` 列表里是不是 `运行中`。上游是 `未通过检查：E1xx` 或 `编译失败：E1xx` 就先修上游；上游根本没装就补包（E111）。
3. **缓存什么时候失效、能不能删**：缓存键是 `SHA256(files 内容 + 注入的契约文本 + 清单 + loader 版本 + 编译器版本)`，任一项变了哈希就变、自动未命中。
   没有过期与清理逻辑，`.cache/` 整个删掉是安全的，代价是下次启动重新编译。命中记 `[plugin:qqbot] 编译缓存命中，耗时 {ms} ms`，未命中记 `[plugin:qqbot] 编译完成，{n} 字节，耗时 {ms} ms`。
4. **包坏了怎么查**，按信息量从大到小：
   1) 敲 `plugins`，找那行的 `未通过检查：E1xx` / `编译失败：E1xx`；显示 `-` 表示连清单都没过门。
   2) 日志搜 `[plugin] qqbot 未通过检查：`（带码与详情）和 `[plugin] qqbot 编译失败：`（带码、详情、耗时）。
   3) 日志前缀有两种写法，别混：`[plugin] qqbot …` 由 `PluginRegistry` 写（未通过检查、编译失败、临时禁用、本次启动）；
      `[plugin:qqbot] …`（带冒号）由 `PluginCompiler` 与 `PluginHost` 写（编译缓存命中、编译完成、已进入、Enter 失败、Enter 抛异常、已退出并卸载）。
   4) 详情里的位置是合成路径：zip 形态 `{id}.zip!{包内路径}`，目录形态 `{id}/!{包内路径}`，本机绝对路径不出现。
5. **`plugins` 打出「插件系统未启用」**：不是没有插件，是模块 `fn.plugin` 关着或半加载。用 `module list` 确认后 `module on fn.plugin` 再重启。

## 九、未确认

1. 发布环节：`ZincXManagerServer.csproj:15` 是 `PublishAot=false`，而 `_publish-aot.ps1:275`（Windows）与 `:243`（Linux）已按项目名显式传 `-p:PublishAot=false`，看起来不再压过 csproj。
   AOT 发布后能否正常加载插件，本轮没有实际打包验证，所以「打包后插件列表变空」这一条无法确认或排除。
2. 插件配置面（`config <插件ID>`、插件自己的配置文件、配置项中文）方案里定了用法，代码零实现，配置项表里连插件键都没有，无法描述真实输出。
3. `lib/*.dll` 的加载路由未落地：`PluginLoadContextCore.Load(AssemblyName)` 对所有程序集名（含契约程序集）一律返回 `null`，`lib/` 里的 dll 只被登记路径，不会被加载。
4. E162 无产码点：`IPluginService.Invoke` 抛异常时如何收住，代码里没有对应分支。
