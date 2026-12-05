using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GaleDL.Services;
using GaleDL.Utils;

namespace GaleDL;

public partial class UpdateWindow : Window
{
    private readonly string? _feedUrl;
    private CancellationTokenSource? _cts;
    private AppUpdateInfo? _info;
    private string? _staging;
    private bool _busy;

    public UpdateWindow(string? feedUrl = null)
    {
        InitializeComponent();

        _feedUrl = feedUrl;
        SubtitleText.Text = $"{AppInfo.Name} · 当前版本 {AppInfo.DisplayVersion}";
        CurrentVersionText.Text = AppInfo.DisplayVersion;

        var workArea = SystemParameters.WorkArea;
        MaxHeight = Math.Max(460, workArea.Height - 40);
        if (Height > MaxHeight) Height = MaxHeight;

        Loaded += async (_, _) => await CheckAsync();
        Closing += (_, _) => _cts?.Cancel();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private async void Check_Click(object sender, RoutedEventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        if (_busy) return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        SetBusy(true);
        _info = null;
        _staging = null;
        ActionBtn.Content = "下载并安装";
        ActionBtn.IsEnabled = false;
        LatestVersionText.Text = "—";
        PackageText.Text = "";
        DownloadProgress.Visibility = Visibility.Collapsed;
        DownloadProgress.Value = 0;
        ProgressText.Text = "";
        StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
        StatusText.Text = "正在并发检查多个更新源…";
        NotesText.Text = "正在读取更新公告…";

        try
        {
            var result = await AppUpdateService.CheckAsync(_feedUrl, _cts.Token);
            if (result.Info == null)
            {
                StatusText.Foreground = (Brush)FindResource("DangerBrush");
                StatusText.Text = "检查失败：" + (result.Error ?? "更新源返回内容无法识别");
                return;
            }

            _info = result.Info;
            LatestVersionText.Text = "v" + result.Info.Version;
            PackageText.Text = $"更新包：{result.Info.Label} · {Format.Bytes(result.Info.Size)}";
            NotesText.Text = string.IsNullOrWhiteSpace(result.Info.Notes)
                ? "暂无详细更新说明。"
                : result.Info.Notes.Trim();

            if (!result.HasUpdate)
            {
                StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
                StatusText.Text = "当前已经是最新版本。";
                ActionBtn.Content = "已是最新";
                ActionBtn.IsEnabled = false;
                return;
            }

            var staging = AppUpdateService.GetStagingDir(result.Info.Version);
            if (AppUpdateService.HasReadyPackage(result.Info, staging))
            {
                _staging = staging;
                StatusText.Foreground = (Brush)FindResource("SuccessBrush");
                StatusText.Text = "更新包已经下载并校验完成，可以直接重启安装。";
                ActionBtn.Content = "重启并安装";
                ActionBtn.IsEnabled = true;
            }
            else if (AppUpdateService.HasPartialDownload(staging))
            {
                StatusText.Foreground = (Brush)FindResource("WarnBrush");
                StatusText.Text = "上次下载的更新包还没完成，可以接着下载，不用从头开始。";
                ActionBtn.Content = "继续下载";
                ActionBtn.IsEnabled = true;
            }
            else
            {
                StatusText.Foreground = (Brush)FindResource("AccentTextBrush");
                StatusText.Text = "发现新版本，将按多个镜像分段下载，失败会自动换源。";
                ActionBtn.Content = "下载并安装";
                ActionBtn.IsEnabled = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "检查失败：" + ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _info == null) return;

        if (_staging != null)
        {
            await InstallAsync();
            return;
        }

        await DownloadAsync();
    }

    private async Task DownloadAsync()
    {
        if (_info == null) return;

        var installTarget = GetInstallTarget();
        if (!string.IsNullOrWhiteSpace(installTarget) && !AppUpdateService.CanWriteTarget(installTarget))
        {
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "安装目录不可写：请把 ksu 放到有写入权限的目录后再下载，避免下完无法覆盖。";
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();

        SetBusy(true);
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        ProgressText.Text = "准备下载…";
        StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
        StatusText.Text = "正在下载更新包…";
        ActionBtn.Content = "下载中…";
        ActionBtn.IsEnabled = false;

        var staging = AppUpdateService.GetStagingDir(_info.Version);
        var progress = new Progress<AppUpdateProgress>(p =>
        {
            DownloadProgress.Value = p.Fraction * 100;
            ProgressText.Text = $"{Format.Bytes(p.Received)} / {Format.Bytes(p.Total)} · {Format.Speed(p.BytesPerSecond)}";
            if (p.Total > 0 && p.Received > 0)
                StatusText.Text = $"正在下载更新包…（{p.Attempt}/{p.Attempts}，多镜像分段）";
        });

        try
        {
            await AppUpdateService.DownloadAndStageAsync(_info, staging, progress, _cts.Token);
            _staging = staging;
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            StatusText.Text = "更新包已下载并校验通过，重启后会自动替换旧版本。";
            ProgressText.Text = "下载完成 · 已校验 SHA-256";
            ActionBtn.Content = "重启并安装";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "下载已暂停，未完成的文件已保留。";
            ProgressText.Text = "";
            ActionBtn.Content = AppUpdateService.HasPartialDownload(staging) ? "继续下载" : "下载并安装";
        }
        catch (Exception ex)
        {
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "下载失败：" + ex.Message;
            ProgressText.Text = "";
            ActionBtn.Content = AppUpdateService.HasPartialDownload(staging) ? "继续下载" : "重试下载";
        }
        finally
        {
            SetBusy(false);
            ActionBtn.IsEnabled = _staging != null ||
                ActionBtn.Content?.ToString()?.Contains("下载") == true;
        }
    }

    private static string? GetInstallTarget()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            exe = Path.Combine(AppContext.BaseDirectory, "ksu.exe");
        return Path.GetDirectoryName(exe);
    }

    private async Task InstallAsync()
    {
        if (_staging == null) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            exe = Path.Combine(AppContext.BaseDirectory, "ksu.exe");
        var target = Path.GetDirectoryName(exe);
        if (string.IsNullOrWhiteSpace(target))
        {
            StatusText.Text = "无法确定安装目录。";
            return;
        }

        ActionBtn.IsEnabled = false;
        StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
        StatusText.Text = "正在启动更新助手…";
        try
        {
            await AppUpdateService.LaunchInstallerAsync(Environment.ProcessId, _staging, target, exe);
            if (Application.Current.MainWindow is MainWindow main)
                main.ExitForUpdate();
            else
                Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "启动更新失败：" + ex.Message;
            ActionBtn.IsEnabled = true;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CheckBtn.IsEnabled = !busy;
        if (busy) ActionBtn.IsEnabled = false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
