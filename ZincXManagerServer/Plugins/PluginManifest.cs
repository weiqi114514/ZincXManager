using System; // 提供 StringComparison、Array.Empty
using System.Collections.Generic; // 提供 List、IReadOnlyList、HashSet
using System.Text.Json; // 提供 JsonDocument、JsonElement、JsonException
using System.Text.RegularExpressions; // 提供 Regex、RegexOptions
using ZincXManagerShared.Logging; // 提供 LogLine

namespace ZincXManagerServer.Plugins;

/// <summary>requires 里的一条依赖声明。</summary>
internal sealed class PluginRequirement
{
    /// <summary>被依赖插件 id。</summary>
    internal string Id { get; }

    /// <summary>对前置插件自身版本的要求，必填；语法见 <see cref="VersionRange"/>。</summary>
    internal string Version { get; }

    /// <summary>构造依赖声明。</summary>
    internal PluginRequirement(string id, string version)
    {
        Id = id;
        Version = version;
    }
}

/// <summary>files 里的一个文件条目，顺序即编译顺序。</summary>
internal sealed class PluginFileEntry
{
    /// <summary>包内相对路径，统一用 /。</summary>
    internal string Path { get; }

    /// <summary>作者写的说明，可为 null。</summary>
    internal string? Description { get; }

    /// <summary>构造文件条目。</summary>
    internal PluginFileEntry(string path, string? description)
    {
        Path = path;
        Description = description;
    }
}

/// <summary>
/// 插件清单：9 个字段冻结，未知字段一律拒收（见 CONTRACT 第六节）。
/// </summary>
internal sealed class PluginManifest
{
    private static readonly HashSet<string> TopFields = new(StringComparer.Ordinal)
    {
        "name", "id", "version", "description", "zxm", "loader", "hotReload", "requires", "files"
    };

    private static readonly HashSet<string> RequiresFields = new(StringComparer.Ordinal) { "id", "version" };
    private static readonly HashSet<string> FileFields = new(StringComparer.Ordinal) { "path", "desc" };

    private static readonly Regex VersionPattern = new(@"\A\d+\.\d+\.\d+\z", RegexOptions.CultureInvariant);
    private static readonly Regex LineBreakPattern = new(@"[\r\n\f\u0085\u2028\u2029]+", RegexOptions.CultureInvariant);

    /// <summary>显示名最大长度。</summary>
    private const int MaxNameLength = 40;

    /// <summary>说明最大长度。</summary>
    private const int MaxDescriptionLength = 500;

    /// <summary>显示名，1–40 字。</summary>
    internal string Name { get; private init; } = string.Empty;

    /// <summary>插件 id，<c>\A[a-z][a-z0-9_]{1,31}\z</c>。</summary>
    internal string Id { get; private init; } = string.Empty;

    /// <summary>插件自身版本号，三段整数；这是唯一版本概念，没有 api 世代号。</summary>
    internal string Version { get; private init; } = string.Empty;

    /// <summary>说明，≤500 字。</summary>
    internal string Description { get; private init; } = string.Empty;

    /// <summary>对服务端版本的要求。</summary>
    internal string Zxm { get; private init; } = string.Empty;

    /// <summary>支持的加载器版本，至少一个。</summary>
    internal IReadOnlyList<int> Loaders { get; private init; } = Array.Empty<int>();

    /// <summary>是否允许热重载；缺省 false，false 时禁止 reload 与 enable（禁止加法）。</summary>
    internal bool HotReload { get; private init; }

    /// <summary>依赖声明。</summary>
    internal IReadOnlyList<PluginRequirement> Requires { get; private init; } = Array.Empty<PluginRequirement>();

    /// <summary>参与编译的文件，顺序即编译顺序。</summary>
    internal IReadOnlyList<PluginFileEntry> Files { get; private init; } = Array.Empty<PluginFileEntry>();

    /// <summary>包的物理位置（zip 文件或解包目录），只用于日志与展示；包内相对路径的基准是清单在包内的路径，不是这个字段。</summary>
    internal string PackagePath { get; set; } = string.Empty;

    /// <summary>服务端当前版本，取程序集版本；与清单 zxm 比较。</summary>
    internal static string HostVersion
    {
        get
        {
            Version? version = typeof(PluginManifest).Assembly.GetName().Version;
            return version == null
                ? "0.0.0"
                : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    /// <summary>
    /// 解析清单文本，只做结构与类型校验；语义校验在 PluginGate。
    /// </summary>
    /// <param name="json">plugin.json 全文。</param>
    /// <param name="errorCode">失败时的错误码。</param>
    /// <param name="detail">失败时的说明。</param>
    /// <returns>成功返回清单，失败返回 null。</returns>
    internal static PluginManifest? TryParse(string? json, out string errorCode, out string detail)
    {
        errorCode = PluginErrors.ManifestInvalid;
        detail = string.Empty;

        if (string.IsNullOrWhiteSpace(json))
        {
            errorCode = PluginErrors.ManifestInvalid;
            detail = "plugin.json 是空的";
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
        }
        catch (JsonException ex)
        {
            errorCode = PluginErrors.ManifestInvalid;
            // 不透库的英文原文，作者只看中文提示与大致行号
            detail = ex.LineNumber is null
                ? "plugin.json 不是合法 JSON：语法错误或嵌套深度超过上限"
                : $"plugin.json 不是合法 JSON：语法错误或嵌套深度超过上限（第 {ex.LineNumber + 1} 行）";
            return null;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                detail = "plugin.json 顶层必须是对象";
                return null;
            }

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!TopFields.Contains(property.Name))
                {
                    detail = $"不认识的字段：{LogLine.Single(property.Name)}";
                    return null;
                }
            }

            if (!TryReadString(root, "name", out string name, out detail)
                || !TryReadString(root, "id", out string id, out detail)
                || !TryReadString(root, "version", out string version, out detail)
                || !TryReadString(root, "description", out string description, out detail, allowLineBreaks: true)
                || !TryReadString(root, "zxm", out string zxm, out detail))
            {
                return null;
            }

            if (name.Length is < 1 or > MaxNameLength)
            {
                detail = $"name 长度必须在 1–{MaxNameLength} 字（当前 {name.Length} 字）";
                return null;
            }

            description = LineBreakPattern.Replace(description, " ");
            if (description.Length > MaxDescriptionLength)
            {
                detail = $"description 长度不能超过 {MaxDescriptionLength} 字（当前 {description.Length} 字）";
                return null;
            }

            if (!VersionPattern.IsMatch(version))
            {
                detail = $"version 必须是三段整数：0.3.1（当前 {LogLine.Single(version)}）";
                return null;
            }

            if (!root.TryGetProperty("loader", out JsonElement loaderElement)
                || loaderElement.ValueKind != JsonValueKind.Array)
            {
                detail = "loader 必须是数组";
                return null;
            }

            List<int> loaders = new();
            foreach (JsonElement item in loaderElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int loader))
                {
                    detail = "loader 的元素必须是整数";
                    return null;
                }

                loaders.Add(loader);
            }

            bool hotReload = false; // 缺省不许热重载：多一个能改的开关就多一个能改坏的现场
            if (root.TryGetProperty("hotReload", out JsonElement hotReloadElement))
            {
                if (hotReloadElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    detail = "hotReload 必须是 true 或 false";
                    return null;
                }

                hotReload = hotReloadElement.GetBoolean();
            }

            if (!root.TryGetProperty("files", out JsonElement filesElement)
                || filesElement.ValueKind != JsonValueKind.Array)
            {
                detail = "files 必须是数组";
                return null;
            }

            List<PluginFileEntry> files = new();
            foreach (JsonElement item in filesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    detail = "files 的元素必须是对象";
                    return null;
                }

                foreach (JsonProperty property in item.EnumerateObject())
                {
                    if (!FileFields.Contains(property.Name))
                    {
                        detail = $"files 里不认识的字段：{LogLine.Single(property.Name)}";
                        return null;
                    }
                }

                string entryField = $"files[{files.Count}]";
                if (!TryReadString(item, "path", out string path, out detail, entryField))
                {
                    return null;
                }

                string? description2 = null;
                if (item.TryGetProperty("desc", out JsonElement descElement))
                {
                    if (descElement.ValueKind != JsonValueKind.String)
                    {
                        detail = "files[].desc 必须是字符串";
                        return null;
                    }

                    description2 = descElement.GetString() ?? string.Empty;
                    if (!RejectLineBreaks(description2, $"{entryField}.desc", out detail))
                    {
                        return null;
                    }
                }

                files.Add(new PluginFileEntry(path, description2));
            }

            // 空 files 能过门禁却编译出空程序集，最后 E141 报「0 个」把服主引到错方向，在清单这一层就拦
            if (files.Count == 0)
            {
                detail = "files 至少要 1 项";
                return null;
            }

            List<PluginRequirement> requires = new();
            if (root.TryGetProperty("requires", out JsonElement requiresElement))
            {
                if (requiresElement.ValueKind != JsonValueKind.Array)
                {
                    detail = "requires 必须是数组";
                    return null;
                }

                foreach (JsonElement item in requiresElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        detail = "requires 的元素必须是对象";
                        return null;
                    }

                    foreach (JsonProperty property in item.EnumerateObject())
                    {
                        if (!RequiresFields.Contains(property.Name))
                        {
                            detail = $"requires 里不认识的字段：{LogLine.Single(property.Name)}";
                            return null;
                        }
                    }

                    string entryField = $"requires[{requires.Count}]";
                    if (!TryReadString(item, "id", out string dependencyId, out detail, entryField))
                    {
                        return null;
                    }

                    // 不填范围就不给默认值：默认值会让「没写」看起来像「写了」，依赖判定失去依据
                    if (!TryReadString(item, "version", out string requirementVersion, out detail, entryField,
                            invalidDetail: "requires 缺少必填字段：version"))
                    {
                        return null;
                    }

                    requires.Add(new PluginRequirement(dependencyId, requirementVersion));
                }
            }

            errorCode = string.Empty; // 成功路径必须清空，否则调用方拿到的仍是入口处的 E102
            return new PluginManifest
            {
                Name = name,
                Id = id,
                Version = version,
                Description = description,
                Zxm = zxm,
                Loaders = loaders,
                HotReload = hotReload,
                Requires = requires,
                Files = files
            };
        }
    }

    private static bool TryReadString(JsonElement element, string name, out string value, out string detail,
        string? entryField = null, bool allowLineBreaks = false, string? invalidDetail = null)
    {
        value = string.Empty;
        detail = string.Empty;

        if (!element.TryGetProperty(name, out JsonElement property))
        {
            detail = invalidDetail ?? $"缺少必填字段：{name}";
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            detail = invalidDetail ?? $"{name} 必须是字符串";
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return allowLineBreaks || RejectLineBreaks(value, entryField is null ? name : $"{entryField}.{name}", out detail);
    }

    private static bool RejectLineBreaks(string value, string field, out string detail)
    {
        detail = string.Empty;
        if (!LineBreakPattern.IsMatch(value)) return true;
        detail = $"{field} 不能包含换行";
        return false;
    }
}
