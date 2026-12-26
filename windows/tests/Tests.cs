using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PCBooster
{
    /// <summary>
    /// 測試只會動到自己建立的資料夾，以及 HKCU\Software\PCBoosterTest 機碼。
    /// 不會套用真實的系統設定、不會清空真實的資源回收筒，也不會要求系統管理員權限。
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
            // 每一組各用自己的資料夾與機碼，可以同時執行：core 是邏輯，reads 讀取系統，ui 是畫面操作，look 是外觀，small 是最小視窗的版面。
            string part = args[1];
            _root = Path.Combine(Path.GetFullPath(args[0]), part);
            TestKey = @"Software\PCBoosterTest-" + part;
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
            Directory.CreateDirectory(_root);
            AppPaths.DataRoot = Path.Combine(_root, "data");
            Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);
            WindowTheme.ForcedPalette = "Light";
            try
            {
                if (part == "core")
                {
                    Run("清理：暫存檔", CleanTemp);
                    Run("清理：清理紀錄", Logging);
                    Run("清理：瀏覽器與分類", CleanBrowser);
                    Run("清理：安全檢查", CleanSafety);
                    Run("效能：登錄設定", RegistryTweaks);
                    Run("效能：失敗時復原", Rollback);
                    Run("效能：電源計畫", Power);
                    Run("開機啟動", StartupItems);
                    Run("檔案分析", Scanning);
                    Run("軟體與指令解析", Parsing);
                    Run("建議", Advices);
                }
                else if (part == "reads") Run("讀取真實系統（唯讀）", RealReads);
                else if (part == "ui") Run("畫面", Screens);
                else if (part == "small") Run("外觀：最小視窗", delegate { Looks(true); });
                else
                {
                    Run("外觀：顏色", Palettes);
                    Run("外觀：動畫", Motion);
                    Run("外觀：深色模式與版面", delegate { Looks(false); });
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
                // 取樣期間才啟動又結束的程式只算進總使用率，不會出現在清單裡，所以遇到這種時段就換下一段再比。
                var seen = new List<string>();
                bool match = false;
                for (var x = s; !match && seen.Count < 6; x = match ? x : sampler.Read())
                {
                    double sum = x.Processes.Sum(delegate(ProcessGroup p) { return p.Cpu; });
                    seen.Add(sum.ToString("0") + "/" + x.CpuLoad.ToString("0"));
                    match = Math.Abs(sum - x.CpuLoad) < 25;
                    if (!match) Thread.Sleep(1000);
                }
                Check("各程式 CPU 加總與總使用率相符（" + string.Join("，", seen.ToArray()) + "）", match);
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

        private static void Shoot(Window w, string name) { Shoot(w, name, 1); }

        private static void Shoot(Window w, string name, double scale)
        {
            Pump(delegate { return false; }, 300);
            var content = (FrameworkElement)w.Content;
            var bmp = new RenderTargetBitmap((int)(content.ActualWidth * scale), (int)(content.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var area = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
                dc.DrawRectangle(w.Background, null, area);
                dc.DrawRectangle(new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area }, null, area);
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
            Check("清理頁依分類顯示", vm.CleanGroups.Select(delegate(CleanGroupVm g) { return g.Name; }).SequenceEqual(new[] { "系統暫存與錯誤報告", "瀏覽器", "通訊軟體", "顯示卡快取", "開發工具", "資源回收筒" }));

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
            Check("確認後只清理勾選的項目", !File.Exists(tempFile) && !File.Exists(cache) && File.Exists(shader));
            Check("執行中的瀏覽器沒有被清理", File.Exists(Path.Combine(env.LocalAppData, @"Microsoft\Edge\User Data\Default\Cache\f")));
            Check("清理結果顯示在狀態列與清理頁", vm.Status.StartsWith("已釋放 ") && vm.CleanTotal == vm.Status);
            Check("有寫入清理紀錄", Directory.GetFiles(AppPaths.Logs, "clean-*.log").Length == 1);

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
            Check("沒有資料繫結錯誤", errors.Lines.Count == 0);
            foreach (var l in errors.Lines.Distinct().Take(10)) Console.WriteLine("        " + l);
            var dialog = (Window)MainWindowFactory.Load("ConfirmDialog.xaml");
            Check("確認視窗可載入，預設按鈕為取消", dialog.FindName("Yes") != null && !((System.Windows.Controls.Button)dialog.FindName("Yes")).IsDefault);
            w.Close();
        }

        // ---------- 外觀 ----------
        private static double Luminance(Color c)
        {
            Func<byte, double> f = delegate(byte b) { double v = b / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); };
            return 0.2126 * f(c.R) + 0.7152 * f(c.G) + 0.0722 * f(c.B);
        }

        private static string LowContrast(ThemeResources r, double minimum, string backs, string inks)
        {
            var bad = from ink in inks.Split(' ') from back in backs.Split(' ')
                      let a = Luminance(r.ColorOf(ink)) let b = Luminance(r.ColorOf(back))
                      let ratio = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05)
                      where ratio < minimum select ink + " 在 " + back + " 上只有 " + ratio.ToString("0.00");
            return string.Join("，", bad.ToArray());
        }

        private static void Palettes()
        {
            var r = new ThemeResources();
            Func<string, string[]> keys = delegate(string name) { r.Use(name); return r.MergedDictionaries[1].Keys.Cast<string>().OrderBy(delegate(string k) { return k; }).ToArray(); };
            var light = keys("Light");
            Check("淺色、深色、高對比的顏色名稱相同", light.Length == 26 && light.SequenceEqual(keys("Dark")) && light.SequenceEqual(keys("Contrast").Where(delegate(string k) { return k != "Edge"; })));
            foreach (string name in new[] { "Light", "Dark" })
            {
                r.Use(name);
                string bad = string.Join("，", new[] {
                    LowContrast(r, 4.5, "Window Sidebar Card Selected Hover", "Ink Muted"), LowContrast(r, 4.5, "Fill FillHover FillPressed Raised Field", "Ink"),
                    LowContrast(r, 4.5, "AccentFill AccentHover AccentPressed", "OnAccent"), LowContrast(r, 4.5, "Card AccentSoft", "AccentText"), LowContrast(r, 4.5, "Card Window", "Good Warn"),
                    LowContrast(r, 3, "Card Window Sidebar Selected", "Focus"), LowContrast(r, 3, "Card Window Field", "FieldLine"), LowContrast(r, 3, "Card Track", "Accent"), LowContrast(r, 3, "Card Window Sidebar", "Thumb"),
                    LowContrast(r, 3, "Selected", "AccentText") }.Where(delegate(string x) { return x != ""; }).ToArray());
                Check((name == "Light" ? "淺色" : "深色") + "模式的文字與圖形對比足夠" + (bad == "" ? "" : "：" + bad), bad == "");
            }
            r.Use("Contrast");
            // 模擬使用者換了高對比佈景主題：讓 WPF 丟掉記住的系統顏色，重新套用後要拿到新的那一份。
            typeof(SystemColors).GetMethod("InvalidateCache", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null).Invoke(null, null);
            bool stale = !ReferenceEquals(r["Window"], SystemColors.WindowBrush);
            r.Use("Contrast");
            Check("高對比每次套用都重新讀取系統顏色", stale && ReferenceEquals(r["Window"], SystemColors.WindowBrush) && ReferenceEquals(r["AccentFill"], SystemColors.HighlightBrush));
        }

        private static void Motion()
        {
            var host = new Window { Left = -5000, Top = 0, Width = 300, Height = 200, ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Resources = new ThemeResources() };
            var layer = new Border { Opacity = 0 };
            host.Content = layer;
            host.Show();
            Look.ForcedAnimation = false;
            Look.SetShown(layer, true);
            Check("關閉動畫時直接顯示", layer.Opacity == 1 && !layer.HasAnimatedProperties);
            Look.SetShown(layer, false);
            Look.ForcedAnimation = true;
            Look.SetShown(layer, true);
            Check("開啟動畫時淡入", layer.HasAnimatedProperties && layer.Opacity < 1);
            Pump(delegate { return layer.Opacity == 1; }, 2000);
            Check("淡入會完成", layer.Opacity == 1);
            Look.ForcedAnimation = null;

            var text = new TextBlock { Text = "很長很長的檔案名稱.zip", Width = 60, Style = (Style)host.FindResource("Cell") };
            host.Content = text;
            Pump(delegate { return text.ActualWidth > 0; }, 2000);
            // ToolTipEventArgs 沒有公開的建構函式。Handled 是 true 時 WPF 不會顯示提示。
            var opening = typeof(ToolTipEventArgs).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).First(delegate(ConstructorInfo c) { return c.GetParameters().Length == 1; });
            Func<bool> tip = delegate
            {
                text.UpdateLayout();
                var e = (ToolTipEventArgs)opening.Invoke(new object[] { true });
                text.RaiseEvent(e);
                return !e.Handled;
            };
            bool cut = tip() && (string)text.ToolTip == text.Text;
            text.Width = 280;
            Check("只有被截斷的文字才顯示全文提示", cut && !tip());
            text.TextWrapping = TextWrapping.Wrap; text.LineHeight = 17; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            text.Width = 90; text.Height = 34;
            bool fits = !tip();
            text.Text += "\n第三行\n第四行";
            Check("兩行的狀態列放得下時不顯示提示，放不下才顯示", fits && tip());

            var list = new DataGrid { ItemsSource = Enumerable.Range(0, 500).ToList() };
            list.Columns.Add(new DataGridTextColumn { Header = "", Binding = new Binding() });
            host.Content = list;
            Pump(delegate { return Visuals<Thumb>(list).Any(delegate(Thumb t) { return t.TemplatedParent is ScrollBar && t.ActualHeight > 0; }); }, 2000);
            var thumb = Visuals<Thumb>(list).First(delegate(Thumb t) { return t.TemplatedParent is ScrollBar; });
            double slot = LayoutInformation.GetLayoutSlot(thumb).Height;
            Check("清單很長時，捲軸的滑塊仍然容易拖曳（" + slot.ToString("0") + "）", slot > 31.5 && thumb.ActualHeight <= slot + 0.5);
            host.Close();
        }

        private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : UIElement
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var element = child as UIElement;
                if (element != null && !element.IsVisible) continue;
                if (child is T) yield return (T)child;
                foreach (var x in Visuals<T>(child)) yield return x;
            }
        }

        /// <summary>從側邊欄開始一直按 Tab，應該走過這一頁的操作再回到側邊欄，中途不會停在看不出焦點的地方。</summary>
        private static void CheckTabOrder(Window w, string name)
        {
            var start = Visuals<TabItem>(w).Single(delegate(TabItem t) { return t.IsSelected; });
            start.Focus();
            var stops = new List<string>();
            var now = Keyboard.FocusedElement as FrameworkElement;
            bool sidebarOnce = true;
            for (int i = 0; i < 400 && now != null; i++)
            {
                now.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                now = Keyboard.FocusedElement as FrameworkElement;
                if (now == start) break;
                if (now is TabItem) sidebarOnce = false;
                stops.Add(now == null ? "（沒有焦點）" : now.GetType().Name);
            }
            var bad = stops.Where(delegate(string t) { return !new[] { "Button", "CheckBox", "RadioButton", "ComboBox", "TextBox", "ScrollViewer", "DataGridCell" }.Contains(t); }).Distinct().ToArray();
            Check("Tab 鍵走完 " + name + " 頁再回到側邊欄（" + stops.Count + " 站）" + (bad.Length == 0 ? "" : "：" + string.Join("，", bad)), now == start && sidebarOnce && stops.Count > 0 && bad.Length == 0);
        }

        private static void Press(Window w, Key key)
        {
            InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
            Pump(delegate { return false; }, 50);
        }

        /// <summary>鍵盤與滑鼠的操作方式要和 1.0.0 相同，不受版面改變影響。</summary>
        private static void Navigation(Window w, MainViewModel vm)
        {
            Func<int, TabItem> tab = delegate(int i) { return Visuals<TabItem>(w).ElementAt(i); };
            vm.SelectedPage = 2;
            Pump(delegate { return false; }, 100);
            tab(2).Focus();
            Press(w, Key.End);
            int end = vm.SelectedPage;
            Press(w, Key.Home);
            int home = vm.SelectedPage;
            Press(w, Key.Down);
            Check("側邊欄可以用 Home、End 和方向鍵切換頁面", end == 8 && home == 0 && vm.SelectedPage == 1 && Keyboard.FocusedElement == tab(1));

            vm.SelectedPage = 7;
            Pump(delegate { return false; }, 100);
            Visuals<Button>(w).First(delegate(Button b) { return (string)b.Content == "複製全部資訊"; }).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            var area = Keyboard.FocusedElement as ScrollViewer;
            Press(w, Key.PageDown);
            Check("硬體資訊頁可以用鍵盤捲動", area != null && area.ScrollableHeight > 0 && area.VerticalOffset > 0);

            vm.SelectedPage = 2;
            Pump(delegate { return false; }, 100);
            var buttons = Visuals<Button>(w).Where(delegate(Button b) { return (string)b.Content == "Windows 設定"; }).ToList();
            buttons[0].Focus();
            Press(w, Key.Down);
            Check("頁面裡的方向鍵會移到下一個控制項", Keyboard.FocusedElement == buttons[1]);

            tab(3).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            Pump(delegate { return false; }, 100);
            bool clicked = vm.SelectedPage == 3 && Keyboard.FocusedElement == tab(3);
            Visuals<Button>(w).First(delegate(Button b) { return (string)b.Content == "重新整理"; }).Focus();
            vm.SelectedPage = 2;
            Pump(delegate { return false; }, 100);
            Check("切換頁面後焦點留在側邊欄，不會停在頁面的按鈕上", clicked && Keyboard.FocusedElement == tab(2));
        }

        /// <summary>選取的資料列，文字要維持主題的顏色。WPF 內建樣式會改成白色或黑色。</summary>
        private static void SelectedRow(Window w, MainViewModel vm, ThemeResources theme)
        {
            vm.SelectedPage = 4;
            Pump(delegate { return false; }, 100);
            var grid = Visuals<DataGrid>(w).Single();
            grid.SelectedIndex = 1;
            grid.CurrentCell = new DataGridCellInfo(grid.Items[1], grid.Columns[0]);
            Pump(delegate { return false; }, 50);
            var cells = Visuals<DataGridCell>(w).Where(delegate(DataGridCell c) { return c.IsSelected; }).ToList();
            Func<bool> readable = delegate { return cells.Count == 5 && cells.All(delegate(DataGridCell c) { return ((SolidColorBrush)c.Foreground).Color == theme.ColorOf("Ink"); }); };
            cells[0].Focus();
            Pump(delegate { return false; }, 50);
            bool inside = readable() && grid.IsKeyboardFocusWithin;
            Shoot(w, "row-" + theme.Palette.ToLowerInvariant());
            Visuals<TabItem>(w).ElementAt(4).Focus();
            Pump(delegate { return false; }, 50);
            Check("選取的資料列文字清楚（" + theme.Palette + "）", inside && readable() && !grid.IsKeyboardFocusWithin);
        }

        private static bool Scrolls(DependencyObject x)
        {
            while (x != null && !(x is DataGrid)) x = VisualTreeHelper.GetParent(x);
            return x != null && Visuals<ScrollViewer>(x).Any(delegate(ScrollViewer v) { return v.ScrollableWidth > 0; });
        }

        private static IEnumerable<AutomationPeer> Peers(AutomationPeer root)
        {
            foreach (var child in root.GetChildren() ?? new List<AutomationPeer>())
            {
                yield return child;
                foreach (var x in Peers(child)) yield return x;
            }
        }

        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr w, IntPtr l);

        private static void Looks(bool small)
        {
            var env = Env("look", new HashSet<string> { "msedge" }, new RecycleInfo { Bytes = 734003200, Items = 41 });
            Put(Path.Combine(env.EnvTemp, "old.bin"), 3000000, 40);
            Put(Path.Combine(env.LocalAppData, @"Google\Chrome\User Data\Default\Cache\f"), 2000000, 1);
            Put(Path.Combine(env.LocalAppData, @"Microsoft\Edge\User Data\Default\Cache\f"), 1500000, 1);
            Put(Path.Combine(env.RoamingAppData, @"discord\Cache\a"), 700000, 1);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            WindowTheme.ForcedPalette = "Dark";
            MainViewModel vm = null;
            var w = MainWindowFactory.Create(delegate(Window x)
            {
                vm = new MainViewModel(new FakeDialogs(), new Cleaner(env), new TweakManager(new BackupStore(AppPaths.Backup)), new StartupManager());
                return vm;
            });
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -5000; w.Top = 0; w.ShowInTaskbar = false; w.ShowActivated = false;
            w.Show();
            var theme = (ThemeResources)w.Resources;
            Check("視窗使用深色", theme.Palette == "Dark" && ((SolidColorBrush)w.Background).Color == theme.ColorOf("Window"));
            Pump(delegate { return vm.HardwareView != null && vm.CpuHistory != null && vm.CpuHistory.Length >= 2; }, 30000);
            vm.Scan.Execute(null);
            Pump(delegate { return !vm.IsBusy; }, 10000);
            Put(Path.Combine(_root, "scan", "copy1.zip"), 5000, 9);
            Put(Path.Combine(_root, "scan", "copy2.zip"), 5000, 3);
            vm.Place = new Choice<string>("測試", Path.Combine(_root, "scan"));
            vm.MinSize = new Choice<long>("", 1000);
            vm.ScanFiles.Execute(null);
            Pump(delegate { return !vm.IsBusy; }, 10000);

            var clipped = new List<string>();
            string[] names = { "overview", "clean", "tweaks", "startup", "processes", "files", "software", "hardware", "maintenance" };
            var noRing = new HashSet<string>();
            if (small) { w.Width = w.MinWidth; w.Height = w.MinHeight; }
            var outside = new List<string>();
            for (int page = 0; page < names.Length; page++)
            {
                vm.SelectedPage = page;
                if (page == 6) Pump(delegate { return !vm.IsBusy && vm.Apps.Count > 0; }, 10000);
                Shoot(w, page + "-" + names[page]);
                var content = (FrameworkElement)w.Content;
                foreach (var bar in Visuals<ScrollBar>(content))
                {
                    var thumb = Visuals<Thumb>(bar).Single();
                    bool upright = bar.Orientation == Orientation.Vertical;
                    Size slot = LayoutInformation.GetLayoutSlot(thumb).Size, size = thumb.RenderSize;
                    if ((upright ? slot.Height : slot.Width) < 31.5 || size.Height > slot.Height + 0.5 || size.Width > slot.Width + 0.5) clipped.Add(names[page] + "：" + slot);
                }
                foreach (var grid in Visuals<DataGrid>(content))
                {
                    var name = grid.Columns.First(delegate(DataGridColumn x) { return (string)x.Header == "名稱"; });
                    if (name.ActualWidth < 110) outside.Add(names[page] + "：名稱欄只有 " + (int)name.ActualWidth);
                }
                foreach (var c in Visuals<Control>(content))
                {
                    if (c is ButtonBase && !(c is RepeatButton) && !(c is DataGridColumnHeader) || c is ComboBox || c is TextBox)
                    {
                        double left = c.TranslatePoint(new Point(0, 0), content).X, right = c.TranslatePoint(new Point(c.ActualWidth, 0), content).X;
                        // 表格放不下時可以左右捲動，按鈕捲過去就看得到。
                        if (left < 0 || (right > content.ActualWidth + 0.5 && !Scrolls(c))) outside.Add(names[page] + "：" + c);
                        if (c is CheckBox && c.ActualWidth < 16) outside.Add(names[page] + "：" + c + " 太窄");
                        if (c is Button && c.ActualWidth < 44 || c is Button && c.ActualWidth + 0.5 < c.DesiredSize.Width - c.Margin.Left - c.Margin.Right) outside.Add(names[page] + "：" + c + " 太窄");
                    }
                    // 輸入框自己畫出焦點框，下拉選單內的項目以底色標示。
                    if (c.Focusable && c.IsTabStop && !(c is TextBox) && !(c is ComboBoxItem) && !(c is TabControl) && !(c is DataGrid)
                        && c.FocusVisualStyle != w.FindResource("FocusRing") && c.FocusVisualStyle != w.FindResource("FocusInside")) noRing.Add(c.GetType().Name);
                }
            }
            Check((small ? "縮到最小時" : "預設大小下") + "按鈕與選單都在畫面內" + (outside.Count == 0 ? "" : "：" + string.Join("，", outside.Distinct().Take(5).ToArray())), outside.Count == 0);
            Check("捲軸的滑塊夠大，而且沒有被裁掉" + (clipped.Count == 0 ? "" : "：" + string.Join("，", clipped.Distinct().ToArray())), clipped.Count == 0);
            if (small) { w.Close(); return; }
            Navigation(w, vm);
            SelectedRow(w, vm, theme);
            Check("可以用鍵盤操作的控制項都有焦點環" + (noRing.Count == 0 ? "" : "：" + string.Join("，", noRing.ToArray())), noRing.Count == 0);
            int reachable = 0;
            var silent = new List<string>();
            for (int i = 0; i < names.Length; i++)
            {
                int page = i;
                vm.SelectedPage = page;
                Pump(delegate { return false; }, 100);
                CheckTabOrder(w, names[page]);
                var spoken = Peers(UIElementAutomationPeer.CreatePeerForElement(w)).Where(delegate(AutomationPeer p)
                {
                    var type = p.GetAutomationControlType();
                    return type == AutomationControlType.Button || type == AutomationControlType.CheckBox || type == AutomationControlType.ComboBox
                        || type == AutomationControlType.Edit || type == AutomationControlType.RadioButton || type == AutomationControlType.ProgressBar || type == AutomationControlType.DataGrid;
                }).ToList();
                reachable += spoken.Count;
                silent.AddRange(spoken.Where(delegate(AutomationPeer p) { return p.GetName() == "" && !p.IsOffscreen(); }).Select(delegate(AutomationPeer p) { return names[page] + "：" + p.GetClassName(); }));
            }
            Check("螢幕閱讀器讀得到頁面內容，而且都有名稱" + (silent.Count == 0 ? "" : "：" + string.Join("，", silent.Distinct().ToArray())), reachable > 40 && silent.Count == 0);
            Check("螢幕閱讀器讀得到狀態列", vm.Status != "" && Peers(UIElementAutomationPeer.CreatePeerForElement(w)).Any(delegate(AutomationPeer p) { return p.IsControlElement() && p.GetName() == vm.Status; }));
            vm.SelectedPage = 2;
            Shoot(w, "hidpi-tweaks", 2);

            var dialog = (Window)MainWindowFactory.Load("ConfirmDialog.xaml");
            WindowTheme.Attach(dialog, false);
            ((TextBlock)dialog.FindName("Message")).Text = "要永久刪除以下項目嗎？共約 4.8 MB，刪除後無法復原。\n\n• 暫存檔（2.9 MB）\n• Chrome 快取（1.9 MB）";
            ((Button)dialog.FindName("Yes")).Content = "刪除";
            dialog.WindowStartupLocation = WindowStartupLocation.Manual; dialog.Left = -5000; dialog.ShowActivated = false;
            dialog.Show();
            Shoot(dialog, "dialog");
            dialog.Close();

            WindowTheme.ForcedPalette = "Light";
            SendMessage(new WindowInteropHelper(w).Handle, 0x1A, IntPtr.Zero, IntPtr.Zero);
            Pump(delegate { return theme.Palette == "Light"; }, 3000);
            Check("系統外觀改變時立即更新", theme.Palette == "Light" && ((SolidColorBrush)w.Background).Color == theme.ColorOf("Window"));
            SelectedRow(w, vm, theme);
            WindowTheme.ForcedPalette = "Contrast";
            SendMessage(new WindowInteropHelper(w).Handle, 0x1A, IntPtr.Zero, IntPtr.Zero);
            Pump(delegate { return theme.Palette == "Contrast"; }, 3000);
            Check("高對比採用系統指定的顏色", ((SolidColorBrush)w.Background).Color == SystemColors.WindowColor);
            SelectedRow(w, vm, theme);
            foreach (int page in new[] { 0, 2, 5 })
            {
                vm.SelectedPage = page;
                Shoot(w, "contrast-" + names[page]);
            }
            w.Close();
        }
    }
}
