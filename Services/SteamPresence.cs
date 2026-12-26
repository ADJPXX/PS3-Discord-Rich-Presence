using System.Diagnostics;
using System.Threading.Channels;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

// The monitor only posts observations. One worker owns the Steam connection and all sends.
internal sealed class SteamPresence : IAsyncDisposable
{
    private readonly Channel<SteamGame?> _changes = Channel.CreateBounded<SteamGame?>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Task _worker;
    private readonly string? _format;
    private SteamGame? _desired;
    private volatile string? _status;

    internal string? Status => _status;

    internal SteamPresence(SteamConfig config, Func<ISteamConnection>? connect = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _format = config.TitleFormat;
        _delay = delay ?? Task.Delay;
        _worker = config.Enabled ? Task.Run(() => RunAsync(connect, _stop.Token)) : Task.CompletedTask;
    }

    internal void Report(GameInfo? game)
    {
        if (!_worker.IsCompleted)
            _changes.Writer.TryWrite(SteamGame.From(game, _format));
    }

    private async Task RunAsync(Func<ISteamConnection>? connect, CancellationToken token)
    {
        try
        {
            using var store = connect is null ? new SteamSessionStore() : null;
            if (store is not null)
            {
                if (store.Load() is not { } credentials)
                {
                    _status = "Steam: Exit and run --steam-login to sign in.";
                    return;
                }
                connect = () => new SteamConnection(credentials);
            }
            await MonitorAsync(connect!, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // Never forward Steam exceptions, authentication details or tokens to diagnostics.
            _status = "Steam: Session unavailable. Close other instances or reset it with --steam-logout.";
            Trace.TraceWarning(_status);
        }
    }

    private void ReadLatest()
    {
        while (_changes.Reader.TryRead(out var game))
            _desired = game;
    }

    private async Task MonitorAsync(Func<ISteamConnection> connect, CancellationToken token)
    {
        var retrySeconds = 2;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ReadLatest();
            if (_desired is null)
            {
                _status = "Steam: Waiting for a PS3 game.";
                await _changes.Reader.WaitToReadAsync(token);
                retrySeconds = 2;
                continue;
            }

            _status = "Steam: Connecting.";
            var started = Stopwatch.GetTimestamp();
            SteamSignal? end;
            try
            {
                using var connection = connect();
                end = await PlayAsync(connection, token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                end = SteamSignal.Disconnected;
            }

            if (end is null)
                continue;
            if (end is SteamSignal.Yield or SteamSignal.InvalidSession)
            {
                _status = end == SteamSignal.Yield
                    ? "Steam: Another session took priority. Reload configuration when it is free."
                    : "Steam: Session rejected. Exit, run --steam-logout and sign in again.";
                Trace.TraceWarning(_status);
                return;
            }

            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromMinutes(1))
                retrySeconds = 2;
            if (end == SteamSignal.RateLimited)
                retrySeconds = 120;
            _status = $"Steam: Disconnected. Retrying in {retrySeconds} s.";
            Trace.TraceWarning(_status);
            await _delay(TimeSpan.FromSeconds(retrySeconds), token);
            retrySeconds = Math.Min(120, retrySeconds * 2);
        }
    }

    private async Task<SteamSignal?> PlayAsync(ISteamConnection connection, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(TimeSpan.FromSeconds(30));
        var ready = false;
        var blocked = false;
        SteamGame? sent = null;
        var signal = connection.ReadAsync(attempt.Token);
        var changed = _changes.Reader.WaitToReadAsync(attempt.Token).AsTask();
        try
        {
            while (true)
            {
                // Drain pending session events before considering a game update.
                while (signal.IsCompleted)
                {
                    switch (await signal)
                    {
                        case SteamSignal.Ready:
                            attempt.CancelAfter(Timeout.InfiniteTimeSpan);
                            // A blocked session is announced just after logon. A free session
                            // need not receive an initial PlayingSessionState callback at all.
                            await _delay(TimeSpan.FromSeconds(2), attempt.Token);
                            ready = true;
                            break;
                        case SteamSignal.Blocked:
                            blocked = true;
                            sent = null;
                            _status = "Steam: Paused while another session is playing.";
                            break;
                        case SteamSignal.Free:
                            blocked = false;
                            break;
                        case var ended:
                            sent = null;
                            return ended;
                    }
                    signal = connection.ReadAsync(attempt.Token);
                }

                if (changed.IsCompleted)
                {
                    await changed;
                    ReadLatest();
                    changed = _changes.Reader.WaitToReadAsync(attempt.Token).AsTask();
                }
                attempt.Token.ThrowIfCancellationRequested();
                if (_desired is null)
                    return null;
                if (ready && !blocked && sent != _desired)
                {
                    connection.Send(_desired);
                    sent = _desired;
                    _status = "Steam: Non-Steam game sent.";
                }
                await Task.WhenAny(signal, changed);
            }
        }
        finally
        {
            attempt.Cancel();
            // A blocked client must never send GamesPlayed, even an empty list.
            if (sent is not null && !blocked && !(signal.IsCompletedSuccessfully && signal.Result == SteamSignal.Blocked))
                connection.Send(null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _worker;
        _stop.Dispose();
    }
}
