using System;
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
        ".bat" or ".cmd" or ".ps1" or ".vbs" or ".vbe" or ".js" or ".jse" or ".wsf" or ".wsh" or ".reg" or ".hta" => true,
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

    internal static Task<PreviewText> ReadTextAsync(string path, CancellationToken token) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            // Strict UTF-8 with BOM detection stays the primary path: it is what
            // modern editors and this app itself write, and it must never be
            // silently replaced by a legacy code page that happens to "decode".
            try
            {
                var (text, truncated) = await ReadAsync(path, new UTF8Encoding(false, true), detectEncoding: true, token)
                    .ConfigureAwait(false);
                return new PreviewText(text, truncated);
            }
            catch (DecoderFallbackException) { }

            token.ThrowIfCancellationRequested();
            foreach (var candidate in LegacyEncodings())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var (text, truncated) = await ReadAsync(path, candidate.Encoding, detectEncoding: false, token)
                        .ConfigureAwait(false);
                    return new PreviewText(text, truncated, candidate.Label);
                }
                catch (DecoderFallbackException) { }
                catch (ArgumentException) { } // The code page is not installed on this machine.
            }

            throw new DecoderFallbackException("文件编码无法识别，可用默认应用打开。");
        }, token);

    private static async Task<(string Text, bool Truncated)> ReadAsync(
        string path, Encoding encoding, bool detectEncoding, CancellationToken token)
    {
        using var stream = OpenShared(path);
        using var reader = new StreamReader(stream, encoding, detectEncoding);
        var buffer = new char[TextLimit + 1];
        int read = await reader.ReadBlockAsync(buffer.AsMemory(), token).ConfigureAwait(false);
        int count = Math.Min(TextLimit, read);
        if (count > 0 && char.IsHighSurrogate(buffer[count - 1])) count--;
        if (Array.IndexOf(buffer, '\0', 0, count) >= 0) throw new InvalidDataException("文件包含二进制数据，无法作为文本预览。");
        return (new string(buffer, 0, count), read > TextLimit);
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
