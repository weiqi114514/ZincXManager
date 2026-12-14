---
title: 插件契约参考
description: 宿主承诺的完整口径：清单字段、五道门、契约形态、注入调用与错误码。
---

# ZXM 插件系统 · 冻结契约（F 版）

> 本文是唯一权威。其余文档与此冲突时，以本文为准。
> 本文每一条都是承诺：改动即破坏兼容，必须有人拍板。
> 事实来源是代码本身：`ZincXManagerShared/Plugins/`（契约源码；命名空间仍是 `ZincXManager.PluginApi`）与 `ZincXManagerServer/Plugins/`（宿主实现）。
> 裁决记录：内部裁决记录（不随文档发布）。裁决与本文冲突时，以裁决为准。 `_qa\` 不入库（`.gitignore:386`），路径仅供本仓读者核对。

## 一、版本与适用范围 {#p-contract-1}

| 项 | 值 | 出处 |
|---|---|---|
| 契约所在工程版本 | `0.5.0` | `ZincXManagerShared.csproj` |
| 服务端版本 | `0.5.0` / 文件版本 `0.5.0.0` | `ZincXManagerServer.csproj` |
| 宿主版本口径 | 程序集版本拼成 `{Major}.{Minor}.{Build}` | `PluginManifest.HostVersion` |
| 加载器版本 | 只有一个，值为 `1` | `PluginGate.LoaderVersion` |
| 目标框架 | `net10.0`（契约所在工程） | `ZincXManagerShared.csproj` |

适用范围：

- 本契约只描述源码插件：包内 `.cs` 由宿主现场编译成内存程序集。
- 包内 `lib/` 下的 `.dll` 是自带库通道：字节进编译引用集（源码可 `using`），运行期由装配上下文按包内字节 `LoadFromStream` 载入，zip 与目录两种形态都支持（`PluginSource.IsLibrary` / `PluginLoadContext.BuildLibMap`）。包内 `lib/` 里与宿主或契约同名的 dll 不生效（宿主优先）：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerShared`、旧契约名 `ZincXManager.PluginApi`（仅用于挡旧插件包 `lib/` 里的副本，新插件不要再用）五名由 `PluginLoadContext.IsHostAssembly` 判定，编译引用集（`PluginCompiler.cs:244`）与运行期 lib 映射（`PluginLoadContext.cs:165`）都跳过，打包时 `_pack\_pack-common.ps1` 的 `New-ZxmsLibSet` 也把 `ZincXManager*` 与 `*.r2r.dll` 从 `lib/` 过滤掉（`_pack-common.ps1:206-212`），滤完不足 150 个 dll 直接抛错（`:213`）。
- 不在本版范围：权限、沙箱、签名、限速、禁用 API 扫描、包体积上限、编译超时、decl 数量与体积限额；能力面（玩家 / 卡片 / 命令 / 网络 / 事件）。
  这些不是「以后补」，是裁决明确不做（`PluginGate` 类注释、`PluginCompiler` 类注释、裁决 64）。

> 能力面：插件编译引用的是整个 `ZincXManagerShared.dll`，但契约承诺面只有 `ZincXManager.PluginApi` 命名空间。`ZincXManagerShared` 的其他公开类型（例如 `ZFile`、`Protocol`、`SessionCrypto`）不属于插件 API，兼容性不保证，插件不应使用。

## 二、术语 {#p-contract-2}

| 词 | 含义 | 代码 |
|---|---|---|
| 包 | `plugins/` 下的一级条目：一个 zip 或一个目录 | `PluginSource` |
| 清单 | 包**根目录**的 `plugin.json`，包内无第二位置 | `PluginSource.TryFindManifest` |
| 契约 | 用 `[assembly: Export("Ns")]` 标记导出的命名空间及其成员 | `ExportAttribute` |
| 导出命名空间 | 被标记的命名空间全名，第一段必须等于插件 id | `DeclContract.CollectExports` |
| 前置 | `requires[]` 里点名依赖的另一个插件 | `PluginRequirement` |
| 消费者 | 在 `requires` 里声明前置、并使用其契约的插件 | `DeclContract.Resolve` |
| 提供方 | 导出契约并为契约实现服务的插件 | `PluginRegistry.VerifyServiceMarkers` |
| 入口 | 实现 `IZxmPlugin` 的那个公开类 | `PluginEntryDiscovery` |
| 装配上下文 | 每个插件一个可回收 `AssemblyLoadContext` | `PluginLoadContext` |

## 三、机制契约（C1–C10） {#p-contract-3}

C1  唯一配置开关是 `fn.plugin`，判据 `!ModuleRegistry.IsDisabled(ModuleIds.FuncPlugin) && !ModuleRegistry.IsHalf(ModuleIds.FuncPlugin)`；`fn.plugin:half` 按不启动处理。
    插件本身不吃任何配置开关。
C2  包发现按需重扫：启动时与每次 `reload` 都枚举一次 `plugins/` 一级条目，跳过以 `.` 开头的名字（`.cache`、`.tools`）；没有监听或轮询文件变化的路径。
    没有手写后缀约定，没有 FileSystemWatcher。发现阶段只认 `.zip` 与目录；开关由 `plugins disable` / `plugins enable` 执行，zip 形态改包名（`.dis` 是产物，不是作者要记的约定），目录形态只记内存态。
C3  绝不持有文件句柄：zip 用 `ZipFile.OpenRead` 加 `using` 一次读完即关；目录在打开时整读进内存（`PluginSource.OpenZip` / `OpenDirectory`）。
C4  全进程只有一份契约类型：`PluginLoadContextCore.Load` 对契约程序集名回 `null`，委托默认上下文；包内 `lib/` 命中时按包内字节 `LoadFromStream` 载入自己那份；与宿主或契约同名的 dll（`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerShared`、旧契约名 `ZincXManager.PluginApi`）不登记进 lib 映射（最后一个是旧契约名，仅用于挡旧插件包 `lib/` 里的副本，新插件不要再用）（`IsHostAssembly` 名单，`BuildLibMap` 在 `PluginLoadContext.cs:165` 跳过），一律用宿主那份；其余一律 `null`。
C5  零执行：门禁、契约形态检查、编译全部先于加载；没有「加载后再校验」的路径（`PluginRegistry.StartAt` 的顺序）。
C6  每个插件一个可回收装配上下文（`new AssemblyLoadContext("plugin:<id>", isCollectible: true)`）。
C7  卸载残留如实显示：`Unload` 后 `IsAlive` 仍为真就落 `Residue` 状态，不假装成功。
C8  跨插件只过字符串通道与 PluginApi 定义的类型：`IPluginService.Invoke(string method, string argsJson)` 进出都是 `string`。
C9  图阶段判定结果只存内存，不得落盘；依赖缺失的临时禁用靠每次启动重算恢复（`DependencyGraph.cs` 文件头注释）。
C10 契约形态只在门 4 判一次，编译期不重复判（`PluginGate.GateContract` 与 `PluginRegistry.RecordContracts` 注释、裁决 67）。

## 四、接口约束（I1–I4） {#p-contract-4}

I1  恰好一个入口，且宿主不接受「程序」：任何时候出现 `Main` 方法或顶层语句，一律按 E143 拒。
I2  跨边界数据不得使用领域类型，也不得要求宿主解释载荷语义。
I3  任何副作用必须经 `ctx.Track` 登记，宿主能单方面全部撤销。
I4  生命周期只有两个动词：一次 `Enter`、一次 `Exit`。没有第三个入口。

推论（来自 I2）：允许 `PluginApi` 命名空间定义的类型、`string`、值类型、契约里声明的 sealed 数据类；
不允许任一方插件自定义类型直传（两个装配上下文没有类型身份）。

## 五、技术前提（P1–P3） {#p-contract-5}

P1  所有插件装配上下文对契约程序集 `ZincXManagerShared` 与旧契约名 `ZincXManager.PluginApi` 的 `Load` 一律返回 `null`（委托默认上下文）。
P2  跨插件只发代理，不发裸实例：调用方拿到的是自己程序集里生成的代理类，背后是宿主包装过的服务句柄。
P3  跨插件调用是同步的：`IPluginService.Invoke` 返回 `string`，没有异步形式。

违反 P1 的后果：各上下文各有一份类型实例，`IZxmPlugin` 强转失败，插件永远进不来。

## 六、契约面全文（逐字，不许增删成员） {#p-contract-6}

```csharp
// ZincXManagerShared/Plugins/IZxmPlugin.cs
public interface IZxmPlugin
{
    IPluginService? Enter(IPluginContext ctx);
    void Exit();
}

public interface IPluginConfig
{
    string? Get(string key);
    void Set(string key, string? value);
}

public interface IPluginData
{
    string Directory { get; }
}

public interface IPluginContext
{
    PluginIdentity Self { get; }
    IPluginService Require(string pluginId);
    T Service<T>(string pluginId) where T : class;
    IPluginConfig Config { get; }
    IPluginData Data { get; }
    void Track(IDisposable resource);
    void Log(string message);
}

public interface IPluginService
{
    string PluginId { get; }
    string Invoke(string method, string argsJson);
}
```

```csharp
// ZincXManagerShared/Plugins/PluginIdentity.cs
public readonly struct PluginIdentity
{
    public string Id { get; }
    public string DisplayName { get; }
    public PluginIdentity(string id, string displayName);
}
```

```csharp
// ZincXManagerShared/Plugins/ZxmAttributes.cs
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ZxmServiceAttribute : Attribute
{
    public ZxmServiceAttribute(string pluginId);
    public string PluginId { get; }
}

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ExportAttribute : Attribute
{
    public ExportAttribute(string @namespace);
    public string Namespace { get; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ZxmProxyAttribute : Attribute
{
    public ZxmProxyAttribute(string pluginId);
    public string PluginId { get; }
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class ZxmPluginAttribute : Attribute
{
}
```

```csharp
// ZincXManagerShared/Plugins/Failures.cs
public enum DependencyFailure
{
    NotDeclared, NotFound, Disabled, LoadFailed, Cycle, ApiMismatch, NoProxy, Unavailable
}

public sealed class PluginDependencyException : Exception
{
    public string PluginId { get; }
    public DependencyFailure Reason { get; }
    public PluginDependencyException(string pluginId, DependencyFailure reason, string message);
    public PluginDependencyException(string pluginId, DependencyFailure reason, string message, Exception innerException);
}
```

说明：`ZxmPluginAttribute` 的 `Inherited` 取默认值 `true`，派生类继承该声明。

## 七、语义细则 {#p-contract-7}

### Enter

- 宿主完成门禁、装配、入口发现、E145 校验后调用一次（`PluginHost.TryEnter`）。
- 返回值就是本插件对外暴露的服务；不对外暴露返回 `null`。
- 抛 `PluginDependencyException` → 错误码 **E111**，说明 `依赖 {插件id} 不可用（{Reason}）：{异常消息}`。
- 抛其它异常 → 错误码 **E163**，说明 `{异常类型名}: {异常消息}`。
- 两种失败都落状态 `CompileFailed`，宿主不崩。

### Exit

- 调用顺序：插件 `Exit()` → 插件自身 `IDisposable.Dispose()` → `Track` 逆序撤销 → 卸装配上下文（`PluginHost.Exit`）。
- `Exit` 抛异常只记日志，继续走 `Dispose` 与卸载。
- 幂等：同一宿主最多真正拆解一次，后来的调用方拿到同一个结论。

> 待对齐：`IZxmPlugin.Exit` 的接口注释写「宿主撤销完所有 Track 资源后调用一次」，与上面的实现顺序相反。
> 以 `PluginHost.Exit` 的实现为准。

### Self

- `PluginIdentity` 两个值由宿主从清单填入：`Id` = 清单 `id`，`DisplayName` = 清单 `name`（`PluginHost` 构造身份时传这两项）。
- 契约面由 `[assembly: Export]` 的命名空间描述，没有 api 世代号，身份里也没有版本位。

### Require(string pluginId)

按顺序判定，命中即抛 `PluginDependencyException`（`PluginHost.Require`）：

| 判定 | Reason | 说明文案 |
|---|---|---|
| 宿主已退出 | `Unavailable` | `插件 {本插件id} 已退出，不能再取前置 {前置id}` |
| 未在 requires 声明 | `NotDeclared` | `插件 {本插件id} 没有在 requires 里声明 {前置id}` |
| 无此 id | `NotFound` | `前置插件 {前置id} 不存在` |
| 前置已物理关闭 | `Disabled` | `前置插件 {前置id} 已被物理关闭` |
| 前置被拒或编译失败 | `LoadFailed` | `前置插件 {前置id} 加载失败：{前置状态文案}` |
| 前置没有可用服务 | `Unavailable` | `前置插件 {前置id} 尚未提供可用服务：{前置状态文案}` |

`Cycle` 在运行期不会抛出：图阶段先于加载，成环的包根本进不来。

### Service&lt;T>(string pluginId)

- 先查代理工厂：键 `pluginId|接口全名`，兼容只写 `pluginId` 的旧键。
- 都没有 → `NoProxy`：`插件 {本插件id} 没有 [ZxmProxy("{前置id}")] 声明，拿不到 {接口名} 的强类型代理`。
- 命中工厂后走 `Require`，再 `factory(service)`；转不成 `T` → `ApiMismatch`：`前置插件 {前置id} 的代理类型与 {接口名} 不符`。

### Track(IDisposable)

- `resource` 为 `null` → `ArgumentNullException`。
- 退出已开始后再登记 → `InvalidOperationException`：`插件 {插件id} 已开始退出，不能再登记副作用`。
- 登记顺序保存，撤销时逆序（`PluginHost.DisposeTrackedResources`）。

### Log(string message)

- 整行形如 `[plugin:{插件id}] {内容}`，`null` 记为 `(null)`。
- 含前缀超过 `PluginHost.LogMaxChars`（500）字符时，截断并追加 `…`。
- 一律走 `Logger.Log(LogLevel.Info, ...)`，不打对话框、不碰控制台。

### Config（`IPluginConfig`）

- 一个插件一份文件 `Config/<插件 id>.ini`，落在宿主目录下（`PluginPaths.ConfigFile`），宿主整份读进内存；同一进程里插件与控制台 `config <id>` 看到同一份（`PluginConfigStore.Stores`）。
- `Get(key)`：键不存在或配置面不可用时回 `null`，没有默认值。
- `Set(key, value)`：`value` 是原样文本，宿主不解析格式、不转义、不套引号，写进文件就是它本身；传 `null` 删除该键；键为空只记日志不写入。
- 文件格式和全局 `config.ini` 共用 `&中文名` 与旧 `#中文名` 的兼容读法，但只认一行一项 `键=值`，没有 `[分组]` 与 `%范围`：值末尾可跟 ` &中文名`（空格 + `&`），中文名只给控制台表格用，不参与取值；`[分组]` 行按「不是键=值」跳过并记 Warn（`PluginConfigStore.cs:328-334`），值的 `%` 范围写法在写侧被拒（`:236-242`）；`#` 或 `;` 开头的整行是注释，空行跳过；读不懂的行记一条 Warn 后跳过。插件侧 `Set` 可以新增键，控制台的 `config <id>` 只能改已有键。`Set` 拒收会被当成元数据的值：以 `&` 或 `%` 开头、含「空格 + `&`」、含「空格 + `%`」、含「空白 + `#` + 汉字」（旧写法 `#中文名` 的形态）时记一条 Warn 后返回，不抛、不截断、不落盘（`PluginConfigStore.ContainsMetadataShape`，`PluginConfigStore.cs:225-245`）；值拒写日志是 `[plugin:<id>] 配置值含 & 或 % 元数据写法，换一个值`。键名另有一道守卫：含 `=`、或首尾空白、或以 `#` / `;` 开头时记 `[plugin:<id>] 配置键不能以 # 或 ; 开头，换一个键名` 或 `配置键不能含 = 或首尾空白，换一个键名`（`PluginConfigStore.TrySet`，`PluginConfigStore.cs:171-181`）；旧写法 `键=值 #中文名` 仍能读回中文名——先认 `&`，没有 `&` 时只看最后一个 `#`，前一位是空白且 `#` 后到行尾至少含一个汉字才切（`ip=1.2.3.4 #IP地址`、`n=1 #QQ号`），`color=base #fff` 的值就是 `base #fff`，纯 ASCII 旧名（`#name`）不认，属有意取舍（`PluginConfigStore.FindChineseName`，`PluginConfigStore.cs:371-388`；旧写法判定在 `FindLegacyHashNameStart`，`:251-266`）。拒写与旧写法都为了同一个结果：这些形态读回时会被当成中文名或范围切开，所以在写入口先拦；读取侧只认「空白 + `#` + 含汉字」，是为了不把 `#fff`、`#1` 这类字面值切坏，写入侧连这种形态也拦。以下字面值照常放行：`50%`、`http://x/?a=1&b=2`、`base #fff`、`main #1`、`#fff #00ff00`。
- 写盘整份重写：先写 `<id>.ini.tmp`，再改名覆盖（`File.Move(overwrite: true)`）；写不进去只记日志并置写封锁，不抛给插件。
- 文件读不出、写不进都只记日志，不抛给插件、不挡启动。

### Data（`IPluginData`）

- `Directory` 是 `Data/plugins/<插件 id>/` 的绝对路径，第一次取值时 `CreateDirectory`；建目录失败只记一条日志，仍把路径给出去。
- 宿主启动时确保 `Data/plugins` 存在，新建时记 `[plugin] 已创建插件数据目录 {绝对路径}`。
- 目录里放什么由插件决定，宿主不扫描、不清理。

### [ZxmPlugin]

- 标记本类是插件入口且有意不 `sealed`。
- 入口类未 `sealed` 且没有该标记时，只记一条 Warn，照常加载：
  `{前缀} 入口 {入口全名} 未 sealed 且没有 [ZxmPlugin] 标记，仍按入口加载`。

### [ZxmService]

- 打在提供方的实现类上，参数是提供方自己的插件 id。
- 双向校验（E145，`PluginRegistry.VerifyServiceMarkers`）：
  打了 `[ZxmService(本包id)]` 却没实现本包任何导出接口 → `{类型全名} 打了 [ZxmService("{id}")] 却没有实现任何导出接口`；
  实现了本包导出接口却漏打标记 → `实现了 {契约全名} 却没有 [ZxmService("{id}")]`。
- 校验发生在实例化之前；不通过就卸掉装配上下文。

### [ZxmProxy]

- 打在消费方的代理类上，参数是上游插件 id。
- 源生成器按该声明产出 `ProxyFactories` 登记项与代理类。

### [Export]

- 只能打在程序集级，参数是字符串字面量的命名空间全名，例如 `[assembly: Export("qqbot")]`。
- 导出单位是命名空间，不是文件；宿主只按这个标记找契约，不看清单里的 `files[]`。
- 一个包可以有多个标记（`AllowMultiple = true`）。

## 八、manifest 规范 {#p-contract-8}

`plugin.json` 必须在包的根目录；包装目录一律不容忍（`PluginSource.TryFindManifest` 的 `清单必须在包的根目录`）。

JSON 样例：

```json
{
  "name": "示例插件",
  "id": "demo",
  "version": "0.1.0",
  "description": "最小可加载的示例",
  "zxm": ">=0.5.0",
  "loader": [1],
  "hotReload": false,
  "requires": [ { "id": "qqbot", "version": ">=0.2.1" } ],
  "files": [ { "path": "src/DemoPlugin.cs", "desc": "入口" } ]
}
```

字段表（9 个，多一个就拒）：

| 字段 | 类型 | 必填 | 约束 |
|---|---|---|---|
| `name` | string | 是 | 长度 1–40 字 |
| `id` | string | 是 | `^[a-z][a-z0-9_]{1,31}$` |
| `version` | string | 是 | `^\d+\.\d+\.\d+$`；插件自身版本号，唯一版本概念 |
| `description` | string | 是 | ≤500 字 |
| `zxm` | string | 是 | 版本范围，见第九节 |
| `loader` | int[] | 是 | 至少有一项等于 `PluginGate.LoaderVersion`（1） |
| `hotReload` | bool | 否 | 缺省 `false` |
| `requires` | object[] | 否 | 每项只许 `{id, version}`，`version` 必填 |
| `files` | object[] | 是 | 每项只许 `{path, desc}`，`path` 必填；至少 1 项 |

补充约定：

- 未知字段一律拒收，顶层、`requires[]`、`files[]` 三处都判。
- JSON 解析不允行尾逗号、不允许注释。
- `files[]` 的顺序就是编译顺序；路径以「清单在包内的目录」为基准，统一用 `/`。
- `files[]` 里写 `.dll` 属通道混用，见第十节 E144。
- `requires[]` 的 `version` 是**对前置自身 `version` 字段**的要求，不是 api 版本。
- `hotReload` 只限制加法（`reload <id>`、`plugins enable`），不限制减法（`plugins disable`）；四处消费者见第十五节：`ReloadOne`（`PluginRegistry.cs:618-623`）、`EnablePlugin`（`:1308-1314`）、`PrintInfo`（`:1088`）、`PrintStatus` 的行尾 ` (不热更)`（`:2623`）。

清单拒收的全部文案（逐字，`PluginManifest.TryParse`）：

| 情形 | 说明 |
|---|---|
| 空文件 | `plugin.json 是空的` |
| JSON 语法错或嵌套超限 | `plugin.json 不是合法 JSON：语法错误或嵌套深度超过上限`，有行号时追加 `（第 {行号} 行）` |
| 顶层不是对象 | `plugin.json 顶层必须是对象` |
| 未知顶层字段 | `不认识的字段：{字段名}` |
| 缺必填字符串 | `缺少必填字段：{字段名}` |
| 字段不是字符串 | `{字段名} 必须是字符串` |
| name 长度越界 | `name 长度必须在 1–40 字（当前 {n} 字）` |
| description 过长 | `description 长度不能超过 500 字（当前 {n} 字）` |
| version 非三段整数 | `version 必须是三段整数：0.3.1（当前 {v}）` |
| loader 非数组 | `loader 必须是数组` |
| loader 元素非整数 | `loader 的元素必须是整数` |
| hotReload 类型错 | `hotReload 必须是 true 或 false` |
| files 非数组 | `files 必须是数组` |
| files 元素非对象 | `files 的元素必须是对象` |
| files 未知字段 | `files 里不认识的字段：{字段名}` |
| files[].desc 非字符串 | `files[].desc 必须是字符串` |
| files 为空 | `files 至少要 1 项` |
| requires 非数组 | `requires 必须是数组` |
| requires 元素非对象 | `requires 的元素必须是对象` |
| requires 未知字段 | `requires 里不认识的字段：{字段名}` |
| requires 缺 version | `requires 缺少必填字段：version` |

## 九、版本范围 {#p-contract-9}

唯一解析器 `VersionRange`，`zxm` 与 `requires[].version` 共用同一套语法。

支持的三种写法：

```
0.5.0             精确
>=0.5.0           只有下限
>=0.5.0 <1.0.0    下限 + 上限（上限不含等号）
```

不支持的写法：`<`、`>`、`^`、`~`、`*` 开头或含这些字符的写法，一律 `IsSupported = false`。

- 版本必须是三段整数，逐段数值比较（`0.5.0 < 0.10.0`）。
- 解析失败时 `Text` 原样返回，不猜默认值：`zxm 写法不认识（只支持 0.5.0 / >=0.5.0 / >=0.5.0 <1.0.0）：{原文}`。
- `zxm` 不含宿主版本 → `需要 zxm {原文}，当前 {宿主版本}`。

## 十、五道门 {#p-contract-10}

顺序固定，任一失败即停该包（`PluginGate.Check`）。门 4 的结果就是契约面的唯一口径，后续不再重扫。门 5 在编译缓存命中前跑，跳过它只能走 `plugins enable <id> -f`。

| 门 | 判据 | 错误码 |
|---|---|---|
| 1 读包 | 能打开 zip 或目录、清单在根目录、源码 UTF-8 无 BOM、包内无重复条目 | E101（重复条目为 E102） |
| 2 清单 | `TryParse` 全过、`zxm` 范围可用且含宿主版本、`loader` 至少一项为 1 | E102 / E104 |
| 3 身份 | `id` 匹配 `^[a-z][a-z0-9_]{1,31}$`，不与已占用的 id 重复 | E103 |
| 4 契约 | 导出标记与契约形态检查，见第十一节 | E122 / E160 |
| 5 死循环 | 源码里有不会退出的循环：`config.ini` 的 `plugin.deadloop` 选档，缺省 `whole`（全文扫），`enter` 档只看 `Enter` 方法体。线程体里的循环两档都不算命中；看不清的线程体在 `whole` 档直接拒（`PluginDeadLoopScan.cs:52-56`），在 `enter` 档只记警告（`:45-51`）。命中的包不编译也不加载（`PluginDeadLoopScan.Scan`）；`plugins enable <id> -f` 跳过这一门（`hotReload` 为 false 时先被拒，见第十五节） | E146 |

门 1 的细节文案（`PluginSource`）：

| 情形 | 错误码 | 说明 |
|---|---|---|
| 路径既不是文件也不是目录 | E101 | `既不是文件也不是目录：{路径}` |
| zip 打不开或解不开 | E101 | `读不到或解不开 zip：{消息}` |
| 单个条目解压失败 | E101 | `{条目名} 解压失败：{消息}` |
| 目录不存在 | E101 | `目录不存在：{路径}` |
| 目录枚举失败 | E101 | `枚举目录失败：{消息}` |
| 目录里某文件读不动 | E101 | `读不到 {相对路径}：{消息}` |
| 包装目录（根上没有 plugin.json） | E101 | `清单必须在包的根目录` |
| 清单带 BOM | E101 | `清单必须是 UTF-8 无 BOM：{路径}` |
| 源码带 BOM | E101 | `源码必须是 UTF-8 无 BOM：{路径}` |
| 不是合法 UTF-8 | E101 | 同上，追加 `（不是合法 UTF-8）` |
| 包内重复条目 | E102 | `包内重复条目：{归一化路径}` |

门 3 的细节文案（`PluginGate.GateIdentity`）：

| 情形 | 说明 |
|---|---|
| id 不匹配正则 | `id 不合法（要求 ^[a-z][a-z0-9_]{1,31}$）：{id}` |
| id 已被占用 | `id 已被占用：{id}` |

## 十一、契约：导出、注入、消费 {#p-contract-11}

### 导出标记

- 契约文件顶部写 `[assembly: Export("Ns")]`，`Ns` 必须是字符串字面量，不能是常量表达式。
- 导出单位是命名空间；一个标记对应一个命名空间全名。
- 命名空间第一段必须等于插件 id（忽略大小写）。

E122 的六种情形（`DeclContract.CollectExports`）：

| 情形 | 说明 |
|---|---|
| 标记参数不是字符串字面量 | `导出标记的参数必须是字符串字面量，例如 [assembly: Export("{id}")]` |
| 标记参数是空串 | `导出标记的命名空间是空串：{标记所在路径}` |
| 第一段不等于插件 id | `导出命名空间 {命名空间} 必须以插件 id 开头（{插件id}）` |
| 标记的命名空间在包里不存在 | `导出标记 {命名空间}：包里没有这个命名空间` |
| 只放了契约类型却没打标记 | `decl 里没有任何导出标记：{命名空间} 里只放了契约类型，缺 [assembly: Export("{命名空间}")]` |
| 包内一个标记都没有且也看不出契约 | 通过，该包没有导出面 |

### 形态白名单（E160）

导出命名空间里只许四形态，其余一律 E160（`DeclContract.CheckExportMembers` / `CheckContractInterface` / `CheckDataBody`）：

| 形态 | 允许内容 |
|---|---|
| `interface` | get-only 属性（探 `get:名` 通道）、方法签名、`default` 实现；字段、带 `set` 的属性、事件都不行（跨插件只有单向通道，无法反向回调，报 E160 并给出改成方法的改法） |
| `enum` | 任意成员 |
| `sealed class` 或 `sealed record` | 只许只读（`readonly` / `const`）字段与 get/init 自动属性；方法、构造体、静态可变成员都拒 |
| `delegate` | 任意签名 |

E160 的文案：

| 情形 | 说明 |
|---|---|
| 接口里有字段 | `导出命名空间 {ns} 里的 {类型}.{字段} 是字段` |
| 接口属性带 set | `导出命名空间 {ns} 里的 {类型}.{属性} 不是 get-only 属性` |
| 接口里有事件 | `导出命名空间 {ns} 里的 {类型}.{事件} 是事件，跨插件不支持。跨插件只有单向调用通道，没有反向回调；请改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage` |
| 类未 sealed | `导出命名空间 {ns} 里的 {类型} 不是契约类型（未 sealed）。实现请放到不导出的命名空间。` |
| record struct | 同上，原因是 `record struct` |
| 数据类里有方法 | `导出命名空间 {ns} 里的 {类型}.{方法}() 是方法，实现请放到不导出的命名空间。` |
| 数据类里有构造体 | `导出命名空间 {ns} 里的 {类型} 有构造体，数据契约只许自动属性` |
| 数据类字段非只读 | `导出命名空间 {ns} 里的 {类型}.{字段} 不是只读字段` |
| 数据类属性非自动或带 set | `导出命名空间 {ns} 里的 {类型}.{属性} 不是 get/init 自动属性` |
| 其它成员 | `导出命名空间 {ns} 里的 {成员种类} 不是契约类型。实现请放到不导出的命名空间。`（`CheckExportMembers`，`DeclContract.cs:794-795`） |
| 接口里出现其它成员 | `导出命名空间 {ns} 里的 {类型} 里有 {成员种类}，接口只许字段以外的契约成员`（`CheckContractInterface`，`DeclContract.cs:840`） |
| 数据类里出现其它成员 | `导出命名空间 {ns} 里的 {类型} 里有 {成员种类}，数据契约只许自动属性与只读字段`（`CheckDataBody`，`DeclContract.cs:883`） |

判 E160 的理由：实现类放进导出命名空间会被注入进每个消费者，各拿一份状态，编译期没有任何报错。

### 注入

- 宿主按消费者 `requires[]` 的顺序取前置的契约源码，注入每棵消费者语法树。
- 只注入**直接前置**，不递归；`requires[]` 就是注入清单。
- 注入前剥掉导出标记，只留导出命名空间；子命名空间不算，未导出的命名空间丢弃。
- 同一条 `using {ns};` 只注入一份（`DeclContract.Resolve` 用 `seenNamespaces` 去重）。
- 编译期再做一次收敛：`PluginCompiler.FilterForExport` 按语法节点裁剪到导出命名空间，整份都不在导出面就跳过该树。
- 前置物理关闭时不注入、不编译，目标落 `WaitingDeps`，文案取自 `PluginState.Describe()`。

### 消费

- 消费者写一个打了 `[ZxmProxy("qqbot")]` 的类，在里面调 `ctx.Service<IQqBot>("qqbot")`，拿到生成器产出的代理。
- 消费者必须自己写 `using {命名空间};`；注入不替作者补 `using`。
- 用到某个前置导出的命名空间却没在 `requires` 声明该前置 → E161：`using {ns} 但 requires 里没有 {owner}`。
- 用了前置声明过但没导出的命名空间 → E160：`消费者 using 了前置没导出的命名空间 {ns}：契约请放进导出命名空间里`。

> 状态说明：E161 与「用了未导出命名空间」的判定实现是 `DeclContract.CheckConsumerUsings`，编译期第 5.1 步由 `PluginCompiler` 调用（`PluginCompiler.cs:205`），只查作者源码树、跳过自己。

### 生成器

三个源生成器在编译管线里跑（`PluginCompiler` 第 6.1 步）：

| 生成器 | 产物 |
|---|---|
| `BootstrapGenerator` | `ZincXManager.PluginApi.Generated.PluginBootstrap`，内含 `ProxyFactories` 字典与 `Register` |
| `ServiceGenerator` | `public sealed class __{类名}Service : IPluginService`，放服务类所在命名空间 |
| `ProxyGenerator` | `internal sealed class {接口名去掉前导 I 加 Proxy} : {接口}`，放接口所在命名空间 |

约束（生成器诊断）：

- 代理方法的返回类型只支持 `void` / `bool` / `string` / `int`；只读属性只支持 `bool` / `string` / `int`。
- 参数最多 2 个，且都必须是 `string`。
- `void` 返回统一写 `"null"`。
- 只读属性走通道键 `get:{属性名}`，与同名方法不可能撞键；同一契约里出现撞键报 `ZXMGEN025`（提供方 `ZXMGEN015`）。
- 服务端 `Invoke` 的 `default` 分支抛 `MissingMethodException("没有这个方法: " + method)`；宿主侧对应错误码 E162。
- 生成器必须覆盖门 4 放行的每一种成员：遇到生成不了的成员（泛型/静态方法、索引器、未知种类、事件）当场报 `ZXMGEN021`–`ZXMGEN027`，**不许静默跳过**让消费者去面对 `CS0535`。事件在门 4 就被 E160 拒，生成器这一侧只是兜底。

## 十二、依赖图 {#p-contract-12}

输入是全部过门清单，输出拓扑序与被拒插件（`DependencyGraph.Build`）。

判定顺序固定：自依赖 → 重复声明 → 缺失 → 范围不相交 → 环 → 级联。

| 情形 | 错误码 | 说明文案（逐字） |
|---|---|---|
| 同一个 id 出现两次 | E103 | `同一个 id 出现两次：{id}` |
| requires 指向自己 | E113 | `requires 里不能依赖自己：{id}` |
| requires 里重复声明同一前置 | E114 | `requires 里重复声明同一个前置：{id}` |
| 前置不在本次发现结果里 | E111 | `缺前置 {id}` |
| 前置版本不满足范围 | E112 | `前置 {前置id} 版本 {前置版本}，要求 {范围}` |
| 成环 | E110 | 见下 |
| 上游已被拒 | 沿用上游错误码 | `上游不可用：{上游id}（{上游错误码}）` |

缺口与范围只报第一个坏掉的前置，不一次列全部。

环的两行文案（`DependencyGraph.RejectRemaining`）：

```
拒绝加载：检测到循环依赖 {路径}
涉及的 {个数} 个插件都不会被加载。请断开其中一条 requires。
```

其中 `{路径}` 形如 `a → b → c → a`，起点取环内字典序最小的 id，`{个数}` 是环上插件数。环内全部成员都落同一条文案。

拓扑排序（`DependencyGraph.Topological`）：Kahn 分层，同层按 id 字典序（`StringComparer.Ordinal`）追加。

级联：一个插件被拒后，依赖它的插件沿 `上游不可用：{id}（{码）}` 逐层扩散，直到不再新增。

判定结果只存内存，不落盘（C9）。

## 十三、编译管线 {#p-contract-13}

十步顺序固定（`PluginCompiler.Compile`）。

| 步 | 动作 | 失败码 |
|---|---|---|
| 0 | 清单路径自校验：`source.ReadText(manifestPath)` 取不到 | E101 `清单路径与包内容不一致：{路径}` |
| 1 | 通道检查：`files[]` 里出现 `.dll` | E144 `清单把程序集 {路径} 当成源码声明，与包内 lib/ 通道混用` |
| 2 | 收集 `files[]` 声明的源码 | E101 `清单里声明的 {路径} 不在包内`；空则 E141 `清单里没有声明任何 .cs 源码` |
| 3 | 算 sourceHash：八段拼 SHA256 —— 源码内容、注入的 decl 文本、包内 `lib/` 每个 dll 的字节哈希、清单原文、契约程序集指纹、`PluginGate.LoaderVersion`、宿主版本、Roslyn 编译器版本（`PluginCompiler.ComputeSourceHash`，段间有显式分隔符） | — |
| 4 | 查缓存 `plugins/.cache/<id>-<hash8>.dll`，命中直接回字节 | — |
| 5 | 每文件一棵语法树，路径用合成名；注入的 decl 每份过 `FilterForExport` | — |
| 5.1 | 消费者 `using` 校验：每个文件过 `DeclContract.CheckConsumerUsings` | E161（`using` 了 `requires` 没声明的命名空间）／E160（形态不符）（`DeclContract.cs:499-547`） |
| 5.5 | 程序形态检查：顶层语句或 `Main` | E143 |
| 6 | 建 `CSharpCompilation`：`plugin.{id}`、Release、确定性、`allowUnsafe: false`；引用 = 全量 TPA（减宿主与契约程序集）+ 契约程序集 + 包内 `lib/*.dll` 的字节 | E130（契约程序集不可用） |
| 6.1 | 驱动三个源生成器 | E130（生成器 Error 折成编译失败） |
| 6.x | 取编译诊断 | E130 |
| 7 | Emit 到内存 | E130 |
| 9 | 写缓存，失败只 Warn，不影响本次结果 | — |
| 10 | 返回程序集字节 | — |

先判通道再收集，避免把程序集当源码读。

细节约定：

- 语法树路径（`SyntheticPath`）：zip 形态 `{id}.zip!{包内路径}`，目录形态 `{id}/!{包内路径}`；注入的契约树固定为 `.../decl.cs`。
- 诊断文案最多列 5 条，超出折叠成一行 `…另有 {n} 条错误未列出`。
- 诊断里的插件根目录替换成 `<plugins>`。
- 框架引用集取运行时全量 TPA（`TRUSTED_PLATFORM_ASSEMBLIES`）减去宿主与契约程序集（`ZincXManagerServer` / `ZincXManagerOServer` / `ZincXManagerClient` / `ZincXManagerShared` / 旧契约名 `ZincXManager.PluginApi`（仅用于挡旧插件包 `lib/` 里的副本，新插件不要再用），名单在 `PluginLoadContext.IsHostAssembly`，`PluginLoadContext.cs:141-147`）；没有白名单，缺项点名后跳过，不阻断编译。发布态优先用 `lib\` 下的框架程序集，但 `lib\System.Runtime.dll` 版本与宿主运行时不符时记 Warn 并回落全量 TPA（`PluginCompiler.BuildFrameworkReferences`，`PluginCompiler.cs:1011`；回落日志在 `:1032`）。排除宿主名是为了不让插件绑到宿主副本导致类型不一致（`PluginLoadContext.IsHostAssembly`，编译侧在 `PluginCompiler.AddLibReferences` 的 `:1039`，跳过的 `continue` 在 `:1043`）。
- 包内 `lib/` 下的 `.dll` 按字节加进同一份引用集（`MetadataReference.CreateFromImage`），所以插件源码能直接 `using` 自带库；路径与源码通道分开登记，`files[]` 里写 `.dll` 会在第 1 步报 E144。与宿主或契约同名的 dll 不加进引用集（`PluginCompiler.cs:244` 用 `PluginLoadContext.IsHostAssembly` 跳过），引用集里只留宿主那份。
- 契约程序集先落到 `plugins/.tools/ZincXManagerShared.dll`，写不进去回落宿主目录；两处都失败才报 E130。
- 没有限额、没有编译超时、没有禁用 API 扫描。

## 十四、生命周期与卸载顺序 {#p-contract-14}

状态枚举 `PluginStateKind`：`Discovered`、`Rejected`、`WaitingDeps`、`Compiling`、`Running`、`Stopped`、`CompileFailed`、`Residue`、`StoppedForced`。

加载流程（`PluginRegistry.StartAt`）：

```
枚举 plugins/ 一级条目
 → 逐包过五道门（失败 MarkRejected）
 → DependencyGraph.Build（被拒落状态）
 → 按拓扑序逐个 Launch
    → DeclContract.Resolve（前置关闭则 WaitingDeps）
    → PluginCompiler.Compile（失败则 CompileFailed）
    → PluginLoadContext.LoadFromBytes
    → PluginEntryDiscovery.Discover（E141 / E142 / E143）
    → VerifyServiceMarkers（E145）
    → Activator.CreateInstance
    → PluginHost.TryEnter（E163 或 E111）
    → Running
```

入口发现（`PluginEntryDiscovery.Discover`）：

| 情形 | 错误码 | 说明 |
|---|---|---|
| 没有类实现 `IZxmPlugin` | E141 | `找不到插件入口：没有任何类实现 IZxmPlugin` |
| 多于一个实现 | E142 | `插件入口不唯一：{类名列表}；一个包只允许一个 IZxmPlugin 实现` |
| 入口非 public 或没有公开无参构造 | E143 | `插件入口不可实例化：{入口全名} 没有公开无参构造` |
| 源码有顶层语句 | E143 | `插件源码不允许顶层语句（{路径}）；入口请写成实现 IZxmPlugin 的类` |
| 源码有 `Main` 方法 | E143 | `插件源码不允许 Main 方法（{路径}）；入口请写成实现 IZxmPlugin 的类` |
| 实例化出来的不是 `IZxmPlugin` | E143 | `入口实例不是 IZxmPlugin：{全名}` |

卸载顺序（不可调换，`PluginHost.Exit`）：

```
① 插件 Exit()                （抛异常只记日志，继续）
② 插件自身 IDisposable.Dispose()（没实现就跳过）
③ Track 逆序 Dispose 全部登记项（一条失败不挡其余）
④ 断开 _service / _dependencies / _proxyFactories，loadContext.Unload()
⑤ 阻塞式 GC 最多十轮：GC.Collect(MaxGeneration, Forced, blocking, compacting) + WaitForPendingFinalizers
   每轮后看 WeakReference.IsAlive；仍为真 → 状态 Residue
```

卸载残留的对外表现：

- 状态 `Residue`，错误码 E164，说明 `内存未释放，重启后彻底卸载`。
- 日志 `[plugin:{id}] 卸载残留：内存未释放，重启后彻底卸载`。
- 清空引用并走 `[MethodImpl(NoInlining)]` 的四个独立栈帧，避免调用方根引用误判残留。

## 十五、命令与状态文案 {#p-contract-15}

### 命令

`PluginRegistry.RegisterCommands` 注册两条，同级：

| 命令 | 行为 |
|---|---|
| `plugins` | 每个插件一行：`[plugin] {id} {版本} {状态文案}`；版本取自清单，未过门禁显示 `-`；`hotReload` 为 false 的行尾追加 ` (不热更)`，读不到清单的不加 |
| `plugins info <id>` | 八项正文：首行 `{清单 name}（{id}）`，`简介` / `版本` / `加载器版本` / `热重载`，随后 `前置` / `后置` / `包含库` 三段；空段打 `无` |
| `plugins mem` | 只列「有宿主」或「装配上下文还活着」的插件：首行 `插件内存`、空行，每行 `  {id}` + 体积，末行 `合计 {体积}`；有上下文但没宿主的行尾多一句 `⚠ 已关闭但未回收`（`ResidueNotice`，`PluginRegistry.cs:50`），运行中但磁盘上已没有包的行尾多一句 `⚠ 磁盘已无此包，实例仍在运行`（`OrphanNotice`，`PluginRegistry.cs:53`），热重载换下的旧实例按残留账目补行、该 id 现在还有运行实例时行尾再带 `（旧实例）`，这类体积同样计入合计；合计里含磁盘已无包的实例时再补一句 `其中 {体积} 属于磁盘已无包的实例`；全都没有时 `[plugin] 没有占着内存的插件` |
| `plugins errors` | 读环形缓冲（最近 20 条），每条四件套：`[{id}] {码} {中文名}`、位置缩两格、源码行缩四格加脱字符、Detail 按行拆每行缩两格；超 20 条时末尾补一句 `（累计 {n} 次失败，这里只列最近 {m} 次）` |
| `plugins disable <id>` | 关：zip 改名为 `{原名}.dis`，目录形态记内存态；卸宿主并沿 `requires` 级联下游 |
| `plugins disable <id> -f` | 同上，宿主走 `ForceExit()`：跳过 `Exit` / `Dispose` / `Track` |
| `plugins enable <id> [-f]` | 开：装回原名、清内存标记、重新过门禁载入，再一次拓扑传播拉起等待中的下游；`-f` 跳过死循环扫描 |
| `reload` | 全量重扫：`Stop(preserveClosed: true)` 后重新发现并加载，收尾 `[plugin] 重扫完成：发现 {n} 个包，运行 {m} 个` |
| `reload <id>` | 只重编重载一个：先重扫磁盘，按拓扑序把该 id 的前置里 `hotReload` 允许、状态是 `待编译` 或在等依赖的那些拉起（`PluginRegistry.cs:592`、`:640-650`），再编后卸；编不过、契约没就绪、新实例造不出来都不动旧实例，失败一律「旧实例继续服役」 |
| `config` | 全局配置模式 |
| `config <插件ID>` | 插件配置模式，操作对象是 `Config/<id>.ini`。表格五列同名，但作用列恒打 `-`、类型按值推断（数字 / 开关 / 字符串）；输入只认 `exitc` 与 `<键名\|中文名> <键值>`，敲命令名回「配置模式下不能用命令 …，先输入 exitc」，未知键回「没有这个配置项」，空值回用法一行；没有只读项、没有空值白名单、没有分组开关门、没有 `%范围` 校验、不脱敏（`ZxmsCommands.cs:409-529`）。id 大小写不敏感，找不到打 `没有这个插件:{id}(输入 plugins 看插件清单)` |

加载器版本取清单 `loader` 数组，整数 N 映射成 `N.0`，多个用 ` / ` 连接。后置段条目尾巴可能带 ` (已禁用)`：该下游状态是 `Stopped`、`StoppedForced`、`WaitingDeps`、`Rejected`、`CompileFailed` 之一就加。

三种特殊输出：

- 模块关闭或半加载：`[plugin] 插件系统未启用（模块 fn.plugin 关闭）`
- 没有包：`[plugin] 没有发现插件`
- 没有失败记录：`[plugin] 没有失败记录`

`plugins` 与 `reload` 都注册在模块判据之外（`Program.cs`），模块关着也能执行，用来告诉服主「不是没有插件，是模块关着」。`hotReload` 只限制加法（`reload <id>`、`plugins enable`），不限制减法（`plugins disable`）。

### 状态文案

| 状态 | 文案（逐字） |
|---|---|
| `Running` | `运行中` |
| `Compiling` | `待编译` |
| `CompileFailed` | `编译失败：{错误码，缺省 E130}` |
| `Rejected` | `未通过检查：{错误码，缺省 E102}` |
| `Stopped` | `已关闭` |
| `StoppedForced` | `已关闭（强制）` |
| `Residue` | `卸载残留（内存未释放，重启后彻底卸载）` |
| `WaitingDeps` | 见下表 |
| 其它 | `待编译` |

`WaitingDeps` 按 `WaitingReason` 分支：

| Reason | 文案（逐字） |
|---|---|
| `MissingUpstream` | `临时禁用：缺前置 {上游id}` |
| `UpstreamClosed` | `临时禁用：上游已关闭 {上游id}` |
| `VersionMismatch` | `临时禁用：前置 {上游id} 版本 {上游版本}，要求 {要求版本}` |
| `UpstreamCompileFailed` | `临时禁用：上游编译失败 {上游id}（E130）` |
| `UpstreamTemporarilyDisabled` | `临时禁用：上游未就绪 {上游id}` |
| `Unspecified` | `临时禁用：上游已关闭 {上游id}` |

「消失了」与「在但不兼容」是天壤之别 —— 不兼容的包必须仍出现在列表里。

### 当前接线状态（如实记录）

| 项 | 状态 |
|---|---|
| `hotReload` 的 `true` / `false` 分支 | 运行期有四处消费者：`ReloadOne` 拒 `reload <id>`、`EnablePlugin` 拒 `plugins enable`、`PrintInfo` 打出 `热重载` 允许 / 不允许、`PrintStatus` 在行尾标 ` (不热更)`（`HotReloadOf` 读不到清单时按允许算，不标）；`plugins disable` 不受限 |
| 文件名开关 | 发现阶段只认 `.zip` 与目录；`.dis` 是 `plugins disable` 的产物，`plugins enable` 负责装回 |
| `PluginRegistry.Stop()` | 由 `reload`（`ReloadAll`）调用；全量重扫走这条路径 |
| `E161` / 消费者 `using` 校验 | 由 `PluginCompiler` 第 5.1 步调用 `DeclContract.CheckConsumerUsings` |
| `E162` | 已在 `PluginHost.ObservedService.Invoke` 产出：捕获异常、记一条诊断再重抛（`ObservedService`，`PluginHost.cs:522-542`） |
| `config <插件ID>` | 已接线：`ZxmsCommands.EnterPluginConfig` 按 id 进插件配置模式；配置模式下的整行由 `CommandHandler.LineInterceptor` 接管（`Program.cs` 接线），不再当命令分发 |

## 十六、错误码表 {#p-contract-16}

22 个常量，与 `PluginErrors.cs` 逐字一致。一个值只许一义，不许新增段。

| 值 | 常量名 | 含义 | 产出点 |
|---|---|---|---|
| E101 | `PackageBroken` | 包结构、编码、包装目录、zip 损坏、清单声明的文件不在包内 | `PluginSource`、`PluginGate.OpenSource`、`PluginCompiler` 第 0、2 步（第 1 步报 E144） |
| E102 | `ManifestInvalid` | JSON 语法、字段集不符、requires 缺必填、files 为空、包内重复条目 | `PluginManifest.TryParse`、`PluginSource.Accept` |
| E103 | `IdInvalid` | id 非法、撞内置、同 id 多份全拒（`PluginRegistry` 发现阶段按 manifest id 分组，开与关并存也算多份） | `PluginGate.GateIdentity`、`DependencyGraph.Build`、`PluginRegistry.cs:1872`（开+关并存）、`:1903`（同 id 多份） |
| E104 | `VersionMismatch` | zxm 范围不含当前版本，或 loader 不支持 | `PluginGate.GateManifest` |
| E110 | `DependencyCycle` | 依赖成环，涉及的插件一个都不加载 | `DependencyGraph.RejectRemaining` |
| E111 | `DependencyMissing` | 前置不在本次发现结果里；`Enter` 抛 `PluginDependencyException` 也落这一码 | `DependencyGraph.RejectBrokenRequirement`、`PluginHost.TryEnter`（`PluginHost.cs:146-156`） |
| E112 | `DependencyRange` | 前置自身版本不满足 requires 的范围 | `DependencyGraph.RejectBrokenRequirement` |
| E113 | `DependencySelf` | requires 指向自己 | `DependencyGraph.RejectSelfOrDuplicate` |
| E114 | `DependencyDuplicate` | requires 里重复声明同一前置 | `DependencyGraph.RejectSelfOrDuplicate` |
| E122 | `DeclApiMismatch` | 导出标记缺失、命名空间不存在、第一段不等于 id、参数非字面量 | `DeclContract.CollectExports` / `WithoutMarkers` / `CheckContractOnly` |
| E130 | `CompileError` | 编译失败，C# 诊断原样转述并去绝对路径 | `PluginCompiler`（诊断、生成器 Error、Emit、取消、契约程序集不可用）、`PluginRegistry.Launch` |
| E141 | `EntryMissing` | 找不到入口，或清单没声明任何 `.cs` | `PluginEntryDiscovery.Discover`、`PluginCompiler.CollectSources` |
| E142 | `EntryMultiple` | 多于一个 `IZxmPlugin` 实现 | `PluginEntryDiscovery.Discover` |
| E143 | `EntryNotConstructible` | 入口无公开无参构造，或本身是程序（`Main` / 顶层语句） | `PluginEntryDiscovery.Discover`、`PluginCompiler.HasProgramShape`、`PluginRegistry.CreateHost` |
| E144 | `ChannelMixed` | `files[]` 把程序集当源码声明，与包内 `lib/` 通道混用 | `PluginCompiler.IsChannelMixed` |
| E145 | `ProxyMismatch` | `[ZxmService]` 与实现不一致（双向） | `PluginRegistry.VerifyServiceMarkers` |
| E146 | `DeadLoop` | 源码里有不会退出的循环（默认全文扫），扫描拒收 | `PluginGate.GateDeadLoop` → `PluginDeadLoopScan.Scan` |
| E160 | `ContractShape` | 导出命名空间里放了非契约类型，或消费者用了未导出的命名空间 | `DeclContract.CheckExportMembers` / `CheckDataBody` / `CheckContractInterface` / `CheckConsumerUsings` |
| E161 | `UsingUndeclared` | 消费者用了前置导出的命名空间，却没在 requires 声明该前置 | `DeclContract.CheckConsumerUsings` |
| E162 | `InvokeFailed` | `Invoke` 抛异常 | `PluginHost.ObservedService.Invoke`（`PluginHost.cs:537` 记诊断） |
| E163 | `EnterFailed` | `Enter` 抛异常 | `PluginHost.TryEnter`、`PluginRegistry.CreateHost` |
| E164 | `UnloadResidue` | `Unload` 后 `IsAlive` 仍为真 | `PluginHost.Exit` |

跨层共用文案模板（门 2 与依赖图同源，防两处漂移）：

| 常量 | 值 |
|---|---|
| `SelfDependencyText` | `requires 里不能依赖自己：{0}` |
| `DuplicateRequiresText` | `requires 里重复声明同一个前置：{0}` |

## 十七、契约的变更流程 {#p-contract-17}

| 想改 | 允许吗 |
|---|---|
| 给 `IPluginContext` 加一个成员 | 打断性变更。必须走能力面三信号，且发版说明中标注 |
| 给 `PluginApi` 加一个可选特性 | 兼容（有默认值） |
| 给 manifest 加字段或给 `requires[]` / `files[]` 加子字段 | 破坏（字段集冻结）。必须同时改门 2、文档与全体示例 |
| 加错误码段 | 不许。只能在现有段内加编号 |
| 改状态文案 | 不许（运维文档与用例按逐字断言） |
| 改 Track 撤销顺序 | 不许（I3） |
| 改 ALC 委托规则（P1） | 不许（类型身份） |
| 把契约形态检查搬到编译期 | 不许（C10，裁决 67） |
| 重新引入任何限额、超时、禁用 API 扫描 | 不许（裁决 64） |

## 十八、已记录的变更 {#p-contract-18}

| 日期 | 变更 | 类型 | 说明 |
|---|---|---|---|
| 2026-11-22 | 新增 `[ZxmPlugin]` 标记特性 | 兼容 | 入口发现用；无参数、不授予能力、不影响 Enter/Exit |
| 2026-11-22 | `ZxmServiceAttribute.PluginId` / `ZxmProxyAttribute.PluginId` 只读属性与公开构造 | 实现必需 | 第六节代码块按签名书写；成员语义不变 |
| 2026-11-22 | 两个特性标 `Inherited = false`（`ZxmProxyAttribute` 另带 `AllowMultiple = true`） | 语义澄清 | 派生类不继承服务/代理声明，避免跨类型串味 |
| 2026-11-25 | F 版：删 Api 与旧声明字段，改 export 标记 + 4 门 + 21 码表 | 破坏 | 见下（现已 5 门 / 22 码：E101–E164，另 2 条为文案模板常量） |
| 2026-11-28 | `IPluginContext` 增 `Config` 与 `Data`；新增 `IPluginConfig` / `IPluginData` | 兼容 | 接口由宿主实现，插件只消费；见下 |
| 2026-11-28 | `PluginIdentity` 去掉 api 世代号字段与三参构造 | 破坏 | 兼容位随 api 世代号一起删；见下 |
| 2026-11-28 | `lib/*.dll` 进编译引用集，运行期按包内字节加载（zip 与目录都支持） | 兼容 | 见下 |
| 2026-11-28 | `config <插件ID>` 从「参数被忽略」改为进插件配置模式 | 兼容 | 见下 |
| 2026-12-11 | 门禁加第 5 道：死循环扫描（E146） | 兼容 | 判据在 `PluginGate.GateDeadLoop`（`PluginGate.cs:241`），扫描器为 `PluginDeadLoopScan`；命中的包不编译、不加载；`plugins enable <id> -f` 是唯一放行方式 |

F 版删掉的内容，逐条列出以便回溯：

- 旧清单的 `api` / `decl` 声明字段与 api 世代号：契约面改由 `[assembly: Export]` 的命名空间描述；`requires[]` 只留 `{id, version}`，`version` 比前置自身版本。
- `ZxmServiceAttribute.Api` 成员：已不存在。
- 八道门 → 四道门；门 6 限额、门 7 files 路径复查、门 8 声明一致全部删除。（现已 5 门 / 22 码：2026-12-11 补门 5 死循环扫描 E146；码表 E101–E164，另 2 条为文案模板常量）
- 错误码 E105（包不安全）、E120（decl 非法）、E121（decl 超限）、E131（超行数）、E132（超时）、E133（通道混用，已并入 E144）、E150–E156（禁用 API 七码）全部删除。
- `Enter` 失败的错误码从 E161 改为 E163；E161 改义为「用了未声明命名空间」。E144 改义为通道混用。E145 改义为双向校验。
- 卸载顺序改为「先 `Exit` 再 `Dispose` 再逆序 Track」，删掉「清空本插件注册的全部命令名」一步。
- 删掉「`HasProgramShape` 禁 Main」的旧说法，改为 E143 的两种文案。

2026-11-28 的变更，逐条：

- `IPluginContext` 加 `Config`（`IPluginConfig`）与 `Data`（`IPluginData`）：插件有自己的一份配置文件 `Config/<id>.ini` 与数据目录 `Data/plugins/<id>/`，语义见第七节。
- `PluginIdentity` 去掉 api 世代号字段：F 版没有 api 世代号，兼容位没有取值来源（`PluginIdentity.cs` 只有 `Id` 与 `DisplayName`）。
- `lib/*.dll`：从「不进编译文件集、只对目录形态生效」改为「字节进编译引用集（源码可 `using`）+ 运行期 `LoadFromStream` 按包内字节加载」，zip 与目录统一（`PluginCompiler` 第 6 步、`PluginLoadContext.BuildLibMap`）。
- `config <插件ID>`：按 id 进插件配置模式，模式内的行由 `CommandHandler.LineInterceptor` 接管。

## 十九、一句话 {#p-contract-19}

> 这 10 条 C + 4 条 I + 3 条 P 是整套系统里唯一不能商量的部分。
> 框架代码写得丑可以重写，契约错了要养两年。

<!-- generated from docs-internal/plugins/CONTRACT.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
