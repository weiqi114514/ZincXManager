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

| 字段 | 类型 | 必填 | 取值范围 | 校验失败码 |
|---|---|---|---|---|
| `name` | string | 是 | 1–40 字 | E102 |
| `id` | string | 是 | `^[a-z][a-z0-9_]{1,31}$` | E102（不是字符串）/ E103（格式、撞名） |
| `version` | string | 是 | `^\d+\.\d+\.\d+$`，三段整数，不带 `b` 前缀 | E102 |
| `description` | string | 是 | 不超过 500 字 | E102 |
| `zxm` | string | 是 | `0.5.0`、`>=0.5.0`、`>=0.5.0 <1.0.0` 三种写法 | E102（不是字符串）/ E104（写法不认识或不满足） |
| `loader` | int[] | 是 | 必须含 `1`；`[1,1]` 放行 | E102（不是数组或元素不是整数）/ E104（不含 1） |
| `hotReload` | bool | 否 | 缺省 `false` | E102 |
| `requires` | object[] | 否 | 元素 `{id, version}`，两字段都必填 | E102（结构）/ E110–E114（图阶段） |
| `files` | object[] | 是 | 至少 1 项；元素 `{path, desc?}`，`desc` 可选 | E102；路径不在包内 → E101；写 `.dll` → E144 |

顶层出现不认识的字段直接拒收（E102「不认识的字段：X」）。JSON 不收尾逗号、不收注释。
当前宿主版本是 `0.5.0`（服务端程序集版本取 Major.Minor.Build），`zxm` 必须覆盖它。

## 三、入口类与生命周期 {#p-author-3}

三个方法逐字签名（抄自 `ZincXManagerShared/Plugins/IZxmPlugin.cs`）：

```csharp
IPluginService? Enter(IPluginContext ctx);
void Exit();
string Invoke(string method, string argsJson); // 在 IPluginService 上，不在 IZxmPlugin 上
```

`Enter` 每次加载调一次，返回值是本插件对外暴露的服务，不暴露就返回 `null`；`Exit` 每次卸载调一次。

宿主调用顺序（`PluginHost.cs`）：

1. 走五道门与依赖图，通过后编译。
2. 入口发现：0 个实现 → E141；多于 1 个 → E142；非 public 或无公开无参构造 → E143。
3. 装载每插件独立的可回收 `AssemblyLoadContext`，做 E145 校验，构造入口实例。
4. 调 `Enter`。
5. 退出时先调 `Exit()`，再调 `(入口实例 as IDisposable)?.Dispose()`，再按 `Track` 登记逆序 `Dispose`，最后 `Unload` 并做 10 轮阻塞式 GC 检查。

异常落哪个码：`Enter` 抛 `PluginDependencyException` → E111，状态「编译失败：E111」；`Enter` 抛其它异常 → E163，说明里带异常类型与消息；`Exit`、`Dispose`、单条 `Track` 资源抛异常只记 Error，不中断后续清理；卸载后内存没回收 → E164。

入口类建议 `sealed`；写成未 `sealed` 又没打 `[ZxmPlugin]` 也能加载，但宿主会记一条 Warn。

## 四、对外提供服务 {#p-author-4}

导出单位是命名空间，不是文件。在契约文件顶部写导出标记，命名空间第一段必须是插件 id：

```csharp
using ZincXManager.PluginApi; // 提供 ExportAttribute
[assembly: Export("QqBot")]
namespace QqBot;
public interface IQqBot
{
    void Send(string group, string text); // 返回 void / bool / string / int，参数最多 2 个且都是 string
    int Count(string group);
}
```

id 是 `qqbot`、命名空间是 `QqBot` 可以通过，第一段比较不区分大小写。
导出命名空间里只许放五种东西：`interface`、`enum`、`sealed` 纯数据 `class`、`sealed` 纯数据 `record`、`delegate`；越界的都报 E160（实现类、未 `sealed` 的类、`record struct`、方法、有构造体的类）。
`interface` 里能跨插件调用的成员只有方法（返回 `void` / `bool` / `string` / `int`，参数最多 2 个且都是 `string`）与只读属性（返回 `bool` / `string` / `int`）。
事件在**门 4 就被拒**，报 E160：「导出命名空间 QqBot 里的 IQqBot.Received 是事件，跨插件不支持。跨插件只有单向调用通道，没有反向回调；请改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage」；跨插件只有 `Invoke` 一条单向字符串通道，前置无法反向回调消费者，`Action<T>` 之类的委托也传不过去。带 `set` 的属性同样是 E160，轮不到生成器。
其余越界成员由生成器兜底报错并落 E130：泛型或静态方法 → ZXMGEN021/ZXMGEN027，参数不是 2 个 string → ZXMGEN022，返回类型不在白名单 → ZXMGEN023/ZXMGEN024。规矩是门 4 放行的每种成员生成器都必须能生成，生成器生成不了的门 4 必须拒。

生产者侧写实现类和入口类，实现类必须在**不导出**的命名空间里：

```csharp
using System; // 提供 IDisposable
using QqBot; // 提供 IQqBot
using ZincXManager.PluginApi; // 提供 IZxmPlugin、IPluginContext、IPluginService、ZxmService
namespace QqBotImpl; // 不在导出命名空间里
[ZxmService("qqbot")]
public sealed class QqBotImpl : IQqBot, IDisposable
{
    public void Send(string group, string text) { /* 真实逻辑 */ }
    public int Count(string group) => 0;
    public void Dispose() { }
}
public sealed class QqBotPlugin : IZxmPlugin
{
    private QqBotImpl? _impl; // 同一实例既交宿主回收，又包成服务
    public IPluginService? Enter(IPluginContext ctx)
    {
        _impl = new QqBotImpl();
        ctx.Track(_impl); // 有副作用就交给宿主
        return new __QqBotImplService(_impl); // 生成器产出的服务包装
    }
    public void Exit() => _impl = null;
}
```

服务包装类名由生成器给出：`__` + 实现类名 + `Service`，落在实现类自己的命名空间里。
生成器报错的编号分两族：提供方（`[ZxmService]` 一侧）是 ZXMGEN010–017，消费方（`[ZxmProxy]` 一侧）是 ZXMGEN021–027；同类问题两边编号不同，都在日志里以 E130 出现。
契约文件用到 `Action<>`、`List<>` 这类 System 类型时必须自己写 `using System;`、`using System.Collections.Generic;`：宿主只把导出命名空间的成员注入给消费者，不注入全局 using。

**想跑后台任务**：插件是类库，没有 `Main`，也不接受顶层语句（程序形态一律 `E143`）。常驻轮询、外置安全检查线程这类活，在 `Enter` 里 `new Thread(...)` / `Task.Run(...)` 起来，线程、取消令牌、定时器都交给 `ctx.Track(...)` 登记，退出时按逆序撤销；别在 `Enter` 里写死循环，启动顺序会被卡住。

## 五、依赖别的插件 {#p-author-5}

三步缺一不可：清单声明 `requires`、契约文件里自己写 `using`、写一个 `[ZxmProxy]` 类。

```json
"requires": [ { "id": "qqbot", "version": ">=0.3.0" } ]
```

```csharp
using QqBot; // 契约由宿主注入，不要自己复制接口定义
using ZincXManager.PluginApi; // 提供 IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
namespace WelcomeApp;
[ZxmProxy("qqbot")]
public sealed class QqBotAccess
{
    public IQqBot? Get(IPluginContext ctx) => ctx.Service<IQqBot>("qqbot");
}
public sealed class WelcomePlugin : IZxmPlugin
{
    private IQqBot? _bot; // 前置代理，退出时置空
    public IPluginService? Enter(IPluginContext ctx)
    {
        _bot = new QqBotAccess().Get(ctx);
        _bot?.Send("all", "welcome");
        return null;
    }
    public void Exit() => _bot = null;
}
```

自己复制一份同名接口会与注入进来的定义撞上（CS0101 重复定义），契约只能由宿主注入。

三要素缺一个就调不通：缺 `requires` → E161「using QqBot 但 requires 里没有 qqbot」；缺 `using` → 编译期 CS0246，包在 E130 里；缺 `[ZxmProxy]` 类 → `ctx.Service<T>` 抛 `NoProxy`，说明「没有 [ZxmProxy("qqbot")] 声明」。

宿主加载后做 E145 双向校验，两种都能拒：

- 打了 `[ZxmService("qqbot")]` 却没实现任何导出接口 →「{类型} 打了 [ZxmService("qqbot")] 却没有实现任何导出接口」。
- 实现了导出接口却没打标记 →「实现了 {接口} 却没有 [ZxmService("qqbot")]」。

`ctx.Require("qqbot")` 拿原始 `IPluginService`，自己按方法名调 `Invoke(method, argsJson)`；参数是 JSON 数组，无参传空串或 `"{}"`。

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
4. 文件位置 `<ZXMS 目录>/Config/<id>.ini`，格式与 `config.ini` 同构：一行一条 `键=值`，值后面可以跟 ` &中文名`，中文名只用于控制台表格显示。整份读进内存、整份重写（先落 `.tmp` 再改名）。同一进程里插件看到的与控制台 `config <id>` 看到的是同一份。`Set` 不收会被当成元数据的值：以 `&` 或 `%` 开头、含「空格 + `&`」、含「空格 + `%`」、含「空白 + `#` + 汉字」（旧写法 `#中文名` 的形态）→ 记一条 Warn 后丢弃，不抛、不截断、不落盘（`PluginConfigStore.ContainsMetadataShape`，`PluginConfigStore.cs:225-245`）。理由：这些形态写进文件会被当成中文名或范围，下次读回就被切开，`#中文名` 会被切走、值只剩前半段。键名另有一道守卫：含 `=`、或首尾空白、或以 `#` / `;` 开头一律拒写（`PluginConfigStore.TrySet` 的键检查，`PluginConfigStore.cs:171-181`）。两条拒写日志分别是 `[plugin:<id>] 配置值含 & 或 % 元数据写法，换一个值` 与 `[plugin:<id>] 配置键不能以 # 或 ; 开头，换一个键名`／`配置键不能含 = 或首尾空白，换一个键名`。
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
| E141 | `EntryMissing` | 没有任何类实现 `IZxmPlugin`；`files[]` 全空 | 加一个公开入口类 |
| E142 | `EntryMultiple` | 多于一个类实现 `IZxmPlugin` | 只留一个 |
| E143 | `EntryNotConstructible` | 入口非 public、无公开无参构造、有 `Main` 或顶层语句、构造实例不是 `IZxmPlugin` | 改成 `public sealed class` + 公开无参构造，删掉 `Main` |
| E144 | `ChannelMixed` | `files[]` 里声明了 `.dll` | 源码走 `files[]`，程序集放 `lib/` |
| E145 | `ProxyMismatch` | `[ZxmService]` 与导出接口实现不双向对应 | 实现类打标记且实现导出接口 |
| E146 | `DeadLoop` | 源码里有不会退出的循环（默认全文扫），扫描拒收 | 删掉死循环；确要强启用 `plugins enable <id> -f` |
| E160 | `ContractShape` | 导出命名空间放了实现类/未 `sealed` 类/方法/构造体；接口里写事件或可写属性；消费者 `using` 了前置没导出的命名空间 | 实现挪出导出命名空间；事件改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage |
| E161 | `UsingUndeclared` | `using` 了某前置的导出命名空间，`requires` 里没有它 | 补 `requires` |
| E162 | `InvokeFailed` | 调用 `Invoke` 抛异常 | 让 `Invoke` 内部收住异常，返回值而不是抛 |
| E163 | `EnterFailed` | `Enter` 抛非依赖类异常；载入期构造抛错 | 把 `Enter` 里的初始化包进 try，或 `Track` 资源 |
| E164 | `UnloadResidue` | 退出后装配上下文未回收 | 检查是否把宿主对象或静态字段留住；重启 ZXMS 彻底卸载 |

状态怎么读：`plugins` 每行是 `[plugin] <id> <version> <状态>`，状态取「运行中」「待编译」「已关闭」「已关闭（强制）」「编译失败：EXXX」「未通过检查：EXXX」「卸载残留（内存未释放，重启后彻底卸载）」「临时禁用：缺前置 x / 上游已关闭 x / 前置 x 版本 {版本}，要求 {范围} / 上游编译失败 x（E130） / 上游未就绪 x」。清单里 `hotReload` 写 false 的插件，行尾多一个 ` (不热更)`——`reload <id>` 与 `plugins enable` 会拒它，`plugins disable` 不受限。
模块开关 `fn.plugin` 关闭时，`plugins` 只输出「插件系统未启用（模块 fn.plugin 关闭）」。
手写改包名不是开关：发现阶段只认 `.zip` 与目录，其它后缀的包直接不出现。

## 八、打包与分发 {#p-author-8}

1. zip 形态：`plugin.json` 必须在压缩包最外层，不许再套一层目录；扩展名必须是 `.zip`。
2. 目录形态：目录名随意，`plugin.json` 在目录里。
3. 同 id 多份：按清单里的 `id` 判，不管形态组合，报 E103「出现多份：…」并点名每一个包——一个都不进。只留一份才能加载。
4. 关闭 zip 插件：`plugins disable <id>`，包改名为 `hello.zip.dis`，当场停宿主、沿 `requires` 级联下游；重启后仍是关闭态。`plugins enable <id>` 装回原名。
5. 关闭目录插件：`plugins disable <id>`，改不了名，只记内存态；重启后恢复加载。手写改名不是开关，改后缀只会让包不被发现。
6. `lib/*.dll` 是自带库通道：编译引用集是运行时全量 TPA 减去宿主与契约程序集五个名字（`ZincXManagerServer` / `ZincXManagerOServer` / `ZincXManagerClient` / `ZincXManagerShared` / 旧契约名 `ZincXManager.PluginApi`，`PluginLoadContext.IsHostAssembly`），插件不许绑宿主副本；源码可以直接 `using`，运行期按包内那份字节载入，同名以包内为准。zip 与目录两种形态都支持。把 `.dll` 写进 `files[]` 反而报 E144。包内 `lib/` 里与宿主或契约同名的 dll 不生效（宿主优先）：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerShared`、旧契约名 `ZincXManager.PluginApi`（仅用于挡旧插件包 `lib/` 里的副本，新插件不要再用）这五个名字在编译引用集（`PluginCompiler.cs:244`）与运行期映射（`PluginLoadContext.BuildLibMap`，`PluginLoadContext.cs:165`）都跳过，`_publish-aot.ps1` 发布时也把 `ZincXManager*` 从 `lib/` 滤掉（Linux `:322`、Windows `:477`）。旧插件包 `lib/` 里若带 `ZincXManager.PluginApi.dll`，宿主按旧契约名过滤，不会加载；插件源码继续 `using ZincXManager.PluginApi;` 即可，不需要改命名空间。
7. 其它扩展名（`.bak`、`~$`）当不存在；`plugin.json` 与 `.cs` 之外的文件不参与编译。
8. 包体不设大小上限；编译缓存落在 `plugins/.cache/<id>-<哈希前 8 位>.dll`。

## 九、未确认 {#p-author-9}

1. `IZxmPlugin.cs` 的 `Exit` 注释写「退出：宿主撤销完所有 Track 资源后调用一次」，实现里是先 `Exit()` 再 `Dispose()` 再清 `Track`；本文按实现写。
2. `ctx.Service<T>` 的代理工厂表已接线：`PluginRegistry.CreateHost` 用 `ReadProxyFactories` 反射读 `ZincXManager.PluginApi.Generated.PluginBootstrap.ProxyFactories`，`GeneratorSuite` 与真机各验一遍。
3. E162 已有产码点：`ObservedService.Invoke` 抛异常时记一条诊断再重抛（2026-11-29 `a882a77` 补上）；「只有常量」的说法已过时。
4. `config <插件ID>` 的交互部分已真机跑通（目录形态与 zip 形态各一次）：五列表格、`<键名|中文名> <键值>` 写盘、`exitc` 退出、`config LIBDEMO` 大小写不敏感、`config <不存在的 id>` 报错都有实测记录；中文名从行尾 ` &中文名` 读、改键后中文名保留、类型按值推断（数字/开关/字符串），2026-11-28 21:36 真机日志可查。
5. `lib/*.dll` 两形态都已实测命中包内那份：`PluginLoadContext.Load`（`PluginLoadContext.cs:201-219`）按程序集名取包内字节并 `LoadFromStream`，契约程序集名回 `null`，其余也回 `null`（交默认上下文）。同名以包内为准（宿主与契约同名的五个除外，见第八节第 6 条）；包内同名多份（`lib/A.dll` 与 `lib/sub/A.dll`）按文件名先登记者胜，库表在 `PluginLoadContext.BuildLibMap`（`PluginLoadContext.cs:157`，`:168-169` 写明同名多份只认先登记的那份）。
6. `PluginIdentity` 只剩 `Id` 与 `DisplayName`（F 版没有 api 世代号这个概念）。
7. 契约 `interface` 里写事件会被门 4 拒（E160）；示例包的 `qqbot` 契约已改成 `Send` + `LastMessage`，可直接当前置。
8. 命令与清单的其它条目都已实现：`reload`、`reload <id>`、`plugins info <id>`、`plugins mem`、`plugins errors`、`plugins disable/enable`、`config`、`config <插件ID>`；`hotReload` 为 `false` 的包不许 `reload <id>` 与 `plugins enable`，但 `plugins disable` 照样能关。清单字段与拒收文案以 [CONTRACT.md](contract) 第八节为准。

<!-- generated from docs-internal/plugins/AUTHOR.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
