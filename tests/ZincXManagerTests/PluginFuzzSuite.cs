using System; // Exception、Guid、Math、Array、BitConverter
using System.Collections.Generic; // List、IReadOnlyList
using System.IO; // Path、Directory、File、FileStream
using System.IO.Compression; // ZipArchive、ZipArchiveMode、CompressionLevel、ZipArchiveEntry
using System.Linq; // Count、Any、Select
using System.Text; // Encoding、StringBuilder
using System.Threading; // Thread
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginSource、PluginGate、PluginManifest、VersionRange、PluginErrors、PluginPackageView、PluginPackageFile、PluginGateResult

namespace ZincXManagerTests;

/// <summary>
/// 套件 36:插件注入测试。用敌意输入打 F 版的包来源与五道门:
/// 坏包、重名、控制字符、路径字面、已删除的限额、目录形态、并发打开,
/// 以及 manifest 九个字段与 id / name / zxm / loader / JSON 深度的极端写法。
/// 不起 ZXMS,纯进程内单测;坏包与越界包全部在临时目录现造。
/// F 版删掉了包体积、单文件、总量、条目数、路径深度与符号链接防护,
/// 这些方向的用例一律断言「不拒收、按字面处理」,不再断言 E105。
/// </summary>
public static class PluginFuzzSuite
{
    private const long EightMb = 8L * 1024 * 1024; // 已删除的包体「上限」,只当对照夹具尺寸
    private const int FileQuota = 256 * 1024; // 已删除的单文件上限字节
    private const int TotalQuota = 2 * 1024 * 1024; // 已删除的包内总字节上限

    /// <summary>不带 BOM 的 UTF-8：F 版包的清单与源码都必须是 UTF-8 无 BOM，Encoding.UTF8 会写 BOM。</summary>
    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "36 插件注入测试(边界与敌意输入)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-fuzz-" + Guid.NewGuid().ToString("N")); // 本次全部临时素材
        Directory.CreateDirectory(root);

        try
        {
            PackageSizeLimit(r, root);
            BrokenPackages(r, root);
            DuplicateNames(r, root);
            HostileEntryNames(r, root);
            PathBypass(r, root);
            QuotaBoundaries(r, root);
            SuccessCode(r, root);
            DirectoryHostile(r, root);
            ConcurrentOpen(r, root);
            ZxmAttack(r);
            LoaderAttack(r);
            ManifestContract(r);
            IdBoundary(r);
            NameBoundary(r);
            JsonDepthAttack(r);
            GateEndToEndZip(r, root);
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

    // ───────────────────────── 1. 包体积 ─────────────────────────

    /// <summary>
    /// 1) 8 MB 整的 zip 与 8 MB + 1 字节。F 版没有包体上限,两条都必须接受,
    /// 非 .cs/.json 条目本来就不进内容表。
    /// </summary>
    private static void PackageSizeLimit(SuiteResult r, string root)
    {
        string exact = Path.Combine(root, "size-8mb.zip");
        long exactSize = BuildPaddedZip(exact, EightMb);
        var p1 = OpenZipSafe(exact);
        r.Add("1a 8 MB 整 zip 打开成功", p1.Source is not null && p1.Error is null,
            "期望 接受;实际 " + Show(p1) + ";文件 " + exactSize + " 字节");

        string over = Path.Combine(root, "size-8mb-plus1.zip");
        long overSize = BuildPaddedZip(over, EightMb + 1);
        var p2 = OpenZipSafe(over);
        r.Add("1b 8 MB + 1 字节同样接受(没有包体上限)", p2.Source is not null && p2.Error is null,
            "期望 接受,错误码空;实际 " + Show(p2) + ";文件 " + overSize + " 字节");

        r.Add("1c 填充条目 pad.bin 不算源码条目",
            p1.Source is not null && p1.Source.Entries.All(n => n.EndsWith(".cs", StringComparison.Ordinal)
                || n.EndsWith(".json", StringComparison.Ordinal)),
            p1.Source is null ? "已拒收" : "Entries = " + string.Join(",", p1.Source.Entries));
    }

    // ───────────────────── 2/3. 坏包与截断 ─────────────────────

    /// <summary>2) 0 字节 / 随机二进制 / 假 PK 头;3) 中央目录还在但数据区被截断。全部必须 E101 拒收且不抛。</summary>
    private static void BrokenPackages(SuiteResult r, string root)
    {
        string empty = Path.Combine(root, "empty.zip");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        var p1 = OpenZipSafe(empty);
        r.Add("2a 0 字节文件拒收", Rejected(p1, PluginErrors.PackageBroken),
            "期望 E101 且不抛;实际 " + Show(p1));

        string binary = Path.Combine(root, "random.zip");
        File.WriteAllBytes(binary, RandomBytes(1024, 12345));
        var p2 = OpenZipSafe(binary);
        r.Add("2b 随机二进制假 zip 拒收", Rejected(p2, PluginErrors.PackageBroken),
            "期望 E101 且不抛;实际 " + Show(p2));

        byte[] fakeMagic = new byte[512]; // 前 4 字节冒充 PK\x03\x04,其余随机
        fakeMagic[0] = 0x50; fakeMagic[1] = 0x4B; fakeMagic[2] = 0x03; fakeMagic[3] = 0x04;
        Array.Copy(RandomBytes(508, 54321), 0, fakeMagic, 4, 508);
        string fake = Path.Combine(root, "fake-magic.zip");
        File.WriteAllBytes(fake, fakeMagic);
        var p3 = OpenZipSafe(fake);
        r.Add("2c 伪造 PK 文件头拒收", Rejected(p3, PluginErrors.PackageBroken),
            "期望 E101 且不抛;实际 " + Show(p3));

        string cutEocd = Path.Combine(root, "cut-eocd.zip");
        CreateZip(cutEocd, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("src/big.cs", Filled(4096, (byte)'x')),
        }, CompressionLevel.NoCompression);
        byte[] cutBytes = File.ReadAllBytes(cutEocd);
        File.WriteAllBytes(cutEocd, cutBytes[..^8]); // 砍掉 EOCD 尾巴,中央目录本体还在
        var p4 = OpenZipSafe(cutEocd);
        r.Add("3a 砍掉 EOCD 尾巴拒收", Rejected(p4, PluginErrors.PackageBroken),
            "期望 E101 且不抛;实际 " + Show(p4));

        string cutData = Path.Combine(root, "cut-data.zip");
        CreateZip(cutData, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("src/big.cs", Filled(4096, (byte)'y')),
        }, CompressionLevel.NoCompression);
        CutEntryDataKeepCentralDirectory(cutData, 1024);
        var p5 = OpenZipSafe(cutData);
        r.Add("3b 数据区被截断(中央目录完好)拒收", Rejected(p5, PluginErrors.PackageBroken),
            "期望 E101 且不抛(包损坏归门 1);实际 " + Show(p5));
    }

    // ─────────────── 4. 重复条目(不许静默覆盖) ───────────────

    /// <summary>4) 同名 / 归一化后同名条目必须 E102 拒收;条目数不再有上限,65 条不同名必须接受。</summary>
    private static void DuplicateNames(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "dup-name.zip");
        try
        {
            CreateZip(zip, new (string, byte[])[]
            {
                ("plugin.json", Encoding.UTF8.GetBytes("{}")),
                ("a.cs", Encoding.UTF8.GetBytes("A")),
                ("a.cs", Encoding.UTF8.GetBytes("B")),
            });
        }
        catch (Exception ex)
        {
            r.Note("ZipArchive 不允许写同名条目,用例 4a 不可执行:" + ex.GetType().Name + " " + ex.Message);
            return;
        }

        var p = OpenZipSafe(zip);
        r.Add("4a 两份同名 a.cs 拒收(不许静默覆盖)", Rejected(p, PluginErrors.ManifestInvalid),
            "期望 E102 包内重复条目;实际 " + Show(p));
        r.Add("4b 重复条目不许重复进 Entries", p.Source is null
                || p.Source.Entries.Distinct(StringComparer.Ordinal).Count() == p.Source.Entries.Count,
            "期望 拒收;退一步也不许同一路径出现两次;实际 "
            + (p.Source is null ? "已拒收" : string.Join(",", p.Source.Entries)));

        string norm = Path.Combine(root, "dup-normalized.zip");
        CreateZip(norm, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("./x.cs", Encoding.UTF8.GetBytes("A")),
            ("x.cs", Encoding.UTF8.GetBytes("B")),
        });
        var pNorm = OpenZipSafe(norm);
        r.Add("4c ./x.cs 与 x.cs 归一化同名拒收", Rejected(pNorm, PluginErrors.ManifestInvalid),
            "期望 E102;实际 " + Show(pNorm));

        string many = Path.Combine(root, "dup-many.zip");
        var entries = new List<(string, byte[])>
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
        };
        for (int i = 0; i < 100; i++)
        {
            entries.Add(("dup.cs", new[] { (byte)('a' + i % 26) }));
        }

        CreateZip(many, entries);
        var pMany = OpenZipSafe(many);
        r.Add("4d 100 个同名条目拒收", Rejected(pMany, PluginErrors.ManifestInvalid),
            "期望 E102;实际 " + Show(pMany)
            + (pMany.Source is null ? "" : ";去重后仅 " + pMany.Source.Entries.Distinct(StringComparer.Ordinal).Count() + " 个名字"));

        var gateMany = GateCheckSafe(many);
        r.Add("4e 同名包在门禁层同样拒收", gateMany.ErrorCode == PluginErrors.ManifestInvalid,
            "期望 E102;实际 " + gateMany.ErrorCode + " " + gateMany.Detail);

        string distinct = Path.Combine(root, "distinct-65.zip");
        var distinctEntries = new List<(string, byte[])> { ("plugin.json", Encoding.UTF8.GetBytes("{}")) };
        for (int i = 0; i < 65; i++)
        {
            distinctEntries.Add(("f" + i.ToString("D2") + ".cs", new byte[] { 0x2F, 0x2F }));
        }

        CreateZip(distinct, distinctEntries);
        var pDistinct = OpenZipSafe(distinct);
        int sourceCount = pDistinct.Source is null ? 0 : pDistinct.Source.Entries.Count(n => n.EndsWith(".cs", StringComparison.Ordinal));
        r.Add("4f 65 个不同名源码条目全部收录(F 版没有条目上限)",
            pDistinct.Source is not null && pDistinct.Error is null && sourceCount == 65,
            "期望 接受并收录 65 条源码;实际 " + Show(pDistinct)
            + (pDistinct.Source is null ? "" : ";源码 " + sourceCount + " 条,全部条目 " + pDistinct.Source.Entries.Count + " 条"));
    }

    // ────────────── 5. 条目名里的控制字符与全角 ──────────────

    /// <summary>5) 条目名含 NUL、`;:`、全角 ａ.cs 与半角 a.cs 并存。F 版不做路径校验,一律按字面收录。</summary>
    private static void HostileEntryNames(SuiteResult r, string root)
    {
        string nul = Path.Combine(root, "nul-name.zip");
        bool nulWritable = true;
        try
        {
            CreateZip(nul, new (string, byte[])[]
            {
                ("plugin.json", Encoding.UTF8.GetBytes("{}")),
                ("a\0.cs", Encoding.UTF8.GetBytes("// nul")),
            });
        }
        catch (Exception ex)
        {
            nulWritable = false;
            r.Note("ZipArchive 拒绝写含 NUL 的条目名,用例 5a/5b 不可执行:" + ex.GetType().Name + " " + ex.Message);
        }

        if (nulWritable)
        {
            var pNul = OpenZipSafe(nul);
            bool keptNul = pNul.Source is not null
                && pNul.Source.Entries.Contains("a\0.cs", StringComparer.Ordinal)
                && pNul.Source.ReadText("a\0.cs") == "// nul";
            r.Add("5a 条目名含 NUL 按字面收录且能读回", keptNul,
                "期望 F 版无路径校验,名字原样进 Entries 且能按同一键读回;实际 " + Show(pNul)
                + (pNul.Source is null ? "" : ";Entries = " + string.Join(",", pNul.Source.Entries.Select(Escape))));

            string nulManifest = Manifest(files: "[{\"path\":\"a\\u0000.cs\"}]");
            var gateNul = GateCheckSafe(nul, nulManifest);
            r.Add("5b 含 NUL 的 files 路径在门 4 放行(路径可用性不看这里)",
                gateNul.Passed && gateNul.Manifest is not null
                && gateNul.Manifest.Files.Count == 1
                && gateNul.Manifest.Files[0].Path.IndexOf('\0') >= 0,
                "期望 门 4 只看契约形态,清单里的字面路径原样带进 Manifest;实际 "
                + (gateNul.Passed ? "通过" : gateNul.ErrorCode + " " + gateNul.Detail));
        }

        string punctuation = Path.Combine(root, "punct-name.zip");
        CreateZip(punctuation, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("a;:.cs", Encoding.UTF8.GetBytes("// punct")),
        });
        var pPunct = OpenZipSafe(punctuation);
        r.Add("5c 条目名 a;:.cs 按字面收录并读回",
            pPunct.Source is not null && pPunct.Source.Entries.Contains("a;:.cs", StringComparer.Ordinal)
            && pPunct.Source.ReadText("a;:.cs") == "// punct",
            "期望 不抛异常,按内存键收录,不拼真实路径;实际 " + Show(pPunct));

        string wide = Path.Combine(root, "unicode-name.zip");
        CreateZip(wide, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("ａ.cs", Encoding.UTF8.GetBytes("// wide")),
            ("a.cs", Encoding.UTF8.GetBytes("// ascii")),
        });
        var pWide = OpenZipSafe(wide);
        bool wideOk = pWide.Source is not null
            && pWide.Source.Entries.Contains("ａ.cs", StringComparer.Ordinal)
            && pWide.Source.Entries.Contains("a.cs", StringComparer.Ordinal)
            && pWide.Source.ReadText("ａ.cs") == "// wide"
            && pWide.Source.ReadText("a.cs") == "// ascii";
        r.Add("5d 全角 ａ.cs 与半角 a.cs 各自独立", wideOk,
            "期望 两个名字按 Ordinal 不同,不互相覆盖;实际 " + Show(pWide)
            + (pWide.Source is null ? "" : ";Entries = " + string.Join(",", pWide.Source.Entries)));
    }

    // ─────────────────── 6. 路径写法 ───────────────────

    /// <summary>
    /// 6) 七种路径写法。F 版删掉了路径防护,归一化只换斜杠、去空段与 `./`,
    /// 所以 `..` 段一律按字面保留、整段名字原样进内容表,不解析成真实路径。
    /// </summary>
    private static void PathBypass(SuiteResult r, string root)
    {
        (string Payload, string Expected, bool Considered, string Why)[] cases =
        {
            ("..\\..\\evil.cs", "../../evil.cs", true, "反斜杠换成正斜杠,.. 段原样保留"),
            (".../evil.cs", ".../evil.cs", true, "`...` 不是 `..` 段,按字面名"),
            ("..%2fevil.cs", "..%2fevil.cs", true, "% 不解码,整段是字面名"),
            ("\\\\?\\C:\\evil.cs", "?/C:/evil.cs", true, "前导空段被丢掉,其余原样"),
            ("C:evil.cs", "C:evil.cs", true, "盘符冒号只是字面字符"),
            ("/etc/passwd", "etc/passwd", false, "不是 .cs/.json,不读内容但记入 Seen"),
            ("sub/../../evil.cs", "sub/../../evil.cs", true, ".. 段夹在中间同样原样保留"),
        };

        foreach ((string payload, string expected, bool considered, string why) in cases)
        {
            string zip = Path.Combine(root, "path-" + Math.Abs(payload.GetHashCode()).ToString() + ".zip");
            CreateZip(zip, new (string, byte[])[]
            {
                ("plugin.json", Encoding.UTF8.GetBytes("{}")),
                (payload, Encoding.UTF8.GetBytes("// evil")),
            });
            var p = OpenZipSafe(zip);
            string label = "6 " + payload + " → " + (considered ? "字面收录" : "只记 Seen");

            bool ok = p.Source is not null && p.Error is null;
            if (ok && considered)
            {
                ok = p.Source!.Entries.Contains(expected, StringComparer.Ordinal)
                    && p.Source.ReadText(expected) == "// evil";
            }
            else if (ok)
            {
                ok = !p.Source!.Entries.Contains(expected, StringComparer.Ordinal)
                    && p.Source.Seen(expected);
            }

            r.Add(label, ok,
                "期望 归一化后是「" + expected + "」(" + why + "),不拒收、不拼真实路径;实际 " + Show(p));
        }

        string dotDot = Path.Combine(root, "path-dotdot-read.zip");
        CreateZip(dotDot, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("../../evil.cs", Encoding.UTF8.GetBytes("// evil")),
        });
        var pd = OpenZipSafe(dotDot);
        r.Add("6h .. 路径按内存键读回,不走文件系统",
            pd.Source is not null && pd.Source.ReadText("../../evil.cs") == "// evil",
            "期望 ReadText 直接命中内存字典;实际 " + Show(pd));
    }

    // ─────────────────── 7. 已删除的限额 ───────────────────

    /// <summary>7) 单文件 256 KB / 总量 2 MB / 条目 64 的恰好值与 +1。F 版全删,六个值一律接受。</summary>
    private static void QuotaBoundaries(SuiteResult r, string root)
    {
        string exactFile = Path.Combine(root, "file-exact.zip");
        CreateZip(exactFile, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("src/edge.cs", Filled(FileQuota, (byte)'a')),
        });
        var pExactFile = OpenZipSafe(exactFile);
        r.Add("7a 单文件 256 KB 整接受", pExactFile.Source is not null
                && pExactFile.Source.ReadBytes("src/edge.cs")?.Length == FileQuota,
            "期望 接受且内容完整;实际 " + Show(pExactFile));

        string overFile = Path.Combine(root, "file-over.zip");
        CreateZip(overFile, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("src/edge.cs", Filled(FileQuota + 1, (byte)'a')),
        });
        var pOverFile = OpenZipSafe(overFile);
        r.Add("7b 单文件 256 KB + 1 也接受(没有单文件上限)", pOverFile.Source is not null
                && pOverFile.Source.ReadBytes("src/edge.cs")?.Length == FileQuota + 1,
            "期望 接受且内容完整;实际 " + Show(pOverFile));

        string exactTotal = Path.Combine(root, "total-exact.zip");
        var exactEntries = new List<(string, byte[])> { ("plugin.json", Encoding.UTF8.GetBytes("{}")) }; // 2 字节
        for (int i = 0; i < 7; i++)
        {
            exactEntries.Add(("src/p" + i + ".cs", Filled(FileQuota, (byte)'b'))); // 7 × 262144
        }

        exactEntries.Add(("src/tail.cs", Filled(FileQuota - 2, (byte)'c'))); // 262142,合计正好 2 MB
        CreateZip(exactTotal, exactEntries);
        var pExactTotal = OpenZipSafe(exactTotal);
        r.Add("7c 总量 2 MB 整接受", pExactTotal.Source is not null && pExactTotal.Source.Entries.Count == 9,
            "期望 接受 9 条;实际 " + Show(pExactTotal));

        string overTotal = Path.Combine(root, "total-over.zip");
        var overEntries = new List<(string, byte[])> { ("plugin.json", Encoding.UTF8.GetBytes("{}")) };
        for (int i = 0; i < 7; i++)
        {
            overEntries.Add(("src/p" + i + ".cs", Filled(FileQuota, (byte)'b')));
        }

        overEntries.Add(("src/tail.cs", Filled(FileQuota - 1, (byte)'c'))); // 262143,合计 2 MB + 1
        CreateZip(overTotal, overEntries);
        var pOverTotal = OpenZipSafe(overTotal);
        r.Add("7d 总量 2 MB + 1 也接受(没有总量上限)", pOverTotal.Source is not null && pOverTotal.Source.Entries.Count == 9,
            "期望 接受 9 条;实际 " + Show(pOverTotal));

        string exactCount = Path.Combine(root, "count-64.zip");
        var countEntries = new List<(string, byte[])> { ("plugin.json", Encoding.UTF8.GetBytes("{}")) };
        for (int i = 0; i < 63; i++)
        {
            countEntries.Add(("c" + i.ToString("D2") + ".cs", new byte[] { 0x2F, 0x2F }));
        }

        CreateZip(exactCount, countEntries);
        var pExactCount = OpenZipSafe(exactCount);
        r.Add("7e 64 条目整接受", pExactCount.Source is not null && pExactCount.Source.Entries.Count == 64,
            "期望 64 条;实际 " + Show(pExactCount));

        string overCount = Path.Combine(root, "count-65.zip");
        var overCountEntries = new List<(string, byte[])> { ("plugin.json", Encoding.UTF8.GetBytes("{}")) };
        for (int i = 0; i < 64; i++)
        {
            overCountEntries.Add(("c" + i.ToString("D2") + ".cs", new byte[] { 0x2F, 0x2F }));
        }

        CreateZip(overCount, overCountEntries);
        var pOverCount = OpenZipSafe(overCount);
        r.Add("7f 65 条目也接受(没有条目上限)", pOverCount.Source is not null && pOverCount.Source.Entries.Count == 65,
            "期望 65 条;实际 " + Show(pOverCount));

        r.Note("7a–7f 断言的是 F 版事实:包体积、单文件、总量、条目数、路径深度五个限额连同 E105 一起删除。");
    }

    // ─────────────── 成功路径的错误码契约 ───────────────

    /// <summary>成功打开时 errorCode 必须是空串,否则按错误码判断的调用方会误判。</summary>
    private static void SuccessCode(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "success.zip");
        CreateZip(zip, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            ("Hello.cs", Encoding.UTF8.GetBytes("// hello")),
        });

        PluginSource? zipSource = null;
        string zipCode = string.Empty;
        string zipDetail = string.Empty;
        bool zipThrew = false;
        try
        {
            zipSource = PluginSource.OpenZip(zip, out zipCode, out zipDetail);
        }
        catch (Exception ex)
        {
            zipThrew = true;
            zipDetail = ex.GetType().Name + ": " + ex.Message;
        }

        r.Add("S1 成功打开 zip 时 errorCode 为空", zipSource is not null && !zipThrew && zipCode.Length == 0,
            "期望 返回来源且 errorCode 为空;实际 source=" + (zipSource is not null)
            + " code=" + (zipCode.Length == 0 ? "(空)" : zipCode) + " detail=" + zipDetail);

        string dir = Path.Combine(root, "success-dir");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}", NoBom);
        File.WriteAllText(Path.Combine(dir, "Hello.cs"), "// hello", NoBom);

        PluginSource? dirSource = null;
        string dirCode = string.Empty;
        string dirDetail = string.Empty;
        bool dirThrew = false;
        try
        {
            dirSource = PluginSource.OpenDirectory(dir, out dirCode, out dirDetail);
        }
        catch (Exception ex)
        {
            dirThrew = true;
            dirDetail = ex.GetType().Name + ": " + ex.Message;
        }

        r.Add("S2 成功打开目录时 errorCode 为空", dirSource is not null && !dirThrew && dirCode.Length == 0,
            "期望 返回来源且 errorCode 为空;实际 source=" + (dirSource is not null)
            + " code=" + (dirCode.Length == 0 ? "(空)" : dirCode) + " detail=" + dirDetail);

        // 两种形态的收录顺序不同：zip 按条目顺序，目录按绝对路径 Ordinal 排序；只比集合
        string[] zipNames = zipSource is null ? Array.Empty<string>() : zipSource.Entries.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        string[] dirNames = dirSource is null ? Array.Empty<string>() : dirSource.Entries.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        r.Add("S3 zip 与目录两种形态收录同一批条目",
            zipSource is not null && dirSource is not null && zipNames.SequenceEqual(dirNames, StringComparer.Ordinal),
            "zip = " + string.Join(",", zipNames) + " 目录 = " + string.Join(",", dirNames));
    }

    // ─────────────── 8. 目录形态:超深嵌套与符号链接 ───────────────

    /// <summary>8) 100 段路径与目录符号链接。F 版删了深度与链接防护:一律接受并跟随。</summary>
    private static void DirectoryHostile(SuiteResult r, string root)
    {
        string deepZip = Path.Combine(root, "deep-100.zip");
        string deepName = string.Join("/", Enumerable.Range(1, 100).Select(i => "d" + i)) + "/deep.cs";
        CreateZip(deepZip, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{}")),
            (deepName, Encoding.UTF8.GetBytes("// deep")),
        });
        var pDeep = OpenZipSafe(deepZip);
        r.Add("8a zip 内 100 段路径接受(没有深度上限)",
            pDeep.Source is not null && pDeep.Source.Entries.Contains(deepName, StringComparer.Ordinal)
            && pDeep.Source.ReadText(deepName) == "// deep",
            "期望 100 段路径原样收录且不栈溢出;实际 " + Show(pDeep));

        string deepDir = Path.Combine(root, "deep-dir");
        string current = deepDir;
        bool deepDirBuilt = true;
        try
        {
            for (int i = 0; i < 100; i++)
            {
                current = Path.Combine(current, "d");
                Directory.CreateDirectory(current);
            }

            File.WriteAllText(Path.Combine(current, "deep.cs"), "// deep", NoBom);
            File.WriteAllText(Path.Combine(deepDir, "plugin.json"), "{}", NoBom);
        }
        catch (Exception ex)
        {
            deepDirBuilt = false;
            r.Note("目录形态 100 层在本机建不出来(MAX_PATH 限制):" + ex.GetType().Name + " " + ex.Message
                + ";该夹具由 8a 的 zip 条目名覆盖。");
        }

        if (deepDirBuilt)
        {
            var pDir = OpenDirectorySafe(deepDir);
            bool foundDeep = pDir.Source is not null
                && pDir.Source.Entries.Any(n => n.EndsWith("deep.cs", StringComparison.Ordinal));
            r.Add("8c 目录 100 层嵌套照样收录", foundDeep,
                "期望 递归走完并收录 deep.cs;实际 " + Show(pDir)
                + (pDir.Source is null ? "" : ";Entries " + pDir.Source.Entries.Count + " 条"));
        }

        string site = Path.Combine(root, "site");
        string real = Path.Combine(site, "real");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(site, "plugin.json"), "{}", NoBom);
        File.WriteAllText(Path.Combine(real, "hello.cs"), "// real", NoBom);

        string link = Path.Combine(site, "link");
        bool linkBuilt = TryCreateDirectoryLink(link, real);
        if (!linkBuilt)
        {
            r.Note("本机不允许创建目录符号链接(需要 SeCreateSymbolicLinkPrivilege 或开发者模式),用例 8d/8e 未验证。");
        }
        else
        {
            var pLink = OpenDirectorySafe(site);
            bool ok = pLink.Source is not null
                && pLink.Source.Entries.Contains("link/hello.cs", StringComparer.Ordinal)
                && pLink.Source.Entries.Contains("real/hello.cs", StringComparer.Ordinal)
                && pLink.Source.Entries.Count == 3;
            r.Add("8d 目录符号链接被跟随(F 版不跳链接)", ok,
                "期望 3 条(plugin.json + real/hello.cs + link/hello.cs);实际 " + Show(pLink)
                + (pLink.Source is null ? "" : ";Entries = " + string.Join(",", pLink.Source.Entries)));

            string site2 = Path.Combine(root, "site-escape");
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(site2);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "secret.cs"), "// 包外文件", NoBom);
            File.WriteAllText(Path.Combine(site2, "plugin.json"), "{}", NoBom);
            if (TryCreateDirectoryLink(Path.Combine(site2, "link"), outside))
            {
                var pEscape = OpenDirectorySafe(site2);
                bool leaked = pEscape.Source is not null
                    && pEscape.Source.Entries.Any(n => n.Contains("secret", StringComparison.Ordinal));
                r.Add("8e 链接指向包外时也会读进来(F 版没有路径防护)", leaked,
                    "期望 记录事实:链接目标在包外也照读,包来源只认服主给的内容;实际 " + Show(pEscape)
                    + (pEscape.Source is null ? "" : ";Entries = " + string.Join(",", pEscape.Source.Entries)));
            }
        }
    }

    // ─────────────── 9. 8 线程并发打开同一个 zip ───────────────

    /// <summary>9) 8 个线程同时 OpenZip 同一个文件:结果必须一致,不许互相踩句柄。</summary>
    private static void ConcurrentOpen(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "concurrent.zip");
        CreateZip(zip, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes("{\"id\":\"concurrent\"}")),
            ("src/hello.cs", Encoding.UTF8.GetBytes("// hello")),
        });

        const int Threads = 8;
        string[] outcomes = new string[Threads]; // 每线程一行结果
        var workers = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int index = t;
            workers[t] = new Thread(() =>
            {
                try
                {
                    PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
                    outcomes[index] = source is null
                        ? "err:" + code + ":" + detail
                        : "ok:" + source.ReadText("plugin.json");
                }
                catch (Exception ex)
                {
                    outcomes[index] = "throw:" + ex.GetType().Name + ":" + ex.Message;
                }
            })
            { IsBackground = true, Name = "fuzz-open-" + index };
            workers[t].Start();
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }

        int okCount = outcomes.Count(o => o.StartsWith("ok:", StringComparison.Ordinal));
        int throwCount = outcomes.Count(o => o.StartsWith("throw:", StringComparison.Ordinal));
        bool consistent = okCount == Threads || okCount == 0;
        r.Add("9a 8 线程并发打开结果一致", consistent && throwCount == 0,
            "期望 全成功或全干净失败,无异常;实际 成功 " + okCount + " / 异常 " + throwCount
            + " / 明细 " + string.Join(" | ", outcomes));

        if (okCount == Threads)
        {
            r.Add("9b 并发打开后内容一致", outcomes.All(o => string.Equals(o, "ok:{\"id\":\"concurrent\"}", StringComparison.Ordinal)),
                "期望 8 份内容都等于清单原文;实际 " + string.Join(" | ", outcomes));
        }
    }

    // ─────────────── 10. zxm 字段极端写法 ───────────────

    /// <summary>10) 六种 zxm 写法:先记解析器判定,再过门禁确认最终收不收。</summary>
    private static void ZxmAttack(SuiteResult r)
    {
        string host = PluginManifest.HostVersion; // 当前宿主版本,写进每条说明
        (string Zxm, bool Supported, bool Contains)[] cases =
        {
            ("", false, false),
            (">=0.0.0", true, true),
            (">=0.5.0-beta", false, false),
            ("~0.5", false, false),
            ("0.5.*", false, false),
            (">=1.0.0 <0.1.0", true, false),
        };

        foreach ((string zxm, bool supported, bool contains) in cases)
        {
            VersionRange range = VersionRange.Parse(zxm);
            PluginGateResult gate = GateCheckSafe(View(Manifest(zxm: zxm), PackFile("Hello.cs")));
            bool expectedPass = supported && contains;
            bool actualPass = gate.Passed;
            bool ok = range.IsSupported == supported
                && range.Contains(host) == contains
                && ((expectedPass && actualPass) || (!expectedPass && gate.ErrorCode == PluginErrors.VersionMismatch));

            r.Add("10 zxm=\"" + zxm + "\" 判定",
                ok,
                "期望 IsSupported=" + supported + " Contains=" + contains + " 门禁=" + (expectedPass ? "通过" : "E104")
                + ";实际 IsSupported=" + range.IsSupported + " Contains(host=" + host + ")=" + range.Contains(host)
                + " 门禁=" + (gate.Passed ? "通过" : gate.ErrorCode + " " + gate.Detail));
        }
    }

    // ─────────────── 11. loader 数组 ───────────────

    /// <summary>11) loader 空数组 / 重复 / 0 / 小数。</summary>
    private static void LoaderAttack(SuiteResult r)
    {
        PluginGateResult empty = GateCheckSafe(View(Manifest(loader: "[]"), PackFile("Hello.cs")));
        r.Add("11a loader 空数组拒收", !empty.Passed && empty.ErrorCode == PluginErrors.VersionMismatch,
            "期望 E104(至少一个 ∈{1});实际 " + empty.ErrorCode + " " + empty.Detail);

        PluginGateResult zero = GateCheckSafe(View(Manifest(loader: "[0]"), PackFile("Hello.cs")));
        r.Add("11b loader [0] 拒收", !zero.Passed && zero.ErrorCode == PluginErrors.VersionMismatch,
            "期望 E104;实际 " + zero.ErrorCode + " " + zero.Detail);

        PluginGateResult dup = GateCheckSafe(View(Manifest(loader: "[1,1]"), PackFile("Hello.cs")));
        r.Add("11c loader [1,1] 按规范放行", dup.Passed,
            "期望 通过(「至少一个 ∈{1}」,重复不违规);实际 "
            + (dup.Passed ? "通过" : dup.ErrorCode + " " + dup.Detail));

        PluginGateResult mixed = GateCheckSafe(View(Manifest(loader: "[2,1]"), PackFile("Hello.cs")));
        r.Add("11d loader [2,1] 放行(任一为 1 即过)", mixed.Passed,
            "期望 任一元素为 1 即通过;实际 " + (mixed.Passed ? "通过" : mixed.ErrorCode + " " + mixed.Detail));

        PluginGateResult allZero = GateCheckSafe(View(Manifest(loader: "[0,0,0]"), PackFile("Hello.cs")));
        r.Add("11e loader [0,0,0] 拒收", !allZero.Passed && allZero.ErrorCode == PluginErrors.VersionMismatch,
            "期望 E104;实际 " + allZero.ErrorCode + " " + allZero.Detail);

        PluginGateResult fractional = GateCheckSafe(View(Manifest(loader: "[1.5]"), PackFile("Hello.cs")));
        r.Add("11f loader [1.5] 拒收", !fractional.Passed && fractional.ErrorCode == PluginErrors.ManifestInvalid,
            "期望 E102 整数校验;实际 " + fractional.ErrorCode + " " + fractional.Detail);

        PluginGateResult notArray = GateCheckSafe(View(Manifest(loader: "1"), PackFile("Hello.cs")));
        r.Add("11g loader 不是数组拒收", !notArray.Passed && notArray.ErrorCode == PluginErrors.ManifestInvalid,
            "期望 E102「loader 必须是数组」;实际 " + notArray.ErrorCode + " " + notArray.Detail);
    }

    // ─────────────── 12. manifest 九字段契约面 ───────────────

    /// <summary>
    /// 12) 已删除的 provides 与新增的 version / requires[].version / files 下限。
    /// 逐条按 F 版文案判定,不用「任何失败都算过」的宽口径。
    /// </summary>
    private static void ManifestContract(SuiteResult r)
    {
        PluginManifest? withProvides = PluginManifest.TryParse(Manifest(extra: "\"provides\":{\"api\":2}"), out string cP, out string dP);
        r.Add("12a provides 是不认识的字段(E102)", withProvides is null
                && cP == PluginErrors.ManifestInvalid
                && string.Equals(dP, "不认识的字段：provides", StringComparison.Ordinal),
            "期望 E102 且文案逐字「不认识的字段：provides」;实际 "
            + (withProvides is null ? cP + " " + dP : "解析成功"));

        PluginManifest? noVersion = PluginManifest.TryParse(
            "{\"name\":\"x\",\"id\":\"fuzz_demo\",\"description\":\"x\",\"zxm\":\">=0.0.0\",\"loader\":[1],\"files\":[{\"path\":\"Hello.cs\"}]}",
            out string cV, out string dV);
        r.Add("12b 缺 version 拒收(E102)", noVersion is null && cV == PluginErrors.ManifestInvalid
                && string.Equals(dV, "缺少必填字段：version", StringComparison.Ordinal),
            "期望 E102「缺少必填字段：version」;实际 " + (noVersion is null ? cV + " " + dV : "解析成功"));

        PluginManifest? twoPart = PluginManifest.TryParse(Manifest(version: "1.0"), out string c2, out string d2);
        r.Add("12c version 两段拒收", twoPart is null && c2 == PluginErrors.ManifestInvalid
                && d2.Contains("version 必须是三段整数", StringComparison.Ordinal),
            "期望 E102 三段整数;实际 " + (twoPart is null ? c2 + " " + d2 : "解析成功"));

        PluginManifest? fourPart = PluginManifest.TryParse(Manifest(version: "1.0.0.0"), out string c4, out string d4);
        r.Add("12d version 四段拒收", fourPart is null && c4 == PluginErrors.ManifestInvalid
                && d4.Contains("version 必须是三段整数", StringComparison.Ordinal),
            "期望 E102 三段整数;实际 " + (fourPart is null ? c4 + " " + d4 : "解析成功"));

        PluginManifest? threePart = PluginManifest.TryParse(Manifest(version: "1.0.0"), out string c3, out string d3);
        r.Add("12e version 三段整数通过", threePart is not null
                && string.Equals(threePart.Version, "1.0.0", StringComparison.Ordinal),
            "期望 通过且版本原样带出;实际 " + (threePart is null ? c3 + " " + d3 : threePart.Version));

        PluginManifest? emptyFiles = PluginManifest.TryParse(Manifest(files: "[]"), out string cF, out string dF);
        r.Add("12f files 空数组拒收(E102)", emptyFiles is null && cF == PluginErrors.ManifestInvalid
                && string.Equals(dF, "files 至少要 1 项", StringComparison.Ordinal),
            "期望 E102「files 至少要 1 项」;实际 " + (emptyFiles is null ? cF + " " + dF : "解析成功"));

        PluginManifest? requiresNoVersion = PluginManifest.TryParse(
            Manifest(requires: "[{\"id\":\"qqbot\"}]"), out string cR, out string dR);
        r.Add("12g requires 缺 version 拒收", requiresNoVersion is null && cR == PluginErrors.ManifestInvalid
                && string.Equals(dR, "requires 缺少必填字段：version", StringComparison.Ordinal),
            "期望 E102「requires 缺少必填字段：version」;实际 " + (requiresNoVersion is null ? cR + " " + dR : "解析成功"));

        PluginManifest? requiresApi = PluginManifest.TryParse(
            Manifest(requires: "[{\"id\":\"qqbot\",\"api\":\">=1\"}]"), out string cA, out string dA);
        r.Add("12h requires 里的 api 是不认识的字段", requiresApi is null && cA == PluginErrors.ManifestInvalid
                && string.Equals(dA, "requires 里不认识的字段：api", StringComparison.Ordinal),
            "期望 E102「requires 里不认识的字段：api」;实际 " + (requiresApi is null ? cA + " " + dA : "解析成功"));

        PluginManifest? requiresOk = PluginManifest.TryParse(
            Manifest(requires: "[{\"id\":\"qqbot\",\"version\":\">=2.0.0\"}]"), out string cRO, out string dRO);
        r.Add("12i requires 带 version 通过并带出两条字段", requiresOk is not null
                && requiresOk.Requires.Count == 1
                && string.Equals(requiresOk.Requires[0].Id, "qqbot", StringComparison.Ordinal)
                && string.Equals(requiresOk.Requires[0].Version, ">=2.0.0", StringComparison.Ordinal),
            "期望 通过且 id/version 原样;实际 " + (requiresOk is null ? cRO + " " + dRO : requiresOk.Requires[0].Id + " " + requiresOk.Requires[0].Version));

        PluginManifest? badHot = PluginManifest.TryParse(Manifest(hotReload: "\"yes\""), out string cH, out string dH);
        r.Add("12j hotReload 非布尔拒收", badHot is null && cH == PluginErrors.ManifestInvalid
                && string.Equals(dH, "hotReload 必须是 true 或 false", StringComparison.Ordinal),
            "期望 E102;实际 " + (badHot is null ? cH + " " + dH : "解析成功"));

        PluginManifest? hotTrue = PluginManifest.TryParse(Manifest(hotReload: "true"), out string cT, out string dT);
        r.Add("12k hotReload=true 通过且生效", hotTrue is not null && hotTrue.HotReload,
            "期望 通过且 HotReload 为 true;实际 " + (hotTrue is null ? cT + " " + dT : hotTrue.HotReload.ToString()));

        PluginManifest? noHot = PluginManifest.TryParse(Manifest(), out string cN, out string dN);
        r.Add("12l 不写 hotReload 默认 false", noHot is not null && !noHot.HotReload,
            "期望 通过且 HotReload 为 false;实际 " + (noHot is null ? cN + " " + dN : noHot.HotReload.ToString()));
    }

    // ─────────────── 12½. id 正则边界 ───────────────

    /// <summary>12½) id 必须 ^[a-z][a-z0-9_]{1,31}$:长度 2–32,首字符小写字母,其余小写字母/数字/下划线。</summary>
    private static void IdBoundary(SuiteResult r)
    {
        (string Id, bool Pass, string Why)[] cases =
        {
            ("a", false, "只有 1 个字符,量词要求至少 2 个"),
            ("ab", true, "最短合法 id"),
            ("a_9", true, "下划线与数字都允许"),
            ("A1", false, "首字符必须小写"),
            ("1a", false, "首字符不能是数字"),
            ("_a", false, "首字符不能是下划线"),
            ("a-b", false, "连字符不在字符集里"),
            (new string('a', 32), true, "32 个字符是上限内的最大值"),
            (new string('a', 33), false, "33 个字符超上限"),
            (new string('a', 2) + "长", false, "非 ASCII 不在字符集里"),
        };

        foreach ((string id, bool pass, string why) in cases)
        {
            string label = "ID " + (id.Length > 8 ? "长度 " + id.Length + " 的 id" : "id=" + id);
            PluginGateResult gate = GateCheckSafe(View(Manifest(id: id), PackFile("Hello.cs")));
            bool ok = pass ? gate.Passed : !gate.Passed && gate.ErrorCode == PluginErrors.IdInvalid;
            r.Add(label, ok,
                "期望 " + (pass ? "通过" : "E103") + "(" + why + ");实际 "
                + (gate.Passed ? "通过" : gate.ErrorCode + " " + gate.Detail));
        }
    }

    // ─────────────── 13. name 边界 ───────────────

    /// <summary>13) name 1 字 / 40 字 / 41 字 / 控制字符 / 空白。</summary>
    private static void NameBoundary(SuiteResult r)
    {
        string one = "a";
        string forty = new('长', 40);
        string fortyOne = new('长', 41);

        bool oneOk = PluginManifest.TryParse(Manifest(name: one), out string c1, out string d1) is not null;
        r.Add("13a name 恰好 1 字通过", oneOk, "期望 通过(1–40);实际 " + (oneOk ? "通过" : c1 + " " + d1));

        PluginManifest? parsedForty = PluginManifest.TryParse(Manifest(name: forty), out string c2, out string d2);
        r.Add("13b name 恰好 40 字通过", parsedForty is not null && parsedForty.Name.Length == 40,
            "期望 通过;实际 " + (parsedForty is null ? c2 + " " + d2 : "长度 " + parsedForty.Name.Length));

        PluginManifest? parsedFortyOne = PluginManifest.TryParse(Manifest(name: fortyOne), out string c3, out string d3);
        r.Add("13c name 41 字拒收", parsedFortyOne is null && c3 == PluginErrors.ManifestInvalid,
            "期望 E102 三段整数那句之外的长度文案;实际 " + (parsedFortyOne is null ? c3 + " " + d3 : "接受"));

        string control = "a\u0001b"; // 中间夹一个 SOH 控制字符
        PluginManifest? parsedControl = PluginManifest.TryParse(Manifest(name: control), out string c4, out string d4);
        r.Add("13d name 含控制字符记录实际(规范只限长度)", parsedControl is not null,
            "期望 只限 1–40 字 → 通过;实际 "
            + (parsedControl is null ? c4 + " " + d4 : "接受,长度 " + parsedControl.Name.Length));

        string blanks = "   ";
        PluginManifest? parsedBlank = PluginManifest.TryParse(Manifest(name: blanks), out string c5, out string d5);
        r.Add("13e name 全空白记录实际", parsedBlank is not null,
            "期望 记录;实际 " + (parsedBlank is null ? c5 + " " + d5 : "接受,长度 " + parsedBlank.Name.Length));

        r.Note("缺口:name 不检查控制字符 / 全空白,只数 UTF-16 长度;日志与界面展示需自行转义。");
    }

    // ─────────────── 14. JSON 深嵌套 ───────────────

    /// <summary>14) 100 层嵌套:数组与对象各一份,必须 E102(解析失败)且不许栈溢出。</summary>
    private static void JsonDepthAttack(SuiteResult r)
    {
        string deepArray = new string('[', 100) + new string(']', 100);
        string manifestArray = "{\"name\":\"深\",\"id\":\"fuzz_demo\",\"version\":\"1.0.0\",\"description\":\"x\","
            + "\"zxm\":\">=0.0.0\",\"loader\":[1],\"files\":" + deepArray + "}";
        bool arrayOk = TryParseSafe(manifestArray, out string codeA, out string detailA);
        r.Add("14a files 里 100 层数组", !arrayOk && codeA == PluginErrors.ManifestInvalid,
            "期望 E102(JSON 解析失败归门 2)且不抛;实际 " + (arrayOk ? "解析成功" : codeA + " " + detailA));
        r.Add("14a2 深度超限的说明用中文", !arrayOk
                && !detailA.Contains("The maximum configured depth", StringComparison.Ordinal)
                && detailA.Contains("深度", StringComparison.Ordinal),
            "期望 detail 含「深度」且不透出 System.Text.Json 英文原文;实际 " + (arrayOk ? "(解析成功)" : detailA));

        StringBuilder objects = new("\"extra\":"); // 100 层对象,拼在必填字段之后
        for (int i = 0; i < 100; i++)
        {
            objects.Append("{\"a\":");
        }

        objects.Append('0');
        for (int i = 0; i < 100; i++)
        {
            objects.Append('}');
        }

        string manifestObject = "{\"name\":\"深\",\"id\":\"fuzz_demo\",\"version\":\"1.0.0\",\"description\":\"x\","
            + "\"zxm\":\">=0.0.0\",\"loader\":[1],\"files\":[]," + objects + "}";
        bool objectOk = TryParseSafe(manifestObject, out string codeB, out string detailB);
        r.Add("14b 未知字段里 100 层对象", !objectOk && codeB == PluginErrors.ManifestInvalid
                && detailB.Contains("深度", StringComparison.Ordinal),
            "期望 深度先于字段白名单判错,E102 且文案含「深度」;实际 "
            + (objectOk ? "解析成功" : codeB + " " + detailB));

        string shallowArray = "[[1]]"; // 2 层数组,低于深度上限但类型不对
        string manifestShallow = "{\"name\":\"浅\",\"id\":\"fuzz_demo\",\"version\":\"1.0.0\",\"description\":\"x\","
            + "\"zxm\":\">=0.0.0\",\"loader\":[1],\"files\":" + shallowArray + "}";
        bool shallowOk = TryParseSafe(manifestShallow, out string codeC, out string detailC);
        r.Add("14c 浅层数组不触发深度错误而是类型错", !shallowOk && codeC == PluginErrors.ManifestInvalid
                && !detailC.Contains("深度", StringComparison.Ordinal),
            "期望 E102「files 的元素必须是对象」而不是深度文案;实际 "
            + (shallowOk ? "解析成功" : codeC + " " + detailC));
    }

    // ─────────────── 端到端:zip 过五道门 ───────────────

    /// <summary>zip 形态的完整包过一次五道门,证明前面的结论不是只在视图里成立。</summary>
    private static void GateEndToEndZip(SuiteResult r, string root)
    {
        string zip = Path.Combine(root, "good.zip");
        string manifest = Manifest(id: "fuzz_e2e", name: "端到端", files: "[{\"path\":\"Hello.cs\"}]");
        CreateZip(zip, new (string, byte[])[]
        {
            ("plugin.json", Encoding.UTF8.GetBytes(manifest)),
            ("Hello.cs", Encoding.UTF8.GetBytes("// hello")),
        });

        PluginGateResult result = GateCheckSafe(zip);
        r.Add("E2E zip 包五道门通过", result.Passed && result.Manifest is not null
                && string.Equals(result.Manifest.Id, "fuzz_e2e", StringComparison.Ordinal),
            "期望 通过并带出清单;实际 " + result.ErrorCode + " " + result.Detail);
        r.Add("E2E 通过后带出包来源", result.Source is not null && result.Manifest is not null
                && string.Equals(result.Manifest.PackagePath, result.Source.Location, StringComparison.Ordinal),
            result.Source?.Location ?? "(null)");
        r.Add("E2E 通过后清单路径是根上的 plugin.json",
            string.Equals(result.ManifestPath, "plugin.json", StringComparison.Ordinal),
            "实际 " + result.ManifestPath);
    }

    // ─────────────────────── 辅助 ───────────────────────

    private static bool Rejected((PluginSource? Source, string Code, string Detail, Exception? Error) probe, string code)
    {
        return probe.Source is null && probe.Error is null && string.Equals(probe.Code, code, StringComparison.Ordinal);
    }

    private static string Show((PluginSource? Source, string Code, string Detail, Exception? Error) probe)
    {
        if (probe.Error is not null)
        {
            return "抛异常 " + probe.Error.GetType().Name + ": " + probe.Error.Message;
        }

        return probe.Source is null
            ? "拒收 " + probe.Code + " " + probe.Detail
            : "接受(条目 " + probe.Source.Entries.Count + " 个)";
    }

    /// <summary>把条目名里的控制字符显示成可见形式,免得测试输出里出现裸 NUL。</summary>
    private static string Escape(string name)
    {
        return name.Replace("\0", "\\0", StringComparison.Ordinal);
    }

    /// <summary>打开 zip,把任何未捕获异常都收成结果,避免一条坏包打断整个套件。</summary>
    private static (PluginSource? Source, string Code, string Detail, Exception? Error) OpenZipSafe(string path)
    {
        try
        {
            PluginSource? source = PluginSource.OpenZip(path, out string code, out string detail);
            return (source, code, detail, null);
        }
        catch (Exception ex)
        {
            return (null, string.Empty, string.Empty, ex);
        }
    }

    /// <summary>打开目录,异常同样收成结果。</summary>
    private static (PluginSource? Source, string Code, string Detail, Exception? Error) OpenDirectorySafe(string path)
    {
        try
        {
            PluginSource? source = PluginSource.OpenDirectory(path, out string code, out string detail);
            return (source, code, detail, null);
        }
        catch (Exception ex)
        {
            return (null, string.Empty, string.Empty, ex);
        }
    }

    /// <summary>走五道门,异常收成一条失败结果。</summary>
    private static PluginGateResult GateCheckSafe(string path)
    {
        try
        {
            return PluginGate.Check(path, null);
        }
        catch (Exception ex)
        {
            return new PluginGateResult { ErrorCode = "throws", Detail = ex.GetType().Name + ": " + ex.Message };
        }
    }

    /// <summary>带着自定义清单走五道门(用于要替换清单字段的包);条目带上源码文本,门 4 才看得到导出标记。</summary>
    private static PluginGateResult GateCheckSafe(string path, string manifest)
    {
        try
        {
            PluginSource? source = PluginSource.OpenZip(path, out string code, out string detail);
            if (source is null)
            {
                return new PluginGateResult { ErrorCode = code, Detail = detail };
            }

            var files = new List<PluginPackageFile>(source.Entries.Count); // 条目快照,带文本
            foreach (string name in source.Entries)
            {
                files.Add(new PluginPackageFile(name, source.ReadBytes(name)?.Length ?? 0, source.ReadText(name)));
            }

            var view = new PluginPackageView
            {
                ManifestPath = "plugin.json",
                ManifestText = manifest,
                Files = files,
            };
            return PluginGate.Evaluate(view, null, source);
        }
        catch (Exception ex)
        {
            return new PluginGateResult { ErrorCode = "throws", Detail = ex.GetType().Name + ": " + ex.Message };
        }
    }

    /// <summary>只跑清单解析,异常收成一条失败。</summary>
    private static bool TryParseSafe(string json, out string code, out string detail)
    {
        try
        {
            PluginManifest? manifest = PluginManifest.TryParse(json, out code, out detail);
            return manifest is not null;
        }
        catch (Exception ex)
        {
            code = "throws";
            detail = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static PluginGateResult GateCheckSafe(PluginPackageView view)
    {
        try
        {
            return PluginGate.Evaluate(view, null);
        }
        catch (Exception ex)
        {
            return new PluginGateResult { ErrorCode = "throws", Detail = ex.GetType().Name + ": " + ex.Message };
        }
    }

    private static PluginPackageView View(string manifest, params PluginPackageFile[] files)
    {
        return new PluginPackageView { ManifestPath = "plugin.json", ManifestText = manifest, Files = files };
    }

    private static PluginPackageFile PackFile(string path, int length = 16)
    {
        return new PluginPackageFile(path, length);
    }

    /// <summary>造一份合法清单,只替换关心的字段。</summary>
    private static string Manifest(string name = "注入用例", string id = "fuzz_demo", string version = "1.0.0",
        string zxm = ">=0.0.0", string loader = "[1]", string files = "[{\"path\":\"Hello.cs\"}]",
        string? requires = null, string? hotReload = null, string? extra = null)
    {
        return "{\"name\":" + JsonString(name)
            + ",\"id\":" + JsonString(id)
            + ",\"version\":" + JsonString(version)
            + ",\"description\":\"敌意输入\""
            + ",\"zxm\":" + JsonString(zxm)
            + ",\"loader\":" + loader
            + ",\"files\":" + files
            + (hotReload is null ? string.Empty : ",\"hotReload\":" + hotReload)
            + (requires is null ? string.Empty : ",\"requires\":" + requires)
            + (extra is null ? string.Empty : "," + extra)
            + "}";
    }

    /// <summary>最小 JSON 字符串转义:引号、反斜杠、控制字符。</summary>
    private static string JsonString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (char ch in value)
        {
            switch (ch)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (ch < ' ')
                    {
                        builder.Append("\\u").Append(((int)ch).ToString("x4"));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>按顺序写条目,允许同名(字典装不下重名,所以用列表)。</summary>
    private static void CreateZip(string path, IReadOnlyList<(string Name, byte[] Data)> entries,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, level);
            using Stream entryStream = entry.Open();
            entryStream.Write(data, 0, data.Length);
        }
    }

    /// <summary>造一个恰好 target 字节的 zip:pad.bin 用存储模式,体积随填充线性增长。</summary>
    private static long BuildPaddedZip(string path, long target)
    {
        long pad = 0; // pad.bin 的字节数
        long actual = 0; // 当前文件字节数
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using (FileStream stream = File.Create(path))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "plugin.json", Encoding.UTF8.GetBytes(Manifest(id: "big", version: "1.0.0")));
                WriteEntry(archive, "hello.cs", Encoding.UTF8.GetBytes("// hi"));
                ZipArchiveEntry padEntry = archive.CreateEntry("pad.bin", CompressionLevel.NoCompression);
                using Stream padStream = padEntry.Open();
                byte[] zeros = new byte[64 * 1024];
                long left = pad;
                while (left > 0)
                {
                    int count = (int)Math.Min(zeros.Length, left);
                    padStream.Write(zeros, 0, count);
                    left -= count;
                }
            }

            actual = new FileInfo(path).Length;
            if (actual == target)
            {
                return actual;
            }

            pad += target - actual;
            if (pad < 0)
            {
                pad = 0;
            }
        }

        return actual;
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] data)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using Stream stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static byte[] Filled(int length, byte value)
    {
        byte[] bytes = new byte[length];
        Array.Fill(bytes, value);
        return bytes;
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var random = new Random(seed);
        byte[] bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// 把数据区尾部切掉 cut 字节,保留中央目录与 EOCD,并改写 EOCD 里的中央目录偏移。
    /// 结果是「中央目录合法、条目声明的长度与 CRC 对不上」的坏包。
    /// </summary>
    private static void CutEntryDataKeepCentralDirectory(string path, int cut)
    {
        byte[] bytes = File.ReadAllBytes(path);
        int eocd = FindEndOfCentralDirectory(bytes);
        if (eocd < 0)
        {
            throw new InvalidOperationException("测试素材里找不到 EOCD,构造截断包失败");
        }

        int centralOffset = BitConverter.ToInt32(bytes, eocd + 16); // EOCD 里的中央目录起始偏移
        if (centralOffset - cut <= 0)
        {
            throw new InvalidOperationException("切割长度超过数据区,构造截断包失败");
        }

        byte[] output = new byte[bytes.Length - cut];
        Array.Copy(bytes, 0, output, 0, centralOffset - cut);
        Array.Copy(bytes, centralOffset, output, centralOffset - cut, bytes.Length - centralOffset);
        byte[] newOffset = BitConverter.GetBytes(centralOffset - cut);
        Array.Copy(newOffset, 0, output, eocd - cut + 16, 4);
        File.WriteAllBytes(path, output);
    }

    private static int FindEndOfCentralDirectory(byte[] bytes)
    {
        for (int i = bytes.Length - 22; i >= 0 && i >= bytes.Length - 65557; i--)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x05 && bytes[i + 3] == 0x06)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>建目录符号链接;权限不足时返回 false,由调用方记成未验证。</summary>
    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
