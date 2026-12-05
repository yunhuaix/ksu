using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace GaleDL.Models;

public class SegmentInfo
{
    public long Start { get; set; }
    public long End { get; set; }
    public long Position { get; set; }

    [JsonIgnore]
    public bool Done => End >= 0 && Position > End;
}

public enum DownloadState
{
    Queued,
    Connecting,
    Downloading,
    Paused,
    Completed,
    Failed
}

/// <summary>下载任务核心数据（不含 WPF 依赖，便于单独测试引擎）。</summary>
public partial class DownloadTask : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";

    private string _fileName = "";
    public string FileName
    {
        get => _fileName;
        set
        {
            if (_fileName == value) return;
            _fileName = value;
            OnPropertyChanged();
            OnFileNameChanged();
        }
    }

    partial void OnFileNameChanged();

    public string SavePath { get; set; } = "";
    public long TotalBytes { get; set; }
    public bool SupportsRange { get; set; }
    public List<SegmentInfo> Segments { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    [JsonIgnore] public string EffectiveUrl { get; set; } = "";
    [JsonIgnore] public bool IsPrepared { get; set; }
    [JsonIgnore] public bool Removed { get; set; }
    [JsonIgnore] public int ConnectionCount { get; set; }
    public string Aria2Gid { get; set; } = "";
    [JsonIgnore] public string TempPath => SavePath + ".galedl.part";
    [JsonIgnore] public string MetaPath => SavePath + ".galedl.meta";

    private DownloadState _state = DownloadState.Queued;
    [JsonIgnore]
    public DownloadState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
        }
    }

    private string _error = "";
    [JsonIgnore]
    public string Error
    {
        get => _error;
        set
        {
            if (_error == value) return;
            _error = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public long Downloaded
    {
        get
        {
            if (TotalBytes <= 0)
                return Segments.Count > 0 ? Segments[0].Position : 0;

            long sum = 0;
            foreach (var s in Segments)
            {
                if (s.End < s.Start) continue;
                sum += Math.Clamp(s.Position - s.Start, 0, s.End - s.Start + 1);
            }
            return sum;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
