using System.Globalization;
using System.Text;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

internal sealed record SteamGame(string? TitleId, string Title)
{
    internal static SteamGame? From(GameInfo? game, string? format)
    {
        if (game is not { IsOnXmb: false, IsOnMultiman: false, Name: { } name })
            return null;

        const string placeholder = "{game}";
        if (format is null || Encoding.UTF8.GetByteCount(format) > 64 ||
            !format.Contains(placeholder, StringComparison.Ordinal) ||
            format.IndexOf(placeholder, StringComparison.Ordinal) != format.LastIndexOf(placeholder, StringComparison.Ordinal))
            format = SteamConfig.DefaultFormat;

        // Reserve room for both the prefix and suffix even for long, multibyte titles.
        var title = Clean(name, 128 - Encoding.UTF8.GetByteCount(format) + placeholder.Length);
        if (title.Length == 0 || title.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
            return null;
        return new SteamGame(game.TitleId, Clean(format.Replace(placeholder, title, StringComparison.Ordinal), 128));
    }

    private static string Clean(string text, int maxBytes)
    {
        var result = new StringBuilder();
        var bytes = 0;
        var space = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || Rune.IsWhiteSpace(rune) ||
                Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                space = result.Length > 0;
                continue;
            }
            bytes += rune.Utf8SequenceLength + (space ? 1 : 0);
            if (bytes > maxBytes)
                break;
            if (space)
                result.Append(' ');
            result.Append(rune);
            space = false;
        }
        return result.ToString();
    }
}
