# 第 5 章 插件在哪跑、怎么过门

这一章说清三件事：插件代码在哪里执行、进门前要过哪几道检查、失败时看哪个错误码。

## 5.1 插件在服务端运行，客户端不感知 {#s-5-1}

插件编译进 ZXMS 进程内执行，不单独起进程。插件跑在服务端这一侧，ZXMC 客户端拿不到任何插件信息。

模块 `fn.plugin` 关闭时插件系统完全不启动，判定写在 `ZincXManagerServer\Program.cs:2205-2217`。此时 `plugins` 命令只回一行：

```
[plugin] 插件系统未启用（模块 fn.plugin 关闭）
```

这条文案在 `ZincXManagerServer\Plugins\PluginRegistry.cs:171`（常量为 `:44` 的 `DisabledNotice`）。

列表入口只在服务端控制台。客户端协议里没有插件号段，`ZincXManagerShared\Network\Protocol.cs` 无插件相关常量。插件能力面只有四面，见 `ZincXManagerShared\Plugins\IZxmPlugin.cs:54-56` 的注释原话：「v1 能力面就这四面 —— Self（含 Track）、Log、Config、Data；Require / Service 是依赖取用通道，不另开面」。

### 包形态

| 形态 | 判据 | 说明 |
|---|---|---|
| 目录 | `plugins\<id>\plugin.json` | 与 zip 同名时目录优先 |
| zip | `plugins\<id>.zip` | 包根必须有 `plugin.json` |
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
| `plugins\.cache` | 编译产物，用于加速下次启动（`PluginCompiler.cs:171`） | 不影响本次结果（`:526`） |
| `plugins\.tools` | 契约程序集副本，供编译期引用（`:885`） | 回落宿主目录（`:892` 记告警）；两处都失败才报「契约程序集不可用」（`:899`） |

启动时预编译并发 4 个：`PluginRegistry.cs:47`（`WarmupWorkers=4`）、`:270-311`。

## 5.4 加载与隔离 {#s-5-4}

每个插件一个加载上下文，`isCollectible: true`：`PluginLoadContext.cs:187`。这样卸得掉。

`Load()` 契约走三路判定，顺序固定：`PluginLoadContext.cs:201-219`。

1. 契约程序集名 → 回 `null`，由宿主提供唯一一份。
2. 包内 `lib\` 有同名 → 用 `LoadFromStream` 载自己的那份。
3. 其余 → 回 `null`，交回默认上下文。

`lib\` 的名字表不区分大小写，同名取第一份：`:157-173`（同名取先 `:168-169`）。

进入流程在 `PluginHost.cs:124-172`：建实例、找入口、调 `Enter(ctx)`。成功后状态 `Running`，并写一行 `[plugin:{id}] 已进入`。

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

对外只有五个类型，全在 `ZincXManagerShared\Plugins\IZxmPlugin.cs`。

| 类型 | 成员 | 用途 | 行 |
|---|---|---|---|
| `IZxmPlugin` | `Enter(IPluginContext)` / `Exit()` | 插件唯一入口，`Exit` 不许抛异常 | `:16`、`:21` |
| `IPluginContext` | `Self` / `Require` / `Service<T>` / `Config` / `Data` / `Track` / `Log` | 宿主交给插件的全部能力 | `:59-98` |
| `IPluginConfig` | `Get` / `Set` | 读写 `Config\<id>.ini` | `:30-41` |
| `IPluginData` | `Directory` | 私有数据目录 | `:46-50` |
| `IPluginService` | `PluginId` / `Invoke` | 调前置插件的方法 | `:104-116` |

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
| `plugins\` | 包（zip 或目录），`.dis` 为关闭态 | `PluginRegistry.cs:26`、`:154` |
| `plugins\.cache` | 编译产物 | `PluginCompiler.cs:171` |
| `plugins\.tools` | 契约程序集副本 | `PluginCompiler.cs:885` |
| `Config\<id>.ini` | 插件配置，一行 `键=值` | `PluginDataStore.cs:24-25` |
| `Data\plugins\<id>\` | 插件私有数据 | `PluginDataStore.cs:20`、`:29` |

`Config\<id>.ini` 的读写规则：

- 一行 `键=值`，值后可跟 ` &中文名`，只用于控制台表格显示；旧写法 ` #中文名` 仍兼容读取。
- 文本原样存取，宿主不解析值：`IZxmPlugin.cs:25-28`。
- 插件 id 先校验再拼路径，防止越界：`PluginDataStore.cs:37-66`。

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
