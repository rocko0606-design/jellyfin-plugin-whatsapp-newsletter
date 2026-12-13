
using Jellyfin.Plugin.WhatsAppNewsletter.Configuration;
using Jellyfin.Plugin.WhatsAppNewsletter.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WhatsAppNewsletter;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static Plugin? Instance { get; private set; }
    public NewsletterService NewsletterService { get; }

    public override string Name => "WhatsApp Newsletter";
    public override Guid Id => Guid.Parse("a8f4c1e2-7b3d-4e9a-9c12-4d5e6f7a8b9c");
    public override string Description => "Versendet einen WhatsApp-Newsletter mit neuen Filmen, Serien und Highlights über WAHA.";

    public Plugin(
        IApplicationPaths applicationPaths,
        IXmlSerializer xmlSerializer,
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        ILogger<NewsletterService> logger)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        NewsletterService = new NewsletterService(libraryManager, httpClientFactory, logger);
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html"
            }
        };
    }
}
