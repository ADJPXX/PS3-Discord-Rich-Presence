using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

public sealed class GameImageService : IDisposable
{
    private sealed record CachedImage(string TitleId, string? Name, string Image, DateTimeOffset ExpiresAt);
    private sealed record PendingImage(string TitleId, string? Name, CancellationTokenSource Stop, Task<string> Search);

    private const int MaxAlternateRequests = 24;
    private static readonly string[] Regions =
        ["US", "EN", "PT", "ES", "FR", "DE", "IT", "NL", "JA", "KO", "ZH", "RU", "AU", "DK", "FI", "NO", "SE", "PL", "CZ", "HU"];

    private readonly HttpClient _httpClient;
    private readonly GameCoverCatalog _catalog;
    private readonly TimeSpan _budget;
    private readonly TimeProvider _clock;
    private readonly string? _fallbackAsset;
    private CachedImage? _lastImage;
    private PendingImage? _pending;

    public GameImageService(HttpMessageHandler? handler = null, TimeSpan? searchBudget = null,
        TimeProvider? clock = null, string? fallbackAsset = null)
    {
        _budget = searchBudget ?? TimeSpan.FromSeconds(25);
        if (_budget <= TimeSpan.Zero || _budget.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(searchBudget));
        _clock = clock ?? TimeProvider.System;
        _fallbackAsset = fallbackAsset;
        _httpClient = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _catalog = new GameCoverCatalog(_httpClient, _clock);
    }

    // Called sequentially by the monitor. Only the first poll waits for a fast cover.
    // Later polls can pick up the completed lookup without restarting the activity clock.
    internal async Task<string> GetCurrentImageAsync(GameInfo game, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_pending != null && (_pending.TitleId != game.TitleId || _pending.Name != game.Name))
            CancelPending();

        if (!HtmlParserService.IsTitleId(game.TitleId))
            return "xmb";

        var id = game.TitleId!;
        if (_pending != null)
        {
            if (!_pending.Search.IsCompleted)
                return Fallback(id);

            var completed = _pending;
            _pending = null;
            completed.Stop.Dispose();
            return await completed.Search.ConfigureAwait(false);
        }

        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var search = GetImageAsync(id, game.Name, stop.Token);
        try
        {
            return await search.WaitAsync(TimeSpan.FromSeconds(3), _clock, stop.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _pending = new PendingImage(id, game.Name, stop, search);
            return Fallback(id);
        }
        finally
        {
            if (_pending == null)
                stop.Dispose();
        }
    }

    public Task<string> GetImageAsync(string? titleId, CancellationToken cancellationToken = default) =>
        GetImageAsync(titleId, null, cancellationToken);

    public async Task<string> GetImageAsync(string? titleId, string? gameName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HtmlParserService.IsTitleId(titleId))
            return "xmb";

        var cached = Volatile.Read(ref _lastImage);
        if (cached != null && cached.TitleId.Equals(titleId, StringComparison.OrdinalIgnoreCase) &&
            cached.Name == gameName && cached.ExpiresAt > _clock.GetUtcNow())
            return cached.Image;

        var id = titleId!.ToUpperInvariant();
        string? image = null;
        var lifetime = TimeSpan.FromMinutes(1);
        using var deadline = new CancellationTokenSource(_budget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            foreach (var region in Regions)
            {
                image = await TryCoverAsync(id, region, linked.Token).ConfigureAwait(false);
                if (image != null)
                    break;
            }

            if (image == null)
            {
                var editions = await _catalog.FindEditionsAsync(id, gameName, linked.Token).ConfigureAwait(false);
                foreach (var (edition, region) in AlternateCovers(editions).Take(MaxAlternateRequests))
                {
                    image = await TryCoverAsync(edition, region, linked.Token).ConfigureAwait(false);
                    if (image != null)
                        break;
                }
            }

            // Avoid repeating a complete regional search every minute for missing art.
            lifetime = image == null ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Trace.TraceWarning(deadline.IsCancellationRequested
                ? "Timed out while searching GameTDB for the cover."
                : "GameTDB canceled the cover request.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            Trace.TraceWarning("GameTDB request failed: {0}", ex.GetType().Name);
        }

        cancellationToken.ThrowIfCancellationRequested();
        image ??= Fallback(id);
        Volatile.Write(ref _lastImage, new CachedImage(id, gameName, image, _clock.GetUtcNow() + lifetime));
        return image;
    }

    private static IEnumerable<(string Id, string Region)> AlternateCovers(string[] editions)
    {
        // Try each edition's home market before spending requests on other languages.
        static string Market(string id) => id[2] switch
        {
            'U' => "US",
            'J' => "JA",
            'K' => "KO",
            'A' or 'H' => "ZH",
            _ => "EN"
        };
        foreach (var id in editions)
            yield return (id, Market(id));
        foreach (var region in Regions)
            foreach (var id in editions)
                if (region != Market(id))
                    yield return (id, region);
    }

    private async Task<string?> TryCoverAsync(string id, string region, CancellationToken token)
    {
        var url = $"https://art.gametdb.com/ps3/cover/{region}/{id}.jpg";
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.NoContent)
            return null;

        // Stop on server errors and rate limits instead of multiplying requests across editions.
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength == 0)
            return null;
        var type = response.Content.Headers.ContentType?.MediaType;
        return type == null || type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(type, "application/octet-stream", StringComparison.OrdinalIgnoreCase) ? url : null;
    }

    private string Fallback(string id) => _fallbackAsset ?? id.ToLowerInvariant();

    private void CancelPending()
    {
        if (_pending == null)
            return;
        _pending.Stop.Cancel();
        _pending.Stop.Dispose();
        _pending = null;
    }

    public void Dispose()
    {
        CancelPending();
        _httpClient.Dispose();
    }
}
