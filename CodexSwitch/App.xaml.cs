using System;
using System.Threading;
using System.Windows;

namespace CodexSwitch;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(true, @"Local\CodexSwitch.83c68305", out var first);
        if (!first)
        {
            MessageBox.Show("管理器已打开，请从任务栏切回。", "Codex Switch");
            Shutdown();
            return;
        }
        try
        {
            var window = new MainWindow(Profiles.Open());
            window.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show("启动失败：" + error.GetType().Name +
                "。请检查 %LOCALAPPDATA%\\CodexSwitch 中的 profiles.json 及目录权限。原配置不会被覆盖。",
                "Codex Switch", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
