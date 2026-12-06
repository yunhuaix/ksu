using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GaleDL.Services;
using GaleDL.Utils;

namespace GaleDL;

public partial class UpdateWindow : Window
{
    private readonly string? _feedUrl;
    private CancellationTokenSource? _cts;
    private AppUpdateInfo? _info;
    private AppPatchInfo? _patch;
    private bool _usePatch;
    private string? _staging;
    private bool _busy;
    private bool _pulseRunning;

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
        _patch = null;
        _usePatch = false;
        _staging = null;
        ModePanel.Visibility = Visibility.Collapsed;
        PatchModeRadio.IsEnabled = false;
        PatchModeRadio.IsChecked = false;
        FullModeRadio.IsChecked = true;
        PatchModeRadio.Content = "补丁包";
        FullModeRadio.Content = "全量包";
        ActionBtn.Content = "下载并安装";
        ActionBtn.IsEnabled = false;
        LatestVersionText.Text = "—";
        PackageText.Text = "";
        StopPulse(false);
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

            _patch = result.Info.PatchFor(AppInfo.Version);
            PatchModeRadio.IsEnabled = _patch != null;
            PatchModeRadio.Content = _patch == null ? "补丁包不可用" : $"补丁包 · {Format.Bytes(_patch.Size)}";
            FullModeRadio.Content = $"全量包 · {Format.Bytes(result.Info.Size)}";
            ModePanel.Visibility = result.HasUpdate ? Visibility.Visible : Visibility.Collapsed;
            if (_patch != null)
            {
                _usePatch = true;
                PatchModeRadio.IsChecked = true;
            }
            else
            {
                _usePatch = false;
                FullModeRadio.IsChecked = true;
            }
            UpdateModeUi();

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
            else if (AppUpdateService.HasPartialDownload(staging) || AppUpdateService.HasPartialPatchDownload(staging))
            {
                StatusText.Foreground = (Brush)FindResource("WarnBrush");
                StatusText.Text = "上次下载的更新包还没完成，可以接着下载，不用从头开始。";
                ActionBtn.Content = "继续下载";
                ActionBtn.IsEnabled = true;
            }
            else
            {
                StatusText.Foreground = (Brush)FindResource("AccentTextBrush");
                StatusText.Text = "发现新版本，正在自动测速并选择最快线路。";
                ActionBtn.Content = "下载并安装";
                ActionBtn.IsEnabled = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StopPulse(DownloadProgress.Value > 0);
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

        var usingPatch = _usePatch && _patch != null;
        if (usingPatch && _patch == null)
        {
            _usePatch = false;
            usingPatch = false;
        }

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
        DownloadProgress.Value = 0;
        ProgressText.Text = "";
        StartPulse();
        StatusText.Foreground = (Brush)FindResource("TextMutedBrush");
        StatusText.Text = "正在准备下载…";
        ActionBtn.Content = "下载中…";
        ActionBtn.IsEnabled = false;

        var staging = AppUpdateService.GetStagingDir(_info.Version);
        var progress = new Progress<AppUpdateProgress>(p =>
        {
            if (!string.IsNullOrWhiteSpace(p.Stage))
            {
                StatusText.Text = p.Stage;
                if (p.Stage.Contains("校验", StringComparison.Ordinal) ||
                    p.Stage.Contains("合并", StringComparison.Ordinal) ||
                    p.Stage.Contains("清理", StringComparison.Ordinal) ||
                    p.Stage.Contains("解压", StringComparison.Ordinal) ||
                    p.Stage.Contains("应用补丁", StringComparison.Ordinal) ||
                    p.Stage.Contains("准备安装", StringComparison.Ordinal))
                {
                    // 校验、合并、解压阶段进度条停在 100%，文字说明当前在做什么。
                    StopPulse(true);
                    DownloadProgress.Value = 100;
                    ProgressText.Text = p.Stage;
                }
                else
                {
                    // 连接、探测、等待首批数据时使用脉冲，不再显示不动的 0%。
                    StartPulse();
                    ProgressText.Text = "";
                }
                return;
            }

            // 首批数据到达前继续脉冲；64 KB 以内不显示 0.0%，避免看起来仍像卡死。
            var firstDataThreshold = Math.Min(64L * 1024, p.Total);
            if (p.Received < firstDataThreshold)
            {
                StartPulse();
                ProgressText.Text = "";
                return;
            }

            // 首批数据到达后切换为百分比、已下载大小和实时速度。
            StopPulse(true);
            DownloadProgress.Value = p.Fraction * 100;
            ProgressText.Text = $"{Format.Bytes(p.Received)} / {Format.Bytes(p.Total)} · 当前 {Format.Speed(p.BytesPerSecond)} · 平均 {Format.Speed(p.AverageBytesPerSecond)}";
            StatusText.Text = usingPatch
                ? $"正在下载补丁包…（{p.Attempt}/{p.Attempts}）"
                : $"正在下载全量包…（{p.Attempt}/{p.Attempts}，多镜像分段）";
        });

        try
        {
            // 让“正在准备下载”先渲染一帧，再进入连接/探测阶段；总耗时只有几十毫秒。
            await Task.Delay(80, _cts.Token);
            if (usingPatch)
                await AppUpdateService.DownloadPatchAndStageAsync(_info, _patch!, staging, progress, _cts.Token);
            else
                await AppUpdateService.DownloadAndStageAsync(_info, staging, progress, _cts.Token);

            _staging = staging;
            StopPulse(true);
            DownloadProgress.Value = 100;
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            StatusText.Text = usingPatch
                ? "补丁已应用并通过校验，重启后会自动替换旧版本。"
                : "全量包已下载并校验通过，重启后会自动替换旧版本。";
            ProgressText.Text = usingPatch ? "补丁应用完成 · 已校验" : "下载完成 · 已校验 SHA-256";
            ActionBtn.Content = "重启并安装";
        }
        catch (OperationCanceledException)
        {
            StopPulse(DownloadProgress.Value > 0);
            StatusText.Text = "下载已暂停，未完成的文件已保留。";
            ProgressText.Text = "";
            ActionBtn.Content = (AppUpdateService.HasPartialDownload(staging) || AppUpdateService.HasPartialPatchDownload(staging)) ? "继续下载" : "下载并安装";
        }
        catch (Exception ex)
        {
            StopPulse(DownloadProgress.Value > 0);
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            if (usingPatch)
            {
                _patch = null;
                _usePatch = false;
                _staging = null;
                PatchModeRadio.IsEnabled = false;
                PatchModeRadio.Content = "补丁不可用";
                FullModeRadio.IsChecked = true;
                StatusText.Text = "补丁应用失败：" + ex.Message + "\n已切换为全量包，点「下载全量包」重试。";
                ActionBtn.Content = "下载全量包";
                ActionBtn.IsEnabled = true;
            }
            else
            {
                StatusText.Text = "下载失败：" + ex.Message;
                ProgressText.Text = "";
                ActionBtn.Content = (AppUpdateService.HasPartialDownload(staging) || AppUpdateService.HasPartialPatchDownload(staging)) ? "继续下载" : "重试下载";
            }
        }
        finally
        {
            SetBusy(false);
            if (usingPatch && _patch == null)
                ActionBtn.IsEnabled = true;
            else
                ActionBtn.IsEnabled = _staging != null ||
                    ActionBtn.Content?.ToString()?.Contains("下载") == true;
        }
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_info == null) return;
        _usePatch = PatchModeRadio.IsChecked == true && _patch != null;
        UpdateModeUi();
    }

    private void UpdateModeUi()
    {
        if (_info == null) return;
        if (_usePatch && _patch != null)
        {
            PackageText.Text = $"已选择：补丁包 · {Format.Bytes(_patch.Size)}";
            ModeHint.Text = $"补丁包适用于 {_patch.FromVersion} → {_info.Version}，通常只有几 MB；无法应用时可切换全量包。";
        }
        else
        {
            PackageText.Text = $"已选择：全量包 · {Format.Bytes(_info.Size)}";
            ModeHint.Text = _patch == null
                ? "当前版本没有可用补丁，将使用全量包更新。"
                : "全量包包含完整程序，体积更大，但兼容性最好。";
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
            StopPulse(DownloadProgress.Value > 0);
            StatusText.Foreground = (Brush)FindResource("DangerBrush");
            StatusText.Text = "启动更新失败：" + ex.Message;
            ActionBtn.IsEnabled = true;
        }
    }

    private void StartPulse()
    {
        if (_pulseRunning) return;
        _pulseRunning = true;
        DownloadProgress.Visibility = Visibility.Collapsed;
        PulseProgress.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation
        {
            From = -110,
            To = 620,
            Duration = TimeSpan.FromMilliseconds(1150),
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
        };
        PulseTranslate.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void StopPulse(bool showProgress)
    {
        _pulseRunning = false;
        PulseTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        PulseProgress.Visibility = Visibility.Collapsed;
        DownloadProgress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CheckBtn.IsEnabled = !busy;
        if (busy) ActionBtn.IsEnabled = false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
