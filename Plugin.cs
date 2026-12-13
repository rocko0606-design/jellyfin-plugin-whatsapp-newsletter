using System.Reflection;
using Jellyfin.Plugin.WhatsAppNewsletter.Configuration;
using Jellyfin.Plugin.WhatsAppNewsletter.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WhatsAppNewsletter;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IHasThumbImage
{
    public static Plugin? Instance { get; private set; }
    public NewsletterService NewsletterService { get; }

    public override string Name => "WhatsApp Newsletter";
    public override Guid Id => Guid.Parse("a8f4c1e2-7b3d-4e9a-9c12-4d5e6f7a8b9c");
    public override string Description => "Versendet einen WhatsApp-Newsletter mit neuen Filmen, Serien und Highlights über WAHA.";
    public override Version Version => new(1, 5, 0, 0);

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

    public Stream GetThumbImage()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourcePath = $"{GetType().Namespace}.logo.png";
        var stream = assembly.GetManifestResourceStream(resourcePath);

        if (stream != null)
        {
            return stream;
        }

        var diskPath = Path.Combine(FolderPath, "logo.png");
        if (File.Exists(diskPath))
        {
            return File.OpenRead(diskPath);
        }

        return Stream.Null;
    }

    public ImageFormat ThumbImageFormat => ImageFormat.Png;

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
