using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

namespace PS3DiscordRichPresence.Helpers;

public static class IconHelper
{
    public static Icon GetTrayIcon()
    {
        try
        {
            using var stream = typeof(IconHelper).Assembly.GetManifestResourceStream("PS3DiscordRichPresence.Resources.ps.ico")
                ?? throw new FileNotFoundException("Embedded icon resource was not found.");
            return new Icon(stream);
        }
        catch (Exception error) when (error is IOException or ArgumentException or ExternalException)
        {
            Trace.TraceWarning("Using the default application icon: {0}", error.Message);
            return (Icon)SystemIcons.Application.Clone();
        }
    }
}
