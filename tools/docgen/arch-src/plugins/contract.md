---
title: 插件契约参考
description: 契约面全文、语义细则、版本语法、错误码与稳定性。
---

# 插件契约参考

> 这一页是插件的 API 定义、语义细则、版本语法与错误码。
> 想先跑通看 [QUICKSTART.md](quickstart)；写代码看 [AUTHOR.md](author)；字段怎么填看 [MANIFEST.md](manifest)。
> 门禁、依赖图、编译管线、隔离与卸载这些宿主内部机制不在这里，见 [架构 · 服务端插件系统](../zxms/05-plugins.md)。

## 一、契约面全文 {#p-contract-1}

逐字，宿主按这些签名编译，不许增删成员。

```csharp
// ZincXManagerShared/Plugins/IZxmPlugin.cs（编译进契约程序集 ZincXManagerShared.dll）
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

// 旧版路径契约，仍保留；IPluginContext.Data 现在返回 PluginData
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
    PluginData Data { get; }
    PluginLog Logger { get; }
    void Track(IDisposable resource);
    void Log(string message);
}

public interface IPluginService
{
    string PluginId { get; }
    string Invoke(string method, string argsJson);
}
```

> `PluginData`、`PluginLog`、`Map`、`WriteMode` 的源码在 `ZincXManagerServer/Plugins/API/`，由 `ZincXManagerShared.csproj` 用 `Compile Include` 链接编进契约程序集 `ZincXManagerShared.dll`，命名空间 `ZincXManager.PluginApi`。插件只引用契约程序集，不能引用 ZXMS 主程序集。下面是它们的公开签名（`Directory` 参数默认值 `/`，全部可选参数省略时即该默认值）：

```csharp
// ZincXManagerServer/Plugins/API/PluginData.cs
public enum Map { Del, Write }
public enum WriteMode { NewLine, Overwrite, Append, Prepend, Replace }

public sealed class PluginData : IPluginData
{
    public PluginData(string pluginId);          // 只绑定插件 ID，不创建目录
    public string PluginId { get; }
    public string Directory { get; }             // <ZXMS 根>\Data\Plugin\<pluginId>，绝对路径
    public int OldLine { get; }                  // 上次成功写入或删除的最后一行，从 1 起；未写过为 0

    public bool CreateDat(string Name, string Directory = "/");
    public bool CreateFolder(string Name, string Directory = "/");
    public string[] ReadText(string Name, string Directory = "/");
    public string ReadTextLine(string Name, int Line, string Directory = "/");
    public string[] ReadMapGroup(string Name, string GroupName, string Directory = "/");
    public string[] ReadMapValue(string Name, string Key, string Directory = "/");
    public string[] ReadMapKey(string Name, string Value, string Directory = "/");
    public string WriteTextLine(string Name, string Line, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/");
    public string WriteTextReplace(string Name, string SearchText, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/");
    public string WriteTextMultiline(string Name, string Line, string[] WriteText, string Directory = "/");
    public string WriteMap(string Name, Map Map, string? Key, string? Value, string? Group = null,
        string Directory = "/");

    // 静态入口：首参是 pluginId，其余签名与实例方法一样，没有 OldLine
    public static bool CreateDat(string pluginId, string Name, string Directory = "/");
    public static bool CreateFolder(string pluginId, string Name, string Directory = "/");
    public static string[] ReadText(string pluginId, string Name, string Directory = "/");
    public static string ReadTextLine(string pluginId, string Name, int Line, string Directory = "/");
    public static string[] ReadMapGroup(string pluginId, string Name, string GroupName, string Directory = "/");
    public static string[] ReadMapValue(string pluginId, string Name, string Key, string Directory = "/");
    public static string[] ReadMapKey(string pluginId, string Name, string Value, string Directory = "/");
    public static string WriteTextLine(string pluginId, string Name, string Line, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/");
    public static string WriteTextReplace(string pluginId, string Name, string SearchText, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/");
    public static string WriteTextMultiline(string pluginId, string Name, string Line, string[] WriteText, string Directory = "/");
    public static string WriteMap(string pluginId, string Name, Map Map, string? Key, string? Value, string? Group = null,
        string Directory = "/");
}

// ZincXManagerServer/Plugins/API/PluginLog.cs
public sealed class PluginLog : Logger        // Logger 在 ZincXManagerShared.Logging
{
    public PluginLog(string pluginId);        // 只绑定插件 ID，不创建目录
    public string PluginId { get; }
    public new string LogDirectory { get; }   // <ZXMS 根>\logs\plg\<pluginId>
    public string? FilePath { get; }          // 首次写入成功后非 null
    public void Debug(string message, ...);   // 另有 Trace / Info / Warn / Error / Fatal
    public void Write(LogLevel level, string message, ...);
}
```

`Map` 的 `Del` 删除匹配项，`Write` 改写匹配项、找不到时插入。`WriteMode` 五个值见下文「PluginData 写语义」。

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

`ZxmPluginAttribute` 的 `Inherited` 取默认值 `true`，派生类继承该声明。

## 二、语义细则 {#p-contract-2}

### Enter / Exit

| 成员 | 行为 | 出错 |
|---|---|---|
| `Enter(ctx)` | 过完门禁、装配、入口发现、服务标记校验后调一次。返回值就是本包对外的服务，不暴露返回 `null` | 抛 `PluginDependencyException` → `E111`，说明 `依赖 {插件id} 不可用（{Reason}）：{异常消息}`；抛别的 → `E163`，说明 `{异常类型名}: {异常消息}`。两种都落状态「编译失败」，宿主不崩 |
| `Exit()` | 调用顺序：`Exit()` → 入口实例的 `IDisposable.Dispose()` → `Track` 逆序撤销 → 卸装配上下文 | 抛异常只记日志，后面的清理照常走。同一宿主最多真正拆解一次，后来的调用方拿到同一个结论 |

> `IZxmPlugin.Exit` 的接口注释写「宿主撤销完所有 Track 资源后调用一次」，与实现顺序相反，以实现的顺序为准（先 `Exit`）。

### 上下文八成员

| 成员 | 行为 | 出错 / 边界 |
|---|---|---|
| `Self` | `PluginIdentity`，`Id` 取清单 `id`，`DisplayName` 取清单 `name` | 没有 api 世代号，身份里没有版本位 |
| `Require(id)` | 取前置的原始服务 `IPluginService`，永不返回 `null` | 按顺序判定，命中即抛 `PluginDependencyException`，见下表 |
| `Service<T>(id)` | 取前置的强类型代理 | 没打 `[ZxmProxy(id)]` → `NoProxy`；代理转不成 `T` → `ApiMismatch` |
| `Config` | 本插件配置，`Get` / `Set` | 见下条 Config / Data 细则 |
| `Data` | `PluginData` 实例，`Directory` 为 `Data\Plugin\<id>` 的绝对路径；实例方法见「PluginData」 | 构造与首次取值都不建目录；目录由 `CreateDat` 或 `CreateFolder` 按需创建 |
| `Logger` | `PluginLog` 实例，绑定本插件 id | `Info` / `Warn` / `Error` 等写入插件专用日志，见「PluginLog 与 Logger 边界」 |
| `Track(res)` | 登记可撤销副作用，按登记顺序保存、撤销时逆序 | 传 `null` → `ArgumentNullException`；退出已开始后登记 → `InvalidOperationException`：`插件 {id} 已开始退出，不能再登记副作用` |
| `Log(msg)` | 写一行 Info 日志，走 `Logger` 同一个 `PluginLog`；宿主加 `[<id>]` 标签，标签与正文截到合计 500 字，超出再追加 `…`，标签与正文最多 501 字 | `null` 记 `(null)` |

`Require` 的判定顺序（命中即停）：

| 判定 | Reason | 说明文案 |
|---|---|---|
| 宿主已退出 | `Unavailable` | `插件 {本插件id} 已退出，不能再取前置 {前置id}` |
| 未在 requires 声明 | `NotDeclared` | `插件 {本插件id} 没有在 requires 里声明 {前置id}` |
| 无此 id | `NotFound` | `前置插件 {前置id} 不存在` |
| 前置已物理关闭 | `Disabled` | `前置插件 {前置id} 已被物理关闭` |
| 前置被拒或编译失败 | `LoadFailed` | `前置插件 {前置id} 加载失败：{前置状态文案}` |
| 前置没有可用服务 | `Unavailable` | `前置插件 {前置id} 尚未提供可用服务：{前置状态文案}` |

`Cycle` 运行期不会抛出：依赖图先于加载算好，成环的包根本进不来。

### Config / Data

- 一个插件一份 `Config/<id>.ini`，与全局 `config.ini` 共用 `&中文名` 与旧的 `#中文名` 读法，但只认一行一项 `键=值`，没有 `[分组]` 与 `%范围`。中文名只给控制台表格用，不参与取值。
- `Get(key)` 键不存在或配置面不可用时回 `null`，没有默认值概念。
- `Set(key, value)` 的 `value` 是原样文本，不解析、不转义、不套引号；`null` 删除该键；键为空只记日志不写入。
- 写侧拒收「会被当成元数据」的值：以 `&` 或 `%` 开头、含「空格 + `&`」、含「空格 + `%`」、含「空白 + `#` + 汉字」——记一条 Warn 后返回，不抛、不截断、不落盘。键名守卫：含 `=`、首尾空白、以 `#` 或 `;` 开头都拒写。
- 这些字面值照常放行：`50%`、`http://x/?a=1&b=2`、`base #fff`、`main #1`、`#fff #00ff00`。
- 写盘整份重写（先写 `.tmp` 再改名覆盖）；读不出、写不进都只记日志，不抛给插件、不挡启动。
- 插件侧 `Set` 可以新增键；控制台 `config <id>` 只能改已有键。`Data.Directory` 里放什么由插件决定，宿主不扫描、不清理。

### PluginData

`PluginData` 在契约程序集里，命名空间 `ZincXManager.PluginApi`。每个插件的数据目录是 `<ZXMS 根>\Data\Plugin\<PluginId>`，由插件 id 决定，`Directory` 只读，作者不能指定任意路径。

**两种用法**

- 实例：`ctx.Data`（宿主已按本插件 id 构造好，不建目录），或插件自己 `new PluginData(pluginId)`。非静态由插件自己 new，`Directory` 自动为 `Data\Plugin\<pluginId>` 的绝对路径。构造只算路径，不创建目录。
- 静态：`PluginData.ReadText(pluginId, ...)` 等，首参是 `pluginId`，按该 id 定位同一个数据目录。每次调用新建一个内部实例，静态入口之间不共享状态，也没有 `OldLine` 可读。
- `pluginId` 合法性：非空且不全空白；首尾没有空白；不是 `.` 或 `..`；不含路径非法文件名字符、`/`、`\`。实例构造（含 `new PluginLog`）遇到非法 id 抛 `ArgumentException`，消息含 `插件 ID 不能用作目录名。`；静态入口和 `ctx` 不会收到非法 id，静态入口若传入非法 id，返回错误值（字符串入口 `PathOutOfRange`，数组入口 `[PathOutOfRange]`，`bool` 入口 `false`），并在主日志记一条 Error `PathOutOfRange：插件 ID 不能用作目录名`。

**路径参数**

- `Name`：相对数据目录的文件名或相对路径。`Directory`：相对数据目录的子目录，默认 `/` 表示数据目录本身；前导 `/` 或 `\` 会被去掉，`logs` 与 `/logs` 等价。
- `Name` 为空、两者以 `\\` 或 `//` 开头、任一段含 `:` 或文件名非法字符、Windows 下段以 `.` 或空格结尾（`.`、`..` 段本身除外）、解析结果不在传入 `pluginId` 对应的数据目录之下，都算越界，返回 `PathOutOfRange`。
- 写到传入 `pluginId` 对应的数据目录之外（例如用 `..` 上跳）：越界，返回 `PathOutOfRange`。数据目录只按传入的 `pluginId` 定位，API 不校验调用方身份，也不提供跨插件隔离；插件本身是受信任的可执行代码，不要依赖数据 API 作安全边界。

**返回值约定**

- 写入类方法（`Write*`）：成功返回 `"WriteSucceeded"`；失败返回错误码字符串。
- 数组返回的读取方法（`ReadText` / `ReadMapGroup` / `ReadMapValue` / `ReadMapKey`）：成功返回业务数组；失败返回单元素数组 `[错误码]`。`ReadText` 成功返回全部文本行，空文件返回空数组。
- `ReadTextLine`：成功返回该行文本；失败返回错误码字符串。
- `CreateDat` / `CreateFolder`：新建成功 `true`；失败或目标已存在 `false`。
- 路径、读写与语义失败写一条插件日志：默认 Error 级，`LineIsSpace`、`SearchTextNotFound` 为 Warn 级，`CreateDat`/`CreateFolder` 目标已存在为 Info 级；静态入口传非法 pluginId 时记主日志 Error；实例构造非法 id 抛 `ArgumentException`，不记日志。日志文本 `<错误码>：<Name><细节>`。插件日志写不进只告警，不改变返回值，也不抛给插件。

**读取**

| 方法 | 成功返回 | 规则 | 失败 |
|---|---|---|---|
| `ReadText(Name)` | 全部行 `string[]` | 全文件，按 `\r\n`、`\n`、`\r` 切行，返回的行不带换行符 | 文件不在 `[FileNotFound]`；父目录不在 `[DirectoryNotFound]`；读失败 `[ReadFailed]` |
| `ReadTextLine(Name, Line)` | 该行文本 | 行号从 0 起 | 越界 `ValueOutOfRange`；文件不在 `FileNotFound`；父目录不在 `DirectoryNotFound`；读失败 `ReadFailed` |
| `ReadMapGroup(Name, GroupName)` | `[0]` 是组头行 0 基行号，其后是组内原样行 | 只认整行以 `[` 开头、`]` 结尾的组头。组名取 `[ ]` 内两侧去空白，忽略大小写，严格全等；同名多组只取第一个。组内行到下一个组头或文件尾为止，不含下一个组头 | 全文没有任何组头 `[NoIsGroup]`；有组头但无此组 `[GroupNotFound]` |
| `ReadMapValue(Name, Key)` | `[值, 行号]`，行号 0 基 | 只观察 `[..]` 组头与含 `=` 的行，其它行忽略。键是第一个 `=` 之前 `TrimEnd`，值是 `=` 之后 `TrimStart`，其余原样。按键严格全等匹配，区分大小写；重复行只取第一个 | 找不到 `[MapNotFound]` |
| `ReadMapKey(Name, Value)` | `[键, 行号]` | 同上，按值严格全等匹配，区分大小写；只取第一个 | 找不到 `[MapNotFound]` |

**写入**

写操作先把整份文件按 UTF-8 读成行列表（严格解码，非法字节 → 读失败 `ReadFailed`），改完把全文件写回：UTF-8 无 BOM，每行后跟 `Environment.NewLine`，末尾带换行。读出来的行不带换行符，写回时统一成当前系统的换行。

- `WriteTextLine(Name, Line, WriteText, Mode, ContentToReplace = null)`

  | 项 | 规则 |
  |---|---|
  | `Line` | `"up"`、`"down"`（忽略大小写）或正整数（从 1 起）。其它值（`0`、负数、非数字）→ `ValueOutOfRange` |
  | `Mode` | 只能是 `NewLine` / `Overwrite` / `Append` / `Prepend` / `Replace`；其它值 → `ValueOutOfRange`。`Replace` 且 `ContentToReplace` 为 null 或空 → `ContentToReplaceNotFound` |
  | 空文件 | 0 行时不分模式，直接写入 `WriteText` 作为唯一一行 |
  | 定位 | `up` → 第 1 行；`down` → 最后一行；数字 N 大于总行数 → 最后一行 |
  | 空白目标行 | 空串或全空白的行：`Replace` 不改文件，返回 `LineIsSpace` 并记 Warn；其它模式都把该行整行换成 `WriteText` |
  | 非空白目标行 | `NewLine` 插入新行：`up` 插在目标行之前，其余插在目标行之后；`Overwrite` 整行换成 `WriteText`；`Append` 行尾接 `WriteText`；`Prepend` 行首加 `WriteText`；`Replace` 把行内 `ContentToReplace` 的全部匹配换成 `WriteText`（区分大小写；行内没有匹配时不改该行，仍算成功） |

- `WriteTextReplace(Name, SearchText, WriteText, Mode, ContentToReplace = null)`：按原文件快照从头到尾找含 `SearchText` 的行（区分大小写的子串），对每个命中行按上表非空白目标行的规则写入（`NewLine` 固定插在命中行之后）。`SearchText` 为 null 或没有任何行包含 → `SearchTextNotFound` 并记 Warn。命中空白行且模式是 `Replace` → `LineIsSpace`；其它模式整行换成 `WriteText`。
- `WriteTextMultiline(Name, Line, WriteText[])`：`Line` 规则同上表（`up` 插在文件最前，`down` 追加到文件末尾，数字 N 大于总行数追加到文件末尾）。数字 N 指向的现有行是空白行 → 原位替换该行；否则在该行之后插入。`WriteText` 为 null 或空数组 → 无操作成功，返回 `WriteSucceeded`，`OldLine` 不变。数组元素原样写入，不解析其中的换行。
- `WriteMap(Name, Map, Key, Value, Group = null)`

  | 项 | 规则 |
  |---|---|
  | `Map` | 只认 `Map.Write` / `Map.Del`；其它值 → `ValueOutOfRange` |
  | `Key` / `Value` | `Write` 要求两者都非 null，任一侧为 null → `InvalidKeyValue`；`Del` 要求至少一个非 null，两个都为 null → `InvalidKeyValue` |
  | `Group` | `null` 表示整个文件。非 null 时在全文找组：组名去掉 `[ ]` 与两侧空白，忽略大小写，严格全等；找不到 → `GroupNotFound` |
  | 范围 | 整文件：所有行；指定组：该组组头之后到下一个组头或文件尾，不含组头 |
  | `Map.Del` | 在范围内从后往前删所有匹配行。`Key` 非 null 时要求键与 `Key` 严格全等；`Value` 非 null 时要求值与 `Value` 严格全等；两个都给要同时满足。区分大小写。一行都没删到 → `MapNotFound` |
  | `Map.Write` | 在范围内把键与 `Key` 严格全等的所有键值对行改写为 `Key = Value`（等号两侧各一个空格，`Value` 原样写入）。一行都没匹配 → 在范围末尾插入一行 `Key = Value`：指定组时在组尾（下一个组头之前或文件尾），整文件时在文件末尾。区分大小写 |

  键值对只认含 `=` 且不是组头的行；其它行在写和删时都忽略不动。重复的同名键行：`Write` 全部改写；`Del` 按匹配条件全部删除或全部保留。

**OldLine**

- 实例属性，从 1 起，表示物理行号。只有实例有；静态入口没有 `OldLine`。
- 任意写方法成功（`WriteTextLine`、`WriteTextReplace`、`WriteTextMultiline`、`WriteMap`）都更新为本次写入、替换、插入或删除的最后一行；多行删除时取被删行里行号最大的一行。失败或无操作时保持原值；从未成功写过时为 0。
- 多行元素里带原样换行时，物理行号按实际换行累加；`\r\n` 只算一次。

**并发与编码**

- 同一文件路径的所有操作（静态与实例、读、写、创建）在进程内排同一个 FIFO 队列，先来先到，一次只执行一个；不同文件互不阻塞。Windows 下路径比较忽略大小写。
- 读取用严格 UTF-8 解码，非法字节返回读失败（`ReadFailed`，数组入口 `[ReadFailed]`，`ReadTextLine` 返回 `ReadFailed`）。写入一律 UTF-8 无 BOM，整份重写。

### PluginLog 与 Logger 边界

`PluginLog` 从 `Logger`（`ZincXManagerShared.Logging.Logger`）派生，`sealed`，只增加插件 id 的默认输出：目录、文件名前缀与行内标签都带插件 id。

| 入口 | 写什么 | 说明 |
|---|---|---|
| `ctx.Log(msg)` | Info 级一行 | 宿主加 `[<id>]` 标签；标签与正文截到合计 500 字，超出再追加 `…`，标签与正文最多 501 字；`null` 记 `(null)` |
| `ctx.Logger.Info / Warn / Error / Debug / Trace / Fatal(msg)`、`Write(level, msg)` | 指定等级一行 | 同一 `PluginLog` 实例；不截断正文 |
| `new PluginLog(id)` | 同上的实例 API | 构造只绑定 id，不建目录；`FilePath` 在首次写入成功后才有值 |

- 文件路径：`<ZXMS 根>\logs\plg\<PluginId>\<PluginId>-<yyyy-MM-dd_HH-mm-ss>.log`。时间取本进程首次为该插件 id 构造 `PluginLog` 的时刻。同一插件 id 的所有实例（含宿主为它建的、插件自己 new 的）写同一个文件。
- 对照主日志：`<ZXMS 根>\logs\MLog\ZXMS<yyyy-MM-dd_HH-mm-ss>.log`（`ZXMS` 后直接接时间，没有连字符）。插件日志的文件名是把前缀换成 `<PluginId>-`，服务端主日志不带这个连字符。
- 行格式：`[等级] [HH:mm:ss] [类名/线程] [PluginId] 正文`。等级名 `Debug`、`Trace`、`Info`、`Warn`、`Error`、`Fatal`；类名是调用方源文件名去扩展名（`ctx.Logger.Info` 在插件源文件里调用时类名取该插件源文件名，`ctx.Log` 经宿主 `PluginHost.cs` 写出，类名显示 `PluginHost`）；线程是线程名，线程没有名字时写 `T` 加托管线程 ID，主线程名为 `Main`；`[PluginId]` 固定在类名与正文之间。例：`[Info] [03:25:35] [HelloPlugin/Main] [hello] 插件已启动`。
- 首次写入时才创建 `logs\plg\<PluginId>` 目录与文件，写入在按插件 id 共享的锁内以 UTF-8 无 BOM 追加，每行后跟换行。写入失败不抛给插件，`FilePath` 保持 null，首次失败向主日志记一条 Warn `[<PluginId>] 插件日志写入失败，检查目录权限：<消息>`。
- 输出去向：插件日志只进 `logs\plg\<PluginId>\` 下的文件，同时照常输出到控制台，不进主日志。主日志里的 `[plugin] …` 与 `[plugin:{id}] …` 行由宿主写入：注册表、编译器、加载上下文、重载与命令、配置面、数据面旧入口。宿主在 `PluginHost` 里的进入、退出、强关、`Exit` / `Dispose` / 撤销资源抛异常这几类生命周期日志走 `PluginLog`，进插件日志。
- `Logger` 类是 `public`，插件可以继承；但原版静态输出入口（`Logger.Log`、`OpenDefaultLogFile` 等）是 `internal`，只开放给 7 个友元程序集：`ZincXManagerServer`、`ZincXManagerClient`、`ZincXManagerChat`、`ZincXManagerTests`、`ZincXManagerLockProbe`、`ZincXManagerOServer`、`ZincXManagerLicTool`。插件程序集不在友元名单里，调不到这些入口，只能用自己的 `PluginLog` 实例。这是编译期的 API 边界，不是运行时沙箱。

### 四个标注特性

| 特性 | 打在哪 | 参数 | 语义 |
|---|---|---|---|
| `[assembly: Export("ns")]` | 程序集级，可多个 | 命名空间全名，必须是字符串字面量 | 声明本包导出哪个命名空间；导出单位是命名空间不是文件，宿主只按这个标记找契约，不看 `files[]` |
| `[ZxmService("id")]` | 提供方的实现类 | 提供方自己的插件 id | 标记这个类实现了本包导出接口。双向校验：打了标记却没实现任何导出接口、或实现了导出接口却漏打标记，都是 `E145` |
| `[ZxmProxy("id")]` | 消费方的类 | 上游插件 id，可多个 | 生成器只扫打了它的类，里面的 `ctx.Service<T>` 才产代理。漏了照样编译过，运行期抛 `NoProxy` |
| `[ZxmPlugin]` | 入口类 | 无 | 声明「这是入口且有意不 `sealed`」。入口未 sealed 又没打它只记一条 Warn，照常加载 |

## 三、契约面规则 {#p-contract-3}

### 导出标记（E122 六种情形）

| 情形 | 文案 |
|---|---|
| 参数不是字符串字面量 | `导出标记的参数必须是字符串字面量，例如 [assembly: Export("{id}")]` |
| 参数是空串 | `导出标记的命名空间是空串：{标记所在路径}` |
| 第一段不等于插件 id | `导出命名空间 {ns} 必须以插件 id 开头（{插件id}）` |
| 标记的命名空间在包里不存在 | `导出标记 {ns}：包里没有这个命名空间` |
| 只放了契约类型却没打标记 | `decl 里没有任何导出标记：{ns} 里只放了契约类型，缺 [assembly: Export("{ns}")]` |
| 包内一个标记都没有且看不出契约 | 通过，该包没有导出面 |

### 形态白名单（E160）

导出命名空间里只许四种形态：

| 形态 | 允许内容 |
|---|---|
| `interface` | get-only 属性、方法签名、`default` 实现。字段、带 `set` 的属性、事件都不行 |
| `enum` | 任意成员 |
| `sealed class` 或 `sealed record` | 只许只读（`readonly` / `const`）字段与 get/init 自动属性。方法、构造体、静态可变成员都拒 |
| `delegate` | 任意签名 |

判 `E160` 的理由：实现类放进导出命名空间会被注入进每个消费者，各拿一份状态，编译期没有任何报错。

| 情形 | 文案 |
|---|---|
| 接口里有字段 | `导出命名空间 {ns} 里的 {类型}.{字段} 是字段` |
| 接口属性带 set | `导出命名空间 {ns} 里的 {类型}.{属性} 不是 get-only 属性` |
| 接口里有事件 | `导出命名空间 {ns} 里的 {类型}.{事件} 是事件，跨插件不支持…请改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage` |
| 类未 sealed / `record struct` | `导出命名空间 {ns} 里的 {类型} 不是契约类型（未 sealed）。实现请放到不导出的命名空间。` |
| 数据类里有方法 | `导出命名空间 {ns} 里的 {类型}.{方法}() 是方法，实现请放到不导出的命名空间。` |
| 数据类里有构造体 | `导出命名空间 {ns} 里的 {类型} 有构造体，数据契约只许自动属性` |
| 数据类字段非只读 | `导出命名空间 {ns} 里的 {类型}.{字段} 不是只读字段` |
| 数据类属性非自动或带 set | `导出命名空间 {ns} 里的 {类型}.{属性} 不是 get/init 自动属性` |

### 注入与消费

- 宿主按消费者 `requires[]` 的顺序取前置的契约源码，注入每棵消费者语法树；只注入直接前置，不递归。
- 注入前剥掉导出标记，只留导出命名空间；子命名空间不算，未导出的命名空间丢弃；同名 `using` 只注入一份。
- 消费者必须自己写 `using {ns};`，注入不替作者补 using。
- 用了某个前置导出的命名空间却没在 `requires` 声明该前置 → `E161`：`using {ns} 但 requires 里没有 {owner}`。
- 用了前置声明过但没导出的命名空间 → `E160`：`消费者 using 了前置没导出的命名空间 {ns}：契约请放进导出命名空间里`。
- 前置物理关闭时不注入、不编译，目标落状态「等待前置」。

### 生成器约束

- 代理方法返回类型只支持 `void` / `bool` / `string` / `int`；只读属性只支持 `bool` / `string` / `int`。
- 方法参数最多 2 个，且都必须是 `string`。`void` 返回统一写 `"null"`。
- 只读属性走通道键 `get:{属性名}`，与同名方法不会撞键；同一契约里撞键报 `ZXMGEN025`（提供方 `ZXMGEN015`）。
- `Invoke` 的 `default` 分支抛 `MissingMethodException("没有这个方法: " + method)`，宿主侧对应 `E162`。
- 生成不了成员（泛型/静态方法、索引器、未知种类、事件）当场报 `ZXMGEN021`–`ZXMGEN027`，不许静默跳过让消费者去面对 `CS0535`。

## 四、版本范围 {#p-contract-4}

唯一解析器 `VersionRange`，`zxm` 与 `requires[].version` 共用同一套语法，只支持三种写法：

```
0.5.0             精确
>=0.5.0           只有下限
>=0.5.0 <1.0.0    下限 + 上限（上限不含等号）
```

- 不支持的写法：`<`、`>`、`^`、`~`、`*` 开头或含这些字符，一律拒。
- 版本必须是三段整数，逐段数值比较（`0.5.0 < 0.10.0`）。
- 解析失败原样回原文，不猜默认值：`zxm 写法不认识（只支持 0.5.0 / >=0.5.0 / >=0.5.0 <1.0.0）：{原文}`。
- `zxm` 不含宿主版本 → `需要 zxm {原文}，当前 {宿主版本}`。

## 五、错误码表 {#p-contract-5}

22 个常量，与 `PluginErrors.cs` 逐字一致。一个值只许一义，不许新增段。

| 值 | 含义 | 什么时候出 |
|---|---|---|
| `E101` | 包结构坏、编码不对、套了包装目录、zip 损坏、清单声明的文件不在包内 | 读包阶段 |
| `E102` | JSON 语法错、字段集不符、requires 缺必填、files 为空、包内重复条目 | 读清单 |
| `E103` | id 非法、撞内置模块名、同 id 多份全拒（开与关并存也算多份） | 身份检查 |
| `E104` | `zxm` 范围不含当前版本，或 `loader` 不支持 | 清单语义 |
| `E110` | 依赖成环，涉及的插件一个都不加载 | 依赖图 |
| `E111` | 前置不在本次发现结果里；`Enter` 抛 `PluginDependencyException` 也落这一码 | 依赖图 / 进入 |
| `E112` | 前置自身版本不满足 `requires` 的范围；`requires[].version` 语法写错也落这一码（报的是版本不符，不是写法不认识） | 依赖图 |
| `E113` | `requires` 指向自己 | 依赖图 |
| `E114` | `requires` 里重复声明同一前置 | 依赖图 |
| `E122` | 导出标记缺失、命名空间不存在、第一段不等于 id（比对忽略大小写）、参数非字面量 | 契约扫描 |
| `E130` | 编译失败，C# 诊断原样转述并去绝对路径 | 编译 |
| `E141` | 找不到入口；「清单没声明任何 `.cs`」这一支当前不可达（清单层已保证至少 1 项），常量保留 | 入口发现 |
| `E142` | 多于一个 `IZxmPlugin` 实现 | 入口发现 |
| `E143` | 入口无公开无参构造，或本身是程序（`Main` / 顶层语句） | 入口发现 |
| `E144` | `files[]` 把程序集当源码声明，与包内 `lib/` 通道混用 | 编译 |
| `E145` | `[ZxmService]` 与实现不一致（双向） | 服务标记校验 |
| `E146` | 源码里有不会退出的循环 | 死循环扫描 |
| `E160` | 导出命名空间里放了非契约类型，或消费者用了未导出的命名空间 | 契约形状 |
| `E161` | 消费者用了前置导出的命名空间，却没在 `requires` 声明该前置 | 消费检查 |
| `E162` | `Invoke` 抛异常 | 运行期调用 |
| `E163` | `Enter` 抛异常 | 进入 |
| `E164` | `Unload` 后 `IsAlive` 仍为真 | 卸载 |

跨层共用两条文案模板（门 2 与依赖图同源，防两处漂移）：`requires 里不能依赖自己：{0}`、`requires 里重复声明同一个前置：{0}`。

## 六、契约稳定性 {#p-contract-6}

| 想改 | 允许吗 |
|---|---|
| 给 `IPluginContext` 加成员 | 打断性变更，要走能力面流程并在发版说明标注 |
| 给 `PluginApi` 加带默认值的可选特性 | 兼容 |
| 给清单加字段、或给 `requires[]` / `files[]` 加子字段 | 破坏（字段集冻结），必须同时改门 2、文档与全体示例 |
| 加错误码段 | 不许，只能在现有段内加编号 |
| 改状态文案 | 不许（运维文档与用例按逐字断言） |
| 改 `Track` 撤销顺序、改 ALC 委托规则 | 不许（类型身份） |
| 把契约形态检查搬到编译期 | 不许 |
| 重新引入限额、超时、禁用 API 扫描 | 不许 |

## 七、边界与不做的事 {#p-contract-7}

插件系统的取舍按「宿主定规矩、插件只消费」走。落地依赖三层：

1. 装配侧：一个包一个可回收 `AssemblyLoadContext`，入口实例的唯一引用由宿主持有，卸载时先断引用再 `Unload`，回来判有没有残留。
2. 契约侧：契约由导出命名空间描述，标记与形态检查都在加载前做完，不合格的包不进内存。
3. 观测侧：`plugins` 十条命令与 `E101`–`E164` 错误码是唯一入口，没有给插件留诊断后门。

明确不做（每条都要过时再议）：

- 不做 api 世代号与兼容位：只有插件自己的 `version`，`requires` 比的就是它。
- 不做插件侧的能力面：玩家、卡片、命令注册、网络发包、事件总线在 v1 都没有。
- 不做限额、超时、禁用 API 扫描、包大小上限：全部删了，不进任何一道门。
- 不做事件式回调：跨插件只有单向调用通道，事件在门 4 就被拒。
- 不做 `stdout` 当服务：插件数据通过 `Config` 与 `Data` 落地，日志只用 `PluginLog` / `ctx.Log` / `ctx.Logger`，不依赖宿主标准输入输出。

## 八、PluginData 错误码 {#p-contract-8}

| 值 | 等级 | 什么时候出 |
|---|---|---|
| `PathOutOfRange` | Error | 路径参数越界，或静态入口传入非法 pluginId |
| `DirectoryNotFound` | Error | 父目录不存在 |
| `FileNotFound` | Error | 读取的文件不存在 |
| `ReadFailed` | Error | 读失败：IO、权限或非法 UTF-8 字节 |
| `WriteFailed` | Error | 写失败或创建失败（`CreateDat` / `CreateFolder` 返回 `false`） |
| `WriteSucceeded` | — | 写入类方法的成功返回值，不是错误，不写日志 |
| `ValueOutOfRange` | Error | 行号不是正整数且不是 `up` / `down`；`ReadTextLine` 行号越界；`Mode` 或 `Map` 枚举值非法 |
| `ContentToReplaceNotFound` | Error | `Mode` 为 `Replace` 但 `ContentToReplace` 为 null 或空 |
| `LineIsSpace` | Warn | `Replace` 命中的目标行是空白行；文件不改 |
| `SearchTextNotFound` | Warn | `WriteTextReplace` 的 `SearchText` 为 null 或没有任何行包含它 |
| `NoIsGroup` | Error | `ReadMapGroup` 的文件里没有任何 `[..]` 组头 |
| `GroupNotFound` | Error | 指定的组不存在 |
| `MapNotFound` | Error | `ReadMapValue` / `ReadMapKey` 找不到匹配行；`Map.Del` 没删到任何行 |
| `InvalidKeyValue` | Error | `Map.Write` 的 `Key` 或 `Value` 为 null；`Map.Del` 的 `Key` 与 `Value` 都为 null |

「等级」列指写进插件日志的等级；静态入口传入非法 pluginId 时记主日志 Error，不写插件日志；实例构造非法 id 抛 `ArgumentException`，不写日志。创建时目标已存在不是错误码：`CreateDat` / `CreateFolder` 返回 `false`，写一条 Info 级插件日志 `目标已存在：<Name>`。

<!-- generated from docs-internal/plugins/CONTRACT.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
