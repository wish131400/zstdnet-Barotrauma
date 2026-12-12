using System.Xml;
using System.Xml.Linq;

namespace ZstdNet;

internal readonly record struct StatisticsSettings(bool Enabled, int IntervalSeconds, bool AdaptiveRetries = false)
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
            bool existing = File.Exists(path);
            var document = existing ? XDocument.Load(path) : new XDocument(
                new XElement("ZstdNet",
                    new XElement("ClientOverlay", new XAttribute("enabled", true), new XAttribute("intervalSeconds", 1)),
                    new XElement("ServerLog", new XAttribute("enabled", true), new XAttribute("intervalSeconds", 60))));
            var root = document.Root!;
            if (root.Name == "ZstdNet" && root.Element("AdaptiveEventRetries") == null)
            {
                root.Add(new XComment(" 仅独立服，设为 true 可减少重复事件重发，丢包时可能增加等待。 Dedicated server only. Fewer retries may delay recovery on packet loss. "),
                    new XElement("AdaptiveEventRetries", new XAttribute("enabled", false)));
                SaveDefaults(document, path, existing);
            }

            var settings = root.Element(section);
            bool enabled = !bool.TryParse((string?)settings?.Attribute("enabled"), out bool value) || value;
            int seconds = int.TryParse((string?)settings?.Attribute("intervalSeconds"), out int n) && n > 0 ? n : fallback;
            bool adaptive = bool.TryParse((string?)root.Element("AdaptiveEventRetries")?.Attribute("enabled"), out bool retry) && retry;
            return new(enabled, seconds, adaptive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            Console.WriteLine($"[ZstdNet] Using default settings for {section}: {error.Message}");
            return new(true, fallback);
        }
    }

    private static void SaveDefaults(XDocument document, string path, bool existing)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            try
            {
                document.Save(temp);
                File.Move(temp, path, overwrite: existing);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Read-only installations can still use the settings loaded above.
            Console.WriteLine($"[ZstdNet] Could not update ZstdNet.xml: {error.Message}");
        }
    }
}
