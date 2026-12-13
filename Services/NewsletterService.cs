using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.WhatsAppNewsletter.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.WhatsAppNewsletter.Services;

public class NewsletterPreviewResult
{
    public string Text { get; set; } = string.Empty;
    public Guid? PrimaryPosterItemId { get; set; }
    public int QueuedCount { get; set; }
    public int HighlightCount { get; set; }
    public int ManualCount { get; set; }
}

public class NewsletterService : IDisposable
{
    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<NewsletterService> _logger;
    private readonly HashSet<Guid> _queuedItemIds = new();
    private readonly object _lock = new();
    private Timer? _debounceTimer;

    public NewsletterService(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        ILogger<NewsletterService> logger)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _libraryManager.ItemAdded += OnItemAdded;
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return;
        }

        if (e.Item is not Movie && e.Item is not Episode)
        {
            return;
        }

        if (config.SentItemIds.Contains(e.Item.Id))
        {
            return;
        }

        if (config.EnabledLibraryIds.Count > 0)
        {
            var topParent = e.Item.GetTopParent();
            if (topParent == null || !config.EnabledLibraryIds.Contains(topParent.Id))
            {
                return;
            }
        }

        lock (_lock)
        {
            _queuedItemIds.Add(e.Item.Id);

            if (!config.AutoSendEnabled)
            {
                return;
            }

            var delayMs = Math.Max(1, config.DebounceMinutes) * 60 * 1000;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(async _ =>
            {
                try
                {
                    await SendNewsletterAsync(includeRecentFallback: false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fehler beim automatischen Senden des WhatsApp-Newsletters.");
                }
            }, null, delayMs, Timeout.Infinite);
        }
    }

    private static string? GetTrailerUrl(BaseItem item)
    {
        if (item.RemoteTrailers != null && item.RemoteTrailers.Count > 0)
        {
            var url = item.RemoteTrailers.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Url))?.Url;
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url.Trim();
            }
        }
        return null;
    }

    private static string FormatRating(BaseItem item)
    {
        if (item.CommunityRating.HasValue && item.CommunityRating.Value > 0)
        {
            return $" | ⭐ IMDb {item.CommunityRating.Value:0.0}/10";
        }
        return string.Empty;
    }

    public NewsletterPreviewResult BuildPreview(bool includeRecentFallback = false)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var sentSet = config.SentItemIds.ToHashSet();

        List<Guid> currentQueue;
        lock (_lock)
        {
            currentQueue = _queuedItemIds.Where(id => !sentSet.Contains(id)).ToList();
        }

        var items = currentQueue
            .Select(id => _libraryManager.GetItemById(id))
            .Where(i => i != null)
            .Cast<BaseItem>()
            .ToList();

        // Manuell ausgewählte Filme und Serien ergänzen
        var manualItems = config.ManualItemIds
            .Select(id => _libraryManager.GetItemById(id))
            .Where(i => i != null)
            .Cast<BaseItem>()
            .ToList();

        foreach (var mItem in manualItems)
        {
            if (items.All(x => x.Id != mItem.Id))
            {
                items.Add(mItem);
            }
        }

        var highlightItems = config.HighlightedItemIds
            .Select(id => _libraryManager.GetItemById(id))
            .Where(i => i != null)
            .Cast<BaseItem>()
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("🎬 *NEU AUF DEM SERVER*");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(config.CustomIntroText))
        {
            sb.AppendLine(config.CustomIntroText.Trim());
            sb.AppendLine();
        }

        Guid? posterItemId = null;

        if (highlightItems.Count > 0)
        {
            sb.AppendLine("🔥 *HIGHLIGHT-EMPFEHLUNG*");
            foreach (var hl in highlightItems)
            {
                posterItemId ??= hl.Id;
                var year = hl.ProductionYear.HasValue ? $" ({hl.ProductionYear})" : "";
                var rating = FormatRating(hl);
                sb.AppendLine($"★ *{hl.Name}*{year}{rating}");

                if (!string.IsNullOrWhiteSpace(hl.Overview))
                {
                    var shortDesc = hl.Overview.Length > 140 ? hl.Overview[..137] + "..." : hl.Overview;
                    sb.AppendLine($"_{shortDesc}_");
                }

                var trailer = GetTrailerUrl(hl);
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"🎞️ Trailer: {trailer}");
                }
            }
            sb.AppendLine();
        }

        var highlightSet = config.HighlightedItemIds.ToHashSet();

        // Filme (aus Warteschlange + manueller Auswahl)
        var movies = items.OfType<Movie>().Where(m => !highlightSet.Contains(m.Id)).ToList();
        if (movies.Count > 0)
        {
            sb.AppendLine("🎥 *Neue Filme:*");
            foreach (var movie in movies)
            {
                posterItemId ??= movie.Id;
                var year = movie.ProductionYear.HasValue ? $" ({movie.ProductionYear})" : "";
                var rating = FormatRating(movie);
                sb.AppendLine($"• *{movie.Name}*{year}{rating}");

                var trailer = GetTrailerUrl(movie);
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"  🎞️ Trailer: {trailer}");
                }
            }
            sb.AppendLine();
        }

        // Manuell ausgewählte ganze Serien
        var manualSeries = items.OfType<Series>().Where(s => !highlightSet.Contains(s.Id)).ToList();
        // Neu hinzugefügte einzelne Episoden
        var episodes = items.OfType<Episode>().ToList();

        if (manualSeries.Count > 0 || episodes.Count > 0)
        {
            sb.AppendLine("📺 *Neue Serien & Folgen:*");

            foreach (var series in manualSeries)
            {
                posterItemId ??= series.Id;
                var year = series.ProductionYear.HasValue ? $" ({series.ProductionYear})" : "";
                var rating = FormatRating(series);
                sb.AppendLine($"• *{series.Name}*{year}{rating}");

                var trailer = GetTrailerUrl(series);
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"  🎞️ Trailer: {trailer}");
                }
            }

            var grouped = episodes
                .GroupBy(e => new { SeriesId = e.SeriesId, SeriesName = e.SeriesName ?? "Unbekannte Serie", Season = e.ParentIndexNumber ?? 1 });

            foreach (var group in grouped)
            {
                var seriesItem = group.Key.SeriesId != Guid.Empty ? _libraryManager.GetItemById(group.Key.SeriesId) : null;
                posterItemId ??= seriesItem != null ? seriesItem.Id : group.First().Id;

                var epNums = group.Where(e => e.IndexNumber.HasValue).Select(e => e.IndexNumber!.Value).OrderBy(n => n).Distinct().ToList();
                string epText = epNums.Count switch
                {
                    0 => "Neue Folge(n)",
                    1 => $"Folge {epNums[0]}",
                    _ when epNums.Last() - epNums.First() + 1 == epNums.Count => $"Folgen {epNums.First()}–{epNums.Last()}",
                    _ => $"Folgen {string.Join(", ", epNums)}"
                };

                var rating = seriesItem != null ? FormatRating(seriesItem) : string.Empty;
                sb.AppendLine($"• *{group.Key.SeriesName}* – Staffel {group.Key.Season} ({epText}){rating}");

                var trailer = seriesItem != null ? GetTrailerUrl(seriesItem) : null;
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"  🎞️ Trailer: {trailer}");
                }
            }
            sb.AppendLine();
        }

        if (movies.Count == 0 && manualSeries.Count == 0 && episodes.Count == 0 && highlightItems.Count == 0)
        {
            sb.AppendLine("_Aktuell keine ungesendeten Filme, Serien oder Highlights vorhanden._");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(config.JellyfinExternalUrl))
        {
            sb.AppendLine($"👉 Direkt ansehen: {config.JellyfinExternalUrl.TrimEnd('/')}");
        }

        return new NewsletterPreviewResult
        {
            Text = sb.ToString().Trim(),
            PrimaryPosterItemId = posterItemId,
            QueuedCount = currentQueue.Count,
            HighlightCount = highlightItems.Count,
            ManualCount = manualItems.Count
        };
    }

    public async Task<(bool Success, string Message)> SendNewsletterAsync(bool includeRecentFallback)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return (false, "Plugin-Konfiguration nicht geladen.");
        }

        var activeRecipients = config.Recipients.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.ChatId)).ToList();
        if (activeRecipients.Count == 0)
        {
            return (false, "Keine aktiven Empfänger konfiguriert.");
        }

        var preview = BuildPreview(includeRecentFallback);
        if (preview.QueuedCount == 0 && preview.HighlightCount == 0 && preview.ManualCount == 0)
        {
            return (false, "Keine neuen oder ausgewählten Inhalte zum Senden vorhanden.");
        }

        string? base64Image = null;
        if (preview.PrimaryPosterItemId.HasValue)
        {
            var posterItem = _libraryManager.GetItemById(preview.PrimaryPosterItemId.Value);
            var imagePath = posterItem?.GetImagePath(ImageType.Primary);
            if (!string.IsNullOrEmpty(imagePath) && File.Exists(imagePath))
            {
                var bytes = await File.ReadAllBytesAsync(imagePath);
                base64Image = Convert.ToBase64String(bytes);
            }
        }

        var client = _httpClientFactory.CreateClient();
        var baseUrl = config.WahaUrl.TrimEnd('/');
        int sentCount = 0;
        int baseDelaySec = Math.Max(0, config.DelayBetweenRecipientsSeconds);

        for (int i = 0; i < activeRecipients.Count; i++)
        {
            var recipient = activeRecipients[i];
            var chatId = FormatChatId(recipient.ChatId);
            HttpResponseMessage response;

            if (!string.IsNullOrEmpty(base64Image))
            {
                var payload = new
                {
                    session = config.WahaSession,
                    chatId,
                    caption = preview.Text,
                    file = new
                    {
                        mimetype = "image/jpeg",
                        filename = "poster.jpg",
                        data = base64Image
                    }
                };
                var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/sendImage")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrWhiteSpace(config.WahaApiKey))
                {
                    req.Headers.Add("X-Api-Key", config.WahaApiKey);
                }
                response = await client.SendAsync(req);
            }
            else
            {
                var payload = new
                {
                    session = config.WahaSession,
                    chatId,
                    text = preview.Text
                };
                var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/sendText")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrWhiteSpace(config.WahaApiKey))
                {
                    req.Headers.Add("X-Api-Key", config.WahaApiKey);
                }
                response = await client.SendAsync(req);
            }

            if (response.IsSuccessStatusCode)
            {
                sentCount++;
            }
            else
            {
                var err = await response.Content.ReadAsStringAsync();
                _logger.LogWarning("WAHA-Versand an {ChatId} fehlgeschlagen ({Status}): {Error}", chatId, response.StatusCode, err);
            }

            if (i < activeRecipients.Count - 1 && baseDelaySec > 0)
            {
                int jitterMs = Random.Shared.Next(0, 2000);
                int totalWaitMs = (baseDelaySec * 1000) + jitterMs;
                await Task.Delay(totalWaitMs);
            }
        }

        if (sentCount > 0)
        {
            List<Guid> sentNow;
            lock (_lock)
            {
                sentNow = _queuedItemIds.ToList();
                _queuedItemIds.Clear();
            }

            foreach (var id in sentNow)
            {
                if (!config.SentItemIds.Contains(id))
                {
                    config.SentItemIds.Add(id);
                }
            }

            // Liste der gesendeten IDs auf die letzten 500 begrenzen
            if (config.SentItemIds.Count > 500)
            {
                config.SentItemIds = config.SentItemIds.Skip(config.SentItemIds.Count - 500).ToList();
            }

            // Manuell ausgewählte Titel nach erfolgreichem Versand wieder entfernen
            if (config.ManualItemIds.Count > 0)
            {
                config.ManualItemIds.Clear();
            }

            if (config.ClearHighlightsAfterSend && config.HighlightedItemIds.Count > 0)
            {
                config.HighlightedItemIds.Clear();
            }

            Plugin.Instance?.SaveConfiguration();
        }

        return (sentCount > 0, $"{sentCount} von {activeRecipients.Count} Empfängern erfolgreich benachrichtigt.");
    }

    public static string FormatChatId(string input)
    {
        var clean = input.Trim();
        if (clean.Contains('@'))
        {
            return clean;
        }

        var digits = new string(clean.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00"))
        {
            digits = digits[2..];
        }
        else if (digits.StartsWith('0'))
        {
            digits = "49" + digits[1..];
        }

        return $"{digits}@c.us";
    }

    public void Dispose()
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        _debounceTimer?.Dispose();
    }
}
