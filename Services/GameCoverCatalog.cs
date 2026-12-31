using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;

namespace PS3DiscordRichPresence.Services;

// Only the PS3 title list is downloaded. Names from webMAN are matched locally.
internal sealed class GameCoverCatalog(HttpClient client, TimeProvider clock)
{
    private const string CatalogUrl = "https://www.gametdb.com/ps3tdb.txt?LANG=EN";
    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxEditions = 4;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, string> _titles = [];
    private DateTimeOffset _expires;

    internal async Task<string[]> FindEditionsAsync(string id, string? gameName, CancellationToken token)
    {
        var titles = await GetTitlesAsync(token).ConfigureAwait(false);
        // A known ID is authoritative even when webMAN reports a translated or customized name.
        var key = titles.TryGetValue(id, out var title) ? title : Normalize(gameName);
        if (key is "" or "UNKNOWN" or "PLAYSTATION 3" or "XMB" or "MULTIMAN")
            return [];

        var candidates = titles.Where(pair => pair.Key != id && pair.Value == key)
            .Select(pair => pair.Key)
            .OrderBy(candidate => candidate.StartsWith("BC", StringComparison.Ordinal) ||
                                  candidate.StartsWith("BL", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(candidate => candidate[2] == id[2] ? 0 : candidate[2] is 'E' or 'U' ? 1 : 2)
            .ThenBy(candidate => candidate, StringComparer.Ordinal)
            .ToArray();

        // Several pressings in one market must not crowd out other regions.
        return candidates.DistinctBy(candidate => candidate[2]).Concat(candidates)
            .Distinct().Take(MaxEditions).ToArray();
    }

    private async Task<Dictionary<string, string>> GetTitlesAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (clock.GetUtcNow() >= _expires)
            {
                // Keep a previously valid snapshot if a refresh fails. Retry later.
                try
                {
                    var titles = await DownloadAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    _titles = titles;
                    _expires = clock.GetUtcNow().AddDays(1);
                }
                catch (Exception error) when (error is HttpRequestException or IOException or
                                              InvalidDataException or DecoderFallbackException)
                {
                    token.ThrowIfCancellationRequested();
                    _expires = clock.GetUtcNow().AddMinutes(5);
                    Trace.TraceWarning("GameTDB title catalog is unavailable ({0}).", error.GetType().Name);
                }
            }
            return _titles;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> DownloadAsync(CancellationToken token)
    {
        using var response = await client.GetAsync(CatalogUrl, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxBytes, token).ConfigureAwait(false);
        // Read from the bounded buffer without making a second byte array and a full UTF-16 copy.
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        var header = reader.ReadLine()?.TrimStart('\uFEFF');
        if (header == null || !header.StartsWith("TITLES = ", StringComparison.Ordinal) ||
            !header.Contains("type: PS3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected PS3 title catalog header.");
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length is < 13 or > 524 || !line.AsSpan(9).StartsWith(" = ", StringComparison.Ordinal))
                continue;

            var id = line[..9];
            if (!id.All(char.IsAsciiLetterOrDigit))
                continue;

            var key = Normalize(line[12..]);
            if (key.Length == 0)
                continue;

            // Quarantine only conflicting IDs. An empty key also prevents guessing by name.
            id = id.ToUpperInvariant();
            if (!titles.TryAdd(id, key) && titles[id] != key)
                titles[id] = "";
        }
        if (titles.Count == 0)
            throw new InvalidDataException("Empty PS3 title catalog.");
        return titles;
    }

    private static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 512)
            return "";

        // Keep numbers, subtitles and qualifiers such as Demo, HD and Compact.
        var result = new StringBuilder(name.Length);
        var space = false;
        foreach (var ch in name)
        {
            if (ch is '™' or '®' or '©')
                continue;
            if (char.IsWhiteSpace(ch) || ch is ':' or '-' or '–' or '—')
            {
                space = result.Length > 0;
                continue;
            }
            if (space)
                result.Append(' ');
            space = false;
            result.Append(ch is '’' or '‘' ? '\'' : ch);
        }
        return result.ToString().ToUpperInvariant();
    }
}
