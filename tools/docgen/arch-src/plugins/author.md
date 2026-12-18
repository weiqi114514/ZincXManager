---
title: 写代码
description: 入口类与生命周期、上下文、配置与数据、对外提供服务、依赖别人、打包分发。
---

# 写代码

> 这一页讲插件里那几行 C# 怎么写：入口类、上下文、配置与数据、对外提供服务、依赖别人、打包。
> 清单字段见 [MANIFEST.md](manifest)；先跑通第一个插件见 [QUICKSTART.md](quickstart)。

## 一、入口类与生命周期 {#p-author-1}

入口类实现 `IZxmPlugin`，只有两个方法：

```csharp
public interface IZxmPlugin
{
    IPluginService? Enter(IPluginContext ctx);
    void Exit();
}
```

一个包只许一个公开入口类（多一个报 `E142`），必须 public、有公开无参构造、不许带 `Main` 或顶层语句（否则 `E143`）。`Enter` 返回值是本包对外的服务，不暴露就返回 `null`。

宿主按这个顺序调它：

1. 过静态检查、排依赖图，通过后编译。
2. 找入口类，建一个可回收的 `AssemblyLoadContext`，做服务标记校验，构造入口实例。
3. 调 `Enter`。
4. 卸载时依次：`Exit()`、入口实例的 `Dispose()`、`Track` 登记的资源按逆序撤销、`Unload`，最后判内存有没有真的回收。

自己 new 的线程、定时器、文件句柄都交给 `Track`：

```csharp
using System.Threading;        // CancellationTokenSource
using ZincXManager.PluginApi;  // IZxmPlugin、IPluginContext、IPluginService

namespace HelloApp;

public sealed class HelloPlugin : IZxmPlugin
{
    public IPluginService? Enter(IPluginContext ctx)
    {
        var stop = new CancellationTokenSource();
        ctx.Track(stop);           // 退出时宿主替本包撤销
        ctx.Log("hello world");
        return null;
    }

    public void Exit()
    {
    }
}
```

出错落在哪：

- `Enter` 抛 `PluginDependencyException` → 码 `E111`，状态「编译失败」。
- `Enter` 抛别的异常 → 码 `E163`，说明里带异常类型与消息。
- `Exit`、`Dispose`、单条 `Track` 抛异常 → 只记一条 Error，后面的清理照常走。
- 卸载后内存没回收 → 码 `E164`，状态「卸载残留」。

进入失败不牵连上游：上游照样运行，只有本包停在「编译失败」。

## 二、上下文能做什么 {#p-author-2}

`IPluginContext` 一共八个成员：

| 成员 | 用途 |
|---|---|
| `Self` | 读本插件身份 `PluginIdentity`，属性 `Id` 与 `DisplayName` |
| `Log(message)` | 写一行 Info 日志到插件专用日志，宿主加 `[<id>]` 标签；标签与正文截到合计 500 字，超出再追加 `…`，标签与正文最多 501 字 |
| `Logger` | `PluginLog` 实例，绑定本插件 id，可调 `Info` / `Warn` / `Error` / `Debug` / `Trace` / `Fatal` / `Write`，写同一份插件日志 |
| `Config` | 本插件配置 `Get(key)` / `Set(key, value)`，落在 `Config/<id>.ini` |
| `Data` | `PluginData` 实例，`Directory` 是本插件数据目录 `Data\Plugin\<id>` 的绝对路径；读写方法见第三节 |
| `Require(id)` | 取前置的原始服务 `IPluginService`，未声明或不可用抛异常，永不返回 null |
| `Service<T>(id)` | 取前置的强类型代理，调用方类上必须有 `[ZxmProxy(id)]` |
| `Track(resource)` | 登记可撤销副作用，退出时逆序 `Dispose` |

`ctx` 只在 `Enter` 里给一次，没有第二个入口能拿到。`Self`、`Log`、`Logger`、`Config`、`Data` 是能力面，`Require` / `Service<T>` 是依赖取用通道、不另开一面。

v1 没有玩家、卡片、命令注册、网络发包、事件总线这些接口。

## 三、配置与数据 {#p-author-3}

```csharp
using ZincXManager.PluginApi; // IZxmPlugin、IPluginContext、IPluginConfig、PluginData、PluginLog、WriteMode、Map

namespace HelloApp;

public sealed class HelloPlugin : IZxmPlugin
{
    private IPluginConfig? _config;

    public IPluginService? Enter(IPluginContext ctx)
    {
        _config = ctx.Config;
        string? greeting = _config.Get("greeting");  // 键不存在返回 null
        _config.Set("greeting", "你好");              // 值是原样文本，不转义
        ctx.Log("旧值：" + (greeting ?? "还没有"));   // 进 logs\plg\hello\hello-*.log
        ctx.Logger.Warn("配置已改写");                 // 同一份插件日志，Warn 级

        // ctx.Data 是 PluginData 实例，目录由宿主按插件 id 自动生成
        ctx.Data.CreateFolder("logs");                // Data\Plugin\hello\logs
        ctx.Data.CreateDat("notes.txt");              // Data\Plugin\hello\notes.txt
        string[] notes = ctx.Data.ReadText("notes.txt");
        ctx.Data.WriteTextLine("notes.txt", "down", "hello", WriteMode.NewLine);
        int line = ctx.Data.OldLine;                  // 刚写入的行号，从 1 起

        // 非静态：插件自己 new，目录仍按插件 id 自动生成
        var data = new PluginData("hello");           // Directory = <ZXMS 根>\Data\Plugin\hello
        data.CreateDat("settings.txt");
        data.WriteMap("settings.txt", Map.Write, "lang", "zh");

        // 静态入口：首参是插件 id，没有 OldLine
        string[] lines = PluginData.ReadText("hello", "notes.txt");

        // 插件日志器：与 ctx.Logger 绑同一个 id，写同一份文件
        var log = new PluginLog("hello");
        log.Info("已启动");
        return null;
    }

    public void Exit() => _config = null;
}
```

配置文件的规则：

1. 位置 `Config/<id>.ini`，与全局 `config.ini` 同形：一行一条 `键=值`，值后面可以跟 ` &中文名`，中文名只用于控制台表格显示。
2. 键名随插件定，中文也行。`Set(key, null)` 删除该键，没有默认值概念。
3. 插件 ini 不认 `config.ini` 的 `[分组]` 与 `%范围` 写法：`[分组]` 行按「不是键=值」跳过并记一条 Warn；`#list`、`#list <分组名>`、`#help`、`#grouplist` 只在正常命令模式与全局配置模式有，插件配置模式里没有（`#` 开头的行按未知配置项提示）。
4. 控制台 `config <id>` 能看能改已有的键，不能新增也不能删；插件侧 `Set` 可以新增。
5. 值会被当成元数据的写法一律不收：以 `&` 或 `%` 开头、含「空格 + `&`」、含「空格 + `%`」、含「空白 + `#` + 汉字」——记一条 Warn 后丢弃，不抛、不截断、不落盘。键名另有一道守卫：含 `=`、首尾是空白、以 `#` 或 `;` 开头都拒写。
6. 读不懂的行跳过并记 Warn，空行与 `#` / `;` 开头的注释行不算配置项，同一个键写多次按最后一行算。文件坏了不挡启动。旧写法 `键=值 #中文名` 仍能读回中文名。

### 数据：PluginData

- 目录：`<ZXMS 根>\Data\Plugin\<id>`，由插件 id 自动生成，作者不能设定。插件包放 `<ZXMS 根>\Plugin\<id>`，插件数据放 `<ZXMS 根>\Data\Plugin\<id>`，两处分开。
- 启动时宿主只保证 `Data\Plugin` 根目录存在；`Data\Plugin\<id>` 由插件自己在第一次 `CreateDat` 或 `CreateFolder` 时创建。构造 `PluginData` 只算路径，不建目录。
- 两种用法：`ctx.Data` 或 `new PluginData("hello")`；静态入口形如 `PluginData.ReadText("hello", "notes.txt")`，首参是 pluginId。静态入口没有 `OldLine`。
- 数据目录只按传入的 `pluginId` 定位，API 不校验调用方身份，也不提供跨插件隔离：`new PluginData("other_plugin")` 或静态入口传别的合法 id，都会直接定位到该 id 的数据目录。插件本身是受信任的可执行代码，不要依赖数据 API 作安全边界；`ctx.Data` 由宿主按本插件 id 构造。
- 读写都要求文件已存在：读取缺文件返回 `FileNotFound`，父目录不存在返回 `DirectoryNotFound`；写方法不会顺手建文件，先 `CreateDat`。`CreateDat` 返回 `true` 表示新建成功，目标已存在返回 `false`。
- 返回约定：`Write*` 成功返回 `"WriteSucceeded"`，失败返回错误码；数组返回接口失败时是单元素数组 `[错误码]`；`ReadTextLine` 失败返回错误码字符串；`Create*` 返回 `bool`。
- 常用方法：`ReadText(Name)` 读全部行；`ReadTextLine(Name, Line)` 按 0 基行号读一行；`WriteTextLine(Name, Line, WriteText, Mode[, ContentToReplace])` 按 `up` / `down` / 正整数行号写一行，五种模式 `NewLine`、`Overwrite`、`Append`、`Prepend`、`Replace`；`WriteTextReplace` 按子串改全部命中行；`WriteTextMultiline` 插多行；`ReadMapGroup` / `ReadMapValue` / `ReadMapKey` / `WriteMap` 处理 `[组]` 与 `键=值` 文件。完整规则、错误码与 `OldLine` 语义见 [CONTRACT.md](contract) 的「PluginData」与「PluginData 错误码」。
- 同一文件的所有操作按调用先后排队，先来先到；不同文件互不阻塞。读写用严格 UTF-8：读到非法字节返回 `ReadFailed`，写入一律 UTF-8 无 BOM。

```csharp
ctx.Data.CreateDat("settings.txt");
ctx.Data.WriteMap("settings.txt", Map.Write, "lang", "zh");   // 成功 "WriteSucceeded"
string[] hit = ctx.Data.ReadMapValue("settings.txt", "lang"); // ["zh", "0"]：值 + 0 基行号
string[] miss = ctx.Data.ReadMapValue("settings.txt", "nope"); // ["MapNotFound"]
ctx.Data.WriteMap("settings.txt", Map.Del, "lang", null);      // 按键删；没删到返回 "MapNotFound"
```

### 日志：PluginLog

- 插件日志固定写 `<ZXMS 根>\logs\plg\<PluginId>\<PluginId>-<yyyy-MM-dd_HH-mm-ss>.log`。命名规则与服务端主日志 `logs\MLog\ZXMS<yyyy-MM-dd_HH-mm-ss>.log` 一样：把前缀换成 `<PluginId>-`；主日志的 `ZXMS` 后面没有连字符，插件日志的 `<PluginId>` 后面有连字符。
- 一个插件 id 一份文件：同一进程里该 id 的所有 `PluginLog` 实例、`ctx.Logger`、`ctx.Log` 与 `PluginData` 内部错误日志都写同一个文件。时间戳取本进程首次构造该 id 的日志器时刻；首次写入时才建目录和文件。
- 行格式：`[Info] [03:25:35] [HelloPlugin/Main] [hello] 已启动`。顺序是等级、时分秒、调用方类名/线程、插件标签、正文。等级名 `Debug`、`Trace`、`Info`、`Warn`、`Error`、`Fatal`。类名取调用方源文件名去扩展名：插件源文件里调 `ctx.Logger.Info` 显示该源文件名；`ctx.Log` 经宿主 `PluginHost.cs` 写出，类名显示 `PluginHost`。线程有名字显示名字（主线程为 `Main`），没有名字显示 `T` 加托管线程 ID。
- `ctx.Log(msg)` 写 Info 级，带 `[<id>]` 标签；标签与正文截到合计 500 字，超出再追加 `…`，标签与正文最多 501 字；`ctx.Logger.Info/Warn/Error/Debug/Trace/Fatal/Write` 写同一文件，不截断。
- `PluginLog` 派生自 `Logger`，只增加插件 id 这一层默认输出：目录、文件名前缀、行内标签都带 id。原版 `Logger.Log`、`Logger.OpenDefaultLogFile` 等静态输出入口是 `internal`，只开放给宿主自己的 7 个程序集，插件代码调不到；插件要写日志用 `ctx.Logger`、`ctx.Log` 或 `new PluginLog(id)`。
- 插件日志不进主日志 `logs\MLog\ZXMS*.log`。主日志里的 `[plugin] …`、`[plugin:<id>] …` 行是宿主注册表、编译器、命令与配置面写的。
- 写日志不抛异常：目录建不了或文件写不进时，这一行丢弃，首次失败在主日志记一条 Warn。

## 四、对外提供服务 {#p-author-4}

一个包要能被别人 `ctx.Service<T>("你的id")` 拿到，需要三样：契约文件（打导出标记）、实现类（打服务标记）、入口返回包装。

### 1. 写契约并打导出标记

`contracts/IGreeter.decl.cs`：

```csharp
[assembly: ZincXManager.PluginApi.Export("greeter")]

namespace greeter; // 首段必须等于插件 id

public interface IGreeter
{
    string Name { get; }

    string Hello(string who);
}
```

- 导出标记是程序集级的，写在包内任意 `.cs` 都行，一个包可以打多个。
- 导出单位是命名空间，标记里写命名空间全名；第一段必须等于插件 `id`，比较忽略大小写（`qqbot` 写 `QqBot` 能过），不符报 `E122`。
- 导出命名空间里只许五种类型：`interface`、`enum`、`delegate`、`sealed` 的 class（纯数据）、`sealed` 的 record（纯数据）。`struct`、未 `sealed` 的 class、普通 record 全报 `E160`。
- 接口里允许方法（可以带 default 实现），不许字段、不许可写属性、不许事件。事件报 `E160`——跨插件只有单向调用通道，要回调就由提供方收回调、消费者自己轮询。
- 形状上限：方法参数最多 2 个且都是 `string`；返回只许 `void`、`bool`、`string`、`int`；属性只许 `bool`、`string`、`int` 且只有 get。越界编译失败，落 `E130`。
- 用到 `Action<>`、`List<>` 这类 System 类型要自己写 `using System;`、`using System.Collections.Generic;`，宿主只注入导出命名空间的成员，不注入全局 using。

### 2. 写实现类与入口

`src/Greeter.cs`：

```csharp
using ZincXManager.PluginApi; // IZxmPlugin、IPluginContext、IPluginService、ZxmService
using greeter;                // IGreeter：契约在导出命名空间里

namespace greeter.impl;       // 实现放不导出的命名空间

[ZxmService("greeter")]
public sealed class GreeterImpl : IGreeter
{
    private int _calls;

    public string Name => "greeter";

    public string Hello(string who) => "你好 " + who + "，第 " + ++_calls + " 次调用";
}

public sealed class GreeterPlugin : IZxmPlugin
{
    public IPluginService? Enter(IPluginContext ctx)
    {
        ctx.Log("问候服务就绪");
        return new __GreeterImplService(new GreeterImpl());
    }

    public void Exit()
    {
    }
}
```

包装类名不是手写：`__` + 实现类名 + `Service`，由生成器产出，落在实现类自己的命名空间里，所以 `Enter` 里直接 new 就行。实现类必须有公开无参构造，缺了报 `ZXMGEN011`。

一个前置服务一份包装，下游多次调用命中同一个实现实例，所以上面的 `_calls` 会从 1 涨到 2。

### 3. 写错会看到什么

| 写法 | 结果 |
|---|---|
| 实现类放进导出命名空间 | `E160` 导出命名空间 X 里的 Y 不是契约类型（未 sealed）。实现请放到不导出的命名空间。 |
| 打了 `[ZxmService]` 却没实现任何导出接口 | `E145` 打了 `[ZxmService("greeter")]` 却没有实现任何导出接口 |
| 实现了导出接口却没打标记 | `E145` 实现了 `greeter.IGreeter` 却没有 `[ZxmService("greeter")]` |
| 两边都对但 `Enter` 返回 `null` | 不拦，下游进入时报 `E111` |

## 五、依赖别的插件 {#p-author-5}

三步缺一不可：清单写 `requires`、源码自己写 `using`、调用 `ctx.Service<T>` 的类打 `[ZxmProxy]`。

清单：

```json
"requires": [ { "id": "greeter", "version": ">=1.0.0" } ]
```

消费方源码：

```csharp
using ZincXManager.PluginApi; // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
using greeter;                // IGreeter：契约来自前置插件

namespace welcome;

[ZxmProxy("greeter")]
public sealed class WelcomePlugin : IZxmPlugin
{
    public IPluginService? Enter(IPluginContext ctx)
    {
        IGreeter greeter = ctx.Service<IGreeter>("greeter");
        ctx.Log(greeter.Hello("ZXM"));
        return null;
    }

    public void Exit()
    {
    }
}
```

- `using greeter;` 必须自己写，宿主不替作者补 using；也不要自己复制一份 `IGreeter`，同名接口会撞 `CS0101`。
- `[ZxmProxy("greeter")]` 不是装饰：生成器只扫打了它的类，里面的 `ctx.Service<T>` 才产代理。漏了照样编译过，运行期抛 `NoProxy`。
- `ctx.Service<T>` 永不返回 null，别判 null——那是永远不会触发的死代码。拿不到就抛 `PluginDependencyException`，宿主记 `E111`。
- 也能取原始服务：`ctx.Require("greeter")` 给 `IPluginService`，自己按方法名调 `Invoke(method, argsJson)`，参数是 JSON 数组，无参传空串或 `"{}"`。

`DependencyFailure` 的八种原因：`NotDeclared`（`requires` 没声明）、`NotFound`（没这个前置）、`Disabled`（上游已关闭）、`LoadFailed`（上游编译失败）、`Unavailable`（上游在跑却没交服务）、`NoProxy`（自己没打 `[ZxmProxy]`）、`ApiMismatch`（拿到的不是要的类型）、`Cycle`（防御用，v1 运行期不成环）。

三种实际会出现的错：

```
[plugin:welcome] 编译失败 E161：using greeter 但 requires 里没有 greeter
[plugin:welcome] 编译失败 E160：消费者 using 了前置没导出的命名空间 greeter.impl：契约请放进导出命名空间里
[plugin:welcome] Enter 失败：依赖 greeter 不可用（NoProxy）：插件 welcome 没有 [ZxmProxy("greeter")] 声明，拿不到 IGreeter 的强类型代理
```

## 六、不能做的 {#p-author-6}

- 不要写 `Main` 方法和顶层语句（`E143`）；一个包不许放两个 `IZxmPlugin` 实现（`E142`）。
- 不要在导出命名空间里放实现类（`E160`）；不要把领域类型跨插件传，跨边界只过 `string`。
- 不要用 `async` / `Task` 跨宿主边界：`Invoke` 是同步调用，挂起的续体会钉住装配上下文。
- 不要自己起不受 `Track` 管的线程或定时器，卸载时收不住就是残留（`E164`）。
- 不要取玩家、卡片、命令、网络、事件——v1 没有这些能力面。

引用集是运行时全量程序集减去宿主与契约这些名字：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerChat`、`ZincXManagerTests`、`ZincXManagerLockProbe`、`ZincXManagerLicTool`、`ZincXManagerShared`（契约程序集），以及旧契约名 `ZincXManager.PluginApi`。`System.IO`、`System.Text.Json` 等 BCL 都能直接用。第三方库走包内 `lib/`（见下一节）。`ZFile` 可用（`ZincXManagerShared.FileIO.ZFile`），能读写任意路径，宿主不拦。

## 七、打包、开关与分发 {#p-author-7}

1. zip 形态：`plugin.json` 在压缩包最外层，不许套目录，扩展名必须是 `.zip`。
2. 目录形态：目录名随意，`plugin.json` 在目录里。开发期用这个形态，改完源码敲 `reload <id>`。
3. 自带库：`.dll` 放包内 `lib/`，源码可以直接 `using`，运行期按包内那份字节载入。zip 与目录两种形态都支持。
4. `lib/` 里与宿主同名的 dll 不生效（宿主优先）：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerChat`、`ZincXManagerTests`、`ZincXManagerLockProbe`、`ZincXManagerLicTool`、`ZincXManagerShared` 契约程序集与旧契约名 `ZincXManager.PluginApi`（只用来挡旧包，新插件不要再用）。插件只能引用契约程序集 `ZincXManagerShared.dll`，它由 `ZincXManagerServer\Plugins\API\` 下的源码链接编入。
5. 把 `.dll` 写进 `files[]` 报 `E144`：源码走 `files[]`，程序集走 `lib/`，两条通道不混用。
6. 同 id 多份一律全拒（`E103` 并点名每一份），不管 zip 还是目录。备份包别长期和正式包并排放在 `Plugin/`。
7. 关闭用 `plugins disable <id>`：zip 改名为 `<原名>.dis` 并当场停掉；目录形态改不了名，只记内存态，重启后恢复。手写改后缀不是开关，只会让包不被发现。
8. 其它扩展名（`.bak`、`~$`）当不存在；`plugin.json` 与 `.cs` 之外的文件不参与编译。
9. 编译缓存落在 `<ZXMS 根>\Temp\.cache\<id>-<源码哈希前8位>.dll`，契约引用工具链落在 `<ZXMS 根>\Temp\.tools\`；两者不在插件包根 `Plugin\` 里，删掉 `Temp\` 整个目录是安全的，代价是下次启动重编。`Temp\.tools\` 不可写时，宿主向主日志记一条 Warning `[plugin] Temp/.tools 不可写，改用宿主目录：…`，契约程序集副本回落到宿主目录（`AppContext.BaseDirectory`）仍可用；两处都不可用报 `E130`。
10. 所在目录一览（相对 ZXMS 根）：`Plugin\` 放插件包，启动自动创建；`Data\Plugin\` 放插件数据，启动自动创建；`Config\<id>.ini` 放插件配置；`logs\plg\<id>\<id>-<时间>.log` 放插件日志；`Temp\.cache`、`Temp\.tools` 是宿主编译缓存与工具链。

<!-- generated from docs-internal/plugins/AUTHOR.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
