# -*- coding: utf-8 -*-
"""Ubuntu 版核心功能測試。

在 Ubuntu 執行：python3 -m unittest discover -s ubuntu/tests
測試只使用暫存資料夾與假的 /proc、假的系統指令，不會變更真實設定。
"""
import json
import os
import re
import shutil
import signal
import stat
import sys
import tempfile
import time
import types
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import pcbooster as p

DAY = 86400


class Base(unittest.TestCase):
    def setUp(self):
        self.dir = os.path.realpath(tempfile.mkdtemp(prefix="pcbtest-"))
        self.home = os.path.join(self.dir, "home", "me")
        self.tmp = os.path.join(self.dir, "tmp")
        self.crash = os.path.join(self.dir, "crash")
        for d in (self.home, self.tmp, self.crash):
            os.makedirs(d)
        self.saved = (p.PROC, p.SYS, p.run, p.has, p.run_admin)
        p.PROC = os.path.join(self.dir, "proc")
        p.SYS = os.path.join(self.dir, "sys")
        os.makedirs(p.PROC)
        self.commands = []

    def tearDown(self):
        p.PROC, p.SYS, p.run, p.has, p.run_admin = self.saved
        shutil.rmtree(self.dir, ignore_errors=True)

    def put(self, *parts, size=100, text=None):
        path = os.path.join(*parts)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text if text is not None else "x" * size)
        return path

    def fake_run(self, answers):
        def run(args, timeout=20):
            self.commands.append(list(args))
            for prefix, result in answers:
                if args[:len(prefix)] == prefix:
                    r = result(args) if callable(result) else result
                    return p.Result(*r) if isinstance(r, tuple) else p.Result(0, r, "")
            return p.Result(127, "", "missing")
        p.run = run
        p.has = lambda c: any(prefix[0] == c for prefix, _ in answers)

    def cleaner(self, running=(), in_use=(), later=0):
        env = p.Env(self.home, self.tmp, self.crash)
        return p.Cleaner(env, lambda names: bool({n.partition("@")[0] for n in names} & set(running)), lambda: set(in_use), lambda: time.time() + later)

    def target(self, id_):
        return next(t for t in p.targets() if t.id == id_)

    def proc(self, pid, comm, cmdline="", ppid=1, ticks=(5, 5), start=100, mem=(1000, 200)):
        base = os.path.join(p.PROC, str(pid))
        fields = ["S", str(ppid)] + ["0"] * 9 + [str(ticks[0]), str(ticks[1])] + ["0"] * 6 + [str(start)] + ["0"] * 5
        self.put(base, "stat", text="%d (%s) %s" % (pid, comm, " ".join(fields)))
        self.put(base, "cmdline", text=cmdline)
        self.put(base, "statm", text="9999 %d %d 0 0 0 0" % mem)


class Clean(Base):
    def test_recent_files_are_kept(self):
        f = self.put(self.tmp, "a.tmp")
        plan = self.cleaner().scan(self.target("temp"), 7)
        self.assertEqual(plan.items, 0)
        self.assertTrue(os.path.exists(f))

    def test_old_files_are_removed_but_active_folder_is_kept(self):
        old, nested = self.put(self.tmp, "a.tmp"), self.put(self.tmp, "old", "sub", "b.bin", size=50)
        active_old, fresh = self.put(self.tmp, "active", "old.bin"), self.put(self.tmp, "active", "new.bin")
        future = time.time() + 30 * DAY
        os.utime(fresh, (future, future))
        log = []
        r = self.cleaner(later=30 * DAY).clean(self.target("temp"), 7, log.append)
        self.assertEqual(r, (150, 2, 0, ""))
        self.assertFalse(os.path.exists(old) or os.path.exists(os.path.join(self.tmp, "old")))
        self.assertTrue(os.path.exists(active_old) and os.path.exists(fresh))
        self.assertTrue(any(nested in line for line in log))

    def test_files_in_use_are_kept(self):
        f, d = self.put(self.tmp, "open.log"), self.put(self.tmp, "work", "data")
        c = self.cleaner(in_use=[f, os.path.join(self.tmp, "work")], later=30 * DAY)
        self.assertEqual(c.scan(self.target("temp"), 7).items, 0)
        self.assertTrue(os.path.exists(d))

    def test_symlinks_are_never_followed(self):
        outside = self.put(self.home, "Documents", "keep.txt")
        self.put(self.tmp, "old", "x")
        os.symlink(os.path.dirname(outside), os.path.join(self.tmp, "old", "link"))
        os.symlink(os.path.dirname(outside), os.path.join(self.tmp, "toplink"))
        self.cleaner(later=30 * DAY).clean(self.target("temp"), 7, lambda s: None)
        self.assertTrue(os.path.exists(outside))
        self.assertTrue(os.path.islink(os.path.join(self.tmp, "toplink")))

    def test_symlinked_cache_root_is_refused(self):
        outside = self.put(self.home, "Pictures", "a.jpg")
        os.makedirs(os.path.join(self.home, ".cache"))
        os.symlink(os.path.dirname(outside), os.path.join(self.home, ".cache", "thumbnails"))
        c = self.cleaner()
        self.assertFalse(c.present(self.target("thumbs")))
        c.clean(self.target("thumbs"), 7, lambda s: None)
        self.assertTrue(os.path.exists(outside))

    def test_unsafe_roots_are_refused(self):
        c = self.cleaner()
        for bad in ("/", "/etc", "/home", self.home, os.path.join(self.home, ".cache"), os.path.join(self.home, ".cache/../..")):
            self.assertFalse(c.safe_root(bad), bad)
        self.assertTrue(c.safe_root(os.path.join(self.home, ".cache/thumbnails")))

    def test_browser_cache_only(self):
        cache = self.put(self.home, ".cache/google-chrome/Default/Cache/Cache_Data/f1")
        gpu = self.put(self.home, ".config/google-chrome/Profile 1/GPUCache/data")
        keep = [self.put(self.home, ".config/google-chrome/Default", n) for n in ("Cookies", "History", "Login Data", "Bookmarks", "Preferences")]
        t = self.target("chrome")
        blocked = self.cleaner(running=["chrome"])
        self.assertIn("執行中", blocked.scan(t, 7).blocked)
        self.assertEqual(blocked.clean(t, 7, lambda s: None)[1], 0)
        self.assertTrue(os.path.exists(cache))
        self.assertEqual(self.cleaner().clean(t, 7, lambda s: None)[1], 2)
        self.assertFalse(os.path.exists(cache) or os.path.exists(gpu))
        self.assertTrue(all(os.path.exists(k) for k in keep))

    def test_firefox_profile_is_kept(self):
        c = self.put(self.home, ".cache/mozilla/firefox/abc.default/cache2/entries/1")
        keep = self.put(self.home, ".mozilla/firefox/abc.default/places.sqlite")
        self.cleaner().clean(self.target("firefox"), 7, lambda s: None)
        self.assertFalse(os.path.exists(c))
        self.assertTrue(os.path.exists(keep))

    def test_crash_folder_only_crash_files(self):
        a, b = self.put(self.crash, "_usr_bin_x.1000.crash"), self.put(self.crash, "kdump_lock")
        self.cleaner().clean(self.target("reports"), 7, lambda s: None)
        self.assertFalse(os.path.exists(a))
        self.assertTrue(os.path.exists(b))

    def test_trash(self):
        base = os.path.join(self.home, ".local/share/Trash")
        outside = self.put(self.home, "keep", "k.txt")
        self.put(base, "files", "a.txt", size=10)
        self.put(base, "files", "dir", "b.txt", size=20)
        os.symlink(os.path.dirname(outside), os.path.join(base, "files", "link"))
        info = self.put(base, "info", "a.txt.trashinfo")
        t = self.target("trash")
        self.assertEqual(self.cleaner().scan(t, 7).items, 3)
        self.assertEqual(self.cleaner().clean(t, 7, lambda s: None)[1], 3)
        self.assertEqual(os.listdir(os.path.join(base, "files")), [])
        self.assertFalse(os.path.exists(info))
        self.assertTrue(os.path.exists(outside))

    def test_targets_are_grouped(self):
        cats = [t.category for t in p.targets()]
        self.assertEqual(list(dict.fromkeys(cats)), ["系統暫存與錯誤報告", "瀏覽器", "通訊軟體", "顯示卡快取", "開發工具", "資源回收筒"])
        self.assertEqual([c for i, c in enumerate(cats) if i == 0 or cats[i - 1] != c], list(dict.fromkeys(cats)))
        self.assertFalse(any(self.target(i).recommended for i in ("trash", "shader", "dev")))

    def test_session_lock_is_kept(self):
        lock, old = self.put(self.tmp, ".X0-lock"), self.put(self.tmp, "x.tmp")
        self.cleaner(later=30 * DAY).clean(self.target("temp"), 7, lambda s: None)
        self.assertTrue(os.path.exists(lock))
        self.assertFalse(os.path.exists(old))

    def test_trash_with_read_only_folder(self):
        base = os.path.join(self.home, ".local/share/Trash")
        self.put(base, "files", "mod", "pkg", "a.go", size=30)
        for d in ("mod/pkg", "mod"):
            os.chmod(os.path.join(base, "files", d), 0o555)
        self.assertEqual(self.cleaner().clean(self.target("trash"), 7, lambda s: None), (30, 1, 0, ""))
        self.assertEqual(os.listdir(os.path.join(base, "files")), [])

    def test_trash_with_mounted_disk_is_kept(self):
        base = os.path.join(self.home, ".local/share/Trash/files")
        remote, other = self.put(base, "proj", "remote", "a.txt"), self.put(base, "b.txt", size=10)
        folder = os.path.dirname(remote)
        os.chmod(folder, 0o755)
        real = os.lstat

        def lstat(path, **kw):
            st = real(path, **kw)
            if path != os.path.join(base, "proj"):
                return st
            return types.SimpleNamespace(**{n: getattr(st, n) + (n == "st_dev") for n in dir(st) if n.startswith("st_")})
        with mock.patch.object(os, "lstat", lstat):
            r = self.cleaner().clean(self.target("trash"), 7, lambda s: None)
        self.assertEqual(r[:3], (10, 1, 1))
        self.assertIn("掛載", r[3])
        self.assertTrue(os.path.exists(remote))
        self.assertFalse(os.path.exists(other))
        self.assertEqual(stat.S_IMODE(os.stat(folder).st_mode), 0o755)

    def test_bind_mounts_on_the_same_disk_are_kept(self):
        files = os.path.join(self.home, ".local/share/Trash/files")
        photos, plain = self.put(self.tmp, "export", "2019.jpg"), self.put(self.tmp, "old", "a.tmp")
        nested, deep = self.put(self.tmp, "work", "data", "b.jpg"), self.put(files, "proj", "my data", "c.jpg")
        os.chmod(os.path.dirname(deep), 0o755)
        # 掛載表記錄實際路徑；回收筒的上層可能是符號連結
        os.rename(os.path.join(self.home, ".local"), os.path.join(self.dir, "real local"))
        os.symlink(os.path.join(self.dir, "real local"), os.path.join(self.home, ".local"))
        points = [os.path.dirname(photos), os.path.dirname(nested), os.path.dirname(os.path.realpath(deep))]
        self.put(p.PROC, "self", "mountinfo", text="".join("36 35 98:0 /src %s rw shared:1 - ext4 /dev/sda1 rw\n" % x.replace(" ", "\\040") for x in points))
        c = self.cleaner(later=30 * DAY)
        c.clean(self.target("temp"), 7, lambda s: None)
        self.assertEqual([os.path.exists(x) for x in (photos, nested, plain)], [True, True, False])
        r = c.clean(self.target("trash"), 7, lambda s: None)
        self.assertEqual(r[:3], (0, 0, 1))
        self.assertIn("掛載", r[3])
        self.assertTrue(os.path.exists(deep))
        self.assertEqual(stat.S_IMODE(os.stat(os.path.dirname(deep)).st_mode), 0o755)

    def test_log_never_blocks_cleaning(self):
        state = self.put(self.dir, "state")     # 資料夾的位置被檔案佔住，等於無法建立紀錄
        with mock.patch.dict(os.environ, XDG_STATE_HOME=state):
            log = p.CleanLog()
            log.write("一")
            os.unlink(state)
            log.write("二\udca4")
            with open(log.path, "rb") as f:     # 還沒關閉就已經寫進磁碟
                self.assertEqual(f.read(), "一\n二\udca4\n".encode("utf-8", "surrogateescape"))
            self.assertTrue(log.close())
            shutil.rmtree(state)
            self.put(self.dir, "state")
            log = p.CleanLog()
            log.write("三")
            self.assertFalse(log.close())

    def test_cancel(self):
        self.put(self.home, ".cache/thumbnails/a/1")
        r = self.cleaner().scan
        with self.assertRaises(p.Cancelled):
            r(self.target("thumbs"), 7, lambda: True)


class Tweaks(Base):
    def setUp(self):
        super().setUp()
        self.value = "balanced"
        self.store = p.BackupStore(os.path.join(self.dir, "state", "backup.json"))
        self.manager = p.TweakManager(self.store)

    def tweak(self, write=None):
        def default(v):
            self.value = v
        return p.Tweak("t", "t", "", "performance", lambda: self.value, write or default, {})

    def test_apply_restore(self):
        t = self.tweak()
        self.manager.apply(t)
        self.assertEqual(self.value, "performance")
        self.value = "power-saver"
        self.manager.apply(t)
        self.manager.restore(t)
        self.assertEqual(self.value, "balanced")
        self.assertFalse(self.manager.can_restore(t))

    def test_already_on_leaves_no_backup(self):
        self.value = "performance"
        self.manager.apply(self.tweak())
        self.assertFalse(self.manager.can_restore(self.tweak()))

    def test_failure_rolls_back(self):
        def bad(v):
            self.value = "broken" if v == "performance" else v
        with self.assertRaises(p.UserError):
            self.manager.apply(self.tweak(bad))
        self.assertEqual(self.value, "balanced")
        self.assertFalse(self.manager.can_restore(self.tweak()))

    def test_broken_backup_blocks_changes(self):
        self.put(self.store.path, text="{ broken")
        with self.assertRaises(p.UserError):
            self.manager.apply(self.tweak())
        self.assertEqual(self.value, "balanced")
        self.assertEqual(p.read_text(self.store.path), "{ broken")

    def test_power_profile(self):
        state = {"v": "balanced"}

        def setter(args):
            state["v"] = args[2]
            return ""
        self.fake_run([(["powerprofilesctl", "get"], lambda a: state["v"] + "\n"),
                       (["powerprofilesctl", "list"], "  performance:\n    Driver: intel_pstate\n\n* balanced:\n"),
                       (["powerprofilesctl", "set"], setter)])
        t = next(x for x in p.all_tweaks() if x.id == "profile")
        self.assertEqual(t.state(), (True, False, "平衡模式"))
        self.manager.apply(t)
        self.assertEqual(state["v"], "performance")
        self.manager.restore(t)
        self.assertEqual(state["v"], "balanced")

    def test_unsupported_is_reported(self):
        self.fake_run([])
        for t in p.all_tweaks():
            supported, on, why = t.state()
            self.assertFalse(supported)
            self.assertTrue(why)

    def test_profile_without_performance(self):
        self.fake_run([(["powerprofilesctl", "get"], "balanced\n"), (["powerprofilesctl", "list"], "* balanced:\n  power-saver:\n")])
        self.assertFalse(p.all_tweaks()[0].state()[0])

    def test_pkexec_cancel(self):
        self.fake_run([(["pkexec"], (126, "", "Error executing command as another user: Request dismissed"))])
        with self.assertRaises(p.UserError) as e:
            p.write_prime("nvidia")
        self.assertIn("取消", str(e.exception))
        with self.assertRaises(p.UserError):
            p.write_prime("nvidia; rm -rf /")
        self.fake_run([(["pkexec"], (0, "", "Error: no integrated GPU detected.\n"))])
        with self.assertRaises(p.UserError) as e:
            p.write_prime("nvidia")
        self.assertIn("沒有切換成功", str(e.exception))

    def test_prime_needs_two_graphics_cards(self):
        self.fake_run([(["prime-select", "query"], "on-demand\n")])
        t = next(x for x in p.all_tweaks() if x.id == "prime")
        for slot, vendor in (("01", "0x10de"), ("00", "0x8086")):
            base = os.path.join(p.SYS, "bus/pci/devices/0000:%s:00.0" % slot)
            self.put(base, "vendor", text=vendor + "\n")
            self.put(base, "class", text="0x030000\n")
            self.assertEqual(t.state()[0], slot == "00")

    def test_admin_output_does_not_use_pipes(self):
        seen = []

        def fake(args, stdin, stdout, stderr, env, **kw):
            seen.append(stdout)
            self.assertEqual(env["LC_MESSAGES"], "C.UTF-8")
            stdout.write("完成\n".encode("utf-8"))
            stderr.write(b"warn \xff\n")
            return p.namedtuple("R", "returncode")(0)
        saved, p.subprocess.run = p.subprocess.run, fake
        try:
            self.assertEqual(p.run_admin(["/bin/true"]), (0, "完成\n", "warn \ufffd\n"))
        finally:
            p.subprocess.run = saved
        self.assertNotEqual(seen[0], p.subprocess.PIPE)

    def test_admin_commands_work_on_a_full_disk(self):
        def memfd(name):
            path = os.path.join(self.dir, "mem%d" % len(os.listdir(self.dir)))
            return os.open(path, os.O_RDWR | os.O_CREAT)
        with mock.patch.object(os, "memfd_create", memfd, create=True), \
                mock.patch.object(tempfile, "TemporaryFile", side_effect=FileNotFoundError("No usable temporary directory found")), \
                mock.patch.object(p.subprocess, "run", return_value=types.SimpleNamespace(returncode=0)):
            self.assertEqual(self.saved[2](["/bin/true"], timeout=None).code, 0)


ENTRY = "# note\n[Desktop Entry]\nType=Application\nName=App\nName[zh_TW]=程式\nExec=app --x=1\n\n[Desktop Action a]\nName=Other\n"


class Startup(Base):
    def setUp(self):
        super().setUp()
        self.user, self.system = os.path.join(self.dir, "user"), os.path.join(self.dir, "system")
        self.auto = p.Autostart(self.user, self.system, "ubuntu:GNOME")

    def entry(self, file):
        return next(e for e in self.auto.list() if e.file == file)

    def test_user_entry(self):
        path = self.put(self.user, "app.desktop", text=ENTRY)
        e = self.entry("app.desktop")
        self.assertEqual((e.name, e.command, e.enabled), ("程式", "app --x=1", True))
        self.auto.set_enabled(e, False)
        text = p.read_text(path)
        self.assertFalse(self.entry("app.desktop").enabled)
        self.assertLess(text.index(p.ENABLED_KEY), text.index("[Desktop Action a]"))
        self.assertIn("# note", text)
        self.auto.set_enabled(self.entry("app.desktop"), True)
        self.assertTrue(self.entry("app.desktop").enabled)

    def test_system_entry_uses_override(self):
        path = self.put(self.system, "sys.desktop", text=ENTRY)
        self.auto.set_enabled(self.entry("sys.desktop"), False)
        self.assertEqual(p.read_text(path), ENTRY)
        self.assertFalse(self.entry("sys.desktop").enabled)
        self.auto.set_enabled(self.entry("sys.desktop"), True)
        self.assertFalse(os.path.exists(os.path.join(self.user, "sys.desktop")))
        self.assertTrue(self.entry("sys.desktop").enabled)

    def test_system_entry_that_is_off_by_default(self):
        self.put(self.system, "off.desktop", text=ENTRY.replace("Type=", p.ENABLED_KEY + "=false\nType="))
        self.assertFalse(self.entry("off.desktop").enabled)
        self.auto.set_enabled(self.entry("off.desktop"), True)
        self.assertTrue(self.entry("off.desktop").enabled)

    def test_symlink_target_is_not_modified(self):
        real = self.put(self.dir, "share", "app.desktop", text=ENTRY)
        os.makedirs(self.user)
        os.symlink(real, os.path.join(self.user, "app.desktop"))
        self.auto.set_enabled(self.entry("app.desktop"), False)
        self.assertEqual(p.read_text(real), ENTRY)

    def test_filters_and_protection(self):
        self.put(self.system, "kde.desktop", text=ENTRY.replace("Type=", "OnlyShowIn=KDE;\nType="))
        self.put(self.system, "core.desktop", text=ENTRY.replace("Type=", "NoDisplay=true\nType="))
        self.assertEqual([e.file for e in self.auto.list()], ["core.desktop"])
        with self.assertRaises(p.UserError):
            self.auto.set_enabled(self.entry("core.desktop"), False)


class Processes(Base):
    def test_parsing(self):
        self.proc(50, "weird) name", "/opt/weird")
        self.proc(51, "gnome-software-", "/usr/bin/gnome-software-long\0--x")
        a = p.read_proc(50)
        self.assertEqual((a.name, a.ppid, a.ticks, a.start, a.memory), ("weird) name", 1, 10, 100, 800 * p.PAGE))
        self.assertEqual(p.read_proc(51).name, "gnome-software-long")
        self.assertIsNone(p.read_proc(999))
        self.assertTrue(p.running(("weird) name",)))
        self.assertFalse(p.running(("chrome",)))

    def test_chrome_and_chromium_are_told_apart(self):
        chrome, chromium = (next(t for t in p.targets() if t.id == i).procs for i in ("chrome", "chromium"))
        self.proc(52, "chrome", "/snap/chromium/3000/usr/lib/chromium-browser/chrome\0--type=renderer")
        self.assertEqual((p.running(chrome), p.running(chromium)), (False, True))
        self.proc(53, "chrome", "")     # 看不到路徑的子程式不影響已經辨識出來的結果
        self.assertEqual((p.running(chrome), p.running(chromium)), (False, True))
        shutil.rmtree(os.path.join(p.PROC, "52"))
        self.assertEqual((p.running(chrome), p.running(chromium)), (True, True))
        self.proc(52, "chrome", "/opt/google/chrome/chrome")
        self.assertEqual((p.running(chrome), p.running(chromium)), (True, False))
        self.proc(52, "chrome", "/home/me/chrome-linux/chrome")         # 自行下載的 Chromium
        self.assertEqual((p.running(chrome), p.running(chromium)), (False, True))
        self.proc(52, "chrome", "/home/me/chrome-linux64/chrome")       # Chrome for Testing 用自己的資料夾
        self.assertEqual((p.running(chrome), p.running(chromium)), (False, False))

    def test_open_paths_sees_libraries_and_arguments(self):
        self.proc(54, "app", "/tmp/_MEI1/app\0--auth=/tmp/creds/passwd\0-v")
        self.put(p.PROC, "54", "maps", text="7f00-7f01 r-xp 00000000 08:01 1234    /tmp/_MEI2/lib a.so\n7f01-7f02 rw-p 00000000 00:00 0\n")
        self.assertLessEqual({"/tmp/_MEI1/app", "/tmp/creds/passwd", "/tmp/_MEI2/lib a.so"}, p.open_paths())

    def test_end_checks_start_time(self):
        self.proc(60, "app", start=100)
        self.proc(61, "other", start=999)
        killed = []

        def kill(pid, sig):
            killed.append((pid, sig))
            shutil.rmtree(os.path.join(p.PROC, str(pid)))
        saved, os.kill = os.kill, kill
        try:
            g = p.ProcessGroup("app")
            g.members = [(60, 100), (61, 100)]
            self.assertEqual(p.end_group(g, 0.2), 0)
        finally:
            os.kill = saved
        self.assertEqual(killed, [(60, signal.SIGTERM)])

    def test_sampler(self):
        self.fake_run([(["nvidia-smi"], "GeForce RTX 3060, 42, 88, 1800, 120.5, 2048, 12288, 0x0000000000000040\n"), (["lspci"], "")])
        self.put(p.PROC, "stat", text="cpu  100 0 100 800 0 0 0 0 0 0\n")
        self.put(p.PROC, "meminfo", text="MemTotal: 1000 kB\nMemFree: 100 kB\nMemAvailable: 400 kB\n")
        self.put(p.SYS, "devices/system/cpu/cpu0/cpufreq/scaling_cur_freq", text="3000000\n")
        self.proc(70, "app", ticks=(10, 0), start=5)
        self.proc(71, "app", ticks=(0, 0), start=6)
        self.proc(72, "gnome-shell", start=7)
        s = p.Sampler()
        self.put(p.PROC, "stat", text="cpu  150 0 100 850 0 0 0 0 0 0\n")
        self.proc(70, "app", ticks=(35, 0), start=5)
        r = s.read()
        self.assertAlmostEqual(r.cpu, 50.0)
        self.assertAlmostEqual(r.ghz, 3.0)
        self.assertEqual(r.mem_used, 600 * 1024)
        self.assertEqual((r.gpu.load, r.gpu.temp, r.gpu.throttle, r.gpu.mem_total), (42.0, 88.0, True, 12288 * p.MB))
        g = {x.name: x for x in r.groups}
        self.assertAlmostEqual(g["app"].cpu, 25.0)
        self.assertEqual(len(g["app"].members), 2)
        self.assertTrue(g["app"].can_end)
        self.assertFalse(g["gnome-shell"].can_end)
        self.assertEqual(len(p.advise(r, ["效能電源模式"], 12)), 3 + (r.disk_free < r.disk_total * 0.15))

    def test_amd_laptop_gpu_is_allowed_to_sleep(self):
        self.fake_run([(["lspci"], "")])
        self.put(p.PROC, "stat", text="cpu  100 0 100 800 0 0 0 0 0 0\n")
        gpu = os.path.join(p.SYS, "class/drm/card1/device")
        for name, text in (("gpu_busy_percent", "0\n"), ("power/control", "auto\n"), ("power/runtime_status", "active\n")):
            self.put(gpu, name, text=text)
        now = [100.0]
        s = p.Sampler()
        s.clock = lambda: now[0]
        self.assertEqual(s.read().gpu.load, 0.0)
        self.put(gpu, "gpu_busy_percent", text="70\n")
        self.assertEqual(s.read().gpu.load, 0.0)        # 剛才沒有負載，30 秒內不再讀取
        now[0] += 31
        self.assertEqual(s.read().gpu.load, 70.0)
        self.put(gpu, "power/runtime_status", text="suspended\n")
        g = s.read().gpu
        self.assertEqual((g.asleep, g.load), (True, None))
        self.put(gpu, "power/runtime_status", text="active\n")
        self.put(gpu, "power/control", text="on\n")     # 桌上型電腦的顯示卡不休眠，每次都更新
        self.put(gpu, "gpu_busy_percent", text="0\n")
        s = p.Sampler()
        s.read()
        self.put(gpu, "gpu_busy_percent", text="9\n")
        self.assertEqual(s.read().gpu.load, 9.0)

    def test_laptop_gpu_is_allowed_to_sleep(self):
        load = ["0"]
        self.fake_run([(["nvidia-smi"], lambda a: "RTX, %s, 40, 300, 5, 1, 4096, 0x0\n" % load[0]), (["lspci"], "")])
        self.put(p.PROC, "stat", text="cpu  100 0 100 800 0 0 0 0 0 0\n")
        gpu = os.path.join(p.SYS, "bus/pci/devices/0000:01:00.0")
        for name, text in (("vendor", "0x10de\n"), ("class", "0x030200\n"), ("power/control", "auto\n"), ("power/runtime_status", "active\n")):
            self.put(gpu, name, text=text)
        now = [100.0]
        s = p.Sampler()
        s.clock = lambda: now[0]

        def asked():
            self.commands.clear()
            g = s.read().gpu
            return sum(c[0] == "nvidia-smi" for c in self.commands), g
        self.assertEqual(asked()[0], 1)
        n, g = asked()                      # 沒有負載時先不再查詢，沿用剛才的數值
        self.assertEqual((n, g.load, g.name), (0, 0.0, "RTX"))
        now[0] += 31
        load[0] = "50"
        self.assertEqual(asked()[0], 1)
        self.assertEqual(asked()[0], 1)     # 有負載時照常更新
        self.put(gpu, "power/runtime_status", text="suspended\n")
        n, g = asked()
        self.assertEqual((n, g.asleep, g.load), (0, True, None))


class Files(Base):
    def test_duplicates(self):
        a = self.put(self.home, "a.bin", size=200000)
        b = self.put(self.home, "sub", "b.bin", size=200000)
        diff = self.put(self.home, "diff.bin", text="x" * 199999 + "y")
        os.utime(a, (1000, 1000))
        self.put(self.home, ".cache", "c.bin", size=200000)
        found = p.find_duplicates(self.home, 1, self.home)
        self.assertEqual([f.path for f in found], [a, b])
        self.assertTrue(os.path.exists(diff))
        self.assertIn("至少要保留一份", p.why_not_trash(found, found))
        self.assertEqual(p.why_not_trash(found[1:], found), "")

    @unittest.skipUnless(hasattr(os, "link") and sys.platform != "emscripten", "需要硬連結")
    def test_hardlinks_are_not_duplicates(self):
        a = self.put(self.home, "a.bin", size=2000)
        os.link(a, os.path.join(self.home, "b.bin"))
        self.assertEqual(p.find_duplicates(self.home, 1, self.home), [])

    def test_large(self):
        for n in (10, 5000, 9000):
            self.put(self.home, "%d.mp4" % n, size=n)
        r = p.find_large(self.home, 1000, 1, self.home)
        self.assertEqual([(f.size, f.kind) for f in r], [(9000, "影片")])
        self.assertTrue(p.is_program("/usr/lib/x", self.home))
        self.assertFalse(p.is_program(self.home + "/x", self.home))

    def test_linked_folder_on_another_disk(self):
        real = self.put(self.dir, "disk", "Videos", "sub", "a.mp4", size=3000)
        link = os.path.join(self.home, "Videos")
        os.symlink(os.path.join(self.dir, "disk", "Videos"), link)
        lstat = os.lstat

        def other_disk(path, **kw):
            st = lstat(path, **kw)
            return types.SimpleNamespace(st_mode=st.st_mode, st_dev=st.st_dev + 1) if path == link else st
        with mock.patch.object(os, "lstat", other_disk):
            self.assertEqual([f.path for f in p.find_large(link, 1, 9, self.home)], [real])

    def test_trash_folders_are_not_scanned(self):
        real = self.put(self.home, "a.bin", size=3000)
        for d in (".local/share/Trash/files", ".Trash-1000/files", ".Trash/1000/files"):
            os.utime(self.put(self.home, d, "a.bin", size=3000), (1000, 1000))
        self.assertEqual([f.path for f in p.find_large(self.home, 1, 9, self.home)], [real])
        self.assertEqual(p.find_duplicates(self.home, 1, self.home), [])

    def test_hidden_program_folders_are_not_duplicates(self):
        for d in ("a", "b"):
            self.put(self.home, ".rustup", d, "lib.so", size=3000)
        self.assertEqual(p.find_duplicates(self.home, 1, self.home), [])

    def test_last_copy_is_never_trashed(self):
        self.fake_run([(["gio", "trash"], "")])
        a = self.put(self.home, "a.bin", size=3000)
        self.put(self.home, "b.bin", size=3000)
        kept, extra = p.find_duplicates(self.home, 1, self.home)
        self.assertEqual(p.move_to_trash(extra, [kept]), "")
        os.unlink(kept.path)
        self.assertIn("同組", p.move_to_trash(extra, [kept]))
        self.assertEqual(len(self.commands), 1)
        self.assertTrue(a)

    def test_odd_file_names_can_be_shown(self):
        self.assertEqual(p.shown("ok 中文"), "ok 中文")
        p.shown(b"\xa4\xa4.zip".decode("utf-8", "surrogateescape")).encode("utf-8")

    def test_trash_checks_changes(self):
        self.fake_run([(["gio", "trash"], "")])
        path = self.put(self.home, "a.bin", size=50)
        f = p.find_large(self.home, 1, 1, self.home)[0]
        self.assertEqual(p.move_to_trash(f), "")
        self.assertEqual(self.commands[-1], ["gio", "trash", "--", path])
        self.put(self.home, "a.bin", size=51)
        self.assertIn("變動", p.move_to_trash(f))
        self.assertEqual(len(self.commands), 1)


class System(Base):
    def test_removal_guard(self):
        self.fake_run([(["apt-get", "-s"], "Remv vlc [3.0]\nRemv ubuntu-desktop [1.4]\n")])
        with self.assertRaises(p.UserError):
            p.check_removal(p.simulate(["remove", "vlc"]))

    def test_removal_must_match_confirmation(self):
        self.fake_run([(["apt-get", "-s"], "Remv vlc [3.0]\nRemv vlc-data [3.0]\n"), (["pkexec"], "")])
        app = p.App("apt", "vlc", "VLC", "3", 1)
        with self.assertRaises(p.UserError):
            p.remove_app(app, ["vlc"])
        self.assertFalse(any(c[0] == "pkexec" for c in self.commands))
        p.remove_app(app, ["vlc", "vlc-data"])
        self.assertEqual(self.commands[-1][-2:], ["remove", "vlc"])

    def test_autoremove_allows_old_kernels_only(self):
        current = os.uname().release
        self.fake_run([(["apt-get", "-s"], "Remv linux-image-1.2.3-4-generic [1]\nRemv libfoo1 [1]\n")])
        self.assertIn("libfoo1", p.prepare_autoremove())
        self.fake_run([(["apt-get", "-s"], "Remv linux-headers-generic [1]\nRemv systemd-hwe-hwdb [1]\n")])
        self.assertIn("systemd-hwe-hwdb", p.prepare_autoremove())
        for core in ("systemd-sysv", "systemd", "linux-generic", "network-manager"):
            self.fake_run([(["apt-get", "-s"], "Remv %s [1]\n" % core)])
            with self.assertRaises(p.UserError):
                p.prepare_autoremove()
        self.fake_run([(["apt-get", "-s"], "Remv linux-image-%s [1]\n" % current)])
        with self.assertRaises(p.UserError):
            p.prepare_autoremove()
        self.fake_run([(["apt-get", "-s"], "")])
        self.assertIsNone(p.prepare_autoremove())

    def test_apps(self):
        folder = os.path.join(self.dir, "apps")
        a = self.put(folder, "vlc.desktop", text="[Desktop Entry]\nName=VLC\n")
        b = self.put(folder, "files.desktop", text="[Desktop Entry]\nName=Files\n")
        self.fake_run([(["dpkg", "-S"], "vlc-bin:amd64: %s\nnautilus: %s\n" % (a, b)),
                       (["dpkg-query"], "vlc-bin\t3.0\t2048\nnautilus\t42\t100\n"),
                       (["snap", "list"], "Name Version Rev Tracking Publisher Notes\ncore22 1 2 latest/stable canonical base\nfirefox 120 9 latest/stable mozilla -\ngnome-42-2204 0 1 latest c -\n")])
        self.assertEqual([(x.kind, x.id, x.size) for x in p.list_apps(folder)], [("apt", "vlc-bin", 2048 * 1024), ("snap", "firefox", 0)])

    def test_old_snaps(self):
        self.fake_run([(["snap", "list"], "Name Version Rev Tracking Publisher Notes\nfirefox 119 8 latest/stable mozilla** disabled\nfirefox 120 9 latest/stable mozilla** -\n"),
                       (["pkexec"], "")])
        self.assertIn("firefox（修訂 8）", p.prepare_old_snaps())
        self.assertIn("1 個", p.remove_old_snaps())
        self.assertEqual(self.commands[-1][:3] + self.commands[-1][4:], ["pkexec", "/bin/sh", "-c", "sh", "firefox", "8"])

    def test_disabled_snap_is_not_an_old_revision(self):
        self.fake_run([(["snap", "list"], "Name Version Rev Tracking Publisher Notes\nthunderbird 119 8 latest/stable mozilla** disabled\n"), (["pkexec"], "")])
        self.assertIsNone(p.prepare_old_snaps())
        p.remove_old_snaps()
        self.assertFalse(any(c[0] == "pkexec" for c in self.commands))

    def test_snap_removal_asks_for_authorisation(self):
        self.fake_run([(["pkexec"], ""), (["snap"], (1, "", "access denied"))])
        p.remove_app(p.App("snap", "firefox", "firefox", "120", 0), [])
        self.assertEqual(self.commands, [["pkexec", "/usr/bin/snap", "remove", "firefox"]])

    def test_partial_trim_is_not_a_failure(self):
        self.fake_run([(["pkexec"], (64, "/: 5 GiB trimmed\n", "fstrim: /media/x: FITRIM ioctl failed\n"))])
        self.assertIn("沒有完成", p.trim_ssd())
        self.fake_run([(["pkexec"], (32, "", "failed"))])
        with self.assertRaises(p.UserError):
            p.trim_ssd()

    def test_journal_reports_freed_space(self):
        self.fake_run([(["pkexec"], (0, "", "Vacuuming done, freed 80.0M of archived journals from /var/log/journal/x.\nVacuuming done, freed 0B of archived journals from /run/log/journal.\n"))])
        self.assertIn("釋放 80.0M。", p.vacuum_journal())
        self.assertNotIn("--rotate", self.commands[-1])

    def test_hardware(self):
        self.fake_run([(["lspci"], "00:02.0 VGA compatible controller: Intel Corporation UHD Graphics 630 (rev 02)\n01:00.0 3D controller: NVIDIA Corporation TU116 [GeForce GTX 1660 SUPER] (rev a1)\n"),
                       (["lsblk"], json.dumps({"blockdevices": [{"name": "nvme0n1", "model": "SSD X", "size": 500107862016, "rota": False, "type": "disk", "tran": "nvme"},
                                                                  {"name": "loop0", "model": None, "size": 1, "rota": False, "type": "loop", "tran": None}]}))])
        self.put(p.PROC, "cpuinfo", text="processor\t: 0\nmodel name\t: Intel(R) Core(TM) i5-9400F CPU @ 2.90GHz\nphysical id\t: 0\ncore id\t: 0\n")
        self.put(p.PROC, "meminfo", text="MemTotal: 16000000 kB\n")
        h = p.read_hardware()
        self.assertIn("GeForce GTX 1660 SUPER", h.summary)
        self.assertIn("Intel Core i5-9400F", h.summary)
        self.assertIn("NVMe SSD", h.text())
        self.fake_run([(["lspci"], "03:00.0 VGA compatible controller: Advanced Micro Devices, Inc. [AMD/ATI] Navi 23 [Radeon RX 6600] (rev c7)\n"),
                       (["lsblk"], json.dumps({"blockdevices": [{"name": "sdb", "model": "Stick", "size": 32000000000, "rota": True, "type": "disk", "tran": "usb"},
                                                                  {"name": "sdc", "model": "Reader", "size": 0, "rota": True, "type": "disk", "tran": "usb"}]}))])
        h = p.read_hardware()
        self.assertIn("Radeon RX 6600", h.summary)
        self.assertIn("USB 裝置", h.text())
        self.assertNotIn("Reader", h.text())
        for name, short in (("Advanced Micro Devices, Inc. [AMD/ATI] Kabini", "Kabini"), ("Advanced Micro Devices, Inc. [AMD/ATI] Device 7550", "Device 7550"),
                            ("NVIDIA Corporation TU116 [GeForce GTX 1660 SUPER]", "GeForce GTX 1660 SUPER")):
            self.assertEqual(p.short_gpu(name), short)

    def test_formatting(self):
        self.assertEqual([p.fmt_bytes(n) for n in (0, 1536, 5 << 30, 200 << 20)], ["0 B", "1.5 KB", "5.0 GB", "200 MB"])

    def test_version_matches_project(self):
        path = os.path.join(os.path.dirname(os.path.abspath(p.__file__)), "..", "VERSION")
        if os.path.exists(path):
            self.assertEqual(p.read_text(path).strip(), p.VERSION)


class Appearance(unittest.TestCase):
    """介面的顏色與樣式。只檢查數值和文字內容，不需要桌面環境。"""

    def windows_theme(self):
        path = os.path.join(os.path.dirname(os.path.abspath(p.__file__)), "..", "windows", "src", "Theme.xaml")
        if not os.path.exists(path):
            self.skipTest("沒有 Windows 版的原始碼可以比對")
        return p.read_text(path)

    def test_palettes_match_windows(self):
        xaml = self.windows_theme()
        for name in ("Light", "Dark"):
            body = re.search(r'<ResourceDictionary x:Key="%s">(.*?)</ResourceDictionary>' % name, xaml, re.S).group(1)
            self.assertEqual(dict(re.findall(r'<SolidColorBrush x:Key="(\w+)" Color="(#[0-9A-F]{6})"/>', body)), p.PALETTES[name])
        self.assertEqual(set(p.PALETTES["Contrast"]), set(p.PALETTES["Light"]))

    def test_shape_matches_windows(self):
        found = dict(re.findall(r'<(?:s:Double|CornerRadius|Duration) x:Key="(\w+)">([\d.:]+)<', self.windows_theme()))
        self.assertEqual({key: float(found[key].split(":")[-1]) for key in p.SHAPE}, p.SHAPE)

    @staticmethod
    def contrast(a, b):
        """WCAG 2 的對比值。"""
        def luminance(color):
            parts = [int(color[i:i + 2], 16) / 255 for i in (1, 3, 5)]
            red, green, blue = [v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4 for v in parts]
            return 0.2126 * red + 0.7152 * green + 0.0722 * blue
        low, high = sorted((luminance(a), luminance(b)))
        return (high + 0.05) / (low + 0.05)

    def test_colours_are_readable(self):
        self.assertAlmostEqual(self.contrast("#000000", "#FFFFFF"), 21)
        text = [("Ink", ("Window", "Sidebar", "Card", "Selected", "Hover", "Field", "Fill", "FillHover", "FillPressed")),
                ("Muted", ("Window", "Sidebar", "Card", "Selected")), ("OnAccent", ("AccentFill", "AccentHover", "AccentPressed")),
                ("AccentText", ("Card",)), ("Good", ("Card",)), ("Warn", ("Card",))]
        lines = [("Focus", ("Window", "Card", "Sidebar")), ("FieldLine", ("Window", "Card")), ("Thumb", ("Window", "Card", "Sidebar"))]
        for name in ("Light", "Dark"):
            colours = p.PALETTES[name]
            for pairs, least in ((text, 4.5), (lines, 3)):
                for front, backs in pairs:
                    for back in backs:
                        with self.subTest(palette=name, front=front, back=back):
                            self.assertGreaterEqual(self.contrast(colours[front], colours[back]), least)

    def test_palette_follows_desktop(self):
        for expected, theme, scheme, prefer_dark in (
                ("Light", "Yaru", "default", False), ("Light", "Yaru", "prefer-light", False), ("Light", "", "", False), ("Light", "Darkroom", "default", False),
                ("Dark", "Yaru", "prefer-dark", False), ("Dark", "Yaru-dark", "default", False), ("Dark", "Yaru-blue-dark", "", False),
                ("Dark", "Adwaita:dark", "", False), ("Dark", "Adwaita", "default", True),
                ("Contrast", "HighContrast", "default", False), ("Contrast", "HighContrastInverse", "prefer-dark", True),
                ("Contrast", "High-Contrast", "", False), ("Contrast", "high contrast", "prefer-dark", False)):
            with self.subTest(theme=theme, scheme=scheme, prefer_dark=prefer_dark):
                self.assertEqual(p.palette_name(theme, scheme, prefer_dark), expected)

    def test_css_is_complete(self):
        for name, palette in p.PALETTES.items():
            with self.subTest(palette=name):
                css = p.theme_css(name)
                defined = re.findall(r"^@define-color pcb_(\w+) [^;]+;$", css, re.M)
                self.assertEqual(defined, list(palette))
                self.assertEqual(set(re.findall(r"@pcb_(\w+)", css)) - set(defined), set())
                self.assertNotIn("$", css)
                depth = 0
                for c in css:       # GTK 3 的樣式沒有巢狀規則，所以深度只會是 0 或 1
                    depth += (c == "{") - (c == "}")
                    self.assertIn(depth, (0, 1))
                self.assertEqual(depth, 0)


if __name__ == "__main__":
    unittest.main()
