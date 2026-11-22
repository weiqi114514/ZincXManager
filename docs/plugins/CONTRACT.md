# ZXM 插件系统 · 冻结契约

> 本文是唯一权威。其余文档与此冲突时，以本文为准。
> 本文每一条都是承诺：改动即破坏兼容，必须有人拍板。

## 一、机制契约（C1–C15）

C1  唯一配置开关是 fn.plugin。插件本身不吃任何配置开关，只吃文件名。
C2  物理开关：正常包=开；关闭后缀=关；开+关并存→关(fail-closed)；其它后缀忽略（当不存在）。
C3  绝不持有文件句柄（全内存读：ReadAllBytes → MemoryStream → ZipArchive）。
C4  所有通道共用同一 ALC 与同一入口契约。
C5  零执行：编译与校验全部在加载前完成。
C6  先编后卸：新版本编译通过才卸载旧实例。
C7  卸载残留如实显示，不假装成功。
C8  改动面：服务端 3 文件 + 新目录；客户端 1 处。
C9  插件不是 ModuleDef，不进 ModuleCatalog，modules= 里永远没有 plugins.*。
C10 不加 MSBuild target，所有生成物编译期进源码。
C11 单文件发布 + 契约程序集 ExcludeFromSingleFile。
C12 失败分类表冻结（编号自定，分类不许增删）。
C13 依赖图先于加载。前置不可用时下游不加载，而非加载后抛错。
C14 跨插件只过字符串 + PluginApi 定义的类型（非领域类型、非对方自定义类型）。
C15 前置卸载残留时，下游禁止重新加载。

## 二、接口约束（I1–I4）

I1  插件必须能让宿主发现，且恰好一个入口；宿主不接受「程序」（带 Main / 顶层语句）。
I2  跨边界数据不得使用领域类型，也不得要求宿主解释载荷语义。
I3  任何副作用必须经宿主返回的句柄登记（Track），宿主能单方面全部撤销。
I4  生命周期只有两个动词：一次进入（Enter）、一次退出（Exit）。不许有第三个。

推论（来自 I2）：允许 PluginApi 的类型、string、值类型、契约 decl 里声明的 POCO；
不允许任何一方插件自定义类型直传（两个 ALC 无类型身份）。

## 三、技术前提（P1–P3）

P1  所有插件 ALC 对 ZincXManager.PluginApi 的 Load 一律返回 null（委托默认上下文），全进程只有一份类型实例。
P2  跨插件只发代理，不发裸实例：调用方拿到的是自己程序集里生成的代理类，背后是宿主包装过的调用句柄。
P3  跨插件调用同步，禁止 async / Task：挂起的 continuation 会钉住发起方 ALC。

违反 P1 的后果：各 ALC 各有一份 IZxmPlugin，强转失败。
违反 P2 的后果：前置卸载后调用方仍拿着旧实例，访问已释放 ALC，进程崩。
违反 P3 的后果：Unload() 后 IsAlive 仍为 true，热重载静默失效。

## 四、接口面全文（逐字，不许增删成员）

```csharp
namespace ZincXManager.PluginApi;

public interface IZxmPlugin
{
    IPluginService? Enter(IPluginContext ctx);
    void Exit();
}

public interface IPluginContext
{
    PluginIdentity Self { get; }
    IPluginService Require(string pluginId);
    T Service<T>(string pluginId) where T : class;
    void Track(IDisposable resource);
    void Log(string message);
}

public interface IPluginService
{
    string PluginId   { get; }
    int    ApiVersion { get; }
    string Invoke(string method, string argsJson);
}

public readonly struct PluginIdentity
{
    public string Id          { get; }
    public string DisplayName { get; }
    public int    ApiVersion  { get; }
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class ZxmServiceAttribute : Attribute
{
    public ZxmServiceAttribute(string pluginId);
    public int Api { get; init; }
}

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class ZxmProxyAttribute : Attribute
{
    public ZxmProxyAttribute(string pluginId);
}

[AttributeUsage(AttributeTargets.Class)]
public sealed class ZxmPluginAttribute : Attribute
{
}

public enum DependencyFailure
{
    NotDeclared, NotFound, Disabled, LoadFailed,
    Cycle, ApiMismatch, NoProxy, Unavailable
}

public sealed class PluginDependencyException : Exception
{
    public string            PluginId { get; }
    public DependencyFailure Reason   { get; }
}
```

## 五、语义细则

### Enter

- 宿主在 ALC 加载、入口发现通过后调用一次。
- 返回值 = 本插件对外暴露的服务；不对外暴露返回 null。
- 抛异常 → 本插件加载失败（E161），宿主不会调用 Exit。

### Exit

- 宿主已按 Track 逆序撤销全部资源之后调用。
- 不许抛（抛了只记日志，不影响后续卸载步骤）。
- 每次加载最多调用一次。

### Self

- Id / DisplayName / ApiVersion 由宿主从 manifest 填入，插件无法伪造。

### Require(string pluginId)

- 返回值永不为 null。
- 未在 requires 声明 → NotDeclared。
- 包不存在 → NotFound。
- 物理关闭 → Disabled。
- 前置加载失败 → LoadFailed。
- 运行期已卸载 / 已 Exit → Unavailable。
- 依赖成环（在 Enter 期间不可能出现，防御性保留）→ Cycle。
- 全部抛 PluginDependencyException。

### Service<T>(string pluginId)

- 需要调用方类上有 [ZxmProxy(pluginId)]，且该前置声明了 decl → 否则 NoProxy。
- 其余失败语义同 Require。
- 返回的代理背后是宿主包装过的调用句柄（P2）。
- T 必须在编译期解析（生成器产出 ProxyFactories[pluginId]）。

### Track(IDisposable)

- 登记副作用，宿主保证 Exit 时按逆序全部 Dispose。
- 单个 Dispose 抛异常 → 记日志，继续撤其余。
- Exit 已开始后再调 → 抛 InvalidOperationException（不许静默丢弃）。
- null 参数 → 抛 ArgumentNullException。

### Log(string message)

- 把一行文本交给宿主，宿主加前缀写入现有日志：`[plugin:<id>] <message>`。
- 永远授予，不需要权限、不需要配置。
- 单行截断到 500 字符（含前缀），超出加 `…`。
- null → 写 `(null)`，不抛。
- 线程：可能在任意线程被调用，宿主实现必须线程安全。
- 这是 v1 唯一的能力。

### [ZxmPlugin]

- 标在插件入口类上，声明「这个类是被有意保留的入口」，供入口发现区分「有意不 sealed」与「疑似漏写 sealed」。
- 无参数；AllowMultiple = false；Inherited 取默认 true，派生类继承该声明。
- 入口发现：候选类型未 sealed 且没有 [ZxmPlugin] → 只记 warn，不影响加载。
- 不授予任何能力（v1 仍只有 Log），也不改变 Enter / Exit 的调用路径。
- 加它属第十三节表格第 2 行「给 PluginApi 加一个可选特性」：兼容变更。

## 六、manifest 规范

```json
{
  "name": "欢迎",
  "id": "welcome",
  "description": "进服欢迎语。联系 QQ：123456",
  "zxm": ">=0.5.0",
  "loader": [1],

  "provides": { "api": 2, "decl": ["contract/welcome.decl.cs"] },

  "requires": [
    { "id": "qqbot", "api": ">=2.0.0 <3.0.0" }
  ],

  "files": [
    { "path": "src/welcome.cs", "desc": "入口" }
  ]
}
```

| 字段 | 必填 | 类型 | 校验 |
|---|---|---|---|
| name | 是 | string | 1–40 字 |
| id | 是 | string | `^[a-z][a-z0-9_]{1,31}$`；以它为准，与目录/文件名无关 |
| description | 是 | string | ≤500 字；唯一能装下联系信息的地方 |
| zxm | 是 | 范围串 | 见第七节 |
| loader | 是 | int[] | 至少一个 ∈ {1} |
| provides.api | 可选 | int ≥0 | 缺省 0 = 不对外暴露 |
| provides.decl | 可选 | string[] | ≤3 个、总 ≤64 KB、每文件 ≤1 |
| requires[] | 可选 | 数组 | id 必填；api 可选，缺省 `>=0.0.0` |
| files[] | 是 | 数组 | path 必填、desc 可选；执行顺序 = 数组顺序 |

四条拒收：requires[].id == 自己 id（E113）；同一 id 重复（E114）；
provides.api 非整数或负数（E102）；有 decl 但 api=0（E122）。

## 七、版本范围（唯一解析器，zxm 与 api 共用）

```
"0.5.0"              精确
">=0.5.0"            下限（含）
">=0.5.0 <1.0.0"     区间（空格 = AND）
```

- 不支持 `^` `~` `*` `||` `-beta`。
- 三段整数逐段数值比较：`0.5 < 0.10`（字符串比较会错）。
- 解析失败 → IsSupported=false + 原样显示，不许猜。

## 八、八道门（顺序固定，失败即停该包）

| # | 判定 | 错误码 |
|---|---|---|
| 1 | 能读到 plugin.json（允许一层包装目录；两层以上报错） | E101 |
| 2 | JSON 可解析、字段集与类型正确；包内条目名归一化后同名（重复条目）同样归此处拒 | E102 |
| 3 | id 合法且不与内置 / 已发现重复 | E103 |
| 4 | zxm 包含当前版本 | E104 |
| 5 | loader 至少一个 ∈ {1} | E104 |
| 6 | 条目 ≤64、单文件 ≤256 KB、总计 ≤2 MB、路径深度 ≤3、无 .. / 绝对路径 / 盘符；非 .cs / .json 忽略 | E105 |
| 7 | files[] 每个路径存在；未列出的 .cs 存在时 warn（不失败）；.dll 等预编译产物 v1 不支持，文案要说明白，不许写成「不在包里」 | E102 |
| 8 | provides.api 与 provides.decl 一致 | E122 |

## 九、图阶段

```
输入：N 个通过门禁的 Manifest
输出：Order（拓扑序）+ Rejects（id → 原因 + 错误码）
算法：Kahn；同层并列按 id 字典序（Ordinal）
检测顺序：自依赖 → 重复声明 → 缺失 → 范围不相交 → 环
```

环的错误文案（逐字）：

```
拒绝加载：检测到循环依赖 a → b → c → a
涉及的 3 个插件都不会被加载。请断开其中一条 requires。
```

级联五情形：

| 情形 | 行为 | 服主看到 |
|---|---|---|
| 前置物理关闭 | 下游根本不加载（不编译） | `等待依赖：上游已关闭 qqbot` |
| 前置加载失败 | 下游不加载，链式打印 | `上游加载失败：qqbot（编译失败 E141）` |
| 前置运行期消失 | 逆拓扑序级联卸载下游 | `上游已卸载：qqbot` |
| 前置恢复 | 按拓扑序自动重载下游 | 恢复正常 |
| 前置卸载残留 | 下游禁止加载 | `上游待重启（内存未释放）` |

## 十、状态机与文案

```
Discovered → Rejected(终态，直到文件变化)
           → WaitingDeps → Compiling → Running → Stopped(物理关闭) → Residue(卸载残留)
                                  ↘ CompileFailed(保留旧实例)
```

五档对外文案（逐字）：

```
运行中
编译失败：E13x
待编译
已关闭（物理）
未通过检查：E1xx
等待依赖：上游已关闭 <id>
卸载残留（内存未释放，重启后彻底卸载）
```

「消失了」与「在但不兼容」是天壤之别 —— 不兼容的包必须仍出现在列表里。

## 十一、错误码表（C12：分类冻结，不许新增段）

| 段 | 类别 | 成员 |
|---|---|---|
| E10x | 包 / 清单 | E101 包损坏、E102 清单非法、E103 id 非法/重复、E104 版本不符、E105 包不安全 |
| E11x | 依赖 | E110 环、E111 缺失、E112 范围不符、E113 自依赖、E114 重复声明 |
| E12x | decl | E120 decl 非法、E121 decl 超限、E122 decl 与 api 不一致 |
| E13x | 编译 | E130 编译错误、E131 超行数、E132 超时、E133 通道混用 |
| E14x | 入口 / 契约 | E141 无入口、E142 多入口、E143 无公开无参构造、E144 api 声明漂移、E145 NoProxy |
| E15x | 禁用 API | E150 反射、E151 P/Invoke、E152 进程退出、E153 线程/定时器、E154 Task.Run、E155 Assembly.Load、E156 GC/AppDomain |
| E16x | 运行 | E161 Enter 抛异常、E162 Invoke 抛异常、E163 卸载残留 |

## 十二、卸载顺序（不可调换）

```
① 按 Track 逆序 Dispose（每个包 try/catch）
② 清空本插件注册的全部命令名
③ ALC.Unload() → GC.Collect + WaitForPendingFinalizers ×2 → 检查 IsAlive
④ IsAlive 仍真 → 状态 Residue，如实显示，不许假装成功
```

## 十三、契约的变更流程

| 想改 | 允许吗 |
|---|---|
| 给 IPluginContext 加一个接口成员 | 打断性变更。必须走能力面三信号，且发版说明中标注 |
| 给 PluginApi 加一个可选特性 | 兼容（默认值） |
| 给 manifest 加字段 | 破坏（门 2 字段集冻结）。必须同时改 8 道门 + 文档 + 全体示例 |
| 加错误码段 | 不许（C12）。只能在现有段内加编号 |
| 改状态文案 | 不许（OPS 文档与测试断言依赖逐字） |
| 改 Track 撤销顺序 | 不许（I3） |
| 改 ALC 委托规则（P1） | 不许（类型身份） |

已记录的变更：

| 日期 | 变更 | 类型 | 说明 |
|---|---|---|---|
| 2026-11-22 | 新增 [ZxmPlugin] 标记特性 | 兼容（本表第 2 行） | 入口发现用；无参数、不授予能力、不影响 Enter/Exit |
| 2026-11-22 | 接受 ZxmServiceAttribute.PluginId / ZxmProxyAttribute.PluginId 只读属性与两个特性的公开构造 | 实现必需 | 第四节代码块按签名书写；落地时补构造与取参属性，成员语义不变 |
| 2026-11-22 | 两个特性标 Inherited = false（ZxmProxyAttribute 另带 AllowMultiple = true） | 语义澄清 | 派生类不继承服务/代理声明，避免跨类型串味 |
| 2026-11-22 | 行数上限口径 = 代码行（不含空行与纯注释行） | 口径澄清 | 中文 /// 注释是代码规范强制项，不占代码行预算 |

## 十四、一句话

> 这 15 条 C + 4 条 I + 3 条 P 是整套系统里唯一不能商量的部分。
> 框架代码写得丑可以重写，契约错了要养两年。
