using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;

namespace PCBooster
{
    public interface IDialogs
    {
        bool Confirm(string message, string yes);
        void Show(string message);
        string PickFolder();
        IntPtr Handle { get; }
        void Copy(string text);
    }

    // ==================== 清理 ====================

    public class CleanItemVm : Observable
    {
        public readonly CleanTarget Target;
        private bool _selected, _enabled = true;
        private const string NotScanned = "尚未掃描";
        private string _size = NotScanned, _note = "";
        public CleanPlan Plan;

        public CleanItemVm(CleanTarget t) { Target = t; _selected = t.Recommended; }
        public string Name { get { return Target.Name; } }
        public string Description { get { return Target.Description; } }
        public bool Selected { get { return _selected; } set { Set(ref _selected, value, "Selected"); } }
        public bool Enabled { get { return _enabled; } set { Set(ref _enabled, value, "Enabled"); } }
        public string SizeText { get { return _size; } set { Set(ref _size, value, "SizeText"); } }
        public string Note { get { return _note; } set { Set(ref _note, value, "Note", "HasNote"); } }
        public bool HasNote { get { return _note != ""; } }
        public bool Active { get { return Selected && Enabled; } }

        public void Accept(CleanPlan plan)
        {
            Plan = plan;
            SizeText = plan.Items == 0 ? "沒有可清理的檔案" : Format.Bytes(plan.Bytes) + "，" + Format.Count(plan.Items) + " 個檔案";
            Note = plan.BlockedReason ?? "";
            Enabled = plan.BlockedReason == null && plan.Items > 0;
        }

        /// <summary>掃描結果已經不適用，回到尚未掃描的狀態。</summary>
        public void Reset()
        {
            Plan = null;
            SizeText = NotScanned;
            Note = "";
            Enabled = true;
        }
    }

    public class CleanGroupVm : Observable
    {
        public string Name { get; private set; }
        public List<CleanItemVm> Items { get; private set; }

        public CleanGroupVm(string name, List<CleanItemVm> items)
        {
            Name = name;
            Items = items;
            foreach (var i in items) i.PropertyChanged += delegate { Raise("IsChecked", "SizeText", "Enabled"); };
        }

        public bool Enabled { get { return Items.Any(delegate(CleanItemVm i) { return i.Enabled; }); } }

        /// <summary>true 全選、false 全不選、null 部分選取。</summary>
        public bool? IsChecked
        {
            get
            {
                var usable = Items.Where(delegate(CleanItemVm i) { return i.Enabled; }).ToList();
                int on = usable.Count(delegate(CleanItemVm i) { return i.Selected; });
                return on == 0 ? false : on == usable.Count ? true : (bool?)null;
            }
            set { foreach (var i in Items.Where(delegate(CleanItemVm x) { return x.Enabled; }).ToList()) i.Selected = value == true; }
        }

        public string SizeText
        {
            get
            {
                if (Items.Any(delegate(CleanItemVm i) { return i.Plan == null; })) return "";
                return Format.Bytes(Items.Sum(delegate(CleanItemVm i) { return i.Plan.Bytes; }));
            }
        }
    }

    public class Choice<T>
    {
        public string Text { get; set; }
        public T Value { get; set; }
        public Choice(string text, T value) { Text = text; Value = value; }
        public override string ToString() { return Text; }
    }

    // ==================== 其他列表 ====================

    public class TweakVm : Observable
    {
        public readonly Tweak Tweak;
        private string _state = "讀取中";
        private bool _on, _supported = true, _canRestore;

        public TweakVm(Tweak t, Action<TweakVm> apply, Action<TweakVm> restore, Action<string> open, Func<bool> idle)
        {
            Tweak = t;
            Apply = new Command(delegate { apply(this); }, idle);
            Restore = new Command(delegate { restore(this); }, idle);
            Settings = new Command(delegate { open(t.SettingsUri); });
            // 開關：目前是開啟就還原，關閉就套用。
            Toggle = new Command(delegate(object o) { if (On) restore(this); else apply(this); }, delegate(object o) { return idle() && (On ? CanRestore : CanApply); });
        }

        public string Name { get { return Tweak.Name; } }
        public string Description { get { return Tweak.Description; } }
        public bool Recommended { get { return Tweak.Recommended; } }
        public string Requirement
        {
            get { return Tweak.NeedsAdmin && Tweak.NeedsRestart ? "需要系統管理員授權，重新開機後生效" : Tweak.NeedsAdmin ? "需要系統管理員授權" : ""; }
        }
        public bool HasRequirement { get { return Requirement != ""; } }
        public string StateText { get { return _state; } set { Set(ref _state, value, "StateText"); } }
        public bool On { get { return _on; } set { Set(ref _on, value, "On", "CanApply"); } }
        public bool Supported { get { return _supported; } set { Set(ref _supported, value, "Supported", "CanApply"); } }
        public bool CanApply { get { return Supported && !On; } }
        public bool CanRestore { get { return _canRestore; } set { Set(ref _canRestore, value, "CanRestore"); } }
        public ICommand Apply { get; private set; }
        public ICommand Restore { get; private set; }
        public ICommand Settings { get; private set; }
        public ICommand Toggle { get; private set; }
    }

    public class StartupVm : Observable
    {
        public readonly StartupEntry Entry;
        public StartupVm(StartupEntry e, Action<StartupVm> toggle, Func<bool> idle)
        {
            Entry = e;
            Toggle = new Command(delegate { toggle(this); }, idle);
        }
        public string Name { get { return Entry.Name; } }
        public string Publisher { get { return Entry.Publisher; } }
        public string Command { get { return Entry.Command; } }
        public string Source { get { return Entry.Source; } }
        public string StateText { get { return Entry.Enabled ? "啟用" : "已停用"; } }
        public string Action { get { return Entry.Protected ? "安全性元件" : Entry.Enabled ? "停用" : "啟用"; } }
        public bool CanToggle { get { return !Entry.Protected; } }
        public ICommand Toggle { get; private set; }
    }

    public class ProcessVm : Observable
    {
        public ProcessGroup Group;
        private bool _gone;
        public ProcessVm(ProcessGroup g, Action<ProcessVm> end, Func<bool> idle)
        {
            Group = g;
            End = new Command(delegate { end(this); }, idle);
        }
        public string Name { get { return Group.Name; } }
        public int Count { get { return Group.Count; } }
        public string CpuText { get { return _gone ? "—" : Group.Cpu.ToString("0.0") + "%"; } }
        public string MemoryText { get { return _gone ? "—" : Format.Bytes(Group.Memory); } }
        public bool CanEnd { get { return Group.CanEnd && !_gone; } }
        public string EndText { get { return _gone ? "已結束" : Group.CanEnd ? "結束" : "系統程式"; } }
        public ICommand End { get; private set; }
        public void Update(ProcessGroup g)
        {
            _gone = g == null;
            if (g != null) Group = g;
            Raise("Count", "CpuText", "MemoryText", "CanEnd", "EndText");
        }
    }

    public class FileVm : Observable
    {
        public readonly FoundFile File;
        private bool _selected;
        private readonly Action _changed;
        public FileVm(FoundFile f, Action changed, Action<string> reveal)
        {
            File = f; _changed = changed;
            Reveal = new Command(delegate { reveal(f.Path); });
        }
        public bool Selected { get { return _selected; } set { if (Set(ref _selected, value, "Selected")) _changed(); } }
        public string Name { get { return Path.GetFileName(File.Path); } }
        public string Folder { get { return Path.GetDirectoryName(File.Path); } }
        public string SizeText { get { return Format.Bytes(File.Size); } }
        public long Size { get { return File.Size; } }
        public string Modified { get { return File.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); } }
        public string Kind { get { return File.Kind; } }
        public int Group { get { return File.Group; } }
        public string GroupText { get { return File.Group > 0 ? "第 " + File.Group + " 組" : ""; } }
        public ICommand Reveal { get; private set; }
    }

    public class AppVm
    {
        public readonly InstalledApp App;
        public AppVm(InstalledApp a, Action<AppVm> remove) { App = a; Remove = new Command(delegate { remove(this); }); }
        public string Name { get { return App.Name; } }
        public string Publisher { get { return App.Publisher; } }
        public string Version { get { return App.Version; } }
        public string InstallDate { get { return App.InstallDate; } }
        public long SizeBytes { get { return App.SizeBytes; } }
        public string SizeText { get { return App.SizeBytes > 0 ? Format.Bytes(App.SizeBytes) : "未提供"; } }
        public ICommand Remove { get; private set; }
    }

    // ==================== 主畫面 ====================

    /// <summary>背景工作的性質：Change 會變更系統，不能中途丟下；Read 只讀取；Stoppable 會檢查取消要求。</summary>
    public enum WorkKind { Change, Read, Stoppable }

    public class MainViewModel : Observable
    {
        private const int HistoryLength = 60;
        private readonly IDialogs _ui;
        private readonly Cleaner _cleaner;
        private readonly TweakManager _tweaks;
        private readonly StartupManager _startup;
        private readonly Func<bool> _idle;
        private CancellationTokenSource _cts;
        private Thread _samplerThread;
        private volatile bool _stopping;
        private Snapshot _snap;
        private HardwareReport _hw;
        private readonly List<double> _cpuHistory = new List<double>(), _gpuHistory = new List<double>();

        public MainViewModel(IDialogs ui, Cleaner cleaner, TweakManager tweaks, StartupManager startup)
        {
            _ui = ui; _cleaner = cleaner; _tweaks = tweaks; _startup = startup;
            Func<bool> idle = _idle = delegate { return !IsBusy; };

            CleanGroups = new List<CleanGroupVm>();
            Tweaks = TweakManager.All().Select(delegate(Tweak t) { return new TweakVm(t, ApplyTweak, RestoreTweak, Open, idle); }).ToList();
            Startup = new ObservableCollection<StartupVm>();
            Processes = new ObservableCollection<ProcessVm>();
            Files = new ObservableCollection<FileVm>();
            Apps = new ObservableCollection<AppVm>();
            AdviceList = new ObservableCollection<Advice>();
            TopProcesses = new ObservableCollection<ProcessVm>();
            AppsView = CollectionViewSource.GetDefaultView(Apps);
            AppsView.Filter = delegate(object o)
            {
                var a = (AppVm)o;
                return _appFilter == "" || a.Name.IndexOf(_appFilter, StringComparison.CurrentCultureIgnoreCase) >= 0
                    || a.Publisher.IndexOf(_appFilter, StringComparison.CurrentCultureIgnoreCase) >= 0;
            };

            MaintenanceView = new ListCollectionView(Maintenance.All());
            MaintenanceView.GroupDescriptions.Add(new PropertyGroupDescription("Group"));

            AgeChoices = new List<Choice<int>> { new Choice<int>("超過 1 天", 1), new Choice<int>("超過 3 天", 3), new Choice<int>("超過 7 天", 7), new Choice<int>("超過 30 天", 30) };
            Age = AgeChoices[2];
            ModeChoices = new List<Choice<bool>> { new Choice<bool>("大型檔案", false), new Choice<bool>("重複檔案", true) };
            _mode = ModeChoices[0];
            SizeChoices = new List<Choice<long>> { new Choice<long>("1 MB 以上", 1L << 20), new Choice<long>("10 MB 以上", 10L << 20), new Choice<long>("100 MB 以上", 100L << 20), new Choice<long>("500 MB 以上", 500L << 20), new Choice<long>("1 GB 以上", 1L << 30) };
            _minSize = SizeChoices[2];
            PlaceChoices = new ObservableCollection<Choice<string>> { new Choice<string>("我的使用者資料夾", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) };
            foreach (var d in DriveInfo.GetDrives().Where(delegate(DriveInfo x) { return x.DriveType == DriveType.Fixed && x.IsReady; }))
                PlaceChoices.Add(new Choice<string>("整個 " + d.Name.TrimEnd('\\') + " 磁碟", d.Name));
            _place = PlaceChoices[0];

            GoClean = new Command(delegate { SelectedPage = Advisor.PageClean; ScanClean(); }, idle);
            GoPage = new Command(delegate(object p) { SelectedPage = Convert.ToInt32(p); }, null);
            Scan = new Command(ScanClean, idle);
            Clean = new Command(RunClean, delegate { return !IsBusy && Selected().Any(); });
            OpenLogs = new Command(delegate { Directory.CreateDirectory(AppPaths.Logs); Open(AppPaths.Logs); });
            ApplyRecommended = new Command(RunApplyRecommended, delegate { return !IsBusy && Tweaks.Any(delegate(TweakVm t) { return t.Recommended && t.CanApply; }); });
            RestoreAll = new Command(RunRestoreAll, delegate { return !IsBusy && Tweaks.Any(delegate(TweakVm t) { return t.CanRestore; }); });
            ReloadStartup = new Command(LoadStartup, idle);
            ReloadProcesses = new Command(LoadProcesses);
            BrowseFolder = new Command(PickPlace, idle);
            ScanFiles = new Command(RunFileScan, idle);
            SelectDuplicates = new Command(MarkDuplicates, delegate { return !IsBusy && Files.Any(delegate(FileVm f) { return f.Group > 0; }); });
            RecycleFiles = new Command(RunRecycle, delegate { return !IsBusy && Files.Any(delegate(FileVm f) { return f.Selected; }); });
            ReloadApps = new Command(LoadApps, idle);
            CopyHardware = new Command(delegate() { _ui.Copy(_hw.ToText()); Status = "已複製硬體資訊，可以直接貼上。"; }, delegate() { return _hw != null; });
            RunMaintenance = new Command(StartMaintenance, null);
            Cancel = new Command(delegate() { if (_cts != null) _cts.Cancel(); }, delegate() { return CanStop; });
        }

        // ---------- 共用 ----------
        private int _page;
        public int SelectedPage
        {
            get { return _page; }
            set
            {
                if (!Set(ref _page, value, "SelectedPage")) return;
                if (value == Advisor.PageProcesses) LoadProcesses();
                if (value == PageApps && Apps.Count == 0) { if (IsBusy) _appsPending = true; else LoadApps(); }
            }
        }
        private const int PageApps = 6;
        /// <summary>開啟軟體頁時正忙著別的工作，等工作結束後再載入清單。</summary>
        private bool _appsPending;

        private bool _busy;
        public bool IsBusy { get { return _busy; } private set { if (Set(ref _busy, value, "IsBusy", "CanStop")) CommandManager.InvalidateRequerySuggested(); } }
        /// <summary>目前的工作會檢查取消要求，所以可以顯示「停止」。</summary>
        public bool CanStop { get { return _busy && _kind == WorkKind.Stoppable; } }
        /// <summary>正在變更系統，中途關閉視窗可能只做了一半。</summary>
        public bool MustFinish { get { return _busy && _kind == WorkKind.Change; } }
        private WorkKind _kind;
        private string _status = "";
        public string Status { get { return _status; } set { Set(ref _status, value, "Status"); } }
        public string Version { get { return "版本 " + typeof(MainViewModel).Assembly.GetName().Version.ToString(3); } }
        private string _summary = "正在讀取硬體資訊";
        public string Summary { get { return _summary; } set { Set(ref _summary, value, "Summary"); } }

        /// <summary>在背景執行工作；同一時間只跑一件，錯誤一律顯示給使用者。</summary>
        private async void Work<T>(WorkKind kind, string status, Func<CancellationToken, T> work, Action<T> done)
        {
            if (IsBusy) return;
            _kind = kind;
            IsBusy = true;
            Status = status;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            string failure = null;
            bool finished = false;
            T result = default(T);
            try
            {
                result = await Task.Run(delegate { return work(token); });
                finished = true;
            }
            catch (OperationCanceledException) { Status = "已停止。"; }
            catch (UserException ex) { failure = ex.Message; }
            catch (Exception ex) { failure = "發生未預期的錯誤：" + ex.Message; }
            // 先解除忙碌再呼叫 done，因為 done 可能接著啟動下一件工作。
            IsBusy = false;
            if (finished) { Status = ""; done(result); }
            else if (failure != null) { Status = failure; _ui.Show(failure); }
            if (_appsPending && !IsBusy)
            {
                _appsPending = false;
                if (SelectedPage == PageApps && Apps.Count == 0) LoadApps();
            }
        }

        private void Try(Action action)
        {
            try { action(); }
            catch (UserException ex) { Status = ex.Message; _ui.Show(ex.Message); }
        }

        private void Open(string target) { Try(delegate { Launcher.Open(target, "", false); }); }

        private void Post(Action action)
        {
            var app = _dispatcher;
            if (app != null && !app.HasShutdownStarted) app.BeginInvoke(action);
        }
        private System.Windows.Threading.Dispatcher _dispatcher;

        public ICommand GoClean { get; private set; }
        public ICommand GoPage { get; private set; }
        public ICommand Scan { get; private set; }
        public ICommand Clean { get; private set; }
        public ICommand OpenLogs { get; private set; }
        public ICommand ApplyRecommended { get; private set; }
        public ICommand RestoreAll { get; private set; }
        public ICommand ReloadStartup { get; private set; }
        public ICommand ReloadProcesses { get; private set; }
        public ICommand BrowseFolder { get; private set; }
        public ICommand ScanFiles { get; private set; }
        public ICommand SelectDuplicates { get; private set; }
        public ICommand RecycleFiles { get; private set; }
        public ICommand ReloadApps { get; private set; }
        public ICommand CopyHardware { get; private set; }
        public ICommand RunMaintenance { get; private set; }
        public ICommand Cancel { get; private set; }

        /// <summary>視窗顯示後呼叫：載入清單並開始監看。</summary>
        public void Start()
        {
            _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            LoadCleanTargets();
            RefreshTweaks();
            LoadStartup();
            _samplerThread = new Thread(SampleLoop) { IsBackground = true, Name = "sampler" };
            _samplerThread.Start();
            Task.Run(delegate
            {
                HardwareReport hw = null;
                string error = null;
                try { hw = PCBooster.Hardware.Read(); }
                catch (Exception ex) { error = ex.Message; }
                Post(delegate
                {
                    if (hw == null) { Summary = "無法讀取硬體資訊：" + error; return; }
                    _hw = hw;
                    Summary = hw.Summary;
                    var view = new ListCollectionView(hw.Items);
                    view.GroupDescriptions.Add(new PropertyGroupDescription("Group"));
                    HardwareView = view;
                    Raise("HardwareView");
                    UpdateAdvice();
                    CommandManager.InvalidateRequerySuggested();
                });
            });
        }

        /// <summary>視窗切回前景時呼叫。</summary>
        public void OnActivated()
        {
            if (_dispatcher != null && !MustFinish) RefreshTweaks();
        }

        public void Stop()
        {
            _stopping = true;
            if (_cts != null) _cts.Cancel();
        }

        // ---------- 總覽 ----------
        public ObservableCollection<Advice> AdviceList { get; private set; }
        public ObservableCollection<ProcessVm> TopProcesses { get; private set; }
        public bool NoAdvice { get { return _snap != null && _hw != null && AdviceList.Count == 0; } }
        public double[] CpuHistory { get; private set; }
        public double[] GpuHistory { get; private set; }
        public string CpuText { get; private set; }
        public string CpuDetail { get; private set; }
        public string GpuText { get; private set; }
        public string GpuDetail { get; private set; }
        public string MemoryText { get; private set; }
        public string MemoryDetail { get; private set; }
        public double MemoryPercent { get; private set; }
        public string DiskText { get; private set; }
        public string DiskDetail { get; private set; }
        public double DiskPercent { get; private set; }
        /// <summary>給圓環與工作列圖示用的數值。讀不到 GPU 時為 0。</summary>
        public double CpuPercent { get; private set; }
        public double GpuPercent { get; private set; }
        public string TopProcessText { get; private set; }

        private void SampleLoop()
        {
            try
            {
                using (var sampler = new Sampler())
                {
                    while (!_stopping)
                    {
                        Thread.Sleep(2000);
                        if (_stopping) break;
                        var s = sampler.Read();
                        Post(delegate { Accept(s); });
                    }
                }
            }
            catch (Exception ex)
            {
                Post(delegate { Status = "監看功能已停止：" + ex.Message; });
            }
        }

        private static double[] Push(List<double> history, double value)
        {
            history.Add(value);
            if (history.Count > HistoryLength) history.RemoveAt(0);
            return history.ToArray();
        }

        public void Accept(Snapshot s)
        {
            _snap = s;
            CpuText = s.CpuLoad.ToString("0") + "%";
            CpuDetail = s.CpuGhz.HasValue ? s.CpuGhz.Value.ToString("0.0") + " GHz" : "";
            CpuHistory = Push(_cpuHistory, s.CpuLoad);

            GpuText = s.Gpu.Load.HasValue ? s.Gpu.Load.Value.ToString("0") + "%" : "無法讀取";
            var parts = new List<string>();
            if (s.Gpu.Temperature.HasValue) parts.Add(s.Gpu.Temperature.Value.ToString("0") + " °C");
            if (s.Gpu.ClockMhz.HasValue) parts.Add(s.Gpu.ClockMhz.Value.ToString("0") + " MHz");
            if (s.Gpu.PowerWatts.HasValue) parts.Add(s.Gpu.PowerWatts.Value.ToString("0") + " W");
            if (s.Gpu.MemoryUsed.HasValue && s.Gpu.MemoryTotal.HasValue)
                parts.Add("顯示記憶體 " + Format.Bytes(s.Gpu.MemoryUsed.Value) + "／" + Format.Bytes(s.Gpu.MemoryTotal.Value));
            GpuDetail = string.Join("，", parts.ToArray());
            if (s.Gpu.Load.HasValue) GpuHistory = Push(_gpuHistory, s.Gpu.Load.Value);

            MemoryPercent = s.MemoryTotal > 0 ? 100.0 * s.MemoryUsed / s.MemoryTotal : 0;
            MemoryText = MemoryPercent.ToString("0") + "%";
            MemoryDetail = "已用 " + Format.Bytes(s.MemoryUsed) + "，共 " + Format.Bytes(s.MemoryTotal);
            DiskPercent = s.DiskTotal > 0 ? 100.0 * (s.DiskTotal - s.DiskFree) / s.DiskTotal : 0;
            DiskText = Format.Bytes(s.DiskFree) + " 可用";
            DiskDetail = s.DiskName + " 共 " + Format.Bytes(s.DiskTotal);
            Raise("CpuText", "CpuDetail", "CpuHistory", "GpuText", "GpuDetail", "GpuHistory", "MemoryText", "MemoryDetail", "MemoryPercent", "DiskText", "DiskDetail", "DiskPercent");

            var top = s.Processes.OrderByDescending(delegate(ProcessGroup p) { return p.Cpu; }).FirstOrDefault();
            TopProcessText = top == null ? "" : "最耗 CPU：" + top.Name + "（" + top.Cpu.ToString("0") + "%）";
            GpuPercent = s.Gpu.Load.HasValue ? s.Gpu.Load.Value : 0;
            CpuPercent = s.CpuLoad;
            Raise("TopProcessText", "GpuPercent", "CpuPercent");

            TopProcesses.Clear();
            foreach (var g in s.Processes.OrderByDescending(delegate(ProcessGroup p) { return p.Cpu; }).ThenByDescending(delegate(ProcessGroup p) { return p.Memory; }).Take(6))
                TopProcesses.Add(new ProcessVm(g, EndProcess, _idle));

            foreach (var row in Processes)
                row.Update(s.Processes.FirstOrDefault(delegate(ProcessGroup p) { return p.Name == row.Name; }));
            if (Processes.Count == 0) LoadProcesses();
            UpdateAdvice();
        }

        private void UpdateAdvice()
        {
            var off = Tweaks.Where(delegate(TweakVm t) { return t.Recommended && t.CanApply && t.StateText != "讀取中"; }).Select(delegate(TweakVm t) { return t.Name; });
            int startupOn = Startup.Count(delegate(StartupVm e) { return e.Entry.Enabled; });
            var next = Advisor.Build(_snap, _hw, off, startupOn, DateTime.Now);
            if (!next.Select(delegate(Advice a) { return a.Text; }).SequenceEqual(AdviceList.Select(delegate(Advice a) { return a.Text; })))
            {
                AdviceList.Clear();
                foreach (var a in next) AdviceList.Add(a);
            }
            Raise("NoAdvice");
        }

        // ---------- 清理 ----------
        public List<CleanGroupVm> CleanGroups { get; private set; }
        public List<Choice<int>> AgeChoices { get; private set; }
        private Choice<int> _age;
        /// <summary>改變天數後，暫存檔原本的掃描結果就不準了，要重新掃描才能清理。</summary>
        public Choice<int> Age
        {
            get { return _age; }
            set
            {
                if (!Set(ref _age, value, "Age")) return;
                foreach (var i in Items().Where(delegate(CleanItemVm x) { return x.Target.UseAge; })) i.Reset();
                UpdateCleanTotal();
                CommandManager.InvalidateRequerySuggested();
            }
        }
        private string _cleanTotal = "按「掃描」查看可以釋放多少空間。掃描不會刪除任何檔案。";
        public string CleanTotal { get { return _cleanTotal; } set { Set(ref _cleanTotal, value, "CleanTotal"); } }

        private void LoadCleanTargets()
        {
            var groups = new List<CleanGroupVm>();
            foreach (var g in Cleaner.Targets().Where(_cleaner.IsPresent).GroupBy(delegate(CleanTarget t) { return t.Category; }))
                groups.Add(new CleanGroupVm(g.Key, g.Select(delegate(CleanTarget t) { return new CleanItemVm(t); }).ToList()));
            CleanGroups = groups;
            foreach (var i in Items()) i.PropertyChanged += delegate(object s, PropertyChangedEventArgs e) { if (e.PropertyName == "Selected") UpdateCleanTotal(); };
            Raise("CleanGroups");
        }

        private IEnumerable<CleanItemVm> Items() { return CleanGroups.SelectMany(delegate(CleanGroupVm g) { return g.Items; }); }
        private IEnumerable<CleanItemVm> Selected() { return Items().Where(delegate(CleanItemVm i) { return i.Active && i.Plan != null; }); }

        private void UpdateCleanTotal()
        {
            if (Items().All(delegate(CleanItemVm i) { return i.Plan == null; })) return;
            long bytes = Selected().Sum(delegate(CleanItemVm i) { return i.Plan.Bytes; });
            int n = Selected().Count();
            bool stale = Items().Any(delegate(CleanItemVm i) { return i.Active && i.Plan == null; });
            CleanTotal = (n > 0 ? "已勾選 " + n + " 項，可釋放約 " + Format.Bytes(bytes) + "。" : stale ? "" : "沒有勾選任何項目。")
                + (stale ? "保留天數已變更，請重新掃描暫存檔。" : "");
        }

        private void ScanClean() { ScanClean(null); }

        private void ScanClean(string finished)
        {
            int days = Age.Value;
            var items = Items().ToList();
            Work(WorkKind.Stoppable, "正在掃描可清理的檔案", delegate(CancellationToken ct)
            {
                return items.Select(delegate(CleanItemVm i) { return _cleaner.Scan(i.Target, days, ct); }).ToList();
            }, delegate(List<CleanPlan> plans)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    // 掃描途中改了保留天數，這次的暫存檔結果就不能用。
                    if (items[i].Target.UseAge && Age.Value != days) items[i].Reset(); else items[i].Accept(plans[i]);
                }
                UpdateCleanTotal();
                if (finished != null) CleanTotal = Status = finished;
            });
        }

        private void RunClean()
        {
            // 回收筒的內容隨時會變，清空無法復原，所以確認前重新讀取。
            foreach (var bin in Selected().Where(delegate(CleanItemVm i) { return i.Target.IsRecycleBin; }).ToList())
                bin.Accept(_cleaner.Scan(bin.Target, 0, CancellationToken.None));
            UpdateCleanTotal();
            var chosen = Selected().ToList();
            if (chosen.Count == 0) { Status = "資源回收筒是空的，沒有需要清理的項目。"; return; }
            long bytes = chosen.Sum(delegate(CleanItemVm i) { return i.Plan.Bytes; });
            string list = string.Join("\n", chosen.Select(delegate(CleanItemVm i) { return "• " + i.Name + "（" + Format.Bytes(i.Plan.Bytes) + "）"; }).ToArray());
            string warn = chosen.Any(delegate(CleanItemVm i) { return i.Target.IsRecycleBin; }) ? "\n\n包含資源回收筒，裡面的檔案清空後無法救回。" : "";
            if (chosen.Any(delegate(CleanItemVm i) { return i.Target.IsUpdateCache; }))
                warn += "\n\n清理 Windows 更新下載暫存時，會要求系統管理員授權，並暫停 Windows 更新相關服務，清完再恢復。";
            if (!_ui.Confirm("要永久刪除以下項目嗎？共約 " + Format.Bytes(bytes) + "，刪除後無法復原。\n\n" + list + warn, "刪除")) return;
            int days = Age.Value;
            Work(WorkKind.Stoppable, "正在清理", delegate(CancellationToken ct)
            {
                var total = new CleanResult();
                var notes = new List<string>();
                var log = new CleanLog();
                using (log)
                {
                    foreach (var i in chosen)
                    {
                        if (ct.IsCancellationRequested) { notes.Add("已提前停止"); break; }
                        // 某一項失敗或中途停止時，前面已經刪除的數量仍然要回報。
                        CleanResult r;
                        try { r = _cleaner.Clean(i.Target, days, log, ct); }
                        catch (OperationCanceledException) { notes.Add("已提前停止"); break; }
                        catch (UserException ex) { notes.Add(i.Name + "：" + ex.Message.TrimEnd('。')); continue; }
                        catch (IOException ex) { notes.Add(i.Name + "：" + ex.Message.TrimEnd('。', '.')); continue; }
                        catch (UnauthorizedAccessException ex) { notes.Add(i.Name + "：" + ex.Message.TrimEnd('。', '.')); continue; }
                        total.FreedBytes += r.FreedBytes;
                        total.Deleted += r.Deleted;
                        total.Skipped += r.Skipped;
                        if (r.Message != null) notes.Add(i.Name + "：" + r.Message);
                    }
                }
                if (!log.Complete) notes.Add("磁碟空間不足或無法寫入，清理紀錄不完整");
                total.Message = string.Join("；", notes.ToArray());
                return total;
            }, delegate(CleanResult r)
            {
                string text = "已釋放 " + Format.Bytes(r.FreedBytes) + "，刪除 " + Format.Count(r.Deleted) + " 個檔案"
                    + (r.Skipped > 0 ? "，略過 " + Format.Count(r.Skipped) + " 個使用中的檔案" : "") + "。" + (r.Message == "" ? "" : r.Message + "。");
                // 舊的數字已經不準。先把結果寫在頁面上，接下來的重新掃描被停止時也看得到。
                foreach (var i in Items()) i.Reset();
                CleanTotal = text;
                ScanClean(text);
            });
        }

        // ---------- 效能 ----------
        public List<TweakVm> Tweaks { get; private set; }

        private void RefreshTweaks()
        {
            foreach (var t in Tweaks)
            {
                try
                {
                    var s = t.Tweak.GetState();
                    t.Supported = s.Supported;
                    t.On = s.On;
                    t.StateText = s.Detail;
                }
                catch (UserException ex) { t.Supported = false; t.StateText = ex.Message; }
                try { t.CanRestore = _tweaks.CanRestore(t.Tweak); }
                catch (UserException ex) { t.CanRestore = false; Status = ex.Message; }
            }
            CommandManager.InvalidateRequerySuggested();
            UpdateAdvice();
        }

        private void ApplyTweak(TweakVm t)
        {
            Work(WorkKind.Change, "正在套用「" + t.Name + "」", delegate(CancellationToken ct) { _tweaks.Apply(t.Tweak); return true; }, delegate(bool ok)
            {
                RefreshTweaks();
                Status = "已套用「" + t.Name + "」" + (t.Tweak.NeedsRestart ? "，重新開機後生效。" : "。");
            });
        }

        private void RestoreTweak(TweakVm t)
        {
            Work(WorkKind.Change, "正在還原「" + t.Name + "」", delegate(CancellationToken ct) { _tweaks.Restore(t.Tweak); return true; }, delegate(bool ok)
            {
                RefreshTweaks();
                Status = "「" + t.Name + "」已還原成套用前的設定" + (t.Tweak.NeedsRestart ? "，重新開機後生效。" : "。");
            });
        }

        private void Batch(string verb, List<TweakVm> list, Action<Tweak> action)
        {
            Work(WorkKind.Change, "正在" + verb, delegate(CancellationToken ct)
            {
                var failed = new List<string>();
                foreach (var t in list)
                {
                    try { action(t.Tweak); }
                    catch (Exception ex) { failed.Add("• " + t.Name + "：" + ex.Message); }
                }
                return failed;
            }, delegate(List<string> failed)
            {
                RefreshTweaks();
                Status = "已" + verb + " " + (list.Count - failed.Count) + " 項" + (failed.Count > 0 ? "，" + failed.Count + " 項失敗。" : "。");
                if (failed.Count > 0) _ui.Show("以下項目沒有完成：\n\n" + string.Join("\n", failed.ToArray()));
            });
        }

        private void RunApplyRecommended()
        {
            var list = Tweaks.Where(delegate(TweakVm t) { return t.Recommended && t.CanApply; }).ToList();
            string names = string.Join("\n", list.Select(delegate(TweakVm t) { return "• " + t.Name; }).ToArray());
            if (_ui.Confirm("要套用以下設定嗎？原本的設定會先存起來，隨時可以還原。\n\n" + names, "套用")) Batch("套用", list, _tweaks.Apply);
        }

        private void RunRestoreAll() { Batch("還原", Tweaks.Where(delegate(TweakVm t) { return t.CanRestore; }).ToList(), _tweaks.Restore); }

        // ---------- 開機啟動 ----------
        public ObservableCollection<StartupVm> Startup { get; private set; }

        private void LoadStartup()
        {
            Try(delegate
            {
                var list = _startup.List();
                Startup.Clear();
                foreach (var e in list) Startup.Add(new StartupVm(e, ToggleStartup, _idle));
                UpdateAdvice();
            });
        }

        private void ToggleStartup(StartupVm row)
        {
            bool enable = !row.Entry.Enabled;
            Work(WorkKind.Change, "正在變更「" + row.Name + "」", delegate(CancellationToken ct) { _startup.SetEnabled(row.Entry, enable); return true; }, delegate(bool ok)
            {
                int i = Startup.IndexOf(row);
                if (i >= 0) Startup[i] = new StartupVm(row.Entry, ToggleStartup, _idle);
                UpdateAdvice();
                Status = "「" + row.Name + "」已" + (enable ? "啟用，下次開機會自動啟動。" : "停用，下次開機不會自動啟動。");
            });
        }

        // ---------- 執行中程式 ----------
        public ObservableCollection<ProcessVm> Processes { get; private set; }
        public bool SortByMemory { get { return _sortByMemory; } set { if (Set(ref _sortByMemory, value, "SortByMemory", "SortByCpu")) LoadProcesses(); } }
        public bool SortByCpu { get { return !_sortByMemory; } set { SortByMemory = !value; } }
        private bool _sortByMemory;

        // 排序只在按「重新整理」時改變，避免按下「結束」的瞬間列表跳動而按錯。
        private void LoadProcesses()
        {
            if (_snap == null) return;
            var sorted = _sortByMemory
                ? _snap.Processes.OrderByDescending(delegate(ProcessGroup p) { return p.Memory; })
                : _snap.Processes.OrderByDescending(delegate(ProcessGroup p) { return p.Cpu; }).ThenByDescending(delegate(ProcessGroup p) { return p.Memory; });
            Processes.Clear();
            foreach (var g in sorted) Processes.Add(new ProcessVm(g, EndProcess, _idle));
        }

        private void EndProcess(ProcessVm row)
        {
            var g = row.Group;
            string n = g.Count > 1 ? "（共 " + g.Count + " 個）" : "";
            if (!_ui.Confirm("要結束「" + g.Name + "」" + n + "嗎？尚未儲存的內容會遺失。", "結束")) return;
            Work(WorkKind.Change, "正在結束「" + g.Name + "」", delegate(CancellationToken ct) { return ProcessControl.End(g); }, delegate(int left)
            {
                Status = left == 0 ? "已結束「" + g.Name + "」。" : "「" + g.Name + "」還有 " + left + " 個沒有結束，可能需要系統管理員權限。";
            });
        }

        // ---------- 檔案分析 ----------
        public ObservableCollection<FileVm> Files { get; private set; }
        public List<Choice<bool>> ModeChoices { get; private set; }
        public List<Choice<long>> SizeChoices { get; private set; }
        public ObservableCollection<Choice<string>> PlaceChoices { get; private set; }
        private Choice<bool> _mode;
        private Choice<long> _minSize;
        private Choice<string> _place;
        public Choice<bool> Mode { get { return _mode; } set { Set(ref _mode, value, "Mode"); } }
        public Choice<long> MinSize { get { return _minSize; } set { Set(ref _minSize, value, "MinSize"); } }
        public Choice<string> Place { get { return _place; } set { Set(ref _place, value, "Place"); } }
        private string _fileSummary = "選擇範圍後按「掃描」。掃描只會讀取，不會變更檔案。";
        public string FileSummary { get { return _fileSummary; } set { Set(ref _fileSummary, value, "FileSummary"); } }

        private void PickPlace()
        {
            string path = _ui.PickFolder();
            if (path == null) return;
            var c = new Choice<string>(path, path);
            PlaceChoices.Add(c);
            Place = c;
        }

        private void RunFileScan()
        {
            bool dup = Mode.Value;
            string root = Place.Value;
            long min = MinSize.Value;
            long last = 0;
            Action<string> progress = delegate(string path)
            {
                long now = Environment.TickCount;
                if (Math.Abs(now - last) < 200) return;
                last = now;
                Post(delegate { if (IsBusy) Status = "正在掃描 " + path; });
            };
            Work(WorkKind.Stoppable, "正在掃描", delegate(CancellationToken ct)
            {
                return dup ? FileScan.Duplicates(root, min, ct, progress) : FileScan.Large(root, min, 500, ct, progress);
            }, delegate(List<FoundFile> found)
            {
                Files.Clear();
                foreach (var f in found) Files.Add(new FileVm(f, UpdateFileSummary, delegate(string p) { Try(delegate { Launcher.Reveal(p); }); }));
                UpdateFileSummary();
                CommandManager.InvalidateRequerySuggested();
            });
        }

        private void UpdateFileSummary()
        {
            if (Files.Count == 0) { FileSummary = "沒有找到符合條件的檔案。"; return; }
            var chosen = Files.Where(delegate(FileVm f) { return f.Selected; }).ToList();
            if (chosen.Count > 0) { FileSummary = "已選取 " + chosen.Count + " 個檔案，共 " + Format.Bytes(chosen.Sum(delegate(FileVm f) { return f.Size; })) + "。"; return; }
            int groups = Files.Select(delegate(FileVm f) { return f.Group; }).Distinct().Count();
            if (Files[0].Group > 0)
            {
                long extra = Files.GroupBy(delegate(FileVm f) { return f.Group; }).Sum(delegate(IGrouping<int, FileVm> g) { return g.First().Size * (g.Count() - 1); });
                FileSummary = "找到 " + groups + " 組重複檔案，每組只留一份可釋放 " + Format.Bytes(extra) + "。";
            }
            else FileSummary = "找到 " + Files.Count + " 個檔案，共 " + Format.Bytes(Files.Sum(delegate(FileVm f) { return f.Size; })) + (Files.Count >= 500 ? "（只列出最大的 500 個）" : "") + "。";
        }

        private void MarkDuplicates()
        {
            foreach (var g in Files.Where(delegate(FileVm f) { return f.Group > 0; }).GroupBy(delegate(FileVm f) { return f.Group; }).ToList())
            {
                bool first = true;
                foreach (var f in g) { f.Selected = !first; first = false; }
            }
        }

        private class RecycleOutcome
        {
            public readonly List<FileVm> Moved = new List<FileVm>();
            public int Changed, NoCopy, Failed;
            public bool Stopped;
        }

        private void RunRecycle()
        {
            var chosen = Files.Where(delegate(FileVm f) { return f.Selected; }).ToList();
            var files = chosen.Select(delegate(FileVm f) { return f.File; }).ToList();
            string reason = FileScan.WhyNotRecycle(files, Files.Select(delegate(FileVm f) { return f.File; }).ToList(), RecycleInfo.LimitOf);
            if (reason != null) { _ui.Show(reason); return; }
            string warn = FileScan.RecycleWarning(files, RecycleInfo.LimitOf, delegate(string root) { return RecycleInfo.Query(root).Bytes; });
            string names = string.Join("\n", chosen.Take(8).Select(delegate(FileVm f) { return "• " + f.Name; }).ToArray()) + (chosen.Count > 8 ? "\n…以及另外 " + (chosen.Count - 8) + " 個" : "");
            if (!_ui.Confirm("要把這 " + chosen.Count + " 個檔案移到資源回收筒嗎？在回收筒清空或裝滿之前，都可以從回收筒還原。\n\n" + names + (warn == "" ? "" : "\n\n" + warn), "移到回收筒")) return;

            var kept = Files.Where(delegate(FileVm f) { return !f.Selected; }).Select(delegate(FileVm f) { return f.File; }).ToList();
            IntPtr owner = _ui.Handle;
            Work(WorkKind.Stoppable, "正在移到資源回收筒", delegate(CancellationToken ct)
            {
                var r = new RecycleOutcome();
                foreach (var f in chosen)
                {
                    if (ct.IsCancellationRequested) { r.Stopped = true; break; }
                    if (!FileScan.Unchanged(f.File)) r.Changed++;
                    else if (!FileScan.HasKeptCopy(f.File, kept)) r.NoCopy++;
                    else if (Native.MoveToRecycleBin(f.File.Path, owner)) r.Moved.Add(f);
                    else r.Failed++;
                }
                return r;
            }, delegate(RecycleOutcome r)
            {
                foreach (var f in r.Moved) Files.Remove(f);
                UpdateFileSummary();
                Status = "已將 " + r.Moved.Count + " 個檔案移到資源回收筒" + (r.Changed > 0 ? "，" + r.Changed + " 個在掃描後有變動所以保留" : "")
                    + (r.NoCopy > 0 ? "，" + r.NoCopy + " 個因為同組要保留的那一份已經不在或有變動所以保留，請重新掃描" : "")
                    + (r.Failed > 0 ? "，" + r.Failed + " 個無法移動" : "") + (r.Stopped ? "，已提前停止" : "") + "。";
            });
        }
        // ---------- 軟體 ----------
        public ObservableCollection<AppVm> Apps { get; private set; }
        public ICollectionView AppsView { get; private set; }
        private string _appFilter = "";
        public string AppFilter { get { return _appFilter; } set { if (Set(ref _appFilter, value ?? "", "AppFilter")) AppsView.Refresh(); } }

        private void LoadApps()
        {
            Work(WorkKind.Read, "正在讀取已安裝的軟體", delegate(CancellationToken ct) { return Software.List(); }, delegate(List<InstalledApp> list)
            {
                Apps.Clear();
                foreach (var a in list) Apps.Add(new AppVm(a, RemoveApp));
                Status = "共 " + list.Count + " 個軟體，依佔用空間排序。";
            });
        }

        private void RemoveApp(AppVm a)
        {
            if (!_ui.Confirm("要開啟「" + a.Name + "」的解除安裝程式嗎？接下來會由該軟體自己的移除畫面引導。", "開啟")) return;
            Try(delegate
            {
                Software.Uninstall(a.App);
                Status = "已開啟「" + a.Name + "」的解除安裝程式。完成後按「重新整理」更新清單。";
            });
        }

        // ---------- 硬體與維護 ----------
        public ICollectionView HardwareView { get; private set; }
        public ListCollectionView MaintenanceView { get; private set; }

        private void StartMaintenance(object o)
        {
            var item = (MaintenanceItem)o;
            Try(delegate { Maintenance.Run(item); Status = "已開啟「" + item.Name + "」。"; });
        }
    }
}
