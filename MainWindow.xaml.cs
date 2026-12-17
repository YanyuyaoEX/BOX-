using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BoxLauncher.Helpers;
using BoxLauncher.Models;
using BoxLauncher.Services;
using Microsoft.Win32;

namespace BoxLauncher;

/// <summary>主窗口：只负责界面展示与把用户操作交给 UpdateService / LicenseService / LauncherService。</summary>
public partial class MainWindow : Window
{
    private readonly bool _smokeMode;
    private readonly ConfigService _config = new();
    private readonly LanzouClient _lanzou = new();
    private readonly UpdateService _update;
    private readonly GitHubUpdateService _github = new();
    private readonly string _ghOwner = "";
    private readonly string _ghRepo = "";
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _userCancelledDownload;
    private bool _startupFlowStarted;

    public MainWindow(bool smokeMode = false)
    {
        _smokeMode = smokeMode;
        InitializeComponent();
        _update = new UpdateService(_lanzou);

        // 解析 config.json 里的 GitHub 仓库（owner/repo）；留空则隐藏相关入口
        var parts = (_config.Current.GitHubRepo ?? "").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (parts.Length == 2)
        {
            _ghOwner = parts[0];
            _ghRepo = parts[1];
            if (_ghRepo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                _ghRepo = _ghRepo.Substring(0, _ghRepo.Length - 4);
        }
        var hasRepo = _ghOwner.Length > 0 && _ghRepo.Length > 0;

        ChkAutoFlow.IsChecked = _config.Current.AutoFlowOnStartup;
        TxtHeaderSub.Text = $"自动更新 · 卡密跟随 · 管理员启动 · 启动器 v{GitHubUpdateService.CurrentVersionText}";
        BtnGitHub.Visibility = hasRepo ? Visibility.Visible : Visibility.Collapsed;
        BtnSelfUpdate.Visibility = hasRepo ? Visibility.Visible : Visibility.Collapsed;

        GitHubUpdateService.CleanupOldBackups();

        Loaded += OnLoaded;
        if (smokeMode) ContentRendered += OnSmokeRendered;

        Closed += (_, _) =>
        {
            try { _cts?.Cancel(); } catch { /* 忽略 */ }
            _lanzou.Dispose();
            _github.Dispose();
        };
    }

    // ───────────────────────────── 启动与窗口事件 ─────────────────────────────

    private void OnSmokeRendered(object? sender, EventArgs e)
    {
        // 冒烟模式：界面渲染完成后把窗口内容离屏渲染成 ui-preview.png 供检查，然后退出，不触发任何网络或启动动作
        try
        {
            if (Content is FrameworkElement root && root.ActualWidth > 0 && root.ActualHeight > 0)
            {
                root.UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(root);
                var w = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX);
                var h = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);
                var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = File.Create(Path.Combine(AppPaths.BaseDir, "ui-preview.png"));
                encoder.Save(fs);
            }
            File.WriteAllText(Path.Combine(AppPaths.BaseDir, "smoke-result.txt"),
                "界面渲染成功：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }
        catch (Exception ex)
        {
            LogService.Error("冒烟渲染失败", ex);
        }
        Close();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_smokeMode || _startupFlowStarted) return;
        _startupFlowStarted = true;

        RefreshLocalCard();

        // 启动器自身更新：后台静默检查，有新版本时弹窗询问，不打断主流程
        if (_config.Current.CheckLauncherUpdateOnStartup && _ghOwner.Length > 0)
            _ = CheckLauncherUpdateAsync(silent: true);

        if (_config.Current.AutoFlowOnStartup)
            await RunStartupFlowAsync();
        else
            SetStatus("就绪。点击“检查更新”获取网盘最新版本。");
    }

    // ───────────────────────────── 启动器自身更新（GitHub Releases） ─────────────────────────────

    private void OnGitHubClick(object sender, RoutedEventArgs e)
    {
        if (_ghOwner.Length == 0) return;
        OpenExternal(GitHubUpdateService.RepoUrl(_ghOwner, _ghRepo), "GitHub 项目页");
    }

    private async void OnSelfUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _ghOwner.Length == 0) return;
        await CheckLauncherUpdateAsync(silent: false);
    }

    /// <summary>检查启动器自身更新；silent=true 时无新版/出错都不打扰用户。</summary>
    private async Task CheckLauncherUpdateAsync(bool silent)
    {
        if (_ghOwner.Length == 0 || _ghRepo.Length == 0) return;

        ReleaseInfo? latest;
        try
        {
            latest = await _github.GetLatestAsync(_ghOwner, _ghRepo, CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogService.Warn("检查启动器更新失败：" + ex.Message);
            if (!silent) SetStatus("检查启动器更新失败：" + FriendlyError.ToMessage(ex));
            return;
        }

        if (latest == null)
        {
            if (!silent) SetStatus("GitHub 仓库还没有发布 Release，暂无启动器更新。");
            return;
        }

        var current = GitHubUpdateService.CurrentVersion;
        if (latest.Version <= current)
        {
            if (!silent) SetStatus($"启动器已是最新版本（v{current.Major}.{current.Minor}.{current.Build}）。");
            return;
        }

        var msg = $"发现启动器新版本 {latest.Tag}（当前 v{GitHubUpdateService.CurrentVersionText}）。";
        if (string.IsNullOrEmpty(latest.AssetUrl))
        {
            if (silent) return;
            var open = MessageBox.Show(this, msg + "\n\n该 Release 没有附带 exe 附件，是否打开发布页手动下载？",
                "BOX启动器更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (open == MessageBoxResult.Yes) OpenExternal(latest.HtmlUrl, "发布页");
            return;
        }

        var confirm = MessageBox.Show(this,
            msg + "\n\n是否现在下载并自动替换、重启启动器？\n（当前 BOX 与卡密文件不受影响）",
            "BOX启动器更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        await InstallLauncherUpdateAsync(latest);
    }

    /// <summary>下载新 exe → 校验 → 替换当前 exe 并重启。</summary>
    private async Task InstallLauncherUpdateAsync(ReleaseInfo latest)
    {
        if (latest.AssetUrl == null) return;

        var tempDir = Path.Combine(AppPaths.TempDir, "launcher-update");
        var tempExe = Path.Combine(tempDir, latest.AssetName ?? "BOX启动器.exe");

        SetBusy(true, downloading: true);
        ProgBar.Value = 0;
        TxtPercent.Text = "准备下载启动器更新…";
        SetStatus($"正在下载启动器 {latest.Tag}…");

        var progress = new Progress<DownloadProgress>(p =>
        {
            if (p.Total is > 0)
            {
                var pct = Math.Min(100d, p.Received * 100d / p.Total.Value);
                ProgBar.Value = pct;
                TxtPercent.Text = $"{pct:0}%    {UpdateService.FormatMb(p.Received)} / {UpdateService.FormatMb(p.Total.Value)}";
            }
            else
            {
                TxtPercent.Text = $"已下载 {UpdateService.FormatMb(p.Received)}";
            }
        });

        try
        {
            Directory.CreateDirectory(tempDir);
            await _github.DownloadAssetAsync(latest.AssetUrl, tempExe, progress, CancellationToken.None);

            var fi = new FileInfo(tempExe);
            if (!fi.Exists || fi.Length == 0) throw new LauncherException("下载的启动器文件为空，请稍后重试。");
            if (!LooksLikeExe(tempExe)) throw new LauncherException("下载的启动器文件不是有效的可执行文件，已丢弃。");

            SetStatus($"启动器 {latest.Tag} 下载完成，正在替换并重启…");
            SetBusy(false);
            GitHubUpdateService.ReplaceAndRestart(tempExe);

            // 新进程已起来，关闭当前旧进程
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            SetBusy(false);
            LogService.Error("安装启动器更新失败", ex);
            MessageBox.Show(this,
                "更新启动器失败：" + FriendlyError.ToMessage(ex) + "\n\n可打开 GitHub 发布页手动下载后覆盖本文件。",
                "BOX启动器更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            SetStatus("更新启动器失败，已保留当前版本。");
        }
    }

    private static bool LooksLikeExe(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private void OpenExternal(string url, string what)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Error($"打开{what}失败", ex);
            SetStatus($"打开{what}失败：" + FriendlyError.ToMessage(ex));
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { /* 忽略 */ }
    }

    private void OnMinClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnAutoFlowChanged(object sender, RoutedEventArgs e)
    {
        _config.Current.AutoFlowOnStartup = ChkAutoFlow.IsChecked == true;
        _config.Save();
    }

    // ───────────────────────────── 界面状态辅助 ─────────────────────────────

    private Brush Res(string key) => (Brush)FindResource(key);

    private void SetStatus(string text) => TxtStatus.Text = text;

    private void SetBusy(bool busy, bool downloading = false)
    {
        _busy = busy;
        BtnCheck.IsEnabled = !busy;
        BtnLaunch.IsEnabled = !busy;
        BtnImport.IsEnabled = !busy;
        BtnOpenDownload.IsEnabled = !busy;
        BtnOpenPage.IsEnabled = !busy;

        var vis = downloading ? Visibility.Visible : Visibility.Collapsed;
        BtnCancel.Visibility = vis;
        ProgBar.Visibility = vis;
        TxtPercent.Visibility = vis;
        if (!downloading)
        {
            ProgBar.Value = 0;
            TxtPercent.Text = "";
        }
    }

    private void RefreshLocalCard()
    {
        var local = VersionService.GetCurrentLocal(AppPaths.DownloadDir);
        if (local == null)
        {
            TxtLocalName.Text = "未找到";
            TxtLocalSub.Text = "download 目录中还没有 BOX 主程序";
            DotLocal.Fill = Res("DotIdleBrush");
            return;
        }

        TxtLocalName.Text = local.FileName;
        var hasLic = LicenseService.HasLicFor(local.ExePath);
        if (hasLic)
        {
            TxtLocalSub.Text = $"卡密已就绪 · 版本日期 {local.Date:yyyy-MM-dd}";
            DotLocal.Fill = Res("SuccessBrush");
        }
        else
        {
            TxtLocalSub.Text = "未找到同名卡密（.lic），可点击“手动导入卡密”";
            DotLocal.Fill = Res("WarnBrush");
        }
    }

    private void RefreshRemoteCard(RemoteFile? remote)
    {
        if (remote == null)
        {
            TxtRemoteName.Text = "未检查";
            TxtRemoteSub.Text = "点击“检查更新”获取网盘最新版";
            DotRemote.Fill = Res("DotIdleBrush");
            return;
        }

        TxtRemoteName.Text = remote.Name;
        var sub = new List<string>();
        if (!string.IsNullOrEmpty(remote.Size)) sub.Add(remote.Size);
        if (!string.IsNullOrEmpty(remote.TimeText)) sub.Add(remote.TimeText);
        if (remote.HasValidDate) sub.Add("版本日期 " + remote.Date.ToString("yyyy-MM-dd"));
        TxtRemoteSub.Text = sub.Count > 0 ? string.Join(" · ", sub) : "已获取云端版本";
        DotRemote.Fill = Res("AccentBrush");
    }

    // ───────────────────────────── 启动自动流程 ─────────────────────────────

    /// <summary>启动时的自动流程：读取设置 → 自动检查更新 → 有新版则下载并迁移卡密 → 启动最新版。</summary>
    private async Task RunStartupFlowAsync()
    {
        SetStatus("启动流程：正在检查网盘更新…");
        await RunCheckFlowAsync(autoFlow: true);

        if (_userCancelledDownload)
        {
            SetStatus("已取消下载，未自动启动 BOX。");
            return;
        }

        var local = VersionService.GetCurrentLocal(AppPaths.DownloadDir);
        if (local == null)
        {
            SetStatus("启动流程结束：download 目录中没有可启动的 BOX 主程序，请点击“打开下载页”手动下载。");
            return;
        }

        await Task.Delay(300);
        await LaunchBoxAsync();
    }

    // ───────────────────────────── 检查更新与下载 ─────────────────────────────

    private async void OnCheckClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await RunCheckFlowAsync(autoFlow: false);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        SetStatus("正在取消下载…");
    }

    private async Task RunCheckFlowAsync(bool autoFlow)
    {
        _userCancelledDownload = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SetBusy(true);
        SetStatus(autoFlow ? "启动流程：正在检查网盘更新…" : "正在检查网盘版本…");

        var result = await _update.CheckAsync(_config.Current, ct);

        // 记录最近一次成功检查到的云端版本
        if (result.Remote != null && (result.State == CheckState.UpToDate || result.State == CheckState.NewerAvailable || result.State == CheckState.OlderNeedsConfirm))
        {
            _config.Current.LastCheckTime = DateTime.Now;
            _config.Current.LastRemoteVersion = result.Remote.Name;
            _config.Save();
        }

        switch (result.State)
        {
            case CheckState.Cancelled:
                SetBusy(false);
                SetStatus(result.Message);
                return;

            case CheckState.Failed:
                SetBusy(false);
                RefreshLocalCard();
                SetStatus($"检查更新失败：{result.Message} 可点击“打开下载页”手动下载，把 exe 放进 download 目录后即可继续使用卡密迁移和启动功能。");
                return;

            case CheckState.NoRemoteFile:
                SetBusy(false);
                RefreshRemoteCard(null);
                SetStatus(result.Message + " 可点击“打开下载页”手动下载。");
                return;

            case CheckState.UpToDate:
                RefreshRemoteCard(result.Remote);
                RefreshLocalCard();
                SetBusy(false);
                if (LicenseService.RestoreFromDesktopIfMissing(AppPaths.DownloadDir, out var licMsg))
                {
                    RefreshLocalCard();
                    SetStatus(result.Message + " " + licMsg);
                }
                else
                {
                    SetStatus(result.Message);
                }
                return;

            case CheckState.OlderNeedsConfirm:
                RefreshRemoteCard(result.Remote);
                SetBusy(false);
                var confirm = MessageBox.Show(
                    this,
                    $"{result.Message}\n\n是否仍要下载 {result.Remote!.Name} 并用它替换本地版本（相当于回退）？",
                    "BOX启动器 - 需要确认",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    SetStatus($"已跳过：云端版本（{result.Remote!.Name}）早于本地（{result.Local!.FileName}），已保留本地版本。");
                    return;
                }
                await DownloadFlowAsync(result.Remote!, result.Local);
                return;

            case CheckState.NewerAvailable:
                RefreshRemoteCard(result.Remote);
                SetStatus(result.Message);
                await DownloadFlowAsync(result.Remote!, result.Local);
                return;
        }
    }

    /// <summary>下载 + 迁移卡密；进入前应为非忙碌状态。</summary>
    private async Task DownloadFlowAsync(RemoteFile remote, LocalVersion? previous)
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SetBusy(true, downloading: true);
        ProgBar.Value = 0;
        TxtPercent.Text = "准备中…";

        var progress = new Progress<DownloadProgress>(p =>
        {
            if (p.Total is > 0)
            {
                var pct = Math.Min(100d, p.Received * 100d / p.Total.Value);
                ProgBar.Value = pct;
                TxtPercent.Text = $"{pct:0}%    {UpdateService.FormatMb(p.Received)} / {UpdateService.FormatMb(p.Total.Value)}";
            }
            else
            {
                TxtPercent.Text = $"已下载 {UpdateService.FormatMb(p.Received)}";
            }
        });

        var result = await _update.DownloadAndMigrateAsync(remote, previous, progress, SetStatus, ct);

        SetBusy(false);
        RefreshLocalCard();
        RefreshRemoteCard(remote);

        switch (result.State)
        {
            case DownloadState.Success:
                SetStatus(result.Message);
                break;

            case DownloadState.Cancelled:
                _userCancelledDownload = true;
                SetStatus(result.Message);
                break;

            default:
                SetStatus($"下载失败：{result.Message} 可点击“打开下载页”手动下载，下载后把 {remote.Name} 放入 download 目录即可继续使用卡密迁移和启动功能。");
                break;
        }
    }

    // ───────────────────────────── 启动 BOX ─────────────────────────────

    private async void OnLaunchClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await LaunchBoxAsync();
    }

    /// <summary>启动 download 目录中的最新版本；启动器自身普通权限，BOX 通过 runas 提权。</summary>
    private async Task LaunchBoxAsync()
    {
        var local = VersionService.GetCurrentLocal(AppPaths.DownloadDir);
        if (local == null)
        {
            SetStatus("download 目录中还没有 BOX 主程序，请先点击“检查更新”，或手动把 BOX一MMDD.exe 放入 download 目录。");
            return;
        }

        var licMissing = !LicenseService.HasLicFor(local.ExePath);
        SetStatus($"正在以管理员身份启动 {local.FileName}（请在系统弹窗中确认）…");
        await Task.Delay(50); // 先把状态刷新到界面

        var outcome = LauncherService.StartBox(local.ExePath, out var error);
        switch (outcome)
        {
            case LaunchOutcome.Started:
                SetStatus($"已启动 {local.FileName}。"
                          + (licMissing ? $" 提示：未找到 {local.FileName}.lic，BOX 可能会要求重新输入卡密。" : ""));
                break;

            case LaunchOutcome.Cancelled:
                SetStatus("已取消启动。");
                break;

            default:
                SetStatus("启动失败：" + error);
                break;
        }
    }

    // ───────────────────────────── 卡密与目录 ─────────────────────────────

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var local = VersionService.GetCurrentLocal(AppPaths.DownloadDir);
        if (local == null)
        {
            MessageBox.Show(this,
                "download 目录中还没有 BOX 主程序，无法确定卡密文件名。\n请先点击“检查更新”下载 BOX，或把 BOX一MMDD.exe 手动放入 download 目录后再导入卡密。",
                "BOX启动器", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "选择 BOX 卡密文件（.lic）",
            Filter = "卡密文件 (*.lic)|*.lic|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            LicenseService.ImportLic(dlg.FileName, local.ExePath);
            RefreshLocalCard();
            SetStatus($"卡密已导入为 {local.FileName}.lic（仅在本机复制，不会上传任何服务器）。");
        }
        catch (Exception ex)
        {
            LogService.Error("手动导入卡密失败", ex);
            SetStatus("导入卡密失败：" + FriendlyError.ToMessage(ex));
        }
    }

    private void OnOpenDownloadClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DownloadDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.DownloadDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Error("打开下载目录失败", ex);
            SetStatus("打开下载目录失败：" + FriendlyError.ToMessage(ex));
        }
    }

    private void OnOpenPageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_config.Current.FolderUrl) { UseShellExecute = true });
            SetStatus("已用浏览器打开网盘下载页：可手动下载最新版 exe，放入 download 目录后点击“启动 BOX”即可（启动器会自动迁移卡密）。");
        }
        catch (Exception ex)
        {
            LogService.Error("打开下载页失败", ex);
            SetStatus("打开浏览器失败：" + FriendlyError.ToMessage(ex));
        }
    }
}
