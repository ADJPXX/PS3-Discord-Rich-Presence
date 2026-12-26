using System.Diagnostics;
using System.IO;
using System.Security;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

internal enum MonitorPhase { Setup, Connecting, Monitoring, Stopped }

internal sealed record MonitorView(bool UseTray, string Message, string? Warning = null, string? Details = null)
{
    internal MonitorPhase Phase { get; init; } = MonitorPhase.Connecting;
    internal PollResult? Sample { get; init; }
    internal string? ConsoleAddress { get; init; }
    internal DateTimeOffset? CheckedAt { get; init; }
    internal string? SteamDetail { get; init; }
    internal string Report => string.Join("\n\n", new[] { Message, Details, SteamDetail, Warning }
        .Where(text => !string.IsNullOrWhiteSpace(text)));
}

internal sealed class MonitorSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly object _stopLock = new();
    private readonly Task _worker;
    private Task? _stopping;
    private MonitorView? _latest;

    internal MonitorView? Latest => Volatile.Read(ref _latest);
    internal Task Completion => _worker;

    internal MonitorSession(Func<Action<MonitorView>, CancellationToken, Task> run)
    {
        _worker = Task.Run(async () =>
        {
            try
            {
                await run(view => Volatile.Write(ref _latest, view), _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // Expected when the UI or Windows closes the session.
            }
            catch (Exception error)
            {
                Trace.TraceError(error.ToString());
                Volatile.Write(ref _latest, new MonitorView(Latest?.UseTray ?? true, $"Monitoring stopped.\n{error.Message}")
                {
                    Phase = MonitorPhase.Stopped
                });
            }
        });
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    internal Task StopAsync()
    {
        lock (_stopLock)
            return _stopping ??= DrainAsync();
    }

    private async Task DrainAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException error)
        {
            // Cancellation has already been requested. Still drain the worker before
            // allowing the dispatcher to exit or start a replacement session.
            Trace.TraceError("Monitor cancellation callback failed: {0}", error);
        }
        finally
        {
            await _worker.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    internal static async Task RunAsync(Action<MonitorView> publish, CancellationToken token)
    {
        await using var discovery = new ConsoleDiscovery();
        var config = await ConfigService.ReadJsonAsync((message, hideToTray) =>
            publish(new MonitorView(hideToTray, message) { Phase = MonitorPhase.Setup }), discovery, token);
        token.ThrowIfCancellationRequested();
        // Remember the preference even if a service constructor fails before the first poll.
        publish(new MonitorView(config.HideToTray, "Connecting to the PS3 and Discord.") { ConsoleAddress = config.Ps3Ip });
        using var webMan = new WebManService(config);
        // The built-in Discord application registers "xmb". Custom applications may have per-title assets.
        using var images = new GameImageService(fallbackAsset: config.ClientId == Config.DefaultClientId ? "xmb" : null);
        await using var discord = new DiscordService(config.ClientId);
        await using var steam = config.Steam.Enabled ? new SteamPresence(config.Steam) : null;
        var monitor = new PresenceMonitor(config, discord,
            ct => webMan.ReadWithDiscoveryAsync(config, discovery, ConfigService.JsonPath, ct),
            images.GetImageAsync, TimeProvider.System, steam is null ? null : steam.Report);
        await RunPollingAsync(config, new StartupService().ApplyStartupSetting, monitor.PollAsync,
            view => publish(steam is null ? view : view with { SteamDetail = steam.Status }), token);
    }

    internal static async Task RunPollingAsync(Config config, Action<Config> applyStartup,
        Func<CancellationToken, Action<PollResult>, Task<PollResult>> poll, Action<MonitorView> publish, CancellationToken token,
        Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        wait ??= Task.Delay;
        var warning = ConfigureStartup(config, applyStartup);
        publish(new MonitorView(config.HideToTray, "Connecting to the PS3 and Discord.", warning)
        {
            ConsoleAddress = config.Ps3Ip
        });
        void PublishReading(PollResult result)
        {
            publish(new MonitorView(config.HideToTray, result.DisplayText, warning, result.Describe(config.Ps3Ip))
            {
                Phase = MonitorPhase.Monitoring,
                Sample = result,
                CheckedAt = DateTimeOffset.UtcNow,
                ConsoleAddress = config.Ps3Ip
            });
        }

        while (true)
        {
            token.ThrowIfCancellationRequested();
            var result = await poll(token, PublishReading);
            token.ThrowIfCancellationRequested();
            PublishReading(result);
            // Keep checking at the configured interval even after hours with the PS3 off.
            var seconds = result.DiscordOnline && result.Ps3Online
                ? config.UpdateIntervalSeconds : config.ReconnectIntervalSeconds;
            await wait(TimeSpan.FromSeconds(seconds), token);
        }
    }

    private static string? ConfigureStartup(Config config, Action<Config> apply)
    {
        try
        {
            apply(config);
            return null;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or SecurityException or InvalidOperationException)
        {
            Trace.TraceWarning(error.ToString());
            return $"Windows startup: {error.Message}";
        }
    }
}
