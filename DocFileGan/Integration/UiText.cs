using System.Globalization;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DocFileKuu.Integration;

internal static class UiText
{
    private static readonly Dictionary<string, string> Fallback = LoadFallback();
    private static IReadOnlyDictionary<string, string> strings = Fallback;
    public static string Digest { get; private set; } = "fallback";
    public static string Get(string id) => strings.TryGetValue(id, out var value) ? value :
        Fallback.GetValueOrDefault(id, "[" + id + "]");

    private static Dictionary<string, string> LoadFallback()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DocFileKuu.Fallback.resources")!;
        using var reader = new ResourceReader(stream);
        return reader.Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    public static void Load(string path)
    {
        var result = new Dictionary<string, string>(Fallback);
        try
        {
            if (new FileInfo(path).Length > 1048576) throw new InvalidDataException("RESOURCE_TOO_LARGE");
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 1048576) throw new InvalidDataException("RESOURCE_TOO_LARGE");
            using var input = new MemoryStream(bytes);
            using var xml = XmlReader.Create(input, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1048576 });
            var document = XDocument.Load(xml, LoadOptions.PreserveWhitespace);
            if (document.Root?.Name != "root" || document.Descendants().Any(e => e.Ancestors().Count() > 16))
                throw new InvalidDataException("INVALID_RESOURCE");
            var entries = document.Root.Elements("data").ToArray();
            if (entries.Length > 1000) throw new InvalidDataException("TOO_MANY_RESOURCES");
            foreach (var group in entries.GroupBy(e => (string?)e.Attribute("name")))
            {
                var id = group.Key;
                var entry = group.First();
                if (group.Count() != 1 || id is null || id.Length > 128 || !Fallback.ContainsKey(id) ||
                    entry.Attribute("type") != null || entry.Attribute("mimetype") != null) continue;
                var value = entry.Element("value");
                if (value == null || value.HasElements || value.Value.Length > 4096) continue;
                try
                {
                    if (!Arguments(value.Value).SequenceEqual(Arguments(Fallback[id]))) continue;
                    result[id] = value.Value;
                }
                catch (FormatException) { Console.Error.WriteLine("RESOURCE_FORMAT: " + id); }
            }
            Digest = Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or InvalidDataException)
        { Console.Error.WriteLine("RESOURCE_FALLBACK: " + e.GetType().Name); Digest = "fallback"; }
        strings = result;
    }

    private static IEnumerable<int> Arguments(string value)
    {
        var format = System.Text.CompositeFormat.Parse(value);
        // Parsing validates escaped braces and all format items; retain repeated indexes.
        return System.Text.RegularExpressions.Regex.Matches(value.Replace("{{", "").Replace("}}", ""),
            @"\{(\d+)(?:[,}:])").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).Order();
    }
}

