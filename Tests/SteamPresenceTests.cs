using System.Threading.Channels;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class SteamPresenceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static GameInfo Journey => new() { TitleId = "BCUS98316", Name = "Journey" };
    private static GameInfo Flower => new() { TitleId = "NPUA80083", Name = "Flower" };

    private static SteamPresence Start(Func<ISteamConnection> connect,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(new SteamConfig { Enabled = true }, connect, delay ?? ((_, _) => Task.CompletedTask));

    [Theory]
    [InlineData("XMB")]
    [InlineData("multiMAN")]
    [InlineData("Unknown")]
    [InlineData(null)]
    public async Task GameChangesPublishOnceAndFirstIdleOrMissingReadingClears(string? end)
    {
        var client = new Connection(SteamSignal.Ready);
        await using var presence = Start(() => client);
        presence.Report(Journey);
        Assert.Equal(new SteamGame(Journey.TitleId, "[PS3] Journey"), await client.NextAsync());

        var warmer = Journey;
        warmer.CpuTemperature = "CPU 58°C";
        presence.Report(warmer);
        presence.Report(Flower);
        Assert.Equal(new SteamGame(Flower.TitleId, "[PS3] Flower"), await client.NextAsync());

        presence.Report(end is null ? null : new GameInfo
        {
            Name = end, IsOnXmb = end == "XMB", IsOnMultiman = end == "multiMAN"
        });
        Assert.Null(await client.NextAsync());
        await client.Stopped.Task.WaitAsync(Limit);
        presence.Report(null);
        Assert.False(client.HasPendingGame);
    }

    [Fact]
    public async Task BlockedSessionOnlyPublishesLatestGameOnReleaseAndNeverClearsAnotherSession()
    {
        var client = new Connection(SteamSignal.Ready, SteamSignal.Blocked);
        await using var presence = Start(() => client);
        presence.Report(Journey);
        await client.BlockAsync();
        presence.Report(Flower);
        await client.BlockAsync();
        Assert.False(client.HasPendingGame);

        client.Post(SteamSignal.Free);
        Assert.Equal(new SteamGame(Flower.TitleId, "[PS3] Flower"), await client.NextAsync());
        await client.BlockAsync();
        presence.Report(null);
        await client.Stopped.Task.WaitAsync(Limit);
        Assert.False(client.HasPendingGame);
    }

    [Fact]
    public async Task LostConnectionBacksOffAndReplaysOnlyCurrentStateThenClearsOnShutdown()
    {
        var first = new Connection(SteamSignal.Ready);
        var recovered = new Connection(SteamSignal.Ready);
        var attempts = 0;
        ISteamConnection Connect() => (++attempts) switch
        {
            1 => first,
            <= 8 => new Connection(SteamSignal.Disconnected),
            _ => recovered
        };

        var delays = new List<double>();
        var retrying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Delay(TimeSpan delay, CancellationToken token)
        {
            if (!first.Stopped.Task.IsCompleted || attempts > 8)
                return Task.CompletedTask; // Initial session checks.
            delays.Add(delay.TotalSeconds);
            retrying.TrySetResult();
            return resume.Task.WaitAsync(token);
        }

        await using (var presence = Start(Connect, Delay))
        {
            presence.Report(Journey);
            Assert.Equal("[PS3] Journey", (await first.NextAsync())!.Title);
            first.Post(SteamSignal.Disconnected);
            await retrying.Task.WaitAsync(Limit);
            presence.Report(Flower);
            resume.SetResult();
            Assert.Equal("[PS3] Flower", (await recovered.NextAsync())!.Title);
            Assert.Equal(new double[] { 2, 4, 8, 16, 32, 64, 120, 120 }, delays);
        }
        Assert.Null(await recovered.NextAsync());
        Assert.False(recovered.HasPendingGame);
    }

    [Fact]
    public async Task DisabledByDefaultDoesNotCreateAConnection()
    {
        var attempts = 0;
        await using (var presence = new SteamPresence(new SteamConfig(), () =>
        {
            attempts++;
            return new Connection();
        }))
        {
            presence.Report(Journey);
        }
        Assert.Equal(0, attempts);
    }

    [Fact]
    public async Task ReplacedSessionDoesNotFightForLogin()
    {
        var client = new Connection(SteamSignal.Yield);
        var attempts = 0;
        var delays = 0;
        await using (var presence = Start(() => { attempts++; return client; }, (_, token) =>
        {
            delays++;
            return Task.Delay(Timeout.Infinite, token);
        }))
        {
            presence.Report(Journey);
            await client.Stopped.Task.WaitAsync(Limit);
        }
        Assert.Equal(1, attempts);
        Assert.Equal(0, delays);
        Assert.False(client.HasPendingGame);
    }

    private sealed class Connection : ISteamConnection
    {
        private readonly Channel<(SteamSignal Signal, TaskCompletionSource? Done)> _signals =
            Channel.CreateUnbounded<(SteamSignal, TaskCompletionSource?)>();
        private readonly Channel<SteamGame?> _games = Channel.CreateUnbounded<SteamGame?>();
        private TaskCompletionSource? _previous;
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool HasPendingGame => _games.Reader.TryPeek(out _);

        internal Connection(params SteamSignal[] signals)
        {
            foreach (var signal in signals)
                Post(signal);
        }

        internal void Post(SteamSignal signal) => _signals.Writer.TryWrite((signal, null));

        internal Task BlockAsync()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _signals.Writer.TryWrite((SteamSignal.Blocked, done));
            return done.Task.WaitAsync(Limit);
        }

        public async Task<SteamSignal> ReadAsync(CancellationToken token)
        {
            // Wait until the worker has taken the previous signal before changing the PS3 reading.
            _previous?.TrySetResult();
            var next = await _signals.Reader.ReadAsync(token);
            _previous = next.Done;
            return next.Signal;
        }

        public void Send(SteamGame? game) => _games.Writer.TryWrite(game);
        internal Task<SteamGame?> NextAsync() => _games.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        public void Dispose() => Stopped.TrySetResult();
    }
}
