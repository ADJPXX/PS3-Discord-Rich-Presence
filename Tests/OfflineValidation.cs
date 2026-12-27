using System.Net.Http;
using System.Reflection;
using System.Threading.Channels;
using System.Windows.Media.Imaging;
using NSubstitute;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class OfflineValidation
{
    [Fact]
    public async Task RenderDummyQrWithoutShowingWindowOrContactingSteam()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try
            {
                var window = new SteamLoginWindow(_ => throw new Exception("No sign in expected"));
                using var cancel = new CancellationTokenSource();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var pending = typeof(SteamLoginWindow).GetField("_pending", flags)!;
                pending.SetValue(window, cancel);
                var render = typeof(SteamLoginWindow).GetMethod("ShowCode", flags)!;
                render.Invoke(window, ["test-only-qr-1"]);
                var original = Assert.IsAssignableFrom<BitmapFrame>(window.Code.Source);
                Assert.True(original.PixelWidth > 0);
                render.Invoke(window, ["test-only-qr-2"]);
                Assert.NotSame(original, window.Code.Source);
                Assert.False(window.SessionSaved);
                pending.SetValue(window, null);
                window.Close();
                finished.SetResult();
            }
            catch (Exception ex) { finished.SetException(ex); }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task SimulatedWebManThroughBothProvidersAndTimeout()
    {
        var settings = new Config { Ps3Ip = "127.0.0.1", Steam = new SteamConfig { Enabled = true } };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = guard.Token;
        var transport = new FakeHttp();
        using var status = new WebManService(settings, transport, TimeSpan.FromMilliseconds(250));
        var discord = Substitute.For<IDiscordPresence>();
        discord.IsPipeConnected.Returns(true);
        discord.UpdateAsync(Arg.Any<GameInfo>(), Arg.Any<string?>(), "img", Arg.Any<DateTime?>(), ct).Returns(true);
        var output = Channel.CreateUnbounded<string?>();
        await using var steam = new SteamPresence(settings.Steam, () => new Connection(output.Writer),
            (_, _) => Task.CompletedTask);
        var monitor = new PresenceMonitor(settings, discord, status.ReadStatusAsync,
            (_, _) => Task.FromResult("img"), TimeProvider.System, steam.Report);
        const string xmb = "<a href='/cpursx.ps3?up'>CPU: 55°C RSX: 51°C</a>";
        const string first = "<a href='/tpl/BCUS98316-ver.xml'>BCUS98316</a> Journey";
        const string second = "<a href='/tpl/NPUA80083-ver.xml'>NPUA80083</a> Flower";
        foreach (var (page, expected) in new (string?,string?)[] {
            (first, "[PS3] Journey"), (second, "[PS3] Flower"), (xmb, null), (first, "[PS3] Journey"), (null, null)
        })
        {
            transport.Html = page;
            var result = await monitor.PollAsync(ct);
            Assert.True(result.DiscordOnline);
            Assert.Equal(expected, await output.Reader.ReadAsync(ct));
            if (page is null)
                Assert.Contains("Timed out", result.Reading.Detail);
            else
                await monitor.PollAsync(ct);
        }
        await discord.DidNotReceive().ClearActivityAsync(ct);
        await discord.Received(4).UpdateAsync(Arg.Any<GameInfo>(), null, "img", Arg.Any<DateTime?>(), ct);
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

    private sealed class Connection(ChannelWriter<string?> output) : ISteamConnection
    {
        private bool _started;
        public async Task<SteamSignal> ReadAsync(CancellationToken ct)
        {
            if (_started) await Task.Delay(Timeout.Infinite, ct);
            _started = true;
            return SteamSignal.Ready;
        }
        public void Send(SteamGame? game)
        {
            var msg = SteamConnection.CreateMessage(game);
            output.TryWrite(msg.Body.games_played.SingleOrDefault()?.game_extra_info);
        }
        public void Dispose() { }
    }
}
