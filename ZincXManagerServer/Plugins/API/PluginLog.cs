using System; // 提供 DateTime、异常与字符串比较
using System.Collections.Concurrent; // 提供 ConcurrentDictionary
using System.IO; // 提供 Path、Directory、File
using System.Runtime.CompilerServices; // 提供调用方属性
using System.Text; // 提供 UTF8Encoding
using System.Threading; // 提供 Volatile
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel、LogLayout、LogLine。

namespace ZincXManager.PluginApi;

/// <summary>按插件 ID 写入独立文件的日志器。</summary>
public sealed class PluginLog : Logger
{
    private static readonly ConcurrentDictionary<string, FileSlot> _files = new(StringComparer.Ordinal);
    private static readonly UTF8Encoding _utf8 = new(false);
    private readonly FileSlot _file;
    private readonly string _tag;

    /// <summary>绑定插件 ID，不创建目录。</summary>
    public PluginLog(string pluginId)
    {
        PluginStorage.ValidateId(pluginId);
        PluginId = pluginId;
        _tag = $"[{PluginId}]";
        LogDirectory = ResolveLogDirectory(Path.Combine("logs", "plg", PluginId));
        _file = _files.GetOrAdd(PluginId, _ => new FileSlot(DefaultLogFileName(PluginId + "-", LogDirectory)));
    }

    /// <summary>日志所属的插件 ID。</summary>
    public string PluginId { get; }

    /// <summary>插件日志目录的绝对路径。</summary>
    public new string LogDirectory { get; }

    /// <summary>首次写入成功后返回本进程的日志文件路径。</summary>
    public string? FilePath => Volatile.Read(ref _file.Written) ? _file.Path : null;

    /// <summary>插件日志标签。</summary>
    private protected override string Tag => _tag;

    /// <summary>写一条调试日志。</summary>
    public void Debug(string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Write(LogLevel.Debug, message, layout, callerFile, callerLine);

    /// <summary>写一条跟踪日志。</summary>
    public void Trace(string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Write(LogLevel.Trace, message, layout, callerFile, callerLine);

    /// <summary>写一条信息日志。</summary>
    public void Info(string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Write(LogLevel.Info, message, layout, callerFile, callerLine);

    /// <summary>写一条警告日志。</summary>
    public void Warn(string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Write(LogLevel.Warning, message, layout, callerFile, callerLine);

    /// <summary>写一条错误日志。</summary>
    public void Error(string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Write(LogLevel.Error, message, layout, callerFile, callerLine);

    /// <summary>写一条致命错误日志。</summary>
    public void Fatal(string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Write(LogLevel.Fatal, message, layout, callerFile, callerLine);

    /// <summary>按指定等级写一条日志。</summary>
    public void Write(LogLevel level, string message, LogLayout layout = LogLayout.NewLine,
        [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
        Emit(level, message ?? "(null)", layout, callerFile, callerLine);

    /// <summary>在插件共享锁内追加日志。</summary>
    private protected override void WriteFileLine(string line)
    {
        Exception? failure = null;
        lock (_file)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(_file.Path, line + Environment.NewLine, _utf8);
                Volatile.Write(ref _file.Written, true);
            }
            catch (Exception ex) when (PluginStorage.IsFileException(ex))
            {
                if (!_file.ReportedFailure)
                {
                    _file.ReportedFailure = true;
                    failure = ex;
                }
            }
        }

        // 主日志会调用输出目标，不能持有插件文件锁。
        if (failure is not null)
            Logger.Log(LogLevel.Warning, LogLine.Single($"{_tag} 插件日志写入失败，检查目录权限：{failure.Message}"));
    }

    private sealed class FileSlot(string path)
    {
        public readonly string Path = path;
        public bool Written;
        public bool ReportedFailure;
    }
}
