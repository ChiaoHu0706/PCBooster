using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Input;

namespace PCBooster
{
    /// <summary>可以直接顯示給使用者看的錯誤。</summary>
    public class UserException : Exception
    {
        public UserException(string message) : base(message) { }
        public UserException(string message, Exception inner) : base(message, inner) { }
    }

    public static class Format
    {
        public static string Bytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            string[] units = { "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < units.Length - 1);
            return v.ToString(v >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[i];
        }

        public static string Count(long n) { return n.ToString("N0", CultureInfo.InvariantCulture); }
    }

    /// <summary>本機資料（還原紀錄、清理紀錄）固定放在這台電腦的使用者資料夾，因為還原資料只對這台電腦有意義。</summary>
    public static class AppPaths
    {
        public static string DataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBooster");

        public static string Backup { get { return Path.Combine(DataRoot, "backup.json"); } }
        public static string Logs { get { return Path.Combine(DataRoot, "logs"); } }
    }

    public class TreeResult
    {
        public readonly List<FileInfo> Files = new List<FileInfo>();
        /// <summary>子資料夾，父層一定排在子層前面。</summary>
        public readonly List<DirectoryInfo> Dirs = new List<DirectoryInfo>();
        public DateTime NewestUtc = DateTime.MinValue;
        public int Errors;
    }

    public static class SafeFs
    {
        public static bool IsReparse(FileSystemInfo info)
        {
            return (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }

        public static DateTime TouchedUtc(FileSystemInfo info)
        {
            return info.LastWriteTimeUtc > info.CreationTimeUtc ? info.LastWriteTimeUtc : info.CreationTimeUtc;
        }

        /// <summary>走訪資料夾。連結、掛接點（junction／symlink）一律不進入也不列出，避免動到資料夾以外的檔案。</summary>
        public static TreeResult Walk(DirectoryInfo root, CancellationToken ct)
        {
            var result = new TreeResult();
            if (!root.Exists || IsReparse(root)) return result;
            result.NewestUtc = TouchedUtc(root);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                try
                {
                    foreach (var entry in dir.EnumerateFileSystemInfos())
                    {
                        if (IsReparse(entry)) continue;
                        var touched = TouchedUtc(entry);
                        if (touched > result.NewestUtc) result.NewestUtc = touched;
                        var sub = entry as DirectoryInfo;
                        if (sub != null) { result.Dirs.Add(sub); stack.Push(sub); }
                        else result.Files.Add((FileInfo)entry);
                    }
                }
                catch (UnauthorizedAccessException) { result.Errors++; }
                catch (IOException) { result.Errors++; }
                catch (System.Security.SecurityException) { result.Errors++; }
            }
            return result;
        }

        /// <summary>刪除單一檔案；唯讀檔會先解除唯讀，刪除失敗則恢復原本屬性。</summary>
        public static bool TryDelete(FileInfo file)
        {
            bool wasReadOnly = false;
            try
            {
                if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    wasReadOnly = true;
                    File.SetAttributes(file.FullName, file.Attributes & ~FileAttributes.ReadOnly);
                }
                File.Delete(file.FullName);
                return true;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            catch (NotSupportedException) { }
            if (wasReadOnly)
            {
                try { File.SetAttributes(file.FullName, file.Attributes); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }

        public static bool IsUnder(string path, string root)
        {
            string r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            return Path.GetFullPath(path).StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class Launcher
    {
        /// <summary>依 Windows 命令列規則加上引號。</summary>
        public static string Quote(string arg)
        {
            if (arg.IndexOf('"') >= 0 || arg.IndexOf('\0') >= 0)
                throw new UserException("名稱包含不支援的字元，無法處理：" + arg);
            int trailing = 0;
            for (int i = arg.Length - 1; i >= 0 && arg[i] == '\\'; i--) trailing++;
            return "\"" + arg + new string('\\', trailing) + "\"";
        }

        public static string System32(string exe)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
        }

        public static void Open(string target, string args, bool elevated)
        {
            var psi = new ProcessStartInfo(target) { UseShellExecute = true };
            if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
            if (elevated) psi.Verb = "runas";
            Start(psi, target);
        }

        public static void Reveal(string path)
        {
            var psi = new ProcessStartInfo(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                "/select," + Quote(path)) { UseShellExecute = true };
            Start(psi, path);
        }

        private static void Start(ProcessStartInfo psi, string label)
        {
            try { using (Process.Start(psi)) { } }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) throw new UserException("已取消系統管理員授權，沒有做任何變更。");
                throw new UserException("無法開啟「" + label + "」：" + ex.Message, ex);
            }
        }

        /// <summary>以系統管理員身分執行 Windows 內建的 reg.exe，修改單一登錄值。只有需要時才會跳出 UAC。</summary>
        public static void ElevatedReg(string arguments)
        {
            int code = RunElevated(System32("reg.exe"), arguments);
            if (code != 0) throw new UserException("Windows 拒絕了這項設定變更（代碼 " + code + "）。");
        }

        /// <summary>以系統管理員身分執行 Windows 內建工具，等它結束並傳回結束代碼。</summary>
        public static int RunElevated(string exe, string arguments)
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) throw new UserException("已取消系統管理員授權，沒有做任何變更。");
                throw new UserException("無法變更設定：" + ex.Message, ex);
            }
        }
    }

    public abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected void Raise(params string[] names)
        {
            var h = PropertyChanged;
            if (h == null) return;
            foreach (var n in names) h(this, new PropertyChangedEventArgs(n));
        }

        protected bool Set<T>(ref T field, T value, params string[] names)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            Raise(names);
            return true;
        }
    }

    public class Command : ICommand
    {
        private readonly Action<object> _run;
        private readonly Func<object, bool> _can;

        public Command(Action run) : this(delegate(object o) { run(); }, null) { }
        public Command(Action run, Func<bool> can) : this(delegate(object o) { run(); }, delegate(object o) { return can(); }) { }
        public Command(Action<object> run, Func<object, bool> can) { _run = run; _can = can; }

        public event EventHandler CanExecuteChanged
        {
            add { CommandManager.RequerySuggested += value; }
            remove { CommandManager.RequerySuggested -= value; }
        }

        public bool CanExecute(object parameter) { return _can == null || _can(parameter); }
        public void Execute(object parameter) { _run(parameter); }
    }
}
