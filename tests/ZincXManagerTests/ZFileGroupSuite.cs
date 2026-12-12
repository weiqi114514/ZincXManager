using System;  // 异常 / 时间
using System.IO;  // 临时文件 / 目录
using System.Linq;  // 取行 / 谓词
using System.Text;  // UTF-8
using System.Threading;  // Barrier：并发用例同一时刻起跑
using System.Threading.Tasks;  // Task.Run：并发用例
using ZincXManagerShared.Config;  // ZxmMetaPolicy
using ZincXManagerShared.FileIO;  // ZFile

namespace ZincXManagerTests;

/// <summary>
/// 套件 44:配置项按分组写入(纯进程内单测,不起服务端)。
///
/// <para>覆盖 <c>ZXMWriteFileMap(..., group)</c> 的新键落位:纯平文件只追加、已有段插到段尾、
/// 段缺失则在文件末尾新建段;键已存在时仍走原地替换,写错组的旧行不搬回(有意为之)。异常面覆盖
/// 非法组名、重复键、空键、值带分隔符、只读、被别的进程占用、路径是目录;边界覆盖大小写、
/// 残缺段头、CRLF、超长值。</para>
///
/// <para>C2 只记环境注记:ZFile 当前没有文件锁,两个实例同时写同一缺失键可能各插一行,属已知风险,
/// 不该让回归随机变红;文件锁落地后再改成严格断言。</para>
/// </summary>
public static class ZFileGroupSuite
{
    public static void RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "44 配置项分组写入(新键落位 / 旧键不搬 / 拒写不变)" };
        var dir = Path.Combine(Path.GetTempPath(), "zxm-zfile-group-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks);
        Directory.CreateDirectory(dir);

        string Make(string id, string content)
        {
            var path = Path.Combine(dir, id + ".ini");
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }

        void Case(string id, string title, string content, string? group, string key, string value, string[] expect,
            string? expectGroup = null, string? cn = null, string? range = null, string? note = null)
        {
            var path = Make(id, content);
            using var z = Open(path);
            var ok = z.ZXMWriteFileMap(key, value, cn, range, note, ZxmMetaPolicy.Fill, group);
            var after = Lines(z);
            var groupOf = GroupOf(z, key);
            var dups = z.FindDuplicateKeys().Count;
            var linesOk = after.SequenceEqual(expect);
            var groupOk = expectGroup is null || string.Equals(groupOf, expectGroup, StringComparison.OrdinalIgnoreCase);
            r.Add(id + " " + title, ok && linesOk && groupOk && dups == 0,
                "write=" + ok + " group=" + groupOf + " dup=" + dups +
                (linesOk ? "" : " after=" + Dump(after) + " expect=" + Dump(expect)));
        }

        void Reject(string id, string title, string content, string? group, string key, string value)
        {
            var path = Make(id, content);
            using var z = Open(path);
            var before = z.ReadFileBytes()!;
            var ok = z.ZXMWriteFileMap(key, value, null, null, null, ZxmMetaPolicy.Fill, group);
            var after = z.ReadFileBytes()!;
            var same = before.SequenceEqual(after);
            r.Add(id + " " + title, !ok && same, "write=" + ok + " bytesUnchanged=" + same);
        }

        try
        {
            // ---------- 一、新键落位:平文件 / 已有段 / 段缺失 ----------
            Case("N1", "平文件加组名只追加、不建段", "flat=1\n", "account", "new.key", "v",
                new[] { "flat=1", "new.key=v" }, expectGroup: "");

            Case("N2", "已有 [account] 缺键插到该段尾([zxmm] 之前)",
                "[zxms]\nname=x\n[account]\noshash=\nchatsecret=ABC &聊天密钥 %string\n[zxmm]\nzxmmapi=127.0.0.1:21200\n",
                "account", "account.maxper", "2",
                new[]
                {
                    "[zxms]", "name=x", "[account]", "oshash=", "chatsecret=ABC &聊天密钥 %string",
                    "account.maxper=2 &每机账号上限 %0~65535 0 = 不限；改完重启", "[zxmm]", "zxmmapi=127.0.0.1:21200",
                },
                expectGroup: "account", cn: "每机账号上限", range: "%0~65535", note: "0 = 不限；改完重启");

            {
                const string official = "[zxmos]\nkey1=1\nkey2=2\nkey3=3\n\n[msg]\ngetcount=1\nbackgetcount=2\n\n";
                var path = Make("N3", official);
                using var z = Open(path);
                var before = Lines(z);
                var ok = z.ZXMWriteFileMap("account.maxper", "2", "每机账号上限", "%0~65535", "0 = 不限；改完重启",
                    ZxmMetaPolicy.Fill, "account");
                var after = Lines(z);
                var prefixOk = after.Length == before.Length + 2 && after.Take(before.Length).SequenceEqual(before);
                var tailOk = after[^2] == "[account]" &&
                             after[^1] == "account.maxper=2 &每机账号上限 %0~65535 0 = 不限；改完重启";
                var group = GroupOf(z, "account.maxper");
                r.Add("N3 官方旧 9 行字节不变,末尾新建 [account]", ok && prefixOk && tailOk && group == "account",
                    "write=" + ok + " prefixUnchanged=" + prefixOk + " group=" + group + " after=" + Dump(after));
            }

            Case("N4", "官方新格式只有 [zxmos]/[msg] 时末尾新建 [account]",
                "[zxmos]\nname=锌能源官方服务端 &服务端名称 %string/32c 连接时显示\n" +
                "port=25000 &监听端口 %1~65535 重启后生效\nconfigver=2 &配置结构版本 %string/8c 只读\n\n" +
                "[msg]\nmsgdays=50 &存档保留天数 %1~3650 消息存档保留天数\n" +
                "backgetcount=50 &返回查询条数 %1~1000 玩家返回记录最多条数\n\n",
                "account", "account.maxper", "2",
                new[]
                {
                    "[zxmos]", "name=锌能源官方服务端 &服务端名称 %string/32c 连接时显示",
                    "port=25000 &监听端口 %1~65535 重启后生效", "configver=2 &配置结构版本 %string/8c 只读", "",
                    "[msg]", "msgdays=50 &存档保留天数 %1~3650 消息存档保留天数",
                    "backgetcount=50 &返回查询条数 %1~1000 玩家返回记录最多条数", "", "[account]",
                    "account.maxper=2 &每机账号上限 %0~65535 0 = 不限；改完重启",
                },
                expectGroup: "account", cn: "每机账号上限", range: "%0~65535", note: "0 = 不限；改完重启");

            {
                var path = Make("N5", "[account]\nx=1\n");
                using var z = Open(path);
                var ok1 = z.ZXMWriteFileMap("a.b", "1", "甲", "%1~9", "说明", ZxmMetaPolicy.Fill, "account");
                var lines1 = Lines(z);
                var ok2 = z.ZXMWriteFileMap("a.b", "2", "甲", "%1~9", "说明", ZxmMetaPolicy.Fill, "account");
                var ok3 = z.ZXMWriteFileMap("a.b", "3", "甲", "%1~9", "说明", ZxmMetaPolicy.Fill, "account");
                var lines3 = Lines(z);
                var group = GroupOf(z, "a.b");
                r.Add("N5 同一键连写 3 次:首次追加、后两次原地替换,行数稳定",
                    ok1 && ok2 && ok3 && lines1.Length == 3 && lines3.Length == 3 &&
                    lines3[2] == "a.b=3 &甲 %1~9 说明" && group == "account" && z.FindDuplicateKeys().Count == 0,
                    "write=" + ok1 + "/" + ok2 + "/" + ok3 + " group=" + group + " after=" + Dump(lines3));
            }

            Case("N6", "键已在错的 [msg] 段:只原地替换、不搬段",
                "[msg]\naccount.maxper=1 &旧名 %1-9 keep\nother=2\n", "account", "account.maxper", "9",
                new[] { "[msg]", "account.maxper=9 &旧名 %1-9 keep", "other=2" }, expectGroup: "msg");

            Case("N7", "键名大小写不同:原地替换并保留原拼写", "[a]\nNEW.KEY=1\n", "a", "new.key", "2",
                new[] { "[a]", "NEW.KEY=2" }, expectGroup: "a");

            Case("N8", "组名带首尾空格等同 account", "[account]\nx=1\n", " account ", "new.key", "v",
                new[] { "[account]", "x=1", "new.key=v" }, expectGroup: "account");

            Case("N9", "残缺段头在前:插进真段、不另建段", "[abc\nx=1\n[account]\ny=1\n", "account", "new.key", "v",
                new[] { "[abc", "x=1", "[account]", "y=1", "new.key=v" }, expectGroup: "account");

            Case("N10", "段内只有注释:插在段头之后、注释之前", "[a]\n;comment\n#other\n\n", "a", "new.key", "v",
                new[] { "[a]", "new.key=v", ";comment", "#other", "" }, expectGroup: "a");

            Case("N11", "段尾有空行:插在最后一个键之后、空行之前", "[a]\nk=1\n\n\n[b]\nz=1\n", "a", "new.key", "v",
                new[] { "[a]", "k=1", "new.key=v", "", "", "[b]", "z=1" }, expectGroup: "a");

            Case("N12", "文件末尾无换行:补换行后插入", "[a]\nk=1", "a", "new.key", "v",
                new[] { "[a]", "k=1", "new.key=v" }, expectGroup: "a");

            Case("N13", "空文件加组名:按平文件只追加、不建段", "", "account", "new.key", "v",
                new[] { "new.key=v" }, expectGroup: "");

            {
                var path = Path.Combine(dir, "N14.ini");
                File.WriteAllText(path, "[a]\r\nk=1\r\n", new UTF8Encoding(false));
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, "account");
                var text = z.ReadFileBin();
                var noBareLf = !text.Replace("\r\n", "").Contains('\n');
                var noBareCr = !text.Replace("\r\n", "").Contains('\r');
                const string expectText = "[a]\r\nk=1\r\n\r\n[account]\r\nnew.key=v\r\n";
                var group = GroupOf(z, "new.key");
                r.Add("N14 CRLF 文件新建段也用 CRLF,无裸 LF/CR",
                    ok && noBareLf && noBareCr && text == expectText && group == "account",
                    "write=" + ok + " noBareLf=" + noBareLf + " noBareCr=" + noBareCr + " group=" + group +
                    " hex=" + Convert.ToHexString(Encoding.UTF8.GetBytes(text)));
            }

            {
                // 旧 6 参入口没有分组参数,行为必须保持"缺键追加到文件末尾",作为对照。
                var path = Make("O1", "[a]\nk=1\n[b]\nz=1\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill);
                var after = Lines(z);
                var group = GroupOf(z, "new.key");
                r.Add("O1 旧 6 参入口:缺键仍追加末尾、不进段",
                    ok && after.SequenceEqual(new[] { "[a]", "k=1", "[b]", "z=1", "new.key=v" }) && group == "b",
                    "write=" + ok + " group=" + group + " after=" + Dump(after));
            }

            // ---------- 二、非法组名:按未提供处理,追加到文件末尾 ----------
            foreach (var (id, badGroup) in new[] { ("A1", "a]b"), ("A2", "a\nb"), ("A3", "[]"), ("A4", "[account") })
            {
                var path = Make(id, "[a]\nx=1\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, badGroup);
                var after = Lines(z);
                var group = GroupOf(z, "new.key");
                r.Add(id + " 非法组名 " + badGroup.Replace("\n", "\\n") + ":当作无分组、追加末尾",
                    ok && after.SequenceEqual(new[] { "[a]", "x=1", "new.key=v" }) && group == "a",
                    "write=" + ok + " group=" + group + " after=" + Dump(after));
            }

            // ---------- 三、拒写:返回 false 且文件一个字节不动 ----------
            Reject("A5", "同段重复键:拒写、字节不变", "[a]\nx=1\nx=2\n", "a", "x", "3");
            Reject("A6", "跨段重复键:拒写、字节不变", "[a]\nx=1\n[b]\nx=2\n", "b", "x", "3");
            Reject("A7", "空键:拒写、字节不变", "[a]\nx=1\n", "a", "", "v");
            Reject("A8", "值里带「空格 + &」:拒写、字节不变", "[a]\nx=1\n", "a", "new.key", "bad &x");

            {
                var path = Make("A9", "[a]\nx=1\n");
                var before = File.ReadAllBytes(path);
                File.SetAttributes(path, FileAttributes.ReadOnly);
                var opened = false;
                var ok = false;
                var threw = false;
                try
                {
                    using var z = new ZFile();
                    opened = z.FileOperate(path, "rwNFC");
                    ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, "a");
                }
                catch
                {
                    threw = true;
                }
                finally
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
                var same = File.ReadAllBytes(path).SequenceEqual(before);
                r.Add("A9 只读文件:打不开、不抛异常、字节不变", !opened && !ok && !threw && same,
                    "open=" + opened + " write=" + ok + " threw=" + threw + " bytesUnchanged=" + same);
            }

            {
                var path = Make("A10", "[a]\nx=1\n");
                var before = File.ReadAllBytes(path);
                using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var opened = false;
                var ok = false;
                var threw = false;
                try
                {
                    using var z = new ZFile();
                    opened = z.FileOperate(path, "rwNFC");
                    ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, "a");
                }
                catch
                {
                    threw = true;
                }
                var same = File.ReadAllBytes(path).SequenceEqual(before);
                r.Add("A10 文件被别的进程只读占用:打不开、不抛异常、字节不变", !opened && !ok && !threw && same,
                    "open=" + opened + " write=" + ok + " threw=" + threw + " bytesUnchanged=" + same);
            }

            {
                var path = Path.Combine(dir, "A11-dir");
                Directory.CreateDirectory(path);
                var opened = false;
                var threw = false;
                try
                {
                    using var z = new ZFile();
                    opened = z.FileOperate(path, "rwNFC");
                }
                catch
                {
                    threw = true;
                }
                r.Add("A11 路径是目录:打不开、不抛异常", !opened && !threw, "open=" + opened + " threw=" + threw);
            }

            {
                var path = Path.Combine(dir, "A12-missing.ini");
                if (File.Exists(path)) { File.Delete(path); }
                using var z = new ZFile();
                var opened = z.FileOperate(path, "rwNFC");
                var ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, "account");
                var after = Lines(z);
                var group = GroupOf(z, "new.key");
                r.Add("A12 文件不存在:自动建文件,当平文件只写键、不建段",
                    opened && ok && File.Exists(path) && after.SequenceEqual(new[] { "new.key=v" }) && group == "",
                    "open=" + opened + " created=" + File.Exists(path) + " group=" + group + " after=" + Dump(after));
            }

            Case("A13", "中文与特殊字符值(不含「空格+&」)正常写入", "[a]\nx=1\n", "a", "new.key", "中文!@#$^&*()_+=-值",
                new[] { "[a]", "x=1", "new.key=中文!@#$^&*()_+=-值" }, expectGroup: "a");

            Case("A14", "负数值原样写入(范围由上层校验)", "[a]\nx=1\n", "a", "new.key", "-1",
                new[] { "[a]", "x=1", "new.key=-1" }, expectGroup: "a");

            {
                var longValue = new string('v', 10000);
                var path = Make("A15", "[a]\nx=1\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("new.key", longValue, null, null, null, ZxmMetaPolicy.Fill, "a");
                var after = Lines(z);
                r.Add("A15 10000 字符长值:正常写入,行数 3、末行 10008 字符",
                    ok && after.Length == 3 && after[2] == "new.key=" + longValue && after[2].Length == 10008,
                    "write=" + ok + " lineCount=" + after.Length + " lastLen=" + (after.Length > 0 ? after[^1].Length : 0));
            }

            // ---------- 四、重复与并发 ----------
            {
                var path = Make("C1", "[a]\nk=1\n");
                using var z1 = Open(path);
                using var z2 = Open(path);
                var w1 = z1.ZXMWriteFileMap("x", "1", null, null, null, ZxmMetaPolicy.Fill, "a");
                var w2 = z2.ZXMWriteFileMap("x", "2", null, null, null, ZxmMetaPolicy.Fill, "a");
                var after = Lines(z2);
                r.Add("C1 两实例先后写同一缺失键:第二个原地替换、无重复行",
                    w1 && w2 && after.SequenceEqual(new[] { "[a]", "k=1", "x=2" }) && z2.FindDuplicateKeys().Count == 0,
                    "write=" + w1 + "/" + w2 + " after=" + Dump(after));
            }

            {
                // 无文件锁,并发结果不确定;只记录,不计失败。
                const int rounds = 20;
                var raceDup = 0;
                var writeFail = 0;
                for (var i = 0; i < rounds; i++)
                {
                    var path = Make("C2-" + i, "[a]\nk=1\n");
                    using var z1 = Open(path);
                    using var z2 = Open(path);
                    using var barrier = new Barrier(2);
                    var t1 = Task.Run(() =>
                    {
                        barrier.SignalAndWait();
                        return z1.ZXMWriteFileMap("race", "1", null, null, null, ZxmMetaPolicy.Fill, "a");
                    });
                    var t2 = Task.Run(() =>
                    {
                        barrier.SignalAndWait();
                        return z2.ZXMWriteFileMap("race", "2", null, null, null, ZxmMetaPolicy.Fill, "a");
                    });
                    Task.WaitAll(t1, t2);
                    var dups = z2.FindDuplicateKeys().Count;
                    var count = z2.MapGetAll().Count(e => e.Key.Equals("race", StringComparison.OrdinalIgnoreCase));
                    if (dups > 0 || count > 1) { raceDup++; }
                    else if (!t1.Result || !t2.Result) { writeFail++; }
                }
                r.Note("C2 两实例并发写同一缺失键 " + rounds + " 轮：重复/多行 " + raceDup + " 轮,写入失败 " +
                       writeFail + " 轮(ZFile 无文件锁,重复属已知风险,不计失败;锁落地后改严格断言)");
            }
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /*临时目录,删不掉就算*/ }
        }

        results.Add(r);
    }

    /// <summary>按读写模式打开一份配置文件(服务端没在跑,独占也能开)。</summary>
    private static ZFile Open(string path)
    {
        var f = new ZFile();
        if (!f.FileOperate(path, "rwNFC")) { throw new IOException("打不开 " + path); }
        return f;
    }

    /// <summary>整份读回成物理行。</summary>
    private static string[] Lines(ZFile z) => z.ReadFileTxt().ToArray();

    /// <summary>取键归属的段名;平文件返回空串。</summary>
    private static string GroupOf(ZFile z, string key)
        => z.MapGetAll().LastOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Group ?? "";

    /// <summary>把行数组拼成一行,便于失败时对照。</summary>
    private static string Dump(IEnumerable<string> lines) => "[" + string.Join(" | ", lines) + "]";
}
