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

`ZxmPluginAttribute` 的 `Inherited` 取默认值 `true`，派生类继承该声明。

## 二、语义细则 {#p-contract-2}

### Enter / Exit

| 成员 | 行为 | 出错 |
|---|---|---|
| `Enter(ctx)` | 过完门禁、装配、入口发现、服务标记校验后调一次。返回值就是本包对外的服务，不暴露返回 `null` | 抛 `PluginDependencyException` → `E111`，说明 `依赖 {插件id} 不可用（{Reason}）：{异常消息}`；抛别的 → `E163`，说明 `{异常类型名}: {异常消息}`。两种都落状态「编译失败」，宿主不崩 |
| `Exit()` | 调用顺序：`Exit()` → 入口实例的 `IDisposable.Dispose()` → `Track` 逆序撤销 → 卸装配上下文 | 抛异常只记日志，后面的清理照常走。同一宿主最多真正拆解一次，后来的调用方拿到同一个结论 |

> `IZxmPlugin.Exit` 的接口注释写「宿主撤销完所有 Track 资源后调用一次」，与实现顺序相反，以实现的顺序为准（先 `Exit`）。

### 上下文七成员

| 成员 | 行为 | 出错 / 边界 |
|---|---|---|
| `Self` | `PluginIdentity`，`Id` 取清单 `id`，`DisplayName` 取清单 `name` | 没有 api 世代号，身份里没有版本位 |
| `Require(id)` | 取前置的原始服务 `IPluginService`，永不返回 `null` | 按顺序判定，命中即抛 `PluginDependencyException`，见下表 |
| `Service<T>(id)` | 取前置的强类型代理 | 没打 `[ZxmProxy(id)]` → `NoProxy`；代理转不成 `T` → `ApiMismatch` |
| `Config` | 本插件配置，`Get` / `Set` | 见下条 Config 细则 |
| `Data` | `Directory` 给 `Data/plugins/<id>/` 的绝对路径 | 第一次取值时建目录；建失败只记日志，仍把路径给出 |
| `Track(res)` | 登记可撤销副作用，按登记顺序保存、撤销时逆序 | 传 `null` → `ArgumentNullException`；退出已开始后登记 → `InvalidOperationException`：`插件 {id} 已开始退出，不能再登记副作用` |
| `Log(msg)` | 整行 `[plugin:{id}] {内容}`，走 Info 级 | `null` 记 `(null)`；含前缀超过 500 字截断并追加 `…` |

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
- 不做 `stdout` 当服务：插件写自己的目录，通过 `Config` 与 `Data` 落地，不往宿主控制台抢输出。

<!-- generated from docs-internal/plugins/CONTRACT.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
