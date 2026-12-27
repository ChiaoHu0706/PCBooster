using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace PCBooster
{
    public class TweakState
    {
        public bool Supported = true;
        public bool On;
        public string Detail;
    }

    /// <summary>一項可還原的設定。Capture 取得的內容必須足以讓 Restore 完整恢復原狀。</summary>
    public abstract class Tweak
    {
        public string Id;
        public string Name;
        public string Description;
        public bool Recommended;
        public bool NeedsAdmin;
        public bool NeedsRestart;
        /// <summary>要手動調整時，可以開啟的 Windows 設定頁。</summary>
        public string SettingsUri;

        public abstract TweakState GetState();
        public abstract Dictionary<string, string> Capture();
        public abstract void Apply();
        public abstract void Restore(Dictionary<string, string> snapshot);
    }

    public class RegValue
    {
        public string Path;
        public string Name;
        public int Value;
        /// <summary>登錄值不存在時，Windows 的行為是否已等同於 Value。</summary>
        public bool MissingMeansOn;
    }

    /// <summary>HKEY_CURRENT_USER 底下的 DWORD 設定。</summary>
    public class RegistryTweak : Tweak
    {
        private const string Missing = "missing";
        public RegValue[] Values;
        public string OnText = "已套用";
        public string OffText = "未套用";

        private static string Read(RegValue v)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(v.Path))
            {
                if (key == null) return Missing;
                object raw = key.GetValue(v.Name);
                if (raw == null) return Missing;
                if (key.GetValueKind(v.Name) != RegistryValueKind.DWord)
                    throw new UserException("「" + v.Name + "」的格式和預期不同，為了安全不做變更。");
                return ((int)raw).ToString(CultureInfo.InvariantCulture);
            }
        }

        private static void Write(RegValue v, string value)
        {
            if (value == Missing)
            {
                using (var key = Registry.CurrentUser.OpenSubKey(v.Path, true))
                    if (key != null) key.DeleteValue(v.Name, false);
                return;
            }
            using (var key = Registry.CurrentUser.CreateSubKey(v.Path))
                key.SetValue(v.Name, int.Parse(value, CultureInfo.InvariantCulture), RegistryValueKind.DWord);
        }

        public override TweakState GetState()
        {
            bool on = Values.All(delegate(RegValue v)
            {
                string cur = Read(v);
                return cur == Missing ? v.MissingMeansOn : cur == v.Value.ToString(CultureInfo.InvariantCulture);
            });
            return new TweakState { On = on, Detail = on ? OnText : OffText };
        }

        public override Dictionary<string, string> Capture()
        {
            return Values.ToDictionary(delegate(RegValue v) { return v.Path + "|" + v.Name; }, Read);
        }

        public override void Apply()
        {
            foreach (var v in Values) Write(v, v.Value.ToString(CultureInfo.InvariantCulture));
        }

        public override void Restore(Dictionary<string, string> snapshot)
        {
            foreach (var v in Values)
            {
                string old;
                if (snapshot.TryGetValue(v.Path + "|" + v.Name, out old)) Write(v, old);
            }
        }
    }

    /// <summary>「視窗化遊戲最佳化」存在一串以分號隔開的設定裡，只改其中一項，其他保持原樣。</summary>
    public class WindowedGameTweak : Tweak
    {
        public string Path = @"Software\Microsoft\DirectX\UserGpuPreferences";
        private const string ValueName = "DirectXUserGlobalSettings";
        private const string Token = "SwapEffectUpgradeEnable";

        private string Read()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Path))
                return key == null ? null : key.GetValue(ValueName) as string;
        }

        public static string GetToken(string text, string token)
        {
            foreach (var part in (text ?? "").Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq).Trim() == token) return part.Substring(eq + 1).Trim();
            }
            return null;
        }

        public static string SetToken(string text, string token, string value)
        {
            var parts = (text ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(delegate(string p) { return !p.TrimStart().StartsWith(token + "=", StringComparison.Ordinal); }).ToList();
            if (value != null) parts.Add(token + "=" + value);
            return parts.Count == 0 ? "" : string.Join(";", parts.ToArray()) + ";";
        }

        public override TweakState GetState()
        {
            if (Environment.OSVersion.Version.Build < 22000)
                return new TweakState { Supported = false, Detail = "需要 Windows 11" };
            bool on = GetToken(Read(), Token) == "1";
            return new TweakState { On = on, Detail = on ? "已開啟" : "未開啟" };
        }

        public override Dictionary<string, string> Capture()
        {
            string cur = Read();
            return new Dictionary<string, string> { { "token", GetToken(cur, Token) }, { "existed", cur == null ? "0" : "1" } };
        }

        private void Write(string text)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(Path)) key.SetValue(ValueName, text, RegistryValueKind.String);
        }

        public override void Apply() { Write(SetToken(Read(), Token, "1")); }

        public override void Restore(Dictionary<string, string> snapshot)
        {
            string restored = SetToken(Read(), Token, snapshot["token"]);
            if (restored == "" && snapshot["existed"] == "0")
            {
                using (var key = Registry.CurrentUser.OpenSubKey(Path, true))
                    if (key != null) key.DeleteValue(ValueName, false);
            }
            else Write(restored);
        }
    }

    public interface IPowerApi
    {
        List<Guid> List();
        Guid Active();
        void SetActive(Guid scheme);
        string NameOf(Guid scheme);
    }

    public class WindowsPower : IPowerApi
    {
        public List<Guid> List()
        {
            var list = new List<Guid>();
            for (uint i = 0; ; i++)
            {
                var g = Guid.Empty;
                uint size = 16;
                if (Native.PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 16, i, ref g, ref size) != 0) break;
                list.Add(g);
            }
            return list;
        }

        public Guid Active()
        {
            IntPtr p;
            uint rc = Native.PowerGetActiveScheme(IntPtr.Zero, out p);
            if (rc != 0) throw new UserException("讀不到目前的電源計畫（代碼 " + rc + "）。");
            try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
            finally { Native.LocalFree(p); }
        }

        public void SetActive(Guid scheme)
        {
            uint rc = Native.PowerSetActiveScheme(IntPtr.Zero, ref scheme);
            if (rc != 0) throw new UserException("無法切換電源計畫，可能由公司政策管理（代碼 " + rc + "）。");
        }

        public string NameOf(Guid scheme)
        {
            uint size = 1024;
            var buffer = new byte[size];
            uint rc = Native.PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
            return rc == 0 ? Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0') : "";
        }
    }

    public class PowerTweak : Tweak
    {
        public static readonly Guid Balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        public static readonly Guid High = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        public static readonly Guid Ultimate = new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61");
        private readonly IPowerApi _api;

        public PowerTweak(IPowerApi api) { _api = api; }

        // 「終極效能」常是複製出來的計畫，識別碼每台不同，所以用名稱比對內建計畫的名稱。
        private bool Matches(Guid scheme, Guid builtin)
        {
            if (scheme == builtin) return true;
            string name = _api.NameOf(builtin);
            return name != "" && _api.NameOf(scheme) == name;
        }

        private bool IsFast(Guid g) { return Matches(g, Ultimate) || Matches(g, High); }

        private Guid? Best()
        {
            var list = _api.List();
            foreach (var kind in new[] { Ultimate, High })
                foreach (var g in list)
                    if (Matches(g, kind)) return g;
            return null;
        }

        public override TweakState GetState()
        {
            var active = _api.Active();
            string label = "目前是「" + _api.NameOf(active) + "」";
            if (IsFast(active)) return new TweakState { On = true, Detail = label };
            if (Best() == null) return new TweakState { Supported = false, Detail = label + "，這台電腦沒有提供高效能計畫" };
            return new TweakState { Detail = label };
        }

        public override Dictionary<string, string> Capture()
        {
            return new Dictionary<string, string> { { "scheme", _api.Active().ToString() } };
        }

        public override void Apply()
        {
            var best = Best();
            if (best == null) throw new UserException("這台電腦沒有提供高效能電源計畫。");
            _api.SetActive(best.Value);
        }

        public override void Restore(Dictionary<string, string> snapshot)
        {
            var old = new Guid(snapshot["scheme"]);
            _api.SetActive(_api.List().Contains(old) ? old : Balanced);
        }
    }

    /// <summary>視窗縮放、選單、視窗內容三種動畫，各自是獨立的 Windows 設定，分別記錄與還原。</summary>
    public class AnimationTweak : Tweak
    {
        private const string Content = "content", Window = "window", Menu = "menu";
        private static readonly string[] Parts = { Content, Window, Menu };

        private static bool Read(string part)
        {
            bool on, ok;
            if (part == Window)
            {
                var info = new Native.ANIMATIONINFO { cbSize = 8 };
                ok = Native.SpiAnimation(Native.SPI_GETANIMATION, 8, ref info, 0);
                on = info.iMinAnimate != 0;
            }
            else ok = Native.SpiGetBool(part == Menu ? Native.SPI_GETMENUANIMATION : Native.SPI_GETCLIENTAREAANIMATION, 0, out on, 0);
            if (!ok) throw new UserException("讀不到動畫效果設定。");
            return on;
        }

        private static void Write(string part, bool on)
        {
            bool ok;
            if (part == Window)
            {
                var info = new Native.ANIMATIONINFO { cbSize = 8, iMinAnimate = on ? 1 : 0 };
                ok = Native.SpiAnimation(Native.SPI_SETANIMATION, 8, ref info, Native.SPIF_UPDATEINIFILE_SENDCHANGE);
            }
            else ok = Native.SpiSetPtr(part == Menu ? Native.SPI_SETMENUANIMATION : Native.SPI_SETCLIENTAREAANIMATION, 0, new IntPtr(on ? 1 : 0), Native.SPIF_UPDATEINIFILE_SENDCHANGE);
            if (!ok) throw new UserException("無法變更動畫效果設定。");
        }

        public override TweakState GetState()
        {
            int on = Parts.Count(Read);
            return new TweakState { On = on == 0, Detail = on == 0 ? "動畫已關閉" : on == Parts.Length ? "動畫開啟中" : "部分動畫開啟中" };
        }

        public override Dictionary<string, string> Capture()
        {
            return Parts.ToDictionary(delegate(string p) { return p; }, delegate(string p) { return Read(p) ? "1" : "0"; });
        }

        public override void Apply() { foreach (var p in Parts) Write(p, false); }

        public override void Restore(Dictionary<string, string> snapshot)
        {
            foreach (var p in Parts)
            {
                string old;
                if (snapshot.TryGetValue(p, out old)) Write(p, old == "1");
            }
        }
    }

    /// <summary>硬體加速 GPU 排程（HAGS）。位於 HKLM，需要系統管理員授權並重新開機。</summary>
    public class HagsTweak : Tweak
    {
        private const string Key = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
        // 是否正在使用是開機時決定的，程式執行期間不會變，讀一次就好。
        private static readonly Lazy<Native.GpuScheduling> Live = new Lazy<Native.GpuScheduling>(Native.ReadGpuScheduling);

        private static string Read()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(Key))
            {
                object v = key == null ? null : key.GetValue("HwSchMode");
                return v is int ? ((int)v).ToString(CultureInfo.InvariantCulture) : null;
            }
        }

        public override TweakState GetState()
        {
            if (Environment.OSVersion.Version.Build < 19041)
                return new TweakState { Supported = false, Detail = "需要 Windows 10 2004 以上" };
            var live = Live.Value;
            if (live.Known && !live.Supported) return new TweakState { Supported = false, Detail = "顯示卡或驅動程式不支援" };
            string v = Read();
            if (v == null && !live.Known) return new TweakState { Detail = "未設定，由驅動程式決定" };
            // 登錄值不存在時由驅動程式決定，這時以實際狀態為準。
            bool on = v == null ? live.Enabled : v == "2";
            return new TweakState { On = on, Detail = (on ? "已開啟" : "已關閉") + (live.Known && on != live.Enabled ? "，重新開機後生效" : "") };
        }

        public override Dictionary<string, string> Capture() { return new Dictionary<string, string> { { "mode", Read() } }; }

        private static void Set(string value)
        {
            string target = "\"HKLM\\" + Key + "\" /v HwSchMode";
            if (value == null) Launcher.ElevatedReg("delete " + target + " /f");
            else Launcher.ElevatedReg("add " + target + " /t REG_DWORD /d " + int.Parse(value, CultureInfo.InvariantCulture) + " /f");
        }

        public override void Apply() { Set("2"); }

        public override void Restore(Dictionary<string, string> snapshot)
        {
            // 已經是原本的狀態就不必再要求授權；刪除不存在的登錄值也會被 reg.exe 當成失敗。
            if (Read() != snapshot["mode"]) Set(snapshot["mode"]);
        }
    }
    /// <summary>
    /// Windows 自動更新改為「有更新時先通知，由使用者決定何時下載安裝」。
    /// 使用 Windows 官方的群組原則登錄值 AUOptions = 2，位於 HKLM，需要系統管理員授權。
    /// 不停用 Windows Update 服務：那樣會被系統自動修復，也會讓 Microsoft Store 等功能出錯。
    /// </summary>
    public class UpdateNotifyTweak : Tweak
    {
        public const string Key = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
        public const string NotifyValue = "2";

        private static string ReadDword(RegistryKey root, string path, string name)
        {
            using (var key = root.OpenSubKey(path))
            {
                object v = key == null ? null : key.GetValue(name);
                return v is int ? ((int)v).ToString(CultureInfo.InvariantCulture) : null;
            }
        }

        private static string Edition()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                return key == null ? null : key.GetValue("EditionID") as string;
        }

        /// <summary>依版本與目前的原則值判斷狀態。拆出來是為了不必動到真實登錄就能測試。</summary>
        public static TweakState Evaluate(string edition, string auOptions, string noAutoUpdate)
        {
            if (edition != null && edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase))
                return new TweakState { Supported = false, Detail = "Windows 家用版不支援這項設定，請改用「設定」裡的暫停更新" };
            if (noAutoUpdate == "1")
                return new TweakState { Supported = false, Detail = "自動更新已被其他設定完全關閉，這裡不做變更" };
            if (auOptions == NotifyValue) return new TweakState { On = true, Detail = "有更新時先通知，不會自動下載安裝" };
            if (auOptions != null) return new TweakState { Detail = "已由其他原則設定更新方式（代碼 " + auOptions + "）" };
            return new TweakState { Detail = "Windows 會自動下載並安裝更新" };
        }

        public override TweakState GetState()
        {
            return Evaluate(Edition(), ReadDword(Registry.LocalMachine, Key, "AUOptions"), ReadDword(Registry.LocalMachine, Key, "NoAutoUpdate"));
        }

        public override Dictionary<string, string> Capture()
        {
            return new Dictionary<string, string> { { "AUOptions", ReadDword(Registry.LocalMachine, Key, "AUOptions") } };
        }

        private static void Set(string value)
        {
            string target = "\"HKLM\\" + Key + "\" /v AUOptions";
            if (value == null) Launcher.ElevatedReg("delete " + target + " /f");
            else Launcher.ElevatedReg("add " + target + " /t REG_DWORD /d " + int.Parse(value, CultureInfo.InvariantCulture) + " /f");
        }

        public override void Apply() { Set(NotifyValue); }

        public override void Restore(Dictionary<string, string> snapshot)
        {
            if (ReadDword(Registry.LocalMachine, Key, "AUOptions") != snapshot["AUOptions"]) Set(snapshot["AUOptions"]);
        }
    }

    /// <summary>還原紀錄。寫入採「先寫暫存檔再取代」，檔案損毀時停止動作而不是覆蓋掉。</summary>
    public class BackupStore
    {
        private readonly string _path;
        public BackupStore(string path) { _path = path; }

        private Dictionary<string, Dictionary<string, string>> Load()
        {
            if (!File.Exists(_path)) return new Dictionary<string, Dictionary<string, string>>();
            try
            {
                var data = new JavaScriptSerializer().Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(_path, Encoding.UTF8));
                if (data == null) throw new InvalidDataException();
                return data;
            }
            catch (Exception ex)
            {
                throw new UserException("還原紀錄檔讀取失敗，為了保住原始設定，暫停所有變更。檔案位置：" + _path, ex);
            }
        }

        private void Save(Dictionary<string, Dictionary<string, string>> data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(data), new UTF8Encoding(false));
            if (File.Exists(_path)) File.Replace(tmp, _path, null);
            else File.Move(tmp, _path);
        }

        public bool Has(string id) { return Load().ContainsKey(id); }

        public Dictionary<string, string> Get(string id)
        {
            Dictionary<string, string> snap;
            return Load().TryGetValue(id, out snap) ? snap : null;
        }

        public void Put(string id, Dictionary<string, string> snapshot)
        {
            var data = Load();
            data[id] = snapshot;
            Save(data);
        }

        public void Remove(string id)
        {
            var data = Load();
            if (data.Remove(id)) Save(data);
        }
    }

    public class TweakManager
    {
        private readonly BackupStore _store;
        public TweakManager(BackupStore store) { _store = store; }

        public bool CanRestore(Tweak t) { return _store.Has(t.Id); }

        /// <summary>先存原始值、再變更、再確認是否生效；沒有生效就自動復原。</summary>
        public void Apply(Tweak t)
        {
            var state = t.GetState();
            if (!state.Supported) throw new UserException(state.Detail);
            if (state.On) return;
            bool created = !_store.Has(t.Id);
            var before = t.Capture();
            if (created) _store.Put(t.Id, before);
            try
            {
                t.Apply();
                if (!t.GetState().On) throw new UserException("設定沒有生效，可能由公司政策或其他軟體管理。");
            }
            catch (Exception)
            {
                if (Same(t.Capture(), before)) { if (created) _store.Remove(t.Id); }
                else
                {
                    t.Restore(before);
                    if (created && Same(t.Capture(), before)) _store.Remove(t.Id);
                }
                throw;
            }
        }

        public void Restore(Tweak t)
        {
            var snap = _store.Get(t.Id);
            if (snap == null) throw new UserException("沒有這個項目的還原紀錄。");
            t.Restore(snap);
            _store.Remove(t.Id);
        }

        private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            return a.Count == b.Count && a.All(delegate(KeyValuePair<string, string> kv)
            {
                string other;
                return b.TryGetValue(kv.Key, out other) && other == kv.Value;
            });
        }

        public static List<Tweak> All()
        {
            return new List<Tweak>
            {
                new PowerTweak(new WindowsPower())
                {
                    Id = "power", Name = "高效能電源計畫", Recommended = true, SettingsUri = "ms-settings:powersleep",
                    Description = "讓 CPU 更快升到高時脈，減少負載變化時的延遲。會增加耗電與發熱，筆電用電池時不建議。"
                },
                new RegistryTweak
                {
                    Id = "gamemode", Name = "遊戲模式", Recommended = true, SettingsUri = "ms-settings:gaming-gamemode",
                    Description = "玩遊戲時優先把 CPU 和 GPU 資源給遊戲，並暫停 Windows Update 安裝驅動程式。",
                    OnText = "已開啟", OffText = "未開啟",
                    Values = new[] { new RegValue { Path = @"Software\Microsoft\GameBar", Name = "AutoGameModeEnabled", Value = 1, MissingMeansOn = true } }
                },
                new RegistryTweak
                {
                    Id = "gamedvr", Name = "關閉 Xbox 遊戲列錄影", SettingsUri = "ms-settings:gaming-gamedvr",
                    Description = "開啟過「背景錄製」的電腦，關閉後可以減輕 GPU 與磁碟負擔；沒開過的話差別不大。會用 Win + G 錄影的人請不要套用。",
                    OnText = "錄影已關閉", OffText = "錄影功能可使用",
                    Values = new[]
                    {
                        new RegValue { Path = @"Software\Microsoft\Windows\CurrentVersion\GameDVR", Name = "AppCaptureEnabled", Value = 0 },
                        new RegValue { Path = @"System\GameConfigStore", Name = "GameDVR_Enabled", Value = 0 }
                    }
                },
                new WindowedGameTweak
                {
                    Id = "windowed", Name = "視窗化遊戲最佳化", Recommended = true, SettingsUri = "ms-settings:display-advancedgraphics",
                    Description = "讓視窗化與無邊框視窗的 DirectX 10／11 遊戲使用較新的顯示方式，降低畫面延遲。"
                },
                new HagsTweak
                {
                    Id = "hags", Name = "硬體加速 GPU 排程", NeedsAdmin = true, NeedsRestart = true, SettingsUri = "ms-settings:display-advancedgraphics",
                    Description = "由顯示卡自己管理工作排程，可減輕 CPU 負擔。效果因遊戲與驅動而異，若變得不穩定請還原。"
                },
                new UpdateNotifyTweak
                {
                    Id = "update-notify", Name = "關閉 Windows 自動更新", NeedsAdmin = true, SettingsUri = "ms-settings:windowsupdate",
                    Description = "改成有更新時只通知你，不會自己下載、安裝或重新開機，由你決定什麼時候更新。請記得定期手動安裝，尤其是安全性更新。公司管理的電腦可能被公司政策覆蓋。"
                },
                new RegistryTweak
                {
                    Id = "transparency", Name = "關閉透明效果", SettingsUri = "ms-settings:personalization-colors",
                    Description = "工作列與視窗改用純色背景，少量減輕 GPU 負擔。內建顯示卡較有感，外觀會改變。",
                    OnText = "透明效果已關閉", OffText = "透明效果開啟中",
                    Values = new[] { new RegValue { Path = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", Name = "EnableTransparency", Value = 0 } }
                },
                new AnimationTweak
                {
                    Id = "animation", Name = "關閉視窗動畫", SettingsUri = "ms-settings:easeofaccess-visualeffects",
                    Description = "省略視窗縮放、選單與控制項的動畫，操作反應感覺更直接。對遊戲效能沒有影響。"
                }
            };
        }
    }
}
