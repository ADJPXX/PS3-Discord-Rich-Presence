using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using PS3DiscordRichPresence.Helpers;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class DesktopLifetimeTests
{
    [Fact]
    public void LongTooltipsRespectTheShellLimitAndKeepUnicodeIntact()
    {
        var prefix = App.TrayText("");
        var status = new string('a', 125 - prefix.Length);
        Assert.Equal(prefix + status + "🎮", App.TrayText(status + "🎮"));
        Assert.Equal(prefix + status + "…", App.TrayText(status + "🎮 game"));
        Assert.Equal(127, App.TrayText(new string('a', 500)).Length);
    }

    [Theory]
    [InlineData("🚴🏽‍♀️")]
    [InlineData("🇧🇷")]
    [InlineData("a\u0301")]
    public void TruncatedTooltipsPreserveWholeTextElements(string element)
    {
        var prefix = App.TrayText("");
        var message = new string('a', 126 - prefix.Length - (element.Length - 1));
        Assert.Equal(prefix + message + "…", App.TrayText(message + element + "more"));
    }

    [Fact]
    public async Task DashboardIsVisibleOnlyInWindowModeAndReloadWaitsForCleanup()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ui = new TaskCompletionSource<App>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dashboardAttempts = 0;
        var starts = 0;
        var cleanups = 0;
        var overlap = 0;
        var icons = new List<Icon>();
        Forms.ContextMenuStrip? firstMenu = null;

        async Task RunMonitor(Action<MonitorView> publish, CancellationToken token)
        {
            var run = Interlocked.Increment(ref starts);
            if (Volatile.Read(ref cleanups) != run - 1)
                Interlocked.Exchange(ref overlap, 1);

            try
            {
                if (run is 2 or 3)
                {
                    var game = new GameInfo { Name = "Journey", TitleId = "BCUS98316" };
                    var sample = new PollResult(false, new WebManReading(game, true, null),
                        "CPU 55°C", "Discord is unavailable.");
                    publish(new MonitorView(false, sample.DisplayText, null, sample.Describe("192.0.2.1"))
                    {
                        Phase = MonitorPhase.Monitoring,
                        Sample = sample,
                        ConsoleAddress = "192.0.2.1",
                        CheckedAt = DateTimeOffset.UtcNow
                    });
                }
                else if (run == 4)
                {
                    var offline = new PollResult(false, new WebManReading(null, false, "Timed out."), null, null);
                    publish(new MonitorView(true, offline.DisplayText) { Sample = offline, Phase = MonitorPhase.Monitoring });
                }
                else
                {
                    publish(new MonitorView(true, "Waiting for configuration", "Startup warning")
                        { Phase = MonitorPhase.Setup });
                }
                await Task.Delay(Timeout.Infinite, token);
            }
            finally
            {
                if (run == 1)
                {
                    firstStopping.TrySetResult();
                    await allowFirstCleanup.Task.WaitAsync(guard.Token);
                }
                Interlocked.Increment(ref cleanups);
            }
        }

        var sta = new Thread(() =>
        {
            try
            {
                var app = new App(RunMonitor, () =>
                {
                    var icon = IconHelper.GetTrayIcon();
                    icons.Add(icon);
                    return icon;
                }, () =>
                {
                    if (++dashboardAttempts == 1)
                        throw new TypeInitializationException("Renderer", new DllNotFoundException());
                    return new MainWindow();
                });
                ui.SetResult(app);
                app.Run();
                finished.SetResult();
            }
            catch (Exception error)
            {
                ui.TrySetException(error);
                finished.TrySetException(error);
            }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        var application = await ui.Task.WaitAsync(guard.Token);

        async Task WaitForPresentation(Func<bool> ready)
        {
            while (!await application.Dispatcher.InvokeAsync(ready, DispatcherPriority.Background, guard.Token))
                await Task.Delay(20, guard.Token);
        }

        try
        {
            await WaitForPresentation(() => application.Tray is not null);
            await application.Dispatcher.InvokeAsync(() =>
            {
                Assert.Empty(application.Windows.OfType<MainWindow>());
                Assert.NotEqual(IntPtr.Zero, Assert.Single(icons).Handle);
                var tray = application.Tray!;
                Assert.True(tray.Visible);
                Assert.Contains("Startup warning", tray.Text);
                firstMenu = Assert.IsType<Forms.ContextMenuStrip>(tray.ContextMenuStrip);
                var items = firstMenu.Items.OfType<Forms.ToolStripMenuItem>().ToArray();
                Assert.Equal(new[] { "Edit configuration", "Reload configuration", "Copy diagnostics", "Exit" },
                    items.Select(item => item.Text));
                for (var i = 0; i < 10; i++)
                {
                    firstMenu.Show(new System.Drawing.Point(10, 10));
                    Assert.True(firstMenu.Visible);
                    firstMenu.Close();
                }
                Assert.Empty(application.Windows.OfType<MainWindow>());
                items[1].PerformClick();
                items[1].PerformClick();
            }, DispatcherPriority.Background, guard.Token);

            await firstStopping.Task.WaitAsync(guard.Token);
            Assert.Equal(1, Volatile.Read(ref starts));
            allowFirstCleanup.SetResult();
            await WaitForPresentation(() => application.Tray?.Text.Contains("Dashboard unavailable") == true);
            await application.Dispatcher.InvokeAsync(() =>
            {
                Assert.Equal(1, dashboardAttempts);
                Assert.Same(firstMenu, application.Tray!.ContextMenuStrip);
                Assert.True(application.Tray.Visible);
                firstMenu!.Items[1].PerformClick();
            }, DispatcherPriority.Background, guard.Token);

            await WaitForPresentation(() => application.MainWindow is MainWindow { IsVisible: true } window
                && window.ActivityTitle.Text == "Journey");
            await application.Dispatcher.InvokeAsync(() =>
            {
                Assert.Null(application.Tray);
                Assert.True(firstMenu!.IsDisposed);
                Assert.Throws<ObjectDisposedException>(() => icons[0].Handle);
                var window = Assert.IsType<MainWindow>(application.MainWindow);
                window.DiagnosticsTab.IsChecked = true;
                Assert.Equal(Visibility.Visible, window.DiagnosticsPage.Visibility);
                Assert.Equal(Visibility.Collapsed, window.OverviewPage.Visibility);
                Assert.Contains("Discord is unavailable.", window.StatusMessage.Text);
                window.OverviewTab.IsChecked = true;
                Assert.Equal("Online", window.ConsoleState.Text);
                Assert.Equal("❌ Offline", window.DiscordState.Text);
                Assert.Equal("CPU 55°C", window.Temperature.Text);
                Assert.Contains("BCUS98316", window.ActivityDetail.Text);
                var offline = new PollResult(false, new WebManReading(null, false, "Timed out."), null, null);
                window.Render(new MonitorView(false, offline.DisplayText) { Sample = offline });
                Assert.Equal("❌ Offline", window.ConsoleState.Text);
                Assert.Equal("❌ Offline", window.DiscordState.Text);
                Assert.Same(window.FindResource("Coral"), window.ConsoleState.Foreground);
                Assert.Same(window.ConsoleState.Foreground, window.DiscordState.Foreground);
                Assert.Equal("Discord: ❌ Offline\nPS3: ❌ Offline", window.StatusMessage.Text);

                var invalid = new PollResult(true, new WebManReading(null, true, "HTTP 503"), null, null);
                window.Render(new MonitorView(false, invalid.DisplayText) { Sample = invalid });
                Assert.Equal("Status unavailable", window.ConsoleState.Text);
                Assert.Same(window.FindResource("Amber"), window.ConsoleState.Foreground);
                Assert.Equal("Online", window.DiscordState.Text);
                window.Width = 375;
                window.UpdateLayout();
                Assert.Equal(1, Grid.GetRow(window.DiscordCard));
                window.Width = 820;
                window.UpdateLayout();
                Assert.Equal(0, Grid.GetRow(window.DiscordCard));
                window.ReconnectButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, DispatcherPriority.Background, guard.Token);

            await WaitForPresentation(() => application.Tray is not null && icons.Count == 2);
            await application.Dispatcher.InvokeAsync(() =>
            {
                Assert.DoesNotContain(application.Windows.OfType<MainWindow>(), window => window.IsVisible);
                Assert.EndsWith("Discord: ❌ Offline\nPS3: ❌ Offline", application.Tray!.Text);
                var menu = application.Tray.ContextMenuStrip!;
                var exit = Assert.Single(menu.Items.OfType<Forms.ToolStripMenuItem>(), item => item.Text == "Exit");
                menu.Show(new System.Drawing.Point(10, 10));
                exit.PerformClick();
            }, DispatcherPriority.Background, guard.Token);
            await finished.Task.WaitAsync(guard.Token);
            Assert.Equal(4, Volatile.Read(ref starts));
            Assert.Equal(4, Volatile.Read(ref cleanups));
            Assert.Equal(0, Volatile.Read(ref overlap));
            Assert.Throws<ObjectDisposedException>(() => icons[1].Handle);
        }
        finally
        {
            allowFirstCleanup.TrySetResult();
            if (!application.Dispatcher.HasShutdownStarted && !finished.Task.IsCompleted)
                await application.Dispatcher.InvokeAsync(application.Shutdown);
        }
    }
}
