using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace PS3DiscordRichPresence.Services;

// Keep the default Object.ToString() so the session cannot be formatted into a log message.
internal sealed class SteamCredentials(string accountName, string refreshToken)
{
    public string AccountName { get; } = accountName;
    public string RefreshToken { get; } = refreshToken;
}

internal sealed class SteamSessionStore : IDisposable
{
    private readonly string _path;
    private readonly FileStream _lease;

    internal SteamSessionStore(string? directory = null)
    {
        if (directory is null)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(appData))
                throw new DirectoryNotFoundException();
            directory = Path.Combine(appData, "PS3DiscordRichPresence");
        }

        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "steam-session.dat");
        // Log in, log out or run exactly one Steam worker for this Windows user.
        _lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal bool Exists => File.Exists(_path);

    internal SteamCredentials? Load()
    {
        if (!Exists)
            return null;

        var data = ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser);
        try
        {
            var session = JsonSerializer.Deserialize<SteamCredentials>(data);
            if (string.IsNullOrWhiteSpace(session?.AccountName) || string.IsNullOrWhiteSpace(session.RefreshToken))
                throw new InvalidDataException();
            return session;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    internal void Save(SteamCredentials session)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(session);
        var staging = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(staging, encrypted);
            File.Move(staging, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            File.Delete(staging);
        }
    }

    internal void Delete() => File.Delete(_path);
    public void Dispose() => _lease.Dispose();
}
