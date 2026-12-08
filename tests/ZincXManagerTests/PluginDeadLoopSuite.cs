using System; // StringComparison
using System.Collections.Generic; // List
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // DeadLoopMode、PluginDeadLoopScan、PluginPackageView、PluginPackageFile
using ZxmsProgram = global::ZincXManagerServer.Program; // 配置缺省值与死循环档位解析

namespace ZincXManagerTests;

/// <summary>
/// 套件 42:插件死循环扫描的两档口径(纯进程内单测,不起服务端)。
///
/// <para>扫描范围由 config.ini 的 <c>plugin.deadloop</c> 决定,缺项与非法值都必须落在
/// <c>whole</c>:漏判的代价是插件把服务端主线程锁死,误判的代价只是拦下一个插件。
/// 这里把四个容易改坏的点各锁一条:</para>
/// <list type="bullet">
/// <item>缺省值:代码定义的缺省必须是 <c>whole</c>,扫描器静态档位也必须初始为全文扫。</item>
/// <item>缺项:config 里没这行时按 <c>whole</c>。</item>
/// <item>非法值:写 <c>xyz</c> 按 <c>whole</c>,且必须真的映射到全文扫,不能降级成只扫 Enter。</item>
/// <item>两档差异:同一份把死循环藏在私有方法里的源码,<c>whole</c> 判得出、<c>enter</c> 判不出。</item>
/// </list>
/// </summary>
public static class PluginDeadLoopSuite
{
    /// <summary>夹具里的插件 id,只用于命中说明末尾的放行提示。</summary>
    private const string PluginId = "demo";

    /// <summary>死循环藏在私有方法里:enter 档看不进私有方法,whole 档一眼看到。</summary>
    private const string PrivateLoopCode = """
public sealed class Demo : ZincXManager.PluginApi.IZxmPlugin
{
    public void Enter(ZincXManager.PluginApi.IPluginContext ctx) => Spin();

    private void Spin()
    {
        while (true) { }
    }
}
""";

    /// <summary>死循环写在 Enter 里:两档都判得出,只是文案不同。</summary>
    private const string EntryLoopCode = """
public sealed class Demo : ZincXManager.PluginApi.IZxmPlugin
{
    public void Enter(ZincXManager.PluginApi.IPluginContext ctx)
    {
        while (true) { }
    }
}
""";

    /// <summary>死循环在独立线程体里:两档都不该判成死循环。</summary>
    private const string ThreadLoopCode = """
public sealed class Demo : ZincXManager.PluginApi.IZxmPlugin
{
    public void Enter(ZincXManager.PluginApi.IPluginContext ctx)
    {
        var worker = new System.Threading.Thread(() => { while (true) { } });
        worker.IsBackground = true;
        worker.Start();
    }
}
""";

    /// <summary>一个循环都没有的干净插件。</summary>
    private const string CleanCode = """
public sealed class Demo : ZincXManager.PluginApi.IZxmPlugin
{
    public void Enter(ZincXManager.PluginApi.IPluginContext ctx) { }
}
""";

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "42 插件死循环扫描(whole / enter 两档)" };
        results.Add(r);

        // 档位是静态量,其它套件的门禁用例也会读它,跑完必须还原
        DeadLoopMode originalMode = PluginDeadLoopScan.Mode;
        try
        {
            ScopeDefaults(r);
            TwoModeDifference(r);
            EntryLoopBothModes(r);
            ThreadBodyNotFlagged(r);
            FileFilter(r);
        }
        finally
        {
            PluginDeadLoopScan.Mode = originalMode;
        }

        return Task.CompletedTask;
    }

    /// <summary>一、缺省值与兜底:缺项、非法值都必须落在 whole。</summary>
    private static void ScopeDefaults(SuiteResult r)
    {
        string specDefault = ZxmsProgram.ConfigDefault("plugin.deadloop");
        r.Add("D1 config.ini 缺省值是 whole", specDefault == "whole",
            "期望 plugin.deadloop 缺省 = whole;实际 " + Show(specDefault));

        r.Add("D2 扫描器初始档位是全文扫", PluginDeadLoopScan.Mode == DeadLoopMode.WholeFile,
            "期望初始 Mode = WholeFile;实际 " + PluginDeadLoopScan.Mode);

        string absent = ZxmsProgram.ResolveDeadloopScope("");
        r.Add("D3 缺项(空串)按 whole", absent == "whole", "期望 whole;实际 " + Show(absent));

        string blank = ZxmsProgram.ResolveDeadloopScope("   ");
        r.Add("D4 只有空白也按 whole", blank == "whole", "期望 whole;实际 " + Show(blank));

        // 这条是重点:今天改的就是非法值兜底方向,以后谁把它改回 enter 这里立刻红
        string illegal = ZxmsProgram.ResolveDeadloopScope("xyz");
        r.Add("D5 非法值 xyz 按 whole,不降级成 enter", illegal == "whole", "期望 whole;实际 " + Show(illegal));

        DeadLoopMode illegalMode = ZxmsProgram.DeadloopModeOf(illegal);
        r.Add("D6 非法值 xyz 真的映射到全文扫", illegalMode == DeadLoopMode.WholeFile,
            "期望 WholeFile;实际 " + illegalMode);

        string truncated = ZxmsProgram.ResolveDeadloopScope("whol");
        r.Add("D7 半截值 whol 不猜成 enter", truncated == "whole", "期望 whole;实际 " + Show(truncated));

        string enter = ZxmsProgram.ResolveDeadloopScope("enter");
        r.Add("D8 enter 仍然生效(宽松档没被删掉)", enter == "enter" && ZxmsProgram.DeadloopModeOf(enter) == DeadLoopMode.EnterOnly,
            "期望 enter + EnterOnly;实际 " + Show(enter) + " + " + ZxmsProgram.DeadloopModeOf(enter));

        string upper = ZxmsProgram.ResolveDeadloopScope(" ENTER ");
        r.Add("D9 大小写与首尾空白归一成 enter", upper == "enter", "期望 enter;实际 " + Show(upper));

        string upperWhole = ZxmsProgram.ResolveDeadloopScope(" Whole ");
        r.Add("D10 大小写与首尾空白归一成 whole", upperWhole == "whole", "期望 whole;实际 " + Show(upperWhole));
    }

    /// <summary>二、两档行为差异:同一份私有方法死循环,whole 判得出、enter 判不出。</summary>
    private static void TwoModeDifference(SuiteResult r)
    {
        PluginDeadLoopScan.Mode = DeadLoopMode.WholeFile;
        string? whole = Scan(PrivateLoopCode);

        r.Add("W1 私有方法里的死循环被 whole 判出", whole is not null, "期望命中;实际 " + Show(whole));
        r.Add("W2 命中说明点名私有方法 Spin", whole?.Contains("Spin", StringComparison.Ordinal) == true,
            "期望说明里带 Spin;实际 " + Show(whole));
        r.Add("W3 命中说明带循环形态与放行提示",
            whole?.Contains("while (true)", StringComparison.Ordinal) == true &&
            whole?.Contains("plugins enable demo -f", StringComparison.Ordinal) == true,
            "期望带 while (true) 与 plugins enable demo -f;实际 " + Show(whole));

        PluginDeadLoopScan.Mode = DeadLoopMode.EnterOnly;
        string? enter = Scan(PrivateLoopCode);

        r.Add("E1 同一份源码在 enter 档判不出", enter is null, "期望不命中;实际 " + Show(enter));
    }

    /// <summary>三、Enter 方法体里的死循环:两档都判得出,但文案必须区分档位。</summary>
    private static void EntryLoopBothModes(SuiteResult r)
    {
        PluginDeadLoopScan.Mode = DeadLoopMode.WholeFile;
        string? whole = Scan(EntryLoopCode);

        r.Add("W4 Enter 里的死循环被 whole 判出", whole is not null, "期望命中;实际 " + Show(whole));
        r.Add("W5 whole 文案指向主线程锁死", whole?.Contains("不在独立线程里", StringComparison.Ordinal) == true,
            "期望说明里有「不在独立线程里」;实际 " + Show(whole));

        PluginDeadLoopScan.Mode = DeadLoopMode.EnterOnly;
        string? enter = Scan(EntryLoopCode);

        r.Add("E2 Enter 里的死循环被 enter 判出", enter is not null, "期望命中;实际 " + Show(enter));
        r.Add("E3 enter 文案指向 Enter 主线程", enter?.Contains("Enter 在主线程跑", StringComparison.Ordinal) == true,
            "期望说明里有「Enter 在主线程跑」;实际 " + Show(enter));
    }

    /// <summary>四、独立线程体里的死循环:两档都不能判成死循环。</summary>
    private static void ThreadBodyNotFlagged(SuiteResult r)
    {
        PluginDeadLoopScan.Mode = DeadLoopMode.WholeFile;
        string? whole = Scan(ThreadLoopCode);
        r.Add("W6 独立线程体不被 whole 误判", whole is null, "期望不命中;实际 " + Show(whole));

        PluginDeadLoopScan.Mode = DeadLoopMode.EnterOnly;
        string? enter = Scan(ThreadLoopCode);
        r.Add("E4 独立线程体不被 enter 误判", enter is null, "期望不命中;实际 " + Show(enter));

        PluginDeadLoopScan.Mode = DeadLoopMode.WholeFile;
        string? clean = Scan(CleanCode);
        r.Add("W7 无循环的插件不命中", clean is null, "期望不命中;实际 " + Show(clean));
    }

    /// <summary>五、只看 .cs 且有内容:别的文件与空文件不参与扫描。</summary>
    private static void FileFilter(SuiteResult r)
    {
        PluginDeadLoopScan.Mode = DeadLoopMode.WholeFile;

        string? notCs = PluginDeadLoopScan.Scan(View("Notes.txt", "while (true) { }"), PluginId);
        r.Add("W8 非 .cs 文件不参与扫描", notCs is null, "期望不命中;实际 " + Show(notCs));

        string? emptyCs = PluginDeadLoopScan.Scan(View("Empty.cs", ""), PluginId);
        r.Add("W9 空的 .cs 不参与扫描", emptyCs is null, "期望不命中;实际 " + Show(emptyCs));
    }

    /// <summary>按当前档位扫一份源码。</summary>
    private static string? Scan(string code) => PluginDeadLoopScan.Scan(View("Demo.cs", code), PluginId);

    /// <summary>包一份只含单个源码文件的插件视图。</summary>
    private static PluginPackageView View(string path, string code)
        => new PluginPackageView
        {
            ManifestPath = "plugin.json",
            ManifestText = "{}",
            Files = new[] { new PluginPackageFile(path, code.Length, code) },
        };

    /// <summary>把可能为 null 的字符串转成可读文本,便于失败时看到实际值。</summary>
    private static string Show(string? value) => value is null ? "(null)" : "「" + value + "」";
}
