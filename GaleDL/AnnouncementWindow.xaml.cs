using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using GaleDL.Models;
using GaleDL.Services;

namespace GaleDL;

public partial class AnnouncementWindow : Window
{
    public AnnouncementWindow(IEnumerable<AnnouncementItem> items)
    {
        InitializeComponent();

        var workArea = SystemParameters.WorkArea;
        MaxHeight = Math.Max(420, workArea.Height - 40);
        if (Height > MaxHeight) Height = MaxHeight;

        SubtitleText.Text = $"{AppInfo.Name} · 当前版本 {AppInfo.DisplayVersion}";

        var list = items.Select(x => new AnnouncementView(x)).ToList();
        AnnouncementList.ItemsSource = list;
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenDownload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AnnouncementView item) return;
        if (string.IsNullOrWhiteSpace(item.Url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(item.Url) { UseShellExecute = true });
        }
        catch { }
    }

    private sealed class AnnouncementView
    {
        public AnnouncementView(AnnouncementItem item)
        {
            VersionLabel = string.IsNullOrWhiteSpace(item.Version) ? "公告" : "v" + item.Version.TrimStart('v', 'V');
            Date = item.Date;
            Title = item.Title;
            Items = item.Items.Count > 0 ? item.Items : new List<string> { "暂无详细说明" };
            Url = item.Url;
            IsNew = item.IsNew;
        }

        public string VersionLabel { get; }
        public string Date { get; }
        public string Title { get; }
        public List<string> Items { get; }
        public string Url { get; }
        public bool IsNew { get; }
        public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
    }
}
