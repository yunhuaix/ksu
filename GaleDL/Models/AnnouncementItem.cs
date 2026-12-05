namespace GaleDL.Models;

public sealed class AnnouncementItem
{
    public string Version { get; set; } = "";
    public string Date { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Items { get; set; } = new();
    public string Url { get; set; } = "";
    public bool IsNew { get; set; }

    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
}
