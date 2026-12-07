using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

namespace FileDockDemo;

internal sealed record FolderSearchResult(
    IReadOnlyList<FolderItem> Items,
    int SkippedDirectories,
    bool Truncated);

// Which entries the caller is going to show. Pushing this down matters because the
// 1000-row budget is shared: a folder holding thousands of directories would
// otherwise exhaust it before a single matching file is collected.
internal enum FolderSearchKind
{
    All,
    FilesOnly,
    FoldersOnly,
    DocumentsOnly,
    SpreadsheetsOnly,
    ImagesOnly
}

internal static class FolderSearchService
{
    internal const int ResultLimit = 1000;
    // A junction chain or an extremely deep tree must not be able to keep the scan
    // running forever, so descending stops at a fixed depth.
    internal const int MaxDepth = 64;
    private static readonly StringComparer NameComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"), ignoreCase: true);

    public static Task<FolderSearchResult> SearchAsync(string root, string query, CancellationToken token) =>
        SearchAsync(root, query, FolderSearchKind.All, token);

    public static Task<FolderSearchResult> SearchAsync(string root, string query, FolderSearchKind kind, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(query);
        string search = query.Trim();

        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            // An empty search does not enumerate the tree, including its root.
            if (search.Length == 0)
                return new FolderSearchResult(Array.Empty<FolderItem>(), 0, false);

            string fullRoot = Path.GetFullPath(root);
            FileAttributes rootAttributes = File.GetAttributes(fullRoot);
            if ((rootAttributes & FileAttributes.Directory) == 0)
                throw new IOException("所选位置不是文件夹。");
            // The user explicitly chose this root, so allow a redirected root
            // (for example, Desktop in OneDrive). Descendant links are not entered.

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,
                ReturnSpecialDirectories = false,
                // Hidden and system entries are filtered by the provider, not per entry.
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };
            // Enumerating "*" is required: a name pattern would hide the subdirectories
            // that do not match, so their matching children would never be visited.
            const string pattern = "*";

            var items = new List<FolderItem>(Math.Min(ResultLimit, 256));
            int skippedDirectories = 0;
            bool truncated = false;

            // Breadth-first: one directory at a time, so a broad tree never keeps a
            // stack of live enumerators (and their OS handles) per level. Cap visited
            // and queued directories so pathological trees (e.g. deep node_modules) cannot
            // exhaust memory when searching for a non-existent keyword.
            const int MaxQueuedDirectories = 8192;
            const int MaxVisitedDirectories = 32768;
            var pending = new Queue<(string Path, int Depth)>();
            int visitedDirectories = 0;
            pending.Enqueue((fullRoot, 0));
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (++visitedDirectories > MaxVisitedDirectories) { truncated = true; break; }
                var (directory, depth) = pending.Dequeue();
                bool isRoot = depth == 0;

                IEnumerator<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(directory)
                        .EnumerateFileSystemInfos(pattern, options).GetEnumerator();
                }
                catch (Exception error) when (!isRoot && IsReadError(error))
                {
                    skippedDirectories++;
                    continue;
                }

                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        FileSystemInfo entry;
                        try
                        {
                            if (!entries.MoveNext()) break;
                            entry = entries.Current;
                        }
                        catch (Exception error) when (!isRoot && IsReadError(error))
                        {
                            // .NET cannot resume an enumerator that threw, so this
                            // entry and the rest of its directory are skipped while
                            // the overall search keeps going.
                            skippedDirectories++;
                            break;
                        }

                        FileAttributes attributes;
                        try
                        {
                            attributes = entry.Attributes;
                        }
                        catch (Exception error) when (IsReadError(error))
                        {
                            if (entry is DirectoryInfo)
                                skippedDirectories++;
                            continue;
                        }
                        if ((attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                            continue;

                        bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                        bool matchesKind = MatchesKind(entry.Name, isDirectory, kind);
                        // Match only the entry name: matching a parent's name must
                        // not make every descendant a search result.
                        if (matchesKind && entry.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
                        {
                            long? length = null;
                            DateTime? lastModified = null;
                            try
                            {
                                lastModified = entry.LastWriteTime;
                                if (!isDirectory && entry is FileInfo file)
                                    length = file.Length;
                            }
                            catch (Exception error) when (IsReadError(error)) { }
                            items.Add(new FolderItem(entry.FullName, entry.Name, isDirectory, length, lastModified));
                            // Collect one extra row so "Truncated" means there really was
                            // another match, not that the total happened to equal the limit.
                            if (items.Count > ResultLimit) { truncated = true; break; }
                        }

                        if (!isDirectory || (attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (depth + 1 > MaxDepth) continue;
                        if (pending.Count >= MaxQueuedDirectories) { truncated = true; continue; }
                        pending.Enqueue((entry.FullName, depth + 1));
                    }
                }
                finally { entries.Dispose(); }
                if (truncated) break;
            }

            if (items.Count > ResultLimit) items.RemoveRange(ResultLimit, items.Count - ResultLimit);

            token.ThrowIfCancellationRequested();
            items.Sort((left, right) =>
            {
                int byKind = right.IsDirectory.CompareTo(left.IsDirectory);
                if (byKind != 0) return byKind;
                int byName = NameComparer.Compare(left.Name, right.Name);
                return byName != 0 ? byName : StringComparer.Ordinal.Compare(left.Path, right.Path);
            });
            token.ThrowIfCancellationRequested();
            return new FolderSearchResult(items, skippedDirectories, truncated);
        }, token);
    }

    internal static FolderSearchKind KindFor(string? filter) => filter switch
    {
        "文件夹" => FolderSearchKind.FoldersOnly,
        "图片" => FolderSearchKind.ImagesOnly,
        "表格" => FolderSearchKind.SpreadsheetsOnly,
        "文档" => FolderSearchKind.DocumentsOnly,
        null or "" or "全部" => FolderSearchKind.All,
        _ => FolderSearchKind.FilesOnly
    };

    internal static bool MatchesKind(string name, bool isDirectory, FolderSearchKind kind)
    {
        if (kind == FolderSearchKind.All) return true;
        if (kind == FolderSearchKind.FoldersOnly) return isDirectory;
        if (isDirectory) return false;
        if (kind == FolderSearchKind.FilesOnly) return true;
        ReadOnlySpan<char> ext = Path.GetExtension(name.AsSpan());
        bool isSpreadsheet = ext.Equals(".xls", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".csv", StringComparison.OrdinalIgnoreCase);
        bool isImage = ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) || ImageFormats.IsBitmap(name);
        return kind switch
        {
            FolderSearchKind.SpreadsheetsOnly => isSpreadsheet,
            FolderSearchKind.ImagesOnly => isImage,
            FolderSearchKind.DocumentsOnly => !isSpreadsheet && !isImage,
            _ => true
        };
    }

    private static bool IsReadError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException;
}
