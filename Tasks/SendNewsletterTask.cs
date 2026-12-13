using Jellyfin.Plugin.WhatsAppNewsletter.Services;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WhatsAppNewsletter.Tasks;

public class SendNewsletterTask : IScheduledTask
{
    private readonly NewsletterService _newsletterService;
    private readonly ILogger<SendNewsletterTask> _logger;

    public SendNewsletterTask(NewsletterService newsletterService, ILogger<SendNewsletterTask> logger)
    {
        _newsletterService = newsletterService;
        _logger = logger;
    }

    public string Name => "WhatsApp Newsletter senden";

    public string Key => "WhatsAppNewsletterSendTask";

    public string Description => "Sendet alle neuen und manuell ausgewählten Filme, Serien und Highlights über WAHA an WhatsApp.";

    public string Category => "WhatsApp Newsletter";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var (success, message) = await _newsletterService.SendNewsletterAsync(includeRecentFallback: false);
        progress.Report(100);

        if (success)
        {
            _logger.LogInformation("Geplante Aufgabe WhatsApp Newsletter: {Message}", message);
        }
        else
        {
            _logger.LogInformation("Geplante Aufgabe WhatsApp Newsletter übersprungen: {Message}", message);
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return Array.Empty<TaskTriggerInfo>();
    }
}
