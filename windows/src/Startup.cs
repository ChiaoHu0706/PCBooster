using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace PCBooster
{
    public class StartupEntry
    {
        public string Name;
        public string Command;
        public string Publisher;
        public string Source;
        public bool Machine;
        public bool Enabled;
        public bool Protected;
        /// <summary>StartupApproved 底下的子機碼名稱：Run、Run32 或 StartupFolder。</summary>
        public string ApprovedKey;
    }

    /// <summary>
    /// 開機啟動項。停用方式和工作管理員相同（寫入 StartupApproved），不會刪除任何項目，隨時可以重新啟用。
    /// </summary>
    public class StartupManager
    {
        private readonly string _userBase;
        private readonly bool _includeMachine;

        // Windows 安全性中心的系統匣圖示，不提供停用。
        private static readonly string[] ProtectedNames = { "SecurityHealth" };

        public StartupManager() : this(@"Software\Microsoft\Windows\CurrentVersion", true) { }

        public StartupManager(string userBase, bool includeMachine)
        {
            _userBase = userBase;
            _includeMachine = includeMachine;
        }

        private const string MachineBase = @"SOFTWARE\Microsoft\Windows\CurrentVersion";
        private const string Machine32Base = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion";
        private const string Approved = @"\Explorer\StartupApproved\";

        public List<StartupEntry> List()
        {
            var list = new List<StartupEntry>();
            FromRun(list, Registry.CurrentUser, _userBase, "Run", false);
            if (_includeMachine)
            {
                FromRun(list, Registry.LocalMachine, MachineBase, "Run", true);
                FromRun(list, Registry.LocalMachine, Machine32Base, "Run32", true);
                FromFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), false);
                FromFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), true);
            }
            return list.OrderByDescending(delegate(StartupEntry e) { return e.Enabled; })
                .ThenBy(delegate(StartupEntry e) { return e.Name; }, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private void FromRun(List<StartupEntry> list, RegistryKey hive, string baseKey, string approvedKey, bool machine)
        {
            using (var run = hive.OpenSubKey(baseKey + @"\Run"))
            {
                if (run == null) return;
                foreach (var name in run.GetValueNames())
                {
                    if (name == "") continue;
                    string command = Convert.ToString(run.GetValue(name));
                    if (string.IsNullOrWhiteSpace(command)) continue;
                    list.Add(new StartupEntry
                    {
                        Name = name, Command = command, Machine = machine, ApprovedKey = approvedKey,
                        Source = machine ? "所有使用者" : "目前使用者",
                        Publisher = PublisherOf(CommandLine.Split(command, File.Exists).Item1),
                        Enabled = IsEnabled(machine, approvedKey, name),
                        Protected = machine && ProtectedNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                    });
                }
            }
        }

        private void FromFolder(List<StartupEntry> list, string folder, bool machine)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            foreach (var path in Directory.GetFiles(folder))
            {
                string name = Path.GetFileName(path);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new StartupEntry
                {
                    Name = name, Command = path, Machine = machine, ApprovedKey = "StartupFolder",
                    Source = machine ? "所有使用者的啟動資料夾" : "啟動資料夾",
                    Publisher = "", Enabled = IsEnabled(machine, "StartupFolder", name)
                });
            }
        }

        private static string PublisherOf(string exe)
        {
            try { return File.Exists(exe) ? (FileVersionInfo.GetVersionInfo(exe).CompanyName ?? "").Trim() : ""; }
            catch (Exception) { return ""; }
        }

        private string ApprovedPath(bool machine, string key) { return (machine ? MachineBase : _userBase) + Approved + key; }

        private bool IsEnabled(bool machine, string approvedKey, string name)
        {
            var hive = machine ? Registry.LocalMachine : Registry.CurrentUser;
            using (var key = hive.OpenSubKey(ApprovedPath(machine, approvedKey)))
            {
                var data = key == null ? null : key.GetValue(name) as byte[];
                return data == null || data.Length == 0 || (data[0] & 1) == 0;
            }
        }

        /// <summary>第一個位元組 02 代表啟用、03 代表停用，後 8 個位元組是停用時間。</summary>
        public static byte[] ApprovedData(bool enabled, DateTime nowUtc)
        {
            var data = new byte[12];
            data[0] = (byte)(enabled ? 2 : 3);
            if (!enabled) BitConverter.GetBytes(nowUtc.ToFileTimeUtc()).CopyTo(data, 4);
            return data;
        }

        public void SetEnabled(StartupEntry e, bool enabled)
        {
            if (e.Protected) throw new UserException("這是 Windows 安全性元件，不能停用。");
            var data = ApprovedData(enabled, DateTime.UtcNow);
            string path = ApprovedPath(e.Machine, e.ApprovedKey);
            if (e.Machine)
            {
                Launcher.ElevatedReg("add " + Launcher.Quote(@"HKLM\" + path) + " /v " + Launcher.Quote(e.Name) +
                    " /t REG_BINARY /d " + BitConverter.ToString(data).Replace("-", "") + " /f");
            }
            else
            {
                using (var key = Registry.CurrentUser.CreateSubKey(path)) key.SetValue(e.Name, data, RegistryValueKind.Binary);
            }
            if (IsEnabled(e.Machine, e.ApprovedKey, e.Name) != enabled) throw new UserException("設定沒有生效，可能由公司政策管理。");
            e.Enabled = enabled;
        }
    }

    public static class CommandLine
    {
        /// <summary>把「執行檔 + 參數」的字串拆開。沒有引號時，逐段尋找實際存在的執行檔。</summary>
        public static Tuple<string, string> Split(string command, Func<string, bool> exists)
        {
            string s = Environment.ExpandEnvironmentVariables(command ?? "").Trim();
            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = s.IndexOf('"', 1);
                if (end > 0) return Tuple.Create(s.Substring(1, end - 1), s.Substring(end + 1).Trim());
            }
            if (exists(s)) return Tuple.Create(s, "");
            for (int i = s.IndexOf(' '); i > 0; i = s.IndexOf(' ', i + 1))
            {
                string head = s.Substring(0, i);
                if (exists(head)) return Tuple.Create(head, s.Substring(i + 1).Trim());
                if (exists(head + ".exe")) return Tuple.Create(head + ".exe", s.Substring(i + 1).Trim());
            }
            int sp = s.IndexOf(' ');
            return sp < 0 ? Tuple.Create(s, "") : Tuple.Create(s.Substring(0, sp), s.Substring(sp + 1).Trim());
        }
    }
}
