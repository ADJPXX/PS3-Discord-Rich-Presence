using SteamKit2;
using SteamKit2.Internal;

namespace PS3DiscordRichPresence.Services;

internal enum SteamSignal { Ready, Blocked, Free, Disconnected, Yield, InvalidSession, RateLimited }

internal interface ISteamConnection : IDisposable
{
    Task<SteamSignal> ReadAsync(CancellationToken token);
    void Send(SteamGame? game);
}

internal sealed class SteamConnection : ISteamConnection
{
    private readonly SteamClient _client = new();
    private readonly SteamCredentials _credentials;
    private readonly SteamUser _user;
    private bool _online;

    internal SteamConnection(SteamCredentials credentials)
    {
        _credentials = credentials;
        _user = _client.GetRequiredHandler<SteamUser>();
        _client.Connect();
    }

    public async Task<SteamSignal> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            switch (await _client.WaitForCallbackAsync(token))
            {
                case SteamClient.ConnectedCallback:
                    _user.LogOn(CreateLogOn(_credentials));
                    break;
                case SteamUser.LoggedOnCallback login:
                    return login.Result == EResult.OK ? SteamSignal.Ready : Failure(login.Result);
                case SteamUser.PlayingSessionStateCallback state:
                    return state.PlayingBlocked ? SteamSignal.Blocked : SteamSignal.Free;
                case SteamUser.LoggedOffCallback logout:
                    return Failure(logout.Result);
                case SteamClient.DisconnectedCallback:
                    return SteamSignal.Disconnected;
            }
        }
    }

    internal static SteamUser.LogOnDetails CreateLogOn(SteamCredentials credentials) => new()
    {
        Username = credentials.AccountName,
        AccessToken = credentials.RefreshToken,
        ShouldRememberPassword = true,
        MachineName = "PS3 Discord Rich Presence",
        // SteamKit's default is derived from the IP and can collide with a desktop session.
        LoginID = (uint)Random.Shared.Next(1, int.MaxValue)
    };

    internal static SteamSignal Failure(EResult result) => result switch
    {
        EResult.LoggedInElsewhere or EResult.AlreadyLoggedInElsewhere or EResult.LogonSessionReplaced or
            EResult.PasswordRequiredToKickSession => SteamSignal.Yield,
        EResult.Expired or EResult.Revoked or EResult.InvalidPassword or EResult.AccessDenied or
            EResult.AccountLogonDenied or EResult.AccountLoginDeniedNeedTwoFactor or EResult.AccountDisabled or
            EResult.AccountNotFound or EResult.RequirePasswordReEntry or EResult.CachedCredentialInvalid or
            EResult.AccountLockedDown or EResult.AccountDeleted or EResult.Banned or EResult.IPBanned or
            EResult.IPLoginRestrictionFailed or EResult.AccountLogonDeniedNoMail => SteamSignal.InvalidSession,
        EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle or EResult.LimitExceeded or
            EResult.AccountLimitExceeded or EResult.AccountActivityLimitExceeded => SteamSignal.RateLimited,
        _ => SteamSignal.Disconnected
    };

    public void Send(SteamGame? game)
    {
        if (!_online && game is not null)
        {
            _client.GetRequiredHandler<SteamFriends>().SetPersonaState(EPersonaState.Online);
            _online = true;
        }
        _client.Send(CreateMessage(game));
    }

    internal static ClientMsgProtobuf<CMsgClientGamesPlayed> CreateMessage(SteamGame? game)
    {
        var message = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayedWithDataBlob);
        if (game is not null)
        {
            // SteamKit sets AppType to Shortcut and derives ModID from both strings.
            var shortcut = new GameID($"PS3/{game.TitleId}", game.Title);
            message.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed
            {
                game_id = shortcut.ToUInt64(),
                game_extra_info = game.Title
            });
        }
        return message;
    }

    public void Dispose()
    {
        try
        {
            if (_client.IsConnected && _client.SteamID is not null)
                _user.LogOff();
        }
        finally
        {
            _client.Disconnect();
        }
    }
}
