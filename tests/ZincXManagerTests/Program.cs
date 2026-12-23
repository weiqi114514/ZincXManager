using System.Diagnostics;  // 进程 / 调试
using System.Text;  // 文本编码与 StringBuilder
using System.Text.Json;  // JsonDocument:检查落盘文件是不是完整 JSON
using ZincXManagerTests;  // 测试项目自身命名空间

// 测试产物和编译输出默认仍指向原开发机的目录；换机器时可用环境变量覆盖，不必改源码。
// 例: ZXM_TEST_WS=<仓库>\_qa、ZXM_TEST_DEBUG_MS=<仓库>\ZincXManagerServer\bin\Debug\net10.0。
static string TestPath(string variable, string fallback)
{
    var value = Environment.GetEnvironmentVariable(variable);
    return string.IsNullOrWhiteSpace(value) ? fallback : value;
}

var Ws = TestPath("ZXM_TEST_WS", @"G:\文档\deepseek-harness\default-workspace");
var DebugMs = TestPath("ZXM_TEST_DEBUG_MS", @"E:\report\ZincXManager\ZincXManagerServer\bin\Debug\net10.0");
var DebugOs = TestPath("ZXM_TEST_DEBUG_OS", @"E:\report\ZincXManager-Official\ZincXManagerOServer\bin\Debug\net10.0");
var LicTool = TestPath("ZXM_TEST_LIC_TOOL", @"E:\report\ZincXManager-Official\ZincXManagerLicTool\bin\Debug\net10.0\ZincXManagerLicTool.exe");
var DebugChat = TestPath("ZXM_TEST_DEBUG_CHAT", @"E:\report\ZincXManager\ZincXManagerChat\bin\Debug\net10.0");

var results = new List<SuiteResult>();

// --only 39m:矩阵六组各一次,验证「上下文在帧内创建、判定在另一帧」这条规则
if (Array.Exists(args, a => string.Equals(a, GeneratorSuite.MatrixSuiteCode, StringComparison.OrdinalIgnoreCase)))
{
    return GeneratorSuite.RunMatrixProbes();
}

// --only 31 / --only 31,32:只跑指定套件;不给参数 = 全跑(保持原行为)
if (!SuiteFilter.Init(args)) { return 2; }

// ================= 套件 1:冒烟(起 ZXMS → 握手 → 身份包) =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "1 冒烟:ZXMS 起服 + 3080/3081 + 身份包" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "smoke"));
    try
    {
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
        {
            ["configver"] = "2",
            ["connectOS"] = "0",
            ["linkname"] = "0",
            ["name"] = "CSharp-冒烟服",
            ["czport"] = "21401",
        });
        var up = ms.WaitPort(21401);
        r.Add("ZXMS 监听 21401", up, up ? "" : "15 秒没监听");

        if (up)
        {
            using var probe = await Probe.ConnectAsync("127.0.0.1", 21401, "OS");
            r.Add("3080/3081 加密协商", true);

            var hello = await probe.WaitAsync(ZincXManagerShared.Network.Protocol.ServerIdent, 6000);
            r.Add("收到服务端身份包(2000)", hello is not null, hello ?? "没收到");
            var name201 = await probe.WaitAsync(ZincXManagerShared.Network.Protocol.ServerName, 6000);
            r.Add("收到服务端名称(2001)", name201 is not null && name201.Contains("CSharp-冒烟服"), name201 ?? "没收到");
        }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}

// ================= 套件 2:注册 / 登录 / 挑战-响应 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "2 注册 / 登录 / nonce-proof" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "auth"));
    try
    {
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
        {
            ["configver"] = "2",
            ["connectOS"] = "0",
            ["linkname"] = "0",
            ["name"] = "CSharp-认证服",
            ["czport"] = "21402",
        });
        r.Add("ZXMS 监听 21402", ms.WaitPort(21402));

        using (var p1 = await Probe.ConnectAsync("127.0.0.1", 21402, "OS"))
        {
            var reg = await p1.RegisterAsync("csplayer", "pw123456", TestMachine.Hex("MACH-CS-1"));
            r.Add("新账号注册成功", reg, p1.LastAck ?? "无回执");
            var login = await p1.LoginAsync("csplayer", "pw123456", TestMachine.Hex("MACH-CS-1"), "Player", "zxms");
            r.Add("注册后可直接登录", login, p1.LastAck ?? "无回执");
        }

        using (var p2 = await Probe.ConnectAsync("127.0.0.1", 21402, "OS"))
        {
            // 错密码必须失败
            var bad = await p2.LoginAsync("csplayer", "wrongpass", TestMachine.Hex("MACH-CS-1"), "Player", "zxms");
            r.Add("错误密码登录被拒", !bad, p2.LastAck ?? "无回执");
        }

        // 账号现在是一个账号一个文件:User/Data/{ID}.json,合并起来再找字段
        var dataDir = Path.Combine(dir, "User", "Data");
        var users = Directory.Exists(dataDir)
            ? string.Join(Environment.NewLine, Directory.GetFiles(dataDir, "*.json").OrderBy(f => f).Select(File.ReadAllText))
            : "";
        r.Add("注册记下了机器码", users.Contains(TestMachine.Hex("MACH-CS-1")));
        r.Add("注册记下了来源 IP", users.Contains("127.0.0.1"));
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 3:公告 / 定向推送 / 离线补发 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "3 公告 / 定向推送 / 离线补发" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "msg"));
    try
    {
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
        {
            ["configver"] = "2",
            ["connectOS"] = "0",
            ["linkname"] = "0",
            ["name"] = "CSharp-消息服",
            ["czport"] = "21403",
        });
        r.Add("ZXMS 监听 21403", ms.WaitPort(21403));

        using var probe = await Probe.ConnectAsync("127.0.0.1", 21403, "OS");
        r.Add("探针注册", await probe.RegisterAsync("msgplayer", "pw123456", TestMachine.Hex("MACH-MSG")));
        r.Add("探针登录", await probe.LoginAsync("msgplayer", "pw123456", TestMachine.Hex("MACH-MSG"), "Player", "zxms"));

        // ---- 公告 500 ----
        ms.SendCmd("msg notice text 维护公告 今晚23:00停机维护10分钟");
        var notice = await probe.WaitAsync(ZincXManagerShared.Network.Protocol.Notice, 8000);
        r.Add("收到公告(5000)", notice is not null, notice ?? "没收到");
        if (notice is not null)
        {
            // 卡片负载:种类|标题|正文|来源|主动作|次动作|选项|序号(种类在第 0 段)
            var parts = notice.Split('|');
            r.Add("公告是 text 卡片", parts.Length > 1 && parts[0] == "text", notice);
            r.Add("公告标题正确", parts.Length > 1 && parts[1] == "维护公告", notice);
            r.Add("公告正文正确", parts.Length > 2 && parts[2].Contains("停机维护"), notice);
            r.Add("来源是 ZXMS-CSharp-消息服", parts.Length > 3 && parts[3] == "ZXMS-CSharp-消息服", parts.Length > 3 ? parts[3] : "");
        }

        // ---- 定向推送 501 ----
        ms.SendCmd("msg push msgplayer text 私信 这条只有你能看到");
        var push = await probe.WaitAsync(ZincXManagerShared.Network.Protocol.Push, 8000);
        r.Add("收到定向推送(5001)", push is not null, push ?? "没收到");
        if (push is not null)
        {
            var parts = push.Split('|');
            r.Add("推送目标账号正确", parts.Length > 0 && parts[0] == "msgplayer", push);
            r.Add("推送正文正确", push.Contains("这条只有你能看到"), push);
        }

        // ---- 玩家点卡片按钮 → 服务端记进 Data/MegBack.txt ----
        if (notice is not null)
        {
            var action = ZincXManagerShared.Network.MessageCard.BuildAction("是", "", notice);
            await probe.SendAsync(7, ZincXManagerShared.Network.Protocol.CardAction,
                Encoding.UTF8.GetBytes(action));
            await Task.Delay(1500);

            var megBack = Path.Combine(dir, "Data", "MegBack.txt");
            var backText = File.Exists(megBack) ? File.ReadAllText(megBack) : "";
            r.Add("玩家返回写进 Data/MegBack.txt", backText.Contains("] 是"), File.Exists(megBack) ? backText.Trim() : "没有文件");
        }

        // ---- msg backget:列玩家返回(带玩家名) ----
        // 控制台回显要绕一圈子进程管道才进 ms.Out,固定等 1 秒在机器忙时会扑空,改成轮询
        ms.SendCmd("msg backget");
        var backDeadline = DateTime.UtcNow.AddMilliseconds(5000);
        var backOut = ms.Out;
        while (DateTime.UtcNow < backDeadline)
        {
            if (backOut.Contains("日期/时间") && backOut.Contains("msgplayer")) { break; }
            await Task.Delay(200);
            backOut = ms.Out;
        }
        r.Add("msg backget 列出记录(带玩家名)",
            backOut.Contains("日期/时间") && backOut.Contains("msgplayer"), "(见服务端日志)");

        // ---- 推给不在线的账号:没人收到,但要正常返回 ----
        ms.SendCmd("msg push nobody_here text 离线私信 这人不在线");
        await Task.Delay(1200);
        var outText = ms.Out;
        r.Add("推给不在线账号被忽略", outText.Contains("不在") || outText.Contains("忽略"), "(见服务端日志)");
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }

    // ---- 离线补发:退出后发一条,重新登录应补收到 ----
    var dir2 = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "msg2"));
    try
    {
        using var ms2 = Svc.Start(Path.Combine(dir2, "ZincXManagerServer.exe"), dir2, new Dictionary<string, string>
        {
            ["configver"] = "2",
            ["connectOS"] = "0",
            ["linkname"] = "0",
            ["name"] = "CSharp-补发服",
            ["czport"] = "21404",
        });
        r.Add("补发服监听 21404", ms2.WaitPort(21404));

        using (var p1 = await Probe.ConnectAsync("127.0.0.1", 21404, "OS"))
        {
            await p1.RegisterAsync("offplayer", "pw123456", TestMachine.Hex("MACH-OFF"));
            await p1.LoginAsync("offplayer", "pw123456", TestMachine.Hex("MACH-OFF"), "Player", "zxms");
        }   // 断开

        await Task.Delay(600);
        ms2.SendCmd("msg notice text 离线公告 你不在的时候发的");
        await Task.Delay(1200);

        using var p2 = await Probe.ConnectAsync("127.0.0.1", 21404, "OS");
        await p2.LoginAsync("offplayer", "pw123456", TestMachine.Hex("MACH-OFF"), "Player", "zxms");
        // 登录后客户端会要历史(5005),服务端逐条发 5004,最后 5006
        // 客户端登录后会发 5005 要历史,服务端逐条回 5004,最后 5006 收尾
        await p2.SendAsync(7, ZincXManagerShared.Network.Protocol.MessageHistoryReq, Array.Empty<byte>());
        var gotHistory = await p2.WaitAsync(ZincXManagerShared.Network.Protocol.MessageHistory, 8000);
        r.Add("离线期间发的公告,上线后补收到", gotHistory is not null && gotHistory.Contains("离线公告"), gotHistory ?? "没收到");
    }
    catch (Exception ex)
    {
        r.Fatal = "离线补发:" + ex.Message;
    }
}


// ================= 套件 4:白名单 / 封禁 / 解封 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "4 封禁 / 解封 / 踢线" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "ban"));
    try
    {
        // 预置一条机器码封禁
        File.WriteAllText(Path.Combine(dir, "bans.json"),
            "[{\"kind\":\"machine\",\"value\":\"" + TestMachine.Hex("MACH-BANNED") + "\",\"expireAt\":null,\"reason\":\"换机刷号\"}]",
            new UTF8Encoding(false));

        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
        {
            ["configver"] = "2",
            ["connectOS"] = "0",
            ["linkname"] = "0",
            ["name"] = "CSharp-封禁服",
            ["czport"] = "21405",
        });
        r.Add("ZXMS 监听 21405", ms.WaitPort(21405));

        using (var p = await Probe.ConnectAsync("127.0.0.1", 21405, "OS"))
        {
            var banned = await p.RegisterAsync("banned1", "pw123456", TestMachine.Hex("MACH-BANNED"));
            r.Add("被封机器码注册被拒", !banned, p.LastAck ?? "无回执");
            r.Add("拒绝原因写明封禁", p.LastAck?.Contains("封禁") == true, p.LastAck ?? "");
        }

        using (var p = await Probe.ConnectAsync("127.0.0.1", 21405, "OS"))
        {
            r.Add("未封机器码可以注册", await p.RegisterAsync("good1", "pw123456", TestMachine.Hex("MACH-OK")), p.LastAck ?? "");
        }

        // 解封:ban del 现在要二次确认 —— 先发一次只预览(不删),再带 confirm 才真删
        ms.SendCmd("ban del machine " + TestMachine.Hex("MACH-BANNED"));
        await Task.Delay(500);
        ms.SendCmd("ban del machine " + TestMachine.Hex("MACH-BANNED") + " confirm");
        await Task.Delay(1000);
        using (var p = await Probe.ConnectAsync("127.0.0.1", 21405, "OS"))
        {
            var ok = await p.RegisterAsync("banned2", "pw123456", TestMachine.Hex("MACH-BANNED"));
            r.Add("解封后同机器码可以注册", ok, p.LastAck ?? "");
        }

        // 在线封禁:登录一个账号,再 srv ban 它
        using (var p = await Probe.ConnectAsync("127.0.0.1", 21405, "OS"))
        {
            await p.RegisterAsync("kickme", "pw123456", TestMachine.Hex("MACH-KICK"));
            await p.LoginAsync("kickme", "pw123456", TestMachine.Hex("MACH-KICK"), "Player", "zxms");
            ms.SendCmd("ban user kickme");
            await Task.Delay(1500);
            // 被踢后连接应断开:再要一次历史,收不到任何回执(读返回 null)
            var alive = true;
            try
            {
                await p.SendAsync(9, ZincXManagerShared.Network.Protocol.MessageHistoryReq, Array.Empty<byte>());
                var back = await p.WaitAsync(ZincXManagerShared.Network.Protocol.MessageHistory, 3000);
                alive = back is not null;
            }
            catch { alive = false; }
            var logged = ms.Out.Contains("踢") || ms.Out.Contains("封禁");
            r.Add("在线封禁把连接踢掉", !alive, alive ? "连接仍能收到回执" : "");
        }

        // ---------- 封禁表落盘(纯存储;用独立目录,免得和上面运行中的服务端抢同一把锁) ----------
        var storeDir = Path.Combine(Ws, "_zxt", "banstore");
        if (Directory.Exists(storeDir)) { Directory.Delete(storeDir, true); }
        Directory.CreateDirectory(storeDir);

        // ① 坏文件必须被保留:100 条截成半截,载入成空表后原文件留成 .bad-*
        var badPath = Path.Combine(storeDir, "bans.json");
        var good = new StringBuilder("[");   // 100 条的正常文件内容
        for (var i = 0; i < 100; i++)
        {
            if (i > 0) { good.Append(','); }
            good.Append("{\"kind\":\"user\",\"value\":\"u").Append(i).Append("\",\"expireAt\":null,\"reason\":\"批量\"}");
        }
        good.Append(']');
        var goodBytes = Encoding.UTF8.GetBytes(good.ToString());
        var half = goodBytes[..(goodBytes.Length / 2)];   // 截半:正好停在某条记录中间
        File.WriteAllBytes(badPath, half);

        using (var store = new ZincXManagerShared.Account.BanStore(badPath))
        {
            r.Add("坏文件载入成空表", store.StoredCount == 0, "条数 " + store.StoredCount);
            var bads = Directory.GetFiles(storeDir, "bans.json.bad-*");
            r.Add("坏文件被改名保留", bads.Length == 1, bads.Length == 0 ? "没留 .bad 文件" : string.Join(";", bads));
            r.Add("保留内容与坏文件一致", bads.Length == 1 && File.ReadAllBytes(bads[0]).AsSpan().SequenceEqual(half),
                bads.Length == 1 ? "字节数 " + new FileInfo(bads[0]).Length + " / 坏文件 " + half.Length : "");
            r.Add("坏文件之后仍能加封禁", store.Add("machine", "M-BAD", null, "坏文件之后", out var badErr), badErr);
        }

        var rereadCount = -1;   // 写回之后的条数
        try { using var reread = JsonDocument.Parse(File.ReadAllBytes(badPath)); rereadCount = reread.RootElement.GetArrayLength(); } catch { }
        r.Add("空表写回后文件可解析且只有 1 条", rereadCount == 1, "条数 " + rereadCount);

        // ② 原子写:6 个写线程 × 150 次 Add,同时一个读者每 5 ms 读盘解析
        var atomicPath = Path.Combine(storeDir, "atomic.json");
        var parseFails = 0;   // 读者解析失败次数
        var reads = 0;   // 读者成功读取次数
        var stopRead = false;
        using (var store = new ZincXManagerShared.Account.BanStore(atomicPath))
        {
            store.Add("user", "seed", null, "种子", out _);

            var reader = new Thread(() =>
            {
                while (!Volatile.Read(ref stopRead))
                {
                    try
                    {
                        byte[] bytes;
                        // 允许共享读的读者:和写者同时挂着句柄,只关心读到的字节能不能解析
                        using (var fs = new FileStream(atomicPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var ms2 = new MemoryStream())
                        {
                            fs.CopyTo(ms2);
                            bytes = ms2.ToArray();
                        }

                        if (bytes.Length > 0)
                        {
                            using var doc = JsonDocument.Parse(bytes);
                            _ = doc.RootElement.GetArrayLength();
                        }

                        Interlocked.Increment(ref reads);
                    }
                    catch (JsonException) { Interlocked.Increment(ref parseFails); }
                    catch (IOException) { }   // 读者自己抢不到句柄不算数据坏
                    Thread.Sleep(5);
                }
            }) { IsBackground = true, Name = "ban-reader" };
            reader.Start();

            var writers = new Thread[6];
            for (var t = 0; t < writers.Length; t++)
            {
                var id = t;
                writers[t] = new Thread(() =>
                {
                    for (var i = 0; i < 150; i++) { store.Add("user", $"r{id}-{i}", null, "并发", out _); }
                }) { Name = "ban-w" + id };
                writers[t].Start();
            }
            foreach (var w in writers) { w.Join(); }
            Volatile.Write(ref stopRead, true);
            reader.Join();

            r.Add("并发写期间读者没读到坏文件", parseFails == 0 && reads > 0, $"读 {reads} 次 / 解析失败 {parseFails}");
            var tmpLeft = Directory.GetFiles(storeDir, "atomic.json.tmp").Length;
            r.Add("没留下 .tmp 残留", tmpLeft == 0, "残留 " + tmpLeft);
        }

        var atomicCount = -1;   // 并发写完后的条数
        try { using var atomicDoc = JsonDocument.Parse(File.ReadAllBytes(atomicPath)); atomicCount = atomicDoc.RootElement.GetArrayLength(); } catch { }
        r.Add("并发写完文件可解析且条数正确", atomicCount == 901, "期望 901(1 种子 + 900 并发),实际 " + atomicCount);

        // ③ 同一路径两个实例:后启动的只读,不许覆盖前一个写到盘上的表
        var roPath = Path.Combine(storeDir, "ro.json");
        using (var first = new ZincXManagerShared.Account.BanStore(roPath))
        {
            first.Add("user", "u1", null, "先写的", out _);
            first.Add("user", "u2", null, "先写的", out _);
            first.Add("user", "u3", null, "先写的", out _);

            using (var second = new ZincXManagerShared.Account.BanStore(roPath))
            {
                r.Add("第二个实例进只读", second.ReadOnly, "ReadOnly=" + second.ReadOnly);
                r.Add("只读实例读得到盘上 3 条", second.StoredCount == 3, "条数 " + second.StoredCount);
                second.Add("user", "intruder", null, "不该落盘", out var roErr);
                var onDisk = File.ReadAllText(roPath, Encoding.UTF8);
                r.Add("只读实例不覆盖盘上文件", !onDisk.Contains("intruder"), onDisk.Contains("intruder") ? "intruder 被写进盘了" : roErr);
            }
        }

        using (var third = new ZincXManagerShared.Account.BanStore(roPath))
        {
            r.Add("锁释放后新实例可写且数据没被吃", !third.ReadOnly && third.StoredCount == 3,
                "ReadOnly=" + third.ReadOnly + " 条数 " + third.StoredCount);
        }

        // ④ 写盘失败必须对调用方可见:把 bans.json.tmp 占成目录,Add 的 out error 不能再是空串
        var failPath = Path.Combine(storeDir, "fail.json");
        File.WriteAllText(failPath, "[{\"kind\":\"user\",\"value\":\"seed\",\"expireAt\":null,\"reason\":\"预置\"}]", Encoding.UTF8);
        using (var store = new ZincXManagerShared.Account.BanStore(failPath))
        {
            var tmpAsDir = failPath + ".tmp";   // 临时文件的位置被目录占住,写入必然失败
            Directory.CreateDirectory(tmpAsDir);
            var memBefore = store.StoredCount;   // 加之前的内存条数
            var ok = store.Add("user", "blocked", null, "写盘失败用例", out var writeErr);
            r.Add("写盘失败时 Add 的 error 非空", writeErr.Length > 0, "原文:[" + writeErr + "]");
            r.Add("写盘失败的 error 写明写盘失败", writeErr.Contains("写盘失败", StringComparison.Ordinal), writeErr);
            r.Add("写盘失败时 Add 仍返回 true(内存已生效)", ok, "返回 " + ok);
            r.Add("写盘失败时内存条数增加", store.StoredCount == memBefore + 1, memBefore + " → " + store.StoredCount);
            var onDiskAfterFail = File.ReadAllText(failPath, Encoding.UTF8);   // 盘上原文
            r.Add("写盘失败时盘上数据没变", !onDiskAfterFail.Contains("blocked"), onDiskAfterFail);
            Directory.Delete(tmpAsDir, true);
        }

        // ⑤ 已释放的实例不许再碰盘:否则会拿旧内存覆盖下一个实例新写的数据
        var zombiePath = Path.Combine(storeDir, "zombie.json");
        var zombieA = new ZincXManagerShared.Account.BanStore(zombiePath);
        zombieA.Add("user", "z1", null, "A 的", out _);
        zombieA.Add("user", "z2", null, "A 的", out _);
        zombieA.Add("user", "z3", null, "A 的", out _);
        zombieA.Dispose();
        using (var next = new ZincXManagerShared.Account.BanStore(zombiePath))
        {
            r.Add("A 释放后 B 抢到锁可写", !next.ReadOnly, "ReadOnly=" + next.ReadOnly);
            next.Add("user", "b-new", null, "B 追加", out _);
            var addAfterDispose = zombieA.Add("user", "ghost", null, "释放之后", out var zombieErr);
            r.Add("Dispose 后 Add 返回失败", !addAfterDispose, "返回 " + addAfterDispose);
            r.Add("Dispose 后 Add 的 error 写明已释放", zombieErr.Contains("已释放", StringComparison.Ordinal), zombieErr);
            var diskText = File.ReadAllText(zombiePath, Encoding.UTF8);   // 盘上原文
            r.Add("Dispose 后 Add 不覆盖别人的新数据",
                diskText.Contains("b-new", StringComparison.Ordinal) && !diskText.Contains("ghost", StringComparison.Ordinal),
                diskText);
            zombieA.Dispose();   // 幂等:第二次不抛
            r.Add("Dispose 幂等(连调两次不抛异常)", true, "");
        }

        // ⑥ 坏文件被隔离后不能凭空造一个空 bans.json(运维现场会误判成"封禁表空了")
        var emptyDir = Path.Combine(storeDir, "quarantine");
        Directory.CreateDirectory(emptyDir);
        var quarPath = Path.Combine(emptyDir, "bans.json");
        File.WriteAllBytes(quarPath, goodBytes[..(int)(goodBytes.Length * 0.6)]);   // 截 60% 的坏文件
        var quarBytes = File.ReadAllBytes(quarPath);   // 截断后的原字节,用来比对隔离件
        using (var store = new ZincXManagerShared.Account.BanStore(quarPath))
        {
            r.Add("隔离后内存是空表", store.StoredCount == 0, "条数 " + store.StoredCount);
            var quarBads = Directory.GetFiles(emptyDir, "bans.json.bad-*");
            r.Add("隔离后原文件留成 .bad", quarBads.Length == 1, quarBads.Length == 0 ? "没留" : quarBads[0]);
        }
        r.Add("隔离后 Dispose 不造空 bans.json", !File.Exists(quarPath), "bans.json 存在=" + File.Exists(quarPath));
        var quarBadsAfter = Directory.GetFiles(emptyDir, "bans.json.bad-*");
        r.Add("隔离件内容与原坏文件一致", quarBadsAfter.Length == 1 && File.ReadAllBytes(quarBadsAfter[0]).AsSpan().SequenceEqual(quarBytes),
            quarBadsAfter.Length == 1 ? "字节数 " + new FileInfo(quarBadsAfter[0]).Length + " / 原文件 " + quarBytes.Length : "");
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 5:官方验证(证书 + ZXMOS + 客户端校验) =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "5 官方验证(证书/证明)" };
    results.Add(r);
    // 这个套件专门验"强制验证",必须去掉测试放行口(打包脚本会带着它进来)
    Environment.SetEnvironmentVariable("ZXM_ALLOW_UNOFFICIAL", null, EnvironmentVariableTarget.Process);
    var dir = Svc.PrepareBin(DebugOs, Path.Combine(Ws, "_zxt", "official"));
    try
    {
        // 1) 官方密钥 + 授权码(许可证现在绑授权码,不再绑机器码)
        var keyDir = Path.Combine(Ws, "_keys");
        var priv = Path.Combine(keyDir, "official-private.pem");
        var pub = Path.Combine(keyDir, "official-public.pem");
        var licenseKey = "CSharp-Test-License-Key";
        var pass = Environment.GetEnvironmentVariable("ZXM_LIC_PASS") ?? "";
        r.Add("官方私钥存在", File.Exists(priv), priv);
        r.Add("官方公钥存在", File.Exists(pub), pub);
        r.Add("签证实入口令可用", pass.Length > 0, pass.Length > 0 ? "" : "环境变量 ZXM_LIC_PASS 没设置");
        File.WriteAllText(Path.Combine(dir, "official.key"), licenseKey, new UTF8Encoding(false));

        // 2) 无证启动:应退出 code=2 并提示放 official.lic
        if (File.Exists(Path.Combine(dir, "official.lic"))) { File.Delete(Path.Combine(dir, "official.lic")); }
        var ini = new Dictionary<string, string>
        {
            ["port"] = "21406", ["name"] = "CSharp-官方服",
        };
        var noLic = Svc.Start(Path.Combine(dir, "ZincXManagerOServer.exe"), dir, ini);
        var exited = noLic.Proc.WaitForExit(15000);
        r.Add("无证启动直接退出", exited, exited ? "" : "15 秒了还活着");
        r.Add("无证退出码为 2", noLic.Proc.HasExited && noLic.Proc.ExitCode == 2, noLic.Proc.HasExited ? noLic.Proc.ExitCode.ToString() : "?");
        r.Add("无证日志提示放 official.lic", noLic.Out.Contains("official.lic"), "(见服务端日志)");
        noLic.Dispose();

        // 3) 签证 → 带证启动
        var licOut = Path.Combine(dir, "official.lic");
        var psiS = new ProcessStartInfo(LicTool)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "sign", priv, licenseKey, "CSharp-官方服", "30", licOut, "ZX-CS-0001", "--pass", pass })
        {
            psiS.ArgumentList.Add(arg);
        }
        using (var ps = Process.Start(psiS)!)
        {
            var o = await ps.StandardOutput.ReadToEndAsync();
            ps.WaitForExit(15000);
            r.Add("ZXMTL 签出一张证", File.Exists(licOut), o.Trim());
        }

        var withLic = Svc.Start(Path.Combine(dir, "ZincXManagerOServer.exe"), dir, ini);
        var up = withLic.WaitPort(21406);
        r.Add("带证启动并监听 21406", up);
        withLic.WaitPort(21406, 3);
        await Task.Delay(1200);
        r.Add("日志记了官方验证通过", withLic.Out.Contains("官方验证") && withLic.Out.Contains("通过"), "(见服务端日志)");
        r.Add("日志记了序列号", withLic.Out.Contains("ZX-CS-0001"), "(见服务端日志)");

        // 4) 客户端向 ZXMOS 要证明,并用内置公钥验签
        if (up)
        {
            using var probe = await Probe.ConnectAsync("127.0.0.1", 21406, "OOS");
            // 官方证明要先登录才给(未登录要证明会被拒,这是设计)
            var reg = await probe.RegisterAsync("osplayer", "pw123456", TestMachine.Hex("MACH-OS"));
            var login = await probe.LoginAsync("osplayer", "pw123456", TestMachine.Hex("MACH-OS"), "Player", "zxmos");
            r.Add("ZXMOS 上注册并登录", reg && login, probe.LastAck ?? "");
            var nonce = ZincXManagerShared.Verify.OfficialHandshake.NewNonce();
            await probe.SendAsync(6, ZincXManagerShared.Network.Protocol.OfficialChallenge, Encoding.UTF8.GetBytes(nonce));
            var proof = await probe.WaitAsync(ZincXManagerShared.Network.Protocol.OfficialProof, 8000);
            r.Add("收到官方证明(5021)", proof is not null, proof ?? "没收到");
            if (proof is not null)
            {
                var verdict = ZincXManagerShared.Verify.OfficialHandshake.Verify(proof, nonce);
                r.Add("证明验签通过", verdict.Ok, verdict.Code + " " + verdict.Detail);
                r.Add("证明里的名称正确", verdict.Name == "CSharp-官方服", verdict.Name);
                r.Add("证明里的序列号正确", verdict.Serial == "ZX-CS-0001", verdict.Serial);
            }
        }
        withLic.Dispose();
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 6:消息存档 / 过期清理 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "6 消息存档 / 过期清理" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "archive"));
    var json = Path.Combine(dir, "messages.json");
    try
    {
        var ini = new Dictionary<string, string>
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0",
            ["name"] = "CSharp-存档服", ["czport"] = "21407", ["srvmsgdays"] = "7",
        };

        // 1) 发两条,存档应有两条
        using (var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, ini))
        {
            r.Add("ZXMS 监听 21407", ms.WaitPort(21407));
            ms.SendCmd("msg notice text 历史公告一 第一条");
            await Task.Delay(600);
            ms.SendCmd("msg notice text 历史公告二 第二条");
            await Task.Delay(900);
        }
        var saved = File.Exists(json) ? File.ReadAllText(json) : "";
        r.Add("两条公告进了存档", saved.Contains("历史公告一") && saved.Contains("历史公告二"), saved.Length > 0 ? "存档 " + saved.Length + " 字节" : "没有存档文件");

        // 2) 把第一条改成 8 天前(超过 srvmsgdays=7)
        var old = DateTime.Now.AddDays(-8).ToString("o");
        // 只把"第一条"改成过期(两条都改就分不清是谁被清掉了)
        var rx = new System.Text.RegularExpressions.Regex("\"sentAt\":\"[^\"]+\"");
        var m = rx.Match(saved);
        var edited = m.Success ? saved[..m.Index] + "\"sentAt\":\"" + old + "\"" + saved[(m.Index + m.Length)..] : saved;
        File.WriteAllText(json, edited, new UTF8Encoding(false));

        // 3) 重启后补发:过期那条不该再发给客户端,未过期的要发
        using (var ms2 = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, ini))
        {
            r.Add("重启后监听 21407", ms2.WaitPort(21407));
            using var p = await Probe.ConnectAsync("127.0.0.1", 21407, "OS");
            await p.RegisterAsync("arcplayer", "pw123456", TestMachine.Hex("MACH-ARC"));
            await p.LoginAsync("arcplayer", "pw123456", TestMachine.Hex("MACH-ARC"), "Player", "zxms");
            await p.SendAsync(7, ZincXManagerShared.Network.Protocol.MessageHistoryReq, Array.Empty<byte>());

            var cards = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                var one = await p.WaitAsync(ZincXManagerShared.Network.Protocol.MessageHistory, 2500);
                if (one is null) { break; }
                cards.Add(one);
            }
            var all = string.Join("\n", cards);
            r.Add("过期消息不再补发", cards.Count > 0 && !all.Contains("历史公告一"), cards.Count == 0 ? "一条都没补发" : all.Replace("\n", " / "));
            r.Add("未过期消息照常补发", all.Contains("历史公告二"), all.Replace("\n", " / "));
        }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 7:改名 + 2001 下发 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "7 改名 / 2001 下发 / info" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "rename"));
    try
    {
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0",
            ["name"] = "CSharp-老名", ["czport"] = "21408",
        });
        r.Add("ZXMS 监听 21408", ms.WaitPort(21408));

        // 1) 初始名称
        using (var p = await Probe.ConnectAsync("127.0.0.1", 21408, "OS"))
        {
            var name = await p.WaitAsync(ZincXManagerShared.Network.Protocol.ServerName, 6000);
            r.Add("首次连接收到 2001 = CSharp-老名", name == "CSharp-老名", name ?? "没收到");
        }

        // 2) info 显示本端名称
        ms.SendCmd("info");
        await Task.Delay(900);
        r.Add("info 打出本端名称", ms.Out.Contains("[身份] 名称") && ms.Out.Contains("CSharp-老名"), "(见服务端日志)");
        r.Add("info 打出服务端码", ms.Out.Contains("[身份] 服务端码"), "(见服务端日志)");
        r.Add("info 打出机器码", ms.Out.Contains("[身份] 机器码"), "(见服务端日志)");

        // 3) 改名 → 新连接应收到新名称
        ms.SendCmd("name CSharp-新名");
        await Task.Delay(900);
        using (var p2 = await Probe.ConnectAsync("127.0.0.1", 21408, "OS"))
        {
            var name2 = await p2.WaitAsync(ZincXManagerShared.Network.Protocol.ServerName, 6000);
            r.Add("改名后新连接收到 2001 = CSharp-新名", name2 == "CSharp-新名", name2 ?? "没收到");
        }

        // 4) 落盘:config.ini 里 name 已更新(ZXMS 还开着这个文件,要共享读)
        string cfg = "";
        using (var fs = new FileStream(Path.Combine(dir, "config.ini"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var sr = new StreamReader(fs))
        {
            cfg = sr.ReadToEnd();
        }
        r.Add("config.ini 里写入了新名称", cfg.Contains("name=CSharp-新名"), cfg.Split('\n').FirstOrDefault(l => l.StartsWith("name=")) ?? "没有 name 行");
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 8:身份码(机器码 + 服务端码) =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "8 身份码:机器码 + 服务端码" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "ident"));
    var cfgPath = Path.Combine(dir, "config.ini");
    try
    {
        string ReadCfg()
        {
            using var fs = new FileStream(cfgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }

        var ini = new Dictionary<string, string>
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0",
            ["name"] = "CSharp-身份服", ["czport"] = "21409",
        };
        string code1;
        using (var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, ini))
        {
            r.Add("ZXMS 监听 21409", ms.WaitPort(21409));
            await Task.Delay(900);
            var cfg1 = ReadCfg();
            var m = System.Text.RegularExpressions.Regex.Match(cfg1, "servercode=([0-9a-f]{32})");
            r.Add("首次启动生成 32 位服务端码", m.Success, m.Success ? m.Groups[1].Value : cfg1);
            code1 = m.Success ? m.Groups[1].Value : "";

            r.Add("机器码是 64 位十六进制",
                ZincXManagerShared.Account.MachineCode.Value.Length == 64 &&
                ZincXManagerShared.Account.MachineCode.Value.All(Uri.IsHexDigit),
                ZincXManagerShared.Account.MachineCode.Value);

            // 主板序列号占位串判定:每条单独计数,失败时打印输入值与期望/实际
            // 期望 true = 判为出厂占位/无效值(不参与机器码区分);false = 当真序列号放行
            var serialCases = new (string? Input, bool Expect, string Label)[]
            {
                (null, true, "null 判为占位"),
                ("", true, "空串判为占位"),
                ("   ", true, "纯空白判为占位"),
                ("To Be Filled By O.E.M.", true, "OEM 占位串判为占位"),
                ("to be filled by o.e.m.", true, "OEM 占位串小写判为占位"),
                ("Default string", true, "Default string 判为占位"),
                ("Default String", true, "Default String 首字母大写判为占位"),
                ("None", true, "None 判为占位"),
                ("N/A", true, "N/A 判为占位"),
                ("Unknown", true, "Unknown 判为占位"),
                ("System Serial Number", true, "System Serial Number 判为占位"),
                ("0123456789", true, "0123456789 判为占位"),
                ("00000000", true, "8 个 0 判为占位"),
                ("0000000000000000", true, "16 个 0 判为占位"),
                ("REAL-SERIAL-123", false, "真实序列号放行"),
                ("  REAL-SERIAL-123  ", false, "前后带空白的真实序列号放行(Trim 后判定)"),
                ("220606220502185", false, "本机真实主板号放行"),
            };
            foreach (var item in serialCases)
            {
                var actual = ZincXManagerShared.Account.MachineCode.IsPlaceholderSerial(item.Input);
                r.Add(item.Label, actual == item.Expect,
                    $"输入「{(item.Input is null ? "<null>" : item.Input)}」期望 {item.Expect} 实际 {actual}");
            }

            // 缓存生效:Value 是 _cached ??= Build(),连续两次必须是同一个串
            r.Add("机器码连续两次取相同(缓存生效)",
                ZincXManagerShared.Account.MachineCode.Value == ZincXManagerShared.Account.MachineCode.Value,
                ZincXManagerShared.Account.MachineCode.Value);

            ms.SendCmd("info");
            await Task.Delay(800);
            r.Add("info 里的服务端码与 config 一致", code1.Length > 0 && ms.Out.Contains(code1), code1);
        }

        // 重启:服务端码必须保持不变(否则官方那里会被判身份不一致)
        // 注意这里不能再传 ini —— 传了会把带 servercode 的 config.ini 覆盖掉
        using (var ms2 = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null))
        {
            r.Add("重启后仍监听 21409", ms2.WaitPort(21409));
            await Task.Delay(900);
            var cfg2 = ReadCfg();
            var m2 = System.Text.RegularExpressions.Regex.Match(cfg2, "servercode=([0-9a-f]{32})");
            r.Add("重启后服务端码不变", m2.Success && m2.Groups[1].Value == code1, m2.Success ? m2.Groups[1].Value : "没有 servercode");
        }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 9:AOT 交付包冒烟 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "9 AOT 交付包冒烟" };
    results.Add(r);
    var pack = Path.Combine(Ws, "_aot", "pack");
    var aotOs = Path.Combine(pack, "1-官方服务端 ZXMOS");
    var aotMs = Path.Combine(pack, "2-子服务端 ZXMS");
    var aotCli = Path.Combine(pack, "3-客户端 ZXMC");
    var aotLic = Path.Combine(pack, "4-许可证工具 ZXMTL");
    var publish = Path.GetFullPath(Path.Combine(DebugMs, "..", "..", "..", "..", "publish"));

    static string? ReadProductVersion(string path)
    {
        var version = File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).ProductVersion : null;
        return string.IsNullOrWhiteSpace(version) ? null : version;
    }

    try
    {
        foreach (var (publishFolder, packFolder, executable) in new[]
        {
            ("ZXMOS-win-x64", aotOs, "ZincXManagerOServer.exe"),
            ("ZXMS-win-x64", aotMs, "ZincXManagerServer.exe"),
            ("ZXMC-win-x64", aotCli, "ZincXManagerClient.exe"),
            ("ZXMTL-win-x64", aotLic, "ZincXManagerLicTool.exe"),
            ("Tests-win-x64", Path.Combine(pack, "5-全量测试 ZincXManagerTests"), "ZincXManagerTests.exe"),
        })
        {
            var packVersion = ReadProductVersion(Path.Combine(packFolder, executable));
            var publishVersion = ReadProductVersion(Path.Combine(publish, publishFolder, executable));
            var versions = $"pack：{packVersion ?? "缺失"}；publish：{publishVersion ?? "缺失"}。";
            if (packVersion is null || publishVersion is null)
                throw new InvalidOperationException($"{executable} 缺少文件或版本。{versions}补齐产物后重跑套件 9。");
            if (!string.Equals(packVersion, publishVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"{executable} 版本不一致。{versions}从 publish 同步到 pack 后重跑套件 9。");
            r.Add($"{executable} 版本一致", true, versions);
        }

        // 先清掉上次跑剩的客户端 / 服务端:它们会占着单实例互斥和端口
        foreach (var proc in Process.GetProcessesByName("ZincXManagerClient").Concat(Process.GetProcessesByName("ZincXManagerOServer")))
        {
            try { proc.Kill(true); } catch { }
        }
        foreach (var proc in Process.GetProcessesByName("ZincXManagerClient").Concat(Process.GetProcessesByName("ZincXManagerOServer")))
        {
            try { proc.WaitForExit(3000); } catch { }
        }

        r.Add("AOT 包四个目录都在",
            Directory.Exists(aotOs) && Directory.Exists(aotMs) && Directory.Exists(aotCli) && Directory.Exists(aotLic));
        // ZXMS 是「单文件 exe + lib\ 引用库」：插件编译要的框架程序集从 lib\ 取，
        // 根目录只该留契约程序集一份 dll（它在 ExcludeFromSingleFile 里，必须挨着 exe）。
        var serverExeExists = File.Exists(Path.Combine(aotMs, "ZincXManagerServer.exe"));
        var serverRootDlls = Directory.GetFiles(aotMs, "*.dll", SearchOption.TopDirectoryOnly);
        var contractAtRoot = serverRootDlls.Length == 1
            && string.Equals(Path.GetFileName(serverRootDlls[0]), "ZincXManagerShared.dll", StringComparison.OrdinalIgnoreCase);
        var serverLibPath = Path.Combine(aotMs, "lib");
        var serverLibDllCount = Directory.Exists(serverLibPath)
            ? Directory.GetFiles(serverLibPath, "*.dll", SearchOption.TopDirectoryOnly).Length
            : 0;
        // 实测 179（2026-11-29，单文件 + 精简 lib / r2r 镜像已剔），按 175 留版本间余量。
        const int minServerLibDllCount = 175;
        r.Add("子服务端是单文件 exe + lib 引用库",
            serverExeExists && contractAtRoot && serverLibDllCount >= minServerLibDllCount,
            $"主 exe：{(serverExeExists ? "存在" : "缺失")}；顶层 DLL：{serverRootDlls.Length}（只该有契约程序集）；" +
            $"lib DLL：{serverLibDllCount}（至少 {minServerLibDllCount}）");

        // 客户端带 2~3 个原生渲染库(SkiaSharp 之类)是正常的,其余端必须是干净单文件
        foreach (var (name, p, allowDll) in new[]
        {
            ("官方服务端", aotOs, 0), ("客户端", aotCli, 3), ("许可证工具", aotLic, 0),
        })
        {
            var exe = Directory.GetFiles(p, "*.exe").FirstOrDefault();
            var dllCount = Directory.GetFiles(p, "*.dll", SearchOption.TopDirectoryOnly).Length;
            var exeMb = exe is null ? 0 : new FileInfo(exe).Length / 1024.0 / 1024.0;
            r.Add(name + " 是单文件 exe", exe is not null && exeMb > 2.0 && dllCount <= allowDll,
                exe is null ? "没有 exe" : $"{exeMb:F1} MB / dll {dllCount} 个");
        }

        // ---- AOT ZXMS:复制出来跑,别污染交付包 ----
        var msDir = Svc.PrepareBin(aotMs, Path.Combine(Ws, "_zxt", "aot-ms"));
        using (var ms = Svc.Start(Path.Combine(msDir, "ZincXManagerServer.exe"), msDir, new Dictionary<string, string>
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0",
            ["name"] = "CSharp-AOT子服", ["czport"] = "21410",
        }))
        {
            var up = ms.WaitPort(21410);
            r.Add("AOT 版 ZXMS 能起来并监听", up);
            if (up)
            {
                using var probe = await Probe.ConnectAsync("127.0.0.1", 21410, "OS");
                var name = await probe.WaitAsync(ZincXManagerShared.Network.Protocol.ServerName, 6000);
                r.Add("AOT 版 ZXMS 下发 2001", name == "CSharp-AOT子服", name ?? "没收到");
                r.Add("AOT 版 ZXMS 能注册账号", await probe.RegisterAsync("aotplayer", "pw123456", TestMachine.Hex("MACH-AOT")), probe.LastAck ?? "");
            }
        }

        // ---- AOT ZXMOS:没证必须退出 code=2 ----
        var osDir = Svc.PrepareBin(aotOs, Path.Combine(Ws, "_zxt", "aot-os"));
        if (File.Exists(Path.Combine(osDir, "official.lic"))) { File.Delete(Path.Combine(osDir, "official.lic")); }
        var osProc = Svc.Start(Path.Combine(osDir, "ZincXManagerOServer.exe"), osDir, new Dictionary<string, string>
        {
            ["port"] = "21411", ["name"] = "CSharp-AOT官方",
        });
        var exited = osProc.Proc.WaitForExit(20000);
        r.Add("AOT 版 ZXMOS 无证退出", exited);
        r.Add("AOT 版 ZXMOS 退出码 2", osProc.Proc.HasExited && osProc.Proc.ExitCode == 2,
            osProc.Proc.HasExited ? osProc.Proc.ExitCode.ToString() : "?");
        osProc.Dispose();

        // ---- AOT 客户端:要能起来并出窗口 ----
        var cliDir = Svc.PrepareBin(aotCli, Path.Combine(Ws, "_zxt", "aot-cli"));
        File.WriteAllLines(Path.Combine(cliDir, "config.ini"), new[]
        {
            "oobe=1", "mode=OS", "czip=127.0.0.1", "czport=21410", "glass=1",
        }, new UTF8Encoding(false));
        var cliPsi = new ProcessStartInfo(Path.Combine(cliDir, "ZincXManagerClient.exe"))
        {
            WorkingDirectory = cliDir, UseShellExecute = false, CreateNoWindow = false,
        };
        // 跳过单实例互斥:AOT 与 Debug 两个客户端要同时起
        cliPsi.Environment["ZXM_NO_SINGLE_INSTANCE"] = "1";
        using var cli = Process.Start(cliPsi)!;
        var gotWindow = false;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (cli.HasExited) { break; }
            cli.Refresh();
            if (!string.IsNullOrWhiteSpace(cli.MainWindowTitle)) { gotWindow = true; break; }
        }
        r.Add("AOT 版客户端起得来并出窗口", gotWindow && !cli.HasExited,
            cli.HasExited ? "进程退出了" : (gotWindow ? cli.MainWindowTitle : "20 秒没窗口"));
        try { if (!cli.HasExited) { cli.Kill(true); } } catch { }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 10:MSI 校验 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "10 MSI 安装 / 卸载" };
    results.Add(r);
    try
    {
        var outDir = Path.Combine(Ws, "_installer", "out");
        var msi = Directory.Exists(outDir)
            ? Directory.GetFiles(outDir, "*.msi").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
            : null;
        r.Add("找到最新的 MSI", msi is not null, msi is null ? "没有 msi" : Path.GetFileName(msi));
        if (msi is not null)
        {
            var mb = new FileInfo(msi).Length / 1024.0 / 1024.0;
            r.Add("MSI 体积正常(>10MB)", mb > 10, $"{mb:F1} MB");

            // 数字签名
            try
            {
                var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(msi);
                r.Add("MSI 带数字签名", cert is not null, cert?.Subject ?? "");
            }
            catch (Exception e)
            {
                r.Add("MSI 带数字签名", false, e.Message);
            }

            // Windows Installer 服务能不能用 —— 起不来就跳过安装步骤(环境限制,不算失败)
            var msiRunning = false;
            try
            {
                using var sc = new System.ServiceProcess.ServiceController("msiserver");
                msiRunning = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
            }
            catch { }

            // 这个 MSI 是 per-machine(ALLUSERS=1):非管理员装会以 1603 + Error 1925 失败,
            // 那是权限问题不是包坏了,所以同样按环境跳过,别让它冒充回归失败
            var isAdmin = false;
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                isAdmin = new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { }

            if (!msiRunning || !isAdmin)
            {
                r.Note(msiRunning
                    ? "当前会话不是管理员 → per-machine MSI 安装/卸载跳过(会以 1603/Error 1925 失败)"
                    : "msiserver 已停止 → 安装/卸载流程跳过(需要管理员启动 Windows Installer 服务)");
                r.Add("安装流程可跳过而不判失败", true, msiRunning ? "本机非管理员会话" : "本机 msiserver 未运行");
            }
            else
            {
                var installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ZincXManager");
                if (Directory.Exists(installDir)) { try { Directory.Delete(installDir, true); } catch { } }

                var psi = new ProcessStartInfo("msiexec.exe", $"/i \"{msi}\" /qn /norestart")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                };
                using (var p = Process.Start(psi)!)
                {
                    p.WaitForExit(180000);
                    r.Add("静默安装返回码 0", p.ExitCode == 0, "exit=" + p.ExitCode);
                }

                r.Add("装到了 Program Files\\ZincXManager", Directory.Exists(installDir));
                if (Directory.Exists(installDir))
                {
                    var files = Directory.GetFiles(installDir);
                    r.Add("客户端 exe 在", files.Any(f => f.EndsWith("ZincXManagerClient.exe", StringComparison.OrdinalIgnoreCase)));
                    r.Add("说明.txt 在", files.Any(f => f.EndsWith("说明.txt", StringComparison.OrdinalIgnoreCase)));
                    r.Add("dll 齐全(>=3 个)", files.Count(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) >= 3,
                        files.Count(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) + " 个");
                }

                var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    "Programs", "ZincXManager 客户端.lnk");
                r.Add("开始菜单快捷方式在", File.Exists(startMenu));

                // 卸载
                using (var p = Process.Start(new ProcessStartInfo("msiexec.exe", $"/x \"{msi}\" /qn /norestart")
                { UseShellExecute = false, CreateNoWindow = true })!)
                {
                    p.WaitForExit(180000);
                    r.Add("静默卸载返回码 0", p.ExitCode == 0, "exit=" + p.ExitCode);
                }
                r.Add("卸载后安装目录已清空", !Directory.Exists(installDir));
                r.Add("卸载后开始菜单快捷方式已删", !File.Exists(startMenu));
            }
        }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}


// ================= 套件 11:GUI 注入(起客户端 → 注入注册/登录 → 进主界面) =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "11 GUI 注入(客户端交互)" };
    results.Add(r);
    var dir = Svc.PrepareBin(DebugMs, Path.Combine(Ws, "_zxt", "gui"));
    var cliDir = Svc.PrepareBin(
        @"E:\report\ZincXManager\ZincXManagerClient\bin\Debug\net10.0",
        Path.Combine(Ws, "_zxt", "gui-cli"));
    Process? cli = null;
    try
    {
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0",
            ["name"] = "CSharp-GUI服", ["czport"] = "21412",
        });
        r.Add("ZXMS 监听 21412", ms.WaitPort(21412));

        File.WriteAllLines(Path.Combine(cliDir, "config.ini"), new[]
        {
            "oobe=0", "mode=OS", "czip=127.0.0.1", "czport=21412", "glass=1",
        }, new UTF8Encoding(false));

        var guiPsi = new ProcessStartInfo(Path.Combine(cliDir, "ZincXManagerClient.exe"))
        {
            WorkingDirectory = cliDir, UseShellExecute = false,
        };
        // 同上:跳过单实例互斥
        guiPsi.Environment["ZXM_NO_SINGLE_INSTANCE"] = "1";
        cli = Process.Start(guiPsi)!;

        // 等窗口出来(标题非空)
        var ready = false;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (cli.HasExited) { break; }
            cli.Refresh();
            if (!string.IsNullOrWhiteSpace(cli.MainWindowTitle)) { ready = true; break; }
        }
        r.Add("客户端出窗口", ready, cli.HasExited ? "进程退出了" : (ready ? cli.MainWindowTitle : "20 秒没窗口"));

        if (ready)
        {
            var h = Win32.MainWindowOf(cli.Id);
            r.Add("拿到窗口句柄", h != IntPtr.Zero);
            Win32.PlaceWindow(h, 400, 200, 760, 520);
            // 刚摆完的第一帧 GetWindowRect 可能还是 0x0,等它变成有效值再算断言
            var sized = Win32.WaitRect(h, 10000, out var wx, out var wy, out var ww, out var wh);
            r.Add("窗口可摆放(注入基准)", sized, ww + "x" + wh);

            Console.WriteLine("     [注入] 窗口 " + ww + "x" + wh + " @(" + wx + "," + wy + ") 标题=" + cli.MainWindowTitle);

            // 注入能力:点击落点必须在窗口矩形内,键盘注入后窗口不能崩
            var clickOk = false;
            for (var i = 0; i < 10 && !clickOk; i++)
            {
                clickOk = Win32.ClickIn(h, 0.49, 0.37);
                if (!clickOk) { await Task.Delay(200); }
            }

            await Task.Delay(300);
            Win32.TypeTo(h, "guiuser");
            await Task.Delay(200);
            r.Add("鼠标点击能落到登录窗内(后台消息,不动真实鼠标)", clickOk);
            r.Add("键盘注入后窗口还活着", !cli.HasExited);
            r.Note("完整 GUI 登录流程(点按钮/进主界面)受窗口焦点影响不稳定,只在这里验\"注入通道\",交互本身由 DSH 手测覆盖");

            // 服务端发一条,看客户端日志有没有收到(证明注入的那个客户端确实连在服上)
            ms.SendCmd("msg notice text GUI注入公告 这条是注入测试");
            await Task.Delay(2500);
            // 日志现在落在 logs/MLog 下,要递归找
            var cliLogDir = Path.Combine(cliDir, "logs");
            var log = "";
            if (Directory.Exists(cliLogDir))
            {
                var f = Directory.GetFiles(cliLogDir, "*.log", SearchOption.AllDirectories)
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(x => x.LastWriteTime)
                    .FirstOrDefault();
                if (f is not null)
                {
                    using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    log = sr.ReadToEnd();
                }
            }
            r.Add("注入进去的主界面能收到公告", log.Contains("收到公告") || log.Contains("GUI注入公告"), "(见客户端日志)");
        }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
    finally
    {
        try { if (cli is not null && !cli.HasExited) { cli.Kill(true); } } catch { }
    }
}


// ================= 套件 12:官网 / 文档站点自检 =================
if (SuiteFilter.Want()) {
    var r = new SuiteResult { Name = "12 官网链接与资源" };
    results.Add(r);
    try
    {
        // 2026-11-30 起站点根是 ZXMWeb(纯静态);旧的 tech.php/arch.php/seq.php 三个口令页已下线
        var site = Path.Combine(@"E:\report\ZincXManager", "ZXMWeb");
        r.Add("ZXMWeb 目录存在", Directory.Exists(site), site);
        if (Directory.Exists(site))
        {
            // 清单 10 个: 教程三篇随 VitePress 迁进 arch/guide/(原 guide-01 认识与安装→install、
            // guide-02 客户端使用手册→client、guide-03 子服务端部署手册→server,文件名与标题都换了);
            // 更新日志两页仍由站点自建(changelog.html 列表 / changelog-detail.html?tag= 详情),
            // 数据由 assets/js/changelog.js 运行时从 GitHub Releases 拉。
            var pages = new[] { "index.html", "download.html", "changelog.html", "help.html", "zxmm.html", "changelog-detail.html", "404.html", "arch/guide/install.html", "arch/guide/client.html", "arch/guide/server.html" };
            var missing = pages.Where(p => !File.Exists(Path.Combine(site, p))).ToList();
            r.Add("主要页面都在 (" + pages.Length + " 个)", missing.Count == 0, missing.Count == 0 ? "" : "缺:" + string.Join(",", missing));

            // 检查每页引用的本地资源是否存在,以及站内 .html 链接是否有对应文件
            var badAssets = new List<string>();
            var deadLinks = new List<string>();
            foreach (var page in pages.Where(p => File.Exists(Path.Combine(site, p))))
            {
                var html = File.ReadAllText(Path.Combine(site, page));
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(html, "(?:href|src)=\"([^\"#?]+)\"")
                )
                {
                    var rel = m.Groups[1].Value.Trim();
                    if (rel.Length == 0) { continue; }
                    if (rel.StartsWith("http://") || rel.StartsWith("https://") || rel.StartsWith("mailto:") || rel.StartsWith("data:") || rel.StartsWith("#")) { continue; }
                    // 站点挂在域名根,以 / 开头的引用按站点根解析;否则按本页所在目录
                    var relPath = rel.TrimStart('/').Replace("/", Path.DirectorySeparatorChar.ToString());
                    var target = Path.Combine(site, relPath);
                    // /arch/ 这类目录地址指向目录下的 index.html,不能按缺文件算
                    if (Directory.Exists(target)) { target = Path.Combine(target, "index.html"); }
                    if (!File.Exists(target))
                    {
                        if (rel.EndsWith(".html")) { deadLinks.Add(page + " → " + rel); }
                        else { badAssets.Add(page + " → " + rel); }
                    }
                }
            }
            r.Add("引用的静态资源都在", badAssets.Count == 0, badAssets.Count == 0 ? "" : string.Join(" | ", badAssets.Take(5)));
            r.Add("站内页面链接没有死链", deadLinks.Count == 0, deadLinks.Count == 0 ? "" : string.Join(" | ", deadLinks.Take(5)));

            // 旧技术文档整条线已下线:文件名与导航/页脚里的入口都不许再出现
            var legacyHits = new List<string>();
            foreach (var page in pages.Where(p => File.Exists(Path.Combine(site, p))))
            {
                var html = File.ReadAllText(Path.Combine(site, page));
                foreach (var token in new[] { "tech.php", "arch.php", "seq.php", ">技术文档<" })
                {
                    if (html.Contains(token)) { legacyHits.Add(page + "→" + token); }
                }
            }
            r.Add("旧技术文档引用已清除", legacyHits.Count == 0, legacyHits.Count == 0 ? "" : string.Join(" | ", legacyHits.Take(5)));
            r.Add("旧口令页与 tech 目录不在站点里", !File.Exists(Path.Combine(site, "auth.php")) && !File.Exists(Path.Combine(site, "login.php")) && !Directory.Exists(Path.Combine(site, "tech")) && !File.Exists(Path.Combine(site, "tech.php")) && !File.Exists(Path.Combine(site, "arch.php")) && !File.Exists(Path.Combine(site, "seq.php")));

            // 文档中心是通往新架构文档的唯一入口
            var entryPages = pages.Where(p => File.Exists(Path.Combine(site, p)) && File.ReadAllText(Path.Combine(site, p)).Contains("arch/index.html")).ToList();
            r.Add("新架构文档只有 help.html 一个入口", entryPages.Count == 1 && entryPages[0] == "help.html", string.Join(",", entryPages));

            // 架构文档必须按挂载路径 /arch/ 构建:用 ./ 相对基址的产物在子目录下客户端路由会落到 404 页
            var archDir = Path.Combine(site, "arch");
            var archIndex = Path.Combine(archDir, "index.html");
            var archHtml = File.Exists(archIndex) ? File.ReadAllText(archIndex) : "";
            r.Add("架构文档按 /arch/ 绝对路径构建", archHtml.Contains("href=\"/arch/") && !archHtml.Contains("href=\"./assets/"), archHtml.Length == 0 ? "缺 arch/index.html" : "");
            // arch 正拆成三份，页面名会变，不锁具体章节。
            r.Add("架构文档入口存在且非空", File.Exists(archIndex) && archHtml.Length > 0);

            // 首页应有的关键内容
            var idx = File.ReadAllText(Path.Combine(site, "index.html"));
            r.Add("首页含 ZincXManager 标题", idx.Contains("ZincXManager") || idx.Contains("ZincAdmin"));
            r.Add("首页有下载入口", idx.Contains("download.html"));
            r.Add("首页有更新日志入口", idx.Contains("changelog.html"));
        }
    }
    catch (Exception ex)
    {
        r.Fatal = ex.Message;
    }
}

// ================= 套件 13:ZXMM 专用通道链路 =================
if (SuiteFilter.Want()) {
    results.Add(await ZincXManagerTests.ZxmmChain.RunAsync(Ws, DebugMs));
}

// ================= 套件 14:更新与镜像(解析 / 注入开窗) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.UpdateSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 15:官方账号绑定 + 621 在线同意 + 改绑 =================
if (SuiteFilter.Want()) {
    results.Add(await ZincXManagerTests.OfficialBindChain.RunAsync(Ws, DebugMs, DebugOs));
}

// ================= 套件 16:白名单表 + 持久登录表(存储单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.StoreSuite.RunAsync(results, Ws);
}

// ================= 套件 17:好友功能(编解码 + 好友档 + 聊天档,纯存储单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.FriendSuite.RunAsync(results, Ws);
}

// ================= 套件 18:限速器(令牌桶,纯内存单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.RateLimitSuite.RunAsync(results);
}

// ================= 套件 19:登录失败封禁(真起 ZXMS 用错密码连试) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.LoginThrottleSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 20:密码密文(随机盐 + 迭代,纯内存单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PasswordSuite.RunAsync(results);
}

// ================= 套件 21:局域网地址上报(6032/6033 + 6021 第五段,真起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.ClientIpSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 22:强制更新(forceupdate / minversion + 634 踢线,真起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.ForceUpdateSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 23:聊天频道号一致(510 第四段 + 好友私聊真收发,真起 ZXMOS/ZXMS/聊天宿主) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.ChatChannelSuite.RunAsync(results, Ws, DebugMs, DebugOs, DebugChat);
}

// ================= 套件 24:绑定上限(bindmax 配置 + 超限拦截 + 解绑列表,真起 ZXMS + 假 ZXMM) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.BindLimitSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 25:管理员界面(等级判定,纯函数) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.AdminNavSuite.RunAsync(results);
}

// ================= 套件 26:多服数据分离共享层(协议号 / 分区路径 / AsyncLocal) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.DataSeparationSuite.RunAsync(results);
}

// ================= 套件 27:多服数据分离端到端(起真 ZXMS,走 6070/6071/6072/6073 + 配置键) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.DataSeparationLiveSuite.RunAsync(results);
}

// ================= 套件 28:net close 的查找 / 断开 / 已离线判定(进程内,不起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.NetCloseSuite.RunAsync(results);
}

// ================= 套件 29:控制台(连接表 / RCON 客户端 / 选路 / 命令日志,进程内,不起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.ConsoleSuite.RunAsync(results);
}

// ================= 套件 30:模块系统(装配 / 开关 / 关闭即不加载,真起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.ModuleSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 31:插件包来源(zip / 目录 / 限额,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginSourceSuite.RunAsync(results);
}

// ================= 套件 32:插件运行时(装配上下文 / 宿主 / 日志 / 撤销,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginSuite.RunAsync(results);
}

// ================= 套件 33:插件门禁(八道门 + 版本范围,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginGateSuite.RunAsync(results);
}

// ================= 套件 34:依赖图(拓扑序 + 拒收,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.DependencyGraphSuite.RunAsync(results);
}

// ================= 套件 35:插件编译(限额 / 引用集 / 诊断文案 / 缓存,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginCompilerSuite.RunAsync(results);
}

// ================= 套件 36:插件注入测试(边界与敌意输入,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginFuzzSuite.RunAsync(results);
}

// ================= 套件 37:decl 契约(四条规则 + 注入产物,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.DeclContractSuite.RunAsync(results);
}

// ================= 套件 38:插件注册表(发现 + 启动顺序 + 停止,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginRegistrySuite.RunAsync(results);
}

// ================= 套件 39:插件生成器(服务包装 / 跨插件代理 / 依赖通道,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.GeneratorSuite.RunAsync(results);
}

// ================= 套件 40:配置文件写面(只改值 / 元数据 / 拒写,纯进程内单测) =================
if (SuiteFilter.Want()) {
    ZincXManagerTests.ZFileMapSuite.RunAsync(results);
}

// ================= 套件 41:管理账号免登录(记录规则 + 同机校验 + 真起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.AutoLoginSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 42:插件死循环扫描(whole / enter 两档,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginDeadLoopSuite.RunAsync(results);
}

// ================= 套件 43:机器码注册限制(每机账号上限 / 空值补值 / 换机占额,真起 ZXMS) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.MachineQuotaSuite.RunAsync(results, Ws, DebugMs);
}

// ================= 套件 44:配置项按分组写入(新键落位 / 旧键不搬 / 拒写不变,纯进程内单测) =================
if (SuiteFilter.Want()) {
    ZincXManagerTests.ZFileGroupSuite.RunAsync(results);
}

// ================= 套件 45:ZFile 跨进程锁(config.ini 排队 / 日志不加锁 / 超时放弃,纯进程内单测) =================
if (SuiteFilter.Want()) {
    ZincXManagerTests.ZFileLockSuite.RunAsync(results);
}

// ================= 套件 46:插件缺陷回归(跨文件契约 / 配置标记 / 残留账目 / 引用集,纯进程内单测) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.PluginDefectSuite.RunAsync(results);
}

// ================= 套件 47:ZFile 锁探针(真起 4 进程并发写 / 写读撕裂 / 外部进程持锁,进程外探针) =================
if (SuiteFilter.Want()) {
    ZincXManagerTests.ZFileLockProbeSuite.RunAsync(results);
}

// ================= 套件 48:ZFile 写入语义探针(段位边界 / 替换保真 / 编码 / 拒写,纯进程内单测) =================
if (SuiteFilter.Want()) {
    ZincXManagerTests.ZFileProbeSuite.RunAsync(results);
}

// ================= 套件 49:设备身份(兜底来源 / 可信名单 / 热更新 / 旧数据兼容 / 转发剥离) =================
if (SuiteFilter.Want()) {
    await ZincXManagerTests.DeviceIdentitySuite.RunAsync(results, Ws, DebugMs);
}

// ================= 汇总 =================
Console.WriteLine();
Console.WriteLine("================= 总表 =================");
// 子集运行时在表头标注,避免有人把 --only 的结果当成全量
if (SuiteFilter.IsSubset) { Console.WriteLine(SuiteFilter.SubsetLabel); }
var totalPass = 0; var totalFail = 0;
foreach (var r in results)
{
    Console.WriteLine(r.Name.PadRight(44) + " 通过 " + r.Pass + " / 失败 " + r.Fail);
    foreach (var c in r.Checks) { Console.WriteLine(c.ToString()); }
    foreach (var n in r.Notes) { Console.WriteLine("  [环境] " + n); }
    if (r.Fatal is not null) { Console.WriteLine("  [致命] " + r.Fatal); }
    totalPass += r.Pass; totalFail += r.Fail;
}
Console.WriteLine();
Console.WriteLine("合计:通过 " + totalPass + " / 失败 " + totalFail + "   套件 " + results.Count);
return totalFail == 0 ? 0 : 1;

/// <summary>按套件序号过滤执行(--only 31 / --only 31,32)。
/// 编号 = 套件块在 Program.cs 里出现的顺序,每个块产出一条 SuiteResult,因此也等于 results 的加入顺序;
/// 新增套件块要同步改 TotalSuites,否则 --only 会把它当成越界。</summary>
internal static class SuiteFilter
{
    /// <summary>套件总数(与 Program.cs 里的套件块数量一致)。</summary>
    public const int TotalSuites = 49;

    private static HashSet<int>? _only;   // 选中的套件编号;null = 全跑
    private static int _cursor;           // 当前套件块序号,每调用一次 Want 前进一格

    /// <summary>是否子集运行。</summary>
    public static bool IsSubset => _only is not null;

    /// <summary>子集运行时的表头标注,例:（子集:第 31 套件）。</summary>
    public static string SubsetLabel => _only is null ? string.Empty : "（子集：第 " + string.Join(",", _only.Order()) + " 套件）";

    /// <summary>解析 --only 参数;支持 --only N、--only=N 与重复给出(累积);空值或越界打印原因并返回 false,由调用方退出 2。</summary>
    public static bool Init(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            string? raw = null;
            if (string.Equals(token, "--only", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.WriteLine("--only 后面要跟套件序号,例:--only 31,32");
                    return false;
                }
                raw = args[i + 1];
                i++;
            }
            else if (token.StartsWith("--only=", StringComparison.OrdinalIgnoreCase))
            {
                raw = token.Substring("--only=".Length);
            }
            else
            {
                continue;
            }

            var selected = new HashSet<int>();
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!int.TryParse(part, out var no) || no < 1 || no > TotalSuites)
                {
                    Console.WriteLine("没有第 " + part + " 个套件，现有 1.." + TotalSuites);
                    return false;
                }
                selected.Add(no);
            }
            if (selected.Count == 0)
            {
                Console.WriteLine("没有选到套件，现有 1.." + TotalSuites);
                return false;
            }
            if (_only is null) _only = new HashSet<int>();
            _only.UnionWith(selected);   // 累积,不再整体替换:重复 --only 不再静默丢弃前一个
        }
        return true;
    }

    /// <summary>当前套件块是否要执行;不管执不执行都推进序号,保证后面的编号不串位。</summary>
    public static bool Want()
    {
        _cursor++;
        return _only is null || _only.Contains(_cursor);
    }
}
