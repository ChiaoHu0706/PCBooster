using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace PCBooster
{
    public class UpdateService
    {
        public string Id;
        public string Name;
        public UpdateService(string id, string name) { Id = id; Name = name; }
    }

    /// <summary>
    /// 清空 Windows 更新的下載暫存（SoftwareDistribution\Download）。
    /// 更新還在跑的時候不能刪，所以先停止相關服務，確認全部停止才刪除，最後把原本在執行的服務恢復。
    /// 全程交給 Windows 內建的 cmd.exe 一次做完，只問一次授權；PCBooster 中途關閉也不會讓服務停在一半。
    /// 不碰 DataStore，那裡是更新紀錄。
    /// </summary>
    public static class UpdateCache
    {
        /// <summary>停止的順序。UsoSvc 會叫起 wuauserv，所以排第一個；恢復時順序相反。</summary>
        public static readonly UpdateService[] Services =
        {
            new UpdateService("UsoSvc", "更新排程（UsoSvc）"),
            new UpdateService("wuauserv", "Windows Update"),
            new UpdateService("bits", "背景傳輸（BITS）"),
            new UpdateService("DoSvc", "傳遞最佳化（DoSvc）")
        };

        // 結束代碼的低 8 位元記錄停不下來的服務，接著的位元記錄沒有恢復的服務。
        private const int RestoreShift = 8;

        public static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SoftwareDistribution\Download"); }
        }

        /// <summary>有更新已安裝、正在等待重新開機。</summary>
        public static bool RestartPending()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
                return key != null;
        }

        private static bool Exists(UpdateService s)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + s.Id)) return key != null;
        }

        /// <summary>執行清理。服務停不下來時丟出原因，而且沒有刪除任何檔案；傳回值是清理後需要告訴使用者的事，沒有則為 null。</summary>
        public static string Empty()
        {
            var services = Services.Where(Exists).ToList();
            string args = Arguments(Folder, services, Launcher.System32("net.exe"), Launcher.System32("sc.exe"));
            return Explain(Launcher.RunElevated(Launcher.System32("cmd.exe"), args), services);
        }

        /// <summary>組出 cmd.exe 的參數。工具路徑由外面傳入，測試時可以換成假的服務。</summary>
        public static string Arguments(string folder, IList<UpdateService> services, string net, string sc)
        {
            string dir = Launcher.Quote(folder), stop = Launcher.Quote(net) + " stop ", start = Launcher.Quote(net) + " start ";
            Func<int, string, string> state = delegate(int i, string text)
            {
                return Launcher.Quote(sc) + " query " + services[i].Id + " | " + Launcher.Quote(Launcher.System32("find.exe")) + " \"" + text + "\" >nul";
            };
            var order = Enumerable.Range(0, services.Count).ToList();
            var steps = new List<string> { "set /a PCB_RC=0 >nul" };
            // 先記下哪些服務正在執行，之後只恢復這些。
            foreach (int i in order) steps.Add("(" + state(i, "RUNNING") + " && set PCB_S" + i + "=1)");
            // 輸入接到 nul，net.exe 才不會停下來等人回答。
            foreach (int i in order) steps.Add("(if defined PCB_S" + i + " " + stop + services[i].Id + " <nul)");
            // 看服務的實際狀態，不看 net stop 的回報；只要讀不到「已停止」就不刪。
            foreach (int i in order) steps.Add("(" + state(i, "STOPPED") + " || set /a PCB_RC+=" + (1 << i) + " >nul)");
            // 先進到資料夾裡再刪：內容會清空，資料夾本身因為使用中而保留，原本的權限不變。rd 遇到連結只移除連結。
            steps.Add("(if !PCB_RC!==0 cd /d " + dir + " && rd /s /q " + dir + ")");
            foreach (int i in Enumerable.Reverse(order))
            {
                steps.Add("(if defined PCB_S" + i + " " + start + services[i].Id + " <nul)");
                steps.Add("(if defined PCB_S" + i + " (" + state(i, "RUNNING") + " || set /a PCB_RC+=" + (1 << (i + RestoreShift)) + " >nul))");
            }
            steps.Add("exit !PCB_RC!");
            // /d：不執行使用者設定的 AutoRun 指令，避免它跟著取得系統管理員權限。
            return "/d /v:on /s /c \"" + string.Join(" & ", steps.ToArray()) + "\"";
        }

        /// <summary>把結束代碼轉成給使用者看的說明。</summary>
        public static string Explain(int code, IList<UpdateService> services)
        {
            int all = (1 << services.Count) - 1;
            if ((code & ~(all | all << RestoreShift)) != 0) throw new UserException("Windows 沒有完成更新暫存的清理（代碼 " + code + "）。");
            string busy = Names(services, code), down = Names(services, code >> RestoreShift);
            string restore = down == "" ? null : down + "沒有恢復執行，請重新開機讓 Windows 恢復";
            if (busy != "")
                throw new UserException(busy + "停不下來，所以沒有刪除任何檔案。可能正在下載或安裝更新，請稍後再試，或重新開機後再試" + (restore == null ? "" : "。另外，" + restore) + "。");
            return restore;
        }

        private static string Names(IList<UpdateService> services, int bits)
        {
            return string.Concat(services.Where(delegate(UpdateService s, int i) { return (bits >> i & 1) != 0; }).Select(delegate(UpdateService s) { return "「" + s.Name + "」"; }).ToArray());
        }
    }
}
