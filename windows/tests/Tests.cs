using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PCBooster
{
    /// <summary>
    /// 測試只會動到自己建立的資料夾，以及 HKCU\Software\PCBoosterTest 機碼。
    /// 不會套用真實的系統設定、不會清空真實的資源回收筒、不會停止真實的服務，也不會要求系統管理員權限。
    /// </summary>
    public static class Tests
    {
        private static string TestKey;
        private static string _root;
        private static int _passed, _failed;

        private static void Check(string name, bool ok)
        {
            if (ok) _passed++; else _failed++;
            Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + name);
        }

        private static string Throws(Action a)
        {
            try { a(); return null; } catch (UserException ex) { return ex.Message; }
        }

        private static string Put(string path, int bytes, int ageDays)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, Enumerable.Range(0, bytes).Select(delegate(int i) { return (byte)i; }).ToArray());
            Age(path, ageDays);
            return path;
        }

        private static void Age(string path, int days)
        {
            var t = DateTime.UtcNow.AddDays(-days);
            if (Directory.Exists(path)) { Directory.SetCreationTimeUtc(path, t); Directory.SetLastWriteTimeUtc(path, t); }
            else { File.SetCreationTimeUtc(path, t); File.SetLastWriteTimeUtc(path, t); }
        }

        private static CleanEnvironment Env(string name, HashSet<string> running, RecycleInfo bin)
        {
            string b = Path.Combine(_root, name);
            foreach (var d in new[] { "Local", "Roaming", "LocalLow" }) Directory.CreateDirectory(Path.Combine(b, d));
            return new CleanEnvironment
            {
                LocalAppData = Path.Combine(b, "Local"), RoamingAppData = Path.Combine(b, "Roaming"), LocalLow = Path.Combine(b, "LocalLow"),
                EnvTemp = Path.Combine(b, "Local", "Temp"),
                IsRunning = running.Contains,
                QueryRecycleBin = delegate { return bin; },
                EmptyRecycleBin = delegate { bin.Bytes = 0; bin.Items = 0; }
            };
        }

        private static CleanTarget Target(string id) { return Cleaner.Targets().Single(delegate(CleanTarget t) { return t.Id == id; }); }

        [STAThread]
        public static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            // 兩組測試各用自己的資料夾與機碼，可以同時執行：core 是邏輯，ui 是讀取系統與畫面。
            string part = args[1];
            _root = Path.Combine(Path.GetFullPath(args[0]), part);
            TestKey = @"Software\PCBoosterTest-" + part;
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            Directory.CreateDirectory(_root);
            AppPaths.DataRoot = Path.Combine(_root, "data");
            Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);
            try
            {
                if (part == "core")
                {
                    Run("清理：暫存檔", CleanTemp);
                    Run("清理：清理紀錄", Logging);
                    Run("清理：瀏覽器與分類", CleanBrowser);
                    Run("清理：安全檢查", CleanSafety);
                    Run("清理：Windows 更新下載暫存", CleanUpdates);
                    Run("清理：停止與恢復更新服務", UpdateServices);
                    Run("效能：登錄設定", RegistryTweaks);
                    Run("效能：失敗時復原", Rollback);
                    Run("效能：電源計畫", Power);
                    Run("效能：Windows 自動更新", UpdatePolicy);
                    Run("開機啟動", StartupItems);
                    Run("檔案分析", Scanning);
                    Run("軟體與指令解析", Parsing);
                    Run("建議", Advices);
                }
                else
                {
                    Run("讀取真實系統（唯讀）", RealReads);
                    Run("畫面", Screens);
                }
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(TestKey, false); }
            Console.WriteLine();
            Console.WriteLine("通過 " + _passed + "，失敗 " + _failed);
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            Console.WriteLine(name);
            try { test(); }
            catch (Exception ex) { _failed++; Console.WriteLine("  FAIL  例外：" + ex); }
        }

        private static void CleanTemp()
        {
            var env = Env("temp", new HashSet<string>(), new RecycleInfo());
            string t = env.EnvTemp;
            string oldFile = Put(Path.Combine(t, "old.tmp"), 1000, 30);
            string newFile = Put(Path.Combine(t, "new.tmp"), 1000, 0);
            string oldInDir = Put(Path.Combine(t, "olddir", "sub", "a.bin"), 2000, 30);
            string readOnly = Put(Path.Combine(t, "olddir", "ro.bin"), 500, 30);
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            string mixedOld = Put(Path.Combine(t, "active", "old.bin"), 3000, 30);
            Put(Path.Combine(t, "active", "today.bin"), 10, 0);
            string locked = Put(Path.Combine(t, "locked.tmp"), 700, 30);
            foreach (var d in new[] { "olddir\\sub", "olddir", "active" }) Age(Path.Combine(t, d), 30);

            // 掛接點指向外面的資料夾，裡面的檔案不能被刪
            string outside = Put(Path.Combine(_root, "outside", "keep.txt"), 100, 90);
            string link = Path.Combine(t, "olddir", "link");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + Path.GetDirectoryName(outside) + "\"") { UseShellExecute = false, RedirectStandardOutput = true })) p.WaitForExit();
            Check("已建立測試用掛接點", Directory.Exists(link) && File.Exists(Path.Combine(link, "keep.txt")));
            Age(Path.Combine(t, "olddir"), 30);

            var cleaner = new Cleaner(env);
            var plan = cleaner.Scan(Target("temp"), 7, CancellationToken.None);
            Check("掃描只列出舊檔案", plan.Items == 4 && plan.Bytes == 4200);
            Check("掃描不會刪除檔案", File.Exists(oldFile) && File.Exists(oldInDir));

            var log = new StringWriter();
            CleanResult r;
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                r = cleaner.Clean(Target("temp"), 7, log, CancellationToken.None);
            Check("舊檔案與唯讀檔已刪除", !File.Exists(oldFile) && !File.Exists(oldInDir) && !File.Exists(readOnly));
            Check("使用中的檔案保留並計入略過", File.Exists(locked) && r.Skipped == 1);
            Check("近期檔案保留", File.Exists(newFile));
            Check("含有近期檔案的資料夾整個保留", File.Exists(mixedOld));
            Check("掛接點外面的檔案沒有被刪", File.Exists(outside));
            Check("空資料夾已移除", !Directory.Exists(Path.Combine(t, "olddir", "sub")));
            Check("回報的釋放空間正確", r.FreedBytes == 3500 && r.Deleted == 3);
            Check("清理紀錄包含刪除的檔案", log.ToString().Contains(oldFile) && log.ToString().Contains("略過"));
            Directory.Delete(link);

            // 執行中的程式會解壓縮一堆舊檔案，其中只有一兩個是開啟狀態
            string data = Put(Path.Combine(t, "_MEI1", "data.pem"), 100, 30), dll = Put(Path.Combine(t, "_MEI1", "lib.dll"), 100, 30);
            string ro = Put(Path.Combine(t, "clone", "pack.idx"), 100, 30);
            File.SetAttributes(ro, FileAttributes.ReadOnly);
            Age(Path.Combine(t, "_MEI1"), 30); Age(Path.Combine(t, "clone"), 30);
            using (new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                cleaner.Clean(Target("temp"), 7, TextWriter.Null, CancellationToken.None);
            Check("資料夾裡有開啟中的檔案時整個保留", File.Exists(data) && File.Exists(dll));
            Check("唯讀檔不會被誤認為使用中", !File.Exists(ro));
            cleaner.Clean(Target("temp"), 7, TextWriter.Null, CancellationToken.None);
            Check("程式關閉後就能清理", !File.Exists(data) && !File.Exists(dll));
        }

        private static void Logging()
        {
            string folder = Path.Combine(_root, "log"), path = Path.Combine(folder, "a.log");
            Put(folder, 1, 0);      // 資料夾的位置被檔案佔住，等於無法建立紀錄
            var log = new CleanLog(path);
            log.WriteLine("一");
            Check("紀錄寫不進去時不會出錯", !log.Complete);
            File.Delete(folder);
            for (int i = 0; i < 200; i++) log.WriteLine("二");
            Check("可以寫入後會補寫先前的紀錄", log.Complete && ReadShared(path).StartsWith("一\r\n二\r\n"));
            log.WriteLine("三");
            Check("每一行立即寫入，不用等關閉", ReadShared(path).EndsWith("二\r\n三\r\n"));
            log.Dispose();
        }

        private static string ReadShared(string path)
        {
            using (var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), System.Text.Encoding.UTF8)) return r.ReadToEnd();
        }

        private static void CleanBrowser()
        {
            var running = new HashSet<string>();
            var env = Env("browser", running, new RecycleInfo { Bytes = 5000, Items = 2 });
            string ud = Path.Combine(env.LocalAppData, @"Google\Chrome\User Data");
            string cache = Put(Path.Combine(ud, @"Default\Cache\Cache_Data\f_1"), 1000, 0);
            string cache2 = Put(Path.Combine(ud, @"Profile 1\Code Cache\js\x"), 1000, 0);
            var keep = new[] { @"Default\Network\Cookies", @"Default\History", @"Default\Login Data", @"Default\Bookmarks", @"Local State" }
                .Select(delegate(string n) { return Put(Path.Combine(ud, n), 100, 100); }).ToList();
            var cleaner = new Cleaner(env);

            running.Add("chrome");
            var plan = cleaner.Scan(Target("chrome"), 7, CancellationToken.None);
            var blocked = cleaner.Clean(Target("chrome"), 7, TextWriter.Null, CancellationToken.None);
            Check("瀏覽器執行中時不清理", plan.BlockedReason != null && blocked.Deleted == 0 && File.Exists(cache));
            running.Clear();
            var r = cleaner.Clean(Target("chrome"), 7, TextWriter.Null, CancellationToken.None);
            Check("關閉後可清理所有設定檔的快取", r.Deleted == 2 && !File.Exists(cache) && !File.Exists(cache2));
            Check("Cookie、密碼、書籤、紀錄都保留", keep.All(File.Exists));
            Check("沒有安裝的瀏覽器不顯示", !cleaner.IsPresent(Target("firefox")) && cleaner.IsPresent(Target("chrome")));

            var bin = cleaner.Clean(Target("recycle"), 7, TextWriter.Null, CancellationToken.None);
            Check("資源回收筒回報釋放量", bin.FreedBytes == 5000 && bin.Deleted == 2);
            Check("資源回收筒、著色器、開發快取預設不勾選", !Target("recycle").Recommended && !Target("shader").Recommended && !Target("dev").Recommended);

            var cats = Cleaner.Targets().Select(delegate(CleanTarget t) { return t.Category; }).ToList();
            Check("每一項都有分類", cats.All(delegate(string c) { return !string.IsNullOrEmpty(c); }));
            var item = new CleanItemVm(Target("temp"));
            var group = new CleanGroupVm("x", new List<CleanItemVm> { item, new CleanItemVm(Target("reports")) });
            Check("分類可整組取消", group.IsChecked == true && Set(group, false) && !item.Selected);
            item.Selected = true;
            Check("部分勾選時顯示為部分狀態", group.IsChecked == null);
        }

        private static bool Set(CleanGroupVm g, bool v) { g.IsChecked = v; return g.IsChecked == v; }

        private static void CleanSafety()
        {
            var env = Env("safe", new HashSet<string>(), new RecycleInfo());
            var c = new Cleaner(env);
            Check("拒絕磁碟根目錄", !c.IsSafeRoot(@"C:\"));
            Check("拒絕 Windows 資料夾", !c.IsSafeRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) && !c.IsSafeRoot(@"C:\Windows\Temp"));
            Check("拒絕使用者資料夾", !c.IsSafeRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            Check("拒絕網路路徑", !c.IsSafeRoot(@"\\server\share\Temp"));
            Check("拒絕用 .. 跳出", !c.IsSafeRoot(Path.Combine(env.LocalAppData, @"..\..\Documents")));
            Check("接受自訂暫存資料夾", c.IsSafeRoot(@"D:\Temp"));
            env.EnvTemp = Path.Combine(_root, "safe");
            string victim = Put(Path.Combine(env.EnvTemp, "photo.jpg"), 10, 100);
            c.Clean(Target("temp"), 1, TextWriter.Null, CancellationToken.None);
            Check("TEMP 變數指向一般資料夾時不清理", File.Exists(victim));
        }

        private static void CleanUpdates()
        {
            var running = new HashSet<string>();
            var env = Env("wu", running, new RecycleInfo());
            var cleaner = new Cleaner(env);
            var target = Target("winupdate");
            Check("沒有下載暫存資料夾時不顯示", !cleaner.IsPresent(target));

            string sd = Path.Combine(_root, "wu", "SoftwareDistribution");
            string cab = Put(Path.Combine(sd, @"Download\abc\a.cab"), 1000, 0), locked = Put(Path.Combine(sd, @"Download\b.cab"), 500, 40);
            string history = Put(Path.Combine(sd, @"DataStore\DataStore.edb"), 100, 40);
            env.UpdateDownload = sd;
            Check("只接受 SoftwareDistribution 裡的 Download", !cleaner.IsPresent(target) && !Cleaner.IsUpdateRoot(@"C:\Windows\System32") && !Cleaner.IsUpdateRoot(@"C:\Windows\SoftwareDistribution\Download\.."));
            env.UpdateDownload = Path.Combine(sd, "Download");
            bool pending = false;
            int calls = 0;
            Func<string> work = delegate { File.Delete(cab); return null; };
            env.UpdateRestartPending = delegate { return pending; };
            env.EmptyUpdateDownload = delegate { calls++; return work(); };

            var plan = cleaner.Scan(target, 7, CancellationToken.None);
            Check("不論日期都列出，只算 Download 的內容", cleaner.IsPresent(target) && plan.Items == 2 && plan.Bytes == 1500 && plan.BlockedReason == null);
            Check("預設不勾選", !target.Recommended);

            running.Add("TiWorker");
            Check("正在安裝更新時不清理", cleaner.Clean(target, 7, TextWriter.Null, CancellationToken.None).Message != null && calls == 0);
            running.Clear();
            pending = true;
            Check("等待重新開機時不清理", cleaner.Clean(target, 7, TextWriter.Null, CancellationToken.None).Message.Contains("重新開機") && calls == 0);
            pending = false;

            var log = new StringWriter();
            work = delegate { throw new UserException("停不下來"); };
            Check("服務停不下來時回報原因並寫入紀錄", Throws(delegate { cleaner.Clean(target, 7, log, CancellationToken.None); }) == "停不下來" && log.ToString().Contains("停不下來") && File.Exists(cab));

            work = delegate { File.Delete(cab); return "沒有恢復"; };
            var r = cleaner.Clean(target, 7, log, CancellationToken.None);
            Check("依實際刪除的檔案回報", r.Deleted == 1 && r.FreedBytes == 1000 && r.Skipped == 1 && r.Message == "沒有恢復" && log.ToString().Contains("略過（使用中）\t" + locked));
            File.Delete(locked);
            calls = 0;
            cleaner.Clean(target, 7, TextWriter.Null, CancellationToken.None);
            Check("沒有檔案時不要求授權", calls == 0);
            Check("更新紀錄保留", File.Exists(history));
        }

        /// <summary>用假的 net 與 sc 執行真正的指令。假服務是否執行中，由資料夾裡有沒有「名稱.run」檔案表示。</summary>
        private static void UpdateServices()
        {
            string b = Path.Combine(_root, "svc"), dl = Path.Combine(b, @"SoftwareDistribution\Download"), net = Path.Combine(b, "net.cmd"), sc = Path.Combine(b, "sc.cmd");
            string outside = Put(Path.Combine(_root, "svc-outside", "keep.txt"), 10, 0);
            Directory.CreateDirectory(b);
            File.WriteAllText(net, "@echo off\r\n" +
                "if exist \"%~dp0SoftwareDistribution\\Download\\a.cab\" (echo %1 %2 file>>\"%~dp0calls.txt\") else (echo %1 %2 empty>>\"%~dp0calls.txt\")\r\n" +
                "if %1==stop if not exist \"%~dp0%2.stuck\" del \"%~dp0%2.run\"\r\n" +
                "if %1==start if not exist \"%~dp0%2.dead\" echo x>\"%~dp0%2.run\"\r\n");
            File.WriteAllText(sc, "@if exist \"%~dp0%2.run\" (echo STATE : 4 RUNNING) else (echo STATE : 1 STOPPED)\r\n");
            var services = new[] { new UpdateService("One", "甲"), new UpdateService("Two", "乙"), new UpdateService("Three", "丙") };
            Func<string, bool> has = delegate(string n) { return File.Exists(Path.Combine(b, n)); };
            Func<string, string, string, int> run = delegate(string runTool, string scTool, string marks)
            {
                foreach (var f in Directory.GetFiles(b).Where(delegate(string x) { return !x.EndsWith(".cmd"); })) File.Delete(f);
                foreach (var m in marks.Split(' ')) File.WriteAllText(Path.Combine(b, m), "");
                // 上一輪如果沒有刪除，唯讀檔會留著，要先解除才能重新建立。
                string stale = Path.Combine(dl, @"Install\sub\ro.exe");
                if (File.Exists(stale)) File.SetAttributes(stale, FileAttributes.Normal);
                Put(Path.Combine(dl, "a.cab"), 100, 0);
                string hidden = Path.GetDirectoryName(Put(Path.Combine(dl, @"Install\sub\ro.exe"), 100, 0));
                File.SetAttributes(Path.Combine(hidden, "ro.exe"), FileAttributes.ReadOnly);
                File.SetAttributes(hidden, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
                using (var p = Process.Start(new ProcessStartInfo(Launcher.System32("cmd.exe"), UpdateCache.Arguments(dl, services, runTool, scTool)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
                {
                    p.ErrorDataReceived += delegate { };
                    p.BeginErrorReadLine();
                    p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    return p.ExitCode;
                }
            };
            Func<int> left = delegate { return Directory.GetFileSystemEntries(dl).Length; };

            int code = run(net, sc, "One.run Three.run");
            string calls = string.Join(",", File.ReadAllLines(Path.Combine(b, "calls.txt")));
            Check("停止後才刪除，刪完才依相反順序恢復", code == 0 && calls == "stop One file,stop Three file,start Three empty,start One empty");
            Check("內容清空，資料夾本身保留", Directory.Exists(dl) && left() == 0);
            Check("只恢復原本在執行的服務", has("One.run") && has("Three.run") && !has("Two.run"));

            code = run(net, sc, "One.run Two.run Two.stuck");
            string why = Throws(delegate { UpdateCache.Explain(code, services); });
            Check("有服務停不下來時完全不刪除", File.Exists(Path.Combine(dl, "a.cab")) && left() == 2);
            Check("說明是哪個服務停不下來", why != null && why.StartsWith("「乙」停不下來") && !why.Contains("甲"));
            Check("沒有刪除時，已停止的服務也會恢復", has("One.run") && has("Two.run"));

            code = run(net, sc, "One.run One.dead");
            Check("服務沒有恢復時會說明", left() == 0 && (UpdateCache.Explain(code, services) ?? "").StartsWith("「甲」沒有恢復執行"));

            // 真正的 sc.exe 查不到這些名稱，狀態不明就不能刪。
            code = run(Launcher.System32("net.exe"), Launcher.System32("sc.exe"), "x");
            Check("讀不到服務狀態時不刪除", left() == 2 && Throws(delegate { UpdateCache.Explain(code, services); }) != null);

            run(net, sc, "One.run");
            Directory.CreateDirectory(Path.Combine(dl, "sub"));
            string link = Path.Combine(dl, @"sub\link");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + Path.GetDirectoryName(outside) + "\"") { UseShellExecute = false, RedirectStandardOutput = true })) p.WaitForExit();
            bool linked = File.Exists(Path.Combine(link, "keep.txt"));
            run(net, sc, "One.run");
            Check("連結外面的檔案沒有被刪", linked && left() == 0 && File.Exists(outside));

            Check("不明的結束代碼視為失敗", Throws(delegate { UpdateCache.Explain(-1073741510, services); }) != null && Throws(delegate { UpdateCache.Explain(1 << 5, services); }) != null);
            Check("四個更新服務都會停止", UpdateCache.Services.Select(delegate(UpdateService s) { return s.Id; }).SequenceEqual(new[] { "UsoSvc", "wuauserv", "bits", "DoSvc" }));
            Check("真正的位置是 Windows 的 Download", Cleaner.IsUpdateRoot(UpdateCache.Folder) && SafeFs.IsUnder(UpdateCache.Folder, Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        }

        private static RegistryTweak Reg()
        {
            return new RegistryTweak
            {
                Id = "t", Name = "t",
                Values = new[] { new RegValue { Path = TestKey + @"\A", Name = "One", Value = 1 }, new RegValue { Path = TestKey + @"\B", Name = "Two", Value = 0 } }
            };
        }

        private static object Val(string sub, string name)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(TestKey + sub)) return k == null ? null : k.GetValue(name);
        }

        private static void SetVal(string sub, string name, object v)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(TestKey + sub)) k.SetValue(name, v);
        }

        private static void RegistryTweaks()
        {
            string file = Path.Combine(_root, "backup1.json");
            var m = new TweakManager(new BackupStore(file));
            var t = Reg();
            SetVal(@"\A", "One", 7);
            m.Apply(t);
            Check("套用後生效", t.GetState().On && (int)Val(@"\A", "One") == 1 && (int)Val(@"\B", "Two") == 0);
            SetVal(@"\A", "One", 5);
            m.Apply(t);
            m.Restore(t);
            Check("還原到最初的值，不是中途的值", (int)Val(@"\A", "One") == 7);
            Check("原本不存在的值還原後會移除", Val(@"\B", "Two") == null);
            Check("還原後紀錄已清除", !m.CanRestore(t));

            var w = new WindowedGameTweak { Id = "w", Name = "w", Path = TestKey + @"\Gpu" };
            SetVal(@"\Gpu", "DirectXUserGlobalSettings", "VRROptimizeEnable=0;SwapEffectUpgradeEnable=0;");
            m.Apply(w);
            Check("只改自己的項目，保留其他設定", (string)Val(@"\Gpu", "DirectXUserGlobalSettings") == "VRROptimizeEnable=0;SwapEffectUpgradeEnable=1;");
            m.Restore(w);
            Check("分號設定可還原", WindowedGameTweak.GetToken((string)Val(@"\Gpu", "DirectXUserGlobalSettings"), "SwapEffectUpgradeEnable") == "0");
            using (var k = Registry.CurrentUser.OpenSubKey(TestKey + @"\Gpu", true)) k.DeleteValue("DirectXUserGlobalSettings");
            m.Apply(w); m.Restore(w);
            Check("原本沒有設定時還原後移除", Val(@"\Gpu", "DirectXUserGlobalSettings") == null);

            File.WriteAllText(file, "{ broken");
            SetVal(@"\A", "One", 7);
            Check("紀錄檔損毀時拒絕變更", Throws(delegate { m.Apply(t); }) != null && (int)Val(@"\A", "One") == 7);
            Check("損毀的紀錄檔不會被覆蓋", File.ReadAllText(file) == "{ broken");
            SetVal(@"\A", "One", "text");
            Check("格式不符時拒絕變更", Throws(delegate { new TweakManager(new BackupStore(Path.Combine(_root, "b2.json"))).Apply(t); }) != null && (string)Val(@"\A", "One") == "text");
        }

        private class StubbornTweak : Tweak
        {
            public int Value = 3;
            public bool Fail;
            public override TweakState GetState() { return new TweakState { On = false }; }
            public override Dictionary<string, string> Capture() { return new Dictionary<string, string> { { "v", Value.ToString() } }; }
            public override void Apply() { Value = 9; if (Fail) throw new UserException("中途失敗"); }
            public override void Restore(Dictionary<string, string> s) { Value = int.Parse(s["v"]); }
        }

        private static void Rollback()
        {
            foreach (bool fail in new[] { false, true })
            {
                var m = new TweakManager(new BackupStore(Path.Combine(_root, "rb" + fail + ".json")));
                var t = new StubbornTweak { Id = "s", Name = "s", Fail = fail };
                string msg = Throws(delegate { m.Apply(t); });
                Check((fail ? "套用中途失敗" : "套用後沒有生效") + "會自動復原", msg != null && t.Value == 3 && !m.CanRestore(t));
            }
        }

        private class FakePower : IPowerApi
        {
            public Dictionary<Guid, string> Names = new Dictionary<Guid, string>();
            public List<Guid> Visible = new List<Guid>();
            public Guid Current;
            public List<Guid> List() { return Visible; }
            public Guid Active() { return Current; }
            public void SetActive(Guid g) { Current = g; }
            public string NameOf(Guid g) { string n; return Names.TryGetValue(g, out n) ? n : ""; }
        }

        private static void Power()
        {
            var custom = Guid.NewGuid();
            var api = new FakePower { Current = PowerTweak.Balanced, Visible = { PowerTweak.Balanced, PowerTweak.High, custom } };
            api.Names[PowerTweak.Balanced] = "平衡"; api.Names[PowerTweak.High] = "高效能"; api.Names[PowerTweak.Ultimate] = "終極效能"; api.Names[custom] = "終極效能";
            var t = new PowerTweak(api) { Id = "p", Name = "p" };
            var m = new TweakManager(new BackupStore(Path.Combine(_root, "pw.json")));
            m.Apply(t);
            Check("優先選擇終極效能（含複製出來的計畫）", api.Current == custom);
            m.Restore(t);
            Check("還原到原本的計畫", api.Current == PowerTweak.Balanced);
            m.Apply(t);
            api.Visible.Remove(PowerTweak.Balanced); api.Visible.Add(PowerTweak.Balanced);
            api.Visible.Remove(custom);
            m.Restore(t);
            api.Visible = new List<Guid> { PowerTweak.Balanced };
            Check("沒有高效能計畫時標示不支援", !t.GetState().Supported && Throws(delegate { m.Apply(t); }) != null);
        }

        private static void UpdatePolicy()
        {
            Check("沒有設定時顯示會自動更新", !UpdateNotifyTweak.Evaluate("Enterprise", null, null).On && UpdateNotifyTweak.Evaluate("Enterprise", null, null).Supported);
            Check("設為 2 時視為已套用", UpdateNotifyTweak.Evaluate("Professional", "2", null).On);
            Check("其他原則值不算已套用", !UpdateNotifyTweak.Evaluate("Professional", "4", "0").On);
            Check("家用版不支援", !UpdateNotifyTweak.Evaluate("Core", null, null).Supported && !UpdateNotifyTweak.Evaluate("CoreSingleLanguage", null, null).Supported);
            Check("已被完全關閉時不做變更", !UpdateNotifyTweak.Evaluate("Professional", null, "1").Supported);
            var t = TweakManager.All().Single(delegate(Tweak x) { return x.Id == "update-notify"; });
            Check("需要系統管理員授權且不列為建議", t.NeedsAdmin && !t.Recommended);
        }

        private static void StartupItems()
        {
            string b = TestKey + @"\CV";
            using (var k = Registry.CurrentUser.CreateSubKey(b + @"\Run")) { k.SetValue("App One", "\"C:\\x y\\a.exe\" -min"); k.SetValue("Two", "C:\\b.exe"); }
            var m = new StartupManager(b, false);
            Check("沒有紀錄時視為啟用", m.List().Count == 2 && m.List().All(delegate(StartupEntry e) { return e.Enabled; }));
            var one = m.List().Single(delegate(StartupEntry e) { return e.Name == "App One"; });
            m.SetEnabled(one, false);
            var data = (byte[])Val(@"\CV\Explorer\StartupApproved\Run", "App One");
            Check("停用格式與工作管理員相同", data.Length == 12 && data[0] == 3 && Math.Abs((DateTime.FromFileTimeUtc(BitConverter.ToInt64(data, 4)) - DateTime.UtcNow).TotalMinutes) < 1);
            Check("停用後讀回為停用，項目仍在", !m.List().Single(delegate(StartupEntry e) { return e.Name == "App One"; }).Enabled && Val(@"\CV\Run", "App One") != null);
            m.SetEnabled(one, true);
            Check("可以重新啟用", m.List().All(delegate(StartupEntry e) { return e.Enabled; }));
            Check("安全性元件不能停用", Throws(delegate { m.SetEnabled(new StartupEntry { Name = "SecurityHealth", Protected = true }, false); }) != null);
            Check("名稱含引號時拒絕提權執行", Throws(delegate { Launcher.Quote("a\" /v b"); }) != null);
            Check("結尾反斜線正確跳脫", Launcher.Quote(@"C:\a\") == "\"C:\\a\\\\\"");
        }

        private static void Scanning()
        {
            string d = Path.Combine(_root, "scan");
            string a = Put(Path.Combine(d, "a.bin"), 200000, 10), b2 = Put(Path.Combine(d, "sub", "b.bin"), 200000, 5);
            string diff = Put(Path.Combine(d, "diff.bin"), 200000, 5);
            var bytes = File.ReadAllBytes(diff); bytes[199999] ^= 1; File.WriteAllBytes(diff, bytes);
            Put(Path.Combine(d, "small.txt"), 10, 5);
            string hard = Path.Combine(d, "hard.bin");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /H \"" + hard + "\" \"" + a + "\"") { UseShellExecute = false, RedirectStandardOutput = true })) p.WaitForExit();
            Check("已建立測試用硬連結", File.Exists(hard));
            Action<string> none = delegate { };

            var large = FileScan.Large(d, 1000, 2, CancellationToken.None, none);
            Check("大型檔案遵守大小與數量限制", large.Count == 2 && large.All(delegate(FoundFile f) { return f.Size == 200000; }));
            var dup = FileScan.Duplicates(d, 1, CancellationToken.None, none);
            Check("只列出內容完全相同的檔案", dup.Count == 2 && dup.All(delegate(FoundFile f) { return f.Path != diff && f.Group == 1; }));
            Check("硬連結不算重複", !(dup.Any(delegate(FoundFile f) { return f.Path == a; }) && dup.Any(delegate(FoundFile f) { return f.Path == hard; })));
            foreach (var x in new[] { "a", "b" }) Put(Path.Combine(d, ".nuget", x, "same.dll"), 70000, 3);
            Check("程式管理的隱藏資料夾不算重複", FileScan.Duplicates(d, 1, CancellationToken.None, none).Count == 2);
            Directory.Delete(Path.Combine(d, ".nuget"), true);
            Put(Path.Combine(d, "Recovery", "saved.mp4"), 900000, 3);
            Func<bool> listed = delegate { return FileScan.Large(d, 800000, 9, CancellationToken.None, none).Count == 1; };
            Check("使用者自己的 Recovery 資料夾會列出", listed());
            var recovery = new DirectoryInfo(Path.Combine(d, "Recovery")) { Attributes = FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System };
            Check("系統的 Recovery 資料夾會略過", !listed());
            recovery.Attributes = FileAttributes.Directory;
            recovery.Delete(true);
            Check("最舊的排在前面", dup[0].ModifiedUtc <= dup[1].ModifiedUtc);
            Func<string, RecycleLimit> free = delegate { return new RecycleLimit(); }, small = delegate { return new RecycleLimit { MaxBytes = 100000 }; }, off = delegate { return new RecycleLimit { Disabled = true }; };
            var one = dup.Skip(1).ToList();
            Check("不允許整組全刪", FileScan.WhyNotRecycle(dup, dup, free) != null);
            Check("保留一份時允許", FileScan.WhyNotRecycle(one, dup, free) == null);
            Check("程式資料夾的檔案不允許", FileScan.WhyNotRecycle(new[] { new FoundFile { Path = @"C:\Program Files\x\big.dll", ProgramFile = true } }, new FoundFile[0], free) != null);
            Check("網路路徑顯示原因而不是出錯", (FileScan.WhyNotRecycle(new[] { new FoundFile { Path = @"\\server\share\a.zip" } }, new FoundFile[0], free) ?? "").Contains("不是本機硬碟"));
            Check("超過回收筒上限或已停用回收筒時不處理", FileScan.WhyNotRecycle(one, dup, small) != null && FileScan.WhyNotRecycle(one, dup, off) != null);
            Func<string, RecycleLimit> tight = delegate { return new RecycleLimit { MaxBytes = 300000 }; };
            Check("回收筒快滿時會提醒", FileScan.RecycleWarning(one, tight, delegate { return 200000; }) != "" && FileScan.RecycleWarning(one, tight, delegate { return 0; }) == "" && FileScan.RecycleWarning(one, free, delegate { return 200000; }) == "");
            Check("保留的那一份還在時才移走其他份", FileScan.HasKeptCopy(dup[1], new[] { dup[0] }) && !FileScan.HasKeptCopy(dup[1], new FoundFile[0]));
            File.AppendAllText(dup[1].Path, "x");
            Check("掃描後有變動的檔案會被發現", FileScan.Unchanged(dup[0]) && !FileScan.Unchanged(dup[1]));
            Check("保留的那一份有變動時不移走其他份", !FileScan.HasKeptCopy(dup[0], new[] { dup[1] }));
            var cts = new CancellationTokenSource(); cts.Cancel();
            bool stopped = false;
            try { FileScan.Large(d, 1, 10, cts.Token, none); } catch (OperationCanceledException) { stopped = true; }
            Check("可以中途停止", stopped);
        }

        private static void Parsing()
        {
            Func<string, bool> ex = delegate(string p) { return p == @"C:\Program Files\App\un.exe"; };
            var q = CommandLine.Split("\"C:\\Program Files\\App\\un.exe\" /S", ex);
            Check("解析有引號的指令", q.Item1 == @"C:\Program Files\App\un.exe" && q.Item2 == "/S");
            var u = CommandLine.Split(@"C:\Program Files\App\un.exe /S /x", ex);
            Check("解析沒有引號但有空格的路徑", u.Item1 == @"C:\Program Files\App\un.exe" && u.Item2 == "/S /x");
            var msi = Software.UninstallCommand("{11111111-2222-3333-4444-555555555555}", "MsiExec.exe /I{11111111-2222-3333-4444-555555555555}", true, ex);
            Check("MSI 使用移除模式", msi.Item1.EndsWith("msiexec.exe") && msi.Item2 == "/X{11111111-2222-3333-4444-555555555555}");
            Check("日期格式", Software.Date("20260102") == "2026-01-02" && Software.Date("abc") == "");
            Check("容量格式", Format.Bytes(0) == "0 B" && Format.Bytes(1536) == "1.5 KB" && Format.Bytes(5L << 30) == "5.0 GB");
            Check("硬體名稱縮短", Hardware.Shorten("Intel(R) Core(TM) i5-9400F CPU @ 2.90GHz") == "Core i5-9400F");
        }

        private static void Advices()
        {
            var s = new Snapshot { DiskName = "C:", DiskTotal = 1000, DiskFree = 100, MemoryTotal = 100, MemoryUsed = 90 };
            s.Gpu.Temperature = 88;
            var hw = new HardwareReport { MemoryModules = 1, GpuDriverDate = new DateTime(2024, 1, 1) };
            hw.UnhealthyDisks.Add("X");
            var list = Advisor.Build(s, hw, new[] { "遊戲模式" }, 12, new DateTime(2026, 1, 1));
            Check("各種狀況都有對應建議", list.Count == 8 && list.Count(delegate(Advice a) { return a.Important; }) == 4);
            var ok = Advisor.Build(new Snapshot { DiskTotal = 100, DiskFree = 50, MemoryTotal = 100, MemoryUsed = 40 }, new HardwareReport { MemoryModules = 2 }, new string[0], 3, DateTime.Now);
            Check("正常時沒有多餘建議", ok.Count == 0);
        }

        private static void RealReads()
        {
            using (var sampler = new Sampler())
            {
                Thread.Sleep(1200);
                var s = sampler.Read();
                Console.WriteLine("        CPU " + s.CpuLoad.ToString("0") + "% " + (s.CpuGhz ?? 0).ToString("0.00") + " GHz；GPU " + s.Gpu.Name + " " + s.Gpu.Load + "% " + s.Gpu.Temperature + "°C " + s.Gpu.ClockMhz + "MHz " + s.Gpu.PowerWatts + "W");
                Check("CPU 使用率合理", s.CpuLoad >= 0 && s.CpuLoad <= 100 && s.CpuGhz > 0.3 && s.CpuGhz < 8);
                Check("記憶體與磁碟合理", s.MemoryUsed > 0 && s.MemoryUsed < s.MemoryTotal && s.DiskFree < s.DiskTotal);
                Check("程式清單可讀取", s.Processes.Count > 20 && s.Processes.Any(delegate(ProcessGroup p) { return p.Name == "explorer" && !p.CanEnd; }));
                double sum = s.Processes.Sum(delegate(ProcessGroup p) { return p.Cpu; });
                Check("各程式 CPU 加總與總使用率相符", Math.Abs(sum - s.CpuLoad) < 25);
            }
            foreach (var t in TweakManager.All())
            {
                var st = t.GetState();
                Console.WriteLine("        " + t.Name + "：" + st.Detail);
            }
            Check("所有效能項目可讀取", true);
            Check("找得到目前電源計畫名稱", new WindowsPower().NameOf(new WindowsPower().Active()) != "");
            Check("開機啟動清單可讀取", new StartupManager().List().Count > 0);
            Check("軟體清單可讀取", Software.List().Count > 0);
            var hw = Hardware.Read();
            Check("硬體資訊可讀取", hw.Summary != "" && hw.MemoryModules > 0 && hw.Items.Count > 10);
        }

        // ---------- 畫面 ----------
        private class FakeDialogs : IDialogs
        {
            public readonly List<string> Messages = new List<string>();
            public bool Answer = true;
            public bool Confirm(string message, string yes) { Messages.Add(message); return Answer; }
            public void Show(string message) { Messages.Add(message); }
            public string PickFolder() { return null; }
            public IntPtr Handle { get { return IntPtr.Zero; } }
            public void Copy(string text) { Messages.Add(text); }
        }

        private class BindingErrors : TraceListener
        {
            public readonly List<string> Lines = new List<string>();
            public override void Write(string message) { }
            public override void WriteLine(string message) { Lines.Add(message); }
        }

        private static void Pump(Func<bool> until, int timeoutMs)
        {
            var clock = Stopwatch.StartNew();
            while (!until() && clock.ElapsedMilliseconds < timeoutMs)
            {
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, delegate { frame.Continue = false; }, Dispatcher.CurrentDispatcher);
                Dispatcher.PushFrame(frame);
                timer.Stop();
            }
        }

        private static void Shoot(Window w, string name)
        {
            Pump(delegate { return false; }, 300);
            var content = (FrameworkElement)w.Content;
            var bmp = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var area = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
                dc.DrawRectangle(w.Background, null, area);
                dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, area);
            }
            bmp.Render(visual);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var f = File.Create(Path.Combine(_root, name + ".png"))) enc.Save(f);
        }

        private static void Screens()
        {
            var errors = new BindingErrors();
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Listeners.Add(errors);
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;

            var recycled = new RecycleInfo { Bytes = 734003200, Items = 41 };
            var env = Env("ui", new HashSet<string> { "msedge" }, recycled);
            string tempFile = Put(Path.Combine(env.EnvTemp, "setup", "cache.bin"), 3000000, 40);
            Age(Path.Combine(env.EnvTemp, "setup"), 40);
            string cache = Put(Path.Combine(env.LocalAppData, @"Google\Chrome\User Data\Default\Cache\f"), 2000000, 1);
            Put(Path.Combine(env.LocalAppData, @"Microsoft\Edge\User Data\Default\Cache\f"), 1500000, 1);
            Put(Path.Combine(env.LocalAppData, @"CrashDumps\app.dmp"), 900000, 1);
            string shader = Put(Path.Combine(env.LocalAppData, @"NVIDIA\DXCache\a.bin"), 800000, 1);
            Put(Path.Combine(env.RoamingAppData, @"discord\Cache\a"), 700000, 1);
            Put(Path.Combine(env.LocalAppData, @"pip\cache\a"), 600000, 1);
            env.UpdateDownload = Path.Combine(_root, @"ui\SoftwareDistribution\Download");
            string update = Put(Path.Combine(env.UpdateDownload, "a.cab"), 4000000, 1);
            env.UpdateRestartPending = delegate { return false; };
            env.EmptyUpdateDownload = delegate { File.Delete(update); return null; };

            var ui = new FakeDialogs();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            MainViewModel vm = null;
            var w = MainWindowFactory.Create(delegate(Window x)
            {
                vm = new MainViewModel(ui, new Cleaner(env), new TweakManager(new BackupStore(AppPaths.Backup)), new StartupManager());
                return vm;
            });
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -5000; w.Top = 0; w.ShowInTaskbar = false; w.ShowActivated = false;
            w.Show();
            Pump(delegate { return vm.CpuText != null && vm.HardwareView != null; }, 30000);
            Pump(delegate { return vm.CpuHistory.Length >= 3; }, 15000);
            Check("監看數值有更新", vm.CpuText != null && vm.CpuHistory.Length >= 3);
            Shoot(w, "0-overview");

            vm.SelectedPage = 1;
            vm.Scan.Execute(null);
            Check("掃描可以停止，也不會擋住關閉視窗", vm.CanStop && !vm.MustFinish);
            Pump(delegate { return !vm.IsBusy; }, 10000);
            Check("工作結束後不再顯示停止", !vm.CanStop);
            Shoot(w, "1-clean");
            Check("清理頁依分類顯示", vm.CleanGroups.Select(delegate(CleanGroupVm g) { return g.Name; }).SequenceEqual(new[] { "系統暫存與錯誤報告", "Windows 更新", "瀏覽器", "通訊軟體", "顯示卡快取", "開發工具", "資源回收筒" }));

            var temp = vm.CleanGroups[0].Items[0];
            vm.Age = vm.AgeChoices[0];
            Check("改變保留天數後，暫存檔要重新掃描", temp.Plan == null && vm.CleanTotal.Contains("重新掃描"));
            vm.Age = vm.AgeChoices[2];
            vm.Scan.Execute(null);
            Pump(delegate { return !vm.IsBusy; }, 10000);
            Check("重新掃描後可以再清理", temp.Plan != null && temp.Plan.Items == 1);

            var ticked = vm.CleanGroups.SelectMany(delegate(CleanGroupVm g) { return g.Items; }).Where(delegate(CleanItemVm i) { return i.Selected; }).ToList();
            var bin = vm.CleanGroups.Last().Items[0];
            foreach (var i in ticked) i.Selected = false;
            bin.Selected = true;
            recycled.Items = 0; recycled.Bytes = 0;     // 掃描後，使用者自己清空了回收筒
            vm.Clean.Execute(null);
            Check("回收筒已經空了時，合計跟著更新", !vm.IsBusy && vm.CleanTotal == "沒有勾選任何項目。" && vm.Status.Contains("空的"));
            bin.Selected = false;
            foreach (var i in ticked) i.Selected = true;

            ui.Answer = false;
            vm.Clean.Execute(null);
            Pump(delegate { return !vm.IsBusy; }, 3000);
            Check("取消確認時不刪除", File.Exists(tempFile) && File.Exists(cache) && ui.Messages.Last().Contains("無法復原"));
            ui.Answer = true;
            vm.Clean.Execute(null);
            Pump(delegate { return !vm.IsBusy && vm.Status.StartsWith("已釋放"); }, 10000);
            Check("確認後只清理勾選的項目", !File.Exists(tempFile) && !File.Exists(cache) && File.Exists(shader) && File.Exists(update));
            Check("沒有勾選更新暫存時不提到授權", !ui.Messages.Last().Contains("系統管理員"));
            Check("執行中的瀏覽器沒有被清理", File.Exists(Path.Combine(env.LocalAppData, @"Microsoft\Edge\User Data\Default\Cache\f")));
            Check("清理結果顯示在狀態列與清理頁", vm.Status.StartsWith("已釋放 ") && vm.CleanTotal == vm.Status);
            Check("有寫入清理紀錄", Directory.GetFiles(AppPaths.Logs, "clean-*.log").Length == 1);

            Pump(delegate { return !vm.IsBusy; }, 10000);
            vm.CleanGroups[1].Items[0].Selected = true;
            vm.Clean.Execute(null);
            Pump(delegate { return !vm.IsBusy && !File.Exists(update); }, 10000);
            Check("清理更新暫存前，說明會要求授權並暫停服務", ui.Messages.Last().Contains("系統管理員授權") && ui.Messages.Last().Contains("暫停") && !File.Exists(update));

            vm.SelectedPage = 2; Shoot(w, "2-tweaks");
            vm.SelectedPage = 3; Shoot(w, "3-startup");
            vm.SelectedPage = 4; Shoot(w, "4-processes");
            vm.SelectedPage = 5;
            vm.PlaceChoices.Add(new Choice<string>("測試", Path.Combine(_root, "scan")));
            vm.Place = vm.PlaceChoices.Last();
            vm.MinSize = new Choice<long>("", 1000);
            Directory.CreateDirectory(Path.Combine(_root, "scan"));
            Put(Path.Combine(_root, "scan", "copy1.zip"), 5000, 9);
            Put(Path.Combine(_root, "scan", "copy2.zip"), 5000, 3);
            vm.Mode = vm.ModeChoices[1];
            vm.ScanFiles.Execute(null);
            Pump(delegate { return !vm.IsBusy; }, 10000);
            vm.SelectDuplicates.Execute(null);
            Check("自動勾選時每組保留一份", vm.Files.Count >= 2 && vm.Files.GroupBy(delegate(FileVm f) { return f.Group; }).All(delegate(IGrouping<int, FileVm> g) { return g.Count(delegate(FileVm f) { return !f.Selected; }) == 1; }));
            Shoot(w, "5-files");
            vm.SelectedPage = 6;
            Pump(delegate { return !vm.IsBusy && vm.Apps.Count > 0; }, 10000);
            Shoot(w, "6-software");
            vm.SelectedPage = 7; Shoot(w, "7-hardware");
            vm.SelectedPage = 8; Shoot(w, "8-maintenance");
            var fly = (Window)MainWindowFactory.Load("TrayFlyout.xaml");
            fly.DataContext = vm;
            fly.WindowStartupLocation = WindowStartupLocation.Manual;
            fly.Left = -5000; fly.Top = 0; fly.ShowActivated = false;
            fly.Show();
            Shoot(fly, "10-tray-flyout");
            Check("工作列卡片可載入，有開啟主視窗的按鈕", fly.FindName("Open") != null && vm.TopProcessText != null);
            fly.Close();
            vm.SelectedPage = 0; w.Width = 900; w.Height = 600; Shoot(w, "9-small-overview");
            vm.SelectedPage = 2; Shoot(w, "9-small-tweaks");
            Check("沒有資料繫結錯誤", errors.Lines.Count == 0);
            foreach (var l in errors.Lines.Distinct().Take(10)) Console.WriteLine("        " + l);
            var dialog = (Window)MainWindowFactory.Load("ConfirmDialog.xaml");
            Check("確認視窗可載入，預設按鈕為取消", dialog.FindName("Yes") != null && !((System.Windows.Controls.Button)dialog.FindName("Yes")).IsDefault);
            w.Close();
        }
    }
}
