using System; // 提供 Array、StringComparison
using System.Collections.Generic; // 提供 List、HashSet、IReadOnlyCollection
using System.IO; // 提供 File、Directory
using System.Text.RegularExpressions; // 提供 Regex、RegexOptions

namespace ZincXManagerServer.Plugins;

/// <summary>包内一个参与编译与限额复查的文件（只含 .cs 与 .json）。</summary>
internal sealed class PluginPackageFile
{
    /// <summary>构造文件条目。</summary>
    internal PluginPackageFile(string path, int length)
    {
        Path = path;
        Length = length;
    }

    /// <summary>包内相对路径，已用 / 归一化。</summary>
    internal string Path { get; }

    /// <summary>字节数。</summary>
    internal int Length { get; }
}

/// <summary>
/// 门禁的输入视图：把已打开的包拍成快照，单测可以直接构造越界包喂给 Gate。
/// </summary>
internal sealed class PluginPackageView
{
    /// <summary>清单在包内的相对路径。</summary>
    internal string ManifestPath { get; init; } = string.Empty;

    /// <summary>清单原文。</summary>
    internal string ManifestText { get; init; } = string.Empty;

    /// <summary>包内全部 .cs 与 .json 条目（含长度）。</summary>
    internal IReadOnlyList<PluginPackageFile> Files { get; init; } = Array.Empty<PluginPackageFile>();
}

/// <summary>一道门的结果：通过时带出清单，失败时带错误码与一句话说明。</summary>
internal sealed class PluginGateResult
{
    /// <summary>清单在包内的相对路径。</summary>
    internal string ManifestPath { get; set; } = string.Empty;

    /// <summary>过门后的清单；失败时为 null。</summary>
    internal PluginManifest? Manifest { get; set; }

    /// <summary>包来源；单测直接构造视图时可能为 null。</summary>
    internal PluginSource? Source { get; set; }

    /// <summary>错误码；通过时为空串。</summary>
    internal string ErrorCode { get; set; } = string.Empty;

    /// <summary>失败说明或额外提示。</summary>
    internal string Detail { get; set; } = string.Empty;

    /// <summary>不阻断加载的提示（如未列进 files 的源码）。</summary>
    internal List<string> Warnings { get; } = new();

    /// <summary>八道门是否全部通过。</summary>
    internal bool Passed => ErrorCode.Length == 0;

    /// <summary>记一次失败，后续门不再执行。</summary>
    internal void Fail(string errorCode, string detail)
    {
        ErrorCode = errorCode;
        Detail = detail;
    }
}

/// <summary>
/// 八道门：顺序固定，任一失败即停。第 1 道门负责打开包并定位清单，
/// 第 6 道门对已打开的包做限额与路径的防御性复查（打开时的权威判定在 PluginSource）。
/// </summary>
internal static class PluginGate
{
    /// <summary>合法加载器版本（当前只有 1）。</summary>
    internal const int LoaderVersion = 1;

    private static readonly Regex IdPattern = new("^[a-z][a-z0-9_]{1,31}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// 从包路径走完八道门。
    /// </summary>
    /// <param name="packagePath">zip 文件或解包目录。</param>
    /// <param name="reservedIds">已占用的 id：内置模块 id 与已发现的插件 id，可为 null。</param>
    internal static PluginGateResult Check(string packagePath, IReadOnlyCollection<string>? reservedIds)
    {
        var failed = new PluginGateResult();
        PluginSource? source = OpenSource(packagePath, failed);
        if (source is null) return failed;
        if (!source.TryFindManifest(out string manifestPath, out string detail))
        {
            failed.Fail(PluginErrors.PackageBroken, detail);
            return failed;
        }

        return Evaluate(Snapshot(source, manifestPath), reservedIds, source);
    }

    /// <summary>
    /// 对已拍好的视图跑第 2–8 道门；单测用它构造越界包，不依赖文件系统。
    /// </summary>
    /// <param name="view">包快照。</param>
    /// <param name="reservedIds">已占用的 id，可为 null。</param>
    /// <param name="source">真实包来源，可为 null。</param>
    internal static PluginGateResult Evaluate(PluginPackageView view, IReadOnlyCollection<string>? reservedIds, PluginSource? source = null)
    {
        var result = new PluginGateResult { ManifestPath = view.ManifestPath, Source = source };
        if (!GateStructure(view, result)) return result;
        if (!GateIdentity(result, reservedIds)) return result;
        if (!GateZxmVersion(result)) return result;
        if (!GateLoader(result)) return result;
        if (!GateLimits(view, source, result)) return result;
        if (!GateFiles(view, source, result)) return result;
        GateDeclApi(result);
        if (result.Passed && source is not null) result.Manifest!.PackagePath = source.Location;
        return result;
    }

    /// <summary>第 1 道门：打开包（E101 读不了，E105 包不安全）。</summary>
    private static PluginSource? OpenSource(string packagePath, PluginGateResult result)
    {
        string errorCode = PluginErrors.PackageBroken;
        string detail = string.Empty;
        PluginSource? source;
        if (Directory.Exists(packagePath))
        {
            // 容量违规交给门 6 按门序判，这里只拒安全违规
            source = PluginSource.OpenDirectory(packagePath, out errorCode, out detail, deferLimits: true);
        }
        else if (File.Exists(packagePath))
        {
            source = PluginSource.OpenZip(packagePath, out errorCode, out detail, deferLimits: true);
        }
        else
        {
            result.Fail(PluginErrors.PackageBroken, "既不是文件也不是目录：" + packagePath);
            return null;
        }

        if (source is null) result.Fail(errorCode, detail);
        return source;
    }

    private static PluginPackageView Snapshot(PluginSource source, string manifestPath)
    {
        var files = new List<PluginPackageFile>(source.Entries.Count); // 全部条目的路径与长度
        foreach (string path in source.Entries)
        {
            byte[]? bytes = source.ReadBytes(path);
            files.Add(new PluginPackageFile(path, bytes?.Length ?? 0));
        }

        return new PluginPackageView
        {
            ManifestPath = manifestPath,
            ManifestText = source.ReadText(manifestPath) ?? string.Empty,
            Files = files,
        };
    }

    /// <summary>第 2 道门：清单可解析、字段集与类型正确、requires 字段集与类型（E102）；自依赖与重复声明属图阶段（DependencyGraph.cs）判。</summary>
    private static bool GateStructure(PluginPackageView view, PluginGateResult result)
    {
        PluginManifest? manifest = PluginManifest.TryParse(view.ManifestText, out string errorCode, out string detail);
        if (manifest is null)
        {
            result.Fail(errorCode, detail);
            return false;
        }

        if (manifest.ProvidesApi < 0)
        {
            result.Fail(PluginErrors.ManifestInvalid, $"provides.api 不能是负数：{manifest.ProvidesApi}");
            return false;
        }

        // 自依赖 / requires 重复声明属图阶段（E113 / E114），门 2 不判：分层由 DependencyGraph 独占
        result.Manifest = manifest;
        return true;
    }

    /// <summary>第 3 道门：id 合法且不与内置/已发现重复（E103）。</summary>
    private static bool GateIdentity(PluginGateResult result, IReadOnlyCollection<string>? reservedIds)
    {
        PluginManifest manifest = result.Manifest!;
        if (!IdPattern.IsMatch(manifest.Id))
        {
            result.Fail(PluginErrors.IdInvalid, $"id 不合法（要求 ^[a-z][a-z0-9_]{{1,31}}$）：{manifest.Id}");
            return false;
        }

        if (reservedIds is null) return true;
        foreach (string reserved in reservedIds)
        {
            if (!string.Equals(reserved, manifest.Id, StringComparison.Ordinal)) continue;
            result.Fail(PluginErrors.IdInvalid, $"id 已被占用：{manifest.Id}");
            return false;
        }

        return true;
    }

    /// <summary>第 4 道门：zxm 范围包含当前服务端版本（E104）。</summary>
    private static bool GateZxmVersion(PluginGateResult result)
    {
        PluginManifest manifest = result.Manifest!;
        VersionRange range = VersionRange.Parse(manifest.Zxm);
        if (!range.IsSupported)
        {
            result.Fail(PluginErrors.VersionMismatch, $"zxm 写法不认识（只支持 0.5.0 / >=0.5.0 / >=0.5.0 <1.0.0）：{manifest.Zxm}");
            return false;
        }

        if (!range.Contains(PluginManifest.HostVersion))
        {
            result.Fail(PluginErrors.VersionMismatch, $"需要 zxm {manifest.Zxm}，当前 {PluginManifest.HostVersion}");
            return false;
        }

        return true;
    }

    /// <summary>第 5 道门：loader 至少一个取值是本宿主认识的（E104）。</summary>
    private static bool GateLoader(PluginGateResult result)
    {
        PluginManifest manifest = result.Manifest!;
        foreach (int loader in manifest.Loaders)
        {
            if (loader == LoaderVersion) return true;
        }

        result.Fail(PluginErrors.VersionMismatch, $"loader 只支持 {LoaderVersion}，清单写的是：{string.Join(",", manifest.Loaders)}");
        return false;
    }

    /// <summary>第 6 道门：限额与路径防御性复查（E105），措辞与 PluginSource 保持一致。</summary>
    private static bool GateLimits(PluginPackageView view, PluginSource? source, PluginGateResult result)
    {
        if (source is not null && source.LimitViolations.Count > 0)
        {
            result.Fail(PluginErrors.PackageUnsafe, source.LimitViolations[0]); // 打开阶段记下的容量违规，按门序在这里说话
            return false;
        }

        if (view.Files.Count > PluginSource.MaxEntries)
        {
            result.Fail(PluginErrors.PackageUnsafe, $"条目超过 {PluginSource.MaxEntries} 个（只数 .cs 与 .json）");
            return false;
        }

        int total = 0; // 累计字节
        foreach (PluginPackageFile file in view.Files)
        {
            if (file.Length > PluginSource.MaxFileBytes)
            {
                result.Fail(PluginErrors.PackageUnsafe, $"{file.Path} 超过 {PluginSource.MaxFileBytes / 1024} KB");
                return false;
            }

            if (!TryNormalize(file.Path, out _))
            {
                result.Fail(PluginErrors.PackageUnsafe, $"{file.Path}：路径不安全（不许 ..、绝对路径、盘符，深度不超过 {PluginSource.MaxPathDepth} 层）");
                return false;
            }

            total += file.Length;
        }

        if (total > PluginSource.MaxTotalBytes)
        {
            result.Fail(PluginErrors.PackageUnsafe, $"包内总量超过 {PluginSource.MaxTotalBytes / 1024 / 1024} MB");
            return false;
        }

        return true;
    }

    /// <summary>第 7 道门：files[] 每个路径都在包里（E102），未列出的源码只提示（E102 的 warn 形态）。</summary>
    private static bool GateFiles(PluginPackageView view, PluginSource? source, PluginGateResult result)
    {
        PluginManifest manifest = result.Manifest!;
        var present = new HashSet<string>(StringComparer.Ordinal); // 参与编译的条目
        foreach (PluginPackageFile file in view.Files) present.Add(file.Path);

        string directory = PluginSource.DirectoryOf(view.ManifestPath); // 清单所在目录
        var listed = new HashSet<string>(StringComparer.Ordinal); // 清单声明过的路径
        foreach (PluginFileEntry file in manifest.Files)
        {
            string full = PluginSource.Resolve(directory, file.Path);
            if (TryNormalize(full, out string normalized) && present.Contains(normalized))
            {
                listed.Add(normalized);
                continue;
            }

            // 没收录进内容要分清四种原因：链接文件 / 链接目录下 / 预编译产物 / 真的没出现过
            bool seen = source is not null && source.Seen(full);
            string blockedDirectory = BlockedDirectoryOf(source, full);
            if (IsSourceOrManifest(file.Path))
            {
                if (blockedDirectory.Length != 0)
                {
                    result.Fail(PluginErrors.ManifestInvalid, $"{full} 位于符号链接目录 {blockedDirectory} 下，v1 不支持");
                    return false;
                }

                result.Fail(PluginErrors.ManifestInvalid,
                    seen ? $"{full} 是符号链接或超过体积上限，v1 不支持" : $"files 里列的 {full} 不在包里或路径非法");
                return false;
            }

            if (seen)
            {
                result.Fail(PluginErrors.ManifestInvalid, $"{full} 是预编译产物，v1 只支持源码通道");
                return false;
            }

            result.Fail(PluginErrors.ManifestInvalid, $"files 里列的 {full} 不在包里或路径非法");
            return false;
        }

        foreach (PluginPackageFile file in view.Files)
        {
            if (file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !listed.Contains(file.Path))
            {
                result.Warnings.Add($"包里有未在 files 里列出的源码：{file.Path}");
            }
        }

        return true;
    }

    /// <summary>命中被跳过的链接目录时返回该目录相对路径，否则空串。</summary>
    private static string BlockedDirectoryOf(PluginSource? source, string full)
    {
        if (source is null)
        {
            return string.Empty;
        }

        foreach (string blocked in source.BlockedDirectories)
        {
            if (full.Length > blocked.Length && full.StartsWith(blocked, StringComparison.Ordinal))
            {
                return blocked;
            }
        }

        return string.Empty;
    }

    /// <summary>是否源码或清单（.cs / .json），只有这两类参与编译。</summary>
    private static bool IsSourceOrManifest(string path)
    {
        return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>第 8 道门：有 decl 就必须 api&gt;0（E122）。</summary>
    private static void GateDeclApi(PluginGateResult result)
    {
        PluginManifest manifest = result.Manifest!;
        if (manifest.ProvidesDecl.Count == 0 || manifest.ProvidesApi > 0) return;
        result.Fail(PluginErrors.DeclApiMismatch,
            $"声明了 {manifest.ProvidesDecl.Count} 个契约文件，但 provides.api 是 {manifest.ProvidesApi}（有 decl 必须 api>0）");
    }

    /// <summary>把包内相对路径归一化；不安全时返回 false。</summary>
    private static bool TryNormalize(string path, out string normalized)
    {
        normalized = string.Empty;
        string raw = (path ?? string.Empty).Replace('\\', '/').Replace('／', '/').Trim(); // 全角斜杠当分隔符
        if (raw.IndexOf('\0') >= 0) return false;
        if (raw.Length == 0) return false;
        if (raw.StartsWith('/') || (raw.Length >= 2 && raw[1] == ':')) return false;
        var segments = new List<string>(); // 去掉 ./ 之后的路径段
        foreach (string segment in raw.Split('/'))
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..") return false;
            segments.Add(segment);
        }

        if (segments.Count == 0 || segments.Count > PluginSource.MaxPathDepth) return false;
        normalized = string.Join('/', segments);
        return true;
    }
}
