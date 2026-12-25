using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace PCBooster
{
    public class ProcessGroup
    {
        public string Name;
        public int Count;
        public double Cpu;
        public long Memory;
        public List<int> Pids = new List<int>();
        public bool CanEnd;
    }

    public class GpuReading
    {
        public string Name;
        public double? Load;
        public double? Temperature;
        public double? ClockMhz;
        public double? PowerWatts;
        public double? PowerLimitWatts;
        public long? MemoryUsed;
        public long? MemoryTotal;
        /// <summary>顯示卡因為溫度過高而降速。</summary>
        public bool ThermalThrottle;
    }

    public class Snapshot
    {
        public double CpuLoad;
        public double? CpuGhz;
        public long MemoryTotal;
        public long MemoryUsed;
        public string DiskName;
        public long DiskTotal;
        public long DiskFree;
        public GpuReading Gpu = new GpuReading();
        public List<ProcessGroup> Processes = new List<ProcessGroup>();
    }

    /// <summary>定時取樣。只在單一背景執行緒使用。</summary>
    public sealed class Sampler : IDisposable
    {
        private long _idle, _kernel, _user;
        private Dictionary<int, long> _cpuTimes = new Dictionary<int, long>();
        private long _cpuStamp;
        private IntPtr _query, _perfCounter, _gpuCounter;
        private IntPtr _nvml;
        private bool _nvmlReady;
        private readonly double _baseMhz;
        private readonly string _gpuName;

        // 結束這些程式會讓 Windows 登出、當機或失去保護，所以不提供結束。
        private static readonly HashSet<string> SystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System", "Registry", "Memory Compression", "Secure System", "smss", "csrss", "wininit", "winlogon", "services",
            "lsass", "lsaiso", "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "taskhostw", "ctfmon", "conhost",
            "MsMpEng", "NisSrv", "MpDefenderCoreService", "SecurityHealthService", "SecurityHealthSystray", "audiodg",
            "spoolsv", "RuntimeBroker", "StartMenuExperienceHost", "ShellExperienceHost", "SearchHost", "dllhost", "WmiPrvSE",
            "vmmem", "WUDFHost", "TextInputHost", "ShellHost", "Idle"
        };

        public Sampler()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
            {
                object mhz = key == null ? null : key.GetValue("~MHz");
                _baseMhz = mhz is int ? (int)mhz : 0;
            }
            _gpuName = Hardware.PrimaryGpuName();

            if (Native.PdhOpenQuery(null, IntPtr.Zero, out _query) == 0)
            {
                Native.PdhAddEnglishCounter(_query, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out _perfCounter);
                Native.PdhAddEnglishCounter(_query, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out _gpuCounter);
                Native.PdhCollectQueryData(_query);
            }
            try
            {
                _nvmlReady = Native.NvmlInit() == 0 && Native.NvmlGetHandle(0, out _nvml) == 0;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }

            Native.GetSystemTimes(out _idle, out _kernel, out _user);
            ReadProcesses();
        }

        public Snapshot Read()
        {
            var s = new Snapshot();
            long idle, kernel, user;
            if (Native.GetSystemTimes(out idle, out kernel, out user))
            {
                double total = (kernel - _kernel) + (user - _user);
                if (total > 0) s.CpuLoad = Clamp(100.0 * (total - (idle - _idle)) / total);
                _idle = idle; _kernel = kernel; _user = user;
            }

            if (_query != IntPtr.Zero && Native.PdhCollectQueryData(_query) == 0)
            {
                double? perf = Single(_perfCounter);
                if (perf.HasValue && _baseMhz > 0) s.CpuGhz = _baseMhz * perf.Value / 100000.0;
            }

            var mem = new Native.MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            if (Native.GlobalMemoryStatusEx(ref mem))
            {
                s.MemoryTotal = (long)mem.ullTotalPhys;
                s.MemoryUsed = (long)(mem.ullTotalPhys - mem.ullAvailPhys);
            }

            string root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            var drive = new DriveInfo(root);
            s.DiskName = root.TrimEnd('\\');
            s.DiskTotal = drive.TotalSize;
            s.DiskFree = drive.AvailableFreeSpace;

            ReadGpu(s.Gpu);
            s.Processes = ReadProcesses();
            return s;
        }

        private static double Clamp(double v) { return v < 0 ? 0 : v > 100 ? 100 : v; }

        private static double? Single(IntPtr counter)
        {
            if (counter == IntPtr.Zero) return null;
            Native.PDH_FMT_COUNTERVALUE value;
            uint rc = Native.PdhGetFormattedCounterValue(counter, Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100, IntPtr.Zero, out value);
            return rc == 0 && value.CStatus <= 1 ? value.doubleValue : (double?)null;
        }

        private static double? Sum(IntPtr counter)
        {
            if (counter == IntPtr.Zero) return null;
            uint size = 0, count;
            uint rc = Native.PdhGetFormattedCounterArray(counter, Native.PDH_FMT_DOUBLE, ref size, out count, IntPtr.Zero);
            if (rc != Native.PDH_MORE_DATA || size == 0) return null;
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (Native.PdhGetFormattedCounterArray(counter, Native.PDH_FMT_DOUBLE, ref size, out count, buffer) != 0) return null;
                int step = Marshal.SizeOf(typeof(Native.PDH_FMT_COUNTERVALUE_ITEM));
                double sum = 0;
                for (int i = 0; i < count; i++)
                {
                    var item = (Native.PDH_FMT_COUNTERVALUE_ITEM)Marshal.PtrToStructure(IntPtr.Add(buffer, i * step), typeof(Native.PDH_FMT_COUNTERVALUE_ITEM));
                    if (item.FmtValue.CStatus <= 1) sum += item.FmtValue.doubleValue;
                }
                return sum;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private void ReadGpu(GpuReading g)
        {
            g.Name = _gpuName;
            if (_nvmlReady)
            {
                var name = new StringBuilder(96);
                if (Native.NvmlGetName(_nvml, name, 96) == 0) g.Name = name.ToString();
                Native.NvmlUtilization util;
                if (Native.NvmlGetUtilization(_nvml, out util) == 0) g.Load = util.gpu;
                uint v;
                if (Native.NvmlGetTemperature(_nvml, 0, out v) == 0) g.Temperature = v;
                if (Native.NvmlGetClock(_nvml, 0, out v) == 0) g.ClockMhz = v;
                if (Native.NvmlGetPower(_nvml, out v) == 0) g.PowerWatts = v / 1000.0;
                if (Native.NvmlGetPowerLimit(_nvml, out v) == 0) g.PowerLimitWatts = v / 1000.0;
                Native.NvmlMemory m;
                if (Native.NvmlGetMemory(_nvml, out m) == 0) { g.MemoryUsed = (long)m.used; g.MemoryTotal = (long)m.total; }
                ulong reasons;
                // 0x20 軟體溫度限制、0x40 硬體溫度限制
                if (Native.NvmlGetThrottleReasons(_nvml, out reasons) == 0) g.ThermalThrottle = (reasons & 0x60) != 0;
            }
            if (!g.Load.HasValue)
            {
                double? sum = Sum(_gpuCounter);
                if (sum.HasValue) g.Load = Clamp(sum.Value);
            }
        }

        /// <summary>一次讀取全部程式的 CPU 時間與記憶體，不需要系統管理員權限。</summary>
        private List<ProcessGroup> ReadProcesses()
        {
            const int SystemProcessInformation = 5;
            int size = 1 << 20, needed;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            var groups = new Dictionary<string, ProcessGroup>(StringComparer.OrdinalIgnoreCase);
            var times = new Dictionary<int, long>();
            int self = Process.GetCurrentProcess().Id;
            int session = Process.GetCurrentProcess().SessionId;
            try
            {
                int rc;
                while ((rc = Native.NtQuerySystemInformation(SystemProcessInformation, buffer, size, out needed)) == unchecked((int)0xC0000004))
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    size = Math.Max(size * 2, needed + 65536);
                    buffer = Marshal.AllocHGlobal(size);
                }
                if (rc != 0) return new List<ProcessGroup>();

                long now = Stopwatch.GetTimestamp();
                double capacity = _cpuStamp == 0 ? 0 : (now - _cpuStamp) * 1e7 / Stopwatch.Frequency * Environment.ProcessorCount;
                for (IntPtr p = buffer; ;)
                {
                    int next = Marshal.ReadInt32(p, 0);
                    int pid = (int)Marshal.ReadIntPtr(p, 80);
                    if (pid != 0)
                    {
                        long cpu = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48);
                        long created = Marshal.ReadInt64(p, 32);
                        int len = Marshal.ReadInt16(p, 56);
                        IntPtr namePtr = Marshal.ReadIntPtr(p, 64);
                        string name = len > 0 && namePtr != IntPtr.Zero ? Marshal.PtrToStringUni(namePtr, len / 2) : "System";
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
                        times[pid] = cpu;

                        ProcessGroup g;
                        if (!groups.TryGetValue(name, out g)) groups[name] = g = new ProcessGroup { Name = name, CanEnd = !SystemNames.Contains(name) };
                        g.Count++;
                        g.Pids.Add(pid);
                        g.Memory += Marshal.ReadInt64(p, 8);
                        if (pid == self || Marshal.ReadInt32(p, 100) != session) g.CanEnd = false;
                        long old;
                        if (capacity > 0 && _cpuTimes.TryGetValue(pid, out old) && cpu > old) g.Cpu += 100.0 * (cpu - old) / capacity;
                    }
                    if (next == 0) break;
                    p = IntPtr.Add(p, next);
                }
                _cpuTimes = times;
                _cpuStamp = now;
            }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
            foreach (var g in groups.Values) g.Cpu = Clamp(g.Cpu);
            return groups.Values.ToList();
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero) { Native.PdhCloseQuery(_query); _query = IntPtr.Zero; }
            if (_nvmlReady) { Native.NvmlShutdown(); _nvmlReady = false; }
        }
    }

    public static class ProcessControl
    {
        /// <summary>先請程式正常關閉，三秒內沒結束才強制結束。回傳仍在執行的數量。</summary>
        public static int End(ProcessGroup group)
        {
            var list = new List<Process>();
            foreach (int pid in group.Pids)
            {
                try
                {
                    var p = Process.GetProcessById(pid);
                    // 處理程序編號可能已被其他程式重複使用，名稱不符就不動。
                    if (string.Equals(p.ProcessName, group.Name, StringComparison.OrdinalIgnoreCase)) list.Add(p);
                    else p.Dispose();
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            bool asked = false;
            foreach (var p in list)
            {
                try { asked |= p.CloseMainWindow(); }
                catch (InvalidOperationException) { }
            }
            var clock = Stopwatch.StartNew();
            while (asked && clock.ElapsedMilliseconds < 3000 && list.Any(Alive)) System.Threading.Thread.Sleep(100);
            foreach (var p in list.Where(Alive))
            {
                try { p.Kill(); p.WaitForExit(1000); }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            int left = list.Count(Alive);
            foreach (var p in list) p.Dispose();
            return left;
        }

        private static bool Alive(Process p)
        {
            try { return !p.HasExited; }
            catch (System.ComponentModel.Win32Exception) { return true; }
            catch (InvalidOperationException) { return false; }
        }
    }
}
