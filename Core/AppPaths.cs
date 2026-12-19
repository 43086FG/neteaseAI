using System.IO;
using System.Text;

namespace LocalAIAgent.Core;

/// <summary>固定数据目录 %APPDATA%\LocalAIAgent；不存在则创建。</summary>
public static class AppPaths
{
    public static string BaseDir { get; }
    public static string DataDir { get; }
    public static string LogDir { get; }
    public static string ConfigPath { get; }
    public static string HistoryDbPath { get; }
    public static string McpConfigPath { get; }

    static AppPaths()
    {
        BaseDir = AppContext.BaseDirectory;
        var env = Environment.GetEnvironmentVariable("AGENT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            DataDir = Path.GetFullPath(env);
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            DataDir = Path.Combine(appData, "LocalAIAgent");
        }

        Directory.CreateDirectory(DataDir);
        LogDir = Path.Combine(DataDir, "logs");
        Directory.CreateDirectory(LogDir);
        ConfigPath = Path.Combine(DataDir, "config.json");
        HistoryDbPath = Path.Combine(DataDir, "history.db");
        McpConfigPath = Path.Combine(BaseDir, "mcp_config.json");

        ImportLegacyData();
    }

    /// <summary>旧版本曾把数据放在桌面 AI-Agent-Data；新目录为空时复制过来。</summary>
    private static void ImportLegacyData()
    {
        try
        {
            if (File.Exists(HistoryDbPath)) return;
            var legacyDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AI-Agent-Data");
            if (!Directory.Exists(legacyDir)) return;
            foreach (var name in new[] { "history.db", "history.db-wal", "history.db-shm", "config.json" })
            {
                var source = Path.Combine(legacyDir, name);
                if (File.Exists(source))
                {
                    File.Copy(source, Path.Combine(DataDir, name), true);
                }
            }
            Log.Info("已从旧数据目录导入：{0}", legacyDir);
        }
        catch (Exception ex)
        {
            Log.Warn("导入旧数据目录失败：{0}", ex.Message);
        }
    }
}

/// <summary>极简文件日志（数据目录 logs\native.log）。</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(AppPaths.LogDir, "native.log");

    public static void Info(string message, params object?[] args) => Write("INFO", message, args);
    public static void Warn(string message, params object?[] args) => Write("WARN", message, args);
    public static void Error(string message, params object?[] args) => Write("ERROR", message, args);

    private static void Write(string level, string message, object?[] args)
    {
        try
        {
            var text = args is { Length: > 0 } ? string.Format(message, args) : message;
            var line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} {1} {2}{3}",
                DateTime.Now, level, text, Environment.NewLine);
            lock (Gate)
            {
                if (new FileInfo(FilePath).Exists && new FileInfo(FilePath).Length > 5 * 1024 * 1024)
                {
                    var bak = FilePath + ".1";
                    File.Copy(FilePath, bak, true);
                    File.WriteAllText(FilePath, string.Empty, Encoding.UTF8);
                }
                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
