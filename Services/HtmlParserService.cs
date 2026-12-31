using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using PS3DiscordRichPresence.Models;

namespace PS3DiscordRichPresence.Services;

public sealed class HtmlParserService
{
    internal const int MaxPageLength = 512 * 1024;
    private static readonly Regex Temperatures = new(
        @"CPU[\s:]*([0-9]{1,3})(?:\s*°?\s*([CF]))?.*?RSX[\s:]*([0-9]{1,3})(?:\s*°?\s*([CF]))?",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    // Keep numbers that are part of a title (e.g. "Disney Infinity 2.0").
    private static readonly Regex VersionSuffix = new(@"\s+(?:v\d+(?:\.\d+)+|\d+\.\d{2})[a-z]?$",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsTitleId(string? value) => value is { Length: 9 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public GameInfo? Parse(string? html) => Parse(html, discovery: false);

    internal GameInfo? Parse(string? html, bool discovery)
    {
        if (string.IsNullOrWhiteSpace(html) || html.Length > MaxPageLength)
            return null;

        var document = new HtmlDocument
        {
            OptionMaxNestedChildNodes = 128,
            OptionUseIdAttribute = false,
            OptionCheckSyntax = false
        };
        try
        {
            document.LoadHtml(html);
        }
        // HtmlAgilityPack uses a plain Exception for its nesting limit.
        catch (Exception ex) when (ex.GetType() == typeof(Exception) &&
                                   ex.Message.StartsWith("Document has more than ", StringComparison.Ordinal))
        {
            Trace.TraceWarning("Invalid webMAN HTML structure: {0}", ex.Message);
            return null;
        }

        // Visit anchors once. The game link can precede the temperature and XMB markers.
        HtmlNode? thermalNode = null, titleNode = null, legacyTitle = null;
        bool hasMemory = false, explicitXmb = false, hasExit = false, multiMan = false;
        foreach (var link in document.DocumentNode.Descendants("a"))
        {
            var href = link.GetAttributeValue("href", "");
            if (href == "/cpursx.ps3?up")
                thermalNode ??= link;
            var path = LinkPath(href);
            if (IsMemoryLink(path))
            {
                var memory = Text(link);
                if (memory.StartsWith("MEM:", StringComparison.OrdinalIgnoreCase))
                {
                    hasMemory = true;
                    explicitXmb |= memory.Contains("(XMB)", StringComparison.OrdinalIgnoreCase);
                }
            }
            hasExit |= IsExitLink(path);
            multiMan |= href.Contains("mmCM", StringComparison.OrdinalIgnoreCase);
            if (titleNode != null)
                continue;
            if (path.EndsWith("-ver.xml", StringComparison.OrdinalIgnoreCase))
            {
                // A mismatched update URL is not an older-style title link.
                var id = Text(link);
                if (IsTitleId(id) && path.EndsWith($"/{id}-ver.xml", StringComparison.OrdinalIgnoreCase))
                    titleNode = link;
            }
            else if (legacyTitle == null && link.GetAttributeValue("target", "").Equals("_blank", StringComparison.OrdinalIgnoreCase)
                     && IsRetailId(Text(link)))
                legacyTitle = link;
        }

        // Discovery needs a real status link, not a path in a comment or script.
        if (discovery && thermalNode == null)
            return null;

        var inGame = !explicitXmb && (hasMemory || hasExit);
        if (thermalNode != null || inGame)
            titleNode ??= legacyTitle;
        multiMan &= !explicitXmb;
        var match = thermalNode == null ? Match.Empty : Temperatures.Match(Text(thermalNode));
        if (!match.Success && titleNode == null && !multiMan && !inGame && !explicitXmb)
            return null;

        var game = new GameInfo
        {
            IsOnMultiman = multiMan,
            IsOnXmb = explicitXmb || (!multiMan && !inGame && titleNode == null),
            Name = multiMan ? "multiMAN" : "PlayStation 3"
        };
        if (match.Success)
        {
            game.CpuTemperature = FormatTemperature("CPU", match.Groups[1], match.Groups[2]);
            game.RsxTemperature = FormatTemperature("RSX", match.Groups[3], match.Groups[4]);
        }

        if (game.IsOnXmb || multiMan)
            return game;

        game.Name = "Unknown";
        if (titleNode == null)
            return game;

        game.TitleId = Text(titleNode).ToUpperInvariant();
        for (var sibling = titleNode.NextSibling; sibling != null; sibling = sibling.NextSibling)
        {
            if (sibling.NodeType == HtmlNodeType.Comment)
                continue;
            var href = sibling.GetAttributeValue("href", "");
            var path = LinkPath(href);
            if (sibling.Name is "br" or "hr" || sibling == thermalNode || IsExitLink(path) ||
                path.EndsWith("-ver.xml", StringComparison.OrdinalIgnoreCase))
                break;
            var name = Text(sibling);
            if (IsMemoryLink(path) && name.StartsWith("MEM:", StringComparison.OrdinalIgnoreCase))
                break;
            var title = CleanTitle(name);
            if (title.Length == 0)
                continue;
            if (title.EnumerateRunes().Any(rune => Rune.IsLetterOrDigit(rune) ||
                    Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.OtherSymbol))
                game.Name = VersionSuffix.Replace(title, "");
            break;
        }
        return game;
    }

    // Titles are shared by the dashboard, diagnostics and Discord. Preserve joined
    // emoji and combining marks, but do not let a title inject another status line.
    private static string CleanTitle(string text)
    {
        if (text.Length == 0)
            return text;

        var result = new StringBuilder(text.Length);
        var space = false;
        foreach (var ch in text)
        {
            if (ch is '\u061c' or '\u200b' or '\u200e' or '\u200f' or '\ufeff' or
                >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')
                continue;
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                space = result.Length > 0;
                continue;
            }
            if (space)
                result.Append(' ');
            space = false;
            result.Append(ch);
        }
        return result.ToString();
    }

    private static bool IsMemoryLink(ReadOnlySpan<char> path) => path is "/games.ps3" or "/browser.ps3$slaunch";

    private static bool IsExitLink(ReadOnlySpan<char> path) =>
        path.EndsWith("/xmb.ps3$exit", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> LinkPath(string href)
    {
        var end = href.AsSpan().IndexOfAny('?', '#');
        return end < 0 ? href.AsSpan() : href.AsSpan(0, end);
    }

    private static bool IsRetailId(string id) => id.Length == 9 &&
        id[..4].All(char.IsAsciiLetter) && id[4..].All(char.IsAsciiDigit);

    private static string FormatTemperature(string label, Group value, Group unit) =>
        $"{label} {value.Value}°{(unit.Success ? unit.Value.ToUpperInvariant() : "C")}";

    private static string Text(HtmlNode node) => WebUtility.HtmlDecode(node.InnerText).Trim();
}
