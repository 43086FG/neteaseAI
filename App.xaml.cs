using System.Windows;
using LocalAIAgent.Core;
using LocalAIAgent.Core.Mcp;

namespace LocalAIAgent;

public partial class App : Application
{
    public static ConfigStore Config { get; private set; } = null!;
    public static HistoryStore History { get; private set; } = null!;
    public static McpHub Mcp { get; private set; } = null!;
    public static AgentService Agent { get; private set; } = null!;

    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--selftest"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunSelfTestAsync();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("未处理异常：{0}", args.Exception);
            MessageBox.Show(args.Exception.Message, "本地 AI 工作台", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        try
        {
            Config = new ConfigStore(AppPaths.ConfigPath);
            History = new HistoryStore(AppPaths.HistoryDbPath);
            Mcp = new McpHub(AppPaths.McpConfigPath);
            Agent = new AgentService(Config, History, Mcp);
            Agent.Initialize();
        }
        catch (Exception ex)
        {
            MessageBox.Show("初始化失败：" + ex.Message, "本地 AI 工作台", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _window = new MainWindow();
        MainWindow = _window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _window.Show();
        _ = StartMcpAsync();
    }

    private async Task StartMcpAsync()
    {
        try
        {
            await Mcp.StartAsync();
            Log.Info("MCP 初始化完成：{0} 个服务", Mcp.Status().Count);
        }
        catch (Exception ex)
        {
            Log.Error("MCP 初始化失败：{0}", ex);
        }
    }

    private async Task RunSelfTestAsync()
    {
        var code = 1;
        try
        {
            code = await SelfTest.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Error("自测异常：{0}", ex);
        }
        Shutdown(code);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (Mcp is not null)
            {
                Task.Run(() => Mcp.StopAsync()).Wait(TimeSpan.FromSeconds(20));
            }
        }
        catch (Exception ex)
        {
            Log.Warn("退出时清理 MCP 失败：{0}", ex.Message);
        }
        try
        {
            History?.Dispose();
        }
        catch
        {
            // 忽略
        }
        Log.Info("应用已退出");
        base.OnExit(e);
    }
}
