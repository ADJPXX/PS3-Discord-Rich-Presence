using System.Text;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;
using SteamKit2;
using SteamKit2.Internal;

namespace PS3DiscordRichPresence.Tests;

public sealed class SteamProtocolTests
{
    [Fact]
    public void ShortcutRoundTripsThroughSteamKitAndClearsWithAnEmptyList()
    {
        static CMsgClientGamesPlayed Decode(SteamGame? game)
        {
            var message = SteamConnection.CreateMessage(game);
            Assert.Equal(EMsg.ClientGamesPlayedWithDataBlob, message.MsgType);
            var packet = new PacketClientMsgProtobuf(message.MsgType, message.Serialize());
            return new ClientMsgProtobuf<CMsgClientGamesPlayed>(packet).Body;
        }

        var first = new SteamGame("BCUS98316", "[PS3] Journey");
        var item = Assert.Single(Decode(first).games_played);
        var id = new GameID(item.game_id);
        Assert.Equal(GameID.GameType.Shortcut, id.AppType);
        Assert.Equal(0u, id.AppID);
        Assert.Equal(first.Title, item.game_extra_info);
        Assert.Equal(item.game_id, Assert.Single(Decode(first).games_played).game_id);
        Assert.NotEqual(item.game_id, Assert.Single(Decode(first with { TitleId = "BCES12345" }).games_played).game_id);
        Assert.Empty(Decode(null).games_played);
    }

    [Fact]
    public void TextIsSanitizedAndLimitedWithoutSplittingUnicode()
    {
        var game = new GameInfo { Name = "  Journey\r\n\u0000🎮\u2028Demo\u202E " };
        Assert.Equal("Journey 🎮 Demo (PS3)", SteamGame.From(game, "{game} (PS3)")!.Title);
        Assert.Equal("[PS3] Journey 🎮 Demo", SteamGame.From(game, "missing placeholder")!.Title);
        game.Name = new string('a', 125) + "🎮";
        var title = SteamGame.From(game, "{game}")!.Title;
        Assert.Equal(125, Encoding.UTF8.GetByteCount(title));
        Assert.Equal(new string('a', 125), title);
        Assert.Equal(new string('a', 122) + " (PS3)", SteamGame.From(game, "{game} (PS3)")!.Title);
        Assert.StartsWith("[PS3] ", SteamGame.From(game, new string('語', 50) + "{game}")!.Title);
        game.Name = "\u0000\n\t ";
        Assert.Null(SteamGame.From(game, null));
    }

    [Theory]
    [InlineData(EResult.LoggedInElsewhere, SteamSignal.Yield)]
    [InlineData(EResult.LogonSessionReplaced, SteamSignal.Yield)]
    [InlineData(EResult.AlreadyLoggedInElsewhere, SteamSignal.Yield)]
    [InlineData(EResult.Revoked, SteamSignal.InvalidSession)]
    [InlineData(EResult.Expired, SteamSignal.InvalidSession)]
    [InlineData(EResult.CachedCredentialInvalid, SteamSignal.InvalidSession)]
    [InlineData(EResult.RateLimitExceeded, SteamSignal.RateLimited)]
    [InlineData(EResult.NoConnection, SteamSignal.Disconnected)]
    public void SeparatesConflictsAndInvalidCredentialsFromTransportFailures(EResult result, object expected) =>
        Assert.Equal(expected, SteamConnection.Failure(result));
}
