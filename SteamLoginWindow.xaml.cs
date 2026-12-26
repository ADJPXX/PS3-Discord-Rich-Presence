using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using PS3DiscordRichPresence.Services;
using QRCoder;
using SteamKit2;
using SteamKit2.Authentication;

namespace PS3DiscordRichPresence;

internal partial class SteamLoginWindow : Window
{
    private readonly Action<SteamCredentials> _save;
    private CancellationTokenSource? _pending;
    private bool _closing;

    internal bool SessionSaved { get; private set; }

    internal SteamLoginWindow(Action<SteamCredentials> save)
    {
        InitializeComponent();
        _save = save;
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Loaded += SignIn;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_pending is null)
            return;

        // Keep the dispatcher alive until the sign-in connection has been released.
        e.Cancel = true;
        _closing = true;
        _pending.Cancel();
    }

    private async void SignIn(object sender, RoutedEventArgs e)
    {
        Loaded -= SignIn;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _pending = deadline;
        var error = "Steam sign-in failed. Check your connection and run --steam-login again.";
        try
        {
            var result = await AuthenticateAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(result.AccountName) || string.IsNullOrWhiteSpace(result.RefreshToken))
                throw new InvalidDataException();

            error = "Windows could not save the Steam session. Check your local app data permissions and try again.";
            _save(new SteamCredentials(result.AccountName, result.RefreshToken));
            SessionSaved = true;
            Status.Text = "Steam sign-in saved for this Windows user. Close this window and start the app normally.";
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Status.Text = "Steam sign-in timed out. Run --steam-login again for a new code.";
        }
        catch (Exception)
        {
            // Authentication exceptions can contain sensitive details.
            Status.Text = error;
        }
        finally
        {
            _pending = null;
            Code.Source = null;
            CodeFrame.Visibility = Reminder.Visibility = Visibility.Collapsed;
            CloseButton.Content = "Close";
            if (_closing)
                _ = Dispatcher.InvokeAsync(Close);
        }
    }

    private async Task<AuthPollResult> AuthenticateAsync(CancellationToken token)
    {
        var client = new SteamClient();
        try
        {
            client.Connect();
            while (true)
            {
                var callback = await client.WaitForCallbackAsync(token);
                if (callback is SteamClient.ConnectedCallback)
                    break;
                if (callback is SteamClient.DisconnectedCallback)
                    throw new IOException();
            }

            var session = await client.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                DeviceFriendlyName = "PS3 Discord Rich Presence",
                IsPersistentSession = true
            }).WaitAsync(token);
            ShowCode(session.ChallengeURL);
            session.ChallengeURLChanged = () => Dispatcher.Invoke(() => ShowCode(session.ChallengeURL));
            return await session.PollingWaitForResultAsync(token).WaitAsync(token);
        }
        finally
        {
            client.Disconnect();
        }
    }

    private void ShowCode(string challenge)
    {
        if (_pending is not { IsCancellationRequested: false })
            return;

        var png = PngByteQRCodeHelper.GetQRCode(challenge, QRCodeGenerator.ECCLevel.M, 8, true);
        using var stream = new MemoryStream(png);
        Code.Source = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        CodeFrame.Visibility = Reminder.Visibility = Visibility.Visible;
        Status.Text = "Open Steam Guard in the Steam mobile app. Scan the QR code and approve the sign-in.";
    }
}
