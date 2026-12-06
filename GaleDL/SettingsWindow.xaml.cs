using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using GaleDL.Models;
using GaleDL.Services;
using Forms = System.Windows.Forms;

namespace GaleDL;

public partial class SettingsWindow : Window
{
    private readonly string _lastReadAnnouncementVersion;
    private readonly string _lanTransferDir;

    public AppSettings? Result { get; private set; }

    public SettingsWindow(AppSettings draft)
    {
        InitializeComponent();

        _lastReadAnnouncementVersion = draft.LastReadAnnouncementVersion;
        _lanTransferDir = draft.LanTransferDir;
        var workArea = SystemParameters.WorkArea;
        MaxHeight = Math.Max(480, workArea.Height - 32);
        if (Height > MaxHeight) Height = MaxHeight;

        VersionText.Text = AppInfo.Name + " " + AppInfo.DisplayVersion;
        TitleVersionText.Text = AppInfo.Name + " " + AppInfo.DisplayVersion + " · 下载与公告";
        // 旧配置或外部工具可能把目录写成空串；设置页始终回填默认目录，避免显示成空白。
        DirBox.Text = string.IsNullOrWhiteSpace(draft.DownloadDir)
            ? ConfigStore.DefaultDownloadDir()
            : draft.DownloadDir;
        RefreshDirPathText();

        var threadButton = draft.ThreadsPerTask switch
        {
            <= 8 => Thread8,
            <= 16 => Thread16,
            <= 32 => Thread32,
            _ => Thread64
        };
        threadButton.IsChecked = true;

        var concurrentButton = draft.MaxConcurrentTasks switch
        {
            <= 1 => Concurrent1,
            2 => Concurrent2,
            3 => Concurrent3,
            _ => Concurrent5
        };
        concurrentButton.IsChecked = true;

        Aria2Toggle.IsChecked = draft.UseAria2;
        Aria2Hint.Text = Aria2Service.FindBinary() != null
            ? "已检测到 aria2-next 引擎：支持多源下载、更成熟的断点和重试；启动失败时自动回退内置引擎。"
            : "未找到 aria2-next 引擎文件，将自动使用内置引擎。安装版/便携版压缩包里会附带该文件。";
        UpdateBox.Text = draft.UpdateFeedUrl;

        AccelerateToggle.IsChecked = draft.GithubAcceleration;
        MirrorBox.Text = string.Join(Environment.NewLine, draft.Mirrors);
        ClipboardToggle.IsChecked = draft.ClipboardWatch;
        NotifyToggle.IsChecked = draft.NotifyOnComplete;
        TrayToggle.IsChecked = draft.MinimizeToTray;
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OpenUpdate_Click(object sender, RoutedEventArgs e)
    {
        var window = new UpdateWindow { Owner = this };
        window.ShowDialog();
    }

    private void OpenAuthorHome_Click(object sender, RoutedEventArgs e)
        => OpenAuthorHome();

    private void AuthorLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        e.Handled = true;
        OpenAuthorHome();
    }

    private void OpenAuthorHome()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppInfo.AuthorHomeUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开作者主页：" + ex.Message, "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "选择下载目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (Directory.Exists(DirBox.Text)) dialog.SelectedPath = DirBox.Text;
        if (dialog.ShowDialog() == Forms.DialogResult.OK)
        {
            DirBox.Text = dialog.SelectedPath;
            RefreshDirPathText();
        }
    }

    private void RefreshDirPathText()
        => DirPathText.Text = string.IsNullOrWhiteSpace(DirBox.Text)
            ? "当前目录：未设置（保存时会使用默认目录）"
            : "当前目录：" + DirBox.Text;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dir = DirBox.Text.Trim();
        if (dir.Length == 0)
        {
            MessageBox.Show(this, "请先选择下载目录。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "下载目录不可用：" + ex.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var mirrors = MirrorBox.Text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        x.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (mirrors.Count == 0) mirrors = new AppSettings().Mirrors;

        Result = new AppSettings
        {
            DownloadDir = dir,
            ConfigVersion = 2,
            ThreadsPerTask = Thread8.IsChecked == true ? 8 :
                             Thread32.IsChecked == true ? 32 :
                             Thread64.IsChecked == true ? 64 : 16,
            MaxConcurrentTasks = Concurrent1.IsChecked == true ? 1 :
                                 Concurrent2.IsChecked == true ? 2 :
                                 Concurrent5.IsChecked == true ? 5 : 3,
            UseAria2 = Aria2Toggle.IsChecked == true,
            UpdateFeedUrl = UpdateBox.Text.Trim(),
            LanTransferDir = _lanTransferDir,
            LastReadAnnouncementVersion = _lastReadAnnouncementVersion,
            GithubAcceleration = AccelerateToggle.IsChecked == true,
            Mirrors = mirrors,
            ClipboardWatch = ClipboardToggle.IsChecked == true,
            NotifyOnComplete = NotifyToggle.IsChecked == true,
            MinimizeToTray = TrayToggle.IsChecked == true
        };

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
