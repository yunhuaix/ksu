using System.Text.Json.Serialization;
using System.Windows.Media;

namespace GaleDL.Models;

/// <summary>下载任务的界面展示属性（仅 WPF 版本编译）。</summary>
public partial class DownloadTask
{
    partial void OnFileNameChanged() => UpdateIcon();

    private double _progress;
    [JsonIgnore]
    public double Progress
    {
        get => _progress;
        set
        {
            if (Math.Abs(_progress - value) < 0.001) return;
            _progress = value;
            OnPropertyChanged();
        }
    }

    private string _subText = "等待开始";
    [JsonIgnore]
    public string SubText
    {
        get => _subText;
        set
        {
            if (_subText == value) return;
            _subText = value;
            OnPropertyChanged();
        }
    }

    private Brush _subTextBrush = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
    [JsonIgnore]
    public Brush SubTextBrush
    {
        get => _subTextBrush;
        set
        {
            if (ReferenceEquals(_subTextBrush, value)) return;
            _subTextBrush = value;
            OnPropertyChanged();
        }
    }

    private string _actionText = "暂停";
    [JsonIgnore]
    public string ActionText
    {
        get => _actionText;
        set
        {
            if (_actionText == value) return;
            _actionText = value;
            OnPropertyChanged();
        }
    }

    private bool _showAction = true;
    [JsonIgnore]
    public bool ShowAction
    {
        get => _showAction;
        set
        {
            if (_showAction == value) return;
            _showAction = value;
            OnPropertyChanged();
        }
    }

    private string _extText = "FILE";
    [JsonIgnore]
    public string ExtText
    {
        get => _extText;
        set
        {
            if (_extText == value) return;
            _extText = value;
            OnPropertyChanged();
        }
    }

    private Brush _iconBg = new SolidColorBrush(Color.FromRgb(0xE8, 0xF1, 0xFF));
    [JsonIgnore]
    public Brush IconBg
    {
        get => _iconBg;
        set
        {
            if (ReferenceEquals(_iconBg, value)) return;
            _iconBg = value;
            OnPropertyChanged();
        }
    }

    private Brush _iconFg = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
    [JsonIgnore]
    public Brush IconFg
    {
        get => _iconFg;
        set
        {
            if (ReferenceEquals(_iconFg, value)) return;
            _iconFg = value;
            OnPropertyChanged();
        }
    }

    private static readonly (string[] Exts, string Bg, string Fg)[] IconStyles =
    {
        (new[] { "exe", "msi", "msix", "appx", "bat", "cmd" }, "#DDF7EE", "#0F9F83"),
        (new[] { "zip", "rar", "7z", "tar", "gz", "xz", "bz2" }, "#FFF3D6", "#C98A12"),
        (new[] { "mp4", "mkv", "avi", "mov", "webm", "flv", "ts" }, "#F2E8FF", "#8B5CF6"),
        (new[] { "mp3", "flac", "wav", "aac", "m4a", "ogg" }, "#FDE8F2", "#DB2777"),
        (new[] { "apk", "ipa" }, "#DEF7F3", "#0D9488"),
        (new[] { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md" }, "#E8F1FF", "#2563EB"),
        (new[] { "iso", "img", "dmg", "bin", "vhd" }, "#EEF2F7", "#64748B"),
        (new[] { "png", "jpg", "jpeg", "gif", "webp", "svg", "ico" }, "#F0E9FF", "#7C3AED"),
    };

    private void UpdateIcon()
    {
        var ext = System.IO.Path.GetExtension(_fileName).TrimStart('.').ToLowerInvariant();
        ExtText = string.IsNullOrEmpty(ext) ? "FILE" : ext.ToUpperInvariant();
        if (ExtText.Length > 4) ExtText = ExtText[..4];

        foreach (var style in IconStyles)
        {
            if (style.Exts.Contains(ext))
            {
                IconBg = MakeBrush(style.Bg);
                IconFg = MakeBrush(style.Fg);
                return;
            }
        }
        IconBg = MakeBrush("#E8F1FF");
        IconFg = MakeBrush("#2563EB");
    }

    private static Brush MakeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
