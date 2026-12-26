using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PCBooster
{
    /// <summary>
    /// 視窗的樣式與顏色。放在 Window.Resources 裡使用：樣式固定，顏色依系統的淺色、深色或高對比設定替換。
    /// </summary>
    public class ThemeResources : ResourceDictionary
    {
        private readonly ResourceDictionary _theme;

        public ThemeResources()
        {
            _theme = (ResourceDictionary)MainWindowFactory.Load("Theme.xaml");
            MergedDictionaries.Add(_theme);
            MergedDictionaries.Add(new ResourceDictionary());
            Use("Light");
        }

        public string Palette { get; private set; }

        /// <summary>換成 Theme.xaml 裡的 Light、Dark 或 Contrast。畫面以 DynamicResource 取用，會立即更新。</summary>
        public void Use(string palette)
        {
            Palette = palette;
            // 高對比的內容在載入時就固定成當時的系統顏色，所以每次都要重新載入，才會是使用者現在的設定。
            var source = palette == "Contrast" ? (ResourceDictionary)MainWindowFactory.Load("Theme.xaml") : _theme;
            MergedDictionaries[1] = (ResourceDictionary)source[palette];
        }

        public Color ColorOf(string key) { return ((SolidColorBrush)this[key]).Color; }
    }

    /// <summary>讓視窗跟隨 Windows 的外觀設定，包含標題列。設定改變時立即更新，不需要重新啟動。</summary>
    public class WindowTheme
    {
        private const string PersonalizeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        // 各項視窗效果最早支援的 Windows 組建編號
        private const int DarkTitleBuild = 18985, CaptionColorBuild = 22000, BackdropBuild = 22621;

        /// <summary>測試時指定調色盤，不受這台電腦的設定影響；同時停用半透明材質，擷取的畫面才會一致。</summary>
        internal static string ForcedPalette = null;

        private readonly Window _window;
        private readonly ThemeResources _resources;
        private readonly bool _translucent;
        private HwndSource _source;
        private string _applied;

        /// <param name="translucent">邊欄可以使用半透明材質的視窗才傳入 true。</param>
        public static WindowTheme Attach(Window window, bool translucent) { return new WindowTheme(window, translucent); }

        private WindowTheme(Window window, bool translucent)
        {
            _window = window;
            _translucent = translucent;
            _resources = (ThemeResources)window.Resources;
            Refresh(false);
            window.SourceInitialized += delegate
            {
                _source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                _source.AddHook(OnMessage);
                _applied = null;
                Refresh(false);
            };
        }

        private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
        {
            const int WM_SYSCOLORCHANGE = 0x15, WM_SETTINGCHANGE = 0x1A, WM_THEMECHANGED = 0x31A;
            // 用較低的優先順序，等 WPF 自己先更新系統顏色。
            if (message == WM_SETTINGCHANGE || message == WM_THEMECHANGED || message == WM_SYSCOLORCHANGE)
                _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { Refresh(true); }));
            return IntPtr.Zero;
        }

        private static int Read(string name, int fallback)
        {
            try { return Registry.GetValue(PersonalizeKey, name, fallback) as int? ?? fallback; }
            catch (SecurityException) { return fallback; }
            catch (System.IO.IOException) { return fallback; }
        }

        internal static string SystemPalette()
        {
            return ForcedPalette ?? (SystemParameters.HighContrast ? "Contrast" : Read("AppsUseLightTheme", 1) == 0 ? "Dark" : "Light");
        }

        /// <summary>Windows 11 22H2 以上、使用者開啟透明效果，而且畫面由顯示卡繪製時，才使用半透明材質。</summary>
        private bool CanBlur(string palette)
        {
            return _translucent && ForcedPalette == null && palette != "Contrast" && Environment.OSVersion.Version.Build >= BackdropBuild
                && Read("EnableTransparency", 1) != 0 && RenderCapability.Tier >> 16 >= 2 && !SystemParameters.IsRemoteSession;
        }

        /// <param name="colors">系統顏色可能改變時傳入 true。高對比的顏色由使用者自訂，名稱相同時內容也可能不同，要重新套用。</param>
        public void Refresh(bool colors)
        {
            string palette = SystemPalette();
            bool blur = CanBlur(palette);
            string state = palette + blur;
            if (state == _applied && !(colors && palette == "Contrast")) return;
            _applied = state;
            _resources.Use(palette);
            if (_source == null || _source.IsDisposed) return;

            int build = Environment.OSVersion.Version.Build;
            if (build >= DarkTitleBuild) Native.SetWindowAttribute(_source.Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, palette == "Dark" ? 1 : 0);
            if (_translucent && build >= BackdropBuild) blur = SetBackdrop(blur);
            // 一般情況下標題列和邊欄同色；使用半透明材質或高對比時交給系統決定。
            var chrome = _resources.ColorOf(_translucent ? "Sidebar" : "Window");
            if (build >= CaptionColorBuild)
                Native.SetWindowAttribute(_source.Handle, Native.DWMWA_CAPTION_COLOR,
                    blur || palette == "Contrast" ? Native.DWMWA_COLOR_DEFAULT : chrome.R | chrome.G << 8 | chrome.B << 16);
        }

        /// <summary>開啟或關閉半透明材質。系統不接受時維持不透明，傳回實際結果。</summary>
        private bool SetBackdrop(bool on)
        {
            const int None = 1, Mica = 2;
            bool ok = Native.SetWindowAttribute(_source.Handle, Native.DWMWA_SYSTEMBACKDROP_TYPE, on ? Mica : None) && on;
            // 材質要延伸到整個視窗，WPF 的底色也要透明，才看得到。
            ok = Native.ExtendFrame(_source.Handle, ok ? -1 : 0) && ok;
            _source.CompositionTarget.BackgroundColor = ok ? Colors.Transparent : _resources.ColorOf("Window");
            if (ok)
            {
                _window.Background = Brushes.Transparent;
                _resources["Sidebar"] = Brushes.Transparent;
            }
            else
            {
                _window.SetResourceReference(Control.BackgroundProperty, "Window");
                _resources.Remove("Sidebar");
            }
            return ok;
        }
    }

    /// <summary>
    /// 側邊欄的頁籤。內容區有了 PART_SelectedContentHost 這個名稱，螢幕閱讀器才讀得到頁面，但 WPF 也會因此在切換頁面時，
    /// 把鍵盤焦點移到頁面的第一個按鈕。這裡讓焦點留在頁籤上，接著按空白鍵或 Enter 才不會誤觸按鈕。
    /// </summary>
    public class PageTab : TabItem
    {
        protected override void OnPreviewGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            if (e.Handled || e.NewFocus != this || IsSelected) return;
            SetCurrentValue(IsSelectedProperty, true);
            // 選取時 TabControl 可能已經設好焦點，不要再設一次。
            if (e.OldFocus != Keyboard.FocusedElement) e.Handled = true;
        }
    }

    /// <summary>控制項範本共用的附加屬性：滑過與按下的顏色、淡入和進行中的動畫、截斷文字的提示。使用者關閉 Windows 動畫時直接切換，不播放動畫。</summary>
    public static class Look
    {
        /// <summary>測試時指定是否播放動畫，不受這台電腦的設定影響。</summary>
        internal static bool? ForcedAnimation = null;
        private static bool Animated { get { return ForcedAnimation ?? SystemParameters.ClientAreaAnimation; } }

        public static readonly DependencyProperty HoverProperty = DependencyProperty.RegisterAttached("Hover", typeof(Brush), typeof(Look));
        public static Brush GetHover(DependencyObject d) { return (Brush)d.GetValue(HoverProperty); }
        public static void SetHover(DependencyObject d, Brush value) { d.SetValue(HoverProperty, value); }

        public static readonly DependencyProperty PressedProperty = DependencyProperty.RegisterAttached("Pressed", typeof(Brush), typeof(Look));
        public static Brush GetPressed(DependencyObject d) { return (Brush)d.GetValue(PressedProperty); }
        public static void SetPressed(DependencyObject d, Brush value) { d.SetValue(PressedProperty, value); }

        /// <summary>以淡入淡出顯示或隱藏一個圖層。</summary>
        public static readonly DependencyProperty ShownProperty = DependencyProperty.RegisterAttached("Shown", typeof(bool), typeof(Look), new PropertyMetadata(false, OnShown));
        public static bool GetShown(DependencyObject d) { return (bool)d.GetValue(ShownProperty); }
        public static void SetShown(DependencyObject d, bool value) { d.SetValue(ShownProperty, value); }

        private static void OnShown(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var layer = (FrameworkElement)d;
            double to = (bool)e.NewValue ? 1 : 0;
            var time = layer.TryFindResource("Motion") as Duration?;
            if (Animated && layer.IsLoaded && time.HasValue)
                layer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, time.Value) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else
            {
                layer.BeginAnimation(UIElement.OpacityProperty, null);
                layer.Opacity = to;
            }
        }

        /// <summary>只有文字放不下時才顯示提示。</summary>
        public static readonly DependencyProperty TipIfCutProperty = DependencyProperty.RegisterAttached("TipIfCut", typeof(bool), typeof(Look), new PropertyMetadata(false, OnTipIfCut));
        public static bool GetTipIfCut(DependencyObject d) { return (bool)d.GetValue(TipIfCutProperty); }
        public static void SetTipIfCut(DependencyObject d, bool value) { d.SetValue(TipIfCutProperty, value); }

        private static void OnTipIfCut(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var text = (TextBlock)d;
            text.ToolTipOpening -= SkipWhole;
            if ((bool)e.NewValue) text.ToolTipOpening += SkipWhole;
        }

        private static void SkipWhole(object sender, ToolTipEventArgs e) { e.Handled = !IsCut((TextBlock)sender); }

        internal static bool IsCut(TextBlock t)
        {
            var face = new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch);
            var full = new FormattedText(t.Text, CultureInfo.CurrentUICulture, t.FlowDirection, face, t.FontSize, Brushes.Black, VisualTreeHelper.GetDpi(t).PixelsPerDip);
            if (t.TextWrapping == TextWrapping.NoWrap || t.ActualWidth <= 0) return full.Width > t.ActualWidth + 0.5;
            full.MaxTextWidth = t.ActualWidth;
            if (!double.IsNaN(t.LineHeight)) full.LineHeight = t.LineHeight;
            return full.Height > t.ActualHeight + 0.5;
        }

        /// <summary>移動範圍的寬度，搭配 Moving 使用。</summary>
        public static readonly DependencyProperty TravelProperty = DependencyProperty.RegisterAttached("Travel", typeof(double), typeof(Look));
        public static double GetTravel(DependencyObject d) { return (double)d.GetValue(TravelProperty); }
        public static void SetTravel(DependencyObject d, double value) { d.SetValue(TravelProperty, value); }

        /// <summary>在範圍內來回移動，表示工作進行中。</summary>
        public static readonly DependencyProperty MovingProperty = DependencyProperty.RegisterAttached("Moving", typeof(bool), typeof(Look), new PropertyMetadata(false, OnMoving));
        public static bool GetMoving(DependencyObject d) { return (bool)d.GetValue(MovingProperty); }
        public static void SetMoving(DependencyObject d, bool value) { d.SetValue(MovingProperty, value); }

        private static void OnMoving(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var bar = (FrameworkElement)d;
            double room = GetTravel(bar) - bar.Width;
            var move = new TranslateTransform(room / 2, 0);
            bar.RenderTransform = move;
            if ((bool)e.NewValue && Animated)
                move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, room, TimeSpan.FromSeconds(0.9))
                {
                    AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
        }
    }
}
