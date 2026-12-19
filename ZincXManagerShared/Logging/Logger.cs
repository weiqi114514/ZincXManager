using System;  // 基础类型 / 常用静态方法
using System.Collections.Generic;  // 泛型集合
using System.IO;  // 文件与目录读写
using System.Runtime.CompilerServices;  // CallerFilePath:拿到调用方所在的类
using System.Threading;  // 线程名/编号,日志里标出是哪条线程
using ZincXManagerShared.FileIO;  // 共享库

namespace ZincXManagerShared.Logging;

/// <summary>全局控制台输出的排版方式。</summary>
public enum LogLayout
{
    /// <summary>0:内容不换行,直接跟在前缀后面。</summary>
    Inline = 0,

    /// <summary>1:第一行只放日志信息(等级/时间/类/线程),内容从第二行开始。</summary>
    NewLine = 1,
}

/// <summary>
/// 全局日志器。派生类可自定义实例日志的标签与输出目标。
/// 输出目标:
///   1. 控制台(Console.WriteLine,可用 <see cref="EchoToConsole"/> 关闭,适配 GUI 宿主);
///   2. 全局日志文件 <see cref="ZFile.logF"/>(由宿主在启动时 FileOperate 打开);
///   3. 任意数量的额外输出目标(见 <see cref="AddSink"/>)。
/// 日志等级门槛:低于 <see cref="SetLevel"/> 设置等级的日志不输出。
/// </summary>
public class Logger
{
    private static readonly object _lock = new();
    private static readonly List<ILogger> _sinks = new();

    // 日志等级门槛:低于此等级不输出(默认 Debug = 全部输出)
    private static LogLevel _minLevel = LogLevel.Debug;

    // 防止 sink 内部再次调用 Logger.Log 造成无限递归
    [ThreadStatic] private static bool _inSink;

    /// <summary>是否同时输出到控制台。GUI 宿主可以设为 false。</summary>
    internal static bool EchoToConsole { get; set; } = true;

    /// <summary>设置日志等级门槛。</summary>
    internal static void SetLevel(LogLevel level)
    {
        lock (_lock) _minLevel = level;
    }

    /// <summary>获取当前日志等级门槛。</summary>
    internal static LogLevel GetLevel()
    {
        lock (_lock) return _minLevel;
    }

    /// <summary>注册一个额外输出目标(重复注册同一实例会被忽略)。</summary>
    internal static void AddSink(ILogger sink)
    {
        if (sink == null) return;
        lock (_lock)
        {
            if (!_sinks.Contains(sink)) _sinks.Add(sink);
        }
    }

    /// <summary>注销输出目标。</summary>
    internal static void RemoveSink(ILogger sink)
    {
        if (sink == null) return;
        lock (_lock) _sinks.Remove(sink);
    }

    /// <summary>取等级名。</summary>
    internal static string GetName(LogLevel level) => level.GetName();

    /// <summary>
    /// 日志目录。为 null 时依次取:环境变量 <c>ZXM_LOG_DIR</c> → 可执行文件目录下的 <c>logs</c> 子目录。
    /// 相对路径按可执行文件所在目录解析;目录的创建由 ZFile 打开日志文件时完成。
    /// </summary>
    internal static string? LogDirectory { get; set; }

    /// <summary>
    /// 解析日志目录路径(只解析、不创建,创建交给 ZFile)。
    /// 优先级:参数 <paramref name="directory"/> &gt; <see cref="LogDirectory"/> &gt; 环境变量 <c>ZXM_LOG_DIR</c> &gt; 可执行文件目录下的 <c>logs</c>。
    /// </summary>
    internal static string ResolveLogDirectory(string? directory = null)
    {
        var dir = directory;
        if (string.IsNullOrWhiteSpace(dir)) dir = LogDirectory;
        if (string.IsNullOrWhiteSpace(dir)) dir = Environment.GetEnvironmentVariable("ZXM_LOG_DIR");
        if (string.IsNullOrWhiteSpace(dir)) dir = "logs";

        return ResolveDirectory(dir);
    }

    /// <summary>
    /// 把日志目录锚成绝对路径:相对路径一律锚在可执行文件所在目录,与进程当前目录无关。
    /// 抽出来给 <see cref="ClientLog"/> / <see cref="CommandLog"/> 共用,三棵日志树才会落在同一处。
    /// </summary>
    internal static string ResolveDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) directory = "logs";

        return Path.IsPathRooted(directory) ? directory : Path.Combine(AppContext.BaseDirectory, directory);
    }

    /// <summary>
    /// 按端类型前缀生成日志文件名(已含目录),例如 <c>DefaultLogFileName("ZXMS")</c> →
    /// <c>D:\ZXM\logs\ZXMS2026-10-06_14-10-50.log</c>。
    /// </summary>
    internal static string DefaultLogFileName(string prefix, string? directory = null)
        => Path.Combine(ResolveLogDirectory(directory), $"{prefix}{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");

    /// <summary>按端类型前缀打开全局日志文件;父目录不存在时由 ZFile 的 rwNFC 自动创建。</summary>
    internal static bool OpenDefaultLogFile(string prefix, out string fileName, string? directory = null)
    {
        fileName = DefaultLogFileName(prefix, directory);
        return ZFile.logF.FileOperate(fileName, "rwNFC");
    }

    /// <summary>解析等级名。</summary>
    internal static bool TryParseLevel(string? text, out LogLevel level) => LogLevelExtensions.TryParse(text, out level);

    /// <summary>写一条日志。调用方不用传任何额外参数 —— 类名与线程标签在这里自动取。
    /// 控制台默认另起一行显示多行内容；文件始终只写一行。</summary>
    internal static void Log(LogLevel level, string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0)
        => EmitCore(null, level, message, layout, callerFile, callerLine);

    /// <summary>写一条实例日志；低于门槛时返回 false。</summary>
    private protected bool Emit(LogLevel level, string message, LogLayout layout, string callerFile, int callerLine)
        => EmitCore(this, level, message, layout, callerFile, callerLine);

    /// <summary>实例日志的附加标签。</summary>
    private protected virtual string? Tag => null;

    /// <summary>输出实例日志到控制台。</summary>
    private protected virtual void WriteConsoleLine(string line) => Console.WriteLine(line);

    /// <summary>输出实例日志到文件。</summary>
    private protected virtual void WriteFileLine(string line) => ZFile.logF.WriteFileTxt(line, true);

    private static bool EmitCore(Logger? self, LogLevel level, string message, LogLayout layout,
        string callerFile, int callerLine)
    {
        ILogger[] sinks;
        lock (_lock)
        {
            if (level < _minLevel) return false;
            sinks = _sinks.Count == 0 ? Array.Empty<ILogger>() : _sinks.ToArray();
        }

        // 形如 [Info] [14:30:00] [Program/Main] 消息；只有时分秒，跨夜后时间会跳回 00:00:00
        var tag = self?.Tag;
        var tagPrefix = string.IsNullOrEmpty(tag) ? string.Empty : tag + " ";
        var prefix = $"[{level.GetName()}] [{DateTime.Now:HH:mm:ss}] [{ClassOf(callerFile)}/{ThreadOf()}] {tagPrefix}";
        message ??= string.Empty;
        var line = LogLine.Single(prefix + message);

        // 锁外做实际 I/O:Logger 与 ZFile 各自持锁,错开可以彻底避免互锁
        if (self is null)
        {
            // 控制台命令依赖多行排版；只在磁盘日志压平。
            if (EchoToConsole)
            {
                bool breakBefore = layout == LogLayout.NewLine &&
                    message.Contains('\n') && !message.StartsWith('\n') && !message.StartsWith('\r');
                Console.WriteLine(prefix + (breakBefore ? Environment.NewLine : string.Empty) + message);
            }
            ZFile.logF.WriteFileTxt(line, true);
        }
        else
        {
            if (EchoToConsole) self.WriteConsoleLine(line);
            self.WriteFileLine(line);
        }

        if (sinks.Length == 0 || _inSink) return true;

        var sinkMessage = self is null ? message : LogLine.Single(message);
        _inSink = true;
        try
        {
            foreach (var sink in sinks)
            {
                try
                {
                    sink.Log(level, sinkMessage);
                }
                catch
                {
                    // 单个输出目标出错不影响其它目标,也不影响主流程
                }
            }
        }
        finally
        {
            _inSink = false;
        }

        return true;
    }

    /// <summary>调用方文件名 → 类名(Program.cs → Program;App.axaml.cs → App)。</summary>
    private static string ClassOf(string callerFile)
    {
        if (string.IsNullOrEmpty(callerFile)) return "?";
        var name = Path.GetFileNameWithoutExtension(callerFile);
        if (name.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
        return string.IsNullOrEmpty(name) ? "?" : name;
    }

    /// <summary>当前线程标签:起过名字用名字(主线程统一叫 Main),没名字用 T+线程号。</summary>
    private static string ThreadOf()
    {
        var thread = Thread.CurrentThread;
        var name = thread.Name;
        return string.IsNullOrEmpty(name) ? "T" + thread.ManagedThreadId : name;
    }
}
