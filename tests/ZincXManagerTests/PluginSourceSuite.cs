using System; // Exception、Guid
using System.Collections.Generic; // List、Dictionary
using System.IO; // Path、Directory、File
using System.IO.Compression; // ZipArchive、ZipArchiveMode
using System.Text; // Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginSource、PluginErrors

namespace ZincXManagerTests;

/// <summary>
/// 套件 31:插件包来源。覆盖 zip / 目录两种形态、全内存读（读完可以立刻改名）、
/// 以及限额与路径安全四类拒收。不起 ZXMS，纯进程内单测。
/// </summary>
public static class PluginSourceSuite
{
    /// <summary>跑一遍，结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "31 插件包来源(zip / 目录 / 限额)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            NormalZip(r, root);
            ZipHoldsNoHandle(r, root);
            TraversalRejected(r, root);
            TooManyEntriesRejected(r, root);
            TooLargeRejected(r, root);
            DirectoryForm(r, root);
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

        return Task.CompletedTask;
    }

    /// <summary>正常 zip：三个条目全部枚举到，清单能从根目录定位，内容原样读回。</summary>
    private static void NormalZip(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "hello.zip");
        CreateZip(zip, new Dictionary<string, string>
        {
            ["plugin.json"] = "{\"id\":\"hello\"}",
            ["src/welcome.cs"] = "// hello",
            ["contract/welcome.decl.cs"] = "public interface IHello { }"
        });

        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("正常 zip 打开成功", source is not null, code + " " + detail);
        if (source is null)
        {
            return;
        }

        r.AddTrue("枚举到 3 个条目", source.Entries.Count == 3, "实际 " + source.Entries.Count);
        r.AddTrue("清单定位到根 plugin.json", source.TryFindManifest(out string manifest, out string why)
            && manifest == "plugin.json", why);
        r.AddTrue("清单内容原样读回", source.ReadText("plugin.json") == "{\"id\":\"hello\"}");
        r.AddTrue("子目录源码可读", source.ReadText(PluginSource.Resolve(PluginSource.DirectoryOf("plugin.json"), "src/welcome.cs")) == "// hello");
    }

    /// <summary>读完 zip 后立刻改名到 .dis：不许报「文件被占用」，证明没有持有句柄。</summary>
    private static void ZipHoldsNoHandle(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "rename.zip");
        CreateZip(zip, new Dictionary<string, string> { ["plugin.json"] = "{}" });
        PluginSource? source = PluginSource.OpenZip(zip, out _, out _);
        string renamed = Path.ChangeExtension(zip, ".dis");
        try
        {
            File.Move(zip, renamed);
            r.AddTrue("打开后改名不报占用", true);
            r.AddTrue("改名后来源仍可读", source is not null && source.ReadText("plugin.json") == "{}");
        }
        catch (Exception ex)
        {
            r.AddTrue("打开后改名不报占用", false, ex.Message);
        }
    }

    /// <summary>路径穿越与绝对路径、盘符一律 E105。</summary>
    private static void TraversalRejected(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "evil.zip");
        CreateZip(zip, new Dictionary<string, string>
        {
            ["plugin.json"] = "{}",
            ["../evil.cs"] = "// evil"
        });

        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("../evil.cs 拒收", source is null && code == PluginErrors.PackageUnsafe, code + " " + detail);
        r.AddTrue("../evil.cs 说明含 ..", detail.Contains("..", StringComparison.Ordinal), detail);

        string abs = Path.Combine(root, "abs.zip");
        CreateZip(abs, new Dictionary<string, string> { ["/etc/passwd.cs"] = "//" });
        PluginSource.OpenZip(abs, out code, out detail);
        r.AddTrue("绝对路径拒收", code == PluginErrors.PackageUnsafe, code + " " + detail);

        string drive = Path.Combine(root, "drive.zip");
        CreateZip(drive, new Dictionary<string, string> { ["C:/x.cs"] = "//" });
        PluginSource.OpenZip(drive, out code, out detail);
        r.AddTrue("盘符拒收", code == PluginErrors.PackageUnsafe, code + " " + detail);

        string deep = Path.Combine(root, "deep.zip");
        CreateZip(deep, new Dictionary<string, string> { ["a/b/c/d.cs"] = "//" });
        PluginSource.OpenZip(deep, out code, out detail);
        r.AddTrue("四层路径拒收", code == PluginErrors.PackageUnsafe, code + " " + detail);
    }

    /// <summary>65 个 .cs → E105（条目上限 64）。</summary>
    private static void TooManyEntriesRejected(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "many.zip");
        Dictionary<string, string> entries = new() { ["plugin.json"] = "{}" };
        for (int i = 0; i < 65; i++)
        {
            entries[$"src/f{i}.cs"] = "// " + i;
        }

        CreateZip(zip, entries);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        r.AddTrue("65 条目拒收", source is null && code == PluginErrors.PackageUnsafe, code + " " + detail);
        r.AddTrue("65 条目说明含 64", detail.Contains("64", StringComparison.Ordinal), detail);
    }

    /// <summary>单文件超 256 KB 与总量超 2 MB 都算 E105。</summary>
    private static void TooLargeRejected(SuiteResult r, string root)
    {
        string one = Path.Combine(root, "one-big.zip");
        CreateZip(one, new Dictionary<string, byte[]> { ["plugin.json"] = Encoding.UTF8.GetBytes("{}"), ["src/big.cs"] = new byte[2 * 1024 * 1024] });
        PluginSource.OpenZip(one, out string code, out string detail);
        r.AddTrue("单文件 2.1 MB 拒收", code == PluginErrors.PackageUnsafe, code + " " + detail);

        Dictionary<string, byte[]> total = new() { ["plugin.json"] = Encoding.UTF8.GetBytes("{}") };
        for (int i = 0; i < 9; i++)
        {
            total[$"src/p{i}.cs"] = new byte[250 * 1024];
        }

        string many = Path.Combine(root, "total-big.zip");
        CreateZip(many, total);
        PluginSource.OpenZip(many, out code, out detail);
        r.AddTrue("总量 2.25 MB 拒收", code == PluginErrors.PackageUnsafe, code + " " + detail);
        r.AddTrue("总量说明含 2 MB", detail.Contains("2 MB", StringComparison.Ordinal), detail);
    }

    /// <summary>目录形态：同样的路径校验与限额，读进内存后不依赖目录继续存在。</summary>
    private static void DirectoryForm(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "dir-plugin");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"id\":\"dirp\"}");
        File.WriteAllText(Path.Combine(dir, "src", "welcome.cs"), "// dir");

        PluginSource? source = PluginSource.OpenDirectory(dir, out string code, out string detail);
        r.AddTrue("目录形态打开成功", source is not null, code + " " + detail);
        if (source is null)
        {
            return;
        }

        r.AddTrue("目录枚举到 2 个条目", source.Entries.Count == 2, "实际 " + source.Entries.Count);

        Directory.Delete(dir, recursive: true);
        r.AddTrue("目录删除后仍可读", source.ReadText("src/welcome.cs") == "// dir");

        r.AddTrue("不存在的目录报错", PluginSource.OpenDirectory(Path.Combine(root, "nope"), out code, out _) is null
            && code == PluginErrors.PackageBroken, code);
    }

    /// <summary>用内存构造 zip，避免测试依赖外部素材。</summary>
    private static void CreateZip(string path, IDictionary<string, string> entries)
    {
        Dictionary<string, byte[]> bytes = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in entries)
        {
            bytes[pair.Key] = Encoding.UTF8.GetBytes(pair.Value);
        }

        CreateZip(path, bytes);
    }

    private static void CreateZip(string path, IDictionary<string, byte[]> entries)
    {
        using FileStream stream = File.Create(path); // 测试侧写文件，写完即释放
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (KeyValuePair<string, byte[]> pair in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
            using Stream entryStream = entry.Open();
            entryStream.Write(pair.Value, 0, pair.Value.Length);
        }
    }
}
