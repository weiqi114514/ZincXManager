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

`IPluginContext` 一共七个成员：

| 成员 | 用途 |
|---|---|
| `Self` | 读本插件身份 `PluginIdentity`，属性 `Id` 与 `DisplayName` |
| `Log(message)` | 写一行日志，宿主加 `[plugin:<id>]` 前缀并截断到 500 字 |
| `Config` | 本插件配置 `Get(key)` / `Set(key, value)`，落在 `Config/<id>.ini` |
| `Data` | 本插件数据目录 `Directory`，给绝对路径，第一次取时创建 |
| `Require(id)` | 取前置的原始服务 `IPluginService`，未声明或不可用抛异常，永不返回 null |
| `Service<T>(id)` | 取前置的强类型代理，调用方类上必须有 `[ZxmProxy(id)]` |
| `Track(resource)` | 登记可撤销副作用，退出时逆序 `Dispose` |

`ctx` 只在 `Enter` 里给一次，没有第二个入口能拿到。`Self`、`Log`、`Config`、`Data` 是能力面，`Require` / `Service<T>` 是依赖取用通道、不另开一面。

v1 没有玩家、卡片、命令注册、网络发包、事件总线这些接口。

## 三、配置与数据 {#p-author-3}

```csharp
using ZincXManager.PluginApi; // IZxmPlugin、IPluginContext、IPluginConfig

namespace HelloApp;

public sealed class HelloPlugin : IZxmPlugin
{
    private IPluginConfig? _config;

    public IPluginService? Enter(IPluginContext ctx)
    {
        _config = ctx.Config;
        string? greeting = _config.Get("greeting");  // 键不存在返回 null
        _config.Set("greeting", "你好");              // 值是原样文本，不转义
        ctx.Log("旧值：" + (greeting ?? "还没有"));
        ctx.Log("数据目录：" + ctx.Data.Directory);   // <ZXMS 目录>/Data/plugins/<id>/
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

`ctx.Data.Directory` 是数据目录的绝对路径，宿主保证已创建，数据库文件、缓存、导出物都放这里。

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

引用集是运行时全量程序集减去宿主与契约那五个名字，`System.IO`、`System.Text.Json` 等 BCL 都能直接用。第三方库走包内 `lib/`（见下一节）。

## 七、打包、开关与分发 {#p-author-7}

1. zip 形态：`plugin.json` 在压缩包最外层，不许套目录，扩展名必须是 `.zip`。
2. 目录形态：目录名随意，`plugin.json` 在目录里。开发期用这个形态，改完源码敲 `reload <id>`。
3. 自带库：`.dll` 放包内 `lib/`，源码可以直接 `using`，运行期按包内那份字节载入。zip 与目录两种形态都支持。
4. `lib/` 里与宿主同名的 dll 不生效（宿主优先）：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerShared`，以及旧契约名 `ZincXManager.PluginApi`（只用来挡旧包，新插件不要再用）。
5. 把 `.dll` 写进 `files[]` 报 `E144`：源码走 `files[]`，程序集走 `lib/`，两条通道不混用。
6. 同 id 多份一律全拒（`E103` 并点名每一份），不管 zip 还是目录。备份包别长期和正式包并排放在 `plugins/`。
7. 关闭用 `plugins disable <id>`：zip 改名为 `<原名>.dis` 并当场停掉；目录形态改不了名，只记内存态，重启后恢复。手写改后缀不是开关，只会让包不被发现。
8. 其它扩展名（`.bak`、`~$`）当不存在；`plugin.json` 与 `.cs` 之外的文件不参与编译。
9. 编译缓存落在 `plugins/.cache/<id>-<源码哈希前8位>.dll`，整个目录删掉是安全的，代价是下次启动重编。

<!-- generated from docs-internal/plugins/AUTHOR.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
