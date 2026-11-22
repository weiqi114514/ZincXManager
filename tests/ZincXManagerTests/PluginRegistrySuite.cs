using System; // Guid、Environment、StringComparison
using System.Collections.Generic; // List
using System.IO; // Path、Directory、File
using System.Text; // UTF8Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginRegistry、PluginHost、PluginState、PluginStateKind

namespace ZincXManagerTests;

/// <summary>
/// 套件 38:插件注册表。空目录、坏包、依赖顺序、停止、重复启动五组端到端用例。
/// 插件包用临时目录里的真实源码构造，走完整门禁 → 编译 → 装配 → Enter 链路。
/// </summary>
public static class PluginRegistrySuite
{
    private const string MarkerVariable = "ZXM_TEST_MARKER"; // 插件把 Enter/Exit 写进这个文件

    /// <summary>跑一遍，结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "38 插件注册表(发现 + 启动顺序 + 停止)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-registry-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            string marker = Path.Combine(root, "marker.txt");
            Environment.SetEnvironmentVariable(MarkerVariable, marker);

            EmptyRoot(r, Path.Combine(root, "absent"));
            BrokenPackage(r, root);
            DependencyOrder(r, root, marker);
            RepeatedStart(r, root, marker);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
            r.Note("[异常] " + ex);
            r.Add("套件 38 没有异常跑完", false, ex.GetType().Name + "：" + ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MarkerVariable, null);
            try { PluginRegistry.Stop(); } catch (Exception ex) { r.Note("[清理] Stop 抛异常：" + ex.Message); }
            TryDelete(root);
        }

        return Task.CompletedTask;
    }

    /// <summary>① plugins 目录不存在：不抛、不建目录、Host 数为 0。</summary>
    private static void EmptyRoot(SuiteResult r, string pluginRoot)
    {
        bool started;
        try
        {
            started = PluginRegistry.StartAt(pluginRoot);
            r.Add("空目录：StartAt 不抛异常", true, pluginRoot);
        }
        catch (Exception ex)
        {
            r.Add("空目录：StartAt 不抛异常", false, ex.GetType().Name + "：" + ex.Message);
            started = false;
        }

        r.Add("空目录：StartAt 返回 true（按空目录处理成功）", started, "返回 " + started);
        r.Add("空目录：Host 数为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("空目录：不创建目录", !Directory.Exists(pluginRoot), Directory.Exists(pluginRoot) ? "目录被创建了" : "目录仍不存在");
        r.Add("空目录：StartOrder 为空", PluginRegistry.StartOrder.Count == 0, "实际 " + PluginRegistry.StartOrder.Count);

        PluginRegistry.Stop();
        r.Add("空目录：Stop 后 Host 数仍为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
    }

    /// <summary>② 单个坏包（内容是文本不是 zip）：Rejected + E101，且带 id。</summary>
    private static void BrokenPackage(SuiteResult r, string root)
    {
        string pluginRoot = Path.Combine(root, "broken-root");
        Directory.CreateDirectory(pluginRoot);
        File.WriteAllText(Path.Combine(pluginRoot, "broken.zip"), "这不是 zip 包", new UTF8Encoding(false));

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("坏包：StartAt 返回 true（拒绝在包级别而不是启动失败）", started, "返回 " + started);
        r.Add("坏包：Host 数为 0（没有插件进入）", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);

        PluginState? state = FindState("broken");
        r.Add("坏包：States 里有一条 id=broken 的结果", state is not null, state is null ? "没找到" : state.Describe());
        r.Add("坏包：错误码是 E101", state is not null && state.ErrorCode == PluginErrors.PackageBroken, state?.ErrorCode ?? "null");
        r.Add("坏包：状态是 Rejected", state is not null && state.Kind == PluginStateKind.Rejected, state?.Kind.ToString() ?? "null");
        r.Add("坏包：文案是「未通过检查：E101」", state is not null && state.Describe().StartsWith("未通过检查：E101", StringComparison.Ordinal),
            state?.Describe() ?? "null");
        r.Note("[实测] 坏包 " + (state?.Describe() ?? "null") + " / " + (state?.Detail ?? "null"));

        PluginRegistry.Stop();
    }

    /// <summary>③ B requires A：启动顺序 A 先 B；④ Stop 后 Host 为 0 且 Exit 各一次、逆序。</summary>
    private static void DependencyOrder(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "order-root");
        WritePlugin(pluginRoot, "alpha", requires: null);
        WritePlugin(pluginRoot, "beta", requires: """[ { "id": "alpha" } ]""");
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("依赖顺序：StartAt 返回 true", started, "返回 " + started);
        r.Add("依赖顺序：两个插件都运行", PluginRegistry.Hosts.Count == 2, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("依赖顺序：全部 Running",
            AllRunning(), DescribeAll());
        r.Add("依赖顺序：alpha 先于 beta", SequenceIsAlphaFirst(), "实际 " + string.Join(" → ", PluginRegistry.StartOrder));

        List<string> lines = ReadLines(marker);
        int enterAlpha = IndexOf(lines, "enter alpha");
        int enterBeta = IndexOf(lines, "enter beta");
        r.Add("依赖顺序：alpha 的 Enter 先写进标记文件", enterAlpha >= 0 && enterBeta > enterAlpha,
            string.Join(" | ", lines));
        r.Note("[实测] 启动顺序 " + string.Join(" → ", PluginRegistry.StartOrder) + "；标记行 " + string.Join(" | ", lines));

        PluginRegistry.Stop();
        r.Add("停止：Host 数为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("停止：StartOrder 清空", PluginRegistry.StartOrder.Count == 0, "实际 " + PluginRegistry.StartOrder.Count);

        List<string> afterStop = ReadLines(marker);
        r.Add("停止：每个插件 Exit 各调用一次",
            CountOf(afterStop, "exit alpha") == 1 && CountOf(afterStop, "exit beta") == 1,
            string.Join(" | ", afterStop));
        r.Add("停止：逆序退出（beta 先写）", IndexOf(afterStop, "exit beta") < IndexOf(afterStop, "exit alpha"),
            string.Join(" | ", afterStop));
        r.Note("[实测] 停止后标记行 " + string.Join(" | ", afterStop));
    }

    /// <summary>⑤ 重复 Start 不重复加载：第二次返回 false，Host 数与 Enter 次数不变。</summary>
    private static void RepeatedStart(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "again-root");
        WritePlugin(pluginRoot, "alpha", requires: null);
        if (File.Exists(marker)) File.Delete(marker);

        bool first = PluginRegistry.StartAt(pluginRoot);
        r.Add("重复启动：第一次返回 true", first, "返回 " + first);
        r.Add("重复启动：第一次进入 1 个", PluginRegistry.Hosts.Count == 1, "实际 " + PluginRegistry.Hosts.Count);

        bool second = PluginRegistry.StartAt(pluginRoot);
        r.Add("重复启动：第二次返回 false", !second, "返回 " + second);
        r.Add("重复启动：Host 数仍是 1", PluginRegistry.Hosts.Count == 1, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("重复启动：Enter 仍只有 1 次", CountOf(ReadLines(marker), "enter alpha") == 1, string.Join(" | ", ReadLines(marker)));

        PluginRegistry.Stop();
    }

    /// <summary>在根目录下写一个可编译的插件包（清单 + 源码）。</summary>
    private static void WritePlugin(string pluginRoot, string id, string? requires)
    {
        string directory = Path.Combine(pluginRoot, id);
        Directory.CreateDirectory(directory);

        string manifest = $$"""
        {
          "name": "{{id}}",
          "id": "{{id}}",
          "description": "套件 38 的测试插件",
          "zxm": ">=0.0.0",
          "loader": [ 1 ],
          "files": [ { "path": "Plugin.cs" } ]
          {{(requires is null ? string.Empty : ",\n  \"requires\": " + requires)}}
        }
        """;
        File.WriteAllText(Path.Combine(directory, "plugin.json"), manifest, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "Plugin.cs"), PluginSource, new UTF8Encoding(false));
    }

    /// <summary>插件源码：Enter / Exit 各写一行到标记文件，用来数调用次数与顺序。</summary>
    private const string PluginSource = """
    using System;                  // Environment
    using System.IO;               // File
    using ZincXManager.PluginApi;  // IZxmPlugin、IPluginContext、IPluginService

    public sealed class MarkPlugin : IZxmPlugin
    {
        private string _id = string.Empty;

        public IPluginService? Enter(IPluginContext ctx)
        {
            _id = ctx.Self.Id;
            Append("enter " + _id);
            return null;
        }

        public void Exit()
        {
            Append("exit " + _id);
        }

        private static void Append(string line)
        {
            string path = Environment.GetEnvironmentVariable("ZXM_TEST_MARKER") ?? string.Empty;
            if (path.Length > 0)
            {
                File.AppendAllText(path, line + "\n");
            }
        }
    }
    """;

    private static PluginState? FindState(string id)
    {
        foreach (PluginState state in PluginRegistry.States)
        {
            if (string.Equals(state.Id, id, StringComparison.Ordinal)) return state;
        }

        return null;
    }

    private static bool AllRunning()
    {
        if (PluginRegistry.States.Count == 0) return false;
        foreach (PluginState state in PluginRegistry.States)
        {
            if (state.Kind != PluginStateKind.Running) return false;
        }

        return true;
    }

    private static string DescribeAll()
    {
        var parts = new List<string>();
        foreach (PluginState state in PluginRegistry.States)
        {
            parts.Add(state.Id + "=" + state.Describe());
        }

        return parts.Count == 0 ? "没有发现结果" : string.Join(" / ", parts);
    }

    private static bool SequenceIsAlphaFirst()
    {
        IReadOnlyList<string> order = PluginRegistry.StartOrder;
        return order.Count == 2
            && string.Equals(order[0], "alpha", StringComparison.Ordinal)
            && string.Equals(order[1], "beta", StringComparison.Ordinal);
    }

    private static List<string> ReadLines(string path)
    {
        if (!File.Exists(path)) return new List<string>();
        var lines = new List<string>();
        foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
        {
            if (line.Length > 0) lines.Add(line.Trim());
        }

        return lines;
    }

    private static int IndexOf(List<string> lines, string wanted)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (string.Equals(lines[i], wanted, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    private static int CountOf(List<string> lines, string wanted)
    {
        int count = 0;
        foreach (string line in lines)
        {
            if (string.Equals(line, wanted, StringComparison.Ordinal)) count++;
        }

        return count;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 卸载后文件仍被占用的情形不影响结论，忽略
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}
