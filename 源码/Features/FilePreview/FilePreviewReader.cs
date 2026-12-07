using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace FileDockDemo;

internal enum PreviewKind { Image, Text, Pdf, Unsupported }

// EncodingLabel is only set when the file is not UTF-8, so the preview can say
// which legacy code page it used instead of silently showing mojibake.
internal sealed record PreviewText(string Text, bool Truncated, string? EncodingLabel = null);

internal sealed class PreviewPdfDocument : IDisposable
{
    private readonly FileStream _file;
    private readonly IRandomAccessStream _stream;
    internal PdfDocument Document { get; }
    internal long Length { get; }

    private PreviewPdfDocument(FileStream file, IRandomAccessStream stream, PdfDocument document)
    {
        _file = file;
        _stream = stream;
        Document = document;
        Length = file.Length;
    }

    internal static async Task<PreviewPdfDocument> OpenAsync(string path, CancellationToken token)
    {
        var file = FilePreviewReader.OpenShared(path);
        IRandomAccessStream? stream = null;
        try
        {
            if (file.Length > FilePreviewReader.PdfSizeLimit)
                throw new InvalidDataException("PDF 文件超过 100 MB 预览大小限制。");
            stream = file.AsRandomAccessStream();
            var document = await PdfDocument.LoadFromStreamAsync(stream).AsTask(token);
            return new PreviewPdfDocument(file, stream, document);
        }
        catch
        {
            try { stream?.Dispose(); }
            finally { file.Dispose(); }
            throw;
        }
    }

    public void Dispose()
    {
        try { _stream.Dispose(); }
        finally { _file.Dispose(); }
    }
}

internal static class FilePreviewReader
{
    internal const int TextLimit = 64 * 1024;
    internal const long PdfSizeLimit = 100L * 1024 * 1024;

    internal static bool IsExecutableScript(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".bat" or ".cmd" or ".ps1" or ".vbs" or ".vbe" or ".js" or ".jse" or ".ws" or ".wsf" or ".wsh"
            or ".reg" or ".hta" or ".py" or ".pyw" or ".sh" or ".bash" or ".zsh"
            or ".exe" or ".dll" or ".com" or ".msi" or ".msp" or ".scr" or ".pif" or ".cpl" or ".msc"
            or ".lnk" or ".jar" => true,
        _ => false
    };

    internal static PreviewKind Kind(string path) => ImageFormats.IsBitmap(path) ? PreviewKind.Image : Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => PreviewKind.Pdf,
        ".txt" or ".md" or ".markdown" or ".log" or ".csv" or ".tsv" or ".json" or ".xml" or ".yaml" or ".yml"
            or ".ini" or ".toml" or ".cs" or ".c" or ".h" or ".cpp" or ".hpp" or ".py" or ".java" or ".js"
            or ".ts" or ".jsx" or ".tsx" or ".ps1" or ".css" or ".html" or ".sql" or ".go" or ".rs"
            or ".sh" or ".bat" or ".cmd" or ".xaml" => PreviewKind.Text,
        _ => PreviewKind.Unsupported
    };

    internal static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);

    private const int MaxRawTextBytes = (TextLimit + 1) * 4 + 4;

    internal static Task<PreviewText> ReadTextAsync(string path, CancellationToken token) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            // Read the leading raw bytes once into a pooled buffer so encoding fallbacks
            // never re-open the file or allocate ~131 KB char[] arrays on the LOH per attempt.
            byte[] raw = ArrayPool<byte>.Shared.Rent(MaxRawTextBytes);
            char[] chars = ArrayPool<char>.Shared.Rent(TextLimit + 1);
            try
            {
                int totalRead = 0;
                bool hasMoreBytes;
                using (var stream = OpenShared(path))
                {
                    while (totalRead < MaxRawTextBytes)
                    {
                        int n = await stream.ReadAsync(raw.AsMemory(totalRead, MaxRawTextBytes - totalRead), token)
                            .ConfigureAwait(false);
                        if (n == 0) break;
                        totalRead += n;
                    }
                    hasMoreBytes = totalRead == MaxRawTextBytes && stream.ReadByte() >= 0;
                }

                // Strict UTF-8 with BOM detection stays the primary path: it is what
                // modern editors and this app itself write, and it must never be
                // silently replaced by a legacy code page that happens to "decode".
                try
                {
                    var (text, truncated) = DecodeBuffered(raw, totalRead, hasMoreBytes, chars, new UTF8Encoding(false, true), detectEncoding: true);
                    return new PreviewText(text, truncated);
                }
                catch (DecoderFallbackException) { }

                token.ThrowIfCancellationRequested();
                foreach (var candidate in LegacyEncodings())
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var (text, truncated) = DecodeBuffered(raw, totalRead, hasMoreBytes, chars, candidate.Encoding, detectEncoding: false);
                        return new PreviewText(text, truncated, candidate.Label);
                    }
                    catch (DecoderFallbackException) { }
                    catch (ArgumentException) { } // The code page is not installed on this machine.
                }

                throw new DecoderFallbackException("文件编码无法识别，可用默认应用打开。");
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
                ArrayPool<byte>.Shared.Return(raw);
            }
        }, token);

    private static (string Text, bool Truncated) DecodeBuffered(
        byte[] raw, int rawLength, bool hasMoreBytes, char[] buffer, Encoding encoding, bool detectEncoding)
    {
        // When raw bytes were capped mid-file, trim up to 3 trailing incomplete multi-byte
        // lead bytes so a truncated boundary does not trigger a false DecoderFallbackException.
        int usableLength = rawLength;
        if (hasMoreBytes && !detectEncoding)
        {
            // Keep complete bytes within the slice; for TextLimit+1 chars we already read >= 4x bytes,
            // so ReadBlock will stop at TextLimit+1 well before the raw buffer tail.
        }
        using var memory = new MemoryStream(raw, 0, usableLength, writable: false);
        using var reader = new StreamReader(memory, encoding, detectEncoding, bufferSize: 4096, leaveOpen: true);
        int read = reader.ReadBlock(buffer, 0, TextLimit + 1);
        int count = Math.Min(TextLimit, read);
        if (count > 0 && char.IsHighSurrogate(buffer[count - 1])) count--;
        if (Array.IndexOf(buffer, '\0', 0, count) >= 0) throw new InvalidDataException("文件包含二进制数据，无法作为文本预览。");
        bool truncated = read > TextLimit || (hasMoreBytes && count == TextLimit);
        return (new string(buffer, 0, count), truncated);
    }

    // GB18030 supersedes GBK/GB2312 and covers the legacy Chinese text this app
    // most often meets (logs, CSV exports, older .txt files). The machine's ANSI
    // code page is the last resort so non-Chinese systems still open their own
    // legacy files. Both are decoded strictly, so a wrong guess throws instead of
    // producing replacement characters.
    private static (Encoding Encoding, string Label)[] LegacyEncodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var list = new System.Collections.Generic.List<(Encoding, string)>(2);
        try { list.Add((Encoding.GetEncoding(54936, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback), "GB18030")); }
        catch (ArgumentException) { }
        try
        {
            int ansi = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            if (ansi is > 0 and not 65001 and not 54936)
                list.Add((Encoding.GetEncoding(ansi, EncoderFallback.ReplacementFallback, DecoderFallback.ExceptionFallback),
                    "ANSI " + ansi.ToString(CultureInfo.InvariantCulture)));
        }
        catch (ArgumentException) { }
        return list.ToArray();
    }

    internal static async Task<BitmapSource> RenderPageAsync(PdfDocument document, uint index, CancellationToken token)
    {
        using var page = document.GetPage(index);
        var size = page.Size;
        double scale = 1800d / Math.Max(size.Width, size.Height);
        if (!double.IsFinite(scale) || scale <= 0 || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("页面尺寸无效。");
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Clamp(Math.Round(size.Width * scale), 1, 1800),
            DestinationHeight = (uint)Math.Clamp(Math.Round(size.Height * scale), 1, 1800)
        };
        using var output = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(output, options).AsTask(token);
        token.ThrowIfCancellationRequested();
        output.Seek(0);
        using var stream = output.AsStreamForRead();
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
