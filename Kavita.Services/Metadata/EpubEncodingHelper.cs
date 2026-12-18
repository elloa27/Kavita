using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Kavita.Services.Metadata;

#nullable enable

public sealed record FallbackOpfMetadata(
    string Title,
    string Series,
    string SeriesIndex,
    string TitleSort,
    IReadOnlyList<string> Creators,
    IReadOnlyList<string> Publishers,
    IReadOnlyList<string> Subjects,
    string Summary,
    string Language);

/// <summary>
/// Handles legacy CJK (CP949/EUC-KR, Shift_JIS/CP932, GB18030, Big5) OPF XML files and recovers
/// clean metadata when VersOne.Epub produces U+FFFD replacement characters or XmlReader rejects non-UTF8 bytes.
/// </summary>
public static partial class EpubEncodingHelper
{
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static EpubEncodingHelper()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static void EnsureRegistered()
    {
        // Triggers static constructor
    }

    [GeneratedRegex(@"<\?xml[^>]*?encoding\s*=\s*[""'](?<enc>[^""']+)[""'][^>]*?\?>", RegexOptions.IgnoreCase)]
    private static partial Regex XmlEncodingAttrRegex();

    [GeneratedRegex(@"(<\?xml[^>]*?encoding\s*=\s*[""'])([^""']+)([""'][^>]*?\?>)", RegexOptions.IgnoreCase)]
    private static partial Regex XmlEncodingReplaceRegex();

    [GeneratedRegex(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F]")]
    private static partial Regex IllegalXmlControlCharsRegex();

    public static bool IsGarbledWithReplacementChars(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('\uFFFD')) return false;
        var replacementCount = text.Count(c => c == '\uFFFD');
        var realLetterCount = text.Count(c => char.IsLetter(c) && c != '\uFFFD');
        return replacementCount > 0 && replacementCount >= realLetterCount;
    }

    public static bool ContainsReplacementChar(string? text)
    {
        return !string.IsNullOrEmpty(text) && text.Contains('\uFFFD');
    }

    public static XDocument LoadOpfDocumentSmart(Stream opfStream, out bool wasRecoveredFromLegacyEncoding)
    {
        using var ms = new MemoryStream();
        opfStream.CopyTo(ms);
        return LoadOpfDocumentFromBytes(ms.ToArray(), out wasRecoveredFromLegacyEncoding);
    }

    public static XDocument LoadOpfDocumentFromBytes(byte[] rawBytes, out bool wasRecoveredFromLegacyEncoding)
    {
        wasRecoveredFromLegacyEncoding = false;
        if (rawBytes.Length == 0)
        {
            throw new InvalidDataException("Empty OPF stream.");
        }

        var span = rawBytes.AsSpan();
        var hasUtf8Bom = span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF;
        if (hasUtf8Bom)
        {
            span = span[3..];
        }

        var prologPreview = Encoding.ASCII.GetString(span[..Math.Min(span.Length, 256)]);
        var declaredEncodingName = ExtractDeclaredEncoding(prologPreview);

        string? xmlText = null;

        // 1. If an explicit non-UTF-8 encoding is declared (e.g. euc-kr, shift_jis), try it first
        if (!string.IsNullOrEmpty(declaredEncodingName) && !IsUtfEncodingName(declaredEncodingName))
        {
            var declaredEnc = ResolveLegacyEncoding(declaredEncodingName);
            if (declaredEnc != null)
            {
                xmlText = declaredEnc.GetString(span);
                wasRecoveredFromLegacyEncoding = true;
            }
        }

        // 2. Otherwise try strict UTF-8
        if (xmlText == null)
        {
            if (span.Length >= 2 && ((span[0] == 0xFF && span[1] == 0xFE) || (span[0] == 0xFE && span[1] == 0xFF)))
            {
                var utf16 = span[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
                xmlText = utf16.GetString(span[2..]);
            }
            else
            {
                try
                {
                    xmlText = StrictUtf8.GetString(span);
                }
                catch (DecoderFallbackException)
                {
                    // Raw bytes are NOT valid UTF-8 (e.g. CP949/EUC-KR or Shift_JIS without/wrong prolog!)
                    xmlText = DecodeBestLegacyCjk(span);
                    wasRecoveredFromLegacyEncoding = true;
                }
            }
        }

        var sanitized = IllegalXmlControlCharsRegex().Replace(xmlText, string.Empty);
        if (sanitized.Length > 0 && sanitized[0] == '\uFEFF')
        {
            sanitized = sanitized[1..];
        }

        sanitized = XmlEncodingReplaceRegex().Replace(sanitized, "${1}UTF-8${3}", 1);
        return XDocument.Parse(sanitized, LoadOptions.None);
    }

    public static FallbackOpfMetadata? TryExtractCleanOpfMetadata(string epubFilePath)
    {
        try
        {
            using var fs = new FileStream(epubFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

            var containerEntry = zip.GetEntry("META-INF/container.xml")
                                 ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), "META-INF/container.xml", StringComparison.OrdinalIgnoreCase));
            if (containerEntry == null) return null;

            string? opfPath;
            using (var cs = containerEntry.Open())
            {
                var containerDoc = LoadOpfDocumentSmart(cs, out _);
                opfPath = (string?)containerDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path");
            }

            if (string.IsNullOrWhiteSpace(opfPath)) return null;
            var normOpf = opfPath.Replace('\\', '/').TrimStart('/');
            var opfEntry = zip.GetEntry(normOpf)
                           ?? zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), normOpf, StringComparison.OrdinalIgnoreCase));
            if (opfEntry == null) return null;

            XDocument opfDoc;
            using (var os = opfEntry.Open())
            {
                opfDoc = LoadOpfDocumentSmart(os, out _);
            }

            var metadata = opfDoc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
            if (metadata == null) return null;

            var title = metadata.Elements(DcNs + "title").Select(e => e.Value.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? string.Empty;
            var creators = metadata.Elements(DcNs + "creator")
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v) && !IsGarbledWithReplacementChars(v))
                .ToList();
            var publishers = metadata.Elements(DcNs + "publisher")
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v) && !IsGarbledWithReplacementChars(v))
                .ToList();
            var subjects = metadata.Elements(DcNs + "subject")
                .Select(e => e.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v) && !IsGarbledWithReplacementChars(v))
                .ToList();
            var summary = metadata.Elements(DcNs + "description").Select(e => e.Value.Trim()).FirstOrDefault() ?? string.Empty;
            var language = metadata.Elements(DcNs + "language").Select(e => e.Value.Trim()).FirstOrDefault() ?? string.Empty;

            var series = string.Empty;
            var seriesIndex = string.Empty;
            var titleSort = string.Empty;

            foreach (var meta in metadata.Elements().Where(e => e.Name.LocalName == "meta"))
            {
                var name = (string?)meta.Attribute("name");
                var content = (string?)meta.Attribute("content") ?? string.Empty;
                var prop = (string?)meta.Attribute("property");

                switch (name)
                {
                    case "calibre:series":
                        series = content.Trim();
                        break;
                    case "calibre:series_index":
                        seriesIndex = content.Trim();
                        break;
                    case "calibre:title_sort":
                        titleSort = content.Trim();
                        break;
                }

                switch (prop)
                {
                    case "belongs-to-collection":
                        series = meta.Value.Trim();
                        break;
                    case "group-position":
                        seriesIndex = meta.Value.Trim();
                        break;
                }
            }

            return new FallbackOpfMetadata(
                Title: title,
                Series: series,
                SeriesIndex: seriesIndex,
                TitleSort: titleSort,
                Creators: creators,
                Publishers: publishers,
                Subjects: subjects,
                Summary: IsGarbledWithReplacementChars(summary) ? string.Empty : summary,
                Language: language);
        }
        catch
        {
            return null;
        }
    }

    public static string? TryDeriveCleanTitleFromFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var fileStem = Path.GetFileNameWithoutExtension(filePath).Trim();
        var parentName = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty).Trim();

        if (!string.IsNullOrEmpty(fileStem) && !IsGarbledWithReplacementChars(fileStem))
        {
            // If filename is purely numeric like "01.epub", prepend clean parent directory name if available
            if (fileStem.All(c => char.IsDigit(c) || c is ' ' or '-' or '_' or '.') &&
                !string.IsNullOrEmpty(parentName) && !IsGarbledWithReplacementChars(parentName))
            {
                return $"{parentName} {fileStem}".Trim();
            }

            return fileStem;
        }

        if (!string.IsNullOrEmpty(parentName) && !IsGarbledWithReplacementChars(parentName))
        {
            return parentName;
        }

        return null;
    }

    private static string? ExtractDeclaredEncoding(string prolog)
    {
        var m = XmlEncodingAttrRegex().Match(prolog);
        return m.Success ? m.Groups["enc"].Value.Trim() : null;
    }

    private static bool IsUtfEncodingName(string name)
    {
        return name.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
               || name.Equals("utf8", StringComparison.OrdinalIgnoreCase)
               || name.Equals("utf-16", StringComparison.OrdinalIgnoreCase);
    }

    private static Encoding? ResolveLegacyEncoding(string rawName)
    {
        var normalized = rawName.Trim().ToLowerInvariant();
        try
        {
            return normalized switch
            {
                "euc-kr" or "euckr" or "ks_c_5601-1987" or "ksc5601" or "cp949" or "ms949" or "x-windows-949" or "korean" => Encoding.GetEncoding(949),
                "shift_jis" or "shift-jis" or "sjis" or "cp932" or "ms932" or "windows-31j" or "x-sjis" => Encoding.GetEncoding(932),
                "gb2312" or "gbk" or "cp936" or "gb18030" => Encoding.GetEncoding("GB18030"),
                "big5" or "cp950" => Encoding.GetEncoding(950),
                _ => Encoding.GetEncoding(rawName)
            };
        }
        catch
        {
            return null;
        }
    }

    private static string DecodeBestLegacyCjk(ReadOnlySpan<byte> bytes)
    {
        var candidates = new[] { 949, 932, 54936, 950, 1252 };
        var bestText = Encoding.UTF8.GetString(bytes);
        var bestScore = ScoreDecodedXmlText(bestText);

        foreach (var cp in candidates)
        {
            try
            {
                var enc = Encoding.GetEncoding(cp, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
                var decoded = enc.GetString(bytes);
                var score = ScoreDecodedXmlText(decoded);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestText = decoded;
                }
            }
            catch
            {
                // Ignore unavailable codepage
            }
        }

        return bestText;
    }

    private static int ScoreDecodedXmlText(string text)
    {
        var score = 0;
        foreach (var ch in text)
        {
            if (ch == '\uFFFD')
            {
                score -= 500;
            }
            else if (ch is >= '\uAC00' and <= '\uD7A3')
            {
                // Modern Korean Hangul syllables
                score += 5;
            }
            else if (ch is >= '\u3040' and <= '\u30FF')
            {
                // Japanese Hiragana & Katakana
                score += 5;
            }
            else if (ch is >= '\u4E00' and <= '\u9FFF')
            {
                // CJK Unified Ideographs
                score += 2;
            }
            else if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t'))
            {
                score -= 200;
            }
        }

        return score;
    }
}
