using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileDockDemo;

/// <summary>
/// Single source of truth for "this file can be decoded by WIC". SVG and other vector
/// formats look like images to the user but cannot go through the bitmap pipeline, so
/// thumbnails, hover previews and clipboard image copies must all ask this helper.
/// </summary>
internal static class ImageFormats
{
    private static readonly HashSet<string> BitmapExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".ico" };

    internal static bool IsBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string extension;
        try { extension = Path.GetExtension(path); }
        catch (ArgumentException) { return false; }
        return BitmapExtensions.Contains(extension);
    }
}

internal static class ImageLoader
{
    private record Cached(string Key, BitmapSource? Image);
    private static readonly LinkedList<Cached> Cache = new();
    private static readonly Dictionary<string, LinkedListNode<Cached>> CacheIndex = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim Workers = new(2);
    private static int _cacheGeneration;
    internal static void InvalidateThumbnails() { lock (Cache) { Cache.Clear(); CacheIndex.Clear(); ++_cacheGeneration; } }
    internal static int CacheCount { get { lock (Cache) return Cache.Count; } }

    internal static async Task<BitmapSource?> LoadAsync(string path, bool preview, CancellationToken token,
        int previewWidth = 720, int previewHeight = 560, bool originalPixels = false)
    {
        int generation; lock (Cache) generation = _cacheGeneration;
        // 先做一次不占解码槽位的缓存探测：命中时直接返回，避免缩略图排在一次解码之后。
        if (!preview)
        {
            var hit = await Task.Run(() => ProbeCache(path, generation), token).ConfigureAwait(false);
            if (hit != null) return hit;
        }
        await Workers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string? key = KeyFor(path);
                    if (key == null) return null;
                    if (!preview && TryGetCachedByKey(key, generation) is { } secondHit) return secondHit;
                    BitmapSource? result = null;
                    try
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                        if (decoder.Frames.Count == 0) return null;
                        int width = decoder.Frames[0].PixelWidth, height = decoder.Frames[0].PixelHeight;
                        if (width <= 0 || height <= 0) return null;
                        if ((long)width * height > 200_000_000) return null;
                        if (originalPixels && (long)width * height > 32_000_000) return null;
                        // 极端长宽比（如 1×200000）在缩放解码时会分配异常大的中间位图，直接放弃。
                        if (Math.Max(width, height) / (long)Math.Max(1, Math.Min(width, height)) > 512) return null;
                        token.ThrowIfCancellationRequested();
                        stream.Position = 0;
                        int maxWidth = preview ? previewWidth : 96, maxHeight = preview ? previewHeight : 96;
                        var image = new BitmapImage();
                        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
                        if (!originalPixels)
                        {
                            if (width / (double)maxWidth >= height / (double)maxHeight) image.DecodePixelWidth = Math.Min(width, maxWidth);
                            else image.DecodePixelHeight = Math.Min(height, maxHeight);
                        }
                        image.EndInit(); image.Freeze(); result = image;
                    }
                    catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException) { }
                    token.ThrowIfCancellationRequested();
                    // 解码失败（临时占用/损坏）不写入缓存，否则同一路径会一直命中空结果。
                    if (!preview && result != null)
                    {
                        lock (Cache)
                        {
                            if (generation != _cacheGeneration) return result;
                            if (CacheIndex.TryGetValue(key, out var existing))
                            {
                                Cache.Remove(existing);
                                existing.Value = new Cached(key, result);
                                Cache.AddFirst(existing);
                            }
                            else
                            {
                                var node = new LinkedListNode<Cached>(new Cached(key, result));
                                Cache.AddFirst(node);
                                CacheIndex[key] = node;
                                while (Cache.Count > 64 && Cache.Last is { } oldest)
                                {
                                    Cache.RemoveLast();
                                    CacheIndex.Remove(oldest.Value.Key);
                                }
                            }
                        }
                    }
                    return result;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
            }, token).ConfigureAwait(false);
        }
        finally { Workers.Release(); }
    }

    private static string? KeyFor(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 100 * 1024 * 1024) return null;
            return path.ToUpperInvariant() + "|" + info.LastWriteTimeUtc.Ticks + "|" + info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static BitmapSource? ProbeCache(string path, int generation)
    {
        string? key = KeyFor(path);
        return key == null ? null : TryGetCachedByKey(key, generation);
    }

    private static BitmapSource? TryGetCachedByKey(string key, int generation)
    {
        lock (Cache)
        {
            if (generation != _cacheGeneration) return null;
            if (CacheIndex.TryGetValue(key, out var node))
            {
                if (node.Value.Image == null) return null;
                Cache.Remove(node);
                Cache.AddFirst(node);
                return node.Value.Image;
            }
        }
        return null;
    }
}

// Each realized row owns only its small thumbnail. Unloaded/recycled rows cancel
// pending work and release references; large previews live only while hovered.
public sealed class EntryThumbnail : Grid
{
    private readonly TextBlock _glyph = new() { FontFamily = new FontFamily("Segoe UI"), FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly System.Windows.Shapes.Path _folder = new() {
        Data=Geometry.Parse("M 1,5 L 1,3 Q 1,1 3,1 L 8,1 L 11,4 L 21,4 Q 23,4 23,6 L 23,18 Q 23,20 21,20 L 3,20 Q 1,20 1,18 Z M 1,7 L 23,7"),
        StrokeThickness=1.4,Width=23,Height=20,Stretch=Stretch.Uniform,
        HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Visibility=Visibility.Collapsed };
    private CancellationTokenSource? _thumbnailRequest, _previewRequest;
    private ToolTip? _tip;
    private RoutedEventHandler? _tipOpened, _tipClosed;
    private ListBoxItem? _row;

    public EntryThumbnail()
    {
        _folder.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"FolderStroke");
        _folder.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"FolderFill");
        Children.Add(_glyph); Children.Add(_folder); Children.Add(_image);
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => Release();
        DataContextChanged += (_, _) => { if (IsLoaded) Refresh(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) Refresh(); else Release(); };
    }

    private void Release()
    {
        _thumbnailRequest?.Cancel(); _thumbnailRequest?.Dispose(); _thumbnailRequest = null;
        ClosePreview();
        // Detach before dropping the reference: a tooltip opened by a recycled row would
        // otherwise run its handler against a released thumbnail and its stale token.
        var tip = _tip;
        _tip = null;
        if (tip != null)
        {
            if (_tipOpened != null) tip.Opened -= _tipOpened;
            if (_tipClosed != null) tip.Closed -= _tipClosed;
            _tipOpened = _tipClosed = null;
            tip.IsOpen = false;
            tip.Content = null;
        }
        if (_row != null) { _row.ToolTip = null; _row = null; }
        _image.Source = null;
    }
    private void ClosePreview(ToolTip? tip = null)
    {
        _previewRequest?.Cancel(); _previewRequest?.Dispose(); _previewRequest = null;
        if (_tip != null && (tip == null || ReferenceEquals(_tip, tip))) _tip.Content = null;
    }
    private async void Refresh()
    {
        Release();
        if (DataContext is not EntryView entry) return;
        _glyph.Text = entry.IconGlyph; _glyph.SetResourceReference(TextBlock.ForegroundProperty, entry.Kind switch { "文件夹" => "FolderStroke", "图片" => "GpuAccent", "表格" => "MemoryAccent", _ => "Muted" }); _glyph.Visibility = Visibility.Visible;
        _folder.Visibility=entry.Kind=="文件夹" ? Visibility.Visible : Visibility.Collapsed;
        if(entry.Kind=="文件夹")_glyph.Visibility=Visibility.Collapsed;
        if (!IsVisible) return;
        _row = null;
        for (DependencyObject? p = this; p != null; p = VisualTreeHelper.GetParent(p))
            if (p is ListBoxItem row) { _row = row; break; }
        if (_row != null)
        {
            _row.ToolTip = entry.Path;
            if (entry.Kind == "图片" && ImageFormats.IsBitmap(entry.Path))
            {
                var tip = new ToolTip { Padding = new Thickness(10), MaxWidth = 390,
                    PlacementTarget = _row, Placement = Window.GetWindow(this) is MainWindow owner && owner.State.DockSide == "Left" ? PlacementMode.Right : PlacementMode.Left };
                RoutedEventHandler opened = async (_, _) => await ShowHoverPreviewAsync(tip, entry);
                RoutedEventHandler closed = (_, _) => ClosePreview(tip);
                tip.Opened += opened;
                tip.Closed += closed;
                _tip = tip;
                _tipOpened = opened;
                _tipClosed = closed;
                _row.ToolTip = tip;
                ToolTipService.SetInitialShowDelay(_row, 350);
                ToolTipService.SetShowDuration(_row, 60000);
            }
        }
        // 矢量图（如 .svg）无法经 WIC 解码，保持图标即可，不发起缩略图请求。
        if (entry.Kind != "图片" || !ImageFormats.IsBitmap(entry.Path)) return;
        var thumbnail = _thumbnailRequest = new CancellationTokenSource();
        var token = thumbnail.Token;
        try
        {
            var bitmap = await ImageLoader.LoadAsync(entry.Path, false, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_thumbnailRequest, thumbnail) || !IsVisible || !ReferenceEquals(DataContext, entry)) return;
            _image.Source = bitmap;
            _glyph.Visibility = bitmap == null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLog.Error("image-thumbnail-refresh", ex); }
    }

    // Hover preview work is bound to the tooltip instance and token captured when it
    // started; nothing here touches the mutable _tip field after an await.
    private async Task ShowHoverPreviewAsync(ToolTip tip, EntryView entry)
    {
        if (!ReferenceEquals(_tip, tip) || !tip.IsOpen) return;
        ClosePreview();
        var request = new CancellationTokenSource();
        _previewRequest = request;
        var token = request.Token;
        tip.Content = new TextBlock { Text = "正在加载预览…" };
        try
        {
            var bitmap = await ImageLoader.LoadAsync(entry.Path, true, token);
            if (!ReferenceEquals(_tip, tip) || token.IsCancellationRequested || !tip.IsOpen) return;
            var panel = new StackPanel();
            if (bitmap != null) panel.Children.Add(new Image { Source = bitmap, MaxWidth = 360, MaxHeight = 280, Stretch = Stretch.Uniform });
            panel.Children.Add(new TextBlock { Text = bitmap == null ? "无法预览此图片，可单击用默认应用打开" : entry.DisplayName, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), MaxWidth = 360 });
            tip.Content = panel;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLog.Error("image-hover-preview", ex); }
    }
}
