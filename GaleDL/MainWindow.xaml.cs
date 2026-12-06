using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using GaleDL.Models;
using GaleDL.Services;
using GaleDL.Utils;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace GaleDL;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DownloadEngine _engine;
    private readonly Aria2Service _aria2;
    private readonly Aria2DownloadRunner _aria2Runner;
    private readonly ObservableCollection<DownloadTask> _tasks = new();
    private readonly Dictionary<string, CancellationTokenSource> _cts = new();
    private readonly Dictionary<string, (long Bytes, DateTime Time)> _lastSample = new();
    private readonly Dictionary<string, double> _speeds = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _clipTimer;
    private readonly CancellationTokenSource _updateCts = new();
    private AnnouncementItem? _remoteAnnouncement;
    private LanTransferWindow? _lanWindow;

    private Forms.NotifyIcon? _tray;
    private Stream? _trayIconStream;
    private bool _reallyExit;
    private bool _trayHintShown;
    private bool _pumping;
    private DateTime _lastMetaSave = DateTime.MinValue;
    private string _lastClipboard = "";
    private string _pendingClipUrl = "";

    private static readonly Brush SubNormal = MakeBrush("#64748B");
    private static readonly Brush SubSuccess = MakeBrush("#0F9F83");
    private static readonly Brush SubError = MakeBrush("#D94A5A");
    private static readonly Brush SubInfo = MakeBrush("#0EA5E9");

    private static readonly string[] DownloadExts =
    {
        ".exe", ".msi", ".msix", ".appx", ".zip", ".7z", ".rar", ".tar", ".gz", ".xz",
        ".apk", ".ipa", ".iso", ".img", ".dmg", ".pkg", ".deb", ".rpm", ".bin",
        ".mp4", ".mkv", ".avi", ".mov", ".mp3", ".flac", ".wav", ".pdf", ".docx",
        ".xlsx", ".pptx", ".txt", ".json", ".psd", ".ai", ".torrent"
    };

    public MainWindow()
    {
        InitializeComponent();

        VersionText.Text = AppInfo.DisplayVersion;
        _settings = ConfigStore.LoadSettings();
        _engine = new DownloadEngine(_settings);
        _aria2 = new Aria2Service(_settings);
        _aria2Runner = new Aria2DownloadRunner(_settings, _engine, _aria2);

        HistoryList.ItemsSource = _tasks;
        _tasks.CollectionChanged += (_, _) =>
        {
            UpdateEmptyState();
            UpdateTaskCount();
        };

        foreach (var task in ConfigStore.LoadTasks())
        {
            if (task.State != DownloadState.Completed)
                DownloadEngine.TryRestoreMeta(task);
            _tasks.Add(task);
        }

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _clipTimer.Tick += ClipTimer_Tick;
        if (_settings.ClipboardWatch) _clipTimer.Start();

        SetupTray();
        Loaded += async (_, _) =>
        {
            RefreshNoticeDot();
            _ = CheckAppUpdateAsync();
            await CheckUpdateAsync();
        };

        Activated += (_, _) =>
        {
            if (TaskbarItemInfo != null) TaskbarItemInfo.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
        };

        // 系统关机/注销时不要被“最小化到托盘”拦住
        Application.Current.SessionEnding += (_, _) => _reallyExit = true;

        RefreshAll();
    }

    // ================= 初始化 =================

    private void SetupTray()
    {
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
            if (stream == null) return;
            _trayIconStream = stream;
            var icon = new Drawing.Icon(stream);

            _tray = new Forms.NotifyIcon
            {
                Icon = icon,
                Text = AppInfo.Name,
                Visible = true
            };

            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("显示主界面", null, (_, _) => RestoreFromTray());
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => ExitApp());
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => RestoreFromTray();
        }
        catch
        {
            // 托盘不可用时不影响下载功能
        }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private void ExitApp()
    {
        _reallyExit = true;
        foreach (var cts in _cts.Values)
        {
            try { cts.Cancel(); } catch { }
        }
        Close();
    }

    // ================= 添加任务 =================

    private void AddTask_Click(object sender, RoutedEventArgs e)
    {
        if (AddTask(UrlBox.Text))
            UrlBox.Clear();
    }

    private void UrlBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (AddTask(UrlBox.Text)) UrlBox.Clear();
            e.Handled = true;
        }
    }

    private void UrlBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UrlPlaceholder.Visibility = string.IsNullOrEmpty(UrlBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool AddTask(string url)
    {
        url = (url ?? "").Trim().Trim('"', '\'', ' ');
        if (url.Length == 0) return false;

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this,
                "目前只支持 HTTP / HTTPS 链接。\n\n在浏览器里对着文件右键选择“复制链接地址”，再粘贴进来即可。",
                "链接格式不支持", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        if (IsGithubReleasePage(url))
        {
            MessageBox.Show(this,
                "这是 GitHub 的 Release 页面，不是具体文件。\n\n请打开页面，在 Assets 列表里右键要下载的文件 → “复制链接地址”，再粘贴进来。\n\n复制 .exe / .zip 的链接后，程序会自动选择最快的镜像线路。",
                "请复制文件链接", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var task = new DownloadTask
        {
            Url = url,
            FileName = "正在获取文件信息…"
        };

        _tasks.Insert(0, task);
        UpdateTaskCount();
        SaveHistorySoon();
        _ = StartTaskAsync(task);
        return true;
    }

    private async Task StartTaskAsync(DownloadTask task)
    {
        if (task.Removed || task.State == DownloadState.Completed) return;
        if (_cts.ContainsKey(task.Id)) return;

        if (_cts.Count >= Math.Max(1, _settings.MaxConcurrentTasks))
        {
            task.State = DownloadState.Queued;
            RefreshTask(task);
            return;
        }

        var cts = new CancellationTokenSource();
        _cts[task.Id] = cts;
        task.State = DownloadState.Connecting;
        task.Error = "";
        RefreshTask(task);

        bool useAria = _settings.UseAria2 && _aria2.IsAvailable;

        // aria2 暂停留下的文件是预分配到完整长度的稀疏文件，内置引擎不能直接接着写。
        // 关闭 aria2 或 sidecar 丢失时，干净地回到内置引擎，从头下载。
        if (!useAria)
            ResetAria2ForBuiltIn(task);

        try
        {
            if (useAria)
            {
                bool handled = await _aria2Runner.RunAsync(task, cts.Token);
                if (!handled)
                {
                    ResetAria2ForBuiltIn(task);
                    await Task.Run(() => _engine.RunAsync(task, cts.Token));
                }
            }
            else
            {
                await Task.Run(() => _engine.RunAsync(task, cts.Token));
            }
        }
        finally
        {
            _cts.Remove(task.Id);
            cts.Dispose();
            RefreshTask(task);
            SaveHistorySoon();
            if (!task.Removed && task.State == DownloadState.Completed)
                OnTaskCompleted(task);
            PumpQueue();
        }
    }

    private static void ResetAria2ForBuiltIn(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.Aria2Gid)) return;
        task.Aria2Gid = "";
        task.Segments = new List<SegmentInfo>();
        task.IsPrepared = false;
        try { if (File.Exists(task.SavePath)) File.Delete(task.SavePath); } catch { }
        DownloadEngine.CleanupTemp(task);
    }

    private void PumpQueue()
    {
        if (_pumping) return;
        _pumping = true;
        try
        {
            while (_cts.Count < Math.Max(1, _settings.MaxConcurrentTasks))
            {
                var next = _tasks.FirstOrDefault(t => t.State == DownloadState.Queued && !t.Removed);
                if (next == null) break;
                _ = StartTaskAsync(next);
            }
        }
        finally
        {
            _pumping = false;
        }
    }

    private void OnTaskCompleted(DownloadTask task)
    {
        if (_settings.NotifyOnComplete && _tray != null)
        {
            try { _tray.ShowBalloonTip(3000, "下载完成", task.FileName, Forms.ToolTipIcon.Info); } catch { }
        }

        if (!IsActive)
            FlashTaskbar();
    }

    // ================= 任务操作 =================

    private void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;

        switch (task.State)
        {
            case DownloadState.Downloading:
            case DownloadState.Connecting:
                if (_cts.TryGetValue(task.Id, out var cts))
                {
                    try { cts.Cancel(); } catch { }
                }
                break;

            case DownloadState.Queued:
                task.State = DownloadState.Paused;
                RefreshTask(task);
                SaveHistorySoon();
                break;

            case DownloadState.Paused:
            case DownloadState.Failed:
                _ = StartTaskAsync(task);
                break;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;

        try
        {
            if (task.State == DownloadState.Completed && File.Exists(task.SavePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{task.SavePath}\"") { UseShellExecute = true });
                return;
            }

            var dir = string.IsNullOrWhiteSpace(task.SavePath)
                ? _settings.DownloadDir
                : Path.GetDirectoryName(task.SavePath);
            if (string.IsNullOrWhiteSpace(dir)) dir = _settings.DownloadDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开目录：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DeleteTask_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadTask task) return;

        var completed = task.State == DownloadState.Completed;
        var message = completed
            ? $"从列表中移除“{task.FileName}”？\n\n已下载的文件不会被删除。"
            : $"删除任务“{task.FileName}”？\n\n未完成的临时文件会一并删除。";

        if (MessageBox.Show(this, message, "删除任务", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        task.Removed = true;

        bool active = _cts.TryGetValue(task.Id, out var cts);
        if (active && cts != null)
        {
            try { cts.Cancel(); } catch { }
            _cts.Remove(task.Id);
        }

        _tasks.Remove(task);
        UpdateTaskCount();
        SaveHistorySoon();

        if (active)
        {
            // 等文件句柄释放后再清理
            _ = Task.Delay(2000).ContinueWith(_ => DownloadEngine.CleanupTemp(task));
        }
        else if (!string.IsNullOrWhiteSpace(task.Aria2Gid))
        {
            var gid = task.Aria2Gid;
            task.Aria2Gid = "";
            _ = Task.Run(async () =>
            {
                try { await _aria2.RemoveAsync(gid, CancellationToken.None); } catch { }
                await _aria2.RemoveResultAsync(gid, CancellationToken.None);
                DownloadEngine.CleanupTemp(task);
            });
        }
        else
        {
            DownloadEngine.CleanupTemp(task);
        }

        PumpQueue();
    }

    private void OpenDownloadDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.DownloadDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.DownloadDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开下载目录：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ================= 设置 =================

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings.Clone()) { Owner = this };
        if (window.ShowDialog() == true && window.Result != null)
            ApplySettings(window.Result);
    }

    private void ApplySettings(AppSettings s)
    {
        _settings.DownloadDir = s.DownloadDir;
        _settings.ConfigVersion = 2;
        _settings.ThreadsPerTask = s.ThreadsPerTask;
        _settings.MaxConcurrentTasks = s.MaxConcurrentTasks;
        _settings.UseAria2 = s.UseAria2;
        _settings.UpdateFeedUrl = s.UpdateFeedUrl;
        _settings.LanTransferDir = s.LanTransferDir;
        _settings.GithubAcceleration = s.GithubAcceleration;
        _settings.Mirrors = new List<string>(s.Mirrors);
        _settings.ClipboardWatch = s.ClipboardWatch;
        _settings.NotifyOnComplete = s.NotifyOnComplete;
        _settings.MinimizeToTray = s.MinimizeToTray;

        ConfigStore.SaveSettings(_settings);

        if (_settings.UseAria2)
            _ = _aria2.ApplyOptionsAsync(CancellationToken.None);
        else
            _ = _aria2.StopAsync();

        if (_settings.ClipboardWatch) _clipTimer.Start();
        else _clipTimer.Stop();

        PumpQueue();
    }

    // ================= 剪贴板监听 =================

    private void ClipTimer_Tick(object? sender, EventArgs e)
    {
        if (!_settings.ClipboardWatch) return;
        if (ClipToast.Visibility == Visibility.Visible) return;

        string text;
        try
        {
            if (!Clipboard.ContainsText()) return;
            text = Clipboard.GetText().Trim();
        }
        catch
        {
            return;
        }

        if (text.Length == 0 || text.Length > 2048) return;
        if (text == _lastClipboard) return;
        if (!IsDownloadUrl(text)) return;

        _lastClipboard = text;
        _pendingClipUrl = text;
        ClipText.Text = text;
        ClipToast.Visibility = Visibility.Visible;
    }

    private static bool IsDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

        var path = uri.AbsolutePath.ToLowerInvariant();
        if (DownloadExts.Any(ext => path.EndsWith(ext, StringComparison.Ordinal))) return true;
        if (uri.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase) && path.Contains("/releases")) return true;
        return path.Contains("/download") || path.Contains("/attachments/");
    }

    private static bool IsGithubReleasePage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return false;
        var path = uri.AbsolutePath;
        return path.Contains("/releases", StringComparison.OrdinalIgnoreCase)
               && !path.Contains("/releases/download/", StringComparison.OrdinalIgnoreCase);
    }

    private void ClipDownload_Click(object sender, RoutedEventArgs e)
    {
        ClipToast.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(_pendingClipUrl))
            AddTask(_pendingClipUrl);
        _pendingClipUrl = "";
    }

    private void ClipIgnore_Click(object sender, RoutedEventArgs e)
    {
        ClipToast.Visibility = Visibility.Collapsed;
        _pendingClipUrl = "";
    }

    // ================= 拖拽 =================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.Text) || e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.Text))
        {
            var text = e.Data.GetData(DataFormats.Text) as string ?? "";
            var added = 0;
            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (AddTask(line.Trim())) added++;
            }
            if (added > 0) UrlBox.Clear();
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[] ?? Array.Empty<string>();
            foreach (var file in files)
            {
                var url = ReadUrlFromFile(file);
                if (!string.IsNullOrWhiteSpace(url)) AddTask(url!);
            }
        }
    }

    private static string? ReadUrlFromFile(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".url" && ext != ".txt") return null;
            foreach (var line in File.ReadLines(path).Take(50))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                    trimmed = trimmed[4..].Trim();
                if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return trimmed;
            }
        }
        catch { }
        return null;
    }

    // ================= 界面刷新 =================

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        double total = 0;
        foreach (var task in _tasks)
        {
            double speed = 0;
            if (task.State == DownloadState.Downloading)
            {
                long bytes = task.Downloaded;
                var now = DateTime.UtcNow;
                if (_lastSample.TryGetValue(task.Id, out var last))
                {
                    double dt = (now - last.Time).TotalSeconds;
                    if (dt > 0.05)
                    {
                        double instant = Math.Max(0, (bytes - last.Bytes) / dt);
                        double previous = _speeds.TryGetValue(task.Id, out var p) ? p : instant;
                        speed = previous * 0.55 + instant * 0.45;
                        _speeds[task.Id] = speed;
                    }
                    else if (_speeds.TryGetValue(task.Id, out var p2))
                    {
                        speed = p2;
                    }
                }
                _lastSample[task.Id] = (bytes, now);
            }
            else
            {
                _lastSample.Remove(task.Id);
                _speeds[task.Id] = 0;
            }

            total += speed;
            RefreshTask(task, speed);
        }

        TotalSpeedText.Text = "总速度 " + Format.Speed(total);
        int queued = _tasks.Count(t => t.State == DownloadState.Queued);
        ActiveCountText.Text = queued > 0
            ? $"{_cts.Count} 个进行中 · {queued} 个排队"
            : $"{_cts.Count} 个进行中";

        // 每 5 秒落一次断点信息，程序被强制结束也能接着下
        if ((DateTime.UtcNow - _lastMetaSave).TotalSeconds >= 5)
        {
            _lastMetaSave = DateTime.UtcNow;
            foreach (var task in _tasks)
            {
                if (task.State == DownloadState.Downloading)
                    _engine.SaveMeta(task);
            }
        }
    }

    private void RefreshTask(DownloadTask task, double speed = 0)
    {
        var size = task.TotalBytes > 0 ? Format.Bytes(task.TotalBytes) : "未知大小";

        switch (task.State)
        {
            case DownloadState.Connecting:
                task.SubText = "正在连接服务器…";
                task.SubTextBrush = SubInfo;
                task.ActionText = "取消";
                task.ShowAction = true;
                break;

            case DownloadState.Queued:
                task.SubText = "排队等待中…";
                task.SubTextBrush = SubNormal;
                task.ActionText = "暂停";
                task.ShowAction = true;
                break;

            case DownloadState.Downloading:
            {
                var sb = new StringBuilder();
                sb.Append(Format.Bytes(task.Downloaded));
                if (task.TotalBytes > 0) sb.Append(" / ").Append(size);
                sb.Append(" · ").Append(Format.Speed(speed));
                if (speed > 1 && task.TotalBytes > task.Downloaded)
                    sb.Append(" · 剩余 ").Append(Format.Eta((task.TotalBytes - task.Downloaded) / speed));
                sb.Append(" · ").Append(Math.Max(1, task.ConnectionCount)).Append(" 连接");
                task.SubText = sb.ToString();
                task.SubTextBrush = SubInfo;
                task.ActionText = "暂停";
                task.ShowAction = true;
                break;
            }

            case DownloadState.Paused:
                task.SubText = $"已暂停 · {Format.Bytes(task.Downloaded)} / {size}";
                task.SubTextBrush = SubNormal;
                task.ActionText = "继续";
                task.ShowAction = true;
                break;

            case DownloadState.Completed:
                task.SubText = $"已完成 · {size} · {task.CreatedAt:MM-dd HH:mm}";
                task.SubTextBrush = SubSuccess;
                task.ShowAction = false;
                break;

            case DownloadState.Failed:
                task.SubText = "失败：" + (string.IsNullOrWhiteSpace(task.Error) ? "未知错误" : task.Error);
                task.SubTextBrush = SubError;
                task.ActionText = "重试";
                task.ShowAction = true;
                break;
        }

        task.Progress = task.TotalBytes > 0
            ? Math.Clamp(task.Downloaded * 100.0 / task.TotalBytes, 0, 100)
            : (task.State == DownloadState.Completed ? 100 : 0);
    }

    private void RefreshAll()
    {
        foreach (var task in _tasks) RefreshTask(task);
        UpdateEmptyState();
        UpdateTaskCount();
        TotalSpeedText.Text = "总速度 0 B/s";
        ActiveCountText.Text = "0 个进行中";
    }

    private void UpdateEmptyState()
    {
        EmptyPanel.Visibility = _tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTaskCount()
    {
        TaskCountText.Text = _tasks.Count == 0 ? "" : $"{_tasks.Count} 个任务";
    }

    private void SaveHistorySoon() => ConfigStore.SaveTasks(_tasks);

    // 窗口不在前台时闪一下任务栏，提醒下载完成
    private void FlashTaskbar()
    {
        try
        {
            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = new WindowInteropHelper(this).Handle,
                dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
                uCount = 3,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    private const uint FLASHW_ALL = 0x00000003;
    private const uint FLASHW_TIMERNOFG = 0x0000000C;

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    private void SaveAll()
    {
        foreach (var task in _tasks)
        {
            if (task.State is DownloadState.Downloading or DownloadState.Connecting
                or DownloadState.Paused or DownloadState.Failed)
            {
                _engine.SaveMeta(task);
            }
        }
        ConfigStore.SaveTasks(_tasks);
        ConfigStore.SaveSettings(_settings);
    }

    // ================= 软件更新 =================

    private async Task CheckAppUpdateAsync()
    {
        try
        {
            var result = await AppUpdateService.CheckAsync(null, _updateCts.Token);
            if (result.Info == null)
            {
                UpdateBtn.ToolTip = "检查更新失败，点击重试";
                return;
            }
            if (!result.HasUpdate)
            {
                UpdateDot.Visibility = Visibility.Collapsed;
                UpdateBtn.ToolTip = "检查软件更新";
                return;
            }

            UpdateDot.Visibility = Visibility.Visible;
            UpdateBtn.ToolTip = $"发现新版本 v{result.Info.Version}";
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void LanTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (_lanWindow is { IsLoaded: true })
        {
            _lanWindow.Activate();
            return;
        }

        _lanWindow = new LanTransferWindow(_settings.DownloadDir, _settings.LanTransferDir, path =>
        {
            _settings.LanTransferDir = path ?? "";
            ConfigStore.SaveSettings(_settings);
        }) { Owner = this };
        _lanWindow.Closed += (_, _) => _lanWindow = null;
        _lanWindow.Show();
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        var window = new UpdateWindow { Owner = this };
        window.ShowDialog();

        UpdateDot.Visibility = Visibility.Collapsed;
        UpdateBtn.ToolTip = "检查软件更新";
        _ = CheckAppUpdateAsync();
    }

    /// <summary>更新助手已启动，强制退出主程序，避免被“关闭到托盘”拦住。</summary>
    public void ExitForUpdate()
    {
        _reallyExit = true;
        Close();
    }

    // ================= 更新公告 =================

    private void RefreshNoticeDot()
    {
        var latest = UpdateService.LoadLocal().FirstOrDefault();
        if (latest == null) return;
        if (!string.Equals(latest.Version, _settings.LastReadAnnouncementVersion, StringComparison.OrdinalIgnoreCase))
            ShowNoticeDot("有新的更新公告");
    }

    private void ShowNoticeDot(string tip)
    {
        NoticeDot.Visibility = Visibility.Visible;
        NoticeBtn.ToolTip = tip;
    }

    private async Task CheckUpdateAsync()
    {
        try
        {
            var result = await UpdateService.CheckAsync(_settings.UpdateFeedUrl, _updateCts.Token);
            if (result.Remote == null) return;

            _remoteAnnouncement = result.Remote;
            if (result.HasUpdate)
            {
                ShowNoticeDot($"发现新版本 v{result.Remote.Version}");
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void Notice_Click(object sender, RoutedEventArgs e)
    {
        var items = UpdateService.Merge(UpdateService.LoadLocal(), _remoteAnnouncement);
        var window = new AnnouncementWindow(items) { Owner = this };
        window.ShowDialog();

        if (items.Count > 0)
        {
            _settings.LastReadAnnouncementVersion = items[0].Version;
            ConfigStore.SaveSettings(_settings);
        }
        NoticeDot.Visibility = Visibility.Collapsed;
        NoticeBtn.ToolTip = "更新公告";
    }

    // ================= 窗口控制 =================

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        try { DragMove(); } catch { }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaxBtn != null)
            MaxBtn.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveAll();

        if (!_reallyExit && _settings.MinimizeToTray && _tray != null)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                try
                {
                    _tray.ShowBalloonTip(2500, AppInfo.Name + " 仍在后台运行",
                        "双击托盘图标可以重新打开主界面。", Forms.ToolTipIcon.Info);
                }
                catch { }
            }
            return;
        }

        _updateCts.Cancel();
        _uiTimer.Stop();
        _clipTimer.Stop();
        _tray?.Dispose();
        _tray = null;
        _trayIconStream?.Dispose();
        _trayIconStream = null;
        _aria2.Dispose();
    }

    private static Brush MakeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
