using System; // 提供 StringComparison、Array.Empty
using System.Collections.Generic; // 提供 List、IReadOnlyList
using System.Text.Json; // 提供 JsonDocument、JsonElement、JsonException

namespace ZincXManagerServer.Plugins;

/// <summary>requires 里的一条依赖声明。</summary>
internal sealed class PluginRequirement
{
    /// <summary>被依赖插件 id。</summary>
    internal string Id { get; }

    /// <summary>对前置契约版本的要求，缺省 <c>&gt;=0.0.0</c>。</summary>
    internal string Api { get; }

    /// <summary>构造依赖声明。</summary>
    internal PluginRequirement(string id, string api)
    {
        Id = id;
        Api = api;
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
/// 插件清单：字段集冻结，未知字段一律拒收（见 CONTRACT 第六节）。
/// </summary>
internal sealed class PluginManifest
{
    private static readonly HashSet<string> TopFields = new(StringComparer.Ordinal)
    {
        "name", "id", "description", "zxm", "loader", "provides", "requires", "files"
    };

    /// <summary>显示名最大长度。</summary>
    private const int MaxNameLength = 40;

    /// <summary>说明最大长度。</summary>
    private const int MaxDescriptionLength = 500;

    private static readonly HashSet<string> ProvidesFields = new(StringComparer.Ordinal) { "api", "decl" };
    private static readonly HashSet<string> RequiresFields = new(StringComparer.Ordinal) { "id", "api" };
    private static readonly HashSet<string> FileFields = new(StringComparer.Ordinal) { "path", "desc" };

    /// <summary>显示名，1–40 字。</summary>
    internal string Name { get; private init; } = string.Empty;

    /// <summary>插件 id，<c>^[a-z][a-z0-9_]{1,31}$</c>。</summary>
    internal string Id { get; private init; } = string.Empty;

    /// <summary>说明，≤500 字。</summary>
    internal string Description { get; private init; } = string.Empty;

    /// <summary>对服务端版本的要求。</summary>
    internal string Zxm { get; private init; } = string.Empty;

    /// <summary>支持的加载器版本，至少一个。</summary>
    internal IReadOnlyList<int> Loaders { get; private init; } = Array.Empty<int>();

    /// <summary>对外暴露的契约版本；0 表示不对外暴露。</summary>
    internal int ProvidesApi { get; private init; }

    /// <summary>声明契约文件，≤3 个。</summary>
    internal IReadOnlyList<string> ProvidesDecl { get; private init; } = Array.Empty<string>();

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
                    detail = $"不认识的字段：{property.Name}";
                    return null;
                }
            }

            if (!TryReadString(root, "name", out string name, out detail)
                || !TryReadString(root, "id", out string id, out detail)
                || !TryReadString(root, "description", out string description, out detail)
                || !TryReadString(root, "zxm", out string zxm, out detail))
            {
                return null;
            }

            if (name.Length is < 1 or > MaxNameLength)
            {
                detail = $"name 长度必须在 1–{MaxNameLength} 字（当前 {name.Length} 字）";
                return null;
            }

            if (description.Length > MaxDescriptionLength)
            {
                detail = $"description 长度不能超过 {MaxDescriptionLength} 字（当前 {description.Length} 字）";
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
                        detail = $"files 里不认识的字段：{property.Name}";
                        return null;
                    }
                }

                if (!TryReadString(item, "path", out string path, out detail))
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

                    description2 = descElement.GetString();
                }

                files.Add(new PluginFileEntry(path, description2));
            }

            int providesApi = 0;
            List<string> decl = new();
            if (root.TryGetProperty("provides", out JsonElement providesElement))
            {
                if (providesElement.ValueKind != JsonValueKind.Object)
                {
                    detail = "provides 必须是对象";
                    return null;
                }

                foreach (JsonProperty property in providesElement.EnumerateObject())
                {
                    if (!ProvidesFields.Contains(property.Name))
                    {
                        detail = $"provides 里不认识的字段：{property.Name}";
                        return null;
                    }
                }

                if (providesElement.TryGetProperty("api", out JsonElement apiElement))
                {
                    if (apiElement.ValueKind != JsonValueKind.Number || !apiElement.TryGetInt32(out providesApi))
                    {
                        detail = "provides.api 必须是整数";
                        return null;
                    }
                }

                if (providesElement.TryGetProperty("decl", out JsonElement declElement))
                {
                    if (declElement.ValueKind != JsonValueKind.Array)
                    {
                        detail = "provides.decl 必须是数组";
                        return null;
                    }

                    foreach (JsonElement item in declElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            detail = "provides.decl 的元素必须是非空字符串";
                            return null;
                        }

                        decl.Add(item.GetString()!);
                    }
                }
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
                            detail = $"requires 里不认识的字段：{property.Name}";
                            return null;
                        }
                    }

                    if (!TryReadString(item, "id", out string dependencyId, out detail))
                    {
                        return null;
                    }

                    string apiRange = ">=0.0.0";
                    if (item.TryGetProperty("api", out JsonElement rangeElement))
                    {
                        if (rangeElement.ValueKind != JsonValueKind.String)
                        {
                            detail = "requires[].api 必须是字符串";
                            return null;
                        }

                        apiRange = rangeElement.GetString() ?? ">=0.0.0";
                    }

                    requires.Add(new PluginRequirement(dependencyId, apiRange));
                }
            }

            return new PluginManifest
            {
                Name = name,
                Id = id,
                Description = description,
                Zxm = zxm,
                Loaders = loaders,
                ProvidesApi = providesApi,
                ProvidesDecl = decl,
                Requires = requires,
                Files = files
            };
        }
    }

    private static bool TryReadString(JsonElement element, string name, out string value, out string detail)
    {
        value = string.Empty;
        detail = string.Empty;

        if (!element.TryGetProperty(name, out JsonElement property))
        {
            detail = $"缺少必填字段：{name}";
            return false;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            detail = $"{name} 必须是字符串";
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return true;
    }
}
