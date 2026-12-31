using System.Net.Http;
using NSubstitute;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class PresenceMonitorTests
{
    private readonly IDiscordPresence _discord = Substitute.For<IDiscordPresence>();
    private readonly Func<CancellationToken, Task<WebManReading>> _readStatus =
        Substitute.For<Func<CancellationToken, Task<WebManReading>>>();
    private readonly Func<GameInfo, CancellationToken, Task<string>> _getImage =
        Substitute.For<Func<GameInfo, CancellationToken, Task<string>>>();
    private readonly ManualClock _clock = new();
    private readonly PresenceMonitor _monitor;
    private static readonly CancellationToken Token = CancellationToken.None;

    public PresenceMonitorTests()
    {
        _discord.IsPipeConnected.Returns(true);
        _discord.UpdateAsync(Arg.Any<GameInfo>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Token)
            .Returns(true);
        _discord.ClearActivityAsync(Token).Returns(true);
        _getImage(Arg.Any<GameInfo>(), Token).Returns("cover");
        _monitor = new PresenceMonitor(new Config { ShowTemperature = true }, _discord, _readStatus, _getImage, _clock);
    }

    [Fact]
    public async Task MissingStatusDoesNotPublishNullOrEndMonitoring()
    {
        SetStatus(null, false, "webMAN did not return a readable status.");
        var first = await _monitor.PollAsync(Token);
        Assert.False(first.Ps3Online);
        Assert.Equal("Discord: ✅ Online\nPS3: ❌ Offline", first.DisplayText);
        await _getImage.DidNotReceiveWithAnyArgs().Invoke(null!, default);
        await _discord.DidNotReceiveWithAnyArgs().UpdateAsync(null!, null, "", null, default);

        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        SetStatus(game);
        var next = await _monitor.PollAsync(Token);

        Assert.True(next.Ps3Online);
        await _discord.Received(1).UpdateAsync(game, null, "cover", _clock.GetUtcNow().UtcDateTime, Token);
    }

    [Fact]
    public async Task BothOfflineConnectionsUseTheSameRedCrossAndKeepDiagnostics()
    {
        _discord.IsPipeConnected.Returns(false);
        _discord.ConnectAsync(Token).Returns(false);
        _discord.LastError.Returns("Discord pipe unavailable.");
        SetStatus(null, false, "Console timed out.");

        var result = await _monitor.PollAsync(Token);

        Assert.Equal("Discord: ❌ Offline\nPS3: ❌ Offline", result.DisplayText);
        Assert.Equal("Console timed out.\nDiscord pipe unavailable.", result.Describe(null));
    }

    [Fact]
    public async Task FifthConsecutiveFailureClearsOnceAfterConfirmationAndRetriesFailure()
    {
        SetStatus(null, false, "webMAN did not return a readable status.");
        _discord.ClearActivityAsync(Token).Returns(false, true);
        for (var index = 0; index < 4; index++)
            await _monitor.PollAsync(Token);
        await _discord.DidNotReceive().ClearActivityAsync(Token);

        Assert.False((await _monitor.PollAsync(Token)).DiscordOnline);
        Assert.True((await _monitor.PollAsync(Token)).DiscordOnline);
        await _monitor.PollAsync(Token);
        await _discord.Received(2).ClearActivityAsync(Token);

        SetStatus(new GameInfo { Name = "PlayStation 3", IsOnXmb = true });
        await _monitor.PollAsync(Token);
        SetStatus(null, false, "webMAN did not return a readable status.");
        for (var index = 0; index < 5; index++)
            await _monitor.PollAsync(Token);

        await _discord.Received(3).ClearActivityAsync(Token);
    }

    [Fact]
    public async Task TooltipAndPresenceUseOneSampleAndDoNotDuplicateUnits()
    {
        var game = new GameInfo { Name = "PlayStation 3", CpuTemperature = "CPU 52°C", RsxTemperature = "RSX 55°C" };
        SetStatus(game);
        var result = await _monitor.PollAsync(Token);

        Assert.Equal("CPU 52°C | RSX 55°C", result.Temperatures);
        Assert.Equal("Discord: ✅ Online\nPS3: ✅ Online\nCPU 52°C | RSX 55°C", result.DisplayText);
        await _readStatus.Received(1).Invoke(Token);
        await _discord.Received(1).UpdateAsync(game, result.Temperatures, "cover", Arg.Any<DateTime?>(), Token);

        SetStatus(null, false, "webMAN did not return a readable status.");
        Assert.Null((await _monitor.PollAsync(Token)).Temperatures);
    }

    [Fact]
    public async Task Ps3StatusRemainsAvailableWhenDiscordIsOffline()
    {
        _discord.IsPipeConnected.Returns(false);
        _discord.ConnectAsync(Token).Returns(false);
        SetStatus(new GameInfo { Name = "PlayStation 3" });
        var result = await _monitor.PollAsync(Token);

        Assert.True(result.Ps3Online);
        Assert.False(result.DiscordOnline);
        Assert.Equal("Discord: ❌ Offline\nPS3: ✅ Online", result.DisplayText);
        await _getImage.DidNotReceiveWithAnyArgs().Invoke(null!, default);
    }

    [Fact]
    public async Task TwoTitleIdsWithSameNameStartDistinctSessions()
    {
        GameInfo game = new() { Name = "Demo", TitleId = "BCES12345" };
        SetStatus(game);
        var firstTime = _clock.GetUtcNow().UtcDateTime;
        await _monitor.PollAsync(Token);
        _clock.Now = _clock.Now.AddMinutes(2);
        await _monitor.PollAsync(Token);
        await _discord.Received(1).UpdateAsync(game, null, "cover", firstTime, Token);

        game = new GameInfo { Name = "Demo", TitleId = "BCES98765" };
        SetStatus(game);
        await _monitor.PollAsync(Token);
        await _discord.Received(1).UpdateAsync(game, null, "cover", _clock.GetUtcNow().UtcDateTime, Token);
    }

    [Fact]
    public async Task SwitchingFromXmbToMultiManRestartsTheActivityClock()
    {
        var parser = new HtmlParserService();
        const string status = "<a href='/cpursx.ps3?up'>CPU: 54°C RSX: 55°C</a>";
        SetStatus(parser.Parse(status));
        await _monitor.PollAsync(Token);
        _clock.Now = _clock.Now.AddMinutes(5);
        var manager = parser.Parse(status + "<a href='/search/mmCM'>mmCM</a>");
        SetStatus(manager);
        await _monitor.PollAsync(Token);
        await _discord.Received(1).UpdateAsync(manager!, Arg.Any<string?>(), "cover", _clock.Now.UtcDateTime, Token);
    }

    [Fact]
    public async Task PipeClosedDuringCoverLookupDoesNotConfirmStaleActivity()
    {
        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        SetStatus(game);
        await _monitor.PollAsync(Token);
        _getImage(game, Token).Returns(_ =>
        {
            _discord.IsPipeConnected.Returns(false);
            return Task.FromResult("cover");
        });
        var result = await _monitor.PollAsync(Token);
        Assert.False(result.DiscordOnline);
        Assert.DoesNotContain("confirmed", result.Describe(null), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdenticalActivityIsRetriedUntilAcknowledgedAndRepublishedOnReconnect()
    {
        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        SetStatus(game);
        _discord.UpdateAsync(game, null, "cover", Arg.Any<DateTime?>(), Token).Returns(false, true);

        for (var index = 0; index < 3; index++)
            await _monitor.PollAsync(Token);
        await _discord.Received(2).UpdateAsync(game, null, "cover", Arg.Any<DateTime?>(), Token);

        _discord.IsPipeConnected.Returns(false, true);
        _discord.ConnectAsync(Token).Returns(true);
        Assert.True((await _monitor.PollAsync(Token)).DiscordOnline);
        await _discord.Received(3).UpdateAsync(game, null, "cover", Arg.Any<DateTime?>(), Token);
    }

    [Fact]
    public async Task NewActivityIsVisibleBeforeDiscordHandshakeCompletes()
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        SetStatus(game);
        _discord.IsPipeConnected.Returns(false);
        _discord.ConnectAsync(Token).Returns(ready.Task);
        PollResult? early = null;
        var poll = _monitor.PollAsync(Token, value => early = value);
        Assert.False(poll.IsCompleted);
        Assert.True(early!.CheckingDiscord);
        Assert.Same(game, early.Reading.Game);
        Assert.Contains("PS3: ✅ Online", early.DisplayText);
        Assert.DoesNotContain("confirmed", early.Describe(null));
        var readAt = _clock.Now;
        _clock.Now = _clock.Now.AddSeconds(5);
        ready.SetResult(false);
        var final = await poll;
        Assert.Equal(readAt, early.ReadAt);
        Assert.Equal(readAt, final.ReadAt);
        Assert.False(final.CheckingDiscord);
        Assert.False(final.DiscordOnline);
        Assert.True(final.Ps3Online);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosedPipeAfterReadySkipsCoverAndCannotReportOnline(bool hasGame)
    {
        SetStatus(hasGame ? new GameInfo { Name = "Journey", TitleId = "BCUS98316" } : null, hasGame);
        _discord.IsPipeConnected.Returns(false);
        _discord.ConnectAsync(Token).Returns(true);
        _discord.LastError.Returns("The pipe closed after READY.");

        var result = await _monitor.PollAsync(Token);
        Assert.False(result.DiscordOnline);
        Assert.Equal(hasGame, result.Ps3Online);
        Assert.Contains("closed after READY", result.Describe(null));
        await _getImage.DidNotReceiveWithAnyArgs().Invoke(null!, default);
        await _discord.DidNotReceiveWithAnyArgs().UpdateAsync(null!, null, "", null, default);
    }

    [Fact]
    public async Task CancellationDuringHandshakeSkipsTheCoverLookup()
    {
        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        _readStatus(token).Returns(new WebManReading(game, true, null));
        _discord.IsPipeConnected.Returns(false);
        _discord.ConnectAsync(token).Returns(_ =>
        {
            stop.Cancel();
            return Task.FromResult(true);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _monitor.PollAsync(token));
        await _getImage.DidNotReceiveWithAnyArgs().Invoke(null!, default);
    }

    [Fact]
    public async Task DroppedPipeAfterAcknowledgementDoesNotCacheAnInactiveSession()
    {
        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        SetStatus(game);
        _discord.UpdateAsync(game, null, "cover", Arg.Any<DateTime?>(), Token).Returns(_ =>
        {
            _discord.IsPipeConnected.Returns(false);
            return Task.FromResult(true);
        }, _ => Task.FromResult(true));

        var dropped = await _monitor.PollAsync(Token);
        Assert.False(dropped.DiscordOnline);
        Assert.DoesNotContain("confirmed", dropped.Describe(null));
        _discord.IsPipeConnected.Returns(true);
        Assert.True((await _monitor.PollAsync(Token)).DiscordOnline);
        await _discord.Received(2).UpdateAsync(game, null, "cover", Arg.Any<DateTime?>(), Token);
    }

    [Fact]
    public async Task AbruptCancellationOfStatusReadSkipsAllOutputs()
    {
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _readStatus(stop.Token).Returns(async call =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return new WebManReading(null, false, "Canceled.");
        });

        var poll = _monitor.PollAsync(stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll.WaitAsync(TimeSpan.FromSeconds(5)));
        await _discord.DidNotReceiveWithAnyArgs().UpdateAsync(null!, null, "", null, default);
    }

    [Fact]
    public async Task RecognizedXmbShowsConfirmedActivityOnlyAfterAcknowledgement()
    {
        SetStatus(new GameInfo { Name = "PlayStation 3", IsOnXmb = true });
        _discord.UpdateAsync(Arg.Any<GameInfo>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<DateTime?>(), Token)
            .Returns(false, true);

        var rejected = await _monitor.PollAsync(Token);
        Assert.False(rejected.DiscordOnline);
        Assert.DoesNotContain("confirmed", rejected.Describe("192.0.2.1"), StringComparison.OrdinalIgnoreCase);

        var accepted = await _monitor.PollAsync(Token);
        Assert.True(accepted.DiscordOnline);
        Assert.Contains("Discord confirmed the current activity.", accepted.Describe("192.0.2.1"));
    }

    [Fact]
    public async Task ReachableWebManAndDiscordDenialHaveIndependentDiagnostics()
    {
        _discord.IsPipeConnected.Returns(false);
        _discord.ConnectAsync(Token).Returns(false);
        _discord.LastError.Returns("Discord rejected the local connection.");
        SetStatus(null, true, "http://192.0.2.1/cpursx.ps3 returned an unrecognized page.");

        var result = await _monitor.PollAsync(Token);

        Assert.True(result.Reading.Responded);
        Assert.False(result.Ps3Online);
        Assert.False(result.DiscordOnline);
        Assert.Contains("Responded, no webMAN status", result.DisplayText);
        Assert.Contains("unrecognized page", result.Describe("192.0.2.1"));
        Assert.Contains("Discord rejected the local connection.", result.Describe("192.0.2.1"));
    }

    [Fact]
    public async Task GameObserverReceivesOnlyChangesBeforeDiscordAndFirstTimeoutDoesNotClearDiscord()
    {
        var observations = new List<GameInfo?>();
        void Observe(PollResult result) => observations.Add(result.Reading.Game);
        var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
        SetStatus(game);
        var cover = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _getImage(game, Token).Returns(cover.Task);
        var first = _monitor.PollAsync(Token, Observe);
        Assert.False(first.IsCompleted);
        Assert.Same(game, Assert.Single(observations));
        cover.SetResult("cover");
        await first;
        game.CpuTemperature = "CPU 50°C";
        await _monitor.PollAsync(Token, Observe);
        SetStatus(null, false, "Timed out contacting webMAN.");
        await _monitor.PollAsync(Token, Observe);
        await _monitor.PollAsync(Token, Observe);
        Assert.Equal(new GameInfo?[] { game, null }, observations);
        await _discord.DidNotReceive().ClearActivityAsync(Token);
    }

    [Fact]
    public async Task SimulatedWebManUpdatesDiscordThroughGameChangesXmbAndTimeout()
    {
        var settings = new Config { Ps3Ip = "127.0.0.1" };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = guard.Token;
        var transport = new FakeHttp();
        using var status = new WebManService(settings, transport, TimeSpan.FromMilliseconds(250));
        var discord = Substitute.For<IDiscordPresence>();
        discord.IsPipeConnected.Returns(true);
        discord.UpdateAsync(Arg.Any<GameInfo>(), Arg.Any<string?>(), "img", Arg.Any<DateTime?>(), ct).Returns(true);
        discord.ClearActivityAsync(ct).Returns(true);
        var monitor = new PresenceMonitor(settings, discord, status.ReadStatusAsync,
            (_, _) => Task.FromResult("img"), TimeProvider.System);
        const string xmb = "<a href='/cpursx.ps3?up'>CPU: 55°C RSX: 51°C</a>";
        const string first = "<a href='/tpl/BCUS98316-ver.xml'>BCUS98316</a> Journey";
        const string second = "<a href='/tpl/NPUA80083-ver.xml'>NPUA80083</a> Flower";
        foreach (var (page, expected) in new (string?, string?)[]
        {
            (first, "Journey"), (second, "Flower"), (xmb, "PlayStation 3"), (first, "Journey"), (null, null)
        })
        {
            transport.Html = page;
            var result = await monitor.PollAsync(ct);
            Assert.True(result.DiscordOnline);
            Assert.Equal(expected, result.Reading.Game?.Name);
            if (page is null)
                Assert.Contains("Timed out", result.Reading.Detail);
            else
                await monitor.PollAsync(ct);
        }
        await discord.DidNotReceive().ClearActivityAsync(ct);
        await discord.Received(4).UpdateAsync(Arg.Any<GameInfo>(), null, "img", Arg.Any<DateTime?>(), ct);
        for (var i = 0; i < 4; i++)
            await monitor.PollAsync(ct);
        await discord.Received(1).ClearActivityAsync(ct);
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public string? Html;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/cpursx.ps3", request.RequestUri!.AbsolutePath);
            if (Html == null) await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage { Content = new StringContent(Html!) };
        }
    }

    private void SetStatus(GameInfo? game, bool responded = true, string? detail = null)
    {
        var reading = new WebManReading(game, responded, detail);
        _readStatus(Token).Returns(Task.FromResult(reading));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
