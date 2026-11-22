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
/// 插件上下文：宿主注入的唯一入口，v1 提供身份、依赖获取、副作用登记与一行文本输出。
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

    /// <summary>
    /// 登记一个可撤销副作用；宿主保证退出时按登记逆序全部 Dispose。
    /// </summary>
    /// <param name="resource">要登记的副作用句柄。</param>
    /// <exception cref="ArgumentNullException">resource 为 null。</exception>
    /// <exception cref="InvalidOperationException">退出已经开始后再登记。</exception>
    void Track(IDisposable resource);

    /// <summary>
    /// 写一行日志。宿主加插件前缀并截断超长行；这是 v1 唯一的能力，永远授予。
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

    /// <summary>提供方声明的契约版本。</summary>
    int ApiVersion { get; }

    /// <summary>
    /// 同步调用一个方法；参数与返回值都是 JSON 文本。
    /// </summary>
    /// <param name="method">方法名。</param>
    /// <param name="argsJson">参数 JSON 数组，按方法签名位置传参；无参传空串或 "{}"。</param>
    /// <returns>结果 JSON 文本。</returns>
    string Invoke(string method, string argsJson);
}
