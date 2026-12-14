using System.Linq;
using System.Net.Http;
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

public class NewsletterPreviewItemDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

public class NewsletterPreviewResult
{
    public string Text { get; set; } = string.Empty;
    public Guid? PrimaryPosterItemId { get; set; }
    public int QueuedCount { get; set; }
    public int HighlightCount { get; set; }
    public int ManualCount { get; set; }
    public List<NewsletterPreviewItemDto> Items { get; set; } = new();
}

public class MediaSearchResultDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string MediaType { get; set; } = string.Empty;
    public int? ProductionYear { get; set; }
}

public class NewsletterService : IDisposable
{
    private const string ExclusiveLibraryName = "Heimkino Premieren";
    private static readonly TimeSpan MaxNewItemAge = TimeSpan.FromHours(24);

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
        _libraryManager.ItemUpdated += OnItemUpdated;
    }

    private static bool IsPhysicalMediaFile(BaseItem? item)
    {
        if (item == null || item.IsVirtualItem)
        {
            return false;
        }

        if (item is Episode ep)
        {
            return !string.IsNullOrWhiteSpace(ep.Path);
        }

        if (item is Movie mov)
        {
            return !string.IsNullOrWhiteSpace(mov.Path);
        }

        return true;
    }

    private static bool IsAvailableMedia(BaseItem? item)
    {
        if (!IsPhysicalMediaFile(item))
        {
            return false;
        }

        if (item is Episode ep)
        {
            return File.Exists(ep.Path)
                && (!ep.RunTimeTicks.HasValue || ep.RunTimeTicks.Value > 0);
        }

        if (item is Movie mov)
        {
            return File.Exists(mov.Path);
        }

        return true;
    }

    private static bool IsRecentlyAdded(BaseItem item)
    {
        if (item.DateCreated == default)
        {
            return true;
        }

        var createdUtc = item.DateCreated.Kind == DateTimeKind.Utc
            ? item.DateCreated
            : item.DateCreated.ToUniversalTime();

        return (DateTime.UtcNow - createdUtc) <= MaxNewItemAge;
    }

    private string GetLibraryName(BaseItem item, string fallback = "Filme")
    {
        var collectionFolder = _libraryManager
            .GetCollectionFolders(item)
            .FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.Name));

        if (collectionFolder != null)
        {
            return collectionFolder.Name.Trim();
        }

        var topParent = item.GetTopParent();
        if (topParent != null && !string.IsNullOrWhiteSpace(topParent.Name))
        {
            return topParent.Name.Trim();
        }

        return fallback;
    }

    private bool IsExclusivePremiereMovie(Movie movie)
    {
        var libraryName = GetLibraryName(movie, string.Empty);
        return !string.IsNullOrWhiteSpace(libraryName)
            && string.Equals(libraryName, ExclusiveLibraryName, StringComparison.OrdinalIgnoreCase);
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        HandleLibraryItemChange(e.Item, isUpdate: false);
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs e)
    {
        HandleLibraryItemChange(e.Item, isUpdate: true);
    }

    private void HandleLibraryItemChange(BaseItem? item, bool isUpdate)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null || item == null)
        {
            return;
        }

        if (item is not Movie && item is not Episode)
        {
            return;
        }

        if (!IsAvailableMedia(item))
        {
            return;
        }

        if (!IsRecentlyAdded(item))
        {
            return;
        }

        if (config.SentItemIds.Contains(item.Id))
        {
            return;
        }

        if (config.EnabledLibraryIds.Count > 0)
        {
            var matchedLibraryId = _libraryManager
                .GetCollectionFolders(item)
                .Select(f => f.Id)
                .FirstOrDefault(id => config.EnabledLibraryIds.Contains(id));

            if (matchedLibraryId == Guid.Empty)
            {
                var topParent = item.GetTopParent();
                if (topParent == null || !config.EnabledLibraryIds.Contains(topParent.Id))
                {
                    return;
                }
            }
        }

        lock (_lock)
        {
            bool addedNew = _queuedItemIds.Add(item.Id);

            if (isUpdate && !addedNew)
            {
                return;
            }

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

    public bool RemovePreviewItem(Guid itemId, bool markAsSent = true)
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return false;
        }

        bool removed = false;

        lock (_lock)
        {
            if (_queuedItemIds.Remove(itemId))
            {
                removed = true;
            }
        }

        if (config.ManualItemIds.Remove(itemId))
        {
            removed = true;
        }

        if (config.HighlightedItemIds.Remove(itemId))
        {
            removed = true;
        }

        if (markAsSent && !config.SentItemIds.Contains(itemId))
        {
            config.SentItemIds.Add(itemId);
            if (config.SentItemIds.Count > 500)
            {
                config.SentItemIds = config.SentItemIds.Skip(config.SentItemIds.Count - 500).ToList();
            }
            removed = true;
        }

        if (removed)
        {
            Plugin.Instance?.SaveConfiguration();
        }

        return removed;
    }

    public void ClearQueue()
    {
        var config = Plugin.Instance?.Configuration;
        lock (_lock)
        {
            _queuedItemIds.Clear();
        }

        if (config != null)
        {
            config.ManualItemIds.Clear();
            Plugin.Instance?.SaveConfiguration();
        }
    }

    public List<MediaSearchResultDto> SearchMedia(string query, bool includeEpisodes = true)
    {
        var trimmed = (query ?? string.Empty).Trim();
        if (trimmed.Length < 1)
        {
            return new List<MediaSearchResultDto>();
        }

        var includeKinds = includeEpisodes
            ? new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode }
            : new[] { BaseItemKind.Movie, BaseItemKind.Series };

        var candidates = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = includeKinds,
            IsVirtualItem = false,
            Recursive = true
        });

        var terms = trimmed
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var results = new List<MediaSearchResultDto>();

        foreach (var item in candidates)
        {
            if (!IsAvailableMedia(item) && item is not Series)
            {
                continue;
            }

            if (item is Episode ep)
            {
                var seriesName = ResolveSeries(ep)?.Name ?? ep.SeriesName ?? string.Empty;
                var seasonNum = ep.ParentIndexNumber ?? 0;
                var epNum = ep.IndexNumber ?? 0;
                var epTitle = ep.Name ?? string.Empty;
                var codeTag = seasonNum > 0 && epNum > 0
                    ? $"S{seasonNum:00}E{epNum:00} {seasonNum}x{epNum:00}"
                    : string.Empty;

                var searchableEp = $"{seriesName} {epTitle} {codeTag} Staffel {seasonNum} Folge {epNum}";
                bool matchesAll = terms.All(t => searchableEp.Contains(t, StringComparison.OrdinalIgnoreCase));
                if (!matchesAll)
                {
                    continue;
                }

                var codeLabel = seasonNum > 0 && epNum > 0
                    ? $"S{seasonNum:00}E{epNum:00}"
                    : $"Staffel {seasonNum}, Folge {epNum}";

                results.Add(new MediaSearchResultDto
                {
                    Id = ep.Id,
                    Name = !string.IsNullOrWhiteSpace(epTitle) ? epTitle : $"Folge {epNum}",
                    Subtitle = $"{seriesName} • {codeLabel}",
                    MediaType = "Episode",
                    ProductionYear = ep.ProductionYear ?? ResolveSeries(ep)?.ProductionYear
                });
            }
            else if (item is Movie or Series)
            {
                var searchable = $"{item.Name} {item.OriginalTitle} {item.ProductionYear}";
                bool matchesAll = terms.All(t => searchable.Contains(t, StringComparison.OrdinalIgnoreCase));
                if (!matchesAll)
                {
                    continue;
                }

                results.Add(new MediaSearchResultDto
                {
                    Id = item.Id,
                    Name = item.Name,
                    Subtitle = item is Series
                        ? $"Serie{(item.ProductionYear.HasValue ? $" ({item.ProductionYear})" : string.Empty)}"
                        : $"Film{(item.ProductionYear.HasValue ? $" ({item.ProductionYear})" : string.Empty)}",
                    MediaType = item is Series ? "Series" : "Movie",
                    ProductionYear = item.ProductionYear
                });
            }
        }

        return results
            .OrderBy(r => r.MediaType == "Episode" ? 1 : 0)
            .ThenBy(r => r.Subtitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToList();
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

    private static int GetSeasonCount(Series series)
    {
        var availableEpisodeSeasons = series.GetRecursiveChildren()
            .OfType<Episode>()
            .Where(e => IsAvailableMedia(e) && (e.ParentIndexNumber ?? 0) > 0)
            .Select(e => e.ParentIndexNumber!.Value)
            .Distinct()
            .Count();

        if (availableEpisodeSeasons > 0)
        {
            return availableEpisodeSeasons;
        }

        var seasons = series.GetRecursiveChildren()
            .OfType<Season>()
            .Where(s => !s.IsVirtualItem && (s.IndexNumber ?? 0) > 0)
            .Select(s => s.IndexNumber!.Value)
            .Distinct()
            .Count();

        return Math.Max(1, seasons);
    }

    private static bool IsCompleteNewSeries(Series series, IReadOnlyCollection<Episode> queuedEpisodes)
    {
        if (queuedEpisodes.Count < 2)
        {
            return false;
        }

        var allAvailableSeriesEpisodes = series.GetRecursiveChildren()
            .OfType<Episode>()
            .Where(e => IsAvailableMedia(e) && (e.ParentIndexNumber ?? 0) > 0)
            .ToList();

        if (allAvailableSeriesEpisodes.Count < 2)
        {
            return false;
        }

        var queuedIds = queuedEpisodes.Select(e => e.Id).ToHashSet();

        bool hasSeasonOne = queuedEpisodes.Any(e => (e.ParentIndexNumber ?? 1) == 1);
        bool allEpisodesAreNew = allAvailableSeriesEpisodes.All(e => queuedIds.Contains(e.Id));

        return hasSeasonOne && allEpisodesAreNew;
    }

    private Series? ResolveSeries(Episode ep)
    {
        if (ep.SeriesId != Guid.Empty && _libraryManager.GetItemById(ep.SeriesId) is Series byId)
        {
            return byId;
        }

        return ep.Series ?? ep.FindParent<Series>();
    }

    private string BuildItemSubtitle(BaseItem item)
    {
        if (item is Episode ep)
        {
            var sName = ResolveSeries(ep)?.Name ?? ep.SeriesName ?? "Serie";
            var sNum = ep.ParentIndexNumber ?? 0;
            var eNum = ep.IndexNumber ?? 0;
            var code = sNum > 0 && eNum > 0 ? $"S{sNum:00}E{eNum:00}" : $"S{sNum}E{eNum}";
            return $"{sName} • {code}";
        }

        if (item is Series)
        {
            return item.ProductionYear.HasValue ? $"Serie ({item.ProductionYear})" : "Serie";
        }

        return item.ProductionYear.HasValue ? $"Film ({item.ProductionYear})" : "Film";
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
            .Where(i => IsAvailableMedia(i))
            .Cast<BaseItem>()
            .ToList();

        var manualItems = config.ManualItemIds
            .Select(id => _libraryManager.GetItemById(id))
            .Where(i => IsAvailableMedia(i))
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
            .Where(i => IsAvailableMedia(i) || i is Series)
            .Cast<BaseItem>()
            .ToList();

        var previewEntries = new List<NewsletterPreviewItemDto>();
        var addedPreviewIds = new HashSet<Guid>();

        foreach (var hl in highlightItems)
        {
            if (addedPreviewIds.Add(hl.Id))
            {
                previewEntries.Add(new NewsletterPreviewItemDto
                {
                    Id = hl.Id,
                    Name = hl.Name,
                    Subtitle = BuildItemSubtitle(hl),
                    MediaType = hl is Episode ? "Episode" : hl is Series ? "Series" : "Movie",
                    Source = "Highlight"
                });
            }
        }

        foreach (var mItem in manualItems)
        {
            if (addedPreviewIds.Add(mItem.Id))
            {
                previewEntries.Add(new NewsletterPreviewItemDto
                {
                    Id = mItem.Id,
                    Name = mItem.Name,
                    Subtitle = BuildItemSubtitle(mItem),
                    MediaType = mItem is Episode ? "Episode" : mItem is Series ? "Series" : "Movie",
                    Source = "Manuell"
                });
            }
        }

        foreach (var qItem in items)
        {
            if (addedPreviewIds.Add(qItem.Id))
            {
                previewEntries.Add(new NewsletterPreviewItemDto
                {
                    Id = qItem.Id,
                    Name = qItem.Name,
                    Subtitle = BuildItemSubtitle(qItem),
                    MediaType = qItem is Episode ? "Episode" : qItem is Series ? "Series" : "Movie",
                    Source = "Warteschlange"
                });
            }
        }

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
                var seasonInfo = string.Empty;
                if (hl is Series hlSeries)
                {
                    int seasonCount = GetSeasonCount(hlSeries);
                    seasonInfo = seasonCount == 1 ? " – 1 Staffel" : $" – {seasonCount} Staffeln";
                }

                sb.AppendLine($"★ *{hl.Name}*{year}{seasonInfo}{rating}");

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

        var candidateMovies = items.OfType<Movie>().Where(m => !highlightSet.Contains(m.Id)).ToList();
        var exclusiveMovies = candidateMovies.Where(IsExclusivePremiereMovie).ToList();
        var standardMovies = candidateMovies.Where(m => !IsExclusivePremiereMovie(m)).ToList();

        if (exclusiveMovies.Count > 0)
        {
            sb.AppendLine("🌟 *Exklusive Heimkino-Premiere*");
            foreach (var movie in exclusiveMovies)
            {
                posterItemId ??= movie.Id;
                var year = movie.ProductionYear.HasValue ? $" ({movie.ProductionYear})" : "";
                var rating = FormatRating(movie);
                sb.AppendLine($"★ *{movie.Name}*{year}{rating}");

                if (!string.IsNullOrWhiteSpace(movie.Overview))
                {
                    var shortDesc = movie.Overview.Length > 140 ? movie.Overview[..137] + "..." : movie.Overview;
                    sb.AppendLine($"_{shortDesc}_");
                }

                var trailer = GetTrailerUrl(movie);
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"  🎞️ Trailer: {trailer}");
                }
            }
            sb.AppendLine();
        }

        var moviesByLibrary = standardMovies
            .GroupBy(m => GetLibraryName(m, "Filme"))
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var libGroup in moviesByLibrary)
        {
            sb.AppendLine($"🎥 *Neu in {libGroup.Key}:*");
            foreach (var movie in libGroup)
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

        var manualSeries = items.OfType<Series>().Where(s => !highlightSet.Contains(s.Id)).ToList();
        var episodes = items.OfType<Episode>().ToList();

        var autoCompleteSeries = new List<Series>();
        var remainingEpisodes = new List<Episode>();

        foreach (var seriesGroup in episodes.GroupBy(e => ResolveSeries(e)?.Id ?? e.SeriesId))
        {
            var sampleEp = seriesGroup.First();
            var seriesObj = ResolveSeries(sampleEp);

            if (seriesObj != null)
            {
                if (highlightSet.Contains(seriesObj.Id) || manualSeries.Any(ms => ms.Id == seriesObj.Id))
                {
                    continue;
                }

                var groupEpisodes = seriesGroup.ToList();
                if (IsCompleteNewSeries(seriesObj, groupEpisodes))
                {
                    autoCompleteSeries.Add(seriesObj);
                }
                else
                {
                    remainingEpisodes.AddRange(groupEpisodes);
                }
            }
            else
            {
                remainingEpisodes.AddRange(seriesGroup);
            }
        }

        var allCompleteSeries = manualSeries
            .Concat(autoCompleteSeries)
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            .ToList();

        if (allCompleteSeries.Count > 0 || remainingEpisodes.Count > 0)
        {
            sb.AppendLine("📺 *Neue Serien & Folgen:*");

            foreach (var series in allCompleteSeries)
            {
                posterItemId ??= series.Id;
                var year = series.ProductionYear.HasValue ? $" ({series.ProductionYear})" : "";
                var rating = FormatRating(series);
                int seasonCount = GetSeasonCount(series);
                string seasonText = seasonCount == 1 ? "1 Staffel" : $"{seasonCount} Staffeln";

                sb.AppendLine($"• *{series.Name}*{year} – {seasonText}{rating}");

                var trailer = GetTrailerUrl(series);
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"  🎞️ Trailer: {trailer}");
                }
            }

            var grouped = remainingEpisodes
                .GroupBy(e =>
                {
                    var s = ResolveSeries(e);
                    return new
                    {
                        SeriesId = s?.Id ?? e.SeriesId,
                        SeriesName = s?.Name ?? e.SeriesName ?? "Unbekannte Serie",
                        Season = e.ParentIndexNumber ?? 1
                    };
                });

            foreach (var group in grouped)
            {
                var seriesItem = group.Key.SeriesId != Guid.Empty ? _libraryManager.GetItemById(group.Key.SeriesId) : null;
                posterItemId ??= seriesItem != null ? seriesItem.Id : group.First().Id;

                var orderedEpisodes = group
                    .OrderBy(e => e.IndexNumber ?? int.MaxValue)
                    .ToList();

                var epNums = orderedEpisodes
                    .Where(e => e.IndexNumber.HasValue)
                    .Select(e => e.IndexNumber!.Value)
                    .Distinct()
                    .ToList();

                string epText;
                if (orderedEpisodes.Count == 1)
                {
                    var singleEp = orderedEpisodes[0];
                    var epNumText = singleEp.IndexNumber.HasValue ? $"Folge {singleEp.IndexNumber.Value}" : "Neue Folge";
                    var epTitle = !string.IsNullOrWhiteSpace(singleEp.Name) ? $" („{singleEp.Name.Trim()}“)" : string.Empty;
                    epText = $"{epNumText}{epTitle} von Staffel {group.Key.Season}";
                }
                else
                {
                    string rangeText = epNums.Count switch
                    {
                        0 => "Neue Folgen",
                        1 => $"Folge {epNums[0]}",
                        _ when epNums.Last() - epNums.First() + 1 == epNums.Count => $"Folgen {epNums.First()}–{epNums.Last()}",
                        _ => $"Folgen {string.Join(", ", epNums)}"
                    };
                    epText = $"{rangeText} von Staffel {group.Key.Season}";
                }

                var rating = seriesItem != null ? FormatRating(seriesItem) : string.Empty;
                sb.AppendLine($"• *{group.Key.SeriesName}* – {epText}{rating}");

                var trailer = seriesItem != null ? GetTrailerUrl(seriesItem) : null;
                if (!string.IsNullOrEmpty(trailer))
                {
                    sb.AppendLine($"  🎞️ Trailer: {trailer}");
                }
            }
            sb.AppendLine();
        }

        if (exclusiveMovies.Count == 0 && standardMovies.Count == 0 && allCompleteSeries.Count == 0 && remainingEpisodes.Count == 0 && highlightItems.Count == 0)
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
            QueuedCount = items.Count,
            HighlightCount = highlightItems.Count,
            ManualCount = manualItems.Count,
            Items = previewEntries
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

            if (config.SentItemIds.Count > 500)
            {
                config.SentItemIds = config.SentItemIds.Skip(config.SentItemIds.Count - 500).ToList();
            }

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
        _libraryManager.ItemUpdated -= OnItemUpdated;
        _debounceTimer?.Dispose();
    }
}
