using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

public sealed record WebManReading(GameInfo? Game, bool Responded, string? Detail);

public sealed class WebManService : IDisposable
{
    private Uri _status;
    private readonly HttpClient _httpClient;
    private readonly HtmlParserService _parser = new();
    private int _misses;

    public WebManService(Config config, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (ConfigService.ParseAddress(config.Ps3Ip) is not { } address)
            throw new ArgumentException("Invalid PS3 IP address.", nameof(config));

        _status = StatusUri(address);
        _httpClient = CreateClient(handler, timeout ?? TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(4));
    }

    internal async Task<WebManReading> ReadWithDiscoveryAsync(Config config, ConsoleDiscovery discovery,
        string path, CancellationToken token)
    {
        var reading = await ReadStatusAsync(token).ConfigureAwait(false);
        if (!config.AutoDetectIp || reading.Game != null)
        {
            _misses = 0;
            await discovery.ResetAsync().ConfigureAwait(false);
            return reading;
        }

        _misses = Math.Min(2, _misses + 1);
        if (_misses < 2)
            return reading;

        var found = discovery.Check(config.Ps3Ip, token);
        if (found != null)
        {
            // The search may have taken several seconds. Confirm the page is still live.
            var endpoint = StatusUri(found);
            var verified = await ReadPageAsync(_httpClient, endpoint, _parser, true, token).ConfigureAwait(false);
            if (verified.Game == null)
                return reading with { Detail = $"{reading.Detail} Could not confirm webMAN at {found}." };
            var error = await ConfigService.SaveAddressAsync(path, config.Ps3Ip, found, token).ConfigureAwait(false);
            if (error != null)
                return reading with { Detail = $"{reading.Detail} {error}" };
            _status = endpoint;
            config.Ps3Ip = found.ToString();
            _misses = 0;
            await discovery.ResetAsync().ConfigureAwait(false);
            return verified;
        }

        return reading with { Detail = $"{reading.Detail} {discovery.Notice}" };
    }

    internal static Uri StatusUri(IPAddress address) =>
        new UriBuilder(Uri.UriSchemeHttp, address.ToString(), 80, "/cpursx.ps3").Uri;

    internal static HttpClient CreateClient(HttpMessageHandler? handler, TimeSpan timeout, TimeSpan connectTimeout)
    {
        var client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = connectTimeout
        })
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = HtmlParserService.MaxPageLength
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        return client;
    }

    public async Task<bool> IsPS3OnlineAsync(CancellationToken cancellationToken = default) =>
        (await ReadStatusAsync(cancellationToken).ConfigureAwait(false)).Game != null;

    public async Task<GameInfo?> GetGameInfoAsync(CancellationToken cancellationToken = default) =>
        (await ReadStatusAsync(cancellationToken).ConfigureAwait(false)).Game;

    public Task<WebManReading> ReadStatusAsync(CancellationToken cancellationToken = default) =>
        ReadPageAsync(_httpClient, _status, _parser, false, cancellationToken);

    internal static async Task<WebManReading> ReadPageAsync(HttpClient client, Uri status, HtmlParserService parser,
        bool discovery, CancellationToken cancellationToken)
    {
        // ResponseHeadersRead allows us to distinguish a reachable endpoint from an unreadable body.
        // The caller's budget must cover both headers and the bounded content read.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(client.Timeout);
        var responded = false;
        try
        {
            using var response = await client.GetAsync(status, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            responded = true;
            deadline.Token.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode)
                return Unavailable(true, $"HTTP {(int)response.StatusCode} while requesting the status.");

            await response.Content.LoadIntoBufferAsync(HtmlParserService.MaxPageLength, deadline.Token)
                .ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            string html;
            try
            {
                var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');
                var encoding = GetEncoding(charset, bytes);
                html = encoding.GetString(bytes).TrimStart('\uFEFF');
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                deadline.Token.ThrowIfCancellationRequested();
                return Unavailable(true, $"Invalid encoding in the status page. {ex.Message}");
            }

            if (discovery && (!html.Contains("webMAN", StringComparison.OrdinalIgnoreCase) ||
                              !html.Contains("/cpursx.ps3?up", StringComparison.OrdinalIgnoreCase)))
                return Unavailable(true, "Missing webMAN identifiers.");

            var game = parser.Parse(html);
            deadline.Token.ThrowIfCancellationRequested();
            return game is null
                ? Unavailable(true, "The response does not contain a recognized webMAN status page.")
                : new WebManReading(game, true, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable(responded, $"Timed out contacting webMAN (limit {client.Timeout.TotalSeconds:g} s).");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Unavailable(responded, $"Communication failed. {ex.Message}");
        }

        WebManReading Unavailable(bool reached, string detail)
        {
            if (discovery)
                return new WebManReading(null, reached, null);
            var message = $"{status} — {detail}";
            Trace.TraceWarning(message);
            return new WebManReading(null, reached, message);
        }
    }

    private static Encoding GetEncoding(string? charset, ReadOnlySpan<byte> bytes)
    {
        if (charset == null)
        {
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xfe, 0xff]))
                charset = "utf-32BE";
            else if (bytes.StartsWith(Encoding.UTF32.Preamble))
                charset = "utf-32";
            else if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
                charset = "utf-16BE";
            else if (bytes.StartsWith(Encoding.Unicode.Preamble))
                charset = "utf-16";
            else
                charset = "utf-8";
        }
        return CodePagesEncodingProvider.Instance.GetEncoding(charset, EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback) ?? Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }

    public void Dispose() => _httpClient.Dispose();
}
