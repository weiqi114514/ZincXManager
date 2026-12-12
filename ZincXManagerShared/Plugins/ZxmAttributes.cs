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
}

/// <summary>
/// 声明本程序集导出一个契约命名空间；导出单位是命名空间，不是文件。
/// 必打在契约文件顶部：宿主只按这个标记找契约，不再看清单里的文件列表。
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ExportAttribute : Attribute
{
    /// <summary>标记一个导出命名空间。</summary>
    /// <param name="namespace">导出命名空间全名；第一段必须是插件自己的 id。</param>
    public ExportAttribute(string @namespace)
    {
        Namespace = @namespace ?? string.Empty;
    }

    /// <summary>导出命名空间全名。</summary>
    public string Namespace { get; }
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
