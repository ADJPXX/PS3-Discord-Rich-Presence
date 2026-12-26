using System.IO;
using System.Text;
using System.Text.Json;
using PS3DiscordRichPresence.Models;
using PS3DiscordRichPresence.Services;

namespace PS3DiscordRichPresence.Tests;

public sealed class SteamSessionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ps3-steam-").FullName;
    private string ConfigPath => Path.Combine(_directory, "PS3config.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Steam":null}""")]
    [InlineData("""{"Steam":{"Enabled":"true"}}""")]
    [InlineData("""{"Steam":{"Enabled":false}}""")]
    [InlineData("""{"Steam":{"Enabled":true,"TitleFormat":[]}}""")]
    public async Task OnlyExplicitOptInEnablesLoginAndMalformedOptionsDoNotBreakDiscord(string json)
    {
        await File.WriteAllTextAsync(ConfigPath, json);
        Assert.False(await SteamCommands.IsEnabledAsync(ConfigPath));
        Assert.Equal(Config.DefaultClientId, JsonSerializer.Deserialize<Config>(json)!.ClientId);
    }

    [Fact]
    public async Task TemplateDisablesSteamAndAValidOptInEnablesLogin()
    {
        Assert.False(await SteamCommands.IsEnabledAsync(ConfigPath));
        await ConfigService.InstallTemplateAsync(ConfigPath, CancellationToken.None);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(ConfigPath));
        var steam = json.RootElement.GetProperty("Steam");
        Assert.False(steam.GetProperty("Enabled").GetBoolean());
        Assert.Equal("[PS3] {game}", steam.GetProperty("TitleFormat").GetString());
        await File.WriteAllTextAsync(ConfigPath, """{"Steam":{"Enabled":true}}""");
        Assert.True(await SteamCommands.IsEnabledAsync(ConfigPath));
    }

    [Fact]
    public async Task DpapiProtectsBothFieldsAndLogoutRevokesOnlyTheSavedSession()
    {
        var sample = new SteamCredentials("test-account", "fake-refresh-value");
        using (var store = new SteamSessionStore(_directory))
        {
            Assert.Null(store.Load());
            store.Save(sample);
            Assert.Throws<IOException>(() => new SteamSessionStore(_directory));
            var path = Assert.Single(Directory.GetFiles(_directory, "*.dat"));
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sample.AccountName)));
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sample.RefreshToken)));
        }
        using var reopened = new SteamSessionStore(_directory);
        var credentials = reopened.Load()!;
        var login = SteamConnection.CreateLogOn(credentials);
        Assert.Equal(sample.AccountName, login.Username);
        Assert.Equal(sample.RefreshToken, login.AccessToken);
        Assert.Null(login.Password);
        Assert.True(login.ShouldRememberPassword);
        Assert.True(login.LoginID > 0);
        Assert.DoesNotContain(sample.RefreshToken, credentials.ToString());
        Assert.True(await SteamCommands.LogoutAsync(reopened, value => Task.FromResult(value == sample.RefreshToken)));
        Assert.Null(reopened.Load());
    }

    [Fact]
    public async Task LocalLogoutStillWorksOfflineOrWithADamagedSession()
    {
        using var store = new SteamSessionStore(_directory);
        store.Save(new SteamCredentials("test-account", "test-value"));
        Assert.False(await SteamCommands.LogoutAsync(store, _ => throw new IOException()));
        Assert.Null(store.Load());

        store.Save(new SteamCredentials("test-account", "test-value"));
        await File.WriteAllTextAsync(Assert.Single(Directory.GetFiles(_directory, "*.dat")), "unreadable");
        Assert.False(await SteamCommands.LogoutAsync(store, _ => Task.FromResult(true)));
        Assert.Null(store.Load());
    }
}
