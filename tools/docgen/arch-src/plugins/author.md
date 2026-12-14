---
title: 插件作者指南
description: 从零写一个插件：包结构、plugin.json、入口类、生命周期、配置与数据落点。
---

# ZXM 插件开发指南

> 面向第一次写 ZXM 插件的人：你只写源码，宿主负责编译、加载与调用。
> 契约细节与宿主承诺见 [CONTRACT.md](contract)（F 版冻结契约），运维视角见 [OPS.md](ops)；本文只讲怎么从零写一个插件。
> 三份文档与代码冲突时，以 `ZincXManagerServer/Plugins` 与 `ZincXManagerShared/Plugins` 的实现为准（契约命名空间仍是 `ZincXManager.PluginApi`）。

## 一、五分钟写第一个插件 {#p-author-1}

目录形态如下，zip 形态把整个目录压成 `hello.zip`、`plugin.json` 仍在最外层：

```text
plugins/hello/
├─ plugin.json
└─ src/HelloPlugin.cs
```

`plugin.json` 全文（UTF-8 无 BOM）：

```json
{
  "name": "你好插件",
  "id": "hello",
  "version": "1.0.0",
  "description": "最小示例：进入时写一行日志。",
  "zxm": ">=0.5.0", "loader": [1], "hotReload": true,
  "files": [ { "path": "src/HelloPlugin.cs", "desc": "入口类" } ]
}
```

`src/HelloPlugin.cs` 全文：

```csharp
using ZincXManager.PluginApi; // 提供 IZxmPlugin、IPluginContext、IPluginService
namespace HelloApp;
public sealed class HelloPlugin : IZxmPlugin
{
    public IPluginService? Enter(IPluginContext ctx)
    {
        ctx.Log("hello world");
        return null; // 不对外提供服务
    }
    public void Exit() { }
}
```

1. 建目录 `hello`，写入上面两个文件。
2. 把 `hello` 放进 ZXMS 进程目录下的 `plugins/`，与可执行文件同级。
3. 启动 ZXMS，敲控制台命令 `plugins`，应出现 `[plugin] hello 1.0.0 运行中`。
4. 查日志，应出现 `[plugin:hello] hello world`。
5. 退出 ZXMS，日志应出现 `[plugin:hello] 已退出并卸载`。

`files[]` 的 `path` 相对清单所在目录，必须真实存在；写漏一条就是 E101「清单里声明的 {path} 不在包内」。

## 二、plugin.json 逐字段说明 {#p-author-2}

`plugin.json` 是插件的清单：宿主先读它，再决定这个包能不能加载、按什么顺序加载、编译哪些文件。九个字段里 `hotReload` 与 `requires` 可省略，其余七个必填；缺一个必填字段就整包拒收。下面按字段说清三件事：它是干什么的、写错会发生什么、具体怎么填。

### name

插件显示给人看的名字。它出现在 `plugins info <id>` 的第一行，写成「名称（ID）」的形式；插件代码里还能从 `ctx.Self.DisplayName` 读到它。命令、日志、目录名用的是 `id`，不是 `name`。
填 1 到 40 个字，不能是空串。40 是字符数，不是字节数：一个汉字算 1 个字，一个 emoji 算 2 个字（按 UTF-16 码元计），所以中文名能写满 40 个汉字。
越界时报「name 长度必须在 1–40 字（当前 N 字）」，N 是实际字符数。宿主不查重名，两个插件可以叫同一个名字，区分它们靠 `id`。

```json
"name": "示例插件"
```

**附注**：`name` 缺失、不是字符串、空串、超过 40 字，都是 E102。

### id

插件的唯一标识，其它一切靠它对上：`requires[]` 里写的前置是别的插件的 `id`，`reload <id>`、`plugins info <id>` 也用它点名，包内 `.cs` 的导出命名空间第一段必须等于它（比较忽略大小写）。
填 2 到 32 个字符：第一位是小写字母，之后只能是小写字母、数字、下划线，正则 `^[a-z][a-z0-9_]{1,31}$`。大写、连字符、点、空格、中文都不行——`my-plugin`、`MyPlugin`、`my.plugin` 全部被拒。
id 必须唯一：与内置模块的 id 撞名报「id 已被占用：X」，`plugins/` 下同一个 id 出现两份包报「出现多份：…」并点名每一份，两条都是 E103，两个包都不会加载。备份包别长期和正式包并排放在 `plugins/` 里。
包目录名和 id 没有联动，发现插件时只看 `.zip` 与目录本身，不看目录叫什么。

```json
"id": "hello"
```

**附注**：不是字符串 → E102；格式不合、与内置模块撞名、同 id 多份 → E103；导出命名空间第一段与 id 不一致（比较忽略大小写）→ E122。

### version

插件自己的版本号，也是全仓唯一的版本概念（没有第二套接口世代号）。`plugins` 和 `plugins info` 都会显示它；别人在 `requires` 里依赖你时，比较的也是这个字段。
必须写三段半角整数，形如 `1.0.0`，正则 `^\d+\.\d+\.\d+$`。带 `b` 前缀（`b0.5.0`）、两段（`1.0`）、四段（`1.0.0.0`）都拒，报「version 必须是三段整数：0.3.1（当前 X）」。
一处容易踩的坑：.NET 的 `\d` 也匹配全角数字，`１.０.０` 能过这条正则，但版本比较要逐段转成整数，全角转不了，判定直接失败。所以一律写半角。

```json
"version": "1.0.0"
```

**附注**：缺失、不是字符串、不是三段 → E102；被别人依赖而版本不满足对方要求时，报错落在依赖方的 E112 上。

### description

一句话简介，显示在 `plugins info <id>` 的「简介」一行，服主靠它判断这个插件干什么用的。
填不超过 500 个字（同样是字符数）。这个字段必须存在，但内容可以是空串——代码只卡上限，没有下限；写空串时 `plugins info` 显示「无」。
建议一句话说清用途，版本历史交给 `version`，别把长篇说明塞进这里。

```json
"description": "控制台问候示例，演示最简清单与入口类"
```

**附注**：缺失、不是字符串、超过 500 字 → E102。

### zxm

插件要求的宿主版本范围，也就是「我这份插件要跑在什么版本的 ZXMS 上」。判断方向是「宿主版本在不在你写的范围里」，宿主版本取服务端程序集的 Major.Minor.Build，当前是 `0.5.0`。
只有三种写法：

- `0.5.0`——精确值，等价于上下限都含等号，锁死只兼容这一版。
- `>=0.5.0`——不低于 0.5.0，不设上限。
- `>=0.5.0 <1.0.0`——下限含、上限不含。

`<=`、裸 `>`、`<`、`^`、`~`、`*` 一律不认；空格分段只认一段或 `>=X <Y` 这种两段，三段以上直接报 E104。想长期跟着宿主升级就写 `>=0.5.0`；确实只跑在一代上再写精确值。

```json
"zxm": ">=0.5.0"
```

**附注**：缺失、不是字符串 → E102；写法不认识 → E104「zxm 写法不认识」；宿主版本不在范围内 → E104「需要 zxm …，当前 …」。

### loader

声明这个包按哪一代加载器加载。写数组而不是单个整数，是为了让一个包能同时声明多代：宿主只挑自己实现的那一代，别的值视而不见。
现在只有第 1 代，写 `[1]` 就够。数组里只要出现 1 就放行，其它值被忽略、不报错，所以 `[1,1]`、`[1,2]` 都能过；`[2]` 与 `[]` 报 E104。
将来宿主实现第 2 代时，老包继续写 `[1]` 仍按 1 认，想同时兼容两代再改成 `[1,2]`。

```json
"loader": [1]
```

**附注**：缺失、不是数组、元素不是整数 → E102；数组里没有 1 → E104「loader 只支持 1，清单写的是：2」。

### hotReload

是否允许这个插件在运行期被「加法」操作改动。它不是文件监听开关：宿主没有文件监视器，你改盘上的文件不会有任何反应。
它只控制两条命令放不放行——`reload <id>` 与 `plugins enable <id>`，而且 `reload` 要求旧清单和新清单都写着 true。`plugins disable <id>` 不受影响，关掉永远允许。
可以不写，不写等于 false。false 的插件在 `plugins` 列表行尾多一个 ` (不热更)`；此时 `reload <id>` 与 `enable` 会拒绝并提示重启 ZXMS。
把 false 改成 true 也要重启一次才认：判定用的是启动时读到的旧清单，旧清单 false 就直接拦。

```json
"hotReload": true
```

**附注**：不是 `true` / `false` → E102；`reload <id>` 与 `enable` 被拒不走错误码，是控制台一行提示。

### requires

声明本插件依赖哪些前置插件。宿主据此排加载顺序，缺前置的插件会被临时禁用（补齐后下次启动自动恢复，不会永久记黑名单）。
每个元素写前置的 `id` 和要求的版本范围，两个键都必填，也只许这两个键，多写一个键就是 E102。版本范围与 `zxm` 同一套语法、同一套语义：写 `0.3.0` 表示「必须正好 0.3.0」，写 `>=0.3.0` 表示不低于。
比较对象是前置自己清单里的 `version` 字段，不是包文件名、也不是目录名。没有前置就写空数组 `[]`，别省略，也别留占位元素。

```json
"requires": [
  { "id": "chat", "version": ">=1.2.0" }
]
```

**附注**：结构不对 → E102；依赖自己 → E113；同一前置写两次 → E114；前置缺失 → E111；版本不符 → E112；互相依赖成环 → E110。

### files

列出这个包自己的 `.cs` 源文件，编译按数组顺序收集。`path` 相对清单所在目录写；清单只认包根，所以实际就是相对包根，可以写 `src/HelloPlugin.cs` 这种子目录路径。
数组至少 1 项。每项只许 `path` 与 `desc` 两个键，`path` 必填且必须真的在包内，`desc` 可省，写了只给人看、不参与编译。
源码通道只收 `.cs`：写 `.dll` 报 E144，程序集要走包内 `lib/` 那条通道，两条通道不能混在一个包里。包里多放的 `.cs` 只要没在这份数组里声明就不会被编译。

```json
"files": [
  { "path": "src/HelloPlugin.cs", "desc": "入口类" }
]
```

**附注**：缺失、不是数组、元素不是对象、多写键、空数组 → E102；声明的路径不在包内 → E101；写 `.dll` → E144；声明了但编译不过 → E130；编译产物里没有入口类 → E141。

### 完整示例

九个字段齐全，可直接作为新插件的起点。配合第一节的包结构，存成 `hello/plugin.json` 与 `hello/src/HelloPlugin.cs` 即可加载。

```json
{
  "name": "示例插件",
  "id": "hello",
  "version": "1.0.0",
  "description": "控制台问候示例，演示最简清单与入口类",
  "zxm": ">=0.5.0",
  "loader": [1],
  "hotReload": true,
  "requires": [],
  "files": [
    { "path": "src/HelloPlugin.cs", "desc": "入口类" }
  ]
}
```

`requires` 为空表示没有前置，版本号与 `zxm` 都落在上面写过的范围内，宿主 0.5.0 满足 `>=0.5.0`。

### 整体规则

顶层只许这九个字段，多一个就拒收，报「不认识的字段：X」。JSON 按严格模式解析：不收尾逗号、不收注释，语法错就整份拒收，不会宽容一半。

各字段会触发的码，一张表看完：

| 字段 | 会触发的码 |
|---|---|
| `name`、`description` | E102 |
| `version` | E102；被依赖且版本不符时，码落在依赖方的 E112 |
| `id` | E102（类型错）、E103（格式不合 / 与内置模块撞名 / 同 id 多份）、E122（导出命名空间第一段不符） |
| `zxm` | E102、E104 |
| `loader` | E102、E104 |
| `hotReload` | E102 |
| `requires` | E102、E110 / E111 / E112 / E113 / E114 |
| `files` | E102、E101、E144、E130、E141 |

## 三、入口类与生命周期 {#p-author-3}

这一节做完，你会有一个能被宿主加载、进入、退出的插件包，并知道进入失败看哪一行日志。

### 1. 写入口类

入口类实现 `IZxmPlugin`，只有两个方法。签名抄自 `ZincXManagerShared/Plugins/IZxmPlugin.cs`：

```csharp
IPluginService? Enter(IPluginContext ctx);
void Exit();
```

`Invoke(string method, string argsJson)` 在 `IPluginService` 上，不在 `IZxmPlugin` 上。

`Enter` 每次加载调一次，返回值是本包对外的服务；不暴露服务就返回 `null`。`Exit` 每次卸载调一次。

在第一节的 `HelloPlugin` 里加一段资源登记，就能看清进入与退出的边界：

```csharp
using System.Threading;            // CancellationTokenSource
using ZincXManager.PluginApi;      // IZxmPlugin、IPluginContext、IPluginService

namespace HelloApp;

public sealed class HelloPlugin : IZxmPlugin
{
    public IPluginService? Enter(IPluginContext ctx)
    {
        var stop = new CancellationTokenSource();
        ctx.Track(stop);          // 退出时宿主替本包撤销
        ctx.Log("hello world");
        return null;              // 本包不对外提供服务
    }

    public void Exit()
    {
    }
}
```

`Track` 登记的每个 `IDisposable` 在退出时按逆序撤销。自己 new 的线程、定时器、文件句柄都走这里。

### 2. 看宿主怎么调它

1. 过各道静态门，再排依赖图，通过后编译。
2. 找入口类：0 个实现报 E141；多于 1 个报 E142；非 public 或无公开无参构造报 E143。
3. 给本包建独立可回收的 `AssemblyLoadContext`，做 E145 校验，构造入口实例。
4. 调 `Enter`。
5. 退出依次走：`Exit()`、入口实例的 `Dispose()`、`Track` 逆序撤销、`Unload`，最后 10 轮阻塞式 GC 检查。

### 出错落在哪个状态

- `Enter` 抛 `PluginDependencyException`，状态「编译失败」，码 E111。
- `Enter` 抛别的异常，码 E163，说明里带异常类型与消息。
- `Exit`、`Dispose`、单条 `Track` 资源抛异常，只记 Error，后面的清理照常走。
- 卸载后内存没回收，码 E164。

进入失败不牵连上游。上游照样 Running，只有本包停在「编译失败」。

### 上下文只有四面和两个通道

`IPluginContext` 按能力面分只有四个：

| 面 | 能做什么 |
|---|---|
| `Self` | 读本包身份 `PluginIdentity`：`Id` 与 `DisplayName` |
| `Log` | 写一行日志，宿主加 `[plugin:<id>]` 前缀 |
| `Config` | 读写本包配置，落在 `Config/<id>.ini` |
| `Data` | 取本包数据目录，第一次取时创建 |

`Self` 这一面里还有 `Track(resource)`，把可撤销副作用交给宿主。

`Require(id)` 与 `Service<T>(id)` 是依赖取用通道，不另开面。

第六节按成员逐个列，一共七项；与这里的四面是同一套东西，两种数法不冲突。

v1 没有玩家接口、卡片接口、网络发包接口、命令注册、事件总线。这些能力面留到后续版本。

### 写错会看到什么

进入期出错，本包停在「编译失败」。下面是依赖取用失败的真实日志。它出自第五节的完整示例：greeter 的 `Enter` 直接 `return null`。

```
[plugin:welcome] Enter 失败：依赖 greeter 不可用（Unavailable）：前置插件 greeter 尚未提供可用服务：运行中
[plugin] welcome 进入失败：E111 依赖 greeter 不可用（Unavailable）：前置插件 greeter 尚未提供可用服务：运行中
状态 welcome | CompileFailed | E111
```

发生了什么：上游在跑，却没把服务交出来。
怎么办：回到上游，让 `Enter` 返回服务包装，见第四节第 3 步。

## 四、对外提供服务 {#p-author-4}

这一节做完，你会有一个能被别的插件用 `ctx.Service<T>("greeter")` 拿到的服务插件。

清单字段见第二节，这里只写文件与代码。

### 1. 建包，写清单

建目录 `plugins/greeter/`，写入 `plugin.json`：

```json
{
  "name": "问候服务",
  "id": "greeter",
  "version": "1.0.0",
  "description": "对外提供问候语",
  "zxm": ">=0.0.0",
  "loader": [ 1 ],
  "hotReload": false,
  "files": [
    { "path": "contracts/IGreeter.decl.cs", "desc": "契约" },
    { "path": "src/Greeter.cs", "desc": "实现与入口" }
  ]
}
```

### 2. 写契约，打导出标记

建 `contracts/IGreeter.decl.cs`：

```csharp
[assembly: ZincXManager.PluginApi.Export("greeter")]

namespace greeter; // 首段必须等于插件 id

public interface IGreeter
{
    string Name { get; }

    string Hello(string who);
}
```

导出标记是程序集级的：`ZxmAttributes.cs` 里写着 `[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]`。一个包可以打多个标记。

导出单位是命名空间，不是类型。标记写的是命名空间全名。

标记第一个段必须等于插件 `id`。`DeclContract.CollectExports` 校验，比较忽略大小写（`DeclContract.FirstSegmentEquals`）。不符报 E122，门 4 当场拒。

首段大小写可以放宽：id 是 `qqbot`、命名空间写 `QqBot` 能过。

标记写在包内任意 `.cs` 都行。门 4 收齐全部 `.cs` 再找标记（`PluginGate.GateContract`），所以契约文件名不受限。推荐单独放 `contracts/IXxx.decl.cs`。

一个标记都没有、但某个命名空间首段等于 id 又长得像契约，门 4 也拒，文案「decl 里没有任何导出标记」（`DeclContract.WithoutMarkers`）。

为什么这么限：导出面按命名空间整体对外。程序集级标记让「这个包对外给什么」一处声明，宿主不加载插件就能读。

导出命名空间只许五种类型，判据在 `DeclContract.CheckExportMembers`：

- `interface`
- `enum`，成员不限
- `delegate`，签名任意
- `sealed` 的 class，只能是纯数据
- `sealed` 的 record，只能是纯数据

`struct`、未 `sealed` 的 class、普通 record、`record struct` 都报 E160。文案「导出命名空间 X 里的 Y 不是契约类型。实现请放到不导出的命名空间。」

接口成员的限制：

- 允许方法签名，也允许方法的 default 实现。
- 不许字段，不许可写属性（只有 get），不许事件。
- 事件在门 4 就拒，报 E160，文案「导出命名空间 QqBot 里的 IQqBot.Received 是事件，跨插件不支持。跨插件只有单向调用通道，没有反向回调；请改成方法（提供方收回调、消费者自己轮询）」。

数据契约（`sealed` 的 class 与 `sealed` 的 record）只许自动属性。不许方法，不许手写构造体，不许可变字段，不许手写 get。

为什么：跨插件调用只过字符串。方法体在别人的程序集里，宿主不加载对方实现就带不过去。契约面只留形状，实现全放不导出的命名空间。

形状还有上限，越了当场编译失败：

- 方法参数最多 2 个，且都是 `string`。
- 返回类型只许 `void`、`bool`、`string`、`int`。
- 属性只许 `bool`、`string`、`int`，且只有 get。
- 生成器校验这几条（`ServiceGenerator`）：方法与参数不合约报 ZXMGEN012，返回类型不支持报 ZXMGEN013，属性不合约报 ZXMGEN014，最终都落 E130。

契约文件用到 `Action<>`、`List<>` 这类 System 类型，要自己写 `using System;`、`using System.Collections.Generic;`。宿主只注入导出命名空间的成员，不注入全局 using。

### 3. 写实现类与入口

`src/Greeter.cs` 全文：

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

`[ZxmService("greeter")]` 打在实现类上，生成器据此产出包装类 `__GreeterImplService`，实现 `IPluginService`，由 `Enter` 返回给宿主。

包装类名不是手写：`__` + 实现类名 + `Service`，落在实现类自己的命名空间里。

实现类要有公开无参构造，包装直接 new 它。缺了报 ZXMGEN011。

包装与代理的诊断分两族：提供方（`[ZxmService]` 一侧）是 ZXMGEN010–017，消费方（`[ZxmProxy]` 一侧）是 ZXMGEN021–027。两族最终都落 E130。

服务包装是一个前置插件一份。下游多次调用命中同一个实现实例，所以 `_calls` 会从 1 涨到 2。

编译日志里能看到生成器产出：

```
[Debug] [plugin:greeter] 生成器：诊断 0 条，产出 ZincXManager.PluginApi.Generator\…ServiceGenerator\__GreeterImplService.g.cs、…\ZxmServiceArgs.g.cs
```

真实日志带时间戳与线程名，生成器类全名很长，这里用 `…` 截断。

### 写错会看到什么

两个文件都写好后才会出现下面的错。

1. 实现类写进导出命名空间。状态 `Rejected | E160`，包不进入：

```
[plugin] greeter 未通过检查：E160 导出命名空间 greeter 里的 GreeterImpl 不是契约类型（未 sealed）。实现请放到不导出的命名空间。
```

触发写法：`namespace greeter;` 里除了 `IGreeter` 又写了一个 `public class GreeterImpl : IGreeter`。
怎么办：把实现类挪到 `greeter.impl` 这类不导出的命名空间。

2. 标记与实现接口没对上。加载后 E145 双向校验（`PluginRegistry.VerifyServiceMarkers`），状态 `Rejected | E145`，包不进入：

```
[plugin] greeter 未通过检查：E145 greeter.impl.GreeterImpl 打了 [ZxmService("greeter")] 却没有实现任何导出接口
[plugin] greeter 未通过检查：E145 实现了 greeter.IGreeter 却没有 [ZxmService("greeter")]
```

第一句的触发写法：实现类打了 `[ZxmService("greeter")]`，但只实现了一个不导出的内部接口 `IInternal`。
第二句的触发写法：实现类实现了 `IGreeter`，类上却忘了 `[ZxmService("greeter")]`。
怎么办：标记与实现接口两边对齐。

另一处容易漏：两边都对，`Enter` 却 `return null`。E145 不拦，下游进入时报 E111，日志见第三节最后一段。

## 五、依赖别的插件 {#p-author-5}

这一节做完，你的插件能在进入时拿到前置的服务，并调用它的方法。

三步缺一不可：清单写 `requires`、源码自己写 `using`、调用的类打 `[ZxmProxy]`。

### 1. 清单声明 requires

建目录 `plugins/welcome/`，写入 `plugin.json`：

```json
{
  "name": "欢迎语",
  "id": "welcome",
  "version": "1.0.0",
  "description": "用 greeter 的问候语",
  "zxm": ">=0.0.0",
  "loader": [ 1 ],
  "hotReload": false,
  "requires": [ { "id": "greeter", "version": ">=1.0.0" } ],
  "files": [ { "path": "src/Welcome.cs", "desc": "入口" } ]
}
```

`requires` 决定两件事：加载顺序，契约注入。两个键的写法见第二节。

### 2. 自己写 using，不要抄接口

`src/Welcome.cs` 全文：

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
        ctx.Log(greeter.Hello("ZXM"));
        return null;
    }

    public void Exit()
    {
    }
}
```

`using greeter;` 必须自己写。契约类型来自前置包，编译器拿到前置契约原文才认这个名字。宿主不替作者补 using。

不要自己复制一份 `IGreeter`。两个同名接口会撞 CS0101。

两次调用是刻意的：验证拿到的是前置那一个实例，计数从 1 涨到 2。

`[ZxmProxy("greeter")]` 不是装饰性声明。`ProxyGenerator` 只扫打了这个标记的类，里面的 `ctx.Service<T>` 才会产代理。没打标记照样编译过，运行期 `PluginHost.ServiceOf` 抛 `NoProxy`。

编译日志里能看到 welcome 的生成器产出：

```
[Debug] [plugin:welcome] 生成器：诊断 0 条，产出 …BootstrapGenerator\PluginBootstrap.g.cs、…ProxyGenerator\IGreeter.Proxy.g.cs、…\__ZxmProxyRegistration.g.cs
```

### ctx 只在 Enter 里有

`ctx` 由宿主在 `PluginHost.TryEnter` 里 new 出来，只传一次。插件关闭时宿主把依赖口置空（`PluginHost.ShutdownCore`）。没有第二个入口能拿到上下文。

所以 `ctx.Service<T>(id)` 只在 `Enter` 里调。依赖图保证上游先进入，此刻拿到的是真实例的代理。

拿不到服务不返回 null，抛 `PluginDependencyException`。宿主捕获后判为进入失败，状态「编译失败」，码 E111。原因分类见 `Failures.cs` 的 `DependencyFailure`，共八个，其中 `Cycle` 只做防御、v1 不会抛出来：

- `NotDeclared`：`requires` 没声明这个前置。
- `NotFound`：没有这个前置。
- `Disabled`：上游已关闭。
- `LoadFailed`：上游编译失败。
- `Unavailable`：上游在跑，却没交出服务。
- `NoProxy`：自己没打 `[ZxmProxy]`。
- `ApiMismatch`：拿到的和要的不是一个类型。
- `Cycle`：防御用，v1 依赖图先于加载算好，运行期不成环。

`IGreeter greeter = ctx.Service<IGreeter>("greeter");` 后面不要判 null。判 null 是永远不会触发的死代码。

### 也能取原始服务

`ctx.Require("greeter")` 返回 `IPluginService`。自己按方法名调 `Invoke(method, argsJson)`。参数是 JSON 数组，无参传空串或 `"{}"`。

### 写错会看到什么

三种都实际跑过。

1. 用了别人的契约，`requires` 没写。状态 `CompileFailed | E161`，上游 greeter 仍 Running：

```
[plugin:welcome] 编译失败 E161：using greeter 但 requires 里没有 greeter
[plugin] welcome 编译失败：E161 using greeter 但 requires 里没有 greeter
```

怎么办：在 `requires` 里补上 `greeter`。`requires` 是加载顺序与版本协商的唯一依据，契约注入只按它给。

2. `using` 了前置没导出的命名空间：

```
[plugin:welcome] 编译失败 E160：消费者 using 了前置没导出的命名空间 greeter.impl：契约请放进导出命名空间里
```

触发写法：消费方 `using greeter.impl;`，而 greeter 只 `Export("greeter")`。
怎么办：只 `using` 导出命名空间。

3. 忘了给调用的类打 `[ZxmProxy]`：

```
[plugin:welcome] Enter 失败：依赖 greeter 不可用（NoProxy）：插件 welcome 没有 [ZxmProxy("greeter")] 声明，拿不到 IGreeter 的强类型代理
状态 welcome | CompileFailed | E111
```

怎么办：给调 `ctx.Service` 的类打 `[ZxmProxy("greeter")]`。

### 两个包都对了，日志长这样

```
[Info] [plugin:greeter] 入口就绪：greeter.impl.GreeterPlugin
[Info] [plugin:greeter] 问候服务就绪
[Info] [plugin:greeter] 已进入
[Info] [plugin] greeter 已进入
[Info] [plugin:welcome] 入口就绪：welcome.WelcomePlugin
[Info] [plugin:welcome] 你好 ZXM，第 1 次调用
[Info] [plugin:welcome] 你好 ZXM，第 2 次调用
[Info] [plugin:welcome] 已进入
[Info] [plugin] welcome 已进入
[Info] [plugin] 本次启动：发现 2 个包，运行 2 个，其余见 plugins 命令
状态 greeter | Running
状态 welcome | Running
```

节选，真实日志每行还带时间戳、线程名，「已进入」后面还有括号里的耗时。

`welcome` 的两行调用计数从 1 涨到 2，说明拿到的是同一个实现实例。两行状态都是 Running。

## 六、能做什么、不能做什么 {#p-author-6}

`IPluginContext` 一共七个成员：

| 成员 | 用途 |
|---|---|
| `Self` | 读本插件身份 `PluginIdentity`，属性 `Id`、`DisplayName` |
| `Require(id)` | 取前置 `IPluginService`，未声明或不可用时抛异常，永不返回 null |
| `Service<T>(id)` | 取前置强类型代理，调用方类上必须有 `[ZxmProxy(id)]` |
| `Config` | 本插件配置 `IPluginConfig`：`Get(key)` / `Set(key, value)`，落在 `Config/<id>.ini` |
| `Data` | 本插件数据目录 `IPluginData`：`Directory` 给绝对路径，第一次取时创建 |
| `Track(resource)` | 登记可撤销副作用，退出时逆序 `Dispose` |
| `Log(message)` | 写一行日志，宿主加 `[plugin:<id>]` 前缀并截断到 500 字 |

### 配置与数据

```csharp
using ZincXManager.PluginApi; // 提供 IZxmPlugin、IPluginContext、IPluginService、IPluginConfig
namespace HelloApp;
public sealed class HelloPlugin : IZxmPlugin
{
    private IPluginConfig? _config; // 一次拿住，退出时置空
    public IPluginService? Enter(IPluginContext ctx)
    {
        _config = ctx.Config;
        string? greeting = _config.Get("greeting");   // 键不存在返回 null
        _config.Set("greeting", "你好");               // 值是原样文本，不转义
        ctx.Log("旧值：" + (greeting ?? "还没有"));
        ctx.Log("数据目录：" + ctx.Data.Directory);    // <ZXMS 目录>/Data/plugins/<id>/
        return null;
    }
    public void Exit() => _config = null;
}
```

1. 键名随插件定，中文也行；值就是原样文本，宿主不解析、不转义。控制台里敲的值走同一条通道。
2. `Set(key, null)` 删除该键。键不存在时 `Get` 返回 `null`，没有默认值概念。
3. 只有文件里写过的键才存在。控制台 `config <id>` 能看能改已有键，不能新增，也不能删；插件侧 `Set` 可以新增。
4. 文件位置 `<ZXMS 目录>/Config/<id>.ini`，和 `config.ini` 共用 `&中文名` 与旧 `#中文名` 的兼容读法，但只认一行一条 `键=值`：值后面可以跟 ` &中文名`，中文名只用于控制台表格显示。插件 ini 不支持 `config.ini` 的 `[分组]` 与 `%范围`：`[分组]` 行按「不是键=值」跳过并记 Warn，值以 `%` 开头或含「空白 + `%`」时被写侧拒收（`PluginConfigStore.cs:236-242`、`:328-334`）；`#list` 与 `#list <分组名>` 只在正常命令模式可用，插件配置模式里没有（`ZxmsCommands.cs:284-290`）。整份读进内存、整份重写（先落 `.tmp` 再改名）。同一进程里插件看到的与控制台 `config <id>` 看到的是同一份。`Set` 不收会被当成元数据的值：以 `&` 或 `%` 开头、含「空格 + `&`」、含「空格 + `%`」、含「空白 + `#` + 汉字」（旧写法 `#中文名` 的形态）→ 记一条 Warn 后丢弃，不抛、不截断、不落盘（`PluginConfigStore.ContainsMetadataShape`，`PluginConfigStore.cs:225-245`）。理由：这些形态写进文件会被当成中文名或范围，下次读回就被切开，`#中文名` 会被切走、值只剩前半段。键名另有一道守卫：含 `=`、或首尾空白、或以 `#` / `;` 开头一律拒写（`PluginConfigStore.TrySet` 的键检查，`PluginConfigStore.cs:171-181`）。两条拒写日志分别是 `[plugin:<id>] 配置值含 & 或 % 元数据写法，换一个值` 与 `[plugin:<id>] 配置键不能以 # 或 ; 开头，换一个键名`／`配置键不能含 = 或首尾空白，换一个键名`。
5. 读不懂的行跳过并记一条 Warn（不是「键=值」、键为空）；空行与 `#`/`;` 开头的整行注释不算配置项；同一个键写多次按最后一行为准。文件坏了不挡启动。旧写法 `键=值 #中文名` 仍能读回中文名：先认 `&`，没有 `&` 时只看最后一个 `#`，前一位是空白且 `#` 后到行尾至少含一个汉字才切（`ip=1.2.3.4 #IP地址`、`n=1 #QQ号`）；`color=base #fff` 的值就是 `base #fff`，纯 ASCII 旧名（`#name`）不认，属有意取舍（`PluginConfigStore.FindChineseName`，`PluginConfigStore.cs:371-388`；旧写法判定在 `FindLegacyHashNameStart`，`:251-266`）。
6. `ctx.Data.Directory` 是数据目录的绝对路径，宿主保证已创建；放数据库文件、缓存、导出物都在这。

不能做的：不要取玩家、卡片、命令、网络、事件（v1 没有这些能力面）；不要写 `Main` 方法和顶层语句（命中就是 E143）；不要一个包放两个 `IZxmPlugin` 实现（E142）；不要用 `async` / `Task` 跨宿主边界（`Invoke` 是同步调用，挂起的续体会钉住装配上下文）；不要在导出命名空间里放实现类（E160）；不要把领域类型跨插件传，跨边界只过 `string`。

引用集是全量 TPA 减去宿主与契约程序集，`System.IO`、`System.Text.Json` 等 BCL 都能直接用；第三方库见第八节的 `lib/` 说明。插件不许绑宿主副本；`lib\` 与宿主运行时不符时回落 TPA。

## 七、调试与常见错误码 {#p-author-7}

日志前缀是 `[plugin:<id>]`。编译失败记 Error「[plugin:&lt;id>] 编译失败 E130：{detail}」，`detail` 里带 `文件(行,列): error CSxxxx: 说明` 与源码行、脱字符，最多列 5 条，超出追加「…另有 N 条错误未列出」。文件路径是合成名：zip 形态 `<id>.zip!<包内路径>`，目录形态 `<id>/!<包内路径>`。

| 码 | 常量名 | 什么情况下出现 | 怎么改 |
|---|---|---|---|
| E101 | `PackageBroken` | zip 坏、清单不在包根、带 BOM、非法 UTF-8、清单声明的文件不在包内 | 重打包；`plugin.json` 放最外层；存为 UTF-8 无 BOM |
| E102 | `ManifestInvalid` | 清单不是合法 JSON、字段缺失/类型错/超长、未知字段、包内重复条目 | 按第二节表格逐字段对 |
| E103 | `IdInvalid` | id 不符合 `^[a-z][a-z0-9_]{1,31}$`，或 id 已被占用 | 改小写字母开头的 id；同 id 只留一份 |
| E104 | `VersionMismatch` | `zxm` 写法不认识 / 不覆盖宿主版本；`loader` 不含 1 | 写 `>=0.5.0`；`loader` 写 `[1]` |
| E110 | `DependencyCycle` | `requires` 成环 | 断开环里任意一条，涉及的全部都不加载 |
| E111 | `DependencyMissing` | `requires` 指名的前置不存在；`Enter` 抛 `PluginDependencyException` | 补上前置包；或去掉那条 `requires` |
| E112 | `DependencyRange` | 前置版本不满足 `requires[].version` | 升级前置，或放宽范围 |
| E113 | `DependencySelf` | `requires` 写了自己 | 删掉那条 |
| E114 | `DependencyDuplicate` | `requires` 里同一个前置写两次 | 合成一条 |
| E122 | `DeclApiMismatch` | 导出标记缺失/参数不是字面量/命名空间为空或不存在/第一段不等于插件 id | 补 `[assembly: Export("<首段=id>")]` |
| E130 | `CompileError` | 源码有编译错误，或生成器报错（ZXMGEN010–017、ZXMGEN021–027） | 看日志里的 `文件(行,列)`；旧实例继续服役 |
| E141 | `EntryMissing` | 没有任何类实现 `IZxmPlugin`（清单里没有 `.cs` 也算） | 加一个公开入口类。`files[]` 全空不落这里：清单层先报 E102「files 至少要 1 项」（`PluginManifest.cs:265-267`） |
| E142 | `EntryMultiple` | 多于一个类实现 `IZxmPlugin` | 只留一个 |
| E143 | `EntryNotConstructible` | 入口非 public、无公开无参构造、有 `Main` 或顶层语句、构造实例不是 `IZxmPlugin` | 改成 `public sealed class` + 公开无参构造，删掉 `Main` |
| E144 | `ChannelMixed` | `files[]` 里声明了 `.dll` | 源码走 `files[]`，程序集放 `lib/` |
| E145 | `ProxyMismatch` | `[ZxmService]` 与导出接口实现不双向对应 | 实现类打标记且实现导出接口 |
| E146 | `DeadLoop` | 源码里有不会退出的循环（默认全文扫），扫描拒收 | 删掉死循环；`hotReload` 为 true 时可 `plugins enable <id> -f` 强启用（为 false 时先被 `PluginRegistry.cs:1309-1314` 拒，`-f` 走不到） |
| E160 | `ContractShape` | 导出命名空间放了实现类/未 `sealed` 类/方法/构造体；接口里写事件或可写属性；消费者 `using` 了前置没导出的命名空间 | 实现挪出导出命名空间；事件改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage |
| E161 | `UsingUndeclared` | `using` 了某前置的导出命名空间，`requires` 里没有它 | 补 `requires` |
| E162 | `InvokeFailed` | 调用 `Invoke` 抛异常 | 让 `Invoke` 内部收住异常，返回值而不是抛 |
| E163 | `EnterFailed` | `Enter` 抛非依赖类异常；载入期构造抛错 | 把 `Enter` 里的初始化包进 try，或 `Track` 资源 |
| E164 | `UnloadResidue` | 退出后装配上下文未回收 | 检查是否把宿主对象或静态字段留住；重启 ZXMS 彻底卸载 |

状态怎么读：`plugins` 每行是 `[plugin] <id> <version> <状态>`，状态取「运行中」「待编译」「已关闭」「已关闭（强制）」「编译失败：EXXX」「未通过检查：EXXX」「卸载残留（内存未释放，重启后彻底卸载）」「临时禁用：缺前置 x / 上游已关闭 x / 前置 x 版本 {版本}，要求 {范围} / 上游编译失败 x（E130） / 上游未就绪 x」。清单里 `hotReload` 写 false 的插件，行尾多一个 ` (不热更)`——`reload <id>` 与 `plugins enable` 会拒它，`plugins disable` 不受限。包被移走或删掉后，那个 id 的行还挂着上次状态，Detail 写「包已不在 plugins 目录」（`PluginRegistry.cs:41`）；`plugins mem` 与 `plugins` 末尾对磁盘已无包的运行实例补 `⚠ 磁盘已无此包，实例仍在运行`（`:53`）。
模块开关 `fn.plugin` 关闭时，`plugins` 只输出「插件系统未启用（模块 fn.plugin 关闭）」。
手写改包名不是开关：发现阶段只认 `.zip` 与目录，其它后缀的包直接不出现。

## 八、打包与分发 {#p-author-8}

1. zip 形态：`plugin.json` 必须在压缩包最外层，不许再套一层目录；扩展名必须是 `.zip`。
2. 目录形态：目录名随意，`plugin.json` 在目录里。
3. 同 id 多份：按清单里的 `id` 判，不管形态组合，报 E103「出现多份：…」并点名每一个包——一个都不进。只留一份才能加载。
4. 关闭 zip 插件：`plugins disable <id>`，包改名为 `hello.zip.dis`，当场停宿主、沿 `requires` 级联下游；重启后仍是关闭态。`plugins enable <id>` 装回原名。
5. 关闭目录插件：`plugins disable <id>`，改不了名，只记内存态；重启后恢复加载。手写改名不是开关，改后缀只会让包不被发现。
6. `lib/*.dll` 是自带库通道：编译引用集是运行时全量 TPA 减去宿主与契约程序集五个名字（`ZincXManagerServer` / `ZincXManagerOServer` / `ZincXManagerClient` / `ZincXManagerShared` / 旧契约名 `ZincXManager.PluginApi`，`PluginLoadContext.IsHostAssembly`），插件不许绑宿主副本；源码可以直接 `using`，运行期按包内那份字节载入，同名以包内为准。zip 与目录两种形态都支持。把 `.dll` 写进 `files[]` 反而报 E144。包内 `lib/` 里与宿主或契约同名的 dll 不生效（宿主优先）：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerShared`、旧契约名 `ZincXManager.PluginApi`（仅用于挡旧插件包 `lib/` 里的副本，新插件不要再用）这五个名字在编译引用集（`PluginCompiler.cs:244`）与运行期映射（`PluginLoadContext.BuildLibMap`，`PluginLoadContext.cs:165`）都跳过，打包时 `_pack\_pack-common.ps1` 的 `New-ZxmsLibSet` 也把 `ZincXManager*` 与 `*.r2r.dll` 从 `lib/` 滤掉（`_pack-common.ps1:206-212`），滤完不足 150 个 dll 直接抛错（`:213`）。旧插件包 `lib/` 里若带 `ZincXManager.PluginApi.dll`，宿主按旧契约名过滤，不会加载；插件源码继续 `using ZincXManager.PluginApi;` 即可，不需要改命名空间。
7. 其它扩展名（`.bak`、`~$`）当不存在；`plugin.json` 与 `.cs` 之外的文件不参与编译。
8. 包体不设大小上限；编译缓存落在 `plugins/.cache/<id>-<哈希前 8 位>.dll`。
9. 打包产物与解包目录：`_pack\out\<版本>\` 只放打包产物（zip / msi / jar / SHA256.txt，可累积旧版本），同级 `_pack\Fastout\` 放解包内容，按 `1-官方服务端 ZXMOS` 到 `6-模组 ZXMM` 编号，不带版本目录、只存最新（`_pack-common.ps1:3-11`）。全量跑时先把各产品目录整个清掉再重建（`_pack-zip.ps1:192-200`），模组目录每次重建（`_pack-zxmm.ps1:125-128`）。MSI 落 `out\<版本>\ZincXManagerClient-<版本>-x64.msi`（`_pack-msi.ps1:4`）；ZXMM 的 jar 同时落 `out\<版本>\` 与 `Fastout\6-模组 ZXMM\mods`（`_pack-zxmm.ps1:56-59`、`:125-128`）。

## 九、未确认 {#p-author-9}

1. `IZxmPlugin.cs` 的 `Exit` 注释写「退出：宿主撤销完所有 Track 资源后调用一次」，实现里是先 `Exit()` 再 `Dispose()` 再清 `Track`；本文按实现写。
2. `ctx.Service<T>` 的代理工厂表已接线：`PluginRegistry.CreateHost` 用 `ReadProxyFactories` 反射读 `ZincXManager.PluginApi.Generated.PluginBootstrap.ProxyFactories`，`GeneratorSuite` 与真机各验一遍。
3. E162 已有产码点：`ObservedService.Invoke` 抛异常时记一条诊断再重抛（2026-11-29 `a882a77` 补上）；「只有常量」的说法已过时。
4. `config <插件ID>` 的交互部分已真机跑通（目录形态与 zip 形态各一次）：五列表格、`<键名|中文名> <键值>` 写盘、`exitc` 退出、`config LIBDEMO` 大小写不敏感、`config <不存在的 id>` 报错都有实测记录；中文名从行尾 ` &中文名` 读、改键后中文名保留、类型按值推断（数字/开关/字符串），2026-11-28 21:36 真机日志可查。
5. `lib/*.dll` 两形态都已实测命中包内那份：`PluginLoadContext.Load`（`PluginLoadContext.cs:201-219`）按程序集名取包内字节并 `LoadFromStream`，契约程序集名回 `null`，其余也回 `null`（交默认上下文）。同名以包内为准（宿主与契约同名的五个除外，见第八节第 6 条）；包内同名多份（`lib/A.dll` 与 `lib/sub/A.dll`）按文件名先登记者胜，库表在 `PluginLoadContext.BuildLibMap`（`PluginLoadContext.cs:157`，`:168-169` 写明同名多份只认先登记的那份）。
6. `PluginIdentity` 只剩 `Id` 与 `DisplayName`（F 版没有 api 世代号这个概念）。
7. 契约 `interface` 里写事件会被门 4 拒（E160）；示例包的 `qqbot` 契约已改成 `Send` + `LastMessage`，可直接当前置。
8. 命令与清单的其它条目都已实现：`reload`、`reload <id>`、`plugins info <id>`、`plugins mem`、`plugins errors`、`plugins disable <id>`、`plugins disable <id> -f`、`plugins enable <id> [-f]`、`config`、`config <插件ID>`；`hotReload` 为 `false` 的包不许 `reload <id>` 与 `plugins enable`，但 `plugins disable` 照样能关。清单字段与拒收文案以 [CONTRACT.md](contract) 第八节为准。

<!-- generated from docs-internal/plugins/AUTHOR.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
