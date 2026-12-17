using System.Windows;
using System.Windows.Threading;
using BoxLauncher.Helpers;
using BoxLauncher.Services;

namespace BoxLauncher;

/// <summary>程序入口：初始化目录与日志、挂接全局异常兜底，并处理自检/冒烟参数。</summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppPaths.EnsureCreated();
        LogService.Init();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogService.Error("未处理的后台异常", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogService.Error("未观察的任务异常", args.Exception);
            args.SetObserved();
        };

        var argsList = e.Args ?? Array.Empty<string>();
        var isSelfTest = argsList.Any(a => string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase));
        var isSmoke = argsList.Any(a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase));

        // 自检模式：不开窗口，只跑“解析文件夹 → 取直链 → 下载”链路，结果写入 selftest-result.txt
        if (isSelfTest)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = SelfTest.RunAsync().GetAwaiter().GetResult();
            Shutdown(code);
            return;
        }

        // 冒烟模式：正常创建窗口但不触发自动更新/启动流程，渲染完成后自动退出，用于验证界面可启动
        var window = new MainWindow(smokeMode: isSmoke);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogService.Error("界面线程未处理异常", e.Exception);
        try
        {
            MessageBox.Show(
                "程序遇到意外错误，但已拦截并保持运行：\n" + FriendlyError.ToMessage(e.Exception),
                "BOX启动器", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch
        {
            // 忽略提示框自身的异常，保证程序不退出
        }
        e.Handled = true;
    }
}
