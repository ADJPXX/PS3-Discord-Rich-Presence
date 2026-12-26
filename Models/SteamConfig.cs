using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PS3DiscordRichPresence.Models;

public sealed class SteamConfig
{
    public const string DefaultFormat = "[PS3] {game}";

    public bool Enabled { get; set; }
    public string TitleFormat { get; set; } = DefaultFormat;
}

// A malformed optional section must not stop webMAN or Discord.
internal sealed class SteamConfigConverter : JsonConverter<SteamConfig>
{
    public override bool HandleNull => true;

    public override SteamConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var section = JsonDocument.ParseValue(ref reader);
        try
        {
            return section.RootElement.Deserialize<SteamConfig>(options) ?? new SteamConfig();
        }
        catch (JsonException)
        {
            Trace.TraceWarning("Steam disabled. Check the Steam section in PS3config.json.");
            return new SteamConfig();
        }
    }

    public override void Write(Utf8JsonWriter writer, SteamConfig value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
