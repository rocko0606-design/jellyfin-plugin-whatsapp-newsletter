using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.WhatsAppNewsletter.Configuration;

public class RecipientEntry
{
    public string Name { get; set; } = string.Empty;
    public string ChatId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public class PluginConfiguration : BasePluginConfiguration
{
    public string WahaUrl { get; set; } = "http://192.168.0.77:3000";
    public string WahaApiKey { get; set; } = string.Empty;
    public string WahaSession { get; set; } = "default";
    public string JellyfinExternalUrl { get; set; } = string.Empty;
    public bool AutoSendEnabled { get; set; } = true;
    public int DebounceMinutes { get; set; } = 15;
    public int DelayBetweenRecipientsSeconds { get; set; } = 5;
    public string CustomIntroText { get; set; } = string.Empty;
    public bool ClearHighlightsAfterSend { get; set; } = true;
    public List<Guid> EnabledLibraryIds { get; set; } = new();
    public List<RecipientEntry> Recipients { get; set; } = new();
    public List<Guid> HighlightedItemIds { get; set; } = new();
    public List<Guid> ManualItemIds { get; set; } = new();
    public List<Guid> SentItemIds { get; set; } = new();
}
