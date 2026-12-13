using System;  // 异常 / 时间
using System.IO;  // 临时目录 / 文件
using System.Linq;  // 行序列比较
using System.Text;  // UTF-8 编解码
using ZincXManagerShared.Config;  // ZxmMetaPolicy
using ZincXManagerShared.FileIO;  // ZFile

namespace ZincXManagerTests;

/// <summary>
/// 套件 48:ZFile 写入语义探针(纯进程内单测,不起服务端)。
///
/// <para>只补套件 40(ZFileMapSuite)/44(ZFileGroupSuite)没覆盖的边界,不重复已有用例:</para>
/// <list type="bullet">
/// <item>落段:首段 / 末段 / 段名大小写 / 同名段头取第一个 / 缩进段头仍是边界 / 组名带方括号归一化。</item>
/// <item>替换:同键同值 / 行首缩进 / 行尾分号注释 / 其余行逐字节不变(CRLF + 中文)。</item>
/// <item>边界:段头后空行 / 空段 / 只有段头 / 末尾无换行时新建段。</item>
/// <item>编码:BOM 去掉 / 只有注释行 / 4 字节 UTF-8。</item>
/// <item>拒绝与缺陷面:空值 / 值以 &amp; 或 % 开头 / 非法键名与空白+&amp;/% 拒写 / 行尾注释按写入策略保留。</item>
/// </list>
/// </summary>
public static class ZFileProbeSuite
{
    public static void RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "48 ZFile 写入语义探针(段位边界 / 替换保真 / 编码 / 拒写)" };
        var dir = Path.Combine(Path.GetTempPath(), "zxm-zprobe-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks);
        Directory.CreateDirectory(dir);

        string Make(string id, string content)
        {
            var path = Path.Combine(dir, id + ".ini");
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return path;
        }

        string MakeBom(string id, string content)
        {
            var path = Path.Combine(dir, id + ".ini");
            File.WriteAllText(path, content, new UTF8Encoding(true));
            return path;
        }

        // 新键落位:断言写成功、整份行一致、键所属段正确、没有重复键。
        void WriteCase(string id, string title, string content, string? group, string key, string value,
            string[] expect, string expectGroup = "", string? cn = null, string? range = null, string? note = null)
        {
            var path = Make(id, content);
            using var z = Open(path);
            var ok = z.ZXMWriteFileMap(key, value, cn, range, note, ZxmMetaPolicy.Fill, group);
            var after = Lines(z);
            var groupOf = GroupOf(z, key);
            var linesOk = after.SequenceEqual(expect);
            var groupOk = string.Equals(groupOf, expectGroup, StringComparison.OrdinalIgnoreCase);
            r.Add(id + " " + title, ok && linesOk && groupOk && z.FindDuplicateKeys().Count == 0,
                "write=" + ok + " group=" + groupOf + " after=" + Dump(after));
        }

        try
        {
            // ---------- 一、新键落段:40/44 没覆盖的位置与匹配规则 ----------
            WriteCase("P01", "目标段是第一段:落在段内最后一个键之后、下一段头之前",
                "[account]\nold=1\n[msg]\nm=1\n", "account", "new.key", "v",
                new[] { "[account]", "old=1", "new.key=v", "[msg]", "m=1" }, expectGroup: "account");

            WriteCase("P02", "目标段是最后一段:落在段尾(EOF)",
                "[msg]\nm=1\n[account]\nold=1\n", "account", "new.key", "v",
                new[] { "[msg]", "m=1", "[account]", "old=1", "new.key=v" }, expectGroup: "account");

            WriteCase("P03", "段名大小写不敏感:写 account 命中 [Account],段头原样保留",
                "[Account]\nold=1\n[msg]\nm=1\n", "account", "new.key", "v",
                new[] { "[Account]", "old=1", "new.key=v", "[msg]", "m=1" }, expectGroup: "Account");

            WriteCase("P04", "同名段头出现两次:只往第一个段里插",
                "[account]\na=1\n[msg]\nm=1\n[account]\nb=2\n", "account", "new.key", "v",
                new[] { "[account]", "a=1", "new.key=v", "[msg]", "m=1", "[account]", "b=2" }, expectGroup: "account");

            WriteCase("P05", "缩进的段头仍是段边界:新键不越到下一段",
                "[a]\nk=1\n  [b]\nz=1\n", "a", "new.key", "v",
                new[] { "[a]", "k=1", "new.key=v", "  [b]", "z=1" }, expectGroup: "a");

            {
                var path = Make("P06", "[a]\nk=1\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, "[account]");
                var after = Lines(z);
                var text = z.ReadFileBin();
                var group = GroupOf(z, "new.key");
                r.Add("P06 组名参数带方括号:归一化成 account,不写 [[account]]",
                    ok && after.SequenceEqual(new[] { "[a]", "k=1", "", "[account]", "new.key=v" }) &&
                    group == "account" && !text.Contains("[[account]]", StringComparison.Ordinal),
                    "write=" + ok + " group=" + group + " after=" + Dump(after));
            }

            // ---------- 二、已有键替换:40 只测了元数据与单行,这里补保真与归一化 ----------
            {
                var path = Make("P07", "[a]\nk=1\nx=2\n");
                using var z = Open(path);
                var ok = z.WriteFileMap("k", "1");
                var after = Lines(z);
                r.Add("P07 同键同值重写:行数不变、不产生重复行",
                    ok && after.SequenceEqual(new[] { "[a]", "k=1", "x=2" }) && z.FindDuplicateKeys().Count == 0,
                    "write=" + ok + " after=" + Dump(after));
            }

            {
                var path = Make("P08", "  name=1\nother=2\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("name", "2", null, null, null, ZxmMetaPolicy.Fill, null);
                var after = Lines(z);
                r.Add("P08 行首缩进的键:替换后缩进被去掉(现状)",
                    ok && after.SequenceEqual(new[] { "name=2", "other=2" }),
                    "write=" + ok + " after=" + Dump(after));
            }

            {
                var path = Make("P09", "name=1 ;注释\nother=2\n");
                using var z = Open(path);
                var before = z.MapGet("name");
                var ok = z.WriteFileMap("name", "2");
                var after = Lines(z);
                var back = z.MapGet("name");
                var dups = z.FindDuplicateKeys().Count;
                r.Add("P09 行尾分号注释:回读仍算进值,替换后注释原样保留",
                    before == "1 ;注释" && ok && after.SequenceEqual(new[] { "name=2 ;注释", "other=2" }) &&
                    back == "2 ;注释" && dups == 0,
                    "before=" + before + " write=" + ok + " after=" + Dump(after) + " back=" + back + " dup=" + dups);
            }

            {
                const string before = "[a]\r\n甲=一\r\nname=旧\r\n乙=二\r\n";
                const string expect = "[a]\r\n甲=一\r\nname=新\r\n乙=二\r\n";
                var path = Make("P10", before);
                bool ok;
                byte[] after;
                using (var z = Open(path))
                {
                    ok = z.WriteFileMap("name", "新");
                    after = z.ReadFileBytes()!;
                }

                var text = Encoding.UTF8.GetString(after);
                var same = after.SequenceEqual(Encoding.UTF8.GetBytes(expect));
                var noBareLf = !text.Replace("\r\n", "").Contains('\n');
                var noBareCr = !text.Replace("\r\n", "").Contains('\r');
                r.Add("P10 替换只改目标行:其余行与 CRLF 逐字节不变",
                    ok && same && noBareLf && noBareCr,
                    "write=" + ok + " sameBytes=" + same + " noBareLf=" + noBareLf + " noBareCr=" + noBareCr +
                    " hex=" + Convert.ToHexString(after));
            }

            // ---------- 三、分组边界:空行 / 空段 / 只有段头 / 末尾无换行 ----------
            WriteCase("P11", "段头后紧跟空行:空行不算落点,新键仍在该段最后一个键之后",
                "[a]\n\nk=1\n", "a", "new.key", "v",
                new[] { "[a]", "", "k=1", "new.key=v" }, expectGroup: "a");

            WriteCase("P12", "空段(段头后直接下一段头):新键插在两段头之间",
                "[a]\n[b]\nx=1\n", "a", "new.key", "v",
                new[] { "[a]", "new.key=v", "[b]", "x=1" }, expectGroup: "a");

            WriteCase("P13", "只有段头没有键:新键紧跟段头",
                "[account]\n", "account", "new.key", "v",
                new[] { "[account]", "new.key=v" }, expectGroup: "account");

            {
                var path = Make("P14", "[a]\nk=1");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("new.key", "v", null, null, null, ZxmMetaPolicy.Fill, "account");
                var text = z.ReadFileBin();
                r.Add("P14 末尾无换行时新建段:先补空行再建段,末尾有换行",
                    ok && text == "[a]\nk=1\n\n[account]\nnew.key=v\n",
                    "write=" + ok + " text=" + text.Replace("\n", "\\n"));
            }

            // ---------- 四、编码与格式 ----------
            {
                var path = MakeBom("P15", "[a]\nk=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                var hadBom = beforeBytes.Length >= 3 &&
                             beforeBytes[0] == 0xEF && beforeBytes[1] == 0xBB && beforeBytes[2] == 0xBF;
                bool ok;
                byte[] after;
                using (var z = Open(path))
                {
                    ok = z.WriteFileMap("k", "2");
                    after = z.ReadFileBytes()!;
                }

                var stillBom = after.Length >= 3 &&
                               after[0] == 0xEF && after[1] == 0xBB && after[2] == 0xBF;
                var text = Encoding.UTF8.GetString(after);
                r.Add("P15 带 BOM 的文件写入后 BOM 被去掉(统一无 BOM)",
                    hadBom && ok && !stillBom && text == "[a]\nk=2\n",
                    "hadBom=" + hadBom + " write=" + ok + " stillBom=" + stillBom +
                    " text=" + text.Replace("\n", "\\n"));
            }

            WriteCase("P16", "只有注释行没有段:维持追加,不建段",
                "# header\n; note\n", "account", "new.key", "v",
                new[] { "# header", "; note", "new.key=v" });

            {
                var path = Make("P17", "[a]\nk=1\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("emoji", "😀🚀", null, null, null, ZxmMetaPolicy.Fill, "a");
                var back = z.MapGet("emoji");
                var bytes = z.ReadFileBytes()!;
                var valid = true;
                try
                {
                    _ = new UTF8Encoding(false, true).GetString(bytes);
                }
                catch
                {
                    valid = false;
                }

                r.Add("P17 4 字节 UTF-8(emoji)值正常写入并原样回读",
                    ok && back == "😀🚀" && valid,
                    "write=" + ok + " back=" + back + " validUtf8=" + valid);
            }

            // ---------- 五、拒绝与已知缺陷面 ----------
            {
                var path = Make("P18", "[a]\nk=1\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("empty", "", null, null, null, ZxmMetaPolicy.Fill, "a");
                var after = Lines(z);
                var hasKey = z.ReadFileMap().ContainsKey("empty");
                r.Add("P18 空值允许:写成 empty= 且回读认这个键",
                    ok && after.SequenceEqual(new[] { "[a]", "k=1", "empty=" }) &&
                    hasKey && z.MapGet("empty") == "",
                    "write=" + ok + " hasKey=" + hasKey + " after=" + Dump(after));
            }

            {
                var p1 = Make("P19a", "[a]\nk=1\n");
                var p2 = Make("P19b", "[a]\nk=1\n");
                var before1 = File.ReadAllBytes(p1);
                var before2 = File.ReadAllBytes(p2);
                var ok1 = true;
                var ok2 = true;
                var threw = false;
                try
                {
                    using var z1 = Open(p1);
                    ok1 = z1.ZXMWriteFileMap("n", "&坏", null, null, null, ZxmMetaPolicy.Fill, "a");
                    using var z2 = Open(p2);
                    ok2 = z2.ZXMWriteFileMap("n", "%坏", null, null, null, ZxmMetaPolicy.Fill, "a");
                }
                catch
                {
                    threw = true;
                }

                var same1 = File.ReadAllBytes(p1).SequenceEqual(before1);
                var same2 = File.ReadAllBytes(p2).SequenceEqual(before2);
                r.Add("P19 值以 & 或 % 开头:一律拒写、文件字节不变",
                    !ok1 && !ok2 && !threw && same1 && same2,
                    "write=" + ok1 + "/" + ok2 + " threw=" + threw + " same=" + same1 + "/" + same2);
            }

            {
                var path = Make("P20", "a=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                var ok = true;
                var threw = false;
                try
                {
                    using var z = Open(path);
                    ok = z.ZXMWriteFileMap("a=b", "2", null, null, null, ZxmMetaPolicy.Fill, null);
                }
                catch
                {
                    threw = true;
                }

                var same = File.ReadAllBytes(path).SequenceEqual(beforeBytes);
                using var check = Open(path);
                var after = Lines(check);
                var dups = check.FindDuplicateKeys().Count;
                var back = check.MapGet("a");
                r.Add("P20 键名含 =:拒写、文件字节不变、不产生重复键",
                    !ok && !threw && same && after.SequenceEqual(new[] { "a=1" }) && back == "1" && dups == 0,
                    "write=" + ok + " threw=" + threw + " same=" + same + " after=" + Dump(after) + " dup=" + dups + " back=" + back);
            }

            {
                var path = Make("P21", "[a]\nk=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok1 = z.ZXMWriteFileMap("[b]", "1", null, null, null, ZxmMetaPolicy.Fill, null);
                var ok2 = z.ZXMWriteFileMap("[b]", "2", null, null, null, ZxmMetaPolicy.Fill, null);
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                var back = z.MapGet("[b]");
                var dups = z.FindDuplicateKeys().Count;
                var entries = z.MapGetAll().Count;
                r.Add("P21 键名以 [ 开头:两次都拒写、文件字节不变、读端不受影响",
                    !ok1 && !ok2 && same && after.SequenceEqual(new[] { "[a]", "k=1" }) &&
                    back == "" && dups == 0 && entries == 1,
                    "write=" + ok1 + "/" + ok2 + " same=" + same + " after=" + Dump(after) + " back=" + back +
                    " dup=" + dups + " entries=" + entries);
            }

            {
                var path = Make("P22", "[a]\nk=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("t", "a\t&b", null, null, null, ZxmMetaPolicy.Fill, "a");
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                r.Add("P22 值里 tab+&:拒写、文件字节不变",
                    !ok && same && !after.Any(l => l.StartsWith("t=", StringComparison.Ordinal)),
                    "write=" + ok + " same=" + same + " after=" + Dump(after));
            }

            {
                var path = Make("P23", "a=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("a[b]", "2", null, null, null, ZxmMetaPolicy.Fill, null);
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                var back = z.MapGet("a[b]");
                var dups = z.FindDuplicateKeys().Count;
                r.Add("P23 键名中间含 [:拒写、文件字节不变",
                    !ok && same && after.SequenceEqual(new[] { "a=1" }) && back == "" && dups == 0,
                    "write=" + ok + " same=" + same + " after=" + Dump(after) + " back=" + back + " dup=" + dups);
            }

            {
                var path = Make("P24", "[a]\nk=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("t", "a\t%1~9", null, null, null, ZxmMetaPolicy.Fill, "a");
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                r.Add("P24 值里 tab+%:拒写、文件字节不变",
                    !ok && same && !after.Any(l => l.StartsWith("t=", StringComparison.Ordinal)),
                    "write=" + ok + " same=" + same + " after=" + Dump(after));
            }

            {
                var p1 = Make("P25a", "[a]\nk=1\n");
                var p2 = Make("P25b", "[a]\nk=1\n");
                var before1 = File.ReadAllBytes(p1);
                var before2 = File.ReadAllBytes(p2);
                bool ok1;
                bool same1;
                using (var z1 = Open(p1))
                {
                    ok1 = z1.ZXMWriteFileMap("t", "a\u00A0&b", null, null, null, ZxmMetaPolicy.Fill, "a");
                    same1 = z1.ReadFileBytes()!.SequenceEqual(before1);
                }

                bool ok2;
                bool same2;
                using (var z2 = Open(p2))
                {
                    ok2 = z2.ZXMWriteFileMap("t", "a\u3000&b", null, null, null, ZxmMetaPolicy.Fill, "a");
                    same2 = z2.ReadFileBytes()!.SequenceEqual(before2);
                }

                r.Add("P25 值里 NBSP/全角空格 + &:都拒写",
                    !ok1 && !ok2 && same1 && same2,
                    "write=" + ok1 + "/" + ok2 + " same=" + same1 + "/" + same2);
            }

            {
                var path = Make("P26", "name=1 &名称 %1~9 说明 ;备注\nother=2\n");
                using var z = Open(path);
                var ok = z.WriteFileMap("name", "2");
                var after = Lines(z);
                var back = z.MapGet("name");
                r.Add("P26 注释与元数据共存(Keep):注释留在行尾",
                    ok && after.SequenceEqual(new[] { "name=2 &名称 %1~9 说明 ;备注", "other=2" }) && back == "2",
                    "write=" + ok + " after=" + Dump(after) + " back=" + back);
            }

            {
                var path = Make("P27", "k=1 &旧 %1~9 旧说明 ;注\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("k", "3", "新", "%0~9", "新说明", ZxmMetaPolicy.Replace, null);
                var after = Lines(z);
                r.Add("P27 Replace 保注释",
                    ok && after.SequenceEqual(new[] { "k=3 &新 %0~9 新说明 ;注" }),
                    "write=" + ok + " after=" + Dump(after));
            }

            {
                var path = Make("P28", "k=1 &旧 %1~9 说明 ;注\n");
                using var z = Open(path);
                var ok = z.WriteFileMapRaw("k", "9");
                var after = Lines(z);
                var back = z.MapGet("k");
                r.Add("P28 WriteFileMapRaw 保注释",
                    ok && after.SequenceEqual(new[] { "k=9 ;注" }) && back == "9 ;注",
                    "write=" + ok + " after=" + Dump(after) + " back=" + back);
            }

            {
                var path = Make("P29", "name=1 ;注释\n");
                using var z = Open(path);
                var cur = z.MapGet("name");
                var ok = z.WriteFileMap("name", cur);
                var after = Lines(z);
                r.Add("P29 用 MapGet 的值回写不叠注释",
                    cur == "1 ;注释" && ok && after.SequenceEqual(new[] { "name=1 ;注释" }),
                    "cur=" + cur + " write=" + ok + " after=" + Dump(after));
            }

            {
                var path = Make("P30", "k=a;b\n");
                using var z = Open(path);
                var ok = z.WriteFileMap("k", "c;d");
                var after = Lines(z);
                var back = z.MapGet("k");
                r.Add("P30 值里 ; 前不是空白不算注释",
                    ok && after.SequenceEqual(new[] { "k=c;d" }) && back == "c;d",
                    "write=" + ok + " after=" + Dump(after) + " back=" + back);
            }

            {
                var path = Make("P31", "[account]\nold=1\n");
                using var z = Open(path);
                var ok1 = z.ZXMWriteFileMap("account.maxper", "1", null, null, null, ZxmMetaPolicy.Fill, "account");
                var ok2 = z.ZXMWriteFileMap("update.speed.enabled", "true", null, null, null, ZxmMetaPolicy.Fill, "account");
                var ok3 = z.ZXMWriteFileMap("中文键", "值", null, null, null, ZxmMetaPolicy.Fill, "account");
                var back1 = z.MapGet("account.maxper");
                var back2 = z.MapGet("update.speed.enabled");
                var back3 = z.MapGet("中文键");
                var dups = z.FindDuplicateKeys().Count;
                r.Add("P31 合法键不被误拒",
                    ok1 && ok2 && ok3 && back1 == "1" && back2 == "true" && back3 == "值" && dups == 0,
                    "write=" + ok1 + "/" + ok2 + "/" + ok3 + " back=" + back1 + "/" + back2 + "/" + back3 + " dup=" + dups);
            }

            {
                var path = Make("P32", "a=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("#k", "v", null, null, null, ZxmMetaPolicy.Fill, null);
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                var dups = z.FindDuplicateKeys().Count;
                r.Add("P32 键名以 # 开头:拒写、文件字节不变",
                    !ok && same && after.SequenceEqual(new[] { "a=1" }) && dups == 0,
                    "write=" + ok + " same=" + same + " after=" + Dump(after) + " dup=" + dups);
            }

            {
                var path = Make("P33", "a=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap(";k", "v", null, null, null, ZxmMetaPolicy.Fill, null);
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                var dups = z.FindDuplicateKeys().Count;
                r.Add("P33 键名以 ; 开头:拒写、文件字节不变",
                    !ok && same && after.SequenceEqual(new[] { "a=1" }) && dups == 0,
                    "write=" + ok + " same=" + same + " after=" + Dump(after) + " dup=" + dups);
            }

            {
                var path = Make("P34", "a=1\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok1 = z.ZXMWriteFileMap(" k", "1", null, null, null, ZxmMetaPolicy.Fill, null);
                var ok2 = z.ZXMWriteFileMap("k ", "2", null, null, null, ZxmMetaPolicy.Fill, null);
                var ok3 = z.ZXMWriteFileMap("\tk", "3", null, null, null, ZxmMetaPolicy.Fill, null);
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var after = Lines(z);
                var dups = z.FindDuplicateKeys().Count;
                r.Add("P34 键名首尾带空白:拒写、文件字节不变",
                    !ok1 && !ok2 && !ok3 && same && after.SequenceEqual(new[] { "a=1" }) && dups == 0,
                    "write=" + ok1 + "/" + ok2 + "/" + ok3 + " same=" + same + " after=" + Dump(after) + " dup=" + dups);
            }

            {
                var path = Make("P35", "k=1 ;注\n");
                using var z = Open(path);
                var ok = z.ZXMWriteFileMap("k", "3", "新", "%1~9", "说明", ZxmMetaPolicy.Fill, null);
                var after = Lines(z);
                var back = z.MapGet("k");
                r.Add("P35 Fill 写入保留行尾注释",
                    ok && after.SequenceEqual(new[] { "k=3 &新 %1~9 说明 ;注" }) && back == "3",
                    "write=" + ok + " after=" + Dump(after) + " back=" + back);
            }

            {
                var path = Make("P36", "k=1 %1~9 ;注\n");
                using var z = Open(path);
                var ok = z.WriteFileMap("k", "2");
                var after = Lines(z);
                var back = z.MapGet("k");
                r.Add("P36 只有范围+行尾注释:替换保留范围与注释",
                    ok && after.SequenceEqual(new[] { "k=2 %1~9 ;注" }) && back == "2",
                    "write=" + ok + " after=" + Dump(after) + " back=" + back);
            }

            {
                var path = Make("P37", "k=1 ;注\n");
                using var z = Open(path);
                var ok = z.WriteFileMap("k", "");
                var after = Lines(z);
                var back = z.MapGet("k");

                var path2 = Make("P37b", "k=;注\n");
                using var z2 = Open(path2);
                var back2 = z2.MapGet("k");

                r.Add("P37 空值+行尾注释:回读为空串,注释仍保留",
                    ok && after.SequenceEqual(new[] { "k= ;注" }) && back == "" && back2 == ";注",
                    "write=" + ok + " after=" + Dump(after) + " back=[" + back + "] back2=[" + back2 + "]");
            }

            {
                var path = Make("P38", "k=old\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.WriteFileMap("k", "a\nb");
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var back = z.MapGet("k");

                r.Add("P38 值里带 \\n:拒写、文件字节不变、回读旧值",
                    !ok && same && back == "old",
                    "write=" + ok + " same=" + same + " back=[" + back + "]");
            }

            {
                var path = Make("P39", "k=old\n");
                var beforeBytes = File.ReadAllBytes(path);
                using var z = Open(path);
                var ok = z.WriteFileMap("k", "a\rb");
                var same = z.ReadFileBytes()!.SequenceEqual(beforeBytes);
                var back = z.MapGet("k");

                r.Add("P39 值里带 \\r:拒写、文件字节不变、回读旧值",
                    !ok && same && back == "old",
                    "write=" + ok + " same=" + same + " back=[" + back + "]");
            }

            {
                var path = Make("P40", "a=1\n");
                using var z = Open(path);
                var ok1 = z.WriteFileTxt("帮助第一行\n帮助第二行", false);
                var ok2 = z.WriteFileTxt("覆盖第一行\n覆盖第二行", newline: true, endline: 1);
                var after = Lines(z);

                r.Add("P40 WriteFileTxt 多行帮助文本仍可写",
                    ok1 && ok2 && after.SequenceEqual(new[] { "覆盖第一行", "覆盖第二行" }),
                    "write=" + ok1 + "/" + ok2 + " after=" + Dump(after));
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
    private static string Dump(System.Collections.Generic.IEnumerable<string> lines)
        => "[" + string.Join(" | ", lines) + "]";
}
