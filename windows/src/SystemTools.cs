using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using Microsoft.Win32;

namespace PCBooster
{
    // ==================== 軟體移除 ====================

    public class InstalledApp
    {
        public string Name;
        public string Publisher;
        public string Version;
        public long SizeBytes;
        public string InstallDate;
        public string UninstallFile;
        public string UninstallArgs;
    }

    public static class Software
    {
        private const string Key = @"Microsoft\Windows\CurrentVersion\Uninstall";

        public static List<InstalledApp> List()
        {
            var list = new List<InstalledApp>();
            Collect(list, Registry.LocalMachine, @"SOFTWARE\" + Key);
            Collect(list, Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + Key);
            Collect(list, Registry.CurrentUser, @"Software\" + Key);
            return list.GroupBy(delegate(InstalledApp a) { return a.Name + "|" + a.Version; }).Select(delegate(IGrouping<string, InstalledApp> g) { return g.First(); })
                .OrderByDescending(delegate(InstalledApp a) { return a.SizeBytes; })
                .ThenBy(delegate(InstalledApp a) { return a.Name; }, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static void Collect(List<InstalledApp> list, RegistryKey hive, string path)
        {
            using (var root = hive.OpenSubKey(path))
            {
                if (root == null) return;
                foreach (var id in root.GetSubKeyNames())
                {
                    using (var k = root.OpenSubKey(id))
                    {
                        if (k == null) continue;
                        string name = Convert.ToString(k.GetValue("DisplayName")).Trim();
                        string uninstall = Convert.ToString(k.GetValue("UninstallString")).Trim();
                        if (name == "" || uninstall == "" || Convert.ToString(k.GetValue("SystemComponent")) == "1") continue;
                        if (k.GetValue("ParentKeyName") != null || Convert.ToString(k.GetValue("NoRemove")) == "1") continue;
                        var cmd = UninstallCommand(id, uninstall, Convert.ToString(k.GetValue("WindowsInstaller")) == "1", File.Exists);
                        object kb = k.GetValue("EstimatedSize");
                        list.Add(new InstalledApp
                        {
                            Name = name,
                            Publisher = Convert.ToString(k.GetValue("Publisher")).Trim(),
                            Version = Convert.ToString(k.GetValue("DisplayVersion")).Trim(),
                            SizeBytes = kb is int ? (long)(uint)(int)kb * 1024 : 0,
                            InstallDate = Date(Convert.ToString(k.GetValue("InstallDate"))),
                            UninstallFile = cmd.Item1,
                            UninstallArgs = cmd.Item2
                        });
                    }
                }
            }
        }

        public static string Date(string raw)
        {
            DateTime d;
            return DateTime.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
        }

        /// <summary>MSI 套件的 UninstallString 常寫成 /I（修復／變更），改用 /X 直接進入移除。</summary>
        public static Tuple<string, string> UninstallCommand(string id, string uninstall, bool msi, Func<string, bool> exists)
        {
            Guid g;
            if (msi && Guid.TryParseExact(id, "B", out g)) return Tuple.Create(Launcher.System32("msiexec.exe"), "/X" + g.ToString("B"));
            return CommandLine.Split(uninstall, exists);
        }

        public static void Uninstall(InstalledApp app) { Launcher.Open(app.UninstallFile, app.UninstallArgs, false); }
    }

    // ==================== 硬體資訊 ====================

    public class HardwareItem
    {
        public string Group { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class HardwareReport
    {
        public readonly List<HardwareItem> Items = new List<HardwareItem>();
        public string Summary = "";
        public int MemoryModules;
        public DateTime? GpuDriverDate;
        public readonly List<string> UnhealthyDisks = new List<string>();

        public string ToText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("電腦硬體資訊  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            foreach (var g in Items.GroupBy(delegate(HardwareItem i) { return i.Group; }))
            {
                sb.AppendLine().AppendLine("[" + g.Key + "]");
                foreach (var i in g) sb.AppendLine(i.Name + "：" + i.Value);
            }
            return sb.ToString();
        }
    }

    public static class Hardware
    {
        private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        public static string PrimaryGpuName()
        {
            string best = "";
            long memory = -1;
            foreach (var kv in GpuMemory())
                if (kv.Value > memory) { best = kv.Key; memory = kv.Value; }
            return best;
        }

        /// <summary>從驅動程式登錄資訊讀取顯示記憶體；WMI 的 AdapterRAM 超過 4 GB 會不準。</summary>
        private static Dictionary<string, long> GpuMemory()
        {
            var map = new Dictionary<string, long>();
            using (var root = Registry.LocalMachine.OpenSubKey(DisplayClass))
            {
                if (root == null) return map;
                foreach (var id in root.GetSubKeyNames())
                {
                    int n;
                    if (!int.TryParse(id, out n)) continue;
                    try
                    {
                        using (var k = root.OpenSubKey(id))
                        {
                            string name = k == null ? "" : Convert.ToString(k.GetValue("DriverDesc"));
                            if (name == "") continue;
                            object q = k.GetValue("HardwareInformation.qwMemorySize");
                            map[name] = q is long ? (long)q : 0;
                        }
                    }
                    catch (System.Security.SecurityException) { }
                }
            }
            return map;
        }

        private static List<ManagementObject> Query(string scope, string wql)
        {
            try
            {
                using (var s = new ManagementObjectSearcher(scope, wql)) return s.Get().Cast<ManagementObject>().ToList();
            }
            catch (ManagementException) { return new List<ManagementObject>(); }
            catch (UnauthorizedAccessException) { return new List<ManagementObject>(); }
            catch (System.Runtime.InteropServices.COMException) { return new List<ManagementObject>(); }
        }

        private static string Str(ManagementObject o, string p) { return Convert.ToString(o[p], CultureInfo.InvariantCulture).Trim(); }
        private static long Num(ManagementObject o, string p) { return o[p] == null ? 0 : Convert.ToInt64(o[p], CultureInfo.InvariantCulture); }

        private static string MemoryType(long smbios)
        {
            switch (smbios) { case 24: return "DDR3"; case 26: return "DDR4"; case 30: return "LPDDR4"; case 34: return "DDR5"; case 35: return "LPDDR5"; default: return ""; }
        }

        public static HardwareReport Read()
        {
            var r = new HardwareReport();
            Action<string, string, string> add = delegate(string g, string n, string v)
            {
                if (!string.IsNullOrWhiteSpace(v)) r.Items.Add(new HardwareItem { Group = g, Name = n, Value = v });
            };
            const string cimv2 = @"root\cimv2";
            string cpuName = "", gpuName = "";

            foreach (var o in Query(cimv2, "SELECT Caption,Version,BuildNumber,OSArchitecture,LastBootUpTime FROM Win32_OperatingSystem"))
            {
                add("系統", "作業系統", Str(o, "Caption") + "（組建 " + Str(o, "BuildNumber") + "）");
                string boot = Str(o, "LastBootUpTime");
                if (boot != "") add("系統", "上次開機", ManagementDateTimeConverter.ToDateTime(boot).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            }
            foreach (var o in Query(cimv2, "SELECT Manufacturer,Product FROM Win32_BaseBoard")) add("系統", "主機板", Str(o, "Manufacturer") + " " + Str(o, "Product"));
            foreach (var o in Query(cimv2, "SELECT SMBIOSBIOSVersion,ReleaseDate FROM Win32_BIOS"))
            {
                string date = Str(o, "ReleaseDate");
                add("系統", "BIOS 版本", Str(o, "SMBIOSBIOSVersion") + (date == "" ? "" : "（" + ManagementDateTimeConverter.ToDateTime(date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "）"));
            }
            foreach (var o in Query(cimv2, "SELECT Name,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed,L3CacheSize FROM Win32_Processor"))
            {
                cpuName = Str(o, "Name");
                add("處理器", "型號", cpuName);
                add("處理器", "核心／執行緒", Str(o, "NumberOfCores") + "／" + Str(o, "NumberOfLogicalProcessors"));
                add("處理器", "基本時脈", (Num(o, "MaxClockSpeed") / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " GHz");
                add("處理器", "L3 快取", Format.Bytes(Num(o, "L3CacheSize") * 1024));
            }
            long total = 0;
            foreach (var o in Query(cimv2, "SELECT Capacity,SMBIOSMemoryType,ConfiguredClockSpeed,PartNumber,DeviceLocator FROM Win32_PhysicalMemory"))
            {
                r.MemoryModules++;
                total += Num(o, "Capacity");
                add("記憶體", "插槽 " + Str(o, "DeviceLocator"), (Format.Bytes(Num(o, "Capacity")) + " " + MemoryType(Num(o, "SMBIOSMemoryType"))).Trim() +
                    "，" + Str(o, "ConfiguredClockSpeed") + " MT/s" + (Str(o, "PartNumber") == "" ? "" : "，" + Str(o, "PartNumber")));
            }
            if (total > 0) add("記憶體", "總容量", Format.Bytes(total));

            var vram = GpuMemory();
            string primary = PrimaryGpuName();
            foreach (var o in Query(cimv2, "SELECT Name,DriverVersion,DriverDate,CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate FROM Win32_VideoController"))
            {
                string name = Str(o, "Name");
                long bytes;
                add("顯示卡", "型號", name + (vram.TryGetValue(name, out bytes) && bytes > 0 ? "（" + Format.Bytes(bytes) + "）" : ""));
                string date = Str(o, "DriverDate");
                DateTime? d = date == "" ? (DateTime?)null : ManagementDateTimeConverter.ToDateTime(date);
                add("顯示卡", "驅動程式", Str(o, "DriverVersion") + (d.HasValue ? "（" + d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "）" : ""));
                if (Num(o, "CurrentHorizontalResolution") > 0)
                    add("顯示卡", "目前顯示", Num(o, "CurrentHorizontalResolution") + " × " + Num(o, "CurrentVerticalResolution") + "，" + Num(o, "CurrentRefreshRate") + " Hz");
                if (name == primary || gpuName == "") { gpuName = name; r.GpuDriverDate = d; }
            }
            foreach (var o in Query(@"root\Microsoft\Windows\Storage", "SELECT FriendlyName,MediaType,BusType,Size,HealthStatus FROM MSFT_PhysicalDisk"))
            {
                long media = Num(o, "MediaType"), bus = Num(o, "BusType"), health = Num(o, "HealthStatus");
                string kind = bus == 17 ? "NVMe SSD" : media == 4 ? "SSD" : media == 3 ? "傳統硬碟" : "";
                string state = health == 0 ? "狀態良好" : health == 1 ? "有警告" : health == 2 ? "狀況不良" : "狀態不明";
                if (health == 1 || health == 2) r.UnhealthyDisks.Add(Str(o, "FriendlyName"));
                add("儲存裝置", Str(o, "FriendlyName"), Format.Bytes(Num(o, "Size")) + (kind == "" ? "" : "，" + kind) + "，" + state);
            }
            foreach (var d in DriveInfo.GetDrives().Where(delegate(DriveInfo x) { return x.DriveType == DriveType.Fixed && x.IsReady; }))
                add("磁碟區", d.Name.TrimEnd('\\'), "可用 " + Format.Bytes(d.AvailableFreeSpace) + "／共 " + Format.Bytes(d.TotalSize));

            r.Summary = string.Join("　", new[] { Shorten(cpuName), Shorten(gpuName), total > 0 ? Format.Bytes(total) + " 記憶體" : "" }
                .Where(delegate(string s) { return s != ""; }).ToArray());
            return r;
        }

        public static string Shorten(string name)
        {
            foreach (var junk in new[] { "(R)", "(TM)", "(r)", "(tm)", " CPU", " Processor", "NVIDIA ", "Intel ", "AMD " }) name = name.Replace(junk, "");
            int at = name.IndexOf('@');
            return (at > 0 ? name.Substring(0, at) : name).Trim();
        }
    }

    // ==================== 建議 ====================

    public class Advice
    {
        /// <summary>true 代表需要處理；false 是一般提醒。</summary>
        public bool Important { get; set; }
        public string Text { get; set; }
        /// <summary>按下「前往」要切換到的頁面；-1 表示沒有對應頁面。</summary>
        public int Page { get; set; }
        public bool HasPage { get { return Page >= 0; } }
        public string Label { get { return Important ? "需要注意" : "建議"; } }
    }

    public static class Advisor
    {
        public const int PageClean = 1, PageTweaks = 2, PageStartup = 3, PageProcesses = 4;

        public static List<Advice> Build(Snapshot s, HardwareReport hw, IEnumerable<string> tweaksOff, int startupOn, DateTime now)
        {
            var list = new List<Advice>();
            Action<bool, string, int> add = delegate(bool important, string text, int page) { list.Add(new Advice { Important = important, Text = text, Page = page }); };

            if (hw != null)
                foreach (var d in hw.UnhealthyDisks) add(true, "硬碟「" + d + "」回報健康狀況異常，請先備份重要資料。", -1);
            if (s != null)
            {
                if (s.Gpu.ThermalThrottle) add(true, "顯示卡因為溫度過高正在降速。請清理灰塵並檢查風扇，這比任何軟體設定都有效。", -1);
                else if (s.Gpu.Temperature >= 83) add(true, "顯示卡溫度 " + s.Gpu.Temperature.Value.ToString("0") + " °C 偏高，建議檢查散熱。", -1);
                if (s.DiskTotal > 0 && s.DiskFree < s.DiskTotal * 0.15)
                    add(true, s.DiskName + " 只剩 " + Format.Bytes(s.DiskFree) + " 可用空間，會拖慢系統，建議清理。", PageClean);
                if (s.MemoryTotal > 0 && s.MemoryUsed > s.MemoryTotal * 0.85)
                    add(true, "記憶體已用 " + (100.0 * s.MemoryUsed / s.MemoryTotal).ToString("0") + "%，關閉不用的程式可以減少卡頓。", PageProcesses);
            }
            foreach (var name in tweaksOff) add(false, "「" + name + "」尚未套用。", PageTweaks);
            if (startupOn > 8) add(false, "有 " + startupOn + " 個程式會跟著開機啟動，停用不需要的可以加快開機並減少背景負擔。", PageStartup);
            if (hw != null)
            {
                if (hw.MemoryModules == 1) add(false, "只偵測到一條記憶體，可能是單通道。改成兩條可以提升 CPU 與內建顯示卡的效能。", -1);
                if (hw.GpuDriverDate.HasValue && (now - hw.GpuDriverDate.Value).TotalDays > 365)
                    add(false, "顯示卡驅動程式已超過一年沒有更新，建議到顯示卡官方網站下載新版。", -1);
            }
            return list;
        }
    }

    // ==================== 系統維護 ====================

    public class MaintenanceItem
    {
        public string Group { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Button { get; set; }
        public bool Admin { get; set; }
        public string File;
        public string Args;
    }

    /// <summary>全部呼叫 Windows 內建工具，由 Windows 自己執行與把關。</summary>
    public static class Maintenance
    {
        private static MaintenanceItem Item(string group, string name, string description, string button, string file, string args, bool admin)
        {
            return new MaintenanceItem { Group = group, Name = name, Description = description, Button = button, File = file, Args = args, Admin = admin };
        }

        private static MaintenanceItem ConsoleItem(string group, string name, string description, string command)
        {
            return Item(group, name, description, "執行", Launcher.System32("cmd.exe"), "/k title PCBooster & " + command, true);
        }

        public static List<MaintenanceItem> All()
        {
            string drive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).Substring(0, 1);
            return new List<MaintenanceItem>
            {
                Item("深度清理", "系統檔案清理", "Windows 更新殘留、舊版 Windows、系統暫存等。會開啟 Windows 的「磁碟清理」，由你勾選項目。", "開啟", Launcher.System32("cleanmgr.exe"), "/d " + drive, true),
                ConsoleItem("深度清理", "元件存放區清理", "移除已被新版取代的 Windows 元件，可能需要 10 分鐘以上。清理後無法解除安裝先前的更新。", Launcher.System32("Dism.exe") + " /Online /Cleanup-Image /StartComponentCleanup"),
                Item("深度清理", "儲存空間設定", "查看各類檔案佔用多少空間，並設定自動清理。", "開啟", "ms-settings:storagesense", "", false),
                Item("磁碟與系統健康", "磁碟最佳化", "SSD 執行 TRIM，傳統硬碟執行重組。Windows 會自動選擇正確方式。", "開啟", Launcher.System32("dfrgui.exe"), "", false),
                ConsoleItem("磁碟與系統健康", "檢查系統檔案", "檢查並修復損壞的 Windows 檔案，約 5 到 15 分鐘。", Launcher.System32("sfc.exe") + " /scannow"),
                ConsoleItem("磁碟與系統健康", "修復系統映像", "檢查系統檔案修不好時使用，會從 Windows Update 下載正常的檔案。", Launcher.System32("Dism.exe") + " /Online /Cleanup-Image /RestoreHealth"),
                Item("磁碟與系統健康", "記憶體診斷", "檢查記憶體是否故障。需要重新開機，請先存檔。", "開啟", Launcher.System32("mdsched.exe"), "", true),
                Item("磁碟與系統健康", "可靠性監視器", "用時間軸查看當機、更新與安裝紀錄，適合找出問題從哪天開始。", "開啟", Launcher.System32("perfmon.exe"), "/rel", false),
                ConsoleItem("網路與設定", "清除 DNS 快取", "網站搬家後連不上時使用。不影響瀏覽紀錄。", Launcher.System32("ipconfig.exe") + " /flushdns"),
                Item("網路與設定", "圖形設定", "替個別遊戲或程式指定使用高效能顯示卡，有兩張顯示卡的筆電特別有用。", "開啟", "ms-settings:display-advancedgraphics", "", false),
                Item("網路與設定", "Windows Update", "安裝系統與驅動程式更新。", "開啟", "ms-settings:windowsupdate", "", false),
                Item("網路與設定", "建立還原點", "做大幅變更前，先建立可以回復整個系統的還原點。", "開啟", Launcher.System32("SystemPropertiesProtection.exe"), "", false)
            };
        }

        public static void Run(MaintenanceItem item) { Launcher.Open(item.File, item.Args, item.Admin); }
    }
}
