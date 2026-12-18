using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using VersOne.Epub;
using VersOne.Epub.Options;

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
/// Handles legacy CJK (CP949/EUC-KR, Shift_JIS/CP932, GB18030, Big5) OPF XML, NCX, XHTML, and ZIP entry names,
/// plus real-world non-standard EPUB structures (text/html spine items, backslash paths, case mismatches, bare ampersands).
/// </summary>
public static partial class EpubEncodingHelper
{
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly EpubReaderOptions DirectLenientReaderOptions = CreateDirectLenientReaderOptions();
    public static readonly EpubReaderOptions FallbackLenientReaderOptions = CreateFallbackLenientReaderOptions();

    private static readonly HashSet<string> GenericHtmlTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "cover", "표지", "untitled", "document", "index", "toc", "목차", "차례", "contents", "table of contents", "titlepage", "title page", "copyright", "판권", "original title", "navigation"
    };

    static EpubEncodingHelper()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static void EnsureRegistered()
    {
        // Triggers static constructor
    }

    private static EpubReaderOptions CreateDirectLenientReaderOptions()
    {
        var opts = new EpubReaderOptions(EpubReaderOptionsPreset.IGNORE_ALL_ERRORS);
        // Keep structural errors that require sanitized-ZIP fallback throwing so OpenBookSmart can repair them in-memory
        opts.ContainerFileReaderOptions.IgnoreMissingContainerFile = false;
        opts.ContainerFileReaderOptions.IgnoreContainerFileIsNotValidXmlError = false;
        opts.ContainerFileReaderOptions.IgnoreMissingPackageFilePathError = false;
        opts.PackageReaderOptions.IgnoreMissingPackageFile = false;
        opts.PackageReaderOptions.IgnorePackageFileIsNotValidXmlError = false;
        opts.PackageReaderOptions.IgnoreMissingPackageNode = false;
        opts.SpineReaderOptions.IgnoreMissingContentFiles = false;
        return opts;
    }

    private static EpubReaderOptions CreateFallbackLenientReaderOptions()
    {
        var opts = new EpubReaderOptions(EpubReaderOptionsPreset.IGNORE_ALL_ERRORS);
        opts.ContainerFileReaderOptions.IgnoreMissingContainerFile = false;
        opts.ContainerFileReaderOptions.IgnoreContainerFileIsNotValidXmlError = false;
        opts.ContainerFileReaderOptions.IgnoreMissingPackageFilePathError = false;
        opts.PackageReaderOptions.IgnoreMissingPackageFile = false;
        opts.PackageReaderOptions.IgnorePackageFileIsNotValidXmlError = false;
        opts.PackageReaderOptions.IgnoreMissingPackageNode = false;
        opts.SpineReaderOptions.IgnoreMissingContentFiles = true;
        return opts;
    }

    [GeneratedRegex(@"<\?xml[^>]*?encoding\s*=\s*[""'](?<enc>[^""']+)[""'][^>]*?\?>", RegexOptions.IgnoreCase)]
    private static partial Regex XmlEncodingAttrRegex();

    [GeneratedRegex(@"<meta[^>]*?charset\s*=\s*[""']?\s*(?<enc>[A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlMetaCharsetRegex();

    [GeneratedRegex(@"(<\?xml[^>]*?encoding\s*=\s*[""'])([^""']+)([""'][^>]*?\?>)", RegexOptions.IgnoreCase)]
    private static partial Regex XmlEncodingReplaceRegex();

    [GeneratedRegex(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F]")]
    private static partial Regex IllegalXmlControlCharsRegex();

    [GeneratedRegex(@"&(?!#(?:\d+|x[0-9a-fA-F]+);|[a-zA-Z][a-zA-Z0-9]*;)")]
    private static partial Regex BareAmpersandRegex();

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

    /// <summary>
    /// Opens a ZipArchive while automatically recovering legacy CP949 / Shift_JIS / GB18030 / Big5 entry filenames
    /// when a Windows-created archive omitted the UTF-8 filename flag (Bit 11).
    /// </summary>
    public static ZipArchive OpenZipArchiveSmart(Stream stream, bool leaveOpen = false)
    {
        if (!stream.CanSeek)
        {
            return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen);
        }

        var startPos = stream.Position;
        bool hasGarbledEntryNames;
        using (var probeZip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            hasGarbledEntryNames = probeZip.Entries.Any(e => ContainsReplacementChar(e.FullName));
        }

        stream.Position = startPos;
        if (!hasGarbledEntryNames)
        {
            return new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen);
        }

        Encoding? bestEncoding = null;
        var bestScore = int.MinValue;
        foreach (var cp in new[] { 949, 932, 54936, 950 })
        {
            try
            {
                var enc = Encoding.GetEncoding(cp, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
                stream.Position = startPos;
                using var candidateZip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: enc);
                var joinedNames = string.Join('\n', candidateZip.Entries.Select(e => e.FullName));
                var score = ScoreDecodedXmlText(joinedNames);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestEncoding = enc;
                }
            }
            catch
            {
                // Ignore unsupported codepage
            }
        }

        stream.Position = startPos;
        return bestEncoding != null
            ? new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen, bestEncoding)
            : new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen);
    }

    /// <summary>
    /// Opens an EPUB book synchronously with full tolerance for legacy CJK OPF/NCX/ZIP encodings,
    /// backslash paths, case-mismatched manifest hrefs, and text/html spine items.
    /// </summary>
    public static EpubBookRef OpenBookSmart(string epubFilePath)
    {
        EpubBookRef? directBook = null;
        try
        {
            directBook = EpubReader.OpenBook(epubFilePath, DirectLenientReaderOptions);
            if (directBook != null && directBook.GetReadingOrder().Count > 0)
            {
                return directBook;
            }
        }
        catch
        {
            // Fall through to sanitized in-memory EPUB stream
        }

        directBook?.Dispose();
        var sanitizedStream = BuildSanitizedEpubStream(epubFilePath);
        try
        {
            return EpubReader.OpenBook(sanitizedStream, FallbackLenientReaderOptions);
        }
        catch
        {
            sanitizedStream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens an EPUB book asynchronously with full tolerance for legacy CJK OPF/NCX/ZIP encodings,
    /// backslash paths, case-mismatched manifest hrefs, and text/html spine items.
    /// </summary>
    public static async Task<EpubBookRef> OpenBookSmartAsync(string epubFilePath)
    {
        EpubBookRef? directBook = null;
        try
        {
            directBook = await EpubReader.OpenBookAsync(epubFilePath, DirectLenientReaderOptions).ConfigureAwait(false);
            if (directBook != null && (await directBook.GetReadingOrderAsync().ConfigureAwait(false)).Count > 0)
            {
                return directBook;
            }
        }
        catch
        {
            // Fall through to sanitized in-memory EPUB stream
        }

        directBook?.Dispose();
        var sanitizedStream = BuildSanitizedEpubStream(epubFilePath);
        try
        {
            return await EpubReader.OpenBookAsync(sanitizedStream, FallbackLenientReaderOptions).ConfigureAwait(false);
        }
        catch
        {
            await sanitizedStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Rebuilds an in-memory normalized UTF-8 EPUB ZIP stream when VersOne.Epub cannot read the raw archive directly.
    /// Does not modify the original file on disk.
    /// </summary>
    public static MemoryStream BuildSanitizedEpubStream(string epubFilePath)
    {
        using var fs = new FileStream(epubFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sourceZip = OpenZipArchiveSmart(fs, leaveOpen: false);

        var entriesByNormPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var ciPathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unescapedCiPathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in sourceZip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/')) continue;
            var norm = NormalizeZipPath(entry.FullName);
            if (string.IsNullOrEmpty(norm)) continue;

            if (entriesByNormPath.TryAdd(norm, entry))
            {
                ciPathMap.TryAdd(norm, norm);
                unescapedCiPathMap.TryAdd(SafeUnescape(norm), norm);
            }
        }

        // 1. Resolve OPF entry path (from META-INF/container.xml or first *.opf in archive)
        string? opfNormPath = null;
        if (ciPathMap.TryGetValue("META-INF/container.xml", out var actualContainerPath)
            && entriesByNormPath.TryGetValue(actualContainerPath, out var containerEntry))
        {
            try
            {
                using var cs = containerEntry.Open();
                var containerDoc = LoadOpfDocumentSmart(cs, out _);
                var declaredOpf = (string?)containerDoc.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "rootfile")
                    ?.Attribute("full-path");
                if (!string.IsNullOrWhiteSpace(declaredOpf))
                {
                    opfNormPath = ResolveExistingEntryPath(NormalizeZipPath(declaredOpf), entriesByNormPath, ciPathMap, unescapedCiPathMap);
                }
            }
            catch
            {
                // Will fall back to scanning for *.opf below
            }
        }

        opfNormPath ??= entriesByNormPath.Keys.FirstOrDefault(p => p.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException($"No OPF package file found in '{epubFilePath}'.");

        var opfEntry = entriesByNormPath[opfNormPath];
        XDocument opfDoc;
        using (var os = opfEntry.Open())
        {
            opfDoc = LoadOpfDocumentSmart(os, out _);
        }

        var package = opfDoc.Root ?? throw new InvalidDataException($"Empty OPF document in '{epubFilePath}'.");
        var pkgNs = package.Name.Namespace;
        var opfDir = GetZipDirectoryPrefix(opfNormPath);

        // Ensure package version attribute exists
        var versionAttr = ((string?)package.Attribute("version"))?.Trim();
        if (string.IsNullOrEmpty(versionAttr))
        {
            package.SetAttributeValue("version", "2.0");
        }

        // 2. Reconcile manifest item hrefs & media-types (e.g. text/html -> application/xhtml+xml, backslash/case mismatches)
        var manifest = package.Elements().FirstOrDefault(e => e.Name.LocalName == "manifest");
        if (manifest == null)
        {
            manifest = new XElement(pkgNs + "manifest");
            package.Add(manifest);
        }

        var spine = package.Elements().FirstOrDefault(e => e.Name.LocalName == "spine");
        if (spine == null)
        {
            spine = new XElement(pkgNs + "spine");
            package.Add(spine);
        }

        var spineIdRefs = spine.Elements()
            .Where(e => e.Name.LocalName == "itemref")
            .Select(e => (string?)e.Attribute("idref"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal)!;

        var validManifestHtmlIds = new List<string>();
        foreach (var item in manifest.Elements().Where(e => e.Name.LocalName == "item"))
        {
            var id = ((string?)item.Attribute("id"))?.Trim();
            var rawHref = ((string?)item.Attribute("href"))?.Trim();
            if (string.IsNullOrEmpty(rawHref)) continue;

            var anchorIdx = rawHref.IndexOf('#');
            var fragment = anchorIdx >= 0 ? rawHref[anchorIdx..] : string.Empty;
            var pathPart = anchorIdx >= 0 ? rawHref[..anchorIdx] : rawHref;

            var combinedCandidate = NormalizeZipPath(opfDir + pathPart);
            var resolvedNormPath = ResolveExistingEntryPath(combinedCandidate, entriesByNormPath, ciPathMap, unescapedCiPathMap);
            if (resolvedNormPath != null)
            {
                var relPath = MakeRelativeZipPath(opfDir, resolvedNormPath);
                item.SetAttributeValue("href", EscapeZipHref(relPath) + fragment);
            }

            var mediaType = ((string?)item.Attribute("media-type"))?.Trim() ?? string.Empty;
            var checkExt = Path.GetExtension(SafeUnescape(pathPart)).ToLowerInvariant();
            var isReferencedInSpine = !string.IsNullOrEmpty(id) && spineIdRefs.Contains(id);
            if (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                || (isReferencedInSpine && checkExt is ".xhtml" or ".html" or ".htm" && !mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
                || (string.IsNullOrEmpty(mediaType) && checkExt is ".xhtml" or ".html" or ".htm"))
            {
                item.SetAttributeValue("media-type", "application/xhtml+xml");
                mediaType = "application/xhtml+xml";
            }

            var props = ((string?)item.Attribute("properties")) ?? string.Empty;
            var isNav = props.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("nav", StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(id)
                && mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
                && !isNav
                && (resolvedNormPath == null || entriesByNormPath.ContainsKey(resolvedNormPath)))
            {
                validManifestHtmlIds.Add(id);
            }
        }

        // If spine has zero valid reading-order items, populate from manifest XHTML items (or archive HTML files)
        var validManifestIdSet = manifest.Elements()
            .Where(e => e.Name.LocalName == "item")
            .Select(e => (string?)e.Attribute("id"))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal)!;

        var hasAnyValidSpineItem = spine.Elements()
            .Where(e => e.Name.LocalName == "itemref")
            .Any(e =>
            {
                var idRef = (string?)e.Attribute("idref");
                return !string.IsNullOrWhiteSpace(idRef) && validManifestIdSet.Contains(idRef);
            });

        if (!hasAnyValidSpineItem)
        {
            if (validManifestHtmlIds.Count == 0)
            {
                var autoIdx = 1;
                foreach (var htmlPath in entriesByNormPath.Keys
                             .Where(p => p.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase)
                                         || p.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                                         || p.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    var autoId = $"kavita-auto-page-{autoIdx++}";
                    manifest.Add(new XElement(pkgNs + "item",
                        new XAttribute("id", autoId),
                        new XAttribute("href", EscapeZipHref(MakeRelativeZipPath(opfDir, htmlPath))),
                        new XAttribute("media-type", "application/xhtml+xml")));
                    validManifestHtmlIds.Add(autoId);
                }
            }

            foreach (var htmlId in validManifestHtmlIds)
            {
                spine.Add(new XElement(pkgNs + "itemref", new XAttribute("idref", htmlId)));
            }
        }

        // 3. Build clean UTF-8 container.xml pointing to exact opfNormPath
        var cleanContainerDoc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement(XNamespace.Get("urn:oasis:names:tc:opendocument:xmlns:container") + "container",
                new XAttribute("version", "1.0"),
                new XElement(XNamespace.Get("urn:oasis:names:tc:opendocument:xmlns:container") + "rootfiles",
                    new XElement(XNamespace.Get("urn:oasis:names:tc:opendocument:xmlns:container") + "rootfile",
                        new XAttribute("full-path", opfNormPath),
                        new XAttribute("media-type", "application/oebps-package+xml")))));

        // 4. Write normalized in-memory ZIP (NoCompression in RAM for near-zero CPU latency)
        var outStream = new MemoryStream(capacity: (int)Math.Min(fs.Length + 16384, 128 * 1024 * 1024));
        using (var outZip = new ZipArchive(outStream, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Utf8NoBom))
        {
            var mimeEntry = outZip.CreateEntry("mimetype", CompressionLevel.NoCompression);
            using (var ms = mimeEntry.Open())
            {
                ms.Write(Encoding.ASCII.GetBytes("application/epub+zip"));
            }

            WriteXmlToZipEntry(outZip, "META-INF/container.xml", cleanContainerDoc);
            WriteXmlToZipEntry(outZip, opfNormPath, opfDoc);

            foreach (var (normPath, srcEntry) in entriesByNormPath)
            {
                if (normPath.Equals("mimetype", StringComparison.OrdinalIgnoreCase)
                    || normPath.Equals("META-INF/container.xml", StringComparison.OrdinalIgnoreCase)
                    || normPath.Equals(opfNormPath, StringComparison.Ordinal))
                {
                    continue;
                }

                if (normPath.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var ncxIn = srcEntry.Open();
                        var ncxDoc = LoadOpfDocumentSmart(ncxIn, out _);
                        WriteXmlToZipEntry(outZip, normPath, ncxDoc);
                        continue;
                    }
                    catch
                    {
                        // Copy raw bytes if NCX cannot be parsed as XML
                    }
                }

                var destEntry = outZip.CreateEntry(normPath, CompressionLevel.NoCompression);
                using var srcStream = srcEntry.Open();
                using var destStream = destEntry.Open();
                srcStream.CopyTo(destStream);
            }
        }

        outStream.Position = 0;
        return outStream;
    }

    private static void WriteXmlToZipEntry(ZipArchive zip, string entryPath, XDocument doc)
    {
        var entry = zip.CreateEntry(entryPath, CompressionLevel.NoCompression);
        using var entryStream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = Utf8NoBom,
            Indent = false,
            OmitXmlDeclaration = false
        };
        using var writer = XmlWriter.Create(entryStream, settings);
        doc.Save(writer);
    }

    private static string? ResolveExistingEntryPath(
        string candidateNormPath,
        IReadOnlyDictionary<string, ZipArchiveEntry> exactEntries,
        IReadOnlyDictionary<string, string> ciPathMap,
        IReadOnlyDictionary<string, string> unescapedCiPathMap)
    {
        if (exactEntries.ContainsKey(candidateNormPath)) return candidateNormPath;
        if (ciPathMap.TryGetValue(candidateNormPath, out var ciMatch)) return ciMatch;

        var unescaped = NormalizeZipPath(SafeUnescape(candidateNormPath));
        if (exactEntries.ContainsKey(unescaped)) return unescaped;
        if (ciPathMap.TryGetValue(unescaped, out ciMatch)) return ciMatch;
        if (unescapedCiPathMap.TryGetValue(unescaped, out var unescapedMatch)) return unescapedMatch;

        return null;
    }

    private static string NormalizeZipPath(string rawPath)
    {
        var replaced = rawPath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(replaced)) return string.Empty;

        var parts = replaced.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(part);
        }

        return string.Join('/', stack);
    }

    private static string GetZipDirectoryPrefix(string normEntryPath)
    {
        var idx = normEntryPath.LastIndexOf('/');
        return idx >= 0 ? normEntryPath[..(idx + 1)] : string.Empty;
    }

    private static string MakeRelativeZipPath(string baseDirPrefix, string targetNormPath)
    {
        if (string.IsNullOrEmpty(baseDirPrefix)) return targetNormPath;
        if (targetNormPath.StartsWith(baseDirPrefix, StringComparison.Ordinal))
        {
            return targetNormPath[baseDirPrefix.Length..];
        }

        var baseParts = baseDirPrefix.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var targetParts = targetNormPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < baseParts.Length && common < targetParts.Length
               && string.Equals(baseParts[common], targetParts[common], StringComparison.Ordinal))
        {
            common++;
        }

        var relParts = new List<string>();
        for (var i = common; i < baseParts.Length; i++) relParts.Add("..");
        for (var i = common; i < targetParts.Length; i++) relParts.Add(targetParts[i]);
        return string.Join('/', relParts);
    }

    private static string EscapeZipHref(string relativeZipPath)
    {
        return string.Join('/', relativeZipPath.Split('/').Select(Uri.EscapeDataString));
    }

    private static string SafeUnescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch
        {
            return value;
        }
    }

    public static async Task<string> ReadTextContentSmartAsync(EpubLocalTextContentFileRef fileRef)
    {
        var rawBytes = await fileRef.ReadContentAsBytesAsync().ConfigureAwait(false);
        return DecodeTextBytesSmart(rawBytes, out _);
    }

    public static string DecodeTextBytesSmart(byte[] rawBytes, out bool wasRecoveredFromLegacyEncoding)
    {
        wasRecoveredFromLegacyEncoding = false;
        if (rawBytes.Length == 0) return string.Empty;

        var span = rawBytes.AsSpan();
        var hasUtf8Bom = span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF;
        if (hasUtf8Bom)
        {
            span = span[3..];
        }

        if (span.Length >= 2 && ((span[0] == 0xFF && span[1] == 0xFE) || (span[0] == 0xFE && span[1] == 0xFF)))
        {
            var utf16 = span[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
            return utf16.GetString(span[2..]);
        }

        var headerPreview = Encoding.ASCII.GetString(span[..Math.Min(span.Length, 1024)]);
        var declaredEncodingName = ExtractDeclaredEncoding(headerPreview);

        if (!string.IsNullOrEmpty(declaredEncodingName) && !IsUtfEncodingName(declaredEncodingName))
        {
            var declaredEnc = ResolveLegacyEncoding(declaredEncodingName);
            if (declaredEnc != null)
            {
                try
                {
                    var utf8Candidate = StrictUtf8.GetString(span);
                    var legacyCandidate = declaredEnc.GetString(span);
                    if (ScoreDecodedXmlText(legacyCandidate) > ScoreDecodedXmlText(utf8Candidate))
                    {
                        wasRecoveredFromLegacyEncoding = true;
                        return legacyCandidate;
                    }

                    return utf8Candidate;
                }
                catch (DecoderFallbackException)
                {
                    wasRecoveredFromLegacyEncoding = true;
                    return declaredEnc.GetString(span);
                }
            }
        }

        try
        {
            return StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            wasRecoveredFromLegacyEncoding = true;
            return DecodeBestLegacyCjk(span);
        }
    }

    public static XDocument LoadOpfDocumentSmart(Stream opfStream, out bool wasRecoveredFromLegacyEncoding)
    {
        using var ms = new MemoryStream();
        opfStream.CopyTo(ms);
        return LoadOpfDocumentFromBytes(ms.ToArray(), out wasRecoveredFromLegacyEncoding);
    }

    public static XDocument LoadOpfDocumentFromBytes(byte[] rawBytes, out bool wasRecoveredFromLegacyEncoding)
    {
        if (rawBytes.Length == 0)
        {
            throw new InvalidDataException("Empty OPF stream.");
        }

        var xmlText = DecodeTextBytesSmart(rawBytes, out wasRecoveredFromLegacyEncoding);
        var sanitized = IllegalXmlControlCharsRegex().Replace(xmlText, string.Empty);
        if (sanitized.Length > 0 && sanitized[0] == '\uFEFF')
        {
            sanitized = sanitized[1..];
        }

        sanitized = XmlEncodingReplaceRegex().Replace(sanitized, "${1}UTF-8${3}", 1);
        sanitized = Regex.Replace(sanitized, @"(<\?xml[^>]*?version\s*=\s*[""'])1\.1([""'])", "${1}1.0${2}", RegexOptions.IgnoreCase);

        try
        {
            return XDocument.Parse(sanitized, LoadOptions.None);
        }
        catch (XmlException)
        {
            var ampFixed = BareAmpersandRegex().Replace(sanitized, "&amp;");
            return XDocument.Parse(ampFixed, LoadOptions.None);
        }
    }

    public static FallbackOpfMetadata? TryExtractCleanOpfMetadata(string epubFilePath)
    {
        try
        {
            using var fs = new FileStream(epubFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = OpenZipArchiveSmart(fs, leaveOpen: false);

            var containerEntry = zip.GetEntry("META-INF/container.xml")
                                 ?? zip.Entries.FirstOrDefault(e => string.Equals(NormalizeZipPath(e.FullName), "META-INF/container.xml", StringComparison.OrdinalIgnoreCase));

            string? opfPath = null;
            if (containerEntry != null)
            {
                using var cs = containerEntry.Open();
                var containerDoc = LoadOpfDocumentSmart(cs, out _);
                opfPath = (string?)containerDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path");
            }

            ZipArchiveEntry? opfEntry = null;
            if (!string.IsNullOrWhiteSpace(opfPath))
            {
                var normOpf = NormalizeZipPath(opfPath);
                var unescapedOpf = NormalizeZipPath(SafeUnescape(normOpf));
                opfEntry = zip.GetEntry(normOpf)
                           ?? zip.Entries.FirstOrDefault(e =>
                               string.Equals(NormalizeZipPath(e.FullName), normOpf, StringComparison.OrdinalIgnoreCase)
                               || string.Equals(NormalizeZipPath(SafeUnescape(e.FullName)), unescapedOpf, StringComparison.OrdinalIgnoreCase));
            }

            opfEntry ??= zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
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

            if (string.IsNullOrWhiteSpace(title) || IsGarbledWithReplacementChars(title) || creators.Count == 0)
            {
                TrySupplementFromNcx(zip, ref title, creators);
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

    public static Dictionary<string, string> TryRecoverCleanNcxTitles(string epubFilePath)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var fs = new FileStream(epubFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = OpenZipArchiveSmart(fs, leaveOpen: false);
            var ncxEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase));
            if (ncxEntry == null) return result;

            using var ns = ncxEntry.Open();
            var ncxDoc = LoadOpfDocumentSmart(ns, out _);
            var ncxDir = Path.GetDirectoryName(NormalizeZipPath(ncxEntry.FullName))?.Replace('\\', '/') ?? string.Empty;

            foreach (var navPoint in ncxDoc.Descendants().Where(e => e.Name.LocalName == "navPoint"))
            {
                var labelText = navPoint.Elements().FirstOrDefault(e => e.Name.LocalName == "navLabel")
                    ?.Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value.Trim();
                var contentSrc = (string?)navPoint.Elements().FirstOrDefault(e => e.Name.LocalName == "content")?.Attribute("src");
                if (string.IsNullOrWhiteSpace(labelText) || IsGarbledWithReplacementChars(labelText) || string.IsNullOrWhiteSpace(contentSrc))
                {
                    continue;
                }

                var rawSrc = SafeUnescape(contentSrc.Trim());
                result.TryAdd(rawSrc, labelText);
                var baseSrc = rawSrc.Split('#')[0];
                result.TryAdd(baseSrc, labelText);
                if (!string.IsNullOrEmpty(ncxDir))
                {
                    var combined = $"{ncxDir.TrimEnd('/')}/{rawSrc}";
                    result.TryAdd(combined, labelText);
                    result.TryAdd(combined.Split('#')[0], labelText);
                }
            }
        }
        catch
        {
            // Ignore malformed NCX
        }

        return result;
    }

    private static void TrySupplementFromNcx(ZipArchive zip, ref string title, List<string> creators)
    {
        var ncxEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase));
        if (ncxEntry == null) return;

        try
        {
            using var ns = ncxEntry.Open();
            var ncxDoc = LoadOpfDocumentSmart(ns, out _);

            if (string.IsNullOrWhiteSpace(title) || IsGarbledWithReplacementChars(title))
            {
                var ncxTitle = ncxDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "docTitle")
                    ?.Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value.Trim();
                if (!string.IsNullOrWhiteSpace(ncxTitle)
                    && !IsGarbledWithReplacementChars(ncxTitle)
                    && !GenericHtmlTitles.Contains(ncxTitle))
                {
                    title = ncxTitle;
                }
            }

            if (creators.Count == 0)
            {
                foreach (var docAuthor in ncxDoc.Descendants().Where(e => e.Name.LocalName == "docAuthor"))
                {
                    var authorText = docAuthor.Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value.Trim();
                    if (!string.IsNullOrWhiteSpace(authorText) && !IsGarbledWithReplacementChars(authorText))
                    {
                        creators.Add(authorText);
                    }
                }
            }
        }
        catch
        {
            // Best effort NCX parse
        }
    }

    public static string? TryDeriveCleanTitleFromFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var fileStem = Path.GetFileNameWithoutExtension(filePath).Trim();
        var parentName = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty).Trim();

        if (!string.IsNullOrEmpty(fileStem) && !IsGarbledWithReplacementChars(fileStem))
        {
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

    private static string? ExtractDeclaredEncoding(string headerPreview)
    {
        var xmlMatch = XmlEncodingAttrRegex().Match(headerPreview);
        if (xmlMatch.Success)
        {
            return xmlMatch.Groups["enc"].Value.Trim();
        }

        var htmlMatch = HtmlMetaCharsetRegex().Match(headerPreview);
        if (htmlMatch.Success)
        {
            return htmlMatch.Groups["enc"].Value.Trim();
        }

        return null;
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
                score += 5;
            }
            else if (ch is >= '\u3040' and <= '\u30FF')
            {
                score += 5;
            }
            else if (ch is >= '\u4E00' and <= '\u9FFF')
            {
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
