using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileDockDemo;

internal enum AppTier { Primary, Secondary, Excluded }

internal sealed record PartitionedApps(IReadOnlyList<DiscoveredApp> Primary, IReadOnlyList<DiscoveredApp> Secondary);

internal static class ApplicationCatalog
{
    private static readonly ConcurrentDictionary<string, string?> ShortcutTargets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string WindowsDirectory = NormalizeDirPrefix(Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    private static readonly HashSet<string> AlwaysPrimaryIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.VisualStudioCode",
        "MSEdge"
    };

    private static readonly string[] ExcludedFileNames =
    [
        "hh.exe", "msiexec.exe", "setup.exe", "launch.exe", "oradimsnapin.exe",
        "dmuw64.exe", "guiderlauncher.exe"
    ];

    private static readonly string[] ExcludedExtensions =
    [
        ".bat", ".cmd", ".vbs", ".ps1", ".chm", ".txt", ".rtf", ".pdf", ".htm", ".html", ".url", ".msi"
    ];

    private static readonly string[] SecondaryFileNames =
    [
        "python.exe", "node.exe", "sqlplus.exe", "ksomisc.exe", "vmnetcfg.exe",
        "linguist.exe", "wstranslator.exe", "wmplayer.exe", "git-cmd.exe", "git-gui.exe"
    ];

    private static readonly string[] SystemAndVendorIdPrefixes =
    [
        "Microsoft.", "MicrosoftWindows.", "MicrosoftCorporationII.", "windows.",
        "Clipchamp.", "MSTeams_",
        "{1AC14E77-", "{D65231B0-", "{F38BF404-",
        "AdvancedMicroDevicesInc", "NVIDIACorp.", "com.nvidia.nvapp",
        "DolbyLaboratories.", "A-Volute.Nahimic", "TobiiAB.",
        "Lenovo.", "E0469640.LenovoUtility", "RealtekSemiconductorCorp.",
        "AppUp.IntelGraphics"
    ];

    private static string NormalizeDirPrefix(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    internal static bool IsNoiseEntry(DiscoveredApp app) => Classify(app) == AppTier.Excluded;

    internal static AppTier Classify(DiscoveredApp app)
    {
        if (string.IsNullOrWhiteSpace(app.Name) || string.IsNullOrWhiteSpace(app.Id)) return AppTier.Excluded;
        string name = app.Name.Trim();
        string id = app.Id.Trim();
        string? rawTarget = !string.IsNullOrWhiteSpace(app.TargetPath) ? app.TargetPath : app.Path;
        string targetFile = "";
        string targetExt = "";
        if (!string.IsNullOrWhiteSpace(rawTarget) && !rawTarget.StartsWith("::{", StringComparison.Ordinal))
        {
            try
            {
                targetFile = Path.GetFileName(rawTarget);
                targetExt = Path.GetExtension(rawTarget).ToLowerInvariant();
            }
            catch (ArgumentException) { }
        }

        // 1. Excluded: uninstallers, docs/help/readmes, scripts, wizards, installers
        if (name.Contains("卸载", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("自述", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("帮助", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("手册", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("使用问题反馈", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("参考文档", StringComparison.OrdinalIgnoreCase) ||
            (name.Contains("更新", StringComparison.OrdinalIgnoreCase) && name.Contains("口令", StringComparison.OrdinalIgnoreCase)) ||
            ContainsWord(name, "uninstall") || ContainsWord(name, "uninst") ||
            ContainsWord(name, "readme") || ContainsWord(name, "manual") || ContainsWord(name, "manuals") ||
            ContainsWord(name, "documentation") || ContainsWord(name, "faq") || ContainsWord(name, "faqs") ||
            ContainsWord(name, "help") || ContainsWord(name, "troubleshooter") ||
            name.Contains("Release Notes", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Module Docs", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Install Additional Tools", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Universal Installer", StringComparison.OrdinalIgnoreCase))
            return AppTier.Excluded;

        if (targetFile.Length > 0)
        {
            string stem = Path.GetFileNameWithoutExtension(targetFile);
            if (stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                stem.Contains("uninstall", StringComparison.OrdinalIgnoreCase))
                return AppTier.Excluded;
            if (ExcludedExtensions.Contains(targetExt)) return AppTier.Excluded;
            if (ExcludedFileNames.Any(f => string.Equals(f, targetFile, StringComparison.OrdinalIgnoreCase)))
                return AppTier.Excluded;
            if (string.Equals(targetFile, "explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(id, "Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase))
                return AppTier.Excluded;
        }

        // Explicitly keep flagship developer/browser tools in Primary.
        if (AlwaysPrimaryIds.Contains(id)) return AppTier.Primary;

        // 2. Secondary: all Windows built-in tools, preinstalled Microsoft UWP, hardware/OEM utilities, dev sub-tools/CLIs
        if (rawTarget != null && rawTarget.StartsWith("::{", StringComparison.Ordinal))
            return AppTier.Secondary;

        if (!string.IsNullOrEmpty(WindowsDirectory) && !string.IsNullOrWhiteSpace(rawTarget) &&
            rawTarget.StartsWith(WindowsDirectory, StringComparison.OrdinalIgnoreCase))
            return AppTier.Secondary;

        if (id.Contains("_8wekyb3d8bbwe!", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("_cw5n1h2txyewy!", StringComparison.OrdinalIgnoreCase) ||
            SystemAndVendorIdPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return AppTier.Secondary;

        if (targetFile.Length > 0 && SecondaryFileNames.Any(f => string.Equals(f, targetFile, StringComparison.OrdinalIgnoreCase)))
            return AppTier.Secondary;

        if (ContainsWord(name, "prompt") || ContainsWord(name, "powershell") || ContainsWord(name, "ise") ||
            ContainsWord(name, "legacy") || ContainsWord(name, "companion") || ContainsWord(name, "hotkeys") ||
            ContainsWord(name, "odbc") || ContainsWord(name, "linguist") ||
            name.StartsWith("IDLE (", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Git CMD", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Git GUI", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Nsight ", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Control Panel", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Translator Helper", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Virtual Network Editor", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("配置工具", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("(x86)", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("(32 位)", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("(64 位)", StringComparison.OrdinalIgnoreCase))
            return AppTier.Secondary;

        return AppTier.Primary;
    }

    private static bool ContainsWord(string text, string word)
    {
        int index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = index == 0 || !char.IsLetter(text[index - 1]);
            int end = index + word.Length;
            bool endOk = end >= text.Length || !char.IsLetter(text[end]);
            if (startOk && endOk) return true;
            index = end;
        }
        return false;
    }

    internal static IReadOnlyList<DiscoveredApp> FilterDiscovered(
        IReadOnlyList<DiscoveredApp> discovered,
        IReadOnlyList<ApplicationEntry> pinned,
        IReadOnlyList<string> hiddenIds,
        string? query = null,
        Func<string, string?>? resolveShortcut = null)
    {
        var split = PartitionDiscovered(discovered, pinned, hiddenIds, [], [], query, resolveShortcut);
        var combined = new List<DiscoveredApp>(split.Primary.Count + split.Secondary.Count);
        combined.AddRange(split.Primary);
        combined.AddRange(split.Secondary);
        return combined;
    }

    internal static PartitionedApps PartitionDiscovered(
        IReadOnlyList<DiscoveredApp> discovered,
        IReadOnlyList<ApplicationEntry> pinned,
        IReadOnlyList<string> hiddenIds,
        IReadOnlyList<string> promotedIds,
        IReadOnlyList<string> demotedIds,
        string? query = null,
        Func<string, string?>? resolveShortcut = null)
    {
        var pinnedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pinnedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolver = resolveShortcut ?? ResolveShortcutTargetCached;
        foreach (var entry in pinned)
        {
            if (!string.IsNullOrWhiteSpace(entry.AppId)) pinnedIds.Add(entry.AppId);
            if (!string.IsNullOrWhiteSpace(entry.Path))
            {
                try
                {
                    pinnedPaths.Add(FileService.NormalizeKey(entry.Path));
                    if (Path.GetExtension(entry.Path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        var target = resolver(entry.Path);
                        if (!string.IsNullOrWhiteSpace(target))
                            pinnedPaths.Add(FileService.NormalizeKey(target));
                    }
                }
                catch (Exception) { }
            }
        }

        var hidden = new HashSet<string>(hiddenIds, StringComparer.OrdinalIgnoreCase);
        var promoted = new HashSet<string>(promotedIds, StringComparer.OrdinalIgnoreCase);
        var demoted = new HashSet<string>(demotedIds, StringComparer.OrdinalIgnoreCase);
        string trimmed = (query ?? "").Trim();
        var primary = new List<DiscoveredApp>();
        var secondary = new List<DiscoveredApp>();

        foreach (var app in discovered)
        {
            if (hidden.Contains(app.Id)) continue;
            if (pinnedIds.Contains(app.Id)) continue;
            if (app.Path != null)
            {
                try { if (pinnedPaths.Contains(FileService.NormalizeKey(app.Path))) continue; }
                catch (Exception) { }
            }

            AppTier tier;
            if (promoted.Contains(app.Id)) tier = AppTier.Primary;
            else if (demoted.Contains(app.Id)) tier = AppTier.Secondary;
            else tier = Classify(app);

            if (tier == AppTier.Excluded) continue;
            if (trimmed.Length > 0 && !MatchesQuery(app.Name, app.Path ?? app.Id, trimmed)) continue;

            if (tier == AppTier.Primary) primary.Add(app);
            else secondary.Add(app);
        }
        return new PartitionedApps(primary, secondary);
    }

    internal static string EntryOrderKey(ApplicationEntry entry) => "entry:" + entry.Id;
    internal static string AppOrderKey(DiscoveredApp app) => "app:" + app.Id;
    internal static string EntryOrderKey(string id) => "entry:" + id;
    internal static string AppOrderKey(string id) => "app:" + id;

    /// <summary>移除指定排序键，避免删除/隐藏条目后 <c>CommonApplicationOrder</c> 残留孤立键。</summary>
    internal static void DropOrderKeys(List<string> savedOrder, params string?[] keys)
    {
        foreach (string? key in keys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            savedOrder.RemoveAll(existing => string.Equals(existing, key, StringComparison.OrdinalIgnoreCase));
        }
    }

    internal static List<T> OrderCommonItems<T>(IEnumerable<T> items, Func<T, string> getKey, Func<T, string> getName, IReadOnlyList<string> savedOrder)
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < savedOrder.Count; i++)
            ranks.TryAdd(savedOrder[i], i);

        return items
            .OrderBy(item => ranks.TryGetValue(getKey(item), out int rank) ? rank : int.MaxValue)
            .ThenBy(getName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(getKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static List<string> ReorderKeys(IReadOnlyList<string> currentVisibleKeys, IReadOnlyList<string> existingSavedOrder, string draggedKey, string targetKey)
    {
        var list = currentVisibleKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int from = list.FindIndex(k => string.Equals(k, draggedKey, StringComparison.OrdinalIgnoreCase));
        int to = list.FindIndex(k => string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || to < 0 || from == to) return existingSavedOrder.ToList();

        string moved = list[from];
        list.RemoveAt(from);
        list.Insert(to, moved);

        // Preserve any previously ordered keys not currently visible (e.g. temporarily pinned/hidden/unplugged).
        var present = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        foreach (var old in existingSavedOrder)
            if (!string.IsNullOrWhiteSpace(old) && present.Add(old))
                list.Add(old);
        return list;
    }

    internal static IReadOnlyList<ApplicationEntry> FilterPinned(IReadOnlyList<ApplicationEntry> pinned, string? query)
    {
        string trimmed = (query ?? "").Trim();
        if (trimmed.Length == 0) return pinned;
        return pinned.Where(entry => MatchesQuery(entry.DisplayName, entry.IsShellApp ? entry.AppId : entry.Path, trimmed)).ToList();
    }

    internal static bool MatchesQuery(string name, string? secondary, string query)
    {
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(secondary))
        {
            string leaf = secondary.Contains('\\') ? Path.GetFileNameWithoutExtension(secondary) : secondary;
            if (leaf.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static string? ResolveShortcutTargetCached(string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !File.Exists(shortcutPath)) return null;
        return ShortcutTargets.GetOrAdd(shortcutPath, static path => TryResolveShortcut(path)?.TargetPath);
    }

    internal sealed record ShortcutInfo(string? TargetPath, string? IconLocation);

    internal static ShortcutInfo? TryResolveShortcut(string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(shortcutPath) || !File.Exists(shortcutPath)) return null;
        IShellLinkW? link = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            if (type == null) return null;
            link = (IShellLinkW?)Activator.CreateInstance(type);
            if (link == null) return null;
            ((IPersistFile)link).Load(shortcutPath, 0);
            var target = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
            var icon = new StringBuilder(1024);
            link.GetIconLocation(icon, icon.Capacity, out _);
            string? resolved = target.Length > 0 ? Environment.ExpandEnvironmentVariables(target.ToString()) : null;
            if (!string.IsNullOrWhiteSpace(resolved) && !File.Exists(resolved)) resolved = null;
            string? iconPath = icon.Length > 0 ? Environment.ExpandEnvironmentVariables(icon.ToString()) : null;
            return new ShortcutInfo(resolved, iconPath);
        }
        catch (Exception) { return null; }
        finally
        {
            if (link != null && Marshal.IsComObject(link)) Marshal.ReleaseComObject(link);
        }
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}

internal static class ApplicationIconLoader
{
    private const uint SiigbfBiggerSizeOk = 0x01;
    private const uint SiigbfIconOnly = 0x04;
    private static readonly Guid ShellItemImageFactoryIid = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");
    private static readonly BlockingCollection<(Func<ImageSource?> Work, TaskCompletionSource<ImageSource?> Completion)> Queue = new();

    static ApplicationIconLoader()
    {
        for (int i = 0; i < 2; i++)
        {
            var worker = new Thread(RunWorker)
            {
                IsBackground = true,
                Name = $"File Dock application icon worker {i + 1}"
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
    }

    private static void RunWorker()
    {
        foreach (var (work, completion) in Queue.GetConsumingEnumerable())
        {
            // A cancelled request completes through TrySetResult(null), i.e. RanToCompletion,
            // so IsCanceled is never true here. Skip anything already finished instead of
            // spending the STA worker on disk/COM icon extraction nobody is waiting for.
            if (completion.Task.IsCompleted) continue;
            try { completion.TrySetResult(work()); }
            catch (Exception) { completion.TrySetResult(null); }
        }
    }

    internal static async Task<ImageSource?> LoadAsync(string? path, string? appId, CancellationToken token)
    {
        if (token.IsCancellationRequested) return null;
        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetResult(null));
        Queue.Add((() => token.IsCancellationRequested ? null : ReadIcon(path, appId), completion));
        return await completion.Task.ConfigureAwait(false);
    }

    // Verification seam: queues synthetic work through the production worker so the
    // self-test can prove cancelled requests never reach ReadIcon.
    internal static Task<ImageSource?> EnqueueForVerification(Func<ImageSource?> work, CancellationToken token)
    {
        var completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = token.Register(() => completion.TrySetResult(null));
        _ = completion.Task.ContinueWith(_ => registration.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Queue.Add((work, completion));
        return completion.Task;
    }

    internal static ImageSource? ReadIcon(string? path, string? appId)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            // For shortcuts without a custom icon file, extract the target executable icon
            // directly so the tile stays sharp and avoids the white shortcut overlay arrow.
            if (Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var info = ApplicationCatalog.TryResolveShortcut(path);
                if (info?.TargetPath != null && string.IsNullOrWhiteSpace(info.IconLocation))
                {
                    var targetIcon = ReadShellItemIcon(info.TargetPath) ?? ReadLegacyShellIcon(info.TargetPath);
                    if (targetIcon != null) return targetIcon;
                }
            }
            else
            {
                var exeIcon = ReadShellItemIcon(path) ?? ReadLegacyShellIcon(path);
                if (exeIcon != null) return exeIcon;
            }
        }

        if (!string.IsNullOrWhiteSpace(appId))
        {
            var appIcon = ReadShellItemIcon("shell:AppsFolder\\" + appId);
            if (appIcon != null) return appIcon;
        }

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            return ReadShellItemIcon(path) ?? ReadLegacyShellIcon(path);

        return null;
    }

    private static ImageSource? ReadShellItemIcon(string parsingName)
    {
        IShellItemImageFactory? factory = null;
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            int hr = SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ShellItemImageFactoryIid, out factory);
            if (hr != 0 || factory == null) return null;
            var size = new NativeSize { Width = 64, Height = 64 };
            hr = factory.GetImage(size, SiigbfIconOnly | SiigbfBiggerSizeOk, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
                hr = factory.GetImage(size, SiigbfBiggerSizeOk, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;
            return ConvertHBitmapToImageSource(hBitmap);
        }
        catch (Exception) { return null; }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (factory != null && Marshal.IsComObject(factory)) Marshal.ReleaseComObject(factory);
        }
    }

    private static ImageSource? ConvertHBitmapToImageSource(IntPtr hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BitmapHeader>(), out var bmp) == 0 || bmp.Width <= 0 || bmp.Height <= 0)
            return null;

        int width = bmp.Width;
        int height = Math.Abs(bmp.Height);
        int stride = width * 4;
        var pixels = new byte[stride * height];

        var info = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height, // top-down DIB
            Planes = 1,
            BitCount = 32,
            Compression = 0
        };

        IntPtr hdc = GetDC(IntPtr.Zero);
        try
        {
            if (hdc == IntPtr.Zero) return null;
            int lines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref info, 0);
            if (lines == 0) return null;
        }
        finally
        {
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
        }

        bool hasAlpha = false;
        bool straightAlpha = false;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte a = pixels[i + 3];
            if (a != 0)
            {
                hasAlpha = true;
                if (pixels[i] > a || pixels[i + 1] > a || pixels[i + 2] > a)
                    straightAlpha = true;
            }
        }

        var format = !hasAlpha ? PixelFormats.Bgr32 : straightAlpha ? PixelFormats.Bgra32 : PixelFormats.Pbgra32;
        var source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
        source.Freeze();
        return source;
    }

    private static ImageSource? ReadLegacyShellIcon(string path)
    {
        if (!File.Exists(path)) return null;
        SHGetFileInfo(path, 0, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x100);
        if (info.Icon == IntPtr.Zero) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(36, 36));
            image.Freeze();
            return image;
        }
        finally { DestroyIcon(info.Icon); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { internal int Width; internal int Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal int Type;
        internal int Width;
        internal int Height;
        internal int WidthBytes;
        internal ushort Planes;
        internal ushort BitsPixel;
        internal IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        internal uint Size;
        internal int Width;
        internal int Height;
        internal ushort Planes;
        internal ushort BitCount;
        internal uint Compression;
        internal uint SizeImage;
        internal int XPelsPerMeter;
        internal int YPelsPerMeter;
        internal uint ClrUsed;
        internal uint ClrImportant;
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, uint flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr hObject, int cbBuffer, out BitmapHeader lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
        [Out] byte[] lpvBits, ref BitmapInfoHeader lpbi, uint uUsage);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        internal IntPtr Icon;
        internal int Index;
        internal uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        internal string Display;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        internal string Type;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
}
