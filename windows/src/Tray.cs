using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using WinForms = System.Windows.Forms;

namespace PCBooster
{
    /// <summary>
    /// 右下角工作列的小工具：圖示裡的兩根柱子顯示 CPU（藍）與 GPU（橘）使用率，
    /// 點一下彈出使用量卡片，卡片上可以開啟主視窗。關閉主視窗時程式縮到這裡繼續執行。
    /// </summary>
    public sealed class TrayWidget : IDisposable
    {
        private static readonly Color Back = Color.FromArgb(0x1C, 0x24, 0x30), CpuColor = Color.FromArgb(0x4A, 0x9E, 0xFF),
            GpuColor = Color.FromArgb(0xFF, 0x9F, 0x43), Empty = Color.FromArgb(0x5A, 0x6B, 0x80);

        private readonly Window _main;
        private readonly MainViewModel _vm;
        private readonly WinForms.NotifyIcon _icon;
        private Window _flyout;
        private IntPtr _hicon;
        private DateTime _hiddenAt;
        private bool _hintShown, _exiting, _closed, _disposed;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        public TrayWidget(Window main, MainViewModel vm)
        {
            _main = main;
            _vm = vm;
            _icon = new WinForms.NotifyIcon();
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("開啟 PCBooster", null, delegate { ShowMain(); });
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("結束 PCBooster", null, delegate { Exit(); });
            _icon.ContextMenuStrip = menu;
            _icon.MouseClick += delegate(object s, WinForms.MouseEventArgs e) { if (e.Button == WinForms.MouseButtons.Left) ToggleFlyout(); };
            Redraw();
            _icon.Visible = true;

            vm.PropertyChanged += delegate(object s, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == "CpuPercent") Redraw(); };
            main.Closing += OnMainClosing;
            main.Closed += delegate { _closed = true; Dispose(); };
        }

        private void OnMainClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_exiting || e.Cancel) return;
            // 按視窗的關閉鈕只是縮到工作列，監看繼續執行；要結束請從圖示的右鍵選單。
            e.Cancel = true;
            _main.Hide();
            if (!_hintShown)
            {
                _hintShown = true;
                _icon.ShowBalloonTip(4000, "PCBooster 仍在執行", "已縮到右下角工作列。要完全結束，請在圖示上按右鍵，選「結束 PCBooster」。", WinForms.ToolTipIcon.Info);
            }
        }

        private void ShowMain()
        {
            if (_flyout != null) _flyout.Hide();
            _main.Show();
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Activate();
        }

        private void Exit()
        {
            _exiting = true;
            _main.Close();
            if (_closed) return;
            // 有動作還沒完成時主視窗會拒絕關閉，把視窗叫出來讓使用者看到原因。
            _exiting = false;
            ShowMain();
        }

        private void ToggleFlyout()
        {
            if (_flyout != null && _flyout.IsVisible) { _flyout.Hide(); return; }
            // 卡片開著時點圖示，卡片會先因失去焦點而關閉；這一下點擊不該又把它打開。
            if ((DateTime.UtcNow - _hiddenAt).TotalMilliseconds < 400) return;
            if (_flyout == null) BuildFlyout();
            Place();
            _flyout.Show();
            _flyout.Activate();
        }

        private void BuildFlyout()
        {
            _flyout = (Window)MainWindowFactory.Load("TrayFlyout.xaml");
            _flyout.DataContext = _vm;
            _flyout.Deactivated += delegate { _flyout.Hide(); _hiddenAt = DateTime.UtcNow; };
            _flyout.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape) _flyout.Hide(); };
            ((System.Windows.Controls.Button)_flyout.FindName("Open")).Click += delegate { ShowMain(); };
        }

        /// <summary>貼著工作區右下角，也就是工作列圖示的正上方。</summary>
        private void Place()
        {
            var area = SystemParameters.WorkArea;
            var content = (FrameworkElement)_flyout.Content;
            content.Measure(new System.Windows.Size(_flyout.Width, double.PositiveInfinity));
            _flyout.Left = area.Right - _flyout.Width - 2;
            _flyout.Top = area.Bottom - content.DesiredSize.Height - 2;
        }

        private void Redraw()
        {
            double cpu = _vm.CpuPercent, gpu = _vm.GpuPercent;
            bool hasData = _vm.CpuText != null, hasGpu = _vm.GpuHistory != null && _vm.GpuHistory.Length > 0;
            int size = Math.Max(16, WinForms.SystemInformation.SmallIconSize.Width);
            float u = size / 16f;
            using (var bmp = new Bitmap(size, size))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = Rounded(new RectangleF(0.5f * u, 0.5f * u, 15f * u, 15f * u), 3.5f * u))
                    using (var b = new SolidBrush(Back)) g.FillPath(b, path);
                    Bar(g, 4f * u, 3.5f * u, 13f * u, 10f * u, hasData ? cpu : 0, CpuColor);
                    Bar(g, 8.5f * u, 3.5f * u, 13f * u, 10f * u, hasGpu ? gpu : 0, hasGpu ? GpuColor : Empty);
                }
                IntPtr handle = bmp.GetHicon();
                _icon.Icon = Icon.FromHandle(handle);
                if (_hicon != IntPtr.Zero) DestroyIcon(_hicon);
                _hicon = handle;
            }
            string tip = !hasData ? "PCBooster：讀取中"
                : "PCBooster\nCPU " + cpu.ToString("0") + "%　GPU " + (hasGpu ? gpu.ToString("0") + "%" : "無法讀取");
            _icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        private static void Bar(Graphics g, float x, float width, float bottom, float max, double percent, Color color)
        {
            float h = Math.Max(1.5f * width / 3.5f, (float)(max * Math.Max(0, Math.Min(100, percent)) / 100));
            using (var b = new SolidBrush(color))
            using (var path = Rounded(new RectangleF(x, bottom - h, width, h), Math.Min(width, h) / 3))
                g.FillPath(b, path);
        }

        private static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Max(0.1f, radius * 2);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _icon.Visible = false;
            _icon.Dispose();
            if (_hicon != IntPtr.Zero) { DestroyIcon(_hicon); _hicon = IntPtr.Zero; }
            if (_flyout != null) _flyout.Close();
        }
    }
}
