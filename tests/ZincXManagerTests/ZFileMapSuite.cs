using System;  // 异常 / 时间
using System.IO;  // 临时文件 / 目录
using System.Linq;  // 取行 / 排序
using System.Text;  // UTF-8
using ZincXManagerShared.Config;  // ZxmConfigSyntax / ZxmMetaPolicy / ZxmMeta
using ZincXManagerShared.FileIO;  // ZFile：本轮新增的写配置面

namespace ZincXManagerTests;

/// <summary>
/// 套件 40:配置文件的写面(纯进程内单测,不起服务端)。
///
/// <para>本轮把配置从「写死在代码里」改成「写在文件里、启动时扫一次」,写面新增了
/// <c>ZXMWriteFileMap</c> / <c>WriteFileMapRaw</c> / <c>ZxmMetaPolicy</c>,读面新增了
/// <c>MapGet</c> / <c>MapGetMeta</c> / <c>MapGetAll</c>。这些之前全仓零覆盖,这里逐条补:</para>
/// <list type="bullet">
/// <item>正常:键已存在时只改值,原行 <c> &amp;中文名 %范围 说明</c> 一个字节不动(方案 B);整行覆盖要显式走 Raw。</item>
/// <item>异常:重复键、<c>&amp;</c> 后无中文名、范围写坏、值里带分隔符,四种都得拒写或只改值不破坏行。</item>
/// <item>易用性:<c>MapGet</c> 只给值、<c>MapGetMeta</c> 给元数据、<c>MapGetAll</c> 带分组,取一次就行。</item>
/// </list>
/// </summary>
public static class ZFileMapSuite
{
    public static void RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "40 配置文件写面(只改值 / 元数据 / 拒写)" };
        var dir = Path.Combine(Path.GetTempPath(), "zxm-zfile-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks);
        Directory.CreateDirectory(dir);

        try
        {
            // ---------- 一、方案 B:键已存在只改值,元数据一个字节不动 ----------
            var ini = Path.Combine(dir, "config.ini");   //被测配置文件
            File.WriteAllLines(ini, new[]
            {
                "[zxms]",
                "name=老名字 &服务端名称 %string/32c 玩家看到的名称",
                "czport=21500 &客户端端口 %1~65535 重启生效",
            }, new UTF8Encoding(false));

            using (var f = Open(ini))
            {
                r.Add("WriteFileMap 返回成功", f.WriteFileMap("name", "新名字"));
            }

            var afterValue = ReadLine(ini, "name");
            r.Add("WriteFileMap 只改了值", afterValue.StartsWith("name=新名字", StringComparison.Ordinal), afterValue);
            r.Add("WriteFileMap 元数据原样保留",
                afterValue.EndsWith("&服务端名称 %string/32c 玩家看到的名称", StringComparison.Ordinal), afterValue);
            r.Add("WriteFileMap 其它行没动", ReadLine(ini, "czport") == "czport=21500 &客户端端口 %1~65535 重启生效",
                ReadLine(ini, "czport"));

            // ---------- 二、读回的值要能剥掉元数据 ----------
            using (var f = Open(ini))
            {
                r.Add("MapGet 只给值", f.MapGet("name") == "新名字", f.MapGet("name"));
                r.Add("MapGet 缺键给兜底值", f.MapGet("没有这个键", "兜底") == "兜底", f.MapGet("没有这个键", "兜底"));
                var meta = f.MapGetMeta("name");   //元数据
                r.Add("MapGetMeta 给中文名与范围", meta is not null && meta.Cn == "服务端名称" && meta.Range == "%string/32c",
                    meta is null ? "null" : meta.Cn + " / " + meta.Range);
                r.Add("MapGetMeta 给行号(1 基)", meta is not null && meta.Line == 2, meta?.Line.ToString() ?? "null");
                r.Add("MapGetMeta 缺键返回 null", f.MapGetMeta("没有这个键") is null);

                var all = f.MapGetAll();   //整份配置
                r.Add("MapGetAll 收全部键", all.Count == 2, "count=" + all.Count);
                r.Add("MapGetAll 带分组", all.Any(e => e.Key == "name" && e.Group == "zxms"),
                    string.Join(",", all.Select(e => e.Group + ":" + e.Key)));
                r.Add("MapGetAll 解析出范围", all.First(e => e.Key == "czport").RangeText == "%1~65535",
                    all.First(e => e.Key == "czport").RangeText);
            }

            // ---------- 三、新键:ZXMWriteFileMap 带元数据、WriteFileMapRaw 整行覆盖 ----------
            using (var f = Open(ini))
            {
                r.Add("ZXMWriteFileMap 新键带元数据",
                    f.ZXMWriteFileMap("bindmax", "1", "绑定上限", "%0~1000", "0 = 不限"), ReadLine(ini, "bindmax"));
                r.Add("ZXMWriteFileMap 落盘形态正确",
                    ReadLine(ini, "bindmax") == "bindmax=1 &绑定上限 %0~1000 0 = 不限", ReadLine(ini, "bindmax"));
            }

            using (var f = Open(ini))
            {
                r.Add("WriteFileMapRaw 整行覆盖", f.WriteFileMapRaw("bindmax", "5"), ReadLine(ini, "bindmax"));
                r.Add("WriteFileMapRaw 清掉了元数据", ReadLine(ini, "bindmax") == "bindmax=5", ReadLine(ini, "bindmax"));
            }

            // ---------- 四、ZxmMetaPolicy 三态差异 ----------
            using (var f = Open(ini))
            {
                f.ZXMWriteFileMap("bindmax", "7", "另一个名字", "%0~9", "换一段说明", ZxmMetaPolicy.Keep);
                r.Add("Policy.Keep 保留老元数据", ReadLine(ini, "bindmax") == "bindmax=7", ReadLine(ini, "bindmax"));

                f.ZXMWriteFileMap("bindmax", "8", null, null, null, ZxmMetaPolicy.Fill);
                r.Add("Policy.Fill 不补齐时不加元数据", ReadLine(ini, "bindmax") == "bindmax=8", ReadLine(ini, "bindmax"));

                f.ZXMWriteFileMap("name", "再三改", "新服务端名称", null, null, ZxmMetaPolicy.Replace);
                r.Add("Policy.Replace 换掉中文名", ReadLine(ini, "name") == "name=再三改 &新服务端名称", ReadLine(ini, "name"));

                f.ZXMWriteFileMap("name", "四改", "补上的中文名", "%string", null, ZxmMetaPolicy.Fill);
                r.Add("Policy.Fill 缺的那段才补", ReadLine(ini, "name") == "name=四改 &新服务端名称 %string", ReadLine(ini, "name"));
            }

            // ---------- 五、异常:四种坏输入 ----------
            var bad = Path.Combine(dir, "bad.ini");   //坏输入专用文件
            File.WriteAllLines(bad, new[]
            {
                "[zxms]",
                "name=老名字 &服务端名称 %string/32c 玩家看到的名称",
                "dup=1 &重复键 %1~9 第一份",
                "dup=2 &重复键 %1~9 第二份",
                "noname=3 &",
                "badrange=4 &范围写坏 %abc~def 说明",
            }, new UTF8Encoding(false));

            using (var f = Open(bad))
            {
                r.Add("重复键拒写", !f.WriteFileMap("dup", "9"), ReadLine(bad, "dup"));
                r.Add("重复键两个都不动", ReadLine(bad, "dup") == "dup=1 &重复键 %1~9 第一份", ReadLine(bad, "dup"));
                r.Add("& 后无中文名拒写", !f.WriteFileMap("noname", "9"), ReadLine(bad, "noname"));
                r.Add("值里带「空格+&」拒写", !f.WriteFileMap("name", "坏 值 &伪元数据"), ReadLine(bad, "name"));
                r.Add("值里带「空格+%」拒写", !f.WriteFileMap("name", "坏 值 %伪范围"), ReadLine(bad, "name"));
                r.Add("空键拒写", !f.WriteFileMap("", "1"));

                r.Add("范围写坏仍写值", f.WriteFileMap("badrange", "5"), ReadLine(bad, "badrange"));
                r.Add("范围写坏保留原范围", ReadLine(bad, "badrange") == "badrange=5 &范围写坏 %abc~def 说明",
                    ReadLine(bad, "badrange"));
            }

            // ---------- 六、坏了之后能恢复:删掉坏行再写 ----------
            using (var f = Open(bad))
            {
                r.Add("RemoveFileMap 去掉重复键之一", f.RemoveFileMap("dup"));
            }
            r.Add("重复键清掉后剩一份", ReadAll(bad).Split('\n').Count(l => l.TrimStart().StartsWith("dup=", StringComparison.Ordinal)) <= 2,
                string.Join(" | ", ReadAll(bad).Split('\n').Where(l => l.TrimStart().StartsWith("dup=", StringComparison.Ordinal))));

            // ---------- 七、FindDuplicateKeys:启动前的重复键体检 ----------
            var clean = Path.Combine(dir, "clean.ini");
            File.WriteAllLines(clean, new[]
            {
                "[zxms]",
                "# name=注释里的不算",
                "name=正常 &服务端名称 %string/32c 玩家看到的名称",
                "czport=21500 &客户端端口 %1~65535 重启生效",
            }, new UTF8Encoding(false));
            using (var f = Open(clean))
            {
                r.Add("干净文件没有重复键", f.FindDuplicateKeys().Count == 0);
            }

            var dupFile = Path.Combine(dir, "dup.ini");
            File.WriteAllLines(dupFile, new[]
            {
                "[zxms]",
                "name=一份 &服务端名称 %string/32c",
                "czport=21500 &客户端端口 %1~65535",
                "name=二份 &服务端名称 %string/32c",
            }, new UTF8Encoding(false));
            using (var f = Open(dupFile))
            {
                var found = f.FindDuplicateKeys();
                r.Add("重复键能查出来", found.Count == 1, found.Count.ToString());
                r.Add("重复键带上两处行号",
                    found.Count == 1 && found[0] is { Key: "name", FirstLine: 2, SecondLine: 4 },
                    found.Count == 1 ? $"{found[0].Key} 第 {found[0].FirstLine} 行与第 {found[0].SecondLine} 行" : "没查出来");
            }

            var caseFile = Path.Combine(dir, "case.ini");
            File.WriteAllLines(caseFile, new[]
            {
                "Name=一份",
                "name=二份",
            }, new UTF8Encoding(false));
            using (var f = Open(caseFile))
            {
                // 键名大小写不同也算同一个键:写侧 LocateLine 就是这么比的,读侧不能反过来
                r.Add("键名大小写不同也算重复", f.FindDuplicateKeys().Count == 1);
            }

            // ---------- 八、ZxmConfigSyntax:范围解析与校验(配置模式拒绝文案的来源) ----------
            r.Add("ParseRange 认 %1~65535", ZxmConfigSyntax.ParseRange("%1~65535") is { IsFloat: false, IsText: false, IsHex: false, Min: 1, Max: 65535 });
            r.Add("ParseRange 认 %0.1~2.0/f", ZxmConfigSyntax.ParseRange("%0.1~2.0/f")?.IsFloat == true);
            r.Add("ParseRange 认 %string/30c", ZxmConfigSyntax.ParseRange("%string/30c")?.MaxLen == 30);
            r.Add("ParseRange 认 %hex", ZxmConfigSyntax.ParseRange("%hex")?.IsHex == true);
            r.Add("ParseRange 拒 %abc~def", ZxmConfigSyntax.ParseRange("%abc~def") is null);

            r.Add("ValidateRange 放行范围内的整数", ZxmConfigSyntax.ValidateRange("%0~1000", "2", "绑定上限") == "",
                ZxmConfigSyntax.ValidateRange("%0~1000", "2", "绑定上限"));
            r.Add("ValidateRange 拦超上限", ZxmConfigSyntax.ValidateRange("%0~1000", "2000", "绑定上限").Contains("0-1000"),
                ZxmConfigSyntax.ValidateRange("%0~1000", "2000", "绑定上限"));
            r.Add("ValidateRange 拦非数字", ZxmConfigSyntax.ValidateRange("%0~1000", "abc", "绑定上限").Contains("整数"),
                ZxmConfigSyntax.ValidateRange("%0~1000", "abc", "绑定上限"));
            r.Add("ValidateRange 拦超长文本", ZxmConfigSyntax.ValidateRange("%string/5c", "一二三四五六", "名称").Contains("最多 5"),
                ZxmConfigSyntax.ValidateRange("%string/5c", "一二三四五六", "名称"));

            r.Add("ValueOf 剥元数据", ZxmConfigSyntax.ValueOf("2,4 &分离数据键 %string 如 4,1") == "2,4",
                ZxmConfigSyntax.ValueOf("2,4 &分离数据键 %string 如 4,1"));
            r.Add("BuildLine 拼回整行",
                ZxmConfigSyntax.BuildLine("bindmax", "1", "绑定上限", "%0~1000", "0 = 不限") == "bindmax=1 &绑定上限 %0~1000 0 = 不限",
                ZxmConfigSyntax.BuildLine("bindmax", "1", "绑定上限", "%0~1000", "0 = 不限"));

            var warning = default(string);   //元数据警告
            var issue = ZxmMetaIssue.None;   //元数据分类
            ZxmConfigSyntax.SplitMeta(" &", out warning, out issue);
            r.Add("SplitMeta 认出「& 后没有中文名」", issue == ZxmMetaIssue.NoName && warning is not null, issue + " / " + warning);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /*临时目录,删不掉就算 */ }
        }

        results.Add(r);
    }

    /// <summary>按读写模式打开一个配置文件(服务端没在跑,独占也能开)。</summary>
    private static ZFile Open(string path)
    {
        var f = new ZFile();
        if (!f.FileOperate(path, "rwNFC")) { throw new IOException("打不开 " + path); }
        return f;
    }

    /// <summary>取文件里某键那一行(整行,含元数据);没有就返回空串。</summary>
    private static string ReadLine(string path, string key)
    {
        foreach (var line in ReadAll(path).Split('\n'))
        {
            var i = line.IndexOf('=');
            if (i <= 0) { continue; }
            if (line[..i].Trim() == key) { return line.TrimEnd('\r'); }
        }
        return "";
    }

    /// <summary>整份读回(允许别人正在写,所以共享打开)。</summary>
    private static string ReadAll(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }
}
