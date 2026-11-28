using System; // Exception、Guid、StringComparison
using System.Collections.Generic; // Dictionary
using System.IO; // Directory、File、Path
using System.IO.Compression; // ZipArchive、ZipArchiveEntry、ZipArchiveMode
using System.Linq; // Contains
using System.Text; // Encoding、UTF8Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginErrors、PluginSource、PluginSourceKind

namespace ZincXManagerTests;

/// <summary>
/// 套件 31:插件包来源。zip 与目录两种形态、打开即全内存、UTF-8 与 BOM 校验、包内重复条目、
/// lib/ 只登记不读内容,另有路径防护与限额删除后的正面证据(这些门已按方案删除,再拒收才算回归)。
/// 不起 ZXMS,纯进程内单测。
/// </summary>
public static class PluginSourceSuite
{
    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false); // 写盘统一 UTF-8 无 BOM

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static async Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "31 插件包来源(zip / 目录 / 编码 / 库)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            NormalZip(r, root);
            ZipHoldsNoHandle(r, root);
            EncodingRejected(r, root);
            DuplicateEntryRejected(r, root);
            NoLimitsAnyMore(r, root);
            PathGuardsRemoved(r, root);
            LibraryRegistration(r, root);
            LibraryPathsStayRelative(r, root);
            DirectoryForm(r, root);
            ManifestAtRootOnly(r, root);
            StaticPathHelpers(r);
            NormalizeByPresent(r, root);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception)
            {
                // 临时目录删不掉不影响用例结论
            }
        }

        await Task.CompletedTask;
    }

    /// <summary>正常 zip:条目全部枚举到,清单从根定位,内容原样读回。</summary>
    private static void NormalZip(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "hello.zip");
        CreateZip(zip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{\"id\":\"hello\"}"),
            ["src/welcome.cs"] = Text("// hello"),
            ["contract/welcome.decl.cs"] = Text("public interface IHello { }"),
        });

        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("正常 zip 打开成功", source is not null, code + " " + detail);
        r.AddTrue("正常 zip 成功后不留失败码", source is not null && code.Length == 0 && detail.Length == 0,
            "code=" + code + " detail=" + detail);
        if (source is null) { return; }

        r.AddTrue("正常 zip 来源形态是 zip", source.Kind == PluginSourceKind.Zip, source.Kind.ToString());
        r.AddTrue("正常 zip 枚举到 3 个条目", source.Entries.Count == 3, "实际 " + source.Entries.Count);
        r.AddTrue("正常 zip 清单定位到根 plugin.json",
            source.TryFindManifest(out string manifest, out string why) && manifest == "plugin.json", why);
        r.AddTrue("正常 zip 清单内容原样读回", source.ReadText("plugin.json") == "{\"id\":\"hello\"}",
            source.ReadText("plugin.json") ?? "(null)");
        r.AddTrue("正常 zip 子目录源码可读",
            source.ReadText(PluginSource.Resolve(PluginSource.DirectoryOf("plugin.json"), "src/welcome.cs")) == "// hello",
            source.ReadText("src/welcome.cs") ?? "(null)");
        r.AddTrue("正常 zip 的 Present 与 Seen 同时为真",
            source.Present("src/welcome.cs") && source.Seen("src/welcome.cs"));
        r.AddTrue("正常 zip 取不存在的条目返回 null", source.ReadText("nothere.cs") is null);
    }

    /// <summary>读完 zip 后立刻改名到 .dis:不许报「文件被占用」,证明没有持有句柄。</summary>
    private static void ZipHoldsNoHandle(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "rename.zip");
        CreateZip(zip, new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["plugin.json"] = Text("{}") });
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);

        string renamed = zip + ".dis"; // 关闭后缀,方案里只写 .dis
        bool moved = false; // 改名是否成功
        string why = string.Empty; // 改名失败原因
        try
        {
            File.Move(zip, renamed);
            moved = true;
        }
        catch (Exception ex)
        {
            why = ex.Message;
        }

        r.AddTrue("打开后立刻改名不报占用", moved, code + " " + detail + " " + why);
        r.AddTrue("改名后来源仍可读", source is not null && source.ReadText("plugin.json") == "{}",
            source is null ? "(null)" : source.ReadText("plugin.json") ?? "(null)");
        r.AddTrue("改名后 Location 仍是原路径", source is not null && source.Location == zip, source?.Location ?? "(null)");
    }

    /// <summary>编码校验:清单与源码都必须是 UTF-8 无 BOM,否则 E101,文案逐字。</summary>
    private static void EncodingRejected(SuiteResult r, string root)
    {
        string bomZip = Path.Combine(root, "bom.zip");
        CreateZip(bomZip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = BomText("{\"id\":\"bom\"}"),
            ["a.cs"] = Text("// ok"),
        });
        PluginSource? bomSource = PluginSource.OpenZip(bomZip, out string code, out string detail);
        r.AddTrue("zip 清单带 BOM 拒收", bomSource is null && code == PluginErrors.PackageBroken, code + " " + detail);
        r.AddTrue("zip 清单 BOM 文案逐字", detail == "清单必须是 UTF-8 无 BOM：plugin.json", detail);

        string srcZip = Path.Combine(root, "bom-src.zip");
        CreateZip(srcZip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["a.cs"] = BomText("// ok"),
        });
        PluginSource? srcSource = PluginSource.OpenZip(srcZip, out code, out detail);
        r.AddTrue("zip 源码带 BOM 拒收", srcSource is null && code == PluginErrors.PackageBroken, code + " " + detail);
        r.AddTrue("zip 源码 BOM 文案逐字", detail == "源码必须是 UTF-8 无 BOM：a.cs", detail);

        string badZip = Path.Combine(root, "bad-utf8.zip");
        CreateZip(badZip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["a.cs"] = new byte[] { 0x41, 0xFF },
        });
        PluginSource? badSource = PluginSource.OpenZip(badZip, out code, out detail);
        r.AddTrue("zip 源码非法 UTF-8 拒收", badSource is null && code == PluginErrors.PackageBroken, code + " " + detail);
        r.AddTrue("zip 源码非法 UTF-8 文案逐字", detail == "源码必须是 UTF-8 无 BOM：a.cs（不是合法 UTF-8）", detail);
    }

    /// <summary>包内重复条目:归一到同一路径的两条算重复,按 E102 拒收。</summary>
    private static void DuplicateEntryRejected(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "dup.zip");
        CreateZip(zip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["x.cs"] = Text("// one"),
            ["./x.cs"] = Text("// two"),
        });
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("包内重复条目拒收", source is null, code + " " + detail);
        r.AddTrue("包内重复条目给 E102", code == PluginErrors.ManifestInvalid, code);
        r.AddTrue("包内重复条目文案逐字", detail == "包内重复条目：x.cs", detail);
    }

    /// <summary>限额已删:条目数、单文件大小、总量都不再设上限,再拒收就是回归。</summary>
    private static void NoLimitsAnyMore(SuiteResult r, string root)
    {
        Dictionary<string, byte[]> many = new(StringComparer.Ordinal) { ["plugin.json"] = Text("{}") };
        for (int i = 0; i < 65; i++) { many["src/f" + i + ".cs"] = Text("// " + i); }
        string manyZip = Path.Combine(root, "many.zip");
        CreateZip(manyZip, many);
        PluginSource? manySource = PluginSource.OpenZip(manyZip, out string code, out string detail);
        r.AddTrue("65 个源码条目照收(条目上限已删)", manySource is not null, code + " " + detail);
        r.AddTrue("65 个源码条目 + 清单 = 66 条",
            manySource is not null && manySource.Entries.Count == 66,
            manySource is null ? "(null)" : manySource.Entries.Count.ToString());

        Dictionary<string, byte[]> one = new(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["src/big.cs"] = new byte[2 * 1024 * 1024],
        };
        string oneZip = Path.Combine(root, "one-big.zip");
        CreateZip(oneZip, one);
        PluginSource? oneSource = PluginSource.OpenZip(oneZip, out code, out detail);
        r.AddTrue("单文件 2 MB 照收(单文件上限已删)", oneSource is not null, code + " " + detail);
        r.AddTrue("单文件 2 MB 字节数原样",
            oneSource is not null && oneSource.ReadBytes("src/big.cs")?.Length == 2 * 1024 * 1024,
            oneSource?.ReadBytes("src/big.cs")?.Length.ToString() ?? "(null)");

        Dictionary<string, byte[]> total = new(StringComparer.Ordinal) { ["plugin.json"] = Text("{}") };
        for (int i = 0; i < 9; i++) { total["src/p" + i + ".cs"] = new byte[250 * 1024]; }
        string totalZip = Path.Combine(root, "total-big.zip");
        CreateZip(totalZip, total);
        PluginSource? totalSource = PluginSource.OpenZip(totalZip, out code, out detail);
        r.AddTrue("总量 2.25 MB 照收(总量上限已删)", totalSource is not null, code + " " + detail);
        r.AddTrue("总量 2.25 MB + 清单 = 10 条",
            totalSource is not null && totalSource.Entries.Count == 10,
            totalSource is null ? "(null)" : totalSource.Entries.Count.ToString());

        string dir = Path.Combine(root, "dir-big");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}", _utf8NoBom);
        File.WriteAllBytes(Path.Combine(dir, "big.cs"), new byte[3 * 1024 * 1024]);
        PluginSource? dirSource = PluginSource.OpenDirectory(dir, out code, out detail);
        r.AddTrue("目录形态 3 MB 单文件照收", dirSource is not null, code + " " + detail);
        r.AddTrue("目录形态 3 MB 字节数原样",
            dirSource is not null && dirSource.ReadBytes("big.cs")?.Length == 3 * 1024 * 1024,
            dirSource?.ReadBytes("big.cs")?.Length.ToString() ?? "(null)");

        r.Note("[实测] 65 条目 = " + (manySource?.Entries.Count.ToString() ?? "(null)") + " 条 / 单文件 2 MB / 总量 = "
            + (totalSource?.Entries.Count.ToString() ?? "(null)") + " 条,全部照收");
    }

    /// <summary>路径防护已删:zip-slip、绝对路径、盘符、深层路径都照收,归一化规则仍生效。</summary>
    private static void PathGuardsRemoved(SuiteResult r, string root)
    {
        Dictionary<string, byte[]> entries = new(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["../evil.cs"] = Text("// evil"),
            ["/etc/passwd.cs"] = Text("// abs"),
            ["C:/x.cs"] = Text("// drive"),
            ["a/b/c/d.cs"] = Text("// deep"),
        };
        string zip = Path.Combine(root, "paths.zip");
        CreateZip(zip, entries);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("../evil.cs 照收(zip-slip 防护已删)", source is not null, code + " " + detail);
        r.AddTrue("../evil.cs 按原样进条目表", source is not null && source.Present("../evil.cs"));
        r.AddTrue("绝对路径按空段丢弃归一为 etc/passwd.cs", source is not null && source.Present("etc/passwd.cs"));
        r.AddTrue("盘符路径照收", source is not null && source.Present("C:/x.cs"));
        r.AddTrue("四层路径照收(路径深度上限已删)", source is not null && source.Present("a/b/c/d.cs"));
        r.AddTrue("四条路径全部进条目表",
            source is not null && source.Entries.Count == 5,
            source is null ? "(null)" : string.Join(" | ", source.Entries));
    }

    /// <summary>lib/ 下的 dll 登记进 Libraries 并读进内存:字节可用、不进 Entries、Present 假、Seen 真、不产 E 码。</summary>
    private static void LibraryRegistration(SuiteResult r, string root)
    {
        Dictionary<string, byte[]> entries = new(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["src/main.cs"] = Text("// main"),
            ["lib/Newtonsoft.Json.dll"] = new byte[] { 0x4D, 0x5A },
            ["Legacy.dll"] = new byte[] { 0x4D, 0x5A },
        };
        string zip = Path.Combine(root, "libs.zip");
        CreateZip(zip, entries);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("lib/ 下的 dll 不产错误码", source is not null && code.Length == 0, code + " " + detail);
        r.AddTrue("lib/ 下的 dll 登记进 Libraries",
            source is not null && source.Libraries.Count == 1 && source.Libraries[0] == "lib/Newtonsoft.Json.dll",
            source is null ? "(null)" : string.Join(" | ", source.Libraries));
        r.AddTrue("lib/ 下的 dll 不进 Entries",
            source is not null && !source.Entries.Contains("lib/Newtonsoft.Json.dll"));
        r.AddTrue("lib/ 下的 dll 内容没读(Present 为假)",
            source is not null && !source.Present("lib/Newtonsoft.Json.dll"));
        r.AddTrue("lib/ 下的 dll 字节进了内存",
            source is not null && source.ReadLibrary("lib/Newtonsoft.Json.dll") is byte[] bytes && bytes.Length == 2,
            source is null ? "(null)" : (source.ReadLibrary("lib/Newtonsoft.Json.dll")?.Length ?? -1) + " 字节");
        r.AddTrue("lib/ 下的 dll Seen 为真", source is not null && source.Seen("lib/Newtonsoft.Json.dll"));
        r.AddTrue("根上的 dll 不算库", source is not null && !source.Libraries.Contains("Legacy.dll"));
        r.AddTrue("根上的 dll 也不进 Entries", source is not null && !source.Entries.Contains("Legacy.dll"));

        string dir = Path.Combine(root, "dir-libs");
        Directory.CreateDirectory(Path.Combine(dir, "lib"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}", _utf8NoBom);
        File.WriteAllBytes(Path.Combine(dir, "lib", "Foo.dll"), new byte[] { 0x4D, 0x5A });
        PluginSource? dirSource = PluginSource.OpenDirectory(dir, out code, out detail);
        r.AddTrue("目录形态 lib/ 登记进 Libraries",
            dirSource is not null && dirSource.Libraries.Count == 1 && dirSource.Libraries[0] == "lib/Foo.dll",
            dirSource is null ? code + " " + detail : string.Join(" | ", dirSource.Libraries));
        r.AddTrue("目录形态 lib/ 不进 Entries",
            dirSource is not null && dirSource.Entries.Count == 1,
            dirSource is null ? "(null)" : string.Join(" | ", dirSource.Entries));
    }

    /// <summary>
    /// 库路径一律是包内相对路径（BuildLibMap 只认这个键）：目录包与 zip 包都不许出现绝对路径或反斜杠，
    /// 且 dll 只进 Libraries、不进 Entries。
    /// </summary>
    private static void LibraryPathsStayRelative(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "rels-dir");
        Directory.CreateDirectory(Path.Combine(dir, "lib"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}", _utf8NoBom);
        File.WriteAllBytes(Path.Combine(dir, "lib", "A.dll"), new byte[] { 0x4D, 0x5A });
        PluginSource? dirSource = PluginSource.OpenDirectory(dir, out string code, out string detail);
        r.AddTrue("目录包 Libraries 里的路径是相对路径",
            dirSource is not null && dirSource.Libraries.Count == 1
            && !Path.IsPathFullyQualified(dirSource.Libraries[0]) && dirSource.Libraries[0] == "lib/A.dll",
            dirSource is null ? code + " " + detail : string.Join(" | ", dirSource.Libraries));
        r.AddTrue("目录包 Libraries 里的路径用正斜杠",
            dirSource is not null && dirSource.Libraries.Count == 1 && !dirSource.Libraries[0].Contains('\\'),
            dirSource is null ? "(null)" : string.Join(" | ", dirSource.Libraries));
        r.AddTrue("目录包 lib/A.dll 不在 Entries 里",
            dirSource is not null && !dirSource.Entries.Contains("lib/A.dll"),
            dirSource is null ? "(null)" : string.Join(" | ", dirSource.Entries));

        string zip = Path.Combine(root, "rels.zip");
        CreateZip(zip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = Text("{}"),
            ["lib/A.dll"] = new byte[] { 0x4D, 0x5A },
        });
        PluginSource? zipSource = PluginSource.OpenZip(zip, out code, out detail);
        r.AddTrue("zip 包 Libraries 里的路径是相对路径",
            zipSource is not null && zipSource.Libraries.Count == 1
            && !Path.IsPathFullyQualified(zipSource.Libraries[0]) && zipSource.Libraries[0] == "lib/A.dll",
            zipSource is null ? code + " " + detail : string.Join(" | ", zipSource.Libraries));
        r.AddTrue("zip 包 lib/A.dll 不在 Entries 里",
            zipSource is not null && !zipSource.Entries.Contains("lib/A.dll"),
            zipSource is null ? "(null)" : string.Join(" | ", zipSource.Entries));
        r.AddTrue("zip 包 lib/A.dll 内容没读（Present 为假）",
            zipSource is not null && !zipSource.Present("lib/A.dll"));
    }

    /// <summary>目录形态:读进内存后不依赖目录继续存在;不存在的目录给 E101。</summary>
    private static void DirectoryForm(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "dir-plugin");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"dirp\"}", _utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "src", "welcome.cs"), "// dir", _utf8NoBom);

        PluginSource? source = PluginSource.OpenDirectory(dir, out string code, out string detail);
        r.AddTrue("目录形态打开成功", source is not null, code + " " + detail);
        r.AddTrue("目录形态成功后不留失败码", source is not null && code.Length == 0 && detail.Length == 0,
            "code=" + code + " detail=" + detail);
        if (source is null) { return; }

        r.AddTrue("目录形态来源形态是 Directory", source.Kind == PluginSourceKind.Directory, source.Kind.ToString());
        r.AddTrue("目录形态 Location 是绝对路径", Path.IsPathFullyQualified(source.Location), source.Location);
        r.AddTrue("目录形态枚举到 2 个条目", source.Entries.Count == 2, "实际 " + source.Entries.Count);
        r.AddTrue("目录枚举按绝对路径定序", source.Entries[0] == "plugin.json", string.Join(" | ", source.Entries));

        Directory.Delete(dir, recursive: true);
        r.AddTrue("目录删除后仍可读", source.ReadText("src/welcome.cs") == "// dir",
            source.ReadText("src/welcome.cs") ?? "(null)");

        string nope = Path.Combine(root, "nope");
        PluginSource? missing = PluginSource.OpenDirectory(nope, out code, out detail);
        r.AddTrue("不存在的目录拒收", missing is null && code == PluginErrors.PackageBroken, code + " " + detail);
        r.AddTrue("不存在目录的文案带路径", detail == "目录不存在：" + nope, detail);
    }

    /// <summary>包装目录不容忍:清单只在包根,其余位置一律找不到。</summary>
    private static void ManifestAtRootOnly(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "wrapper-dir");
        Directory.CreateDirectory(Path.Combine(dir, "wrapper"));
        File.WriteAllText(Path.Combine(dir, "wrapper", "plugin.json"), "{}", _utf8NoBom);
        PluginSource? source = PluginSource.OpenDirectory(dir, out string code, out string detail);
        r.AddTrue("包装目录仍能打开(清单被当普通条目收录)", source is not null, code + " " + detail);
        if (source is null) { return; }

        bool found = source.TryFindManifest(out _, out string why);
        r.AddTrue("包装目录的清单收录为 wrapper/plugin.json", source.Present("wrapper/plugin.json"));
        r.AddTrue("包装目录找不到根清单", !found, why);
        r.AddTrue("包装目录文案逐字", !found && why == "清单必须在包的根目录", why);

        string zip = Path.Combine(root, "wrapper.zip");
        CreateZip(zip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["wrapper/plugin.json"] = Text("{}"),
        });
        PluginSource? zipSource = PluginSource.OpenZip(zip, out code, out detail);
        r.AddTrue("包装目录 zip 同样找不到根清单",
            zipSource is not null && !zipSource.TryFindManifest(out _, out _), code + " " + detail);
    }

    /// <summary>清单目录与相对路径拼接:清单恒在根,DirectoryOf 恒为空串。</summary>
    private static void StaticPathHelpers(SuiteResult r)
    {
        r.AddTrue("DirectoryOf(plugin.json) 是空串", PluginSource.DirectoryOf("plugin.json") == string.Empty,
            PluginSource.DirectoryOf("plugin.json"));
        r.AddTrue("DirectoryOf(a/b/plugin.json) 带尾斜杠", PluginSource.DirectoryOf("a/b/plugin.json") == "a/b/",
            PluginSource.DirectoryOf("a/b/plugin.json"));
        r.AddTrue("Resolve 空目录返回原路径", PluginSource.Resolve(string.Empty, "x.cs") == "x.cs",
            PluginSource.Resolve(string.Empty, "x.cs"));
        r.AddTrue("Resolve 拼接清单目录", PluginSource.Resolve("a/b/", "x.cs") == "a/b/x.cs",
            PluginSource.Resolve("a/b/", "x.cs"));
    }

    /// <summary>路径归一化:反斜杠与全角斜杠当分隔符、丢 ./ 与空段、.. 段原样保留。</summary>
    private static void NormalizeByPresent(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "norm");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}", _utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "src", "welcome.cs"), "// n", _utf8NoBom);
        PluginSource? source = PluginSource.OpenDirectory(dir, out string code, out string detail);
        r.AddTrue("归一化用例打开成功", source is not null, code + " " + detail);
        if (source is null) { return; }

        r.AddTrue("反斜杠归一分隔符", source.Present("src\\welcome.cs"));
        r.AddTrue("./ 前缀被丢弃", source.Present("./src/welcome.cs"));
        r.AddTrue("空路径段被丢弃", source.Present("src//welcome.cs"));
        r.AddTrue(".. 段原样保留不做替换", !source.Present("src/../src/welcome.cs"));
    }

    /// <summary>把字符串按 UTF-8 编成字节,避免测试依赖外部素材。</summary>
    private static byte[] Text(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>在正文前加 UTF-8 BOM 三字节,用来验证编码校验。</summary>
    private static byte[] BomText(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text); // 正文
        byte[] withBom = new byte[bytes.Length + 3]; // 加上 BOM 之后的字节
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        bytes.CopyTo(withBom, 3);
        return withBom;
    }

    /// <summary>用内存构造 zip,避免测试依赖外部素材。</summary>
    private static void CreateZip(string path, IDictionary<string, byte[]> entries)
    {
        using FileStream stream = File.Create(path); // 测试侧写文件,写完即释放
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (KeyValuePair<string, byte[]> pair in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
            using Stream entryStream = entry.Open();
            entryStream.Write(pair.Value, 0, pair.Value.Length);
        }
    }
}
