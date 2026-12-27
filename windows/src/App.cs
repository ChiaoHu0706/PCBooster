using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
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
        private static readonly Brush Ink = Frozen(0x6C, 0x6C, 0x70, 255), Strong = Frozen(0x1C, 0x1C, 0x1E, 255), Surface = Frozen(255, 255, 255, 255);
        private static readonly Pen Grid = FrozenPen(Frozen(0xE5, 0xE5, 0xEA, 255), 1), Cross = FrozenPen(Ink, 1);
        private double? _mouse;

        public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register("Values", typeof(double[]), typeof(HistoryChart),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public double[] Values { get { return (double[])GetValue(ValuesProperty); } set { SetValue(ValuesProperty, value); } }

        public static readonly DependencyProperty ColorProperty = DependencyProperty.Register("Color", typeof(Color), typeof(HistoryChart),
            new FrameworkPropertyMetadata(Color.FromRgb(0x00, 0x66, 0xE0), FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>折線的顏色，底下的填色用同一色的淡色。</summary>
        public Color Color { get { return (Color)GetValue(ColorProperty); } set { SetValue(ColorProperty, value); } }

        private static Brush Frozen(byte r, byte g, byte b, byte a) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
        private static Pen FrozenPen(Brush b, double w)
        {
            var p = new Pen(b, w) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            p.Freeze();
            return p;
        }

        private FormattedText Text(string s, Brush brush)
        {
            var face = new Typeface(new FontFamily("Segoe UI, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        protected override void OnMouseMove(MouseEventArgs e) { _mouse = e.GetPosition(this).X; InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { _mouse = null; InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth - Left - Right, h = ActualHeight - Top - Bottom;
            if (w <= 0 || h <= 0) return;
            var c = Color;
            Brush Series = Frozen(c.R, c.G, c.B, 255), Wash = Frozen(c.R, c.G, c.B, 26);
            Pen Line = FrozenPen(Series, 2);
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            foreach (int v in new[] { 0, 50, 100 })
            {
                double y = Math.Round(Top + h * (1 - v / 100.0)) + 0.5;
                dc.DrawLine(Grid, new Point(Left, y), new Point(Left + w, y));
                var t = Text(v + "%", Ink);
                dc.DrawText(t, new Point(Left - 6 - t.Width, y - t.Height / 2));
            }
            dc.DrawText(Text("2 分鐘前", Ink), new Point(Left, Top + h + 4));
            var now = Text("現在", Ink);
            dc.DrawText(now, new Point(Left + w - now.Width, Top + h + 4));

            var data = Values;
            if (data == null || data.Length == 0) return;
            double step = w / (Capacity - 1);
            Func<int, Point> at = delegate(int i) { return new Point(Left + w - (data.Length - 1 - i) * step, Top + h * (1 - data[i] / 100)); };
            if (data.Length > 1)
            {
                var line = new StreamGeometry();
                using (var g = line.Open())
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
                dc.DrawGeometry(Wash, null, area);
                dc.DrawGeometry(null, Line, line);
            }
            int index = data.Length - 1;
            if (_mouse.HasValue)
            {
                index = Math.Max(0, Math.Min(data.Length - 1, data.Length - 1 - (int)Math.Round((Left + w - _mouse.Value) / step)));
                dc.DrawLine(Cross, new Point(at(index).X, Top), new Point(at(index).X, Top + h));
            }
            var p = at(index);
            dc.DrawEllipse(Surface, null, p, 6, 6);
            dc.DrawEllipse(Series, null, p, 4, 4);
            if (_mouse.HasValue)
            {
                int ago = (data.Length - 1 - index) * SecondsPerSample;
                var tip = Text(data[index].ToString("0") + "%  " + (ago == 0 ? "現在" : ago + " 秒前"), Strong);
                double x = Math.Max(Left, Math.Min(Left + w - tip.Width - 12, p.X + 10));
                dc.DrawRoundedRectangle(Surface, Grid, new Rect(x, Top, tip.Width + 12, tip.Height + 6), 4, 4);
                dc.DrawText(tip, new Point(x + 6, Top + 3));
            }
        }
    }

    /// <summary>iOS 風格的圓環，中間顯示文字。數值 0 到 100。</summary>
    public class Ring : FrameworkElement
    {
        private static readonly Pen Track = MakePen(Color.FromRgb(0xE5, 0xE5, 0xEA));

        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register("Value", typeof(double), typeof(Ring),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty ColorProperty = DependencyProperty.Register("Color", typeof(Color), typeof(Ring),
            new FrameworkPropertyMetadata(Color.FromRgb(0x00, 0x66, 0xE0), FrameworkPropertyMetadataOptions.AffectsRender));
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register("Text", typeof(string), typeof(Ring),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        public double Value { get { return (double)GetValue(ValueProperty); } set { SetValue(ValueProperty, value); } }
        public Color Color { get { return (Color)GetValue(ColorProperty); } set { SetValue(ColorProperty, value); } }
        public string Text { get { return (string)GetValue(TextProperty); } set { SetValue(TextProperty, value); } }

        private static Pen MakePen(Color c)
        {
            var p = new Pen(new SolidColorBrush(c), 1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            return p;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double size = Math.Min(ActualWidth, ActualHeight);
            if (size <= 0) return;
            double thick = Math.Max(4, size * 0.12), r = (size - thick) / 2;
            var center = new Point(ActualWidth / 2, ActualHeight / 2);
            var track = Track.Clone(); track.Thickness = thick;
            dc.DrawEllipse(null, track, center, r, r);

            double v = Math.Max(0, Math.Min(99.9, Value));
            if (v > 0.5)
            {
                double a = v / 100 * 2 * Math.PI;
                var start = new Point(center.X, center.Y - r);
                var end = new Point(center.X + r * Math.Sin(a), center.Y - r * Math.Cos(a));
                var arc = new StreamGeometry();
                using (var g = arc.Open())
                {
                    g.BeginFigure(start, false, false);
                    g.ArcTo(end, new Size(r, r), 0, v > 50, SweepDirection.Clockwise, true, false);
                }
                var pen = MakePen(Color); pen.Thickness = thick;
                dc.DrawGeometry(null, pen, arc);
            }

            string text = Text;
            if (string.IsNullOrEmpty(text) || !text.EndsWith("%") || text.Length > 5) text = "—";
            var face = new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size * 0.24,
                new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E)), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point(center.X - ft.Width / 2, center.Y - ft.Height / 2));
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
            using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                if (icon != null) window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(icon, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var vm = model(window);
            window.DataContext = vm;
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
            window.Closed += delegate { vm.Stop(); };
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
                    MessageBox.Show("PCBooster 已經在執行了。請點右下角工作列上的 PCBooster 圖示開啟。", "PCBooster", MessageBoxButton.OK, MessageBoxImage.Information);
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
                    var window = MainWindowFactory.Create(MainWindowFactory.RealModel);
                    using (new TrayWidget(window, (MainViewModel)window.DataContext))
                        return app.Run(window);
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
