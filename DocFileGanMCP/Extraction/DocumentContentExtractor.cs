using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace DocFileKuuMCP.Extraction;

internal sealed record ExtractionResult(
    bool Success,
    string ExtractedKind,
    string Text,
    bool IsLikelyDocumentByFormat,
    string ErrorCode = "",
    string ErrorMessage = "");

internal sealed class DocumentContentExtractor
{
    private const long MaxExtractableFileBytes = 64L * 1024 * 1024;
    private const int MaxStoredChars = 120_000;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".log", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".html", ".htm", ".rtf"
    };

    private static readonly HashSet<string> KnownNonDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico", ".svg",
        ".psd", ".ai", ".eps", ".dwg", ".dxf", ".stl", ".obj", ".fbx", ".blend",
        ".zip", ".7z", ".rar", ".tar", ".gz",
        ".mp3", ".wav", ".flac", ".m4a", ".mp4", ".mov", ".avi", ".mkv", ".webm",
        ".exe", ".dll", ".msi", ".iso", ".bin"
    };

    static DocumentContentExtractor()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public ExtractionResult Extract(string filePath)
    {
        try
        {
            if (Directory.Exists(filePath))
                return new(true, "folder", "", false);

            var info = new FileInfo(filePath);
            if (!info.Exists)
                return new(false, "missing", "", false, "FILE_MISSING", "File does not exist.");
            if (info.Length == 0)
                return new(true, "empty", "", TextExtensions.Contains(info.Extension) || IsOfficeOrPdf(info.Extension), "EMPTY_FILE", "File is empty.");
            if (info.Length > MaxExtractableFileBytes)
                return new(false, "too_large", "", false, "FILE_TOO_LARGE", "File exceeds maximum extraction size.");

            var ext = info.Extension.ToLowerInvariant();
            if (KnownNonDocumentExtensions.Contains(ext))
                return new(true, "non_document_binary", "", false);

            if (TextExtensions.Contains(ext))
                return ExtractPlainText(filePath);

            return ext switch
            {
                ".docx" => ExtractDocx(filePath),
                ".xlsx" => ExtractXlsx(filePath),
                ".pptx" => ExtractPptx(filePath),
                ".pdf" => ExtractPdf(filePath),
                _ => TryProbeUnknownFile(filePath)
            };
        }
        catch (InvalidDataException)
        {
            return new(false, "corrupted_or_encrypted", "", false, "CORRUPTED_OR_ENCRYPTED", "Archive or Office structure could not be read (possibly encrypted or corrupted).");
        }
        catch (IOException ex)
        {
            return new(false, "io_error", "", false, "FILE_LOCKED_OR_IO", ex.Message);
        }
        catch (Exception ex)
        {
            return new(false, "extract_failed", "", false, "EXTRACTION_FAILED", ex.GetType().Name);
        }
    }

    private static bool IsOfficeOrPdf(string ext) =>
        ext.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase) ||
        ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    private static ExtractionResult ExtractPlainText(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (IsLikelyEncryptedOle(bytes))
            return new(false, "encrypted_ole", "", false, "ENCRYPTED_FILE", "Password-protected Office container.");

        var text = DecodeTextBytes(bytes);
        return new(true, "text", Truncate(text), !string.IsNullOrWhiteSpace(text));
    }

    private static ExtractionResult TryProbeUnknownFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var sampleLen = (int)Math.Min(8192, fs.Length);
        var sample = new byte[sampleLen];
        var read = fs.Read(sample, 0, sampleLen);
        var nullCount = 0;
        for (var i = 0; i < read; i++)
        {
            if (sample[i] == 0) nullCount++;
        }
        if (nullCount > 0)
            return new(true, "binary", "", false);

        fs.Position = 0;
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        var text = DecodeTextBytes(ms.ToArray());
        return new(true, "probed_text", Truncate(text), text.Trim().Length >= 4);
    }

    private static string DecodeTextBytes(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8Strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    private static bool IsLikelyEncryptedOle(byte[] header) =>
        header.Length >= 8 &&
        header[0] == 0xD0 && header[1] == 0xCF && header[2] == 0x11 && header[3] == 0xE0 &&
        header[4] == 0xA1 && header[5] == 0xB1 && header[6] == 0x1A && header[7] == 0xE1;

    private static XDocument LoadSafeXml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 20_000_000,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        return XDocument.Load(reader);
    }

    private static ExtractionResult ExtractDocx(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[8];
        if (fs.Read(head, 0, head.Length) == 8 && IsLikelyEncryptedOle(head))
            return new(false, "encrypted_docx", "", false, "ENCRYPTED_FILE", "Password-protected Word document.");
        fs.Position = 0;

        using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
        var docEntry = archive.GetEntry("word/document.xml");
        if (docEntry is null)
            return new(false, "invalid_docx", "", false, "INVALID_DOCX", "word/document.xml not found.");

        using var entryStream = docEntry.Open();
        var xdoc = LoadSafeXml(entryStream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var sb = new StringBuilder();
        foreach (var para in xdoc.Descendants(w + "p"))
        {
            var line = new StringBuilder();
            foreach (var node in para.Descendants())
            {
                if (node.Name == w + "t") line.Append(node.Value);
                else if (node.Name == w + "tab") line.Append('\t');
                else if (node.Name == w + "br") line.AppendLine();
            }
            var str = line.ToString().TrimEnd();
            if (!string.IsNullOrWhiteSpace(str))
                sb.AppendLine(str);
            if (sb.Length >= MaxStoredChars) break;
        }
        var extracted = Truncate(sb.ToString());
        return new(true, "docx", extracted, true);
    }

    private static ExtractionResult ExtractXlsx(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[8];
        if (fs.Read(head, 0, head.Length) == 8 && IsLikelyEncryptedOle(head))
            return new(false, "encrypted_xlsx", "", false, "ENCRYPTED_FILE", "Password-protected Excel workbook.");
        fs.Position = 0;

        using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
        var sharedStrings = new List<string>();
        var ssEntry = archive.GetEntry("xl/sharedStrings.xml");
        if (ssEntry is not null)
        {
            using var ssStream = ssEntry.Open();
            var ssDoc = LoadSafeXml(ssStream);
            XNamespace main = ssDoc.Root?.GetDefaultNamespace() ?? "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            foreach (var si in ssDoc.Descendants(main + "si"))
            {
                var cellText = string.Concat(si.Descendants(main + "t").Select(t => t.Value));
                sharedStrings.Add(cellText);
            }
        }

        var relMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
        if (relEntry is not null)
        {
            using var relStream = relEntry.Open();
            var relDoc = LoadSafeXml(relStream);
            foreach (var rel in relDoc.Root?.Elements() ?? Enumerable.Empty<XElement>())
            {
                var id = (string?)rel.Attribute("Id");
                var target = (string?)rel.Attribute("Target");
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
                {
                    var normalized = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target.TrimStart('/');
                    relMap[id] = normalized;
                }
            }
        }

        var sheetInfos = new List<(string Name, string EntryPath)>();
        var wbEntry = archive.GetEntry("xl/workbook.xml");
        if (wbEntry is not null)
        {
            using var wbStream = wbEntry.Open();
            var wbDoc = LoadSafeXml(wbStream);
            XNamespace main = wbDoc.Root?.GetDefaultNamespace() ?? "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            foreach (var sheet in wbDoc.Descendants(main + "sheet"))
            {
                var name = (string?)sheet.Attribute("name") ?? "Sheet";
                var rid = (string?)sheet.Attribute(r + "id") ?? "";
                if (relMap.TryGetValue(rid, out var path))
                    sheetInfos.Add((name, path));
            }
        }

        if (sheetInfos.Count == 0)
        {
            foreach (var e in archive.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName))
                sheetInfos.Add((Path.GetFileNameWithoutExtension(e.Name), e.FullName));
        }

        var sb = new StringBuilder();
        foreach (var (sheetName, entryPath) in sheetInfos)
        {
            var sheetEntry = archive.GetEntry(entryPath);
            if (sheetEntry is null) continue;
            sb.AppendLine($"[Sheet: {sheetName}]");
            using var sStream = sheetEntry.Open();
            var sDoc = LoadSafeXml(sStream);
            XNamespace main = sDoc.Root?.GetDefaultNamespace() ?? "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            foreach (var row in sDoc.Descendants(main + "row"))
            {
                var cells = new List<string>();
                foreach (var c in row.Elements(main + "c"))
                {
                    var coord = (string?)c.Attribute("r") ?? "";
                    var type = (string?)c.Attribute("t") ?? "";
                    var formula = c.Element(main + "f")?.Value;
                    var rawVal = c.Element(main + "v")?.Value;
                    string resolved = "";
                    if (type == "s" && int.TryParse(rawVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) && idx >= 0 && idx < sharedStrings.Count)
                        resolved = sharedStrings[idx];
                    else if (type == "inlineStr")
                        resolved = string.Concat(c.Descendants(main + "t").Select(t => t.Value));
                    else if (!string.IsNullOrEmpty(rawVal))
                        resolved = rawVal;

                    if (string.IsNullOrWhiteSpace(resolved) && string.IsNullOrWhiteSpace(formula))
                        continue;

                    if (!string.IsNullOrWhiteSpace(formula))
                        cells.Add($"{coord}: {resolved} (formula: ={formula})");
                    else
                        cells.Add($"{coord}: {resolved}");
                }
                if (cells.Count > 0)
                    sb.AppendLine(string.Join(" | ", cells));
                if (sb.Length >= MaxStoredChars) break;
            }
            if (sb.Length >= MaxStoredChars) break;
        }
        return new(true, "xlsx", Truncate(sb.ToString()), true);
    }

    private static ExtractionResult ExtractPptx(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";

        var slides = archive.Entries
            .Where(e => Regex.IsMatch(e.FullName, @"^ppt/slides/slide\d+\.xml$", RegexOptions.IgnoreCase))
            .OrderBy(e =>
            {
                var m = Regex.Match(e.Name, @"\d+");
                return m.Success ? int.Parse(m.Value, CultureInfo.InvariantCulture) : 0;
            })
            .ToList();

        var sb = new StringBuilder();
        var slideNo = 0;
        foreach (var slide in slides)
        {
            slideNo++;
            using var stream = slide.Open();
            var xdoc = LoadSafeXml(stream);
            var texts = xdoc.Descendants(a + "t").Select(t => t.Value.Trim()).Where(v => v.Length > 0).ToList();
            if (texts.Count > 0)
            {
                sb.AppendLine($"[Slide {slideNo}]");
                sb.AppendLine(string.Join(" ", texts));
            }
            if (sb.Length >= MaxStoredChars) break;
        }
        return new(true, "pptx", Truncate(sb.ToString()), true);
    }

    private static ExtractionResult ExtractPdf(string filePath)
    {
        try
        {
            using var pdf = PdfDocument.Open(filePath);
            var sb = new StringBuilder();
            foreach (var page in pdf.GetPages())
            {
                var pageText = page.Text?.Trim();
                if (!string.IsNullOrWhiteSpace(pageText))
                {
                    sb.AppendLine($"[Page {page.Number}]");
                    sb.AppendLine(pageText);
                }
                if (sb.Length >= MaxStoredChars) break;
            }
            var result = Truncate(sb.ToString());
            if (string.IsNullOrWhiteSpace(result))
                return new(true, "pdf_image_only", "", false, "IMAGE_ONLY_PDF", "PDF contains no extractable text (OCR is out of initial scope).");
            return new(true, "pdf", result, true);
        }
        catch (Exception ex) when (ex.GetType().Name.Contains("Encrypted", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, "encrypted_pdf", "", false, "ENCRYPTED_FILE", "Password-protected PDF.");
        }
    }

    private static string Truncate(string input) =>
        input.Length <= MaxStoredChars ? input : input[..MaxStoredChars];
}
