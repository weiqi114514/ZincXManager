namespace ZincXManager.PluginApi;

/// <summary>插件身份的只读视图；字段由宿主从清单填入，插件无法伪造。</summary>
public readonly struct PluginIdentity
{
    /// <summary>插件 id，清单里的 id 字段。</summary>
    public string Id { get; }

    /// <summary>插件显示名，清单里的 name 字段。</summary>
    public string DisplayName { get; }

    /// <summary>插件实现所依据的契约接口版本，清单里的 provides.api。</summary>
    public int ApiVersion { get; }

    /// <summary>构造身份视图。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="displayName">显示名。</param>
    /// <param name="apiVersion">契约接口版本。</param>
    public PluginIdentity(string id, string displayName, int apiVersion)
    {
        Id = id ?? string.Empty;
        DisplayName = displayName ?? string.Empty;
        ApiVersion = apiVersion;
    }
}
