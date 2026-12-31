using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using NSubstitute;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class EquivalentCoverTests
{
    private const string Header = "TITLES = https://www.gametdb.com (type: PS3 language: EN version: 20261227023727)\n";
    private const string Catalog = Header + """
        BLUS31493 = MXGP: The Official Motocross Videogame
        NPEB02193 = MXGP - The Official Motocross Videogame Compact
        BLES01984 = MXGP: The Official Motocross Videogame
        NPEA00502 = Gran Turismo 6
        BCES01893 = Gran Turismo 6
        """;

    [Fact]
    public async Task MissingCoversShareTheCatalogAndCacheTheResolvedImageUnderTheOriginalId()
    {
        var handler = new Handler(path => path is "/ps3/cover/EN/BLES01984.jpg" or "/ps3/cover/EN/BCES01893.jpg");
        using var images = new GameImageService(handler, fallbackAsset: "xmb");

        var mxgp = await images.GetImageAsync("blus31493");
        Assert.Equal("https://art.gametdb.com/ps3/cover/EN/BLES01984.jpg", mxgp);
        var count = handler.Paths.Count;
        Assert.Equal(mxgp, await images.GetImageAsync("BLUS31493"));
        Assert.Equal(count, handler.Paths.Count);

        Assert.EndsWith("/EN/BCES01893.jpg", await images.GetImageAsync("NPEA00502"));
        Assert.Equal(1, handler.CatalogRequests);
        Assert.DoesNotContain(handler.Paths, path => path.EndsWith("/NPEB02193.jpg"));
    }

    [Fact]
    public async Task ConflictingCatalogIdsAreSkippedWithoutDiscardingOtherGames()
    {
        var handler = new Handler(path => path is "/ps3/cover/EN/BCES01893.jpg" or "/ps3/cover/EN/BLES01984.jpg",
            () => Catalog + "\nBCES01893 = Different game\nBCES01893 = Gran Turismo 6\n");
        using var images = new GameImageService(handler, fallbackAsset: "xmb");
        Assert.Equal("xmb", await images.GetImageAsync("NPEA00502"));
        Assert.EndsWith("/EN/BLES01984.jpg", await images.GetImageAsync("BLUS31493"));
        Assert.Equal(1, handler.CatalogRequests);
    }

    [Fact]
    public async Task LateOriginalRegionWinsWithoutFetchingTheCatalog()
    {
        var handler = new Handler(path => path == "/ps3/cover/HU/BLUS31493.jpg");
        using var images = new GameImageService(handler);
        Assert.EndsWith("/HU/BLUS31493.jpg", await images.GetImageAsync("BLUS31493"));
        Assert.Equal(0, handler.CatalogRequests);
    }

    [Fact]
    public async Task UnlistedIdCanUseTheFullNormalizedWebManNameLocally()
    {
        var handler = new Handler(path => path == "/ps3/cover/EN/BLES01984.jpg");
        using var images = new GameImageService(handler);

        var result = await images.GetImageAsync("NPUB31601", "  mXgP™  - The Official  Motocross Videogame ", default);

        Assert.EndsWith("/EN/BLES01984.jpg", result);
        Assert.DoesNotContain(handler.Paths, path => path.Contains("MXGP", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Gran Turismo 5")]
    [InlineData("Gran Turismo 6 (Demo)")]
    [InlineData("Gran Turismo 6 HD")]
    [InlineData("Gran Turismo 6 Anniversary Edition")]
    [InlineData("Gran Turismo 6 - Nissan GT Academy 2013")]
    [InlineData("Gran Turismo")]
    public async Task SimilarNamesAndMisleadingWebManLabelsNeverOverrideACatalogTitle(string other)
    {
        var handler = new Handler(path => !path.EndsWith("/NPEA00502.jpg"),
            () => Header + $"NPEA00502 = Gran Turismo 6\nBCES12345 = {other}\n");
        using var images = new GameImageService(handler);
        Assert.Equal("npea00502", await images.GetImageAsync("NPEA00502", other, default));
        Assert.Equal(1, handler.CatalogRequests);
        Assert.All(handler.Paths, path => Assert.EndsWith("/NPEA00502.jpg", path));
    }

    [Fact]
    public async Task MissingFirstEquivalentStillChecksAnotherEdition()
    {
        string? first = null;
        var handler = new Handler(path =>
        {
            var id = path.Split('/')[^1];
            if (id == "NPEA00502.jpg")
                return false;
            Interlocked.CompareExchange(ref first, id, null);
            return first != id;
        }, () => Catalog + "\nBCUS98296 = Gran Turismo 6\n");
        using var images = new GameImageService(handler);

        var result = await images.GetImageAsync("NPEA00502");

        Assert.NotNull(first);
        Assert.Contains(first, new[] { "BCES01893.jpg", "BCUS98296.jpg" });
        Assert.EndsWith(first == "BCES01893.jpg" ? "/BCUS98296.jpg" : "/BCES01893.jpg", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("../unsafe")]
    public async Task ANameAloneCannotTriggerANetworkRequest(string? id)
    {
        var handler = new Handler(_ => true);
        using var images = new GameImageService(handler);
        Assert.Equal("xmb", await images.GetImageAsync(id, "Gran Turismo 6", default));
        Assert.Empty(handler.Paths);
        Assert.Equal(0, handler.CatalogRequests);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("oversize")]
    [InlineData("invalidId")]
    [InlineData("html")]
    public async Task UnusableCatalogKeepsTheRegisteredFallback(string failure)
    {
        var handler = new Handler(path => !path.EndsWith("/NPEA00502.jpg"), () => failure switch
        {
            "network" => throw new HttpRequestException("Offline"),
            "oversize" => Catalog + "\n" + new string('x', 2 * 1024 * 1024),
            "invalidId" => Header + "NPEA00502 = Gran Turismo 6\n../unsafe = Gran Turismo 6\n",
            _ => "<html>Unavailable</html>"
        });
        using var images = new GameImageService(handler, fallbackAsset: "xmb");

        Assert.Equal("xmb", await images.GetImageAsync("NPEA00502"));
        Assert.Equal(1, handler.CatalogRequests);
        Assert.All(handler.Paths, path => Assert.EndsWith("/NPEA00502.jpg", path));
    }

    [Fact]
    public async Task CallerCancellationDuringCatalogFetchDoesNotCacheTheFailure()
    {
        using var stop = new CancellationTokenSource();
        var handler = new Handler(path => path == "/ps3/cover/EN/BLES01984.jpg", () =>
        {
            if (stop.IsCancellationRequested)
                return Catalog;
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        using var images = new GameImageService(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => images.GetImageAsync("BLUS31493", stop.Token));
        Assert.EndsWith("/EN/BLES01984.jpg", await images.GetImageAsync("BLUS31493"));
    }

    [Fact]
    public async Task SingleMatchingEditionMayHaveOnlyALateRegionalCover()
    {
        var handler = new Handler(path => path == "/ps3/cover/HU/BCES01893.jpg");
        using var images = new GameImageService(handler);
        Assert.EndsWith("/HU/BCES01893.jpg", await images.GetImageAsync("NPEA00502"));
    }

    [Fact]
    public async Task SeveralPressingsFromOneRegionDoNotCrowdOutOtherMarkets()
    {
        var handler = new Handler(path => path == "/ps3/cover/US/BCUS98296.jpg", () => Catalog + """

            BCES01905 = Gran Turismo 6
            BCES01977 = Gran Turismo 6
            BCES11111 = Gran Turismo 6
            BCES22222 = Gran Turismo 6
            BCUS98296 = Gran Turismo 6
            """);
        using var images = new GameImageService(handler);
        Assert.EndsWith("/US/BCUS98296.jpg", await images.GetImageAsync("NPEA00502"));
    }

    [Fact]
    public async Task LateCoverOnlyUpdatesTheImageAndKeepsTheOriginalIdentityAndStartTime()
    {
        const string url = "https://art.gametdb.com/ps3/cover/EN/BLES01984.jpg";
        var game = new GameInfo { Name = "MXGP - The Official Motocross Videogame", TitleId = "BLUS31493" };
        var handler = new DelayedCatalog(new Handler(path => path.EndsWith("/EN/BLES01984.jpg")));
        using var images = new GameImageService(handler, fallbackAsset: "xmb");
        var discord = Substitute.For<IDiscordPresence>();
        discord.IsPipeConnected.Returns(true);
        var updates = new List<(string? Id, string? Name, string Image, DateTime? Started)>();
        discord.UpdateAsync(Arg.Any<GameInfo>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var current = call.Arg<GameInfo>();
                updates.Add((current.TitleId, current.Name, call.ArgAt<string>(2), call.Arg<DateTime?>()));
                return true;
            });
        var observations = new List<string?>();
        void Observe(PollResult result) => observations.Add(result.Reading.Game?.TitleId);
        var monitor = new PresenceMonitor(new Config(), discord,
            _ => Task.FromResult(new WebManReading(game, true, null)), images.GetCurrentImageAsync,
            TimeProvider.System);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await monitor.PollAsync(guard.Token, Observe);
        await monitor.PollAsync(guard.Token, Observe).WaitAsync(TimeSpan.FromSeconds(1));
        var first = Assert.Single(updates);
        Assert.Equal("xmb", first.Image);
        Assert.NotNull(first.Started);
        handler.Release.TrySetResult();
        while (updates.Count == 1)
        {
            await Task.Delay(10, guard.Token);
            var result = await monitor.PollAsync(guard.Token, Observe);
            Assert.Contains("(BLUS31493)", result.Describe(null));
        }
        await monitor.PollAsync(guard.Token, Observe);
        Assert.Equal(2, updates.Count);
        Assert.Equal(("BLUS31493", "MXGP - The Official Motocross Videogame", url, first.Started), updates[1]);
        Assert.Equal(["BLUS31493"], observations);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task SwitchingGamesCancelsThePreviousSearchAndNeverShowsItsCover()
    {
        var handler = new DelayedCatalog(new Handler(path => path.EndsWith("/US/BCUS98111.jpg")));
        using var images = new GameImageService(handler);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new GameInfo { TitleId = "BLUS31493", Name = "MXGP" };
        var second = new GameInfo { TitleId = "BCUS98111", Name = "God of War III" };
        Assert.Equal("blus31493", await images.GetCurrentImageAsync(first, guard.Token));
        Assert.EndsWith("/US/BCUS98111.jpg", await images.GetCurrentImageAsync(second, guard.Token));
        await handler.Canceled.Task.WaitAsync(guard.Token);
        Assert.EndsWith("/US/BCUS98111.jpg", await images.GetCurrentImageAsync(second, guard.Token));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task MissingArtworkBoundsRequestsAndRetriesAfterTheCacheExpires()
    {
        var clock = new CoverClock();
        var handler = new Handler(_ => false, () => Catalog + """

            BCAS25018 = Gran Turismo 6
            BCUS98296 = Gran Turismo 6
            NPUA81049 = Gran Turismo 6
            NPJA00113 = Gran Turismo 6
            """);
        using var images = new GameImageService(handler, clock: clock);

        Assert.Equal("npea00502", await images.GetImageAsync("NPEA00502"));
        var calls = handler.Paths.Count;
        Assert.InRange(calls, 21, 44);
        Assert.Equal(calls, handler.Paths.Distinct().Count());
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal("npea00502", await images.GetImageAsync("NPEA00502"));
        Assert.Equal(calls, handler.Paths.Count);
        clock.Now = clock.Now.AddMinutes(4);
        Assert.Equal("npea00502", await images.GetImageAsync("NPEA00502"));
        Assert.Equal(2 * calls, handler.Paths.Count);
        Assert.Equal(1, handler.CatalogRequests);
    }

    [Fact]
    public async Task RateLimitedServerStopsBeforeAnyOtherRequests()
    {
        var handler = new RateLimited();
        using var images = new GameImageService(handler, fallbackAsset: "xmb");
        Assert.Equal("xmb", await images.GetImageAsync("BLUS31493"));
        Assert.Equal("xmb", await images.GetImageAsync("BLUS31493"));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task SwitchingBackReusesCoversAndDoesNotConfuseNamesForUnlistedIds()
    {
        var handler = new Handler(path => path is "/ps3/cover/EN/BLES01984.jpg" or "/ps3/cover/EN/BCES01893.jpg");
        using var images = new GameImageService(handler);
        var first = await images.GetImageAsync("NPUB31601", "MXGP - The Official Motocross Videogame", default);
        Assert.EndsWith("/BLES01984.jpg", first);
        Assert.EndsWith("/BCES01893.jpg", await images.GetImageAsync("NPEA00502"));
        var calls = handler.Paths.Count;
        Assert.Equal(first, await images.GetImageAsync("npub31601", "MXGP - The Official Motocross Videogame", default));
        Assert.Equal(calls, handler.Paths.Count);
        Assert.EndsWith("/BCES01893.jpg", await images.GetImageAsync("NPUB31601", "Gran Turismo 6", default));
    }

    [Fact]
    public async Task TransientFailureKeepsThePreviousCoverForABoundedTime()
    {
        var clock = new CoverClock();
        var failing = false;
        var handler = new Handler(_ => failing ? throw new HttpRequestException() : true);
        using var images = new GameImageService(handler, clock: clock, fallbackAsset: "xmb");
        var url = await images.GetImageAsync("BCUS98111");
        Assert.EndsWith("/BCUS98111.jpg", url);
        clock.Now = clock.Now.AddMinutes(61);
        failing = true;
        Assert.Equal(url, await images.GetImageAsync("BCUS98111"));
        Assert.Equal(2, handler.Paths.Count);
        Assert.Equal(url, await images.GetImageAsync("BCUS98111"));
        Assert.Equal(2, handler.Paths.Count);
        clock.Now = clock.Now.AddHours(2);
        Assert.Equal("xmb", await images.GetImageAsync("BCUS98111"));
    }

    [Fact]
    public async Task RetryAfterAppliesAcrossTitlesAndExpires()
    {
        var clock = new CoverClock();
        var handler = new RateLimited();
        using var images = new GameImageService(handler, clock: clock);
        Assert.Equal("blus31493", await images.GetImageAsync("BLUS31493"));
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal("bcus98111", await images.GetImageAsync("BCUS98111"));
        Assert.Equal(1, handler.Requests);
        clock.Now = clock.Now.AddMinutes(2);
        await images.GetImageAsync("BCUS98111");
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task HtmlWithTitleShapedLinesCannotSupplyAlternateIds()
    {
        var handler = new Handler(path => path.EndsWith("/BLES01984.jpg"), () =>
            "<html>Service unavailable\n" + Catalog + "\n</html>");
        using var images = new GameImageService(handler, fallbackAsset: "xmb");
        Assert.Equal("xmb", await images.GetImageAsync("BLUS31493"));
    }

    private sealed class RateLimited : HttpMessageHandler
    {
        internal int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
            return Task.FromResult(response);
        }
    }

    private sealed class CoverClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class DelayedCatalog(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "www.gametdb.com")
            {
                Interlocked.Increment(ref Requests);
                using var registration = token.Register(() => Canceled.TrySetResult());
                await Release.Task.WaitAsync(token);
            }
            return await base.SendAsync(request, token);
        }
    }

    private sealed class Handler(Func<string, bool> hasCover, Func<string>? catalog = null) : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Paths { get; } = new();
        private int _catalogRequests;
        internal int CatalogRequests => Volatile.Read(ref _catalogRequests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri == "https://www.gametdb.com/ps3tdb.txt?LANG=EN")
            {
                Interlocked.Increment(ref _catalogRequests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(catalog?.Invoke() ?? Catalog)
                });
            }

            Assert.Equal("art.gametdb.com", uri.Host);
            Assert.Empty(uri.Query);
            Paths.Enqueue(uri.AbsolutePath);
            if (!hasCover(uri.AbsolutePath))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var image = new ByteArrayContent([0xff, 0xd8, 0xff]);
            image.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = image });
        }
    }
}
