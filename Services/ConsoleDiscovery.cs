using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PS3DiscordRichPresence.Services;

internal sealed record DiscoveryResult(IPAddress? Address, string Message);

// One search per monitor. Keep polling the configured address while a search is in flight.
internal sealed class ConsoleDiscovery : IAsyncDisposable
{
    private readonly Func<string?, CancellationToken, Task<DiscoveryResult>> _search;
    private readonly TimeProvider _clock;
    private CancellationTokenSource? _cancel;
    private Task<DiscoveryResult>? _pending;
    private long? _lastStarted;

    internal ConsoleDiscovery(Func<string?, CancellationToken, Task<DiscoveryResult>>? search = null,
        TimeProvider? clock = null)
    {
        _search = search ?? SearchAsync;
        _clock = clock ?? TimeProvider.System;
    }

    internal string? Notice { get; private set; }

    // Retain the reason through the cooldown instead of displaying a stale "Found" notice.
    internal void ReportFailure(string reason) => Notice = reason;

    internal IPAddress? Check(string? saved, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_pending is { IsCompletedSuccessfully: true })
        {
            var result = _pending.Result;
            _pending = null;
            _cancel!.Dispose();
            _cancel = null;
            Notice = result.Message;
            return result.Address;
        }

        if (_pending != null || _lastStarted is { } last && _clock.GetElapsedTime(last) < TimeSpan.FromMinutes(5))
            return null;

        _lastStarted = _clock.GetTimestamp();
        Notice = "Looking for webMAN on the local network.";
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        _pending = RunSearchAsync(saved, _cancel.Token);
        return null;
    }

    private async Task<DiscoveryResult> RunSearchAsync(string? saved, CancellationToken token)
    {
        try
        {
            return await _search(saved, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(null, token.IsCancellationRequested
                ? "Search canceled." : "Local search timed out. Verify the PS3 IP.");
        }
        catch (Exception error) when (error is NetworkInformationException or SocketException or
                                      UnauthorizedAccessException or System.IO.IOException or HttpRequestException or
                                      NotSupportedException or InvalidOperationException or ArgumentException)
        {
            Trace.TraceWarning("PS3 discovery failed: {0}", error.Message);
            return new(null, "Unable to check the local network. Verify the PS3 IP.");
        }
    }

    internal async Task ResetAsync()
    {
        Notice = null;
        if (_pending != null)
        {
            await _cancel!.CancelAsync().ConfigureAwait(false);
            await _pending.ConfigureAwait(false);
            _pending = null;
            _cancel.Dispose();
            _cancel = null;
        }
    }

    public ValueTask DisposeAsync() => new(ResetAsync());

    private static async Task<DiscoveryResult> SearchAsync(string? saved, CancellationToken token)
    {
        var previous = ConfigService.ParseAddress(saved);
        var candidates = LocalCandidates(previous);
        if (candidates.Count == 0)
            return new(null, "No unambiguous private LAN. Check the PS3 IP in PS3config.json.");

        using var client = WebManService.CreateClient(null, TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(1));
        var parser = new HtmlParserService();
        return await FindAsync(candidates, async (ip, ct) =>
        {
            var uri = WebManService.StatusUri(ip);
            var response = await WebManService.ReadPageAsync(client, uri, parser, true, ct).ConfigureAwait(false);
            return response.Game != null;
        }, token).ConfigureAwait(false);
    }

    internal static async Task<DiscoveryResult> FindAsync(IReadOnlyList<IPAddress> candidates,
        Func<IPAddress, CancellationToken, Task<bool>> isConsole, CancellationToken token)
    {
        IPAddress? first = null;
        var ambiguous = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(75));
        try
        {
            await Parallel.ForEachAsync(candidates, new ParallelOptions
            {
                CancellationToken = budget.Token,
                MaxDegreeOfParallelism = 6
            }, async (address, ct) =>
            {
                if (!await isConsole(address, ct).ConfigureAwait(false))
                    return;
                if (Interlocked.CompareExchange(ref first, address, null) != null)
                {
                    Volatile.Write(ref ambiguous, true);
                    await budget.CancelAsync().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!ambiguous)
                return new(null, "Local search timed out. Verify the PS3 IP.");
        }
        token.ThrowIfCancellationRequested();
        if (ambiguous)
            return new(null, "Multiple PS3 consoles found. Enter the desired IP in PS3config.json.");
        return first == null
            ? new(null, "No PS3 with webMAN found. Check the IP and webMAN.")
            : new(first, $"Found webMAN at {first}.");
    }

    private static IReadOnlyList<IPAddress> LocalCandidates(IPAddress? saved)
    {
        if (saved?.AddressFamily == AddressFamily.InterNetworkV6)
            return [];
        var networks = new List<IReadOnlyList<IPAddress>>();
        var alternatives = new List<IReadOnlyList<IPAddress>>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
                continue;
            var properties = adapter.GetIPProperties();
            var gateway = properties.GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            if (gateway == null || gateway.Address.Equals(IPAddress.Any))
                continue;
            foreach (var local in properties.UnicastAddresses)
            {
                var hosts = Candidates(local.Address, local.PrefixLength, gateway.Address, saved);
                if (hosts.Count > 0)
                    networks.Add(hosts);
                else if (saved != null)
                {
                    // A router change can move both devices to a new IPv4 subnet.
                    var alternative = Candidates(local.Address, local.PrefixLength, gateway.Address, null);
                    if (alternative.Count > 0)
                        alternatives.Add(alternative);
                }
            }
        }
        if (networks.Count == 0 && alternatives.Count == 1)
            return alternatives[0];
        return networks.Count == 1 ? networks[0] : [];
    }

    // Never leave the directly connected private IPv4 segment, even on a large subnet.
    internal static IReadOnlyList<IPAddress> Candidates(IPAddress local, int prefix, IPAddress gateway, IPAddress? saved)
    {
        if (local.AddressFamily != AddressFamily.InterNetwork || prefix is < 1 or > 30)
            return [];
        var bytes = local.GetAddressBytes();
        if (!(bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
              bytes[0] == 192 && bytes[1] == 168))
            return [];

        var mask = uint.MaxValue << (32 - Math.Max(24, prefix));
        var network = BinaryPrimitives.ReadUInt32BigEndian(bytes) & mask;
        if (saved != null && (saved.AddressFamily != AddressFamily.InterNetwork ||
            (BinaryPrimitives.ReadUInt32BigEndian(saved.GetAddressBytes()) & mask) != network))
            return [];

        var result = new List<IPAddress>();
        for (uint host = 1; host < ~mask; host++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes, network + host);
            var ip = new IPAddress(bytes);
            if (!ip.Equals(local) && !ip.Equals(gateway) && !ip.Equals(saved))
                result.Add(ip);
        }
        return result;
    }
}
