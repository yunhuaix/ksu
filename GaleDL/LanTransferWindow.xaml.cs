using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GaleDL.Services;
using GaleDL.Utils;
using Microsoft.Win32;
using QRCoder;
using Forms = System.Windows.Forms;

namespace GaleDL;

public partial class LanTransferWindow : Window
{
    private readonly LanTransferService _service;
    private readonly Action<string?>? _receiveDirectoryChanged;
    private bool _started;

    public LanTransferWindow(string downloadDirectory, string? receiveDirectory = null,
        Action<string?>? receiveDirectoryChanged = null)
    {
        InitializeComponent();
        _receiveDirectoryChanged = receiveDirectoryChanged;
        _service = new LanTransferService(downloadDirectory, receiveDirectory);
        _service.FilesChanged += OnFilesChanged;
        FolderText.Text = _service.ReceivedDirectory;
        FolderText.ToolTip = _service.ReceivedDirectory;
        Loaded += async (_, _) => await StartAsync();
        Closed += async (_, _) =>
        {
            _service.FilesChanged -= OnFilesChanged;
            await _service.DisposeAsync();
        };
    }

    private async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        StatusText.Text = "正在启动局域网服务…";
        try
        {
            await _service.StartAsync();
            StatusDot.Fill = (Brush)FindResource("SuccessBrush");
            StatusText.Text = $"已开启 · 端口 {_service.Port} · 等待手机扫码";
            UpdateAddress();
            RefreshLists();
        }
        catch (Exception ex)
        {
            StatusDot.Fill = (Brush)FindResource("DangerBrush");
            StatusText.Text = "启动失败：" + ex.Message;
            QrHint.Text = "服务未能启动";
        }
    }

    private void UpdateAddress()
    {
        var url = _service.Url;
        LinkText.Text = string.IsNullOrWhiteSpace(url) ? "服务未启动" : url;
        LinkText.ToolTip = url;

        if (url.Contains("://127.0.0.1", StringComparison.Ordinal))
        {
            QrImage.Source = null;
            QrHint.Text = "未检测到局域网地址\n请先连接 Wi-Fi 或有线网络";
            QrHint.Visibility = Visibility.Visible;
            StatusText.Text = "服务已启动，但没有可用的局域网地址";
            return;
        }

        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(data);
            var bytes = png.GetGraphic(9);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            QrImage.Source = image;
            QrHint.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            QrImage.Source = null;
            QrHint.Text = "二维码生成失败，请复制链接";
            QrHint.Visibility = Visibility.Visible;
            StatusText.Text = "二维码生成失败：" + ex.Message;
        }
    }

    private void RefreshLists()
    {
        var shared = _service.SharedFiles
            .Select(x => new FileRow(x.Id, x.Name, Ext(x.Name), Format.Bytes(x.Size), x.Path))
            .ToArray();
        SharedList.ItemsSource = shared;
        SharedEmpty.Visibility = shared.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var received = _service.ReceivedFiles
            .Where(File.Exists)
            .Select(x => new FileRow("", Path.GetFileName(x), Ext(x), Format.Bytes(SafeFileSize(x)), x))
            .OrderByDescending(x => SafeFileTime(x.Path))
            .ToArray();
        ReceivedList.ItemsSource = received;
        ReceivedEmpty.Visibility = received.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static long SafeFileSize(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static DateTime SafeFileTime(string path)
    {
        try { return new FileInfo(path).LastWriteTimeUtc; } catch { return DateTime.MinValue; }
    }

    private static string Ext(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) return "FILE";
        return ext.Length > 4 ? ext[..4].ToUpperInvariant() : ext.ToUpperInvariant();
    }

    private void OnFilesChanged()
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(RefreshLists);
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要分享给手机的文件",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        foreach (var path in dialog.FileNames) _service.AddSharedFile(path);
        RefreshLists();
    }

    private void RemoveShared_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id }) return;
        _service.RemoveSharedFile(id);
        RefreshLists();
    }

    private void OpenReceived_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path } || !File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法打开文件", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_service.ReceivedDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _service.ReceivedDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "无法打开文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "选择互传接收目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (Directory.Exists(_service.ReceivedDirectory))
            dialog.SelectedPath = _service.ReceivedDirectory;
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        ApplyReceivedDirectory(dialog.SelectedPath);
    }

    private void ResetFolder_Click(object sender, RoutedEventArgs e) => ApplyReceivedDirectory(null);

    private void ApplyReceivedDirectory(string? path)
    {
        try
        {
            var resolved = _service.SetReceivedDirectory(path);
            FolderText.Text = resolved;
            FolderText.ToolTip = resolved;
            _receiveDirectoryChanged?.Invoke(path == null ? null : resolved);
            RefreshLists();
            StatusText.Text = "接收目录已切换";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法使用这个目录：" + ex.Message, "接收目录",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        var url = _service.Url;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Clipboard.SetText(url);
            StatusText.Text = "链接已复制，可以发到手机浏览器打开";
        }
        catch
        {
            MessageBox.Show(this, "复制失败，请手动选中链接复制。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void RefreshToken_Click(object sender, RoutedEventArgs e)
    {
        if (!_service.IsRunning) return;
        _service.RotateToken();
        UpdateAddress();
        StatusText.Text = "二维码已刷新，旧链接已失效";
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private sealed record FileRow(string Id, string Name, string Ext, string SizeText, string Path);
}
