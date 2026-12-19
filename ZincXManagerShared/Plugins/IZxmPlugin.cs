using System; // 提供 AttributeUsageAttribute

namespace ZincXManager.PluginApi;

/// <summary>
/// 插件入口契约：一个插件程序集里恰好有一个实现该接口的公开类。
/// </summary>
public interface IZxmPlugin
{
    /// <summary>
    /// 进入：宿主完成加载与校验后调用一次，返回值即本插件对外暴露的服务。
    /// </summary>
    /// <param name="ctx">宿主提供的上下文，插件的一切能力都经由它。</param>
    /// <returns>对外暴露的服务；不对外暴露则返回 null。</returns>
    /// <exception cref="PluginDependencyException">依赖不可用，由宿主抛出。</exception>
    IPluginService? Enter(IPluginContext ctx);

    /// <summary>
    /// 退出：宿主撤销完所有 Track 资源后调用一次，实现里不许抛异常。
    /// </summary>
    void Exit();
}

/// <summary>
/// 插件配置视图：一个插件一份文件 <c>Config/&lt;插件 id&gt;.ini</c>，宿主整份读进内存，插件读写的就是这一份。
/// 文件一行一项 <c>键=值</c>，值后可以跟 <c> &amp;中文名</c>（只用于控制台表格显示）；旧写法 <c> #中文名</c> 仍兼容读取。值按原样文本存取，
/// 序列化由插件自己做，宿主不解析成数字或布尔。
/// 有意不给泛型重载：契约面要窄，宿主不必认识插件自己的类型。
/// </summary>
public interface IPluginConfig
{
    /// <summary>读一个键。</summary>
    /// <param name="key">键名。</param>
    /// <returns>该键的文本值；键不存在返回 null。</returns>
    string? Get(string key);

    /// <summary>写一个键，写进去的是文本，宿主不解析。</summary>
    /// <remarks>键或值不合规时宿主拒写并记日志，插件侧没有返回值可判。</remarks>
    /// <param name="key">键名。</param>
    /// <param name="value">值的文本；传 null 删除该键。</param>
    void Set(string key, string? value);
}

/// <summary>
/// 兼容保留的旧版数据目录视图，只暴露绝对路径。新插件使用 <c>IPluginContext.Data</c> 提供的 <c>PluginData</c>。
/// </summary>
public interface IPluginData
{
    /// <summary>数据目录的绝对路径。</summary>
    string Directory { get; }
}

/// <summary>
/// 插件上下文：宿主注入的唯一入口，插件拿到的实例永远非 null。
/// 能力面包括 Self（含 Track）、日志（Log 与 Logger）、Config 和 Data；Require / Service 用于取用依赖。
/// </summary>
public interface IPluginContext
{
    /// <summary>本插件身份，由宿主填写。</summary>
    PluginIdentity Self { get; }

    /// <summary>
    /// 按 id 取前置服务；未在 requires 声明或不可用时抛异常，永不返回 null。
    /// </summary>
    /// <param name="pluginId">被依赖插件的 id。</param>
    /// <exception cref="PluginDependencyException">
    /// 原因可能是 NotDeclared、NotFound、Disabled、LoadFailed、Unavailable 或 Cycle。
    /// </exception>
    IPluginService Require(string pluginId);

    /// <summary>
    /// 按声明契约取前置服务的强类型代理；调用方类上必须有 [ZxmProxy(pluginId)]。
    /// </summary>
    /// <typeparam name="T">由源生成器产出的代理类型。</typeparam>
    /// <param name="pluginId">被依赖插件的 id。</param>
    /// <exception cref="PluginDependencyException">
    /// 除 Require 的原因外，还可能是 ApiMismatch 或 NoProxy。
    /// </exception>
    T Service<T>(string pluginId) where T : class;

    /// <summary>插件配置视图；宿主注入，永远非 null。</summary>
    IPluginConfig Config { get; }

    /// <summary>绑定到本插件的数据存取接口。</summary>
    PluginData Data { get; }

    /// <summary>绑定到本插件的日志器。</summary>
    PluginLog Logger { get; }

    /// <summary>
    /// 登记一个可撤销副作用；宿主保证退出时按登记逆序全部 Dispose。
    /// </summary>
    /// <param name="resource">要登记的副作用句柄。</param>
    /// <exception cref="ArgumentNullException">resource 为 null。</exception>
    /// <exception cref="InvalidOperationException">退出已经开始后再登记。</exception>
    void Track(IDisposable resource);

    /// <summary>
    /// 写一行信息日志。宿主添加插件标签并截断超长行。
    /// </summary>
    /// <param name="message">一行文本；null 记为 (null)。</param>
    void Log(string message);
}

/// <summary>
/// 插件对外暴露的服务视图。调用方只通过 Invoke 走字符串通道，跨插件不传领域类型。
/// </summary>
public interface IPluginService
{
    /// <summary>提供方插件 id。</summary>
    string PluginId { get; }

    /// <summary>
    /// 同步调用一个方法；参数与返回值都是 JSON 文本。
    /// </summary>
    /// <param name="method">方法名。</param>
    /// <param name="argsJson">参数 JSON 数组，按方法签名位置传参；无参传空串或 "{}"。</param>
    /// <returns>结果 JSON 文本。</returns>
    string Invoke(string method, string argsJson);
}
