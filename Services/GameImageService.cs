using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

public sealed class GameImageService : IDisposable
{
    private readonly record struct CoverKey(string Id, string? Name)
    {
        public static CoverKey Create(string id, string? name) =>
            new(id.ToUpperInvariant(), name is { Length: <= 512 } ? name : null);
    }

    private sealed record CachedImage(string? Url, DateTimeOffset RetryAt, DateTimeOffset ExpiresAt);
    private sealed record PendingImage(CoverKey Key, CancellationTokenSource Stop, Task<string> Search);

    private const int CacheCapacity = 16;
    private const int MaxAlternateRequests = 24;
    private static readonly string[] Regions =
        ["US", "EN", "PT", "ES", "FR", "DE", "IT", "NL", "JA", "KO", "ZH", "RU", "AU", "DK", "FI", "NO", "SE", "PL", "CZ", "HU"];

    private readonly HttpClient _httpClient;
    private readonly GameCoverCatalog _catalog;
    private readonly TimeSpan _budget;
    private readonly TimeProvider _clock;
    private readonly string? _fallbackAsset;
    private readonly Dictionary<CoverKey, CachedImage> _cache = [];
    private DateTimeOffset _pausedUntil;
    private PendingImage? _pending;

    public GameImageService(HttpMessageHandler? handler = null, TimeSpan? searchBudget = null,
        TimeProvider? clock = null, string? fallbackAsset = null)
    {
        _budget = searchBudget ?? TimeSpan.FromSeconds(25);
        if (_budget <= TimeSpan.Zero || _budget.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(searchBudget));
        _clock = clock ?? TimeProvider.System;
        _fallbackAsset = fallbackAsset;
        _httpClient = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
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
        if (!HtmlParserService.IsTitleId(game.TitleId))
        {
            CancelPending();
            return "xmb";
        }

        var key = CoverKey.Create(game.TitleId!, game.Name);
        if (_pending is { } pending)
        {
            if (pending.Key != key || pending.Stop.IsCancellationRequested)
                CancelPending();
            else if (!pending.Search.IsCompleted)
                return ReadCache(key).Image?.Url ?? Fallback(key.Id);
            else
            {
                _pending = null;
                pending.Stop.Dispose();
                await pending.Search.ConfigureAwait(false);
            }
        }

        var (ready, previous) = ReadCache(key);
        if (ready)
            return previous?.Url ?? Fallback(key.Id);

        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var search = SearchAsync(key, previous, stop.Token);
        try
        {
            // Refresh a known image without replacing it with the generic icon while waiting.
            if (previous?.Url != null && !search.IsCompleted)
            {
                _pending = new PendingImage(key, stop, search);
                return previous.Url;
            }
            return await search.WaitAsync(TimeSpan.FromSeconds(3), _clock, stop.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _pending = new PendingImage(key, stop, search);
            return Fallback(key.Id);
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

        var key = CoverKey.Create(titleId!, gameName);
        var (ready, previous) = ReadCache(key);
        return ready ? previous?.Url ?? Fallback(key.Id) :
            await SearchAsync(key, previous, cancellationToken).ConfigureAwait(false);
    }

    private (bool Ready, CachedImage? Image) ReadCache(CoverKey key)
    {
        var now = _clock.GetUtcNow();
        lock (_cache)
        {
            _cache.TryGetValue(key, out var image);
            if (image?.ExpiresAt <= now)
                image = null;
            return (_pausedUntil > now || image?.RetryAt > now, image);
        }
    }

    // Another lookup can receive Retry-After while this one waits for a region.
    private bool RequestsPaused()
    {
        lock (_cache)
            return _pausedUntil > _clock.GetUtcNow();
    }

    private async Task<string> SearchAsync(CoverKey key, CachedImage? previous, CancellationToken cancellationToken)
    {
        var (id, gameName) = key;
        string? image = null;
        bool completed = false;
        using var deadline = new CancellationTokenSource(_budget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            foreach (var region in Regions)
            {
                if (RequestsPaused())
                    break;
                image = await TryCoverAsync(id, region, linked.Token).ConfigureAwait(false);
                if (image != null)
                    break;
            }

            if (image == null && !RequestsPaused())
            {
                var editions = await _catalog.FindEditionsAsync(id, gameName, linked.Token).ConfigureAwait(false);
                foreach (var (edition, region) in AlternateCovers(editions).Take(MaxAlternateRequests))
                {
                    if (RequestsPaused())
                        break;
                    image = await TryCoverAsync(edition, region, linked.Token).ConfigureAwait(false);
                    if (image != null)
                        break;
                }
            }

            completed = !RequestsPaused();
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
        var now = _clock.GetUtcNow();
        // A transient error must not extend the hard expiry of the previous cover.
        CachedImage result;
        if (image != null)
            result = new CachedImage(image, now.AddHours(1), now.AddHours(2));
        else if (!completed && previous?.Url != null && previous.ExpiresAt > now)
            result = previous with { RetryAt = now.AddMinutes(1) };
        else
        {
            var retryAt = now.AddMinutes(completed ? 5 : 1);
            result = new CachedImage(null, retryAt, retryAt);
        }
        lock (_cache)
        {
            // An older failed lookup must not invalidate a concurrent success for this title.
            if (image == null && _cache.TryGetValue(key, out var current) && !ReferenceEquals(current, previous) &&
                current.Url != null && current.ExpiresAt > now)
                return current.Url;

            if (_cache.Count >= CacheCapacity && !_cache.ContainsKey(key))
                _cache.Remove(_cache.MinBy(pair => pair.Value.ExpiresAt).Key);
            _cache[key] = result;
        }
        return result.Url ?? Fallback(id);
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
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter != null)
        {
            var now = _clock.GetUtcNow();
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? retry?.Date - now ?? TimeSpan.FromMinutes(1);
            var until = now.AddSeconds(Math.Clamp(delay.TotalSeconds, 60, 86400));
            lock (_cache)
                if (_pausedUntil < until)
                    _pausedUntil = until;
        }
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength == 0)
            return null;
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type != null && !type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return null;
            if (response.Content.Headers.ContentLength > 0)
                return url;
        }

        // Unlabelled maintenance pages and empty chunked replies can also return HTTP 200.
        // Check just the signature instead of downloading the entire cover.
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var header = new byte[12];
        var count = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, token)
            .ConfigureAwait(false);
        var bytes = header.AsSpan(0, count);
        var isImage = bytes is [0xff, 0xd8, 0xff, ..] or [0x89, 0x50, 0x4e, 0x47, ..] ||
                      bytes.StartsWith("GIF8"u8) ||
                      bytes.StartsWith("RIFF"u8) && bytes.Length == 12 && bytes[8..].SequenceEqual("WEBP"u8);
        return isImage ? url : null;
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
