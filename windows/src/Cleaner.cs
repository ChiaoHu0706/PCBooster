using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace PCBooster
{
    /// <summary>清理功能會用到的路徑與系統狀態。測試時可以換成假的資料夾。</summary>
    public class CleanEnvironment
    {
        public string LocalAppData;
        public string RoamingAppData;
        public string LocalLow;
        public string EnvTemp;
        public Func<string, bool> IsRunning;
        public Func<RecycleInfo> QueryRecycleBin;
        public Action EmptyRecycleBin;
        /// <summary>Windows 更新的下載暫存資料夾。null 表示不提供這一項。</summary>
        public string UpdateDownload;
        public Func<bool> UpdateRestartPending;
        /// <summary>以系統管理員身分清空 UpdateDownload，傳回需要告訴使用者的事；沒有清理時丟出 UserException。</summary>
        public Func<string> EmptyUpdateDownload;

        public static CleanEnvironment Current()
        {
            var e = new CleanEnvironment();
            e.LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            e.RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            e.LocalLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
            e.EnvTemp = Native.LongPath(Path.GetTempPath());
            e.IsRunning = delegate(string name)
            {
                var list = Process.GetProcessesByName(name);
                foreach (var p in list) p.Dispose();
                return list.Length > 0;
            };
            e.QueryRecycleBin = RecycleInfo.Query;
            e.EmptyRecycleBin = RecycleInfo.Empty;
            e.UpdateDownload = UpdateCache.Folder;
            e.UpdateRestartPending = UpdateCache.RestartPending;
            e.EmptyUpdateDownload = UpdateCache.Empty;
            return e;
        }
    }

    public class RecycleInfo
    {
        public long Bytes;
        public long Items;

        public static RecycleInfo Query() { return Query(null); }

        /// <summary>root 為 null 時查詢所有磁碟。</summary>
        public static RecycleInfo Query(string root)
        {
            var info = new Native.SHQUERYRBINFO();
            info.cbSize = Marshal.SizeOf(typeof(Native.SHQUERYRBINFO));
            int hr = Native.SHQueryRecycleBin(root, ref info);
            if (hr != 0) return new RecycleInfo();
            return new RecycleInfo { Bytes = info.i64Size, Items = info.i64NumItems };
        }

        /// <summary>讀取磁碟的回收筒設定。讀不到時傳回「沒有已知限制」，由 Windows 自己把關。</summary>
        public static RecycleLimit LimitOf(string root)
        {
            var limit = new RecycleLimit();
            var name = new StringBuilder(64);
            if (!Native.GetVolumeNameForVolumeMountPoint(root, name, (uint)name.Capacity)) return limit;
            string volume = name.ToString();
            int open = volume.IndexOf('{'), close = volume.IndexOf('}');
            if (open < 0 || close < open) return limit;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + volume.Substring(open, close - open + 1)))
            {
                if (k == null) return limit;
                object max = k.GetValue("MaxCapacity"), nuke = k.GetValue("NukeOnDelete");
                if (max is int) limit.MaxBytes = (long)(uint)(int)max << 20;
                limit.Disabled = nuke is int && (int)nuke == 1;
            }
            return limit;
        }

        public static void Empty()
        {
            const uint NoConfirmation = 1, NoProgress = 2, NoSound = 4;
            int hr = Native.SHEmptyRecycleBin(IntPtr.Zero, null, NoConfirmation | NoProgress | NoSound);
            if (hr != 0) throw new UserException("Windows 無法清空資源回收筒（0x" + hr.ToString("X8") + "）。");
        }
    }

    public class RecycleLimit
    {
        /// <summary>回收筒容量上限，0 表示未知。</summary>
        public long MaxBytes;
        /// <summary>使用者把這個磁碟設定成「不移到回收筒，直接刪除」。</summary>
        public bool Disabled;
    }

    public class CleanTarget
    {
        public string Id;
        /// <summary>清理頁的分類標題；同類項目在清單中必須相鄰。</summary>
        public string Category;
        public string Name;
        public string Description;
        public bool Recommended;
        /// <summary>true：只處理超過指定天數沒有更動的項目，而且以最上層的檔案／資料夾為單位判斷。</summary>
        public bool UseAge;
        public bool IsRecycleBin;
        /// <summary>Windows 更新的下載暫存。位於 Windows 資料夾，由 UpdateCache 取得授權後清理。</summary>
        public bool IsUpdateCache;
        public string[] BlockedBy = new string[0];
        public string BlockedLabel;
        public Func<CleanEnvironment, IEnumerable<string>> Roots;
    }

    public class CleanPlan
    {
        public CleanTarget Target;
        public string BlockedReason;
        public long Bytes;
        public long Items;
        public readonly List<FileInfo> Files = new List<FileInfo>();
        public readonly List<DirectoryInfo> Dirs = new List<DirectoryInfo>();
    }

    public class CleanResult
    {
        public long FreedBytes;
        public long Deleted;
        public long Skipped;
        public string Message;
    }

    public class Cleaner
    {
        private readonly CleanEnvironment _env;
        public Cleaner(CleanEnvironment env) { _env = env; }

        private static readonly string[] ChromiumCaches =
            { "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnWebGPUCache", "DawnGraphiteCache" };

        private static IEnumerable<string> Chromium(string userData)
        {
            foreach (var n in new[] { "ShaderCache", "GrShaderCache", "GraphiteDawnCache" })
                yield return Path.Combine(userData, n);
            if (!Directory.Exists(userData)) yield break;
            string[] profiles;
            try { profiles = Directory.GetDirectories(userData); }
            catch (UnauthorizedAccessException) { yield break; }
            catch (IOException) { yield break; }
            foreach (var p in profiles)
            {
                string name = Path.GetFileName(p);
                if (name != "Default" && name != "Guest Profile" && !name.StartsWith("Profile ", StringComparison.Ordinal)) continue;
                foreach (var c in ChromiumCaches) yield return Path.Combine(p, c);
            }
        }

        private static IEnumerable<string> Electron(string appData)
        {
            return ChromiumCaches.Select(delegate(string c) { return Path.Combine(appData, c); });
        }

        private static IEnumerable<string> Firefox(CleanEnvironment e)
        {
            string profiles = Path.Combine(e.LocalAppData, @"Mozilla\Firefox\Profiles");
            if (!Directory.Exists(profiles)) return new string[0];
            return Directory.GetDirectories(profiles).SelectMany(delegate(string p)
            {
                return new[] { Path.Combine(p, "cache2"), Path.Combine(p, "startupCache") };
            });
        }

        private static CleanTarget Browser(string id, string name, string process, Func<CleanEnvironment, IEnumerable<string>> roots)
        {
            return new CleanTarget
            {
                Id = id, Category = "瀏覽器", Name = name + " 快取", Recommended = true,
                Description = "網頁圖片與程式碼暫存。不會動到書籤、密碼、登入狀態與瀏覽紀錄。",
                BlockedBy = new[] { process }, BlockedLabel = name, Roots = roots
            };
        }

        public static List<CleanTarget> Targets()
        {
            return new List<CleanTarget>
            {
                new CleanTarget
                {
                    Id = "temp", Category = "系統暫存與錯誤報告", Name = "暫存檔", Recommended = true, UseAge = true,
                    Description = "程式留在使用者暫存資料夾的舊檔案。資料夾裡只要有近期更動過或使用中的檔案，就整個保留。",
                    Roots = delegate(CleanEnvironment e)
                    {
                        return new[] { Path.Combine(e.LocalAppData, "Temp"), e.EnvTemp }
                            .Where(delegate(string p) { return !string.IsNullOrEmpty(p); })
                            .Select(delegate(string p) { return Path.GetFullPath(p).TrimEnd('\\'); })
                            .Distinct(StringComparer.OrdinalIgnoreCase);
                    }
                },
                new CleanTarget
                {
                    Id = "reports", Category = "系統暫存與錯誤報告", Name = "當機與錯誤報告", Recommended = true,
                    Description = "程式當機時留下的記錄檔。如果正在請人協助查當機原因，請先保留。",
                    Roots = delegate(CleanEnvironment e)
                    {
                        return new[]
                        {
                            Path.Combine(e.LocalAppData, "CrashDumps"),
                            Path.Combine(e.LocalAppData, @"Microsoft\Windows\WER\ReportArchive"),
                            Path.Combine(e.LocalAppData, @"Microsoft\Windows\WER\ReportQueue")
                        };
                    }
                },
                new CleanTarget
                {
                    Id = "winupdate", Category = "Windows 更新", Name = "Windows 更新下載暫存", IsUpdateCache = true,
                    Description = "已下載的更新安裝檔。清理時會先停止 Windows 更新相關服務，清完再恢復，需要系統管理員授權。還沒安裝的更新之後要重新下載。",
                    BlockedBy = new[] { "TiWorker" }, BlockedLabel = "Windows 更新安裝程式",
                    Roots = delegate(CleanEnvironment e) { return e.UpdateDownload == null ? new string[0] : new[] { e.UpdateDownload }; }
                },
                Browser("chrome", "Chrome", "chrome", delegate(CleanEnvironment e) { return Chromium(Path.Combine(e.LocalAppData, @"Google\Chrome\User Data")); }),
                Browser("edge", "Edge", "msedge", delegate(CleanEnvironment e) { return Chromium(Path.Combine(e.LocalAppData, @"Microsoft\Edge\User Data")); }),
                Browser("brave", "Brave", "brave", delegate(CleanEnvironment e) { return Chromium(Path.Combine(e.LocalAppData, @"BraveSoftware\Brave-Browser\User Data")); }),
                Browser("firefox", "Firefox", "firefox", Firefox),
                new CleanTarget
                {
                    Id = "discord", Category = "通訊軟體", Name = "Discord 快取", Recommended = true, BlockedBy = new[] { "Discord" }, BlockedLabel = "Discord",
                    Description = "看過的圖片與影片暫存，不影響登入與訊息。",
                    Roots = delegate(CleanEnvironment e) { return Electron(Path.Combine(e.RoamingAppData, "discord")); }
                },
                new CleanTarget
                {
                    Id = "slack", Category = "通訊軟體", Name = "Slack 快取", Recommended = true, BlockedBy = new[] { "slack" }, BlockedLabel = "Slack",
                    Description = "看過的圖片與檔案預覽暫存，不影響登入與訊息。",
                    Roots = delegate(CleanEnvironment e) { return Electron(Path.Combine(e.RoamingAppData, "Slack")); }
                },
                new CleanTarget
                {
                    Id = "shader", Category = "顯示卡快取", Name = "顯示卡著色器快取",
                    Description = "畫面破圖或更新驅動後出問題時再清。清掉後遊戲會重新產生，剛開始玩時可能短暫卡頓。",
                    Roots = delegate(CleanEnvironment e)
                    {
                        return new[]
                        {
                            Path.Combine(e.LocalAppData, "D3DSCache"),
                            Path.Combine(e.LocalAppData, @"NVIDIA\DXCache"),
                            Path.Combine(e.LocalAppData, @"NVIDIA\GLCache"),
                            Path.Combine(e.LocalLow, @"NVIDIA\PerDriverVersion\DXCache"),
                            Path.Combine(e.LocalAppData, @"AMD\DxCache"),
                            Path.Combine(e.LocalAppData, @"AMD\DxcCache"),
                            Path.Combine(e.LocalAppData, @"AMD\VkCache"),
                            Path.Combine(e.LocalLow, @"Intel\ShaderCache")
                        };
                    }
                },
                new CleanTarget
                {
                    Id = "dev", Category = "開發工具", Name = "開發工具下載快取",
                    Description = "npm、pip、NuGet 下載過的套件暫存。清掉後，下次安裝套件需要重新下載。",
                    Roots = delegate(CleanEnvironment e)
                    {
                        return new[]
                        {
                            Path.Combine(e.LocalAppData, @"npm-cache\_cacache"),
                            Path.Combine(e.LocalAppData, @"pip\cache"),
                            Path.Combine(e.LocalAppData, @"NuGet\v3-cache")
                        };
                    }
                },
                new CleanTarget
                {
                    Id = "recycle", Category = "資源回收筒", Name = "資源回收筒", IsRecycleBin = true,
                    Description = "清空後無法復原，請先確認裡面沒有要救回的檔案。",
                    Roots = delegate(CleanEnvironment e) { return new string[0]; }
                }
            };
        }

        /// <summary>只接受使用者資料夾底下的快取，或名稱明確是暫存資料夾的位置。</summary>
        public bool IsSafeRoot(string root)
        {
            string full;
            try { full = Path.GetFullPath(root).TrimEnd('\\'); }
            catch (Exception) { return false; }
            if (full.Length <= 3 || full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            if (SafeFs.IsUnder(full, _env.LocalAppData) || SafeFs.IsUnder(full, _env.RoamingAppData) || SafeFs.IsUnder(full, _env.LocalLow)) return true;
            string name = Path.GetFileName(full);
            bool looksTemp = name.Equals("temp", StringComparison.OrdinalIgnoreCase) || name.Equals("tmp", StringComparison.OrdinalIgnoreCase);
            return looksTemp && !SafeFs.IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        }

        /// <summary>Windows 資料夾底下唯一允許清理的位置。</summary>
        public static bool IsUpdateRoot(string root)
        {
            return Path.GetFullPath(root).EndsWith(@"\SoftwareDistribution\Download", StringComparison.OrdinalIgnoreCase);
        }

        private List<DirectoryInfo> ExistingRoots(CleanTarget t)
        {
            return t.Roots(_env).Where(t.IsUpdateCache ? (Func<string, bool>)IsUpdateRoot : IsSafeRoot).Select(delegate(string p) { return new DirectoryInfo(p); })
                .Where(delegate(DirectoryInfo d) { return d.Exists && !SafeFs.IsReparse(d); }).ToList();
        }

        public bool IsPresent(CleanTarget t)
        {
            return t.IsRecycleBin || ExistingRoots(t).Count > 0;
        }

        public CleanPlan Scan(CleanTarget t, int minAgeDays, CancellationToken ct)
        {
            var plan = new CleanPlan { Target = t };
            if (t.IsRecycleBin)
            {
                var info = _env.QueryRecycleBin();
                plan.Bytes = info.Bytes;
                plan.Items = info.Items;
                return plan;
            }
            if (t.BlockedBy.Any(_env.IsRunning)) plan.BlockedReason = t.BlockedLabel + " 執行中（可能在背景），完全結束後才能清理";
            else if (t.IsUpdateCache && _env.UpdateRestartPending()) plan.BlockedReason = "有更新正在等待重新開機，重新開機後才能清理";

            DateTime cutoff = DateTime.UtcNow.AddDays(-minAgeDays);
            foreach (var root in ExistingRoots(t))
            {
                if (!t.UseAge) { AddTree(plan, SafeFs.Walk(root, ct)); continue; }
                FileSystemInfo[] top;
                try { top = root.GetFileSystemInfos(); }
                catch (UnauthorizedAccessException) { continue; }
                catch (IOException) { continue; }
                foreach (var entry in top)
                {
                    ct.ThrowIfCancellationRequested();
                    if (SafeFs.IsReparse(entry)) continue;
                    var file = entry as FileInfo;
                    if (file != null)
                    {
                        if (SafeFs.TouchedUtc(file) < cutoff) { plan.Files.Add(file); plan.Bytes += file.Length; }
                        continue;
                    }
                    var dir = (DirectoryInfo)entry;
                    var tree = SafeFs.Walk(dir, ct);
                    // 有任何近期更動，或有讀不到的內容，就整個資料夾保留。
                    if (tree.Errors > 0 || tree.NewestUtc >= cutoff || AnyInUse(tree.Files, ct)) continue;
                    plan.Dirs.Add(dir);
                    AddTree(plan, tree);
                }
            }
            plan.Items = plan.Files.Count;
            return plan;
        }

        /// <summary>
        /// 資料夾裡只要有一個檔案正被程式開啟，就代表整個資料夾還在用。
        /// 不能只看日期：檔案開著時，Windows 不會即時更新資料夾裡記錄的修改時間。
        /// </summary>
        private static bool AnyInUse(List<FileInfo> files, CancellationToken ct)
        {
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                bool readOnly = (f.Attributes & FileAttributes.ReadOnly) != 0;
                try { using (new FileStream(f.FullName, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite, FileShare.None, 1)) { } }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { return true; }
            }
            return false;
        }

        private static void AddTree(CleanPlan plan, TreeResult tree)
        {
            plan.Files.AddRange(tree.Files);
            plan.Dirs.AddRange(tree.Dirs);
            foreach (var f in tree.Files) plan.Bytes += f.Length;
        }

        /// <summary>檔案由提權的系統工具刪除，所以刪完再逐一確認檔案還在不在，回報實際結果。</summary>
        private void CleanUpdateCache(CleanPlan plan, CleanResult result, TextWriter log)
        {
            if (plan.Items == 0) return;
            try { result.Message = _env.EmptyUpdateDownload(); }
            catch (UserException ex) { log.WriteLine("沒有清理\t" + ex.Message); throw; }
            foreach (var f in plan.Files)
            {
                if (File.Exists(f.FullName))
                {
                    result.Skipped++;
                    log.WriteLine("略過（使用中）\t" + f.FullName);
                    continue;
                }
                result.Deleted++;
                result.FreedBytes += f.Length;
                log.WriteLine("已刪除\t" + f.FullName);
            }
            if (result.Message != null) log.WriteLine(result.Message);
        }

        /// <summary>執行清理。一律重新掃描再刪，不使用畫面上可能過期的結果。</summary>
        public CleanResult Clean(CleanTarget t, int minAgeDays, TextWriter log, CancellationToken ct)
        {
            var result = new CleanResult();
            var plan = Scan(t, minAgeDays, ct);
            if (plan.BlockedReason != null) { result.Message = plan.BlockedReason; return result; }
            log.WriteLine("# " + t.Name);

            if (t.IsRecycleBin)
            {
                if (plan.Items == 0) return result;
                log.WriteLine("開始清空資源回收筒，" + plan.Items + " 個項目");
                _env.EmptyRecycleBin();
                result.Deleted = plan.Items;
                result.FreedBytes = plan.Bytes;
                log.WriteLine("已清空資源回收筒");
                return result;
            }
            if (t.IsUpdateCache) { CleanUpdateCache(plan, result, log); return result; }

            foreach (var f in plan.Files)
            {
                if (ct.IsCancellationRequested) { result.Message = "已停止"; return result; }
                long size = f.Length;
                if (SafeFs.TryDelete(f))
                {
                    result.Deleted++;
                    result.FreedBytes += size;
                    log.WriteLine("已刪除\t" + f.FullName);
                }
                else
                {
                    result.Skipped++;
                    log.WriteLine("略過（使用中）\t" + f.FullName);
                }
            }
            // 由內往外移除空資料夾；非空的資料夾 Delete(false) 會失敗並保留。
            for (int i = plan.Dirs.Count - 1; i >= 0; i--)
            {
                try { Directory.Delete(plan.Dirs[i].FullName, false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return result;
        }
    }

    /// <summary>
    /// 清理紀錄，每一行立即寫入。寫不進去時先留著稍後再寫，不會擋住清理，因為磁碟全滿正是最需要清理的時候。
    /// </summary>
    public sealed class CleanLog : TextWriter
    {
        private readonly string _path;
        private readonly StringBuilder _pending = new StringBuilder();
        private FileStream _file;
        private int _failed;

        public CleanLog() : this(Path.Combine(AppPaths.Logs, "clean-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log")) { }
        public CleanLog(string path) : base(CultureInfo.InvariantCulture) { _path = path; }

        public override Encoding Encoding { get { return Encoding.UTF8; } }
        /// <summary>紀錄是否全部寫入。</summary>
        public bool Complete { get { return _pending.Length == 0; } }

        public override void Write(char value) { _pending.Append(value); }

        public override void WriteLine(string value)
        {
            _pending.Append(value).Append("\r\n");
            if (_failed == 0 || ++_failed % 200 == 0) Flush();
        }

        public override void Flush()
        {
            if (_pending.Length == 0) return;
            try
            {
                if (_file == null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    _file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read, 1);
                }
                var bytes = Encoding.GetBytes((_file.Length == 0 ? "\uFEFF" : "") + _pending);
                _file.Write(bytes, 0, bytes.Length);
                _pending.Clear();
                _failed = 0;
            }
            catch (IOException) { _failed = Math.Max(_failed, 1); }
            catch (UnauthorizedAccessException) { _failed = Math.Max(_failed, 1); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Flush();
                if (_file != null) _file.Dispose();
                _file = null;
            }
            base.Dispose(disposing);
        }
    }
}
