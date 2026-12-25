using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace PCBooster
{
    public class FoundFile
    {
        public string Path;
        public long Size;
        public DateTime ModifiedUtc;
        /// <summary>重複檔案的群組編號；大型檔案為 0。</summary>
        public int Group;
        public string Kind;
        /// <summary>位於程式安裝資料夾，刪除可能讓軟體無法使用。</summary>
        public bool ProgramFile;
    }

    /// <summary>掃描大型檔案與重複檔案。只讀取，不會變更任何檔案。</summary>
    public static class FileScan
    {
        private const int OfflineOrRecall = 0x1000 | 0x40000 | 0x400000;
        private static readonly HashSet<string> AlwaysSkip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "$Recycle.Bin", "System Volume Information", "$WinREAgent" };
        private static readonly HashSet<string> DuplicateSkip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "AppData", "ProgramData", "Program Files", "Program Files (x86)", "node_modules", "steamapps", "$WINDOWS.~BT" };

        private static readonly string WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        public static string KindOf(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".mp4": case ".mkv": case ".avi": case ".mov": case ".wmv": case ".ts": case ".webm": return "影片";
                case ".zip": case ".7z": case ".rar": case ".gz": case ".tar": case ".xz": return "壓縮檔";
                case ".iso": case ".img": case ".vhd": case ".vhdx": case ".vmdk": case ".vdi": return "映像檔";
                case ".exe": case ".msi": case ".msix": case ".cab": return "程式或安裝檔";
                case ".jpg": case ".jpeg": case ".png": case ".heic": case ".raw": case ".psd": case ".tif": case ".tiff": return "圖片";
                case ".mp3": case ".wav": case ".flac": case ".m4a": return "音訊";
                case ".pdf": case ".doc": case ".docx": case ".xls": case ".xlsx": case ".ppt": case ".pptx": return "文件";
                case ".pak": case ".ucas": case ".utoc": case ".vpk": case ".wad": case ".bundle": case ".assets": return "遊戲資料";
                default: return "其他";
            }
        }

        public static bool IsProgramPath(string path)
        {
            foreach (var f in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
            {
                string root = Environment.GetFolderPath(f);
                if (root != "" && SafeFs.IsUnder(path, root)) return true;
            }
            return path.IndexOf("\\steamapps\\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static IEnumerable<FileInfo> Files(string root, bool duplicates, CancellationToken ct, Action<string> progress)
        {
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(root));
            int seen = 0;
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                if (seen++ % 200 == 0) progress(dir.FullName);
                FileSystemInfo[] entries;
                try { entries = dir.GetFileSystemInfos(); }
                catch (UnauthorizedAccessException) { continue; }
                catch (IOException) { continue; }
                foreach (var e in entries)
                {
                    if (SafeFs.IsReparse(e)) continue;
                    var sub = e as DirectoryInfo;
                    if (sub == null)
                    {
                        // 只存在雲端的檔案不讀取，避免觸發下載。
                        if (((int)e.Attributes & OfflineOrRecall) == 0) yield return (FileInfo)e;
                        continue;
                    }
                    if (AlwaysSkip.Contains(sub.Name)) continue;
                    // 磁碟根目錄的 Recovery 是系統復原映像；使用者自己取這個名字的資料夾沒有系統屬性。
                    if (sub.Name.Equals("Recovery", StringComparison.OrdinalIgnoreCase) && (sub.Attributes & FileAttributes.System) != 0) continue;
                    // .nuget、.cargo、.vscode 這類資料夾由程式自己管理，裡面的相同檔案各有用途。
                    if (duplicates && (DuplicateSkip.Contains(sub.Name) || sub.Name.StartsWith(".", StringComparison.Ordinal))) continue;
                    if (string.Equals(sub.FullName, WindowsDir, StringComparison.OrdinalIgnoreCase)) continue;
                    stack.Push(sub);
                }
            }
        }

        private static FoundFile Make(FileInfo f, int group)
        {
            return new FoundFile
            {
                Path = f.FullName, Size = f.Length, ModifiedUtc = f.LastWriteTimeUtc, Group = group,
                Kind = KindOf(f.FullName), ProgramFile = IsProgramPath(f.FullName)
            };
        }

        public static List<FoundFile> Large(string root, long minBytes, int limit, CancellationToken ct, Action<string> progress)
        {
            return Files(root, false, ct, progress)
                .Where(delegate(FileInfo f) { return f.Length >= minBytes; })
                .OrderByDescending(delegate(FileInfo f) { return f.Length; })
                .Take(limit).Select(delegate(FileInfo f) { return Make(f, 0); }).ToList();
        }

        /// <summary>先比大小，再比開頭 64 KB，最後以完整 SHA-256 確認內容相同。</summary>
        public static List<FoundFile> Duplicates(string root, long minBytes, CancellationToken ct, Action<string> progress)
        {
            var bySize = Files(root, true, ct, progress)
                .Where(delegate(FileInfo f) { return f.Length >= minBytes && f.Length > 0; })
                .GroupBy(delegate(FileInfo f) { return f.Length; })
                .Where(delegate(IGrouping<long, FileInfo> g) { return g.Count() > 1; })
                .OrderByDescending(delegate(IGrouping<long, FileInfo> g) { return g.Key; }).ToList();

            var sets = new List<List<FileInfo>>();
            foreach (var size in bySize)
            {
                foreach (var head in GroupByHash(Distinct(size), 65536, ct, progress))
                {
                    if (size.Key <= 65536) sets.Add(head);
                    else sets.AddRange(GroupByHash(head, long.MaxValue, ct, progress));
                }
            }
            var found = new List<FoundFile>();
            int id = 0;
            foreach (var set in sets.OrderByDescending(delegate(List<FileInfo> s) { return s[0].Length * (s.Count - 1); }))
            {
                id++;
                found.AddRange(set.OrderBy(delegate(FileInfo f) { return f.LastWriteTimeUtc; })
                    .Select(delegate(FileInfo f) { return Make(f, id); }));
            }
            return found;
        }

        /// <summary>同一個檔案的多個硬連結只算一份，刪掉其中一個不會釋放空間。</summary>
        private static List<FileInfo> Distinct(IEnumerable<FileInfo> files)
        {
            var seen = new HashSet<string>();
            var result = new List<FileInfo>();
            foreach (var f in files)
            {
                try
                {
                    using (var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        Native.BY_HANDLE_FILE_INFORMATION info;
                        if (!Native.GetFileInformationByHandle(s.SafeFileHandle, out info)) continue;
                        if (seen.Add(info.dwVolumeSerialNumber + ":" + info.nFileIndexHigh + ":" + info.nFileIndexLow)) result.Add(f);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return result;
        }

        private static List<List<FileInfo>> GroupByHash(List<FileInfo> files, long maxBytes, CancellationToken ct, Action<string> progress)
        {
            var groups = new Dictionary<string, List<FileInfo>>();
            if (files.Count < 2) return new List<List<FileInfo>>();
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                progress(f.FullName);
                string hash = Hash(f.FullName, maxBytes, ct);
                if (hash == null) continue;
                List<FileInfo> list;
                if (!groups.TryGetValue(hash, out list)) groups[hash] = list = new List<FileInfo>();
                list.Add(f);
            }
            return groups.Values.Where(delegate(List<FileInfo> g) { return g.Count > 1; }).ToList();
        }

        private static string Hash(string path, long maxBytes, CancellationToken ct)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
                {
                    var buffer = new byte[1 << 16];
                    long left = maxBytes;
                    int n;
                    while (left > 0 && (n = s.Read(buffer, 0, (int)Math.Min(buffer.Length, left))) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        left -= n;
                    }
                    sha.TransformFinalBlock(buffer, 0, 0);
                    return Convert.ToBase64String(sha.Hash);
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>檢查選取的檔案能不能移到資源回收筒。不行時回傳原因，可以時回傳 null。</summary>
        public static string WhyNotRecycle(IList<FoundFile> selected, IList<FoundFile> all, Func<string, RecycleLimit> limitOf)
        {
            foreach (var g in selected.Where(delegate(FoundFile f) { return f.Group > 0; }).GroupBy(delegate(FoundFile f) { return f.Group; }))
            {
                int total = all.Count(delegate(FoundFile f) { return f.Group == g.Key; });
                if (g.Count() >= total) return "第 " + g.Key + " 組的檔案全部被選取了。每一組至少要保留一份，請取消勾選其中一個。";
            }
            foreach (var f in selected)
                if (f.ProgramFile) return "「" + Path.GetFileName(f.Path) + "」位於程式安裝資料夾，刪除可能讓軟體無法使用。請改用「軟體移除」。";
            foreach (var g in ByDrive(selected))
            {
                // 網路路徑（\\伺服器\共用）不能交給 DriveInfo，會直接拋出例外。
                if (g.Key.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(g.Key).DriveType != DriveType.Fixed)
                    return g.Key + " 不是本機硬碟，沒有資源回收筒，請改用檔案總管刪除。";
                var limit = limitOf(g.Key);
                if (limit.Disabled) return g.Key + " 的資源回收筒設定成「直接刪除檔案」，刪除後無法救回，所以這裡不處理。請改用檔案總管刪除。";
                var big = g.FirstOrDefault(delegate(FoundFile f) { return limit.MaxBytes > 0 && f.Size > limit.MaxBytes; });
                if (big != null)
                    return "「" + Path.GetFileName(big.Path) + "」（" + Format.Bytes(big.Size) + "）超過 " + g.Key + " 資源回收筒的容量上限（" + Format.Bytes(limit.MaxBytes)
                        + "），只能永久刪除，所以這裡不處理。請取消勾選，或改用檔案總管刪除。";
            }
            return null;
        }

        private static IEnumerable<IGrouping<string, FoundFile>> ByDrive(IEnumerable<FoundFile> files)
        {
            return files.GroupBy(delegate(FoundFile f) { return Path.GetPathRoot(f.Path); }, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>回收筒放不下全部檔案時，Windows 會自動清掉較舊的內容。會發生時傳回提醒文字，否則傳回空字串。</summary>
        public static string RecycleWarning(IList<FoundFile> selected, Func<string, RecycleLimit> limitOf, Func<string, long> usedOf)
        {
            foreach (var g in ByDrive(selected))
            {
                long max = limitOf(g.Key).MaxBytes;
                if (max > 0 && usedOf(g.Key) + g.Sum(delegate(FoundFile f) { return f.Size; }) > max)
                    return "注意：" + g.Key + " 的回收筒容量上限是 " + Format.Bytes(max) + "，放不下全部內容。Windows 會自動永久刪除較舊的項目，可能包含這次移過去的檔案。";
            }
            return "";
        }

        /// <summary>重複檔案移走前，確認同組沒有勾選的檔案裡，至少有一份還在而且沒有變動。</summary>
        public static bool HasKeptCopy(FoundFile f, IEnumerable<FoundFile> kept)
        {
            return f.Group == 0 || kept.Any(delegate(FoundFile k) { return k.Group == f.Group && Unchanged(k); });
        }

        /// <summary>檔案在掃描後若有變動就不處理。</summary>
        public static bool Unchanged(FoundFile f)
        {
            var info = new FileInfo(f.Path);
            return info.Exists && info.Length == f.Size && info.LastWriteTimeUtc == f.ModifiedUtc;
        }
    }
}
