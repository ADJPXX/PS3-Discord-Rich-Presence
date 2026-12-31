using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;
using Xunit;

namespace PS3DiscordRichPresence.Tests;

public sealed class ConfigTests : IDisposable
{
    private const string Valid = """{"Ip":"192.168.1.35"}""";
    private readonly string _directory = Directory.CreateTempSubdirectory("ps3-config-").FullName;
    private string ConfigPath => Path.Combine(_directory, "PS3config.json");
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task UnrecognizedNestedOptionsDoNotChangeKnownSettingsOrRewriteTheFile()
    {
        const string json = """
            {"Ip":"127.0.0.1","ClientId":123456789,"hidetotray":false,
             "OldPlugin":{"Enabled":true,"Options":["one",2,null]},"UpdateIntervalSeconds":8}
            """;
        await File.WriteAllTextAsync(ConfigPath, json);
        using var stop = new CancellationTokenSource(Limit);

        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token);

        Assert.Equal("127.0.0.1", config.Ps3Ip);
        Assert.Equal(123456789L, config.ClientId);
        Assert.False(config.HideToTray);
        Assert.Equal(8, config.UpdateIntervalSeconds);
        Assert.Equal(json, await File.ReadAllTextAsync(ConfigPath));
    }

    [Fact]
    public async Task MinimalReadmeConfigKeepsClientAndTrayDefaults()
    {
        await File.WriteAllTextAsync(ConfigPath, Valid);
        using var stop = new CancellationTokenSource(Limit);
        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token);
        Assert.Equal("192.168.1.35", config.Ps3Ip);
        Assert.Equal(1528636206638694400L, config.ClientId);
        Assert.True(config.HideToTray);
        Assert.Equal(3, config.UpdateIntervalSeconds);
        Assert.Equal(10, config.ReconnectIntervalSeconds);
    }

    [Theory]
    [InlineData("""{"Ip":"127.0.0.1","hidetotray":false}""", false)]
    [InlineData("""{"Ip":"127.0.0.1","HideToTray":false}""", false)]
    [InlineData("""{"Ip":"127.0.0.1","MinimizeToTray":false}""", false)]
    [InlineData("""{"Ip":"127.0.0.1","MinimizeToTray":false,"hidetotray":true}""", true)]
    [InlineData("""{"Ip":"127.0.0.1","hidetotray":false,"MinimizeToTray":true}""", false)]
    public async Task RecognizesTrayPreferenceAndPrefersCanonicalKey(string json, bool expected)
    {
        await File.WriteAllTextAsync(ConfigPath, json);
        using var stop = new CancellationTokenSource(Limit);
        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token);
        Assert.Equal(expected, config.HideToTray);
    }

    [Fact]
    public async Task InvalidConfigReportsVisibilityChangesEvenWhenTheDiagnosticIsUnchanged()
    {
        using var stop = new CancellationTokenSource(Limit);
        var snapshots = new Queue<string>([
            """{"Ip":"","hidetotray":false}""",
            """{"Ip":"","hidetotray":true}""",
            """{"Ip":"127.0.0.1","hidetotray":false,"ClientId":"invalid"}""",
            """{"Ip":"127.0.0.1","hidetotray":"false"}""",
            """{"hidetotray":false,""",
            Valid
        ]);
        var notices = new List<(string Message, bool Hidden)>();
        await ConfigService.ReadJsonAsync(ConfigPath, Poll,
            (message, hidden) => notices.Add((message, hidden)), stop.Token,
            (_, _) => Task.FromResult(snapshots.Dequeue()));
        Assert.Equal(new[] { false, true, false, true, true }, notices.Select(n => n.Hidden));
        Assert.Equal(notices[0].Message, notices[1].Message);
    }

    [Theory]
    [InlineData("", "JSON")]
    [InlineData("{", "JSON")]
    [InlineData("null", "Ip")]
    [InlineData("{}", "Ip")]
    [InlineData("""{"Ip":"YOUR_PS3_IP_HERE"}""", "Ip")]
    [InlineData("""{"Ip":null}""", "Ip")]
    [InlineData("""{"Ip":"console"}""", "Ip")]
    [InlineData("""{"Ip":"127.1"}""", "Ip")]
    [InlineData("""{"Ip":"123"}""", "Ip")]
    [InlineData("""{"Ip":"010.0.0.1"}""", "Ip")]
    [InlineData("""{"Ip":"[::1]:8080"}""", "Ip")]
    [InlineData("""{"\uD800":false,"Ip":"127.0.0.1"}""", "JSON")]
    [InlineData("""{"Ip":"127.0.0.1","ClientId":0}""", "ClientId")]
    [InlineData("""{"Ip":"127.0.0.1","ClientId":"abc"}""", "ClientId")]
    public async Task InvalidSnapshotIsReportedAndRepaired(string invalid, string field)
    {
        await File.WriteAllTextAsync(ConfigPath, invalid);
        using var stop = new CancellationTokenSource(Limit);
        var diagnostic = "";
        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token, message =>
        {
            diagnostic = message;
            File.WriteAllText(ConfigPath, Valid);
        });
        Assert.Contains(ConfigPath, diagnostic);
        Assert.Contains(field, diagnostic);
        Assert.Equal("192.168.1.35", config.Ps3Ip);
    }

    [Theory]
    [InlineData("192.168.0.255")]
    [InlineData("::1")]
    [InlineData("2001:db8::a")]
    public void FullAddressesRemainSupported(string address) =>
        Assert.Equal(address, ConfigService.ParseAddress(address)?.ToString());

    [Fact]
    public async Task InvalidEncodingCanBeReplacedByExistingUtf16Config()
    {
        await File.WriteAllBytesAsync(ConfigPath, new byte[] { 0xff, 0x32 });
        using var stop = new CancellationTokenSource(Limit);
        var diagnostic = "";
        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token, message =>
        {
            diagnostic = message;
            File.WriteAllText(ConfigPath, Valid, Encoding.Unicode);
        });
        Assert.Contains("UTF-8", diagnostic);
        Assert.Equal("192.168.1.35", config.Ps3Ip);
    }

    [Fact]
    public async Task InvalidUtf8AfterBomCannotBeSilentlyRewrittenDuringDiscovery()
    {
        byte[] damaged = [.. Encoding.UTF8.GetPreamble(), .. "{\"Ip\":\"192.168.1.35\",\"Label\":\""u8,
            0xff, .. "\"}"u8];
        await File.WriteAllBytesAsync(ConfigPath, damaged);
        using var stop = new CancellationTokenSource(Limit);
        Assert.NotNull(await ConfigService.SaveAddressAsync(ConfigPath, "192.168.1.35", IPAddress.Loopback, stop.Token));
        Assert.Equal(damaged, await File.ReadAllBytesAsync(ConfigPath));
        Assert.Single(Directory.GetFiles(_directory));

        var warning = "";
        await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token, message =>
        {
            warning = message;
            File.WriteAllText(ConfigPath, Valid);
        });
        Assert.Contains("UTF-8", warning);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    [InlineData("utf-32")]
    [InlineData("utf-32BE")]
    public async Task DiscoveryChangesOnlyTheRootAddressAndPreservesEncoding(string name)
    {
        var encoding = Encoding.GetEncoding(name);
        const string prefix = "{\"Other\":[{\"Ip\":\"192.168.1.35\"},\"中文\"],\r\n  \"\\u0049p\" : \"";
        const string suffix = "\", \"MinimizeToTray\":false}\r\n";
        await File.WriteAllTextAsync(ConfigPath, prefix + "192.168.1.35" + suffix, encoding);

        Assert.Null(await ConfigService.SaveAddressAsync(ConfigPath, "192.168.1.35", IPAddress.Loopback, default));
        byte[] expected = [.. encoding.GetPreamble(), .. encoding.GetBytes(prefix + "127.0.0.1" + suffix)];
        Assert.Equal(expected, await File.ReadAllBytesAsync(ConfigPath));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Nested":{"Ip":"other"}}""")]
    [InlineData("""{"Ip":null}""")]
    public async Task DiscoveryCanSupplyAMissingOrNullAddress(string json)
    {
        await File.WriteAllTextAsync(ConfigPath, json);
        var previous = JsonSerializer.Deserialize<Config>(json)!.Ps3Ip;
        Assert.Null(await ConfigService.SaveAddressAsync(ConfigPath, previous, IPAddress.Loopback, default));
        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath));
        Assert.Equal("127.0.0.1", result.RootElement.GetProperty("Ip").GetString());
    }

    [Fact]
    public async Task MissingAddressUsesExistingNewlineAndIndentation()
    {
        const string original = "{\r\n    \"Other\": {\"Ip\":\"ignored\"}\r\n}\r\n";
        await File.WriteAllTextAsync(ConfigPath, original);
        Assert.Null(await ConfigService.SaveAddressAsync(ConfigPath, new Config().Ps3Ip, IPAddress.Loopback, default));
        Assert.Equal("{\r\n    \"Ip\": \"127.0.0.1\",\r\n    \"Other\": {\"Ip\":\"ignored\"}\r\n}\r\n",
            await File.ReadAllTextAsync(ConfigPath));
    }

    [Fact]
    public async Task DuplicateAddressesCannotBeRewrittenAmbiguously()
    {
        const string json = """{"Ip":"192.168.1.35","Ip":"192.168.1.36"}""";
        await File.WriteAllTextAsync(ConfigPath, json);
        Assert.NotNull(await ConfigService.SaveAddressAsync(ConfigPath, "192.168.1.36", IPAddress.Loopback, default));
        Assert.Equal(json, await File.ReadAllTextAsync(ConfigPath));
    }

    [Fact]
    public async Task OversizedConfigCanBeRepairedWithoutDeserializingIt()
    {
        await File.WriteAllTextAsync(ConfigPath, new string(' ', ConfigService.MaximumFileBytes) + Valid);
        using var stop = new CancellationTokenSource(Limit);
        var warning = "";
        var result = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token, message =>
        {
            warning = message;
            File.WriteAllText(ConfigPath, Valid);
        });
        Assert.Contains("64 KiB", warning);
        Assert.Equal("192.168.1.35", result.Ps3Ip);
    }

    [Fact]
    public async Task ValidatedSnapshotIsReturnedWithoutASecondRead()
    {
        using var stop = new CancellationTokenSource(Limit);
        var calls = 0;
        Task<string> ReadEditedFile(string path, CancellationToken token) =>
            Task.FromResult(++calls == 1 ? Valid : "{");
        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token, readText: ReadEditedFile);
        Assert.Equal("192.168.1.35", config.Ps3Ip);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConcurrentFirstRunPublishesACompleteTemplateOnceAndPreservesEdits()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(Limit);
        var publishers = Enumerable.Range(0, 24).Select(async _ =>
        {
            await start.Task.WaitAsync(stop.Token);
            await ConfigService.InstallTemplateAsync(ConfigPath, stop.Token);
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(publishers).WaitAsync(stop.Token);
        var json = await File.ReadAllTextAsync(ConfigPath, stop.Token);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("hidetotray").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("MinimizeToTray", out _));
        var template = JsonSerializer.Deserialize<Config>(json);
        Assert.Equal("YOUR_PS3_IP_HERE", template!.Ps3Ip);
        await File.WriteAllTextAsync(ConfigPath, Valid, stop.Token);
        await ConfigService.InstallTemplateAsync(ConfigPath, stop.Token);
        Assert.Equal(Valid, await File.ReadAllTextAsync(ConfigPath, stop.Token));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task MissingFileWaitsForUserAndCancelsPromptly()
    {
        using var stop = new CancellationTokenSource(Limit);
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = ConfigService.ReadJsonAsync(ConfigPath, TimeSpan.FromMinutes(1), stop.Token,
            message => waiting.TrySetResult(message));
        Assert.Contains(ConfigPath, await waiting.Task.WaitAsync(stop.Token));
        Assert.True(File.Exists(ConfigPath));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(2)));
        using var exclusive = File.Open(ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    [Fact]
    public async Task RepeatedMissingFileAfterTemplateCreationWaitsForTheNextPoll()
    {
        using var stop = new CancellationTokenSource(Limit);
        var reads = 0;
        var notice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ConfigService.ReadJsonAsync(ConfigPath, TimeSpan.FromMinutes(1), stop.Token,
            message => notice.TrySetResult(message), (_, _) =>
            {
                Assert.True(++reads <= 2);
                throw new FileNotFoundException();
            });
        Assert.Contains("still missing", await notice.Task.WaitAsync(stop.Token));
        Assert.Equal(2, reads);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task LockedFileCanBeReadAsSoonAsEditorReleasesIt()
    {
        await File.WriteAllTextAsync(ConfigPath, Valid);
        using var stop = new CancellationTokenSource(Limit);
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<Config> read;
        using (File.Open(ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            read = ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token, message => waiting.TrySetResult(message));
            Assert.Contains(ConfigPath, await waiting.Task.WaitAsync(stop.Token));
            Assert.False(read.IsCompleted);
        }
        Assert.Equal("192.168.1.35", (await read).Ps3Ip);
    }

    [Fact]
    public async Task PermanentReadFailureIsReportedToCaller()
    {
        using var stop = new CancellationTokenSource(Limit);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token,
                readText: (_, _) => throw new UnauthorizedAccessException()));
        await Assert.ThrowsAsync<IOException>(() =>
            ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token,
                readText: (_, _) => throw new IOException("Permanent drive failure")));
    }

    [Theory]
    [InlineData(int.MinValue, int.MinValue, 3, 10)]
    [InlineData(4, 16, 4, 16)]
    [InlineData(int.MaxValue, int.MaxValue, 4294967, 4294967)]
    public async Task AllIntervalsAreValidForTaskDelay(int update, int reconnect, int expectedUpdate, int expectedReconnect)
    {
        var json = JsonSerializer.Serialize(new Config
        {
            Ps3Ip = "127.0.0.1", UpdateIntervalSeconds = update, ReconnectIntervalSeconds = reconnect
        });
        await File.WriteAllTextAsync(ConfigPath, json);
        using var stop = new CancellationTokenSource(Limit);
        var config = await ConfigService.ReadJsonAsync(ConfigPath, Poll, stop.Token);
        Assert.Equal(expectedUpdate, config.UpdateIntervalSeconds);
        Assert.Equal(expectedReconnect, config.ReconnectIntervalSeconds);
        stop.Cancel();
        Assert.True(Task.Delay(TimeSpan.FromSeconds(config.UpdateIntervalSeconds), stop.Token).IsCanceled);
        Assert.True(Task.Delay(TimeSpan.FromSeconds(config.ReconnectIntervalSeconds), stop.Token).IsCanceled);
    }
}
