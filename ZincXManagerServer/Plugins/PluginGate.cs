using System; // 提供 Array、StringComparison
using System.Collections.Generic; // 提供 List、IReadOnlyList、IReadOnlyCollection
using System.IO; // 提供 File、Directory
using System.Text.RegularExpressions; // 提供 Regex、RegexOptions
using ZincXManager.PluginApi; // 提供 PluginStorage
using ZincXManagerShared.Logging; // 提供 LogLine

namespace ZincXManagerServer.Plugins;

/// <summary>包内一个参与编译的文件（.cs 与 .json）。</summary>
internal sealed class PluginPackageFile
{
    /// <summary>构造文件条目。</summary>
    /// <param name="path">包内相对路径，已用 / 归一化。</param>
    /// <param name="length">字节数。</param>
    /// <param name="text">文本内容；只为路径检查建视图时可以为空。</param>
    internal PluginPackageFile(string path, int length, string? text = null)
    {
        Path = path;
        Length = length;
        Text = text ?? string.Empty;
    }

    /// <summary>包内相对路径，已用 / 归一化。</summary>
    internal string Path { get; }

    /// <summary>字节数。</summary>
    internal int Length { get; }

    /// <summary>文本内容；契约门要读 .cs 的源码，才带得动导出标记。</summary>
    internal string Text { get; }
}

/// <summary>
/// 门禁的输入视图：把已打开的包拍成快照，单测可以直接构造包喂给 Gate。
/// </summary>
internal sealed class PluginPackageView
{
    /// <summary>清单在包内的相对路径。</summary>
    internal string ManifestPath { get; init; } = string.Empty;

    /// <summary>清单原文。</summary>
    internal string ManifestText { get; init; } = string.Empty;

    /// <summary>包内全部 .cs 与 .json 条目（含长度与文本）。</summary>
    internal IReadOnlyList<PluginPackageFile> Files { get; init; } = Array.Empty<PluginPackageFile>();
}

/// <summary>一道门的结果：通过时带出清单与契约，失败时带错误码与一句话说明。</summary>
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

    /// <summary>不阻断加载的提示。</summary>
    internal List<string> Warnings { get; } = new();

    /// <summary>本包导出的命名空间，按标记出现顺序去重；注入与 E160 判定都从这里取。</summary>
    internal IReadOnlyList<string> ExportNamespaces { get; set; } = Array.Empty<string>();

    /// <summary>注入用的契约源码：只留导出命名空间，且已剥掉导出标记。</summary>
    internal IReadOnlyList<string> ContractTexts { get; set; } = Array.Empty<string>();

    /// <summary>包内出现过的全部命名空间（含未导出），供消费者侧 E160 判「用了没导出的」。</summary>
    internal IReadOnlyList<string> DeclaredNamespaces { get; set; } = Array.Empty<string>();

    /// <summary>五道门是否全部通过。</summary>
    internal bool Passed => ErrorCode.Length == 0;

    /// <summary>记一次失败，后续门不再执行。</summary>
    internal void Fail(string errorCode, string detail)
    {
        ErrorCode = errorCode;
        Detail = LogLine.Single(detail);
    }
}

/// <summary>
/// 五道门，顺序固定，任一失败即停：读包（E101）→ 清单（E102 / E104）→ 身份（E103）→ 契约（E122 / E160）。
/// 限额、路径防护、files 路径复查、「decl 必 api&gt;0」已按方案第四章删除，不再修补。
/// </summary>
internal static class PluginGate
{
    /// <summary>合法加载器版本（当前只有 1）。</summary>
    internal const int LoaderVersion = 1;

    private static readonly Regex IdPattern = new(@"\A[a-z][a-z0-9_]{1,31}\z", RegexOptions.CultureInvariant);

    /// <summary>从包路径走完五道门。</summary>
    /// <param name="packagePath">zip 文件或解包目录。</param>
    /// <param name="reservedIds">已占用的 id：内置模块 id 与已发现的插件 id，可为 null。</param>
    /// <param name="skipDeadLoop">是否完全跳过死循环扫描。</param>
    internal static PluginGateResult Check(string packagePath, IReadOnlyCollection<string>? reservedIds, bool skipDeadLoop = false)
    {
        var failed = new PluginGateResult();
        PluginSource? source = OpenSource(packagePath, failed);
        if (source is null) return failed;
        if (!source.TryFindManifest(out string manifestPath, out string detail))
        {
            failed.Fail(PluginErrors.PackageBroken, detail);
            return failed;
        }

        return Evaluate(Snapshot(source, manifestPath), reservedIds, source, skipDeadLoop);
    }

    /// <summary>对已拍好的视图跑第 2–4 道门；单测用它直接构造包，不依赖文件系统。</summary>
    /// <param name="view">包快照。</param>
    /// <param name="reservedIds">已占用的 id，可为 null。</param>
    /// <param name="source">真实包来源，可为 null。</param>
    /// <param name="skipDeadLoop">是否完全跳过死循环扫描。</param>
    internal static PluginGateResult Evaluate(PluginPackageView view, IReadOnlyCollection<string>? reservedIds, PluginSource? source = null, bool skipDeadLoop = false)
    {
        var result = new PluginGateResult { ManifestPath = view.ManifestPath, Source = source };
        if (!GateManifest(view, result)) return result;
        if (!GateIdentity(result, reservedIds)) return result;
        if (!GateContract(view, result)) return result;
        if (result.Passed && !skipDeadLoop && !GateDeadLoop(view, result)) return result;
        if (result.Passed && source is not null) result.Manifest!.PackagePath = source.Location;
        return result;
    }

    /// <summary>第 1 道门：打开包（只读进内存，zip 坏与编码错都是 E101）。</summary>
    private static PluginSource? OpenSource(string packagePath, PluginGateResult result)
    {
        string errorCode = PluginErrors.PackageBroken;
        string detail = string.Empty;
        PluginSource? source;
        if (Directory.Exists(packagePath))
        {
            source = PluginSource.OpenDirectory(packagePath, out errorCode, out detail);
        }
        else if (File.Exists(packagePath))
        {
            source = PluginSource.OpenZip(packagePath, out errorCode, out detail);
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
        var files = new List<PluginPackageFile>(source.Entries.Count); // 全部条目的路径、长度与文本
        foreach (string path in source.Entries)
        {
            string? text = source.ReadText(path);
            files.Add(new PluginPackageFile(path, text is null ? 0 : source.ReadBytes(path)?.Length ?? 0, text));
        }

        return new PluginPackageView
        {
            ManifestPath = manifestPath,
            ManifestText = source.ReadText(manifestPath) ?? string.Empty,
            Files = files,
        };
    }

    /// <summary>
    /// 第 2 道门：清单可解析、字段集与类型正确、requires 必填项、version 三段整数（E102）；
    /// zxm 范围与 loader 取值同样落在清单语义里（E104）。自依赖与重复声明属图阶段（DependencyGraph.cs）。
    /// </summary>
    private static bool GateManifest(PluginPackageView view, PluginGateResult result)
    {
        PluginManifest? manifest = PluginManifest.TryParse(view.ManifestText, out string errorCode, out string detail);
        if (manifest is null)
        {
            result.Fail(errorCode, detail);
            return false;
        }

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

        bool loaderKnown = false; // 清单里是否有一个本宿主认识的 loader
        foreach (int loader in manifest.Loaders)
        {
            if (loader != LoaderVersion) continue;
            loaderKnown = true;
            break;
        }

        if (!loaderKnown)
        {
            result.Fail(PluginErrors.VersionMismatch,
                $"loader 只支持 {LoaderVersion}，清单写的是：{string.Join(",", manifest.Loaders)}");
            return false;
        }

        result.Manifest = manifest;
        return true;
    }

    /// <summary>第 3 道门：id 合法且不与内置/已发现重复（E103）。同 id 多份由发现阶段全拒。</summary>
    private static bool GateIdentity(PluginGateResult result, IReadOnlyCollection<string>? reservedIds)
    {
        PluginManifest manifest = result.Manifest!;
        if (!IdPattern.IsMatch(manifest.Id))
        {
            result.Fail(PluginErrors.IdInvalid, $"id 不合法（要求 ^[a-z][a-z0-9_]{{1,31}}$）：{manifest.Id}");
            return false;
        }

        if (PluginStorage.IsReservedDeviceName(manifest.Id))
        {
            result.Fail(PluginErrors.IdInvalid, $"id 不能使用 Windows 保留设备名：{manifest.Id}");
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

    /// <summary>在编译缓存可命中前检查死循环，并收集扫描警告。</summary>
    private static bool GateDeadLoop(PluginPackageView view, PluginGateResult result)
    {
        string? detail = PluginDeadLoopScan.Scan(view, result.Manifest!.Id, out IReadOnlyList<string> warnings);
        result.Warnings.AddRange(warnings);
        if (detail is null) return true;
        result.Fail(PluginErrors.DeadLoop, detail);
        return false;
    }

    /// <summary>
    /// 第 4 道门：扫包内全部 .cs 的 [assembly: Export]（E122 管标记本身：缺标记、命名空间不存在、第一段不等于 id），
    /// 再判导出命名空间里的类型形态（E160 管标记之后的内容）。import 与 using 都从这一门的结果取。
    /// </summary>
    private static bool GateContract(PluginPackageView view, PluginGateResult result)
    {
        PluginManifest manifest = result.Manifest!;
        var files = new List<DeclFile>(); // 包内全部 .cs，导出标记散落在任意一个文件里
        foreach (PluginPackageFile file in view.Files)
        {
            if (!file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
            files.Add(new DeclFile(file.Path, file.Text));
        }

        DeclCheckResult check = DeclContract.CollectExports(manifest.Id, files);
        if (!check.Passed)
        {
            result.Fail(check.ErrorCode, check.Detail);
            return false;
        }

        result.ExportNamespaces = check.Namespaces;
        result.ContractTexts = check.Texts;
        result.DeclaredNamespaces = check.DeclaredNamespaces;
        return true;
    }
}
