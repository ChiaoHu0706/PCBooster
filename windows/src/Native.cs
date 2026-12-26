using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PCBooster
{
    /// <summary>Windows API 宣告。程式固定編譯為 x64，結構排列以 64 位元為準。</summary>
    internal static class Native
    {
        // ---------- CPU / 記憶體 ----------
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [StructLayout(LayoutKind.Sequential)]
        internal struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

        [DllImport("ntdll.dll")]
        internal static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint size);

        internal static string LongPath(string path)
        {
            var sb = new StringBuilder(1024);
            uint n = GetLongPathName(path, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : path;
        }

        // ---------- 效能計數器（使用英文名稱，與 Windows 顯示語言無關） ----------
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhOpenQuery(string dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")]
        internal static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        internal static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        internal static extern uint PdhCloseQuery(IntPtr query);

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        internal struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double doubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PDH_FMT_COUNTERVALUE_ITEM
        {
            public IntPtr szName;
            public PDH_FMT_COUNTERVALUE FmtValue;
        }

        [DllImport("pdh.dll")]
        internal static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out PDH_FMT_COUNTERVALUE value);

        [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
        internal static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

        internal const uint PDH_FMT_DOUBLE = 0x200;
        internal const uint PDH_FMT_NOCAP100 = 0x8000;
        internal const uint PDH_MORE_DATA = 0x800007D2;

        // ---------- NVIDIA NVML ----------
        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlUtilization { public uint gpu; public uint memory; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NvmlMemory { public ulong total; public ulong free; public ulong used; }

        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] internal static extern int NvmlInit();
        [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")] internal static extern int NvmlShutdown();
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] internal static extern int NvmlGetHandle(uint index, out IntPtr device);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetName", CharSet = CharSet.Ansi)] internal static extern int NvmlGetName(IntPtr device, StringBuilder name, uint length);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")] internal static extern int NvmlGetUtilization(IntPtr device, out NvmlUtilization util);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] internal static extern int NvmlGetTemperature(IntPtr device, int sensor, out uint temp);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo")] internal static extern int NvmlGetClock(IntPtr device, int type, out uint clock);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")] internal static extern int NvmlGetPower(IntPtr device, out uint milliwatts);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")] internal static extern int NvmlGetPowerLimit(IntPtr device, out uint milliwatts);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] internal static extern int NvmlGetMemory(IntPtr device, out NvmlMemory memory);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrentClocksThrottleReasons")] internal static extern int NvmlGetThrottleReasons(IntPtr device, out ulong reasons);

        // ---------- 電源計畫 ----------
        [DllImport("powrprof.dll")]
        internal static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);

        [DllImport("powrprof.dll")]
        internal static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);

        [DllImport("powrprof.dll")]
        internal static extern uint PowerEnumerate(IntPtr root, IntPtr scheme, IntPtr subGroup, uint access, uint index, ref Guid buffer, ref uint size);

        [DllImport("powrprof.dll")]
        internal static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr subGroup, IntPtr setting, byte[] buffer, ref uint size);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr LocalFree(IntPtr mem);

        // ---------- 動畫效果 ----------
        internal const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
        internal const uint SPI_SETCLIENTAREAANIMATION = 0x1043;
        internal const uint SPIF_UPDATEINIFILE_SENDCHANGE = 0x3;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SpiGetBool(uint action, uint param, [MarshalAs(UnmanagedType.Bool)] out bool value, uint flags);

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SpiSetPtr(uint action, uint param, IntPtr value, uint flags);

        internal const uint SPI_GETANIMATION = 0x48, SPI_SETANIMATION = 0x49;
        internal const uint SPI_GETMENUANIMATION = 0x1002, SPI_SETMENUANIMATION = 0x1003;

        [StructLayout(LayoutKind.Sequential)]
        internal struct ANIMATIONINFO { public uint cbSize; public int iMinAnimate; }

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SpiAnimation(uint action, uint param, ref ANIMATIONINFO info, uint flags);

        // ---------- 視窗外觀 ----------
        internal const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_CAPTION_COLOR = 35, DWMWA_SYSTEMBACKDROP_TYPE = 38;
        internal const int DWMWA_COLOR_DEFAULT = -1;

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int left, right, top, bottom; }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        /// <summary>只影響外觀，Windows 版本不支援時傳回 false，不當成錯誤。</summary>
        internal static bool SetWindowAttribute(IntPtr hwnd, int attribute, int value) { return DwmSetWindowAttribute(hwnd, attribute, ref value, 4) >= 0; }

        /// <summary>-1 表示把視窗材質延伸到整個內容區，0 表示恢復原狀。</summary>
        internal static bool ExtendFrame(IntPtr hwnd, int size)
        {
            var m = new MARGINS { left = size, right = size, top = size, bottom = size };
            return DwmExtendFrameIntoClientArea(hwnd, ref m) >= 0;
        }

        // ---------- GPU 硬體排程的實際狀態 ----------
        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ADAPTERINFO { public uint hAdapter; public uint luidLow; public int luidHigh; public uint sources; public int precise; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_ENUMADAPTERS2 { public uint count; public IntPtr adapters; }
        [StructLayout(LayoutKind.Sequential)]
        private struct D3DKMT_QUERYADAPTERINFO { public uint hAdapter; public int type; public IntPtr data; public uint size; }
        [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 e);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO q);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint adapter);

        internal class GpuScheduling
        {
            /// <summary>false 表示 Windows 沒有回報，不能據此判斷支援與否。</summary>
            public bool Known;
            public bool Supported;
            public bool Enabled;
        }

        /// <summary>詢問每一張顯示卡：是否支援硬體排程、目前是否正在使用。</summary>
        internal static GpuScheduling ReadGpuScheduling()
        {
            const int KMTQAITYPE_WDDM_2_7_CAPS = 70;
            var result = new GpuScheduling();
            var e = new D3DKMT_ENUMADAPTERS2();
            IntPtr list = IntPtr.Zero, caps = Marshal.AllocHGlobal(4);
            try
            {
                if (D3DKMTEnumAdapters2(ref e) != 0 || e.count == 0) return result;
                int step = Marshal.SizeOf(typeof(D3DKMT_ADAPTERINFO));
                list = Marshal.AllocHGlobal(step * (int)e.count);
                e.adapters = list;
                if (D3DKMTEnumAdapters2(ref e) != 0) return result;
                for (int i = 0; i < e.count; i++)
                {
                    var a = (D3DKMT_ADAPTERINFO)Marshal.PtrToStructure(IntPtr.Add(list, i * step), typeof(D3DKMT_ADAPTERINFO));
                    Marshal.WriteInt32(caps, 0);
                    var q = new D3DKMT_QUERYADAPTERINFO { hAdapter = a.hAdapter, type = KMTQAITYPE_WDDM_2_7_CAPS, data = caps, size = 4 };
                    if (D3DKMTQueryAdapterInfo(ref q) == 0)
                    {
                        int bits = Marshal.ReadInt32(caps);
                        result.Known = true;
                        if ((bits & 1) != 0) { result.Supported = true; if ((bits & 2) != 0) result.Enabled = true; }
                    }
                    uint handle = a.hAdapter;
                    D3DKMTCloseAdapter(ref handle);
                }
                return result;
            }
            catch (EntryPointNotFoundException) { return new GpuScheduling(); }
            finally
            {
                Marshal.FreeHGlobal(caps);
                if (list != IntPtr.Zero) Marshal.FreeHGlobal(list);
            }
        }

        // ---------- 資源回收筒 ----------
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeNameForVolumeMountPointW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, uint size);

        [StructLayout(LayoutKind.Sequential)]
        internal struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
        internal static extern int SHQueryRecycleBin(string root, ref SHQUERYRBINFO info);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
        internal static extern int SHEmptyRecycleBin(IntPtr hwnd, string root, uint flags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        internal static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        /// <summary>
        /// 把檔案移到資源回收筒。若 Windows 無法放進回收筒（例如檔案太大），會由 Windows 自己詢問使用者，不會默默永久刪除。
        /// </summary>
        internal static bool MoveToRecycleBin(string path, IntPtr owner)
        {
            const uint FO_DELETE = 3;
            // NO_CONNECTED_ELEMENTS：刪除 page.html 時，不要連帶刪掉旁邊的 page_files 資料夾。
            const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NO_CONNECTED_ELEMENTS = 0x2000, FOF_WANTNUKEWARNING = 0x4000;
            bool ok = false;
            // Windows 殼層功能需要 STA 執行緒；在背景執行，畫面才不會停住。
            var worker = new Thread(delegate()
            {
                var op = new SHFILEOPSTRUCT();
                op.hwnd = owner;
                op.wFunc = FO_DELETE;
                op.pFrom = path + "\0";
                op.fFlags = (ushort)(FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NO_CONNECTED_ELEMENTS | FOF_WANTNUKEWARNING);
                ok = SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();
            return ok;
        }

        // ---------- 檔案識別（排除硬連結造成的假重複） ----------
        [StructLayout(LayoutKind.Sequential)]
        internal struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION info);
    }
}
