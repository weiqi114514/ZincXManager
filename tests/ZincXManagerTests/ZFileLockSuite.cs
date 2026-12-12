using System;  // 时间 / 异常
using System.Diagnostics;  // Stopwatch：锁等待计时
using System.IO;  // 临时目录 / 锁文件
using System.Linq;  // 行数统计
using System.Text;  // UTF-8 无 BOM
using ZincXManagerShared.Config;  // ZxmMetaPolicy：写配置项
using ZincXManagerShared.FileIO;  // ZFile：被测对象

namespace ZincXManagerTests;

/// <summary>
/// 套件 45:ZFile 跨进程锁(纯进程内单测,不起子进程)。
///
/// <para>跨进程并发本身由 <c>tests\ZincXManagerLockProbe</c> 覆盖（真起 4 个子进程）；这里守进程内这半边：</para>
/// <list type="bullet">
/// <item>正常：config.ini 加锁后读写照旧，锁文件留盘。</item>
/// <item>正常：同一进程两个实例交替写 60 次全部成功，不互等超时（进程内排队）。</item>
/// <item>异常：别人用 <c>FileShare.None</c> 持住 .lock 时写返回 false，约 2 秒放弃，释放后恢复。</item>
/// <item>易用性：日志文件与白名单外文件不生成 .lock、不被拖慢，读方法嵌套不自锁。</item>
/// </list>
/// </summary>
public static class ZFileLockSuite
{
    public static void RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "45 ZFile 跨进程锁(config.ini 排队 / 日志不加锁 / 超时放弃)" };
        var dir = Path.Combine(Path.GetTempPath(), "zxm-zlock-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks);
        Directory.CreateDirectory(dir);

        try
        {
            var cfg = Path.Combine(dir, "config.ini");
            File.WriteAllText(cfg, "[zxms]\nname=老名字\n", new UTF8Encoding(false));

            // ---------- 一、加锁后单实例读写照旧 ----------
            using (var f = Open(cfg))
            {
                r.Add("加锁后 WriteFileMap 成功", f.WriteFileMap("name", "新名字"));
                r.Add("加锁后 MapGet 读到新值", f.MapGet("name") == "新名字", f.MapGet("name"));
            }

            r.Add("config.ini 生成了锁文件", File.Exists(cfg + ".lock"));
            r.Add("锁文件留盘且为空文件", File.Exists(cfg + ".lock") && new FileInfo(cfg + ".lock").Length == 0);

            // ---------- 二、同进程两个实例交替写：排队，不是互等超时 ----------
            using (var a = Open(cfg))
            using (var b = Open(cfg))
            {
                var sw = Stopwatch.StartNew();
                var ok = true;
                for (var i = 0; i < 30; i++)
                {
                    if (!a.ZXMWriteFileMap("ka" + i, "1", "甲", null, null, ZxmMetaPolicy.Fill, "zxms")) ok = false;
                    if (!b.ZXMWriteFileMap("kb" + i, "1", "乙", null, null, ZxmMetaPolicy.Fill, "zxms")) ok = false;
                }
                sw.Stop();

                r.Add("两个实例交替写全部成功", ok);
                r.Add("两个实例写没有互等超时", sw.ElapsedMilliseconds < 5000, sw.ElapsedMilliseconds + "ms");
            }

            var after = File.ReadAllText(cfg);
            r.Add("两个实例的写入都落盘", after.Contains("ka0=1", StringComparison.Ordinal) && after.Contains("kb29=1", StringComparison.Ordinal));

            // ---------- 三、读方法互相嵌套不自锁 ----------
            using (var f = Open(cfg))
            {
                var sw = Stopwatch.StartNew();
                var bin = f.ReadFileBin();
                var meta = f.MapGetMeta("name");
                var all = f.MapGetAll();
                sw.Stop();

                r.Add("ReadFileBin 嵌套读不卡", bin.Length > 0, "bytes=" + bin.Length);
                r.Add("MapGetMeta 正常", meta is not null && meta.Line == 2, meta?.Line.ToString() ?? "null");
                r.Add("MapGetAll 正常", all.Count > 0, "count=" + all.Count);
                r.Add("嵌套读总耗时正常", sw.ElapsedMilliseconds < 1500, sw.ElapsedMilliseconds + "ms");
            }

            // ---------- 四、白名单外文件不加锁 ----------
            var other = Path.Combine(dir, "other.ini");
            File.WriteAllText(other, "[x]\nk=1\n", new UTF8Encoding(false));
            using (var f = Open(other))
            {
                var sw = Stopwatch.StartNew();
                var ok = f.WriteFileMap("k", "2");
                sw.Stop();

                r.Add("白名单外文件写入成功", ok);
                r.Add("白名单外文件不生成锁文件", !File.Exists(other + ".lock"));
                r.Add("白名单外文件不被锁拖慢", sw.ElapsedMilliseconds < 500, sw.ElapsedMilliseconds + "ms");
            }

            // ---------- 五、日志文件不参与加锁 ----------
            var log = Path.Combine(dir, "app-20261211.log");
            using (var f = Open(log))
            {
                for (var i = 0; i < 20; i++) f.WriteFileTxt("line " + i, true);
            }

            r.Add("日志写入 20 行", File.ReadAllLines(log).Length == 20);
            r.Add("日志文件不生成锁文件", !File.Exists(log + ".lock"));

            // ---------- 六、别人持锁：写约 2 秒放弃，释放后恢复 ----------
            using (var holder = new FileStream(cfg + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                using var f = Open(cfg);
                var sw = Stopwatch.StartNew();
                var ok = f.WriteFileMap("name", "超时值");
                sw.Stop();

                r.Add("别人持锁时写返回 false", !ok);
                r.Add("超时约 2 秒", sw.ElapsedMilliseconds >= 1800 && sw.ElapsedMilliseconds <= 3500, sw.ElapsedMilliseconds + "ms");
            }

            using (var f = Open(cfg))
            {
                var sw = Stopwatch.StartNew();
                var ok = f.WriteFileMap("name", "释放后");
                sw.Stop();

                r.Add("锁释放后写恢复", ok, sw.ElapsedMilliseconds + "ms");
                r.Add("释放后写不等待", sw.ElapsedMilliseconds < 1500, sw.ElapsedMilliseconds + "ms");
                r.Add("释放后写入生效", f.MapGet("name") == "释放后", f.MapGet("name"));
            }
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        results.Add(r);
    }

    private static ZFile Open(string path)
    {
        var f = new ZFile();
        f.FileOperate(path, "rwNFC");
        return f;
    }
}
