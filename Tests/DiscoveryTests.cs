using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class DiscoveryTests : IDisposable
{
    private static readonly IPAddress Old = IPAddress.Parse("192.168.10.100");
    private static readonly IPAddress Found = IPAddress.Parse("192.168.10.106");
    private const string Valid = """{"Ip":"192.168.10.100","MinimizeToTray":false,"CustomKey":{"language":"中文"}}""";
    private const string Page = "<title>webMAN MOD</title><a href='/cpursx.ps3?up'>CPU: 55°C RSX: 50°C</a>" +
        "<a href='/games.ps3'>MEM: 2000 KB (XMB)</a>";
    private readonly string _folder = Directory.CreateTempSubdirectory("ps3-dhcp-test-").FullName;
    private string PathToConfig => Path.Combine(_folder, "PS3config.json");
    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData("192.168.10.20", 24, 251)]
    [InlineData("192.168.10.20", 16, 251)]
    [InlineData("192.168.10.20", 25, 123)]
    [InlineData("192.168.10.20", 31, 0)]
    [InlineData("192.168.20.20", 24, 0)]
    [InlineData("203.0.113.2", 24, 0)]
    [InlineData("127.0.0.1", 8, 0)]
    [InlineData("::1", 128, 0)]
    public void OnlyTheLocalPrivateSegmentIsEligible(string address, int prefix, int count)
    {
        var local = IPAddress.Parse(address);
        var gateway = IPAddress.Parse("192.168.10.1");
        var list = ConsoleDiscovery.Candidates(local, prefix, gateway, Old);
        Assert.Equal(count, list.Count);
        Assert.DoesNotContain(local, list);
        Assert.DoesNotContain(gateway, list);
        Assert.DoesNotContain(Old, list);
        Assert.DoesNotContain(IPAddress.Parse("192.168.10.255"), list);
        Assert.DoesNotContain(IPAddress.Parse("192.168.10.0"), list);
        if (count > 0)
            Assert.Contains(Found, list);
    }

    [Fact]
    public async Task MultipleConsolesOrNoConsoleDoNotChooseAnAddress()
    {
        var list = new[] { Found, Old };
        var many = await ConsoleDiscovery.FindAsync(list, (_, _) => Task.FromResult(true), default);
        Assert.Null(many.Address);
        Assert.Contains("Multiple", many.Message);
        var none = await ConsoleDiscovery.FindAsync(list, (_, _) => Task.FromResult(false), default);
        Assert.Null(none.Address);
        var unique = await ConsoleDiscovery.FindAsync(list, (ip, _) => Task.FromResult(ip.Equals(Found)), default);
        Assert.Equal(Found, unique.Address);
    }

    [Fact]
    public async Task InvalidIpCanBeDiscoveredAndSavedWhileWaitingForSetup()
    {
        await File.WriteAllTextAsync(PathToConfig, """{"Ip":"YOUR_PS3_IP_HERE","ShowTemperature":true}""");
        await using var discovery = new ConsoleDiscovery((_, _) => Task.FromResult(new DiscoveryResult(Found, "Found")));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var config = await ConfigService.ReadJsonAsync(PathToConfig, TimeSpan.FromMilliseconds(10), (_, _) => { },
            stop.Token, discovery: discovery);
        Assert.Equal(Found.ToString(), config.Ps3Ip);
        Assert.True(config.ShowTemperature);
        Assert.Equal(Found.ToString(), JsonSerializer.Deserialize<Config>(await File.ReadAllTextAsync(PathToConfig))!.Ps3Ip);
    }

    [Fact]
    public async Task SetupKeepsSaveFailureVisibleDuringDiscoveryCooldown()
    {
        const string ambiguous = """{"Ip":"","Ip":"invalid"}""";
        await File.WriteAllTextAsync(PathToConfig, ambiguous);
        await using var discovery = new ConsoleDiscovery((_, _) => Task.FromResult(new DiscoveryResult(Found, "Found")));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var notices = new List<string>();
        var config = await ConfigService.ReadJsonAsync(PathToConfig, TimeSpan.FromMilliseconds(10), (message, _) =>
        {
            notices.Add(message);
            if (notices.Count == 3)
                File.WriteAllText(PathToConfig, Valid);
        }, stop.Token, discovery: discovery);

        Assert.Equal(Old.ToString(), config.Ps3Ip);
        Assert.Contains("only once", notices[1]);
        Assert.Contains("only once", notices[2]);
        Assert.DoesNotContain("Found", notices[2]);
    }

    [Fact]
    public async Task ChangedIpIsConfirmedBeforeSwitchAndPersistsWithAllOtherKeys()
    {
        await File.WriteAllTextAsync(PathToConfig, Valid);
        var config = new Config { Ps3Ip = Old.ToString() };
        int searches = 0;
        await using var discovery = new ConsoleDiscovery((_, _) =>
        {
            searches++;
            return Task.FromResult(new DiscoveryResult(Found, "Found"));
        });
        using var web = new WebManService(config, new Handler(ip =>
            ip == Old.ToString() ? throw new HttpRequestException("Unreachable") : Page));
        Task<WebManReading> Read() => web.ReadWithDiscoveryAsync(config, discovery, PathToConfig, default);
        Assert.Null((await Read()).Game);
        Assert.Equal(0, searches);
        Assert.Null((await Read()).Game);
        Assert.Equal(Valid, await File.ReadAllTextAsync(PathToConfig));
        Assert.True((await Read()).Game!.IsOnXmb);
        Assert.Equal(Found.ToString(), config.Ps3Ip);
        Assert.True((await Read()).Game!.IsOnXmb);
        Assert.Equal(1, searches);
        using var file = JsonDocument.Parse(await File.ReadAllTextAsync(PathToConfig));
        Assert.Equal(Found.ToString(), file.RootElement.GetProperty("Ip").GetString());
        Assert.False(file.RootElement.GetProperty("MinimizeToTray").GetBoolean());
        Assert.Equal("中文", file.RootElement.GetProperty("CustomKey").GetProperty("language").GetString());
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("<html>Some router</html>")]
    [InlineData("<a href='/cpursx.ps3?up'>CPU: 50°C RSX: 55°C</a>")]
    [InlineData("<title>webMAN MOD</title>")]
    [InlineData("<title>webMAN</title><!-- /cpursx.ps3?up --><a href='/games.ps3'>MEM: 199 KB (XMB)</a>")]
    [InlineData("<title>webMAN</title><a href='/cpursx.ps3?up'>Open status</a>")]
    public async Task UnverifiedPageCannotReplaceAddress(string html)
    {
        await File.WriteAllTextAsync(PathToConfig, Valid);
        var config = new Config { Ps3Ip = Old.ToString() };
        await using var discovery = new ConsoleDiscovery((_, _) => Task.FromResult(new DiscoveryResult(Found, "Found")));
        using var web = new WebManService(config, new Handler(ip => ip == Old.ToString() ? "Missing" : html));
        for (int i = 0; i < 4; i++)
            Assert.Null((await web.ReadWithDiscoveryAsync(config, discovery, PathToConfig, default)).Game);
        Assert.Equal(Old.ToString(), config.Ps3Ip);
        Assert.Contains("Could not confirm", discovery.Notice);
        Assert.Equal(Valid, await File.ReadAllTextAsync(PathToConfig));
    }

    [Theory]
    [InlineData("""{"Ip":"192.168.10.111"}""")]
    [InlineData("""{"Ip":"192.168.10.100","AutoDetectIp":false}""")]
    [InlineData("{")]
    public async Task ManualChangesAlwaysWin(string contents)
    {
        await File.WriteAllTextAsync(PathToConfig, contents);
        Assert.NotNull(await ConfigService.SaveAddressAsync(PathToConfig, Old.ToString(), Found, default));
        Assert.Equal(contents, await File.ReadAllTextAsync(PathToConfig));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task DisabledDiscoveryOnlyTriesConfiguredAddress()
    {
        var config = new Config { Ps3Ip = Old.ToString(), AutoDetectIp = false };
        await using var discovery = new ConsoleDiscovery((_, _) => throw new Exception("Unexpected search"));
        using var web = new WebManService(config, new Handler(ip =>
        {
            Assert.Equal(Old.ToString(), ip);
            return "Not the console";
        }));
        for (int i = 0; i < 6; i++)
            Assert.Null((await web.ReadWithDiscoveryAsync(config, discovery, PathToConfig, default)).Game);
        Assert.Null(discovery.Notice);
        Assert.False(File.Exists(PathToConfig));
    }

    [Fact]
    public async Task SearchCooldownLimitsRepeatedFailuresAndAllowsAnotherAttempt()
    {
        var clock = new LocalClock();
        int attempts = 0;
        await using var discovery = new ConsoleDiscovery((_, _) =>
        {
            attempts++;
            return Task.FromResult(new DiscoveryResult(null, "No console"));
        }, clock);
        for (int i = 0; i < 30; i++)
        {
            Assert.Null(discovery.Check(Old.ToString(), default));
            clock.Seconds += 10;
        }
        Assert.Equal(1, attempts);
        Assert.Null(discovery.Check(Old.ToString(), default));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task IndependentSearchCancellationDoesNotDisableFutureSearches()
    {
        var clock = new LocalClock();
        var attempts = 0;
        await using var discovery = new ConsoleDiscovery((_, _) => ++attempts == 1
            ? Task.FromCanceled<DiscoveryResult>(new CancellationToken(true))
            : Task.FromResult(new DiscoveryResult(Found, "Found")), clock);

        Assert.Null(discovery.Check(Old.ToString(), default));
        Assert.Null(discovery.Check(Old.ToString(), default));
        Assert.Contains("timed out", discovery.Notice);
        clock.Seconds += 300;
        Assert.Null(discovery.Check(Old.ToString(), default));
        Assert.Equal(Found, discovery.Check(Old.ToString(), default));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task CanceledSaveLeavesOriginalSettingsIntact()
    {
        await File.WriteAllTextAsync(PathToConfig, Valid);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConfigService.SaveAddressAsync(PathToConfig, Old.ToString(), Found, new CancellationToken(true)));
        Assert.Equal(Valid, await File.ReadAllTextAsync(PathToConfig));
        Assert.Single(Directory.GetFiles(_folder));
    }

    private sealed class LocalClock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public async Task LongSearchDoesNotBlockPollingAndOldIpRecoveryCancelsIt()
    {
        await File.WriteAllTextAsync(PathToConfig, Valid);
        var config = new Config { Ps3Ip = Old.ToString() };
        bool canceled = false;
        int searches = 0;
        await using var discovery = new ConsoleDiscovery(async (_, token) =>
        {
            searches++;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { canceled = true; }
            return new DiscoveryResult(Found, "Found");
        });
        int requests = 0;
        using var web = new WebManService(config, new Handler(_ => ++requests == 5 ? Page : "Missing"));
        for (int i = 0; i < 4; i++)
            Assert.Null((await web.ReadWithDiscoveryAsync(config, discovery, PathToConfig, default)).Game);
        Assert.Equal(1, searches);
        Assert.NotNull((await web.ReadWithDiscoveryAsync(config, discovery, PathToConfig, default)).Game);
        Assert.True(canceled);
        Assert.Equal(Valid, await File.ReadAllTextAsync(PathToConfig));
    }

    private sealed class Handler(Func<string, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("/cpursx.ps3", request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body(request.RequestUri.Host))
            });
        }
    }
}
