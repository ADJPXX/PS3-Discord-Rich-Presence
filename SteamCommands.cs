using System.IO;
using System.Text.Json;
using System.Windows;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;
using SteamKit2;
using SteamKit2.Internal;

namespace PS3DiscordRichPresence;

internal static class SteamCommands
{
    internal static async Task<int> RunAsync(string command)
    {
        const string caption = "PS3 Discord Rich Presence";
        try
        {
            if (command == "--steam-login" && !await IsEnabledAsync(ConfigService.JsonPath))
            {
                MessageBox.Show("Set Steam.Enabled to true in PS3config.json before signing in.", caption);
                return 1;
            }

            using var store = new SteamSessionStore();
            if (command == "--steam-login")
            {
                if (store.Exists)
                {
                    MessageBox.Show("A Steam session is already saved. Run --steam-logout before signing in again.", caption);
                    return 1;
                }
                var login = new SteamLoginWindow(store.Save);
                login.ShowDialog();
                return login.SessionSaved ? 0 : 1;
            }

            var revoked = await LogoutAsync(store, RevokeAsync);
            MessageBox.Show(revoked
                ? "Signed out. No Steam session is saved on this PC for this Windows user."
                : "The local Steam session was deleted. Steam did not confirm revocation. " +
                  "Remove this app from Authorized Devices in Steam Guard.", caption);
            return revoked ? 0 : 1;
        }
        catch (Exception)
        {
            MessageBox.Show("Could not access the Steam session. Exit other instances of the app and " +
                "check PS3config.json and your local app data permissions.", caption, MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return 1;
        }
    }

    internal static async Task<bool> IsEnabledAsync(string path)
    {
        if (!File.Exists(path))
            return false;
        var json = await ConfigService.ReadSnapshotAsync(path, CancellationToken.None);
        return JsonSerializer.Deserialize<Config>(json)?.Steam.Enabled == true;
    }

    internal static async Task<bool> LogoutAsync(SteamSessionStore store, Func<string, Task<bool>> revoke)
    {
        try
        {
            var session = store.Load();
            return session is null || await revoke(session.RefreshToken);
        }
        catch (Exception)
        {
            // Cleanup must also work offline and for an unreadable DPAPI file.
            return false;
        }
        finally
        {
            store.Delete();
        }
    }

    private static async Task<bool> RevokeAsync(string refreshToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var client = new SteamClient();
        try
        {
            client.Connect();
            while (true)
            {
                var callback = await client.WaitForCallbackAsync(timeout.Token);
                if (callback is SteamClient.DisconnectedCallback)
                    return false;
                if (callback is SteamClient.ConnectedCallback)
                    break;
            }

            var service = client.GetRequiredHandler<SteamUnifiedMessages>().CreateService<Authentication>();
            var result = await service.RevokeToken(new CAuthentication_Token_Revoke_Request
            {
                token = refreshToken,
                revoke_action = EAuthTokenRevokeAction.k_EAuthTokenRevokeLogout
            }).ToTask().WaitAsync(timeout.Token);
            return result.Result == EResult.OK;
        }
        finally
        {
            client.Disconnect();
        }
    }
}
