using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.WhatsAppNewsletter.Configuration;

public class NewsletterRecipient
{
    public string Name { get; set; } = string.Empty;
    public string ChatId { get; set; } = string.Empty; // z.B. 491701234567@c.us oder ...@g.us
    public bool Enabled { get; set; } = true;
}

public class PluginConfiguration : BasePluginConfiguration
{
    public string WahaUrl { get; set; } = "http://192.168.0.77:3000";
    public string WahaApiKey { get; set; } = string.Empty;
    public string WahaSession { get; set; } = "default";
    public string JellyfinExternalUrl { get; set; } = "https://benny-server.duckdns.org";

    public bool AutoSendEnabled { get; set; } = true;
    public int DebounceMinutes { get; set; } = 15;
    public bool ClearHighlightsAfterSend { get; set; } = true;
    public string CustomIntroText { get; set; } = string.Empty;

    public List<Guid> EnabledLibraryIds { get; set; } = new();
    public List<NewsletterRecipient> Recipients { get; set; } = new();
    public List<Guid> HighlightedItemIds { get; set; } = new();
}
