using System; // 提供 Attribute、AttributeUsageAttribute、AttributeTargets

namespace ZincXManager.PluginApi;

/// <summary>
/// 标记本插件对外暴露服务，供源生成器产出代理与宿主校验入口。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class ZxmServiceAttribute : Attribute
{
    /// <summary>标记一个对外暴露服务的插件实现类。</summary>
    /// <param name="pluginId">服务提供方的插件 id，必须等于清单里的 id。</param>
    public ZxmServiceAttribute(string pluginId)
    {
        PluginId = pluginId ?? string.Empty;
    }

    /// <summary>服务提供方的插件 id。</summary>
    public string PluginId { get; }

    /// <summary>契约接口版本；必须与清单 provides.api 一致，缺省 0 表示未声明。</summary>
    public int Api { get; init; }
}

/// <summary>
/// 标记一个代理类型：声明「我依赖 pluginId 的服务」，由源生成器按 decl 生成成员。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ZxmProxyAttribute : Attribute
{
    /// <summary>标记一个跨插件调用的代理类型。</summary>
    /// <param name="pluginId">被依赖插件的 id。</param>
    public ZxmProxyAttribute(string pluginId)
    {
        PluginId = pluginId ?? string.Empty;
    }

    /// <summary>被依赖插件的 id。</summary>
    public string PluginId { get; }
}

/// <summary>
/// 标记本类是插件入口且有意不 sealed；缺少该标记的未 sealed 入口类只记 warn。
/// </summary>
[AttributeUsage(AttributeTargets.Class)] // Inherited 取默认 true：派生类继承声明
public sealed class ZxmPluginAttribute : Attribute
{
}
