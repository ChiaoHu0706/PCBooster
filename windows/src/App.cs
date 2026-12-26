using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;

namespace PCBooster
{
    /// <summary>最近兩分鐘的使用率折線圖，固定 0 到 100%。滑鼠移上去會顯示該時間點的數值。</summary>
    public class HistoryChart : FrameworkElement
    {
        private const int Capacity = 60, SecondsPerSample = 2;
        private const double Left = 34, Top = 8, Right = 10, Bottom = 20;
        private double? _mouse;

        public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register("Values", typeof(double[]), typeof(HistoryChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public double[] Values { get { return (double[])GetValue(ValuesProperty); } set { SetValue(ValuesProperty, value); } }

        // 顏色由 Theme.xaml 的樣式指定，會跟著淺色與深色模式改變。
        public static readonly DependencyProperty SeriesProperty = Color("Series"), LabelProperty = Color("Label"), StrongProperty = Color("Strong"),
            RuleProperty = Color("Rule"), SurfaceProperty = Color("Surface");
        public Brush Series { get { return (Brush)GetValue(SeriesProperty); } set { SetValue(SeriesProperty, value); } }
        public Brush Label { get { return (Brush)GetValue(LabelProperty); } set { SetValue(LabelProperty, value); } }
        public Brush Strong { get { return (Brush)GetValue(StrongProperty); } set { SetValue(StrongProperty, value); } }
        public Brush Rule { get { return (Brush)GetValue(RuleProperty); } set { SetValue(RuleProperty, value); } }
        public Brush Surface { get { return (Brush)GetValue(SurfaceProperty); } set { SetValue(SurfaceProperty, value); } }

        private static DependencyProperty Color(string name)
        {
            return DependencyProperty.Register(name, typeof(Brush), typeof(HistoryChart), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
        }

        private static Pen Stroke(Brush b, double w)
        {
            return new Pen(b, w) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        }

        private FormattedText Text(string s, Brush brush)
        {
            var face = new Typeface(System.Windows.Documents.TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        protected override void OnMouseMove(MouseEventArgs e) { _mouse = e.GetPosition(this).X; InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { _mouse = null; InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth - Left - Right, h = ActualHeight - Top - Bottom;
            if (w <= 0 || h <= 0) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            Pen grid = Stroke(Rule, 1), line = Stroke(Series, 2), cross = Stroke(Label, 1);
            foreach (int v in new[] { 0, 50, 100 })
            {
                double y = Math.Round(Top + h * (1 - v / 100.0)) + 0.5;
                dc.DrawLine(grid, new Point(Left, y), new Point(Left + w, y));
                var t = Text(v + "%", Label);
                dc.DrawText(t, new Point(Left - 6 - t.Width, y - t.Height / 2));
            }
            dc.DrawText(Text("2 分鐘前", Label), new Point(Left, Top + h + 4));
            var now = Text("現在", Label);
            dc.DrawText(now, new Point(Left + w - now.Width, Top + h + 4));

            var data = Values;
            if (data == null || data.Length == 0) return;
            double step = w / (Capacity - 1);
            Func<int, Point> at = delegate(int i) { return new Point(Left + w - (data.Length - 1 - i) * step, Top + h * (1 - data[i] / 100)); };
            if (data.Length > 1)
            {
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(at(0), false, false);
                    g.PolyLineTo(Enumerable.Range(1, data.Length - 1).Select(at).ToList(), true, true);
                }
                var area = new StreamGeometry();
                using (var g = area.Open())
                {
                    g.BeginFigure(new Point(at(0).X, Top + h), true, true);
                    g.PolyLineTo(Enumerable.Range(0, data.Length).Select(at).ToList(), true, true);
                    g.LineTo(new Point(at(data.Length - 1).X, Top + h), true, true);
                }
                dc.PushOpacity(0.12);
                dc.DrawGeometry(Series, null, area);
                dc.Pop();
                dc.DrawGeometry(null, line, path);
            }
            int index = data.Length - 1;
            if (_mouse.HasValue)
            {
                index = Math.Max(0, Math.Min(data.Length - 1, data.Length - 1 - (int)Math.Round((Left + w - _mouse.Value) / step)));
                dc.DrawLine(cross, new Point(at(index).X, Top), new Point(at(index).X, Top + h));
            }
            var p = at(index);
            dc.DrawEllipse(Surface, null, p, 6, 6);
            dc.DrawEllipse(Series, null, p, 4, 4);
            if (_mouse.HasValue)
            {
                int ago = (data.Length - 1 - index) * SecondsPerSample;
                var tip = Text(data[index].ToString("0") + "%  " + (ago == 0 ? "現在" : ago + " 秒前"), Strong);
                double x = Math.Max(Left, Math.Min(Left + w - tip.Width - 12, p.X + 10));
                dc.DrawRoundedRectangle(Surface, grid, new Rect(x, Top, tip.Width + 12, tip.Height + 6), 6, 6);
                dc.DrawText(tip, new Point(x + 6, Top + 3));
            }
        }
    }

    public class WindowDialogs : IDialogs
    {
        private readonly Window _owner;
        public WindowDialogs(Window owner) { _owner = owner; }

        public IntPtr Handle { get { return new WindowInteropHelper(_owner).Handle; } }

        public bool Confirm(string message, string yes)
        {
            var dialog = (Window)MainWindowFactory.Load("ConfirmDialog.xaml");
            dialog.Owner = _owner;
            WindowTheme.Attach(dialog, false);
            ((System.Windows.Controls.TextBlock)dialog.FindName("Message")).Text = message;
            var ok = (System.Windows.Controls.Button)dialog.FindName("Yes");
            ok.Content = yes;
            ok.Click += delegate { dialog.DialogResult = true; };
            return dialog.ShowDialog() == true;
        }

        public void Show(string message) { MessageBox.Show(_owner, message, "PCBooster", MessageBoxButton.OK, MessageBoxImage.Information); }

        public string PickFolder()
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = "選擇要掃描的資料夾", ShowNewFolderButton = false })
                return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
        }

        public void Copy(string text) { Clipboard.SetText(text); }
    }

    public static class MainWindowFactory
    {
        /// <summary>介面定義內嵌在執行檔裡，所以只需要攜帶一個 EXE。</summary>
        public static object Load(string resource)
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream(resource))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string xaml = reader.ReadToEnd().Replace("$ASSEMBLY$", asm.GetName().Name);
                return XamlReader.Parse(xaml);
            }
        }

        public static Window Create(Func<Window, MainViewModel> model)
        {
            var window = (Window)Load("MainWindow.xaml");
            var theme = WindowTheme.Attach(window, true);
            using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                if (icon != null) window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(icon, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var vm = model(window);
            window.DataContext = vm;
            // WPF 不會自己通知螢幕閱讀器狀態列有新訊息。掃描時訊息變得很快，所以停下來半秒才播報。
            var status = (UIElement)window.FindName("StatusText");
            var announce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
            announce.Tick += delegate
            {
                announce.Stop();
                if (vm.Status != "") UIElementAutomationPeer.CreatePeerForElement(status).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            };
            vm.PropertyChanged += delegate(object s, System.ComponentModel.PropertyChangedEventArgs e)
            {
                // 「關閉透明效果」是直接改設定，系統不會通知，所以動作完成後自己再檢查一次外觀。
                if (e.PropertyName == "IsBusy" && !vm.IsBusy) theme.Refresh(false);
                if (e.PropertyName == "Status") { announce.Stop(); announce.Start(); }
            };
            FitToScreen(window);
            window.Loaded += delegate { vm.Start(); };
            // 使用者可能剛從 Windows 設定改完同一個項目回來，所以每次切回視窗都重新讀取狀態。
            window.Activated += delegate { vm.OnActivated(); };
            window.Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!vm.MustFinish) return;
                e.Cancel = true;
                vm.Status = "目前的動作還沒完成，完成後才能關閉視窗。";
            };
            window.Closed += delegate { announce.Stop(); vm.Stop(); };
            return window;
        }

        /// <summary>螢幕太小或縮放比例太高時縮小視窗，避免標題列和下方按鈕跑到畫面外。</summary>
        private static void FitToScreen(Window w)
        {
            var area = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(w);
            double width = area.Width / dpi.DpiScaleX, height = area.Height / dpi.DpiScaleY;
            w.MinWidth = Math.Min(w.MinWidth, width);
            w.MinHeight = Math.Min(w.MinHeight, height);
            w.Width = Math.Min(w.Width, width);
            w.Height = Math.Min(w.Height, height);
        }

        public static MainViewModel RealModel(Window w)
        {
            return new MainViewModel(new WindowDialogs(w), new Cleaner(CleanEnvironment.Current()),
                new TweakManager(new BackupStore(AppPaths.Backup)), new StartupManager());
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main()
        {
            bool first;
            using (var mutex = new Mutex(true, @"Local\PCBooster-7C1E", out first))
            {
                if (!first)
                {
                    MessageBox.Show("PCBooster 已經在執行了。", "PCBooster", MessageBoxButton.OK, MessageBoxImage.Information);
                    return 0;
                }
                try
                {
                    var app = new Application();
                    app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
                    {
                        Report(e.Exception);
                        e.Handled = true;
                    };
                    return app.Run(MainWindowFactory.Create(MainWindowFactory.RealModel));
                }
                catch (Exception ex)
                {
                    Report(ex);
                    return 1;
                }
            }
        }

        private static void Report(Exception ex)
        {
            string where = "";
            try
            {
                Directory.CreateDirectory(AppPaths.Logs);
                string path = Path.Combine(AppPaths.Logs, "error.log");
                File.AppendAllText(path, DateTime.Now.ToString("s") + "\r\n" + ex + "\r\n\r\n", Encoding.UTF8);
                where = "\n\n詳細內容已存到：" + path;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            MessageBox.Show("程式發生錯誤：" + ex.Message + where, "PCBooster", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
