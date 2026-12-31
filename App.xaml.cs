using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using PS3DiscordRichPresence.Helpers;
using PS3DiscordRichPresence.Services;
using Forms = System.Windows.Forms;

namespace PS3DiscordRichPresence;

public partial class App
{
    private readonly Func<Action<MonitorView>, CancellationToken, Task> _run;
    private readonly Func<Icon> _loadIcon;
    private readonly Func<MainWindow> _createDashboard;
    private MonitorSession? _session;
    private DispatcherTimer? _timer;
    private Forms.NotifyIcon? _tray;
    private Icon? _icon;
    private MainWindow? _statusWindow;
    private MonitorView? _displayed;
    private long _retryTrayAfter;
    private bool _dashboardUnavailable;
    private bool _closing;
    private bool _restarting;

    public App() : this(MonitorSession.RunAsync) { }

    internal App(Func<Action<MonitorView>, CancellationToken, Task> run, Func<Icon>? loadIcon = null,
        Func<MainWindow>? createDashboard = null)
    {
        _run = run;
        _loadIcon = loadIcon ?? IconHelper.GetTrayIcon;
        _createDashboard = createDashboard ?? (() => new MainWindow());
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // PresentationNative can first request its C++ runtime during process exit.
        // Load the bundled copy while the extraction directory still exists. It must
        // remain loaded through native teardown, beyond WPF's OnExit callback.
        if (!NativeLibrary.TryLoad("vcruntime140_cor3.dll", typeof(Application).Assembly,
                DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32, out _))
            System.Diagnostics.Trace.TraceWarning("The WPF C++ runtime could not be preloaded.");
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();
        _session = new MonitorSession(_run);
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _timer.Tick += RefreshView;
        _timer.Start();
    }

    internal Forms.NotifyIcon? Tray => _tray;

    private void RefreshView(object? sender, EventArgs e)
    {
        var view = _session?.Latest;
        if (_closing || _restarting || view is null)
            return;

        if (!view.UseTray && !_dashboardUnavailable)
        {
            if (view == _displayed)
                return;
            try
            {
                ShowDashboard(view);
                DisposeTray();
                _displayed = view;
                return;
            }
            catch (Exception error) when (error.GetBaseException() is DllNotFoundException)
            {
                // Keep the tray controls available if the WPF renderer cannot load.
                System.Diagnostics.Trace.TraceError("Dashboard unavailable: {0}", error);
                _dashboardUnavailable = true;
            }
        }

        if (_tray is not null && view == _displayed)
            return;
        if (_tray is null && Environment.TickCount64 >= _retryTrayAfter)
            CreateTray();
        if (_tray is not null)
        {
            if (_statusWindow?.IsVisible == true)
                _statusWindow.Hide();
            var status = _dashboardUnavailable ? "Dashboard unavailable. Restart the application." :
                view.Warning ?? view.Message;
            var tooltip = TrayText(status);
            if (_tray.Text != tooltip)
                _tray.Text = tooltip;
        }
        _displayed = view;
    }

    internal static string TrayText(string status)
    {
        var text = $"PS3 Discord Rich Presence\n{status}";
        if (text.Length <= 127)
            return text;
        var end = 0;
        while (end < 126)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(end));
            if (end + length > 126)
                break;
            end += length;
        }
        return text[..end] + "…";
    }

    private void CreateTray()
    {
        try
        {
            // Both components use the Windows message loop. Opening the menu must
            // never create a WPF HwndTarget just to determine the cursor's DPI.
            _icon = _loadIcon();
            _tray = new Forms.NotifyIcon();
            var menu = new Forms.ContextMenuStrip();
            _tray.ContextMenuStrip = menu;
            menu.Items.Add("Edit configuration", null, (_, _) =>
            {
                if (ConfigurationEditor.TryOpen() is { } error)
                    _tray?.ShowBalloonTip(5000, "Configuration", error, Forms.ToolTipIcon.Warning);
            });
            menu.Items.Add("Reload configuration", null, Reconnect);
            menu.Items.Add("Copy diagnostics", null, (_, _) =>
            {
                if (_session?.Latest is not { } view)
                    return;
                try
                {
                    Forms.Clipboard.SetText(view.Report);
                }
                catch (ExternalException)
                {
                    _tray?.ShowBalloonTip(5000, "Diagnostics", "Clipboard is busy. Try again.", Forms.ToolTipIcon.Warning);
                }
            });
            menu.Items.Add("Exit", null, RequestExit);
            _tray.Icon = _icon;
            _tray.Visible = true;
        }
        catch (Exception error) when (error is IOException or ArgumentException or ExternalException)
        {
            DisposeTray();
            System.Diagnostics.Trace.TraceWarning("Notification area icon is unavailable: {0}", error.Message);
            _retryTrayAfter = Environment.TickCount64 + 10_000;
        }
    }

    private void ShowDashboard(MonitorView view)
    {
        if (_statusWindow is null)
        {
            _statusWindow = _createDashboard();
            _statusWindow.Closed += RequestExit;
            _statusWindow.ExitButton.Click += RequestExit;
            _statusWindow.ReconnectButton.Click += Reconnect;
        }
        _statusWindow.Render(view);
        if (!_statusWindow.IsVisible)
            _statusWindow.Show();
    }

    private async void Reconnect(object? sender, EventArgs e) => await ReloadAsync();

    internal async Task ReloadAsync()
    {
        if (_closing || _restarting || _session is null)
            return;

        _restarting = true;
        _timer?.Stop();
        if (_statusWindow is not null)
            _statusWindow.ReconnectButton.IsEnabled = false;
        try
        {
            await _session.DisposeAsync();
            if (_closing)
                return;

            _displayed = null;
            _dashboardUnavailable = false;
            _retryTrayAfter = 0;
            _session = new MonitorSession(_run);
            _timer?.Start();
        }
        finally
        {
            _restarting = false;
            if (_statusWindow is not null)
                _statusWindow.ReconnectButton.IsEnabled = !_closing;
        }
    }

    private async void RequestExit(object? sender, EventArgs e)
    {
        if (_closing)
            return;
        _closing = true;
        _timer?.Stop();
        try
        {
            if (_session is not null)
                await _session.DisposeAsync();
        }
        finally
        {
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _closing = true;
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Tick -= RefreshView;
        }
        try
        {
            // Windows can end the session without invoking either UI exit command.
            // The worker runs on the pool and never posts to or waits for the dispatcher.
            _session?.StopAsync().GetAwaiter().GetResult();
        }
        finally
        {
            DisposeTray();
            base.OnExit(e);
        }
    }

    private void DisposeTray()
    {
        var tray = _tray;
        _tray = null;
        var menu = tray?.ContextMenuStrip;
        try
        {
            tray?.Dispose();
        }
        finally
        {
            menu?.Dispose();
            _icon?.Dispose();
            _icon = null;
        }
    }
}
