# 第 5 章 插件在哪跑、怎么过门

这一章说清三件事：插件代码在哪里执行、进门前要过哪几道检查、失败时看哪个错误码。

## 5.1 插件在服务端运行，客户端不感知 {#s-5-1}

插件编译进 ZXMS 进程内执行，不单独起进程。插件跑在服务端这一侧，ZXMC 客户端拿不到任何插件信息。

模块 `fn.plugin` 关闭时插件系统完全不启动，判定写在 `ZincXManagerServer\Program.cs:2205-2217`。此时 `plugins` 命令只回一行：

```
[plugin] 插件系统未启用（模块 fn.plugin 关闭）
```

这条文案在 `ZincXManagerServer\Plugins\PluginRegistry.cs:189`（常量为 `:44` 的 `DisabledNotice`）。

列表入口只在服务端控制台。客户端协议里没有插件号段，`ZincXManagerShared\Network\Protocol.cs` 无插件相关常量。插件能力面只有四面，见 `ZincXManagerShared\Plugins\IZxmPlugin.cs:53-56` 的注释原话：「能力面包括 Self（含 Track）、日志（Log 与 Logger）、Config 和 Data；Require / Service 用于取用依赖」。`ctx.Log(string)` 写一行文本，`ctx.Logger` 是绑定本插件的 `PluginLog` 实例，两者走同一条插件日志。

### 包形态

| 形态 | 判据 | 说明 |
|---|---|---|
| 目录 | `Plugin\<id>\plugin.json` | 与 zip 同名时目录优先 |
| zip | `Plugin\<id>.zip` | 包根必须有 `plugin.json` |
| 关闭态 | 后缀 `.dis` | 物理改名即关闭，`PluginRegistry.cs:35` |

- 清单只认包根，包装目录不认：`PluginSource.cs:202-215`。
- 清单与源码都必须是 UTF-8 无 BOM：`PluginSource.cs:312-330`。
- 同 id 多份全拒；`.zip` 与 `.zip.dis` 并存按关处理：`PluginRegistry.cs:56`、`:1850`。

### 清单九字段

字段集在 `PluginManifest.cs:47-50` 冻结，未知字段一律拒收（`:156`）。

| 字段 | 含义 |
|---|---|
| `name` | 显示名，最多 40 字（`:58`） |
| `id` | 身份，同时是导出命名空间第一段 |
| `version` | 插件自身版本，形如 `0.2.1`（`:55`） |
| `description` | 简介，最多 500 字（`:61`） |
| `zxm` | 要求的宿主版本范围 |
| `loader` | 加载器版本表，必须含 1 |
| `hotReload` | 是否允许运行期重载 |
| `requires` | 前置插件表，每条要 `id` + `version`（`:305`） |
| `files` | 随包文件表，每项 `path` + `desc` |

字段写法与示例见 [插件开发文档](../plugins/author.md)。

## 5.2 五道门 {#s-5-2}

门在 `PluginGate.cs`，五道依次校验（`:89` 注释）：前四道判包结构与声明，第五道判代码里有没有出口。任一不过即停，不补后门（`:122-131` 串行调用）。

| # | 门 | 位置 | 拒什么 | 码 |
|---|---|---|---|---|
| 1 | 读包 | `PluginGate.cs:134-155`、`PluginSource.cs:71`、`:195`、`:312-330` | zip 解不开、目录不在、清单不在包根、非 UTF-8 或带 BOM、包内重复条目 | E101 |
| 2 | 清单 | `PluginGate.cs:178-217` | 未知字段、必填缺失、类型错、超长、`requires` 缺 `version`、`zxm` 写法不认识、`loader` 不含 1 | E102 / E104 |
| 3 | 身份 | `PluginGate.cs:220-238` | `id` 不合正则、撞保留 id、同 id 多份、开+关并存 | E103 |
| 4 | 契约 | `PluginGate.cs:254-275` | 缺 `[assembly: Export]`、命名空间不存在、导出命名空间第一段不是插件 id、导出件形态不合规 | E122 / E160 |
| 5 | 死循环 | `PluginGate.cs:241-248` | 入口方法体（或全文）有 `while(true)`、`for(;;)`、`do-while(true)` | E146 |

五道门的调用顺序在 `PluginGate.cs:122-131`：GateManifest → GateIdentity → GateContract → GateDeadLoop。第 5 道与其他四道的区别是它看代码：前四道拒的是包结构、清单、身份与导出声明的毛病，第 5 道拒的是「代码里有不会退出的循环」。

第 5 道门的细节：

- 扫描范围由配置键 `plugin.deadloop` 决定，取 `whole` 或 `enter`：`Program.cs:314`、解析在 `:241-274`。
- `enter` 只扫入口方法体，`whole` 扫全文。
- 线程体不在扫描范围：`PluginDeadLoopScan.cs:66`。
- 命中的包不编译也不加载；唯一放行方式是在控制台执行 `plugins enable <id> -f`。
- 判据是静态启发式，不执行插件代码：`PluginDeadLoopScan.cs:30-82`、`:406-412`。

门禁结论落在插件状态上。被拒的插件显示成 `未通过检查：码`，见 `PluginState.cs:92-106`。

## 5.3 依赖图与编译 {#s-5-3}

依赖只按 `plugin.json` 的 `requires` 判，不看代码：`DependencyGraph.cs:106`。

| 判据 | 码 | 位置 |
|---|---|---|
| 依赖成环 | E110 | `DependencyGraph.cs:282`（找环）、`:331`（拼路径，日志形如 `a → b → c → a`） |
| 前置不在本次发现结果里 | E111 | `:167-195` |
| 前置版本不满足 `requires` | E112 | `:167-195` |
| `requires` 指向自己 | E113 | `:144-165` |
| 同一 `requires` 重复声明 | E114 | `:144-165` |

两种「缺前置」要走不同路径：

- 启动期被拦：状态落 `WaitingDeps`，文案如「临时禁用：缺前置 a」：「PluginRegistry.cs:2457-2472」。
- 进入期取不到前置：抛 `PluginDependencyException`，状态落 `编译失败：E111`：`PluginHost.cs:146-156`。

编译一次一个插件，引用集在 `PluginCompiler.cs:238-251` 拼：

1. 框架程序集：`:240-241`。
2. 包内 `lib\` 的字节流：`:242-248`；与宿主同名的跳过（`:244`）。
3. 契约程序集：`:238`、`:251`。

插件自己不算自己的前置：`using` 自己导出的命名空间是正常写法，不该自报 E161（`PluginCompiler.cs:195`）。

编译管线的十步与每步契约见 [插件契约文档](../plugins/contract.md)。入口判定在 `PluginEntryDiscovery.Discover`（`PluginCompiler.cs:1104-1158`），注释写明顺序 E141 → E142 → E144 → E143（`:1106`）。

- 找不到入口：E141（`:1126-1130`）；清单没声明任何 `.cs` 也落 E141（`:377-386`）。
- 入口多于一个：E142（`:1132-1137`）。
- 入口不能实例化（无公开无参构造）：E143（`:1141-1145`）。
- 入口未 `sealed` 且没有 `[ZxmPlugin]`：只告警，照常加载（`:1147-1154`）。

编译诊断最多列 5 条 E130，超出折叠成计数（`PluginCompiler.cs:71`）。每条带源码行与脱字符：`:555`、`:588`、`PluginDiagnostics.cs:33-55`。

产物落两处：

| 位置 | 内容 | 写不进会怎样 |
|---|---|---|
| `Temp\.cache` | 编译产物，用于加速下次启动（`PluginCompiler.cs:171`）；`Temp` 在 ZXMS 根目录，由 `ResolveTempDirectory` 取 `Plugin` 的上一级加 `Temp`（`:878-879`） | 不影响本次结果（`:526`） |
| `Temp\.tools` | 契约程序集副本，供编译期引用（`:888`） | 回落宿主目录（`:895` 记告警）；两处都失败才报「契约程序集不可用」（`:902`） |

启动时预编译并发 4 个：`PluginRegistry.cs:47`（`WarmupWorkers=4`）、`:270-311`。

## 5.4 加载与隔离 {#s-5-4}

每个插件一个加载上下文，`isCollectible: true`：`PluginLoadContext.cs:187`。这样卸得掉。

`Load()` 契约走三路判定，顺序固定：`PluginLoadContext.cs:201-219`。

1. 契约程序集名 → 回 `null`，由宿主提供唯一一份。
2. 包内 `lib\` 有同名 → 用 `LoadFromStream` 载自己的那份。
3. 其余 → 回 `null`，交回默认上下文。

`lib\` 的名字表不区分大小写，同名取第一份：`:157-173`（同名取先 `:168-169`）。

进入流程在 `PluginHost.cs:124-172`：建实例、找入口、调 `Enter(ctx)`。成功后状态 `Running`，插件日志写一行 `已进入`（`PluginHost.cs:171`，经 `_pluginLog`）；注册表另在主日志写一行 `[plugin] {id} 已进入（{毫秒} ms）`（`PluginRegistry.cs:2303`）。

进入失败分两类：

- 依赖注入拿不到：E111，状态落 `编译失败`。
- 其它异常：E163，说明写「类型: 消息」。

退出顺序在 `PluginHost.cs:179-252`，注释在 `:202`：

1. 调插件自己的 `Exit()`。
2. 调插件自己实现的 `IDisposable.Dispose`。
3. 逆序撤销全部 `Track` 资源。
4. 卸加载上下文。

卸载后做 10 轮阻塞式 GC 检查：`PluginLoadContext.cs:112-123`。仍然活着就判残留：状态 `卸载残留（内存未释放，重启后彻底卸载）`，码 E164，见 `PluginHost.cs:235-237`。

强制关闭 `plugins disable <id> -f` 跳过前 3 步，只做卸载与存活检查：`PluginHost.cs:263`（`ForceExit`）。

重载后的旧实例不在状态表里，由残留表补行，标 `⚠ 已关闭但未回收（旧实例）`：`PluginRegistry.cs:996-1001`，`plugins info` 的详情行在 `:2626-2630`。残留账目跨过热重载保留（`:416-421`），新增记在 `:897`，回收出账在 `:901-902`；`plugins mem` 照列并计入合计（`:988`、`:1001`）。

## 5.5 插件接口面 {#s-5-5}

契约接口与标注特性在 `ZincXManagerShared\Plugins\`：`IZxmPlugin.cs`、`ZxmAttributes.cs`、`PluginIdentity.cs`、`Failures.cs`；`PluginData`、`PluginLog`、`Map`、`WriteMode` 在 `ZincXManagerServer\Plugins\API\`，后者整目录由 `ZincXManagerShared.csproj` 用 `Compile Include="..\ZincXManagerServer\Plugins\API\**\*.cs"` 链接进契约程序集 `ZincXManagerShared.dll`；同目录的 `PluginStorage` 是 `internal static class`，为内部 id 校验，不是公开 API。命名空间都是 `ZincXManager.PluginApi`。插件只引用契约程序集，不能引用 ZXMS 主程序集。

| 类型 | 成员 | 用途 | 行 |
|---|---|---|---|
| `IZxmPlugin` | `Enter(IPluginContext)` / `Exit()` | 插件唯一入口，`Exit` 不许抛异常 | `:8-22` |
| `IPluginContext` | `Self` / `Require` / `Service<T>` / `Config` / `Data` / `Logger` / `Track` / `Log` | 宿主交给插件的全部能力 | `:57-103` |
| `IPluginConfig` | `Get` / `Set` | 读写 `Config\<id>.ini` | `:30-42` |
| `IPluginData` | `Directory` | 旧的数据目录路径契约，`IPluginContext.Data` 现在给 `PluginData` | `:47-51` |
| `IPluginService` | `PluginId` / `Invoke` | 调前置插件的方法 | `:108-120` |
| `PluginData` | 实例方法 + 静态同名方法、`OldLine`、`Directory`、`PluginId` | 读写 `Data\Plugin\<id>\` 下的文本与映射文件；详见 [插件契约文档](../plugins/contract.md) | `Plugins\API\PluginData.cs:38` |
| `PluginLog` | `Logger` 的派生类，`Debug` / `Trace` / `Info` / `Warn` / `Error` / `Fatal` / `Write` | 写插件自己的日志文件 | `Plugins\API\PluginLog.cs:12` |
| `Map` / `WriteMode` | 枚举 | `PluginData.WriteMap` 的动作与越界行写入模式 | `Plugins\API\PluginData.cs:14`、`:23` |

日志边界：`ZincXManagerShared\Logging\Logger.cs` 的 `Logger` 仍是 `public class`，但静态输出入口 `Log` 是 `internal`，实例入口 `Emit` / `Tag` / `WriteConsoleLine` / `WriteFileLine` 是 `private protected`，只对 7 个友元程序集开放（Server、Client、Chat、Tests、LockProbe、OServer、LicTool，见 `ZincXManagerShared.csproj` 的 `InternalsVisibleTo` 与 `Logger.cs:124-140`）。插件可以继承 `Logger`，但调用不了原版 `Logger.Log`，只能走 `ctx.Log`、注入的 `ctx.Logger`（`PluginLog` 实例）或自己 `new PluginLog(id)`。这是编译期 API 边界，不是运行时沙箱。

生命周期三段：编译通过后进入一次；重载先 `Exit` 再重新进入；服务端停止时 `Exit` 一次。

配置文件的语义见本章 5.7 与 [第 6 章](./06-data.md)。契约导出、代理写法、注入规则见 [插件契约文档](../plugins/contract.md)。

## 5.6 错误码全表 {#s-5-6}

共 22 个码，全部定义在 `PluginErrors.cs:10-84`，中文名在 `:100-122`。

| 码 | 名称 | 什么时候出 | 定义行 |
|---|---|---|---|
| E101 | 包结构或编码有问题 | 读包失败 | `:10` |
| E102 | 清单非法 | 清单解析不过 | `:13` |
| E103 | 插件 id 非法 | 身份判定不过 | `:16` |
| E104 | 版本或加载器不匹配 | `zxm` 范围或 `loader` 不符 | `:19` |
| E110 | 依赖成环 | 前置图有环 | `:23` |
| E111 | 缺前置插件 | 前置不在发现结果里 | `:26` |
| E112 | 前置版本不符 | 前置版本不满足范围 | `:29` |
| E113 | 依赖了自己 | `requires` 指向自身 | `:32` |
| E114 | 重复声明前置 | 同一 `requires` 写两次 | `:35` |
| E122 | 导出标记不对 | 缺标记 / 命名空间不存在 / 首段不等于 id | `:40` |
| E130 | 编译失败 | C# 诊断 | `:44` |
| E141 | 找不到入口类 | 无 `IZxmPlugin` 实现 | `:48` |
| E142 | 入口类不唯一 | 多于一个实现 | `:51` |
| E143 | 入口类不能实例化 | 无公开无参构造，或是程序 | `:54` |
| E144 | 源码与 lib 同名冲突 | 两条通道同名声明 | `:58` |
| E145 | 服务标记与实现不一致 | `[ZxmService]` 与实现对不上 | `:62` |
| E146 | 源码里有不会退出的循环 | 死循环扫描命中 | `:66` |
| E160 | 契约形态违规 | 导出命名空间放了实现类 | `:71` |
| E161 | 用了未声明的命名空间 | 用了前置导出却没写 `requires` | `:74` |
| E162 | 调用抛异常 | 调前置方法抛异常 | `:77` |
| E163 | 进入抛异常 | `Enter` 抛异常 | `:81` |
| E164 | 卸载残留 | 卸载后仍活着 | `:84` |

两条码史说明，都是代码注释里的原话：

- F 版删掉 E120（decl 结构违规）与 E121（decl 超限），形态问题统一落 E160：`PluginErrors.cs:39`。
- E163 是「方案码表漏列」，挪到 E163 是为了不抢 E161：`PluginErrors.cs:80`。

查码用 `plugins errors`。它读环形缓冲，留最近 20 条，超出只报累计条数：`PluginDiagnostics.cs:58-105`。

## 5.7 插件落盘 {#s-5-7}

| 路径 | 内容 | 位置 |
|---|---|---|
| `Plugin\` | 插件包（zip 或目录），`.dis` 为关闭态；启动自动创建 | `PluginRegistry.cs:26`、`:154`、`:164-165` |
| `Data\Plugin\<id>\` | 插件数据目录，按传入的插件 id 定位（API 不校验调用方身份，不提供跨插件隔离）；`PluginData.Directory` 自动取此路径 | `PluginDataStore.cs:17-26` |
| `Config\<id>.ini` | 插件配置，一行 `键=值` | `PluginDataStore.cs:21-22` |
| `Temp\.cache` | 编译产物 | `PluginCompiler.cs:171`、`:878-879` |
| `Temp\.tools` | 契约程序集副本；不可写时回落到宿主目录（`AppContext.BaseDirectory`），两处都不可用报 `E130` | `PluginCompiler.cs:888`、`:895-906` |
| `logs\plg\<id>\` | 插件日志，文件名 `<id>-<yyyy-MM-dd_HH-mm-ss>.log`，首次写日志时创建 | `PluginHost.cs:78`、`Plugins\API\PluginLog.cs:20` |

启动顺序：`Program.cs` 的 `OpenLog()` 之后紧接 `PluginDataStore.EnsureRoots()`，检查并创建 `Plugin\` 与 `Data\Plugin\` 两个根目录（`PluginDataStore.cs:181-185`）。`Plugin\` 由 `PluginRegistry.TryEnsureRoot` 创建并记 `[plugin] 已创建插件目录：<路径>`（`PluginRegistry.cs:165`），`Data\Plugin` 由数据存储创建并记 `[plugin] 已创建插件数据目录 <路径>`（`PluginDataStore.cs:171`）。模块 `fn.plugin` 关闭时两个目录也创建；目录都在时不记创建日志。`Temp\` 不预建，首次编译写缓存或落工具链时创建；整个 `Temp\` 删掉安全。`Temp\.tools` 不可写时，宿主向主日志记一条 Warning `[plugin] Temp/.tools 不可写，改用宿主目录：…`，契约程序集副本回落到宿主目录（`AppContext.BaseDirectory`）仍可用；两处都不可用报 `E130`（`PluginCompiler.cs:878-900`）。`logs\plg\<id>\` 与 `Data\Plugin\<id>\` 不在启动时预建：前者在插件首次写日志时创建，后者在插件首次调用 `CreateDat` 或 `CreateFolder` 时创建（读写方法不建文件也不建目录）。

插件 id 规则：id 先过清单格式校验（`PluginGate`，要求 `^[a-z][a-z0-9_]{1,31}$`，不过报 E103，见 5.2）。目录名方面，`PluginStorage`（`Plugins\API\PluginStorage.cs:8-20`，`internal static class`）校验 id 非空且不全空白、首尾无空白、不是 `.` 或 `..`、不含路径非法文件名字符、`/`、`\`（`:11-13`）；静态方法（如 `PluginData.ReadText(pluginId, …)`）内部经 `private static` 的 `PluginData.ForPlugin`（`Plugins\API\PluginData.cs:229-234`）校验，作者不能直接调；非法 id 时返回 `PathOutOfRange`（字符串入口 `PathOutOfRange`，数组入口 `[PathOutOfRange]`，`bool` 入口 `false`），并在主日志记一条 Error `PathOutOfRange：插件 ID 不能用作目录名`；实例构造 `new PluginData(id)` / `new PluginLog(id)` 调 `PluginStorage.ValidateId`（`PluginStorage.cs:16-20`）抛 `ArgumentException`，非法 id 连该插件的日志文件都建不出来。详见 [插件契约文档](../plugins/contract.md)。

`Config\<id>.ini` 的读写规则：

- 一行 `键=值`，值后可跟 ` &中文名`，只用于控制台表格显示；旧写法 ` #中文名` 仍兼容读取。
- 文本原样存取，宿主不解析值：`IZxmPlugin.cs:25-28`。

## 5.8 运维命令 {#s-5-8}

命令全部裸名，控制台里不带 `/zxm` 前缀，注册在 `PluginRegistry.cs:434-442`。

| 命令 | 作用 |
|---|---|
| `plugins` | 列出全部插件与状态 |
| `plugins info <id>` | 单个插件详情 |
| `plugins mem` | 当前被占用的内存 |
| `plugins errors` | 最近失败记录 |
| `reload` | 全量重扫：`hotReload` 为 false 的运行实例跳过重载并报 info，其余先停后起；已关闭的保持关闭 |
| `reload <id>` | 重载指定插件 |
| `plugins disable <id>` | 关闭，物理改名为 `.dis` |
| `plugins disable <id> -f` | 强制关闭，跳过退出钩子 |
| `plugins enable <id>` | 恢复加载，`.dis` 改回原名 |

输出格式（逐字取自代码）：

```
[plugin] hello 0.1.0 运行中
[plugin] libdemo 0.1.0 已关闭（强制） (不热重载)
```

- 行格式：`[plugin] {id} {version} {状态}`，不允许热重载时尾巴加 ` (不热重载)`：`PluginRegistry.cs:2622-2623`。
- 包已不在磁盘但实例还在跑：尾巴加 `⚠ 磁盘已无此包，实例仍在运行`：`:53`、`:2551`。
- 残留行：`[plugin] {id} {version} ⚠ 已关闭但未回收（旧实例）`：`:2562`。
- 一个插件都没有：`[plugin] 没有发现插件`：`:2541`。

`plugins info` 只给八项：名称（名称优先，后跟 ID）、简介、版本、加载器版本、是否允许热重载、前置、后置、包含库：`PluginRegistry.cs:1074-1146`。未知 id 回 `[plugin] 没有这个插件：{id}`：`:1070`。

`plugins mem` 的规则：

- 已关闭且已回收的不列，也不计入合计：`:967-970`。
- 已关闭但未回收的醒目显示 `⚠ 已关闭但未回收`。
- 一个都不占内存：`[plugin] 没有占着内存的插件`：`:999`。

`reload <id>` 被拒的文案：`[plugin] 该插件不允许热重载（{id} 的 plugin.json 里 hotReload 为 false），请重启 ZXMS`：`:621`。`hotReload` 门禁作用于裸 `reload`、`reload <id>` 与 `plugins enable <id>`：`hotReload=false` 时后两者直接拒，裸 `reload` 逐个检查后跳过它并报一条 info：`[plugin] {id} 已跳过重载：hotReload 为 false，不允许热重载`，已运行的实例保持运行；关闭与强制关闭不受限。开关与热重载的两套规则见 [插件运维文档](../plugins/ops.md)。

`plugins disable <id>` 关闭成功后日志写 `物理关闭：包已改名为 .dis`：`:1233`。

<!-- generated from tools/docgen/arch/zxms/05-plugins.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
