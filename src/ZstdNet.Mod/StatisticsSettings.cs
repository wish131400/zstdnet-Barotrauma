using System.Xml;
using System.Xml.Linq;

namespace ZstdNet;

internal readonly record struct StatisticsSettings(bool Enabled, int IntervalSeconds)
{
    internal static StatisticsSettings Load()
    {
#if CLIENT
        const string section = "ClientOverlay";
        const int fallback = 1;
#else
        const string section = "ServerLog";
        const int fallback = 60;
#endif
        string path = Path.Combine(AppContext.BaseDirectory, "ZstdNet.xml");
        try
        {
            if (!File.Exists(path))
            {
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                new XElement("ZstdNet",
                    new XElement("ClientOverlay", new XAttribute("enabled", true), new XAttribute("intervalSeconds", 1)),
                    new XElement("ServerLog", new XAttribute("enabled", true), new XAttribute("intervalSeconds", 60))
                ).Save(file);
                return new(true, fallback);
            }

            var settings = XElement.Load(path).Element(section);
            bool enabled = !bool.TryParse((string?)settings?.Attribute("enabled"), out bool value) || value;
            int seconds = int.TryParse((string?)settings?.Attribute("intervalSeconds"), out int n) && n > 0 ? n : fallback;
            return new(enabled, seconds);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            Console.WriteLine($"[ZstdNet] Using default settings for {section}: {error.Message}");
            return new(true, fallback);
        }
    }
}
