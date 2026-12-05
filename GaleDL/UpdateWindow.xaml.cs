using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GaleDL.Services;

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
        _staging = null;
        ActionBtn.Content = "下载并安装";
        ActionBtn.IsEnabled = false;
        DownloadProgress.Visibility = Visibility.Collapsed;
        ProgressText.Text = "";
        StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
        StatusText.Text = "正在检查更新…";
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
            NotesText.Text = string.IsNullOrWhiteSpace(result.Info.Notes)
                ? "暂无详细更新说明。"
                : result.Info.Notes.Trim();

            if (result.HasUpdate)
            {
                StatusText.Foreground = (Brush)FindResource("AccentTextBrush");
                StatusText.Text = "发现新版本，可下载后重启覆盖安装。";
                ActionBtn.Content = "下载并安装";
                ActionBtn.IsEnabled = true;
            }
            else
            {
                StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
                StatusText.Text = "当前已经是最新版本。";
                ActionBtn.Content = "已是最新";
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
            if (_info != null && ActionBtn.Content?.ToString() == "已是最新")
                ActionBtn.IsEnabled = false;
        }
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _info == null) return;

        if (_staging != null)
        {
            Install();
            return;
        }

        await DownloadAsync();
    }

    private async Task DownloadAsync()
    {
        if (_info == null) return;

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

        var safeVersion = new string(_info.Version.Where(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_').ToArray());
        if (safeVersion.Length == 0) safeVersion = "unknown";
        var staging = Path.Combine(Path.GetTempPath(), "ksu-update", "v" + safeVersion);
        var progress = new Progress<double>(p =>
        {
            DownloadProgress.Value = p * 100;
            ProgressText.Text = $"已下载 {p:P0}";
        });

        try
        {
            await AppUpdateService.DownloadAndStageAsync(_info, staging, progress, _cts.Token);
            _staging = staging;
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            StatusText.Text = "更新包已下载并校验通过，重启后会自动替换旧版本。";
            ProgressText.Text = "下载完成";
            ActionBtn.Content = "重启并安装";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "下载已取消。";
            ProgressText.Text = "";
            ActionBtn.Content = "下载并安装";
        }
        catch (Exception ex)
        {
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "下载失败：" + ex.Message;
            ProgressText.Text = "";
            ActionBtn.Content = "重试下载";
        }
        finally
        {
            SetBusy(false);
            ActionBtn.IsEnabled = _staging != null || ActionBtn.Content?.ToString()?.Contains("下载") == true;
        }
    }

    private void Install()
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

        try
        {
            AppUpdateService.LaunchInstaller(Environment.ProcessId, _staging, target, exe);
            if (Application.Current.MainWindow is MainWindow main)
                main.ExitForUpdate();
            else
                Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "启动更新失败：" + ex.Message;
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
