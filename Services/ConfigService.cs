using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

public static class ConfigService
{
    internal static string JsonPath { get; } = Path.Combine(AppContext.BaseDirectory, "PS3config.json");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    // StreamReader's BOM detection switches to a replacement decoder. Reject damaged
    // input before discovery can persist replacement characters into the user's file.
    private static readonly Encoding[] BomEncodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
        new UTF8Encoding(true, true)
    ];
    private static readonly JsonSerializerOptions TemplateOptions = new() { WriteIndented = true };
    // Task.Delay's maximum finite timeout is UInt32.MaxValue - 1 milliseconds.
    internal const int MaximumDelaySeconds = (int)((uint.MaxValue - 1L) / 1000);
    internal const int MaximumFileBytes = 64 * 1024;

    public static Task<Config> ReadJsonAsync(CancellationToken token, Action<string>? onWaiting = null) =>
        Task.Run(() => ReadJsonAsync(JsonPath, TimeSpan.FromSeconds(1), token, onWaiting), token);

    internal static Task<Config> ReadJsonAsync(Action<string, bool> onWaiting, ConsoleDiscovery discovery, CancellationToken token) =>
        ReadJsonAsync(JsonPath, TimeSpan.FromSeconds(1), onWaiting, token, discovery: discovery);

    internal static Task<Config> ReadJsonAsync(
        string path, TimeSpan pollInterval, CancellationToken token, Action<string>? onWaiting = null,
        Func<string, CancellationToken, Task<string>>? readText = null) =>
        ReadJsonAsync(path, pollInterval, (message, _) => onWaiting?.Invoke(message), token, readText);

    internal static async Task<Config> ReadJsonAsync(
        string path, TimeSpan pollInterval, Action<string, bool> onWaiting, CancellationToken token,
        Func<string, CancellationToken, Task<string>>? readText = null, ConsoleDiscovery? discovery = null)
    {
        (string Message, bool HideToTray)? lastNotice = null;
        var awaitingTemplate = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string message;
            bool hideToTray = true;
            try
            {
                try
                {
                    // On Windows this sharing mode excludes an in-place writer for the entire read.
                    var json = readText == null
                        ? (await ReadSnapshotAsync(path, token).ConfigureAwait(false)).Text
                        : await readText(path, token).ConfigureAwait(false);
                    awaitingTemplate = false;
                    using var document = JsonDocument.Parse(json);
                    Config? config;
                    try
                    {
                        hideToTray = ReadTrayPreference(document.RootElement);
                        config = document.RootElement.Deserialize<Config>();
                    }
                    catch (InvalidOperationException ex)
                    {
                        // JsonDocument defers decoding escaped property names until access.
                        throw new InvalidDataException("Invalid Unicode in configuration JSON.", ex);
                    }
                    if (config is null)
                        throw new InvalidDataException("Enter a valid IP address in Ip.");
                    if (config.ClientId <= 0)
                        throw new InvalidDataException("ClientId must be a positive integer.");

                    var ip = ParseAddress(config.Ps3Ip);
                    if (ip == null && config.AutoDetectIp && discovery != null)
                    {
                        ip = discovery.Check(config.Ps3Ip, token);
                        if (ip == null)
                            throw new InvalidDataException($"{discovery.Notice} Enter a valid IP address in Ip.");
                        if (await SaveAddressAsync(path, config.Ps3Ip, ip, token).ConfigureAwait(false) is { } error)
                        {
                            discovery.ReportFailure(error);
                            throw new InvalidDataException(error);
                        }
                        continue; // Read back the committed file, including other settings.
                    }
                    if (discovery != null)
                        await discovery.ResetAsync().ConfigureAwait(false);
                    if (ip == null)
                        throw new InvalidDataException("Enter a valid IP address in Ip.");
                    config.Ps3Ip = ip.ToString();
                    config.HideToTray = hideToTray;
                    config.UpdateIntervalSeconds = Math.Clamp(config.UpdateIntervalSeconds, 3, MaximumDelaySeconds);
                    config.ReconnectIntervalSeconds = Math.Clamp(config.ReconnectIntervalSeconds, 10, MaximumDelaySeconds);
                    token.ThrowIfCancellationRequested();
                    return config;
                }
                catch (FileNotFoundException)
                {
                    await InstallTemplateAsync(path, token).ConfigureAwait(false);
                    // Read a new template immediately, but throttle retries if it
                    // repeatedly disappears or a dangling link occupies the path.
                    if (!awaitingTemplate)
                    {
                        awaitingTemplate = true;
                        continue;
                    }
                    message = "The configuration file is still missing.";
                }
            }
            catch (JsonException ex)
            {
                message = $"Invalid JSON at line {ex.LineNumber + 1}, property {ex.Path}.";
            }
            catch (DecoderFallbackException)
            {
                message = "Invalid text encoding. Save the file as UTF-8.";
            }
            catch (InvalidDataException ex)
            {
                message = ex.Message;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION are retryable while editing.
                message = ex.Message;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                onWaiting($"Unable to read configuration at {path}. {ex.Message}", true);
                throw;
            }

            if (lastNotice != (message, hideToTray))
            {
                onWaiting($"{message} Waiting for configuration at {path}.", hideToTray);
                lastNotice = (message, hideToTray);
            }
            await Task.Delay(pollInterval, token).ConfigureAwait(false);
        }
    }

    internal static IPAddress? ParseAddress(string? text)
    {
        if (!IPAddress.TryParse(text, out var ip))
            return null;

        // TryParse also accepts shortened and octal IPv4 addresses and [IPv6]:port.
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return ip.ToString() == text ? ip : null;
        return text.StartsWith('[') && !text.EndsWith(']') ? null : ip;
    }

    private static bool ReadTrayPreference(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return true;

        // The canonical key wins regardless of where the old key appears in the file.
        JsonElement? current = null;
        JsonElement? legacy = null;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("hidetotray", StringComparison.OrdinalIgnoreCase))
                current = property.Value;
            else if (property.Name.Equals("MinimizeToTray", StringComparison.OrdinalIgnoreCase))
                legacy = property.Value;
        }
        return (current ?? legacy)?.ValueKind switch
        {
            null or JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException("Set hidetotray to true or false.")
        };
    }

    private static async Task<(string Text, Encoding Encoding)> ReadSnapshotAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, useAsync: true);
        var length = file.Length;
        if (length > MaximumFileBytes)
            throw new InvalidDataException("Configuration exceeds the 64 KiB limit.");
        var bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (file.ReadByte() != -1)
            throw new InvalidDataException("The file changed while it was being read.");
        // Match UTF-32 before UTF-16 since the little-endian preambles overlap.
        var encoding = BomEncodings.FirstOrDefault(e => bytes.AsSpan().StartsWith(e.Preamble)) ?? StrictUtf8;
        return (encoding.GetString(bytes.AsSpan(encoding.Preamble.Length)), encoding);
    }

    private static string UpdateAddress(string json, IPAddress address)
    {
        // Only replace the top-level value. Re-serializing the entire document would
        // change user formatting and can expand non-ASCII settings beyond 64 KiB.
        var bytes = StrictUtf8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);
        reader.Read(); // Already validated as a Config object.
        var afterBrace = (int)reader.BytesConsumed;
        reader.Read();
        var firstToken = (int)reader.TokenStartIndex;
        var hasProperties = reader.TokenType == JsonTokenType.PropertyName;
        var start = -1;
        var end = -1;
        while (reader.TokenType == JsonTokenType.PropertyName)
        {
            var isAddress = reader.ValueTextEquals("Ip"u8);
            reader.Read();
            if (isAddress)
            {
                if (start >= 0)
                    throw new InvalidDataException("Specify the Ip property only once.");
                start = (int)reader.TokenStartIndex;
                end = (int)reader.BytesConsumed;
            }
            reader.Skip();
            reader.Read();
        }

        var value = JsonSerializer.Serialize(address.ToString());
        if (start < 0)
        {
            // Insert the missing key first, mirroring the existing newline and indentation.
            start = end = afterBrace;
            var indent = StrictUtf8.GetString(bytes.AsSpan(afterBrace, firstToken - afterBrace));
            if (!hasProperties && indent.Contains('\n'))
                indent += "  ";
            value = indent + (indent.Length == 0 ? "\"Ip\":" : "\"Ip\": ") + value + (hasProperties ? "," : "");
        }
        return StrictUtf8.GetString(bytes.AsSpan(0, start)) + value + StrictUtf8.GetString(bytes.AsSpan(end));
    }

    internal static async Task<string?> SaveAddressAsync(string path, string? previous, IPAddress address,
        CancellationToken token)
    {
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Preserve unknown keys, legacy settings and edits to unrelated fields.
            var snapshot = await ReadSnapshotAsync(path, token).ConfigureAwait(false);
            var config = JsonSerializer.Deserialize<Config>(snapshot.Text);
            if (config == null || !config.AutoDetectIp || config.Ps3Ip != previous)
                return "The IP or discovery setting changed. Reload configuration.";
            var updated = UpdateAddress(snapshot.Text, address);
            if (snapshot.Encoding.GetByteCount(updated) + snapshot.Encoding.Preamble.Length > MaximumFileBytes)
                return "Saving the new IP would exceed the 64 KiB limit.";
            await File.WriteAllTextAsync(staging, updated, snapshot.Encoding, token).ConfigureAwait(false);
            if (await ReadSnapshotAsync(path, token).ConfigureAwait(false) != snapshot)
                return "Configuration changed during discovery. Reload configuration.";
            token.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                      ArgumentException or InvalidOperationException or InvalidDataException)
        {
            return $"Could not save the detected PS3 address. {ex.Message}";
        }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Failed to remove temporary configuration: {0}", ex.Message);
            }
        }
    }

    internal static async Task InstallTemplateAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stagingPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var staging = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, useAsync: true);
        var published = false;
        try
        {
            await using (staging.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(staging, new Config(), TemplateOptions, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(stagingPath, path, overwrite: false);
                published = true;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183)
            {
                // Another instance or the editor published its copy first. The caller will read it.
            }
        }
        finally
        {
            if (!published)
                File.Delete(stagingPath);
        }
    }
}
