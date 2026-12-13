using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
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
        if (config == null || !config.AutoSendEnabled)
        {
            return;
        }

        if (e.Item is not Movie && e.Item is not Episode)
        {
            return;
        }

        // Prüfen, ob die Bibliothek aktiviert ist (falls Filter gesetzt)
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

    public NewsletterPreviewResult BuildPreview(bool includeRecentFallback = true)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        List<Guid> currentQueue;
        lock (_lock)
        {
            currentQueue = _queuedItemIds.ToList();
        }

        var items = currentQueue
            .Select(id => _libraryManager.GetItemById(id))
            .Where(i => i != null)
            .Cast<BaseItem>()
            .ToList();

        // Fallback für die Vorschau in der UI, falls Warteschlange gerade leer ist
        if (items.Count == 0 && includeRecentFallback)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsVirtualItem = false,
                Recursive = true,
                OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
                Limit = 10
            };

            if (config.EnabledLibraryIds.Count > 0)
            {
                query.AncestorIds = config.EnabledLibraryIds.ToArray();
            }

            items = _libraryManager.GetItemList(query);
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

        // 1. Highlights ganz oben
        if (highlightItems.Count > 0)
        {
            sb.AppendLine("🔥 *HIGHLIGHT-EMPFEHLUNG*");
            foreach (var hl in highlightItems)
            {
                posterItemId ??= hl.Id;
                var year = hl.ProductionYear.HasValue ? $" ({hl.ProductionYear})" : "";
                var rating = hl.CommunityRating.HasValue ? $" | ⭐ {hl.CommunityRating:0.0}" : "";
                sb.AppendLine($"★ *{hl.Name}*{year}{rating}");
                if (!string.IsNullOrWhiteSpace(hl.Overview))
                {
                    var shortDesc = hl.Overview.Length > 140 ? hl.Overview[..137] + "..." : hl.Overview;
                    sb.AppendLine($"_{shortDesc}_");
                }
            }
            sb.AppendLine();
        }

        // 2. Filme (ohne doppelte Highlights)
        var highlightSet = config.HighlightedItemIds.ToHashSet();
        var movies = items.OfType<Movie>().Where(m => !highlightSet.Contains(m.Id)).ToList();
        if (movies.Count > 0)
        {
            sb.AppendLine("🎥 *Neue Filme:*");
            foreach (var movie in movies)
            {
                posterItemId ??= movie.Id;
                var year = movie.ProductionYear.HasValue ? $" ({movie.ProductionYear})" : "";
                var rating = movie.CommunityRating.HasValue ? $" | ⭐ {movie.CommunityRating:0.0}" : "";
                sb.AppendLine($"• *{movie.Name}*{year}{rating}");
            }
            sb.AppendLine();
        }

        // 3. Serien-Episoden intelligent nach Serie + Staffel gruppieren
        var episodes = items.OfType<Episode>().ToList();
        if (episodes.Count > 0)
        {
            sb.AppendLine("📺 *Neue Serien & Folgen:*");
            var grouped = episodes
                .GroupBy(e => new { SeriesId = e.SeriesId, SeriesName = e.SeriesName ?? "Unbekannte Serie", Season = e.ParentIndexNumber ?? 1 });

            foreach (var group in grouped)
            {
                posterItemId ??= group.Key.SeriesId != Guid.Empty ? group.Key.SeriesId : group.First().Id;
                var epNums = group.Where(e => e.IndexNumber.HasValue).Select(e => e.IndexNumber!.Value).OrderBy(n => n).Distinct().ToList();
                string epText = epNums.Count switch
                {
                    0 => "Neue Folge(n)",
                    1 => $"Folge {epNums[0]}",
                    _ when epNums.Last() - epNums.First() + 1 == epNums.Count => $"Folgen {epNums.First()}–{epNums.Last()}",
                    _ => $"Folgen {string.Join(", ", epNums)}"
                };
                sb.AppendLine($"• *{group.Key.SeriesName}* – Staffel {group.Key.Season} ({epText})");
            }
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
            HighlightCount = highlightItems.Count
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
        if (preview.QueuedCount == 0 && preview.HighlightCount == 0 && !includeRecentFallback)
        {
            return (false, "Keine neuen Inhalte in der Warteschlange.");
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

        foreach (var recipient in activeRecipients)
        {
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
        }

        if (sentCount > 0)
        {
            lock (_lock)
            {
                _queuedItemIds.Clear();
            }

            if (config.ClearHighlightsAfterSend && config.HighlightedItemIds.Count > 0)
            {
                config.HighlightedItemIds.Clear();
                Plugin.Instance?.SaveConfiguration();
            }
        }

        return (sentCount > 0, $"{sentCount} von {activeRecipients.Count} Empfängern erfolgreich benachrichtigt.");
    }

    public static string FormatChatId(string input)
    {
        var clean = input.Trim();
        if (clean.Contains('@'))
        {
            return clean; // bereits z.B. ...@c.us, ...@g.us oder ...@newsletter
        }

        // Nur Ziffern behalten und deutsche 017x-Nummern automatisch auf 4917x umstellen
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
