#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""PCBooster Ubuntu 版：電腦清理與效能工具。

單一檔案，使用 Ubuntu 桌面版內建的 Python 3 與 GTK 3，不需要另外安裝。
執行：python3 pcbooster.py
建立應用程式選單捷徑：python3 pcbooster.py --install-shortcut

程式以一般使用者身分執行。需要系統管理員權限的動作，會透過 pkexec 逐次詢問密碼，
而且只執行固定的系統指令。
"""
import hashlib
import json
import os
import re
import shutil
import signal
import stat
import string
import subprocess
import sys
import tempfile
import threading
import time
from collections import namedtuple

VERSION = "1.2.0"

# 測試時會換成假的資料夾
PROC = "/proc"
SYS = "/sys"
MB = 1 << 20


class UserError(Exception):
    """可以直接顯示給使用者看的錯誤。"""


class Cancelled(Exception):
    pass


Result = namedtuple("Result", "code out err")


def memory_file():
    """放在記憶體裡的檔案。不用 /tmp，因為磁碟全滿時仍然要能執行清理。"""
    return os.fdopen(os.memfd_create("pcbooster"), "w+b") if hasattr(os, "memfd_create") else tempfile.TemporaryFile()


def run(args, timeout=20):
    """執行外部指令。一律用參數清單，不經過 shell。"""
    env = dict(os.environ, LC_ALL="C.UTF-8", LC_MESSAGES="C.UTF-8")    # snap 只看 LC_MESSAGES
    try:
        if timeout is None:
            # 變更系統的指令。輸出寫到檔案而不是管線：登出或本程式中斷時，指令才不會因為沒有人接收輸出而停在一半
            with memory_file() as out, memory_file() as err:
                code = subprocess.run(args, stdin=subprocess.DEVNULL, stdout=out, stderr=err, env=env).returncode
                texts = []
                for f in (out, err):
                    f.seek(0)
                    texts.append(f.read().decode("utf-8", "replace"))
            return Result(code, *texts)
        p = subprocess.run(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                           timeout=timeout, env=env, universal_newlines=True, errors="replace")
    except FileNotFoundError:
        return Result(127, "", "找不到指令 " + args[0])
    except subprocess.TimeoutExpired:
        return Result(124, "", "指令逾時：" + args[0])
    except OSError as e:
        return Result(1, "", str(e))
    return Result(p.returncode, p.stdout, p.stderr)


def run_admin(args, ok=(0,)):
    """以 pkexec 執行固定的系統指令，由系統詢問密碼。"""
    r = run(["pkexec"] + args, timeout=None)
    if r.code in (126, 127) and not r.out:
        if "not authorized" in r.err.lower() or "dismissed" in r.err.lower() or r.code == 126:
            raise UserError("已取消系統管理員授權，沒有做任何變更。")
        raise UserError("無法取得系統管理員授權：" + (r.err.strip() or "pkexec 無法使用"))
    if r.code not in ok:
        raise UserError("指令沒有成功：\n" + tail(r.err or r.out))
    return r


def tail(text, lines=12):
    return "\n".join(text.strip().splitlines()[-lines:])


def has(command):
    return shutil.which(command) is not None


def fmt_bytes(n):
    if n < 1024:
        return "%d B" % n
    v = float(n)
    for unit in ("KB", "MB", "GB", "TB"):
        v /= 1024
        if v < 1024 or unit == "TB":
            return ("%.0f %s" if v >= 100 else "%.1f %s") % (v, unit)


def read_text(path, default=""):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read()
    except OSError:
        return default


def write_atomic(path, text):
    """先寫暫存檔再取代，避免中途失敗留下壞檔。目標若是符號連結，只取代連結本身。"""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".pcbooster-tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(text)
        f.flush()
        os.fsync(f.fileno())
    os.replace(tmp, path)


def shown(text):
    """檔名不一定是有效的 UTF-8（例如舊壓縮檔裡的 Big5 檔名），顯示前要換成畫面能接受的文字。"""
    return text.encode("utf-8", "surrogateescape").decode("utf-8", "replace")


def is_under(path, root):
    root = root.rstrip("/")
    return path.startswith(root + "/")


# ==================== 安全的檔案走訪 ====================

FileItem = namedtuple("FileItem", "path size mtime ino")


class Tree:
    def __init__(self):
        self.files = []
        self.dirs = []          # 父層一定排在子層前面
        self.newest = 0.0
        self.errors = 0
        self.special = False    # 含有 socket、管線、裝置或掛載點
        self.mounted = False    # 含有掛載點
        self.foreign = False    # 含有其他使用者的檔案


def mount_points(root):
    """root 本身和底下的掛載點。同一顆磁碟上的 bind mount 裝置編號相同，ismount() 也認不出來，只能查掛載表。"""
    try:
        with open(PROC + "/self/mountinfo", "rb") as f:
            rows = [line.split(b" ") for line in f.read().split(b"\n")]
    except OSError:
        return set()
    real = os.path.realpath(root)       # 掛載表記錄的是實際路徑，空白等字元寫成 \040 的形式
    points = [os.fsdecode(re.sub(rb"\\([0-3][0-7]{2})", lambda m: bytes([int(m.group(1), 8)]), r[4])) for r in rows if len(r) > 4]
    return {root + p[len(real):] for p in points if p == real or is_under(p, real)}


def walk(root, cancelled=lambda: False):
    """走訪資料夾。符號連結不進入也不列出，不進入掛載點。"""
    tree = Tree()
    try:
        top = os.lstat(root)
    except OSError:
        return tree
    if not stat.S_ISDIR(top.st_mode):
        return tree
    mounts = mount_points(root)
    tree.special = tree.mounted = root in mounts
    uid = os.getuid()
    tree.newest = max(top.st_mtime, top.st_ctime)
    tree.foreign = top.st_uid != uid
    stack = [root]
    while stack:
        if cancelled():
            raise Cancelled()
        folder = stack.pop()
        try:
            with os.scandir(folder) as it:
                entries = list(it)
        except OSError:
            tree.errors += 1
            continue
        for e in entries:
            try:
                st = e.stat(follow_symlinks=False)
            except OSError:
                tree.errors += 1
                continue
            tree.newest = max(tree.newest, st.st_mtime, st.st_ctime)
            if st.st_uid != uid:
                tree.foreign = True
            if stat.S_ISLNK(st.st_mode):
                continue
            if stat.S_ISDIR(st.st_mode):
                if st.st_dev != top.st_dev or e.path in mounts:
                    tree.special = tree.mounted = True
                    continue
                tree.dirs.append(e.path)
                stack.append(e.path)
            elif stat.S_ISREG(st.st_mode):
                tree.files.append(FileItem(e.path, st.st_size, st.st_mtime, (st.st_dev, st.st_ino)))
            else:
                tree.special = True
    return tree


def make_writable(folder):
    """唯讀資料夾（例如 Go 的模組快取）要先解除唯讀，裡面的檔案才刪得掉。由外往內處理，不碰符號連結和掛載的磁碟。"""
    mounts = mount_points(folder)
    if folder in mounts:
        return
    try:
        dev = os.lstat(folder).st_dev
        os.chmod(folder, 0o700)
        for base, dirs, _files in os.walk(folder):
            inside = []
            for d in dirs:
                path = os.path.join(base, d)
                st = os.lstat(path)
                if stat.S_ISDIR(st.st_mode) and st.st_dev == dev and path not in mounts:
                    os.chmod(path, 0o700)
                    inside.append(d)
            dirs[:] = inside
    except OSError:
        pass    # 解除不了的，刪除時會回報


# ==================== 處理程序 ====================

ProcInfo = namedtuple("ProcInfo", "pid name uid ppid ticks start memory")

PROTECTED_PROCESSES = re.compile(
    r"^(systemd.*|\(sd-pam\)|dbus.*|gnome-(shell|session|keyring|settings|software).*|gsd-.*|gdm.*|Xorg|Xwayland|mutter.*|"
    r"pipewire.*|wireplumber|pulseaudio|gvfs.*|xdg-.*|ibus.*|fcitx.*|at-spi.*|gjs|ssh-agent|gpg-agent|dconf-service|"
    r"evolution-.*|goa-.*|snapd.*|polkit.*|pkexec|bash|zsh|fish|sh|login|sshd.*|sudo|su)$")


def pids():
    try:
        return [int(n) for n in os.listdir(PROC) if n.isdigit()]
    except OSError:
        return []


def read_proc(pid):
    base = "%s/%d" % (PROC, pid)
    raw = read_text(base + "/stat")
    end = raw.rfind(")")
    if end < 0:
        return None
    comm = raw[raw.index("(") + 1:end]
    f = raw[end + 2:].split()
    if len(f) < 20:
        return None
    # comm 最多 15 個字，用執行檔名稱補完整
    first = read_text(base + "/cmdline").split("\0")[0]
    full = os.path.basename(first.split(" ")[0]) if first else ""
    name = full if len(comm) == 15 and full.startswith(comm) else comm
    try:
        uid = os.stat(base).st_uid
    except OSError:
        return None
    memory = 0
    statm = read_text(base + "/statm").split()
    if len(statm) >= 3:
        memory = max(0, int(statm[1]) - int(statm[2])) * PAGE
    return ProcInfo(pid, name, uid, int(f[1]), int(f[11]) + int(f[12]), int(f[19]), memory)


try:
    PAGE = os.sysconf("SC_PAGE_SIZE")
except (ValueError, OSError, AttributeError):
    PAGE = 4096


def running(names):
    """名稱符合的程式是否正在執行（只看目前使用者）。

    「名稱@路徑」表示執行檔路徑還要包含指定文字：Chrome 和 Chromium 的程式名稱都是 chrome，只能靠路徑分辨。
    """
    uid = os.getuid()
    wanted = [n.partition("@")[::2] for n in names]
    known, unknown = set(), set()
    for pid in pids():
        p = read_proc(pid)
        if not p or p.uid != uid:
            continue
        for name, part in wanted:
            if p.name != name:
                continue
            path = read_text("%s/%d/cmdline" % (PROC, pid)).split("\0")[0].split(" ")[0]
            if not path.startswith("/"):
                try:
                    path = os.readlink("%s/%d/exe" % (PROC, pid))
                except OSError:
                    path = ""
            if part in path:
                return True
            (known if path else unknown).add(name)
    return bool(unknown - known)    # 完全看不出是哪一個時，寧可當成執行中


def open_paths():
    """目前使用者的程式正在使用的檔案與工作目錄。"""
    found = set()
    for pid in pids():
        base = "%s/%d" % (PROC, pid)
        links = [base + "/cwd", base + "/exe"]
        try:
            links += [base + "/fd/" + n for n in os.listdir(base + "/fd")]
        except OSError:
            pass
        for link in links:
            try:
                target = os.readlink(link)
            except OSError:
                continue
            if target.startswith("/"):
                found.add(target)
        # 函式庫載入後檔案就會關閉，只留在記憶體對應表；有些程式則是啟動時從參數得知資料夾
        for line in read_text(base + "/maps").splitlines():
            f = line.split(None, 5)
            if len(f) == 6 and f[5].startswith("/"):
                found.add(f[5].replace(" (deleted)", ""))
        for arg in read_text(base + "/cmdline").split("\0"):
            value = arg if arg.startswith("/") else arg.partition("=")[2]
            if value.startswith("/"):
                found.add(value.rstrip("/"))
    return found


class ProcessGroup:
    def __init__(self, name):
        self.name = name
        self.members = []       # (pid, start)
        self.cpu = 0.0
        self.memory = 0
        self.can_end = True


def end_group(group, wait=3.0):
    """先送出正常結束訊號，三秒內沒結束才強制結束。回傳仍在執行的數量。"""
    def alive():
        out = []
        for pid, start in group.members:
            p = read_proc(pid)
            # 編號可能已被其他程式重複使用，啟動時間不同就不動
            if p and p.start == start and p.uid == os.getuid():
                out.append(pid)
        return out

    def send(sig):
        for pid in alive():
            try:
                os.kill(pid, sig)
            except OSError:
                pass

    send(signal.SIGTERM)
    deadline = time.monotonic() + wait
    while alive() and time.monotonic() < deadline:
        time.sleep(0.1)
    if alive():
        send(signal.SIGKILL)
        time.sleep(0.3)
    return len(alive())


# ==================== 清理 ====================

CHROMIUM_CACHES = ("Cache", "Code Cache", "GPUCache", "DawnCache", "DawnWebGPUCache", "DawnGraphiteCache")


class Env:
    """清理會用到的路徑。測試時可以換成假的資料夾。"""

    def __init__(self, home=None, tmp="/tmp", crash="/var/crash"):
        self.home = os.path.realpath(home or os.path.expanduser("~"))
        self.tmp = tmp
        self.crash = crash

    def at(self, *parts):
        return os.path.join(self.home, *parts)


def _children(folder):
    try:
        return [os.path.join(folder, n) for n in sorted(os.listdir(folder))]
    except OSError:
        return []


def chromium_roots(*bases):
    out = []
    for base in bases:
        out += [os.path.join(base, n) for n in ("ShaderCache", "GrShaderCache", "GraphiteDawnCache")]
        for profile in _children(base):
            name = os.path.basename(profile)
            if name in ("Default", "Guest Profile") or name.startswith("Profile "):
                out += [os.path.join(profile, c) for c in CHROMIUM_CACHES]
    return out


def firefox_roots(*bases):
    return [os.path.join(p, n) for b in bases for p in _children(b) for n in ("cache2", "startupCache")]


def electron_roots(*bases):
    return [os.path.join(b, c) for b in bases for c in CHROMIUM_CACHES]


class Target:
    def __init__(self, id, category, name, description, roots=None, recommended=False, kind="cache", procs=(), label=""):
        self.id = id
        self.category = category
        self.name = name
        self.description = description
        self.roots = roots or (lambda env: [])
        self.recommended = recommended
        self.kind = kind        # cache：整個快取；temp：依時間；crash：自己的當機報告；trash：資源回收筒
        self.procs = procs
        self.label = label


BROWSER_NOTE = "網頁圖片與程式碼暫存。不會動到書籤、密碼、登入狀態與瀏覽紀錄。"


def targets():
    """分類名稱與 Windows 版一致；同類項目必須相鄰。"""
    sys_, web, chat, gpu, dev = "系統暫存與錯誤報告", "瀏覽器", "通訊軟體", "顯示卡快取", "開發工具"
    return [
        Target("temp", sys_, "暫存檔", "你的程式留在 /tmp 的舊檔案。使用中、近期更動過，或屬於其他使用者的都會保留。",
               lambda e: [e.tmp], True, "temp"),
        Target("thumbs", sys_, "檔案縮圖快取", "檔案總管產生的預覽小圖。清掉後瀏覽資料夾時會重新產生。",
               lambda e: [e.at(".cache/thumbnails")], True),
        Target("reports", sys_, "當機報告", "你的程式當機時留下的記錄檔。如果正在請人協助查當機原因，請先保留。",
               lambda e: [e.crash], True, "crash"),
        Target("chrome", web, "Chrome 快取", BROWSER_NOTE,
               lambda e: chromium_roots(e.at(".cache/google-chrome"), e.at(".config/google-chrome")), True, procs=("chrome@/opt/google/",), label="Chrome"),
        Target("chromium", web, "Chromium 快取", BROWSER_NOTE,
               lambda e: chromium_roots(e.at(".cache/chromium"), e.at(".config/chromium"), e.at("snap/chromium/common/.cache/chromium"),
                                        e.at("snap/chromium/common/chromium")),
               True, procs=("chrome@chromium", "chrome@/chrome-linux/", "chromium", "chromium-browser"), label="Chromium"),
        Target("edge", web, "Edge 快取", BROWSER_NOTE,
               lambda e: chromium_roots(e.at(".cache/microsoft-edge"), e.at(".config/microsoft-edge")), True, procs=("msedge", "microsoft-edge"), label="Edge"),
        Target("brave", web, "Brave 快取", BROWSER_NOTE,
               lambda e: chromium_roots(e.at(".cache/BraveSoftware/Brave-Browser"), e.at(".config/BraveSoftware/Brave-Browser")),
               True, procs=("brave", "brave-browser"), label="Brave"),
        Target("firefox", web, "Firefox 快取", BROWSER_NOTE,
               lambda e: firefox_roots(e.at(".cache/mozilla/firefox"), e.at("snap/firefox/common/.cache/mozilla/firefox"),
                                       e.at(".var/app/org.mozilla.firefox/cache/mozilla/firefox")),
               True, procs=("firefox", "firefox-bin"), label="Firefox"),
        Target("discord", chat, "Discord 快取", "看過的圖片與影片暫存，不影響登入與訊息。",
               lambda e: electron_roots(e.at(".config/discord"), e.at("snap/discord/current/.config/discord")), True, procs=("Discord",), label="Discord"),
        Target("slack", chat, "Slack 快取", "看過的圖片與檔案預覽暫存，不影響登入與訊息。",
               lambda e: electron_roots(e.at(".config/Slack"), e.at("snap/slack/current/.config/Slack")), True, procs=("slack",), label="Slack"),
        Target("shader", gpu, "顯示卡著色器快取", "畫面破圖或更新驅動後出問題時再清。清掉後遊戲會重新產生，剛開始玩時可能短暫卡頓。",
               lambda e: [e.at(".cache/mesa_shader_cache"), e.at(".cache/mesa_shader_cache_db"), e.at(".cache/nvidia/GLCache"), e.at(".nv/GLCache")]),
        Target("dev", dev, "開發工具下載快取", "npm、pip、Yarn、Go 的下載與編譯暫存。清掉後，下次安裝或編譯會比較久。",
               lambda e: [e.at(".npm/_cacache"), e.at(".cache/pip"), e.at(".cache/yarn"), e.at(".cache/go-build")]),
        Target("trash", "資源回收筒", "資源回收筒", "清空後無法復原，請先確認裡面沒有要救回的檔案。只處理主資料夾的回收筒，隨身碟和其他磁碟請在「檔案」裡清空。", kind="trash"),
    ]


class Plan:
    def __init__(self):
        self.files = []
        self.dirs = []
        self.bytes = 0
        self.items = 0
        self.blocked = ""


class Cleaner:
    def __init__(self, env=None, is_running=running, in_use=open_paths, now=time.time):
        self.env = env or Env()
        self.is_running = is_running
        self.in_use = in_use
        self.now = now

    def safe_root(self, root):
        """只接受家目錄底下的快取資料夾，以及系統的 /tmp、/var/crash。"""
        if os.path.islink(root):
            return False
        real = os.path.realpath(root)
        if real in (os.path.realpath(self.env.tmp), os.path.realpath(self.env.crash)):
            return True
        # 至少在家目錄底下兩層，避免整個 ~/.cache 或 ~/.config 被當成快取
        return is_under(real, self.env.home) and len(os.path.relpath(real, self.env.home).split("/")) >= 2

    def roots(self, t):
        return [r for r in t.roots(self.env) if os.path.isdir(r) and self.safe_root(r)]

    def trash_dir(self):
        return self.env.at(".local/share/Trash")

    def present(self, t):
        return os.path.isdir(self.trash_dir() + "/files") if t.kind == "trash" else bool(self.roots(t))

    def scan(self, t, days, cancelled=lambda: False):
        plan = Plan()
        if t.kind == "trash":
            for path in _children(self.trash_dir() + "/files"):
                plan.items += 1
                try:
                    plan.bytes += os.lstat(path).st_size if not os.path.isdir(path) or os.path.islink(path) else \
                        sum(f.size for f in walk(path, cancelled).files)
                except OSError:
                    pass
            return plan
        if t.procs and self.is_running(t.procs):
            plan.blocked = t.label + " 執行中（可能在背景），完全結束後才能清理"
        cutoff = self.now() - days * 86400
        busy = self.in_use() if t.kind == "temp" else set()
        for root in self.roots(t):
            if t.kind == "cache":
                self._add(plan, walk(root, cancelled))
            else:
                self._scan_shared(plan, t, root, cutoff, busy, cancelled)
        plan.items = len(plan.files)
        plan.bytes = sum(f.size for f in plan.files)
        return plan

    def _scan_shared(self, plan, t, root, cutoff, busy, cancelled):
        """/tmp 與 /var/crash 是多人共用的資料夾：只處理自己的，並以最上層項目為單位判斷。"""
        uid = os.getuid()
        busy = {p for p in busy if is_under(p, root)}
        for path in _children(root):
            try:
                st = os.lstat(path)
            except OSError:
                continue
            # .X0-lock 是目前桌面工作階段的鎖定檔，登入後就不會再更動，看起來像舊檔案
            if st.st_uid != uid or re.match(r"\.X\d+-lock$", os.path.basename(path)):
                continue
            if stat.S_ISREG(st.st_mode):
                if t.kind == "crash":
                    ok = path.endswith((".crash", ".upload", ".uploaded"))
                else:
                    ok = max(st.st_mtime, st.st_ctime) < cutoff and path not in busy
                if ok:
                    plan.files.append(FileItem(path, st.st_size, st.st_mtime, (st.st_dev, st.st_ino)))
            elif stat.S_ISDIR(st.st_mode) and t.kind == "temp":
                if os.path.ismount(path) or any(p == path or p.startswith(path + "/") for p in busy):
                    continue
                tree = walk(path, cancelled)
                if tree.errors or tree.special or tree.foreign or tree.newest >= cutoff:
                    continue
                plan.dirs.append(path)
                self._add(plan, tree)

    @staticmethod
    def _add(plan, tree):
        plan.files += tree.files
        plan.dirs += tree.dirs

    def clean(self, t, days, log, cancelled=lambda: False):
        """重新掃描後再刪除，不使用畫面上可能過期的結果。回傳 (釋放位元組, 刪除數, 略過數, 訊息)。"""
        plan = self.scan(t, days, cancelled)
        if plan.blocked:
            return 0, 0, 0, plan.blocked
        log("# " + t.name)
        if t.kind == "trash":
            return self._empty_trash(log, cancelled)
        freed = deleted = skipped = 0
        message = ""
        for f in plan.files:
            if cancelled():
                message = "已停止"
                break
            try:
                os.unlink(f.path)
            except OSError as e:
                skipped += 1
                log("略過（%s）\t%s" % (e.strerror, f.path))
                continue
            deleted += 1
            freed += f.size
            log("已刪除\t" + f.path)
        if not message:
            for d in reversed(plan.dirs):
                try:
                    os.rmdir(d)     # 只會移除空資料夾
                except OSError:
                    pass
        return freed, deleted, skipped, message

    def _empty_trash(self, log, cancelled):
        freed = deleted = skipped = 0
        message = ""
        for path in _children(self.trash_dir() + "/files"):
            if cancelled():
                return freed, deleted, skipped, "已停止"
            size = 0
            try:
                if os.path.isdir(path) and not os.path.islink(path):
                    make_writable(path)
                    tree = walk(path)
                    if tree.mounted:        # rmtree 會走進掛載點，刪掉其他位置的檔案
                        message = "有資料夾裡面含有掛載點，沒有刪除，請先卸載"
                        raise OSError("裡面有掛載點")
                    size = sum(f.size for f in tree.files)
                    shutil.rmtree(path)     # 不會跟隨符號連結
                else:
                    size = os.lstat(path).st_size
                    os.unlink(path)
            except OSError as e:
                skipped += 1
                freed += max(0, size - sum(f.size for f in walk(path).files)) if os.path.isdir(path) else 0
                log("略過（%s）\t%s" % (e, path))
                continue
            freed += size
            deleted += 1
            log("已刪除\t" + path)
            try:
                os.unlink(os.path.join(self.trash_dir(), "info", os.path.basename(path) + ".trashinfo"))
            except OSError:
                pass
        return freed, deleted, skipped, message


# ==================== 效能設定 ====================

def data_root():
    base = os.environ.get("XDG_STATE_HOME") or os.path.expanduser("~/.local/state")
    return os.path.join(base, "pcbooster")


class BackupStore:
    """還原紀錄。檔案損毀時停止動作，不會覆蓋掉。"""

    def __init__(self, path=None):
        self.path = path or os.path.join(data_root(), "backup.json")

    def load(self):
        if not os.path.exists(self.path):
            return {}
        try:
            with open(self.path, encoding="utf-8") as f:
                data = json.load(f)
            if not isinstance(data, dict):
                raise ValueError()
            return data
        except (OSError, ValueError):
            raise UserError("還原紀錄檔讀取失敗，為了保住原始設定，暫停所有變更。檔案位置：" + self.path)

    def put(self, key, value):
        data = self.load()
        data[key] = value
        write_atomic(self.path, json.dumps(data, ensure_ascii=False, indent=1))

    def remove(self, key):
        data = self.load()
        if key in data:
            del data[key]
            write_atomic(self.path, json.dumps(data, ensure_ascii=False, indent=1))


class Tweak:
    """read() 回傳目前的值；不支援時丟出 UserError 說明原因。"""

    def __init__(self, id, name, description, want, read, write, labels, recommended=False, admin=False, restart=False, note=""):
        self.id = id
        self.name = name
        self.description = description
        self.want = want
        self.read = read
        self.write = write
        self.labels = labels
        self.recommended = recommended
        self.admin = admin
        self.restart = restart
        self.note = note

    def state(self):
        """回傳 (是否支援, 是否已套用, 說明)。"""
        try:
            v = self.read()
        except UserError as e:
            return False, False, str(e)
        return True, v == self.want, self.labels.get(v, "目前是 " + v)


class TweakManager:
    def __init__(self, store):
        self.store = store

    def can_restore(self, t):
        return t.id in self.store.load()

    def apply(self, t):
        before = t.read()
        if before == t.want:
            return
        created = t.id not in self.store.load()
        if created:
            self.store.put(t.id, before)
        try:
            t.write(t.want)
            if t.read() != t.want:
                raise UserError("設定沒有生效，可能由其他軟體管理。")
        except Exception:
            if t.read() != before:
                t.write(before)
            if created and t.read() == before:
                self.store.remove(t.id)
            raise

    def restore(self, t):
        data = self.store.load()
        if t.id not in data:
            raise UserError("沒有這個項目的還原紀錄。")
        t.write(data[t.id])
        if t.read() != data[t.id]:
            raise UserError("還原沒有生效，紀錄已保留，可以稍後再試。")
        self.store.remove(t.id)


def _need(command, why):
    if not has(command):
        raise UserError(why)


def _checked(args):
    r = run(args)
    if r.code != 0:
        raise UserError("無法變更設定：" + tail(r.err or r.out, 3))


def read_profile():
    _need("powerprofilesctl", "這台電腦沒有電源模式服務")
    r = run(["powerprofilesctl", "get"])
    if r.code != 0:
        raise UserError("電源模式服務沒有在執行")
    if not re.search(r"^\s*\*?\s*performance:", run(["powerprofilesctl", "list"]).out, re.M):
        raise UserError("這台電腦的硬體不提供效能模式")
    return r.out.strip()


def read_animations():
    _need("gsettings", "只支援 GNOME 桌面")
    r = run(["gsettings", "get", "org.gnome.desktop.interface", "enable-animations"])
    if r.code != 0 or r.out.strip() not in ("true", "false"):
        raise UserError("只支援 GNOME 桌面")
    return r.out.strip()


def read_powermizer():
    _need("nvidia-settings", "需要 NVIDIA 顯示卡與 nvidia-settings")
    r = run(["nvidia-settings", "-t", "-q", "[gpu:0]/GpuPowerMizerMode"])
    v = r.out.strip()
    if r.code != 0 or not v.isdigit():
        raise UserError("目前的桌面工作階段不支援（通常是 Wayland）")
    return v


def display_devices():
    """顯示卡在 /sys 的資料夾和廠商代碼。lspci 會喚醒休眠中的顯示卡，讀這裡不會。"""
    return [(d, read_text(d + "/vendor").strip()) for d in _children(SYS + "/bus/pci/devices") if read_text(d + "/class").startswith("0x03")]


NVIDIA = "0x10de"


def can_sleep(device):
    """筆電的獨立顯示卡沒有工作時會自動休眠。"""
    return read_text(device + "/power/control").strip() == "auto" and read_text(device + "/boot_vga").strip() != "1"


def read_prime():
    _need("prime-select", "只適用有兩張顯示卡的 NVIDIA 筆電")
    v = run(["prime-select", "query"]).out.strip()
    if v not in ("nvidia", "intel", "on-demand"):
        raise UserError("只適用有兩張顯示卡的 NVIDIA 筆電")
    if {vendor for _d, vendor in display_devices()} == {NVIDIA}:
        raise UserError("目前只有 NVIDIA 顯示卡在運作，不需要切換")
    return v


def write_prime(v):
    if v not in ("nvidia", "intel", "on-demand"):
        raise UserError("不支援的顯示卡模式：" + v)
    r = run_admin(["/usr/bin/prime-select", v])
    if re.search(r"^Error:", r.err, re.M):      # prime-select 失敗時仍然回傳 0，只在錯誤輸出說明原因
        raise UserError("沒有切換成功：" + tail(r.err, 3))


def all_tweaks():
    return [
        Tweak("profile", "效能電源模式", "讓 CPU 更快升到高時脈。會增加耗電與發熱，筆電用電池時不建議。", "performance",
              read_profile, lambda v: _checked(["powerprofilesctl", "set", v]),
              {"performance": "效能模式", "balanced": "平衡模式", "power-saver": "省電模式"}, recommended=True),
        Tweak("powermizer", "NVIDIA 最高效能模式", "讓 NVIDIA 顯示卡維持高時脈，減少時脈切換造成的卡頓。待機耗電會增加。", "1",
              read_powermizer, lambda v: _checked(["nvidia-settings", "-a", "[gpu:0]/GpuPowerMizerMode=" + v]),
              {"0": "自動調整", "1": "最高效能", "2": "自動"}, note="登出或重新開機後會恢復預設，需要時再套用。"),
        Tweak("prime", "固定使用 NVIDIA 顯示卡", "雙顯示卡筆電全程使用獨立顯示卡，不再切換到內建顯示卡。續航會明顯縮短。", "nvidia",
              read_prime, write_prime, {"nvidia": "固定使用 NVIDIA", "intel": "只用內建顯示卡", "on-demand": "依需要切換"}, admin=True, restart=True),
        Tweak("animations", "關閉桌面動畫", "省略視窗與選單的動畫，操作感覺更直接。對遊戲效能沒有影響。", "false",
              read_animations, lambda v: _checked(["gsettings", "set", "org.gnome.desktop.interface", "enable-animations", v]),
              {"true": "動畫開啟中", "false": "動畫已關閉"}),
    ]


# ==================== 開機啟動 ====================

ENABLED_KEY = "X-GNOME-Autostart-enabled"


def desktop_get(text, key):
    section = ""
    for line in text.splitlines():
        s = line.strip()
        if s.startswith("[") and s.endswith("]"):
            section = s
        elif section == "[Desktop Entry]" and "=" in s and not s.startswith("#"):
            k, v = s.split("=", 1)
            if k.strip() == key:
                return v.strip()
    return None


def desktop_set(text, key, value):
    """只改 [Desktop Entry] 區段裡的一個鍵，其他內容原封不動。"""
    lines = text.splitlines()
    section, last = "", -1
    for i, line in enumerate(lines):
        s = line.strip()
        if s.startswith("[") and s.endswith("]"):
            section = s
            if s == "[Desktop Entry]":
                last = i
        elif section == "[Desktop Entry]":
            if s:
                last = i
            if "=" in s and not s.startswith("#") and s.split("=", 1)[0].strip() == key:
                lines[i] = key + "=" + value
                return "\n".join(lines) + "\n"
    if last < 0:
        raise UserError("啟動檔格式不正確，沒有變更。")
    lines.insert(last + 1, key + "=" + value)
    return "\n".join(lines) + "\n"


class AutostartEntry:
    def __init__(self, file, name, command, system, enabled, protected):
        self.file = file
        self.name = name
        self.command = command
        self.system = system
        self.enabled = enabled
        self.protected = protected


class Autostart:
    """停用方式與 GNOME「啟動應用程式」相同。系統項目以使用者設定覆蓋，不更動系統檔案。"""

    def __init__(self, user_dir=None, system_dir="/etc/xdg/autostart", desktop=None):
        self.user_dir = user_dir or os.path.join(os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config"), "autostart")
        self.system_dir = system_dir
        self.desktops = [d for d in (desktop if desktop is not None else os.environ.get("XDG_CURRENT_DESKTOP", "")).split(":") if d]

    def _names(self, folder):
        return [os.path.basename(p) for p in _children(folder) if p.endswith(".desktop")]

    def list(self):
        out = []
        system = set(self._names(self.system_dir))
        for file in sorted(system | set(self._names(self.user_dir))):
            user_text = read_text(os.path.join(self.user_dir, file))
            text = user_text or read_text(os.path.join(self.system_dir, file))
            if desktop_get(text, "Exec") is None and desktop_get(text, "Name") is None:
                continue
            only = [d for d in (desktop_get(text, "OnlyShowIn") or "").split(";") if d]
            never = [d for d in (desktop_get(text, "NotShowIn") or "").split(";") if d]
            if (only and not set(only) & set(self.desktops)) or set(never) & set(self.desktops):
                continue
            enabled = desktop_get(text, "Hidden") != "true" and desktop_get(text, ENABLED_KEY) != "false"
            name = desktop_get(text, "Name[zh_TW]") or desktop_get(text, "Name") or shown(file)
            hidden_part = desktop_get(text, "NoDisplay") == "true" and file in system
            out.append(AutostartEntry(file, name, desktop_get(text, "Exec") or "", file in system, enabled, hidden_part))
        return sorted(out, key=lambda e: (e.protected, not e.enabled, e.name.lower()))

    def set_enabled(self, entry, enabled):
        if entry.protected:
            raise UserError("這是桌面環境需要的系統元件，不能停用。")
        user_path = os.path.join(self.user_dir, entry.file)
        system_text = read_text(os.path.join(self.system_dir, entry.file))
        text = read_text(user_path) or system_text
        if not text:
            raise UserError("找不到這個啟動項目，請重新整理。")
        text = desktop_set(text, ENABLED_KEY, "true" if enabled else "false")
        if enabled and desktop_get(text, "Hidden") == "true":
            text = desktop_set(text, "Hidden", "false")
        system_on = desktop_get(system_text, ENABLED_KEY) != "false"
        if enabled and system_text and system_on and text == desktop_set(system_text, ENABLED_KEY, "true"):
            # 覆蓋檔和系統原檔相同，移除覆蓋檔就恢復原狀
            if os.path.lexists(user_path):
                os.unlink(user_path)
        else:
            write_atomic(user_path, text)
        entry.enabled = enabled


# ==================== 監看 ====================

class Gpu:
    def __init__(self):
        self.name = ""
        self.load = self.temp = self.clock = self.power = self.mem_used = self.mem_total = None
        self.throttle = False
        self.asleep = False


class Snapshot:
    def __init__(self):
        self.cpu = 0.0
        self.ghz = None
        self.mem_total = self.mem_used = 0
        self.disk_total = self.disk_free = 0
        self.gpu = Gpu()
        self.groups = []


def _num(text):
    try:
        return float(text)
    except (TypeError, ValueError):
        return None


class Sampler:
    NVIDIA_FIELDS = ("name", "utilization.gpu", "temperature.gpu", "clocks.gr", "power.draw", "memory.used", "memory.total",
                     "clocks_throttle_reasons.active")

    def __init__(self):
        self.nvidia = has("nvidia-smi")
        self.amd = self._find_amd()
        self.sleeper = self._find_sleeper()
        self.amd_sleeper = self.amd if self.amd and can_sleep(self.amd) else None
        self.clock = time.monotonic
        self.rest_until = 0.0
        self.last_gpu = Gpu()
        self.gpu_name = gpu_names()[0] if gpu_names() else ""
        self._cpu = self._cpu_times()
        self._ticks = {}
        self._processes(1)

    @staticmethod
    def _find_sleeper():
        """會自動休眠的 NVIDIA 顯示卡，沒有就是 None。"""
        return next((d for d, vendor in display_devices() if vendor == NVIDIA and can_sleep(d)), None)

    @staticmethod
    def _find_amd():
        for card in _children(SYS + "/class/drm"):
            if re.match(r"card\d+$", os.path.basename(card)) and os.path.exists(card + "/device/gpu_busy_percent"):
                return card + "/device"
        return None

    @staticmethod
    def _cpu_times():
        v = [int(x) for x in read_text(PROC + "/stat").splitlines()[0].split()[1:9]]
        return sum(v), v[3] + v[4]      # 總時間、閒置（idle + iowait）

    def read(self):
        s = Snapshot()
        total, idle = self._cpu_times()
        span = max(1, total - self._cpu[0])
        s.cpu = min(100.0, max(0.0, 100.0 * (span - (idle - self._cpu[1])) / span))
        self._cpu = (total, idle)
        freqs = [int(t) for t in (read_text(c + "/cpufreq/scaling_cur_freq").strip() for c in _children(SYS + "/devices/system/cpu")
                                  if re.match(r"cpu\d+$", os.path.basename(c))) if t.isdigit()]
        if freqs:
            s.ghz = sum(freqs) / len(freqs) / 1e6
        info = dict(re.findall(r"^(\w+):\s+(\d+)", read_text(PROC + "/meminfo"), re.M))
        s.mem_total = int(info.get("MemTotal", 0)) * 1024
        s.mem_used = s.mem_total - int(info.get("MemAvailable", 0)) * 1024
        disk = shutil.disk_usage("/")
        s.disk_total, s.disk_free = disk.total, disk.free
        self._read_gpu(s.gpu)
        s.groups = self._processes(span)
        return s

    def _let_sleep(self, g, device):
        """讀取數值會喚醒休眠中的顯示卡，一直查詢就永遠不會休眠，白白耗電。傳回 True 表示這次不要查詢。"""
        if not device:
            return False
        if read_text(device + "/power/runtime_status").strip() == "suspended":
            g.asleep = True
            return True
        if self.clock() < self.rest_until:      # 剛才沒有負載，先不查詢，讓它有機會休眠
            g.__dict__.update(self.last_gpu.__dict__)
            return True
        return False

    def _remember(self, g, device):
        self.last_gpu = g
        if device and not g.load:
            self.rest_until = self.clock() + 30

    def _read_gpu(self, g):
        g.name = self.gpu_name
        if self.nvidia and self._let_sleep(g, self.sleeper):
            return
        if self.nvidia:
            r = run(["nvidia-smi", "--query-gpu=" + ",".join(self.NVIDIA_FIELDS), "--format=csv,noheader,nounits", "-i", "0"], timeout=5)
            f = [x.strip() for x in r.out.strip().split(",")]
            if r.code == 0 and len(f) == len(self.NVIDIA_FIELDS):
                g.name, g.load, g.temp, g.clock, g.power = f[0], _num(f[1]), _num(f[2]), _num(f[3]), _num(f[4])
                g.mem_used, g.mem_total = [int(v * MB) if v is not None else None for v in (_num(f[5]), _num(f[6]))]
                try:
                    g.throttle = int(f[7], 16) & 0x60 != 0      # 軟體或硬體溫度限制
                except ValueError:
                    pass
                self._remember(g, self.sleeper)
                return
            if r.code != 0:
                self.nvidia = False
        if self.amd and not self._let_sleep(g, self.amd_sleeper):
            g.load = _num(read_text(self.amd + "/gpu_busy_percent").strip())
            for h in _children(self.amd + "/hwmon"):
                t = _num(read_text(h + "/temp1_input").strip())
                p = _num(read_text(h + "/power1_average").strip())
                g.temp = t / 1000 if t is not None else None
                g.power = p / 1e6 if p is not None else None
            used, tot = _num(read_text(self.amd + "/mem_info_vram_used").strip()), _num(read_text(self.amd + "/mem_info_vram_total").strip())
            if used is not None and tot:
                g.mem_used, g.mem_total = int(used), int(tot)
            self._remember(g, self.amd_sleeper)

    def _processes(self, span):
        groups, ticks = {}, {}
        uid = os.getuid()
        mine = own_chain()
        for pid in pids():
            p = read_proc(pid)
            if not p:
                continue
            ticks[(pid, p.start)] = p.ticks
            g = groups.setdefault(p.name, ProcessGroup(p.name))
            g.members.append((pid, p.start))
            g.memory += p.memory
            old = self._ticks.get((pid, p.start))
            if old is not None:
                g.cpu += 100.0 * (p.ticks - old) / span
            if p.uid != uid or pid in mine or PROTECTED_PROCESSES.match(p.name):
                g.can_end = False
        self._ticks = ticks
        return list(groups.values())


def own_chain():
    """自己以及上層的程式（例如啟動本工具的終端機），結束它們會連帶結束本工具。"""
    chain, pid = set(), os.getpid()
    while pid > 1 and pid not in chain:
        chain.add(pid)
        p = read_proc(pid)
        if not p:
            break
        pid = p.ppid
    return chain


# ==================== 檔案分析 ====================

class Found:
    def __init__(self, item, group, home):
        self.path = item.path
        self.size = item.size
        self.mtime = item.mtime
        self.group = group
        self.kind = kind_of(item.path)
        self.program = is_program(item.path, home)


KINDS = {
    "影片": "mp4 mkv avi mov wmv webm", "壓縮檔": "zip 7z rar gz tar xz zst bz2", "映像檔": "iso img vhd vhdx vmdk vdi qcow2",
    "程式或安裝檔": "deb rpm snap flatpak appimage run exe msi", "圖片": "jpg jpeg png heic raw psd tif tiff", "音訊": "mp3 wav flac m4a ogg",
    "文件": "pdf doc docx xls xlsx ppt pptx odt ods odp",
}
SKIP_DIRS = {"/proc", "/sys", "/dev", "/run", "/snap", "/lost+found"}
SKIP_DUPLICATES = {"node_modules", "snap", "steamapps"}


def skip_dir(path, name, home, duplicates):
    """回收筒裡的檔案不算；找重複檔案時，也不看程式自己管理的資料夾（隱藏資料夾）和開機會清空的暫存資料夾。"""
    if path in SKIP_DIRS or name == ".Trash" or name.startswith(".Trash-") or name == "$RECYCLE.BIN" or path == os.path.join(home, ".local/share/Trash"):
        return True
    return duplicates and (name.startswith(".") or name in SKIP_DUPLICATES or path in ("/tmp", "/var/tmp"))


def kind_of(path):
    ext = os.path.splitext(path)[1].lower().lstrip(".")
    for k, exts in KINDS.items():
        if ext in exts.split():
            return k
    return "其他"


def is_program(path, home):
    return not is_under(path, home) and path.startswith(("/usr/", "/opt/", "/var/", "/lib", "/bin", "/sbin", "/etc/", "/boot/", "/root/")) \
        or "/steamapps/" in path or is_under(path, os.path.join(home, "snap")) or is_under(path, os.path.join(home, ".var"))


def find_files(root, duplicates, home, cancelled, progress):
    root = os.path.realpath(root)       # 選到的資料夾可能是連到其他磁碟的符號連結
    try:
        dev = os.lstat(root).st_dev
    except OSError:
        raise UserError("無法讀取這個資料夾。")
    stack, seen = [root], 0
    while stack:
        if cancelled():
            raise Cancelled()
        folder = stack.pop()
        if seen % 200 == 0:
            progress(folder)
        seen += 1
        try:
            with os.scandir(folder) as it:
                entries = list(it)
        except OSError:
            continue
        for e in entries:
            try:
                st = e.stat(follow_symlinks=False)
            except OSError:
                continue
            if stat.S_ISDIR(st.st_mode):
                if st.st_dev == dev and not skip_dir(e.path, e.name, home, duplicates):
                    stack.append(e.path)
            elif stat.S_ISREG(st.st_mode):
                yield FileItem(e.path, st.st_size, st.st_mtime, (st.st_dev, st.st_ino))


def find_large(root, minimum, limit, home, cancelled=lambda: False, progress=lambda p: None):
    hits = [f for f in find_files(root, False, home, cancelled, progress) if f.size >= minimum]
    return [Found(f, 0, home) for f in sorted(hits, key=lambda f: -f.size)[:limit]]


def _hash(path, limit, cancelled):
    h = hashlib.blake2b()
    try:
        with open(path, "rb") as f:
            left = limit
            while left > 0:
                if cancelled():
                    raise Cancelled()
                chunk = f.read(min(1 << 20, left))
                if not chunk:
                    break
                h.update(chunk)
                left -= len(chunk)
    except OSError:
        return None
    return h.digest()


def _by_hash(items, limit, cancelled, progress):
    groups = {}
    for f in items:
        progress(f.path)
        d = _hash(f.path, limit, cancelled)
        if d is not None:
            groups.setdefault(d, []).append(f)
    return [g for g in groups.values() if len(g) > 1]


def find_duplicates(root, minimum, home, cancelled=lambda: False, progress=lambda p: None):
    """先比大小，再比開頭 64 KB，最後比完整內容。硬連結只算一份。"""
    sizes = {}
    for f in find_files(root, True, home, cancelled, progress):
        if f.size >= max(1, minimum):
            sizes.setdefault(f.size, {}).setdefault(f.ino, f)
    sets = []
    for size, unique in sizes.items():
        if len(unique) < 2:
            continue
        for head in _by_hash(list(unique.values()), 65536, cancelled, progress):
            sets += [head] if size <= 65536 else _by_hash(head, 1 << 62, cancelled, progress)
    sets.sort(key=lambda s: -s[0].size * (len(s) - 1))
    return [Found(f, i + 1, home) for i, s in enumerate(sets) for f in sorted(s, key=lambda f: f.mtime)]


def why_not_trash(selected, everything):
    for g in {f.group for f in selected if f.group}:
        if sum(f.group == g for f in selected) >= sum(f.group == g for f in everything):
            return "第 %d 組的檔案全部被選取了。每一組至少要保留一份，請取消勾選其中一個。" % g
    for f in selected:
        if f.program:
            return "「%s」屬於已安裝的程式，刪除可能讓軟體無法使用。請改用「軟體移除」。" % os.path.basename(f.path)
    return ""


def unchanged(f):
    try:
        st = os.lstat(f.path)
    except OSError:
        return False
    return stat.S_ISREG(st.st_mode) and st.st_size == f.size and st.st_mtime == f.mtime


def move_to_trash(f, kept=()):
    """回傳空字串代表成功。放不進回收筒時只會回報失敗，不會改成永久刪除。kept 是同一次掃描中沒有勾選的檔案。"""
    if not unchanged(f):
        return "掃描後有變動或已不存在，沒有處理"
    if f.group and not any(k.group == f.group and unchanged(k) for k in kept):
        return "同組要保留的那一份已經不在或有變動，所以保留，請重新掃描"
    r = run(["gio", "trash", "--", f.path], timeout=120)
    return "" if r.code == 0 else (tail(r.err, 1) or "無法移到資源回收筒")


# ==================== 軟體移除 ====================

App = namedtuple("App", "kind id name version size")

# 移除這些套件會讓桌面、網路或系統無法使用
KEEP_PACKAGES = re.compile(
    r"^(ubuntu-(desktop|minimal|standard|session|settings|release).*|gdm3|gnome-(shell|session|control-center|settings-daemon|terminal).*|"
    r"linux-(generic|image|headers|modules).*|network-manager|systemd.*|sudo|apt|dpkg|snapd|bash|coreutils|libc6|python3|python3-(gi|minimal).*|"
    r"gir1\.2-gtk-3\.0|xorg|xserver-xorg|xwayland|nautilus|policykit-1|polkitd|pkexec|grub.*|shim-signed|nvidia-driver-.*|initramfs-tools)$")
SUPPORT_SNAPS = re.compile(r"^(core\d*|bare|snapd.*|gnome-\d.*|gtk-common-themes|kf\d.*|mesa-.*|ffmpeg-.*|gaming-graphics-.*)$")


def list_apps(folder="/usr/share/applications"):
    apps = []
    names = {}
    for path in _children(folder):
        if not path.endswith(".desktop"):
            continue
        text = read_text(path)
        if desktop_get(text, "NoDisplay") == "true" or not desktop_get(text, "Name"):
            continue
        names[path] = desktop_get(text, "Name[zh_TW]") or desktop_get(text, "Name")
    owners = {}
    if names:
        for line in run(["dpkg", "-S"] + list(names)).out.splitlines():
            pkg, _, path = line.partition(": ")
            pkg = pkg.split(",")[0].split(":")[0]
            if path in names and not pkg.startswith("diversion"):
                owners.setdefault(pkg, names[path])
    if owners:
        out = run(["dpkg-query", "-W", "-f=${Package}\\t${Version}\\t${Installed-Size}\\n"] + list(owners)).out
        for line in out.splitlines():
            f = line.split("\t")
            if len(f) == 3 and f[0] in owners and not KEEP_PACKAGES.match(f[0]):
                apps.append(App("apt", f[0], owners[f[0]], f[1], int(f[2]) * 1024 if f[2].isdigit() else 0))
    for line in run(["snap", "list"]).out.splitlines()[1:]:
        f = line.split()
        if len(f) < 6 or SUPPORT_SNAPS.match(f[0]) or f[-1] in ("base", "core", "snapd", "kernel", "gadget"):
            continue
        try:
            size = os.stat("/var/lib/snapd/snaps/%s_%s.snap" % (f[0], f[2])).st_size
        except OSError:
            size = 0
        apps.append(App("snap", f[0], f[0], f[1], size))
    return sorted(apps, key=lambda a: (-a.size, a.name.lower()))


def simulate(args):
    """預先演練 apt 動作，回傳會被移除的套件。"""
    r = run(["apt-get", "-s"] + args, timeout=60)
    if r.code != 0:
        raise UserError("無法確認會影響哪些套件：\n" + tail(r.err or r.out))
    return re.findall(r"^Remv (\S+)", r.out, re.M)


def check_removal(packages):
    risky = [p for p in packages if KEEP_PACKAGES.match(p.split(":")[0])]
    if risky:
        raise UserError("這個動作會連帶移除系統需要的套件（%s），已停止。" % "、".join(risky[:5]))
    return packages


def apt_admin(args):
    # 遇到使用者改過的設定檔時保留使用者的版本，不停下來詢問
    keep = ["-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold"]
    return run_admin(["/usr/bin/env", "DEBIAN_FRONTEND=noninteractive", "/usr/bin/apt-get", "-y"] + keep + args)


def remove_app(app, expected):
    if app.kind == "snap":
        # 不經過 pkexec 時，snap 只有在終端機裡才會詢問密碼，從圖形程式執行一定會被拒絕
        run_admin(["/usr/bin/snap", "remove", app.id])
        return
    if check_removal(simulate(["remove", app.id])) != expected:
        raise UserError("要移除的套件和剛才確認的不同，請重新操作一次。")
    apt_admin(["remove", app.id])


# ==================== 硬體資訊與建議 ====================

def gpu_names():
    out = run(["lspci"]).out
    names = re.findall(r"(?:VGA compatible controller|3D controller|Display controller): (.+)", out)
    names = [re.sub(r"\s*\(rev .*\)$", "", n) for n in names]
    # 獨立顯示卡排前面
    return sorted(names, key=lambda n: 0 if "NVIDIA" in n else 1 if "AMD" in n or "ATI" in n else 2)


def short_gpu(name):
    """型號通常在最後一組括號；AMD 的第一組是廠商，沒有型號括號時取廠商後面的文字。"""
    tags = [t for t in re.findall(r"\[([^\]]+)\]", name) if t != "AMD/ATI"]
    return tags[-1] if tags else re.sub(r"^.*\[AMD/ATI\]\s*", "", name)


class Hardware:
    def __init__(self):
        self.items = []         # (分組, 名稱, 內容)
        self.summary = ""

    def add(self, group, name, value):
        if value and value.strip():
            self.items.append((group, name, value.strip()))

    def text(self):
        out, last = ["電腦硬體資訊  " + time.strftime("%Y-%m-%d %H:%M")], None
        for group, name, value in self.items:
            if group != last:
                out += ["", "[" + group + "]"]
                last = group
            out.append(name + "：" + value)
        return "\n".join(out)


def read_hardware():
    h = Hardware()
    release = dict(re.findall(r'^(\w+)="?([^"\n]*)"?$', read_text("/etc/os-release"), re.M))
    h.add("系統", "作業系統", release.get("PRETTY_NAME", "Linux"))
    h.add("系統", "核心版本", os.uname().release)
    dmi = SYS + "/class/dmi/id/"
    h.add("系統", "主機板", read_text(dmi + "board_vendor").strip() + " " + read_text(dmi + "board_name").strip())
    bios = read_text(dmi + "bios_version").strip()
    h.add("系統", "BIOS 版本", bios + ("（" + read_text(dmi + "bios_date").strip() + "）" if bios else ""))
    info = read_text(PROC + "/cpuinfo")
    cpu = re.search(r"^model name\s*:\s*(.+)$", info, re.M)
    cpu = cpu.group(1) if cpu else ""
    h.add("處理器", "型號", cpu)
    threads = len(re.findall(r"^processor\s*:", info, re.M))
    cores = len(set(zip(re.findall(r"^physical id\s*:\s*(\d+)", info, re.M), re.findall(r"^core id\s*:\s*(\d+)", info, re.M))))
    h.add("處理器", "核心／執行緒", "%d／%d" % (cores or threads, threads) if threads else "")
    mem = re.search(r"^MemTotal:\s+(\d+)", read_text(PROC + "/meminfo"), re.M)
    total = int(mem.group(1)) * 1024 if mem else 0
    h.add("記憶體", "總容量", fmt_bytes(total) if total else "")
    gpus = gpu_names()
    for n in gpus:
        h.add("顯示卡", "型號", n)
    driver = re.search(r"NVRM version:.*?\s(\d+\.\d+(?:\.\d+)?)\s", read_text(PROC + "/driver/nvidia/version"))
    h.add("顯示卡", "NVIDIA 驅動程式", driver.group(1) if driver else "")
    try:
        disks = json.loads(run(["lsblk", "-J", "-d", "-b", "-o", "NAME,MODEL,SIZE,ROTA,TYPE,TRAN"]).out or "{}").get("blockdevices", [])
    except ValueError:
        disks = []
    for d in disks:
        if d.get("type") != "disk" or str(d.get("name", "")).startswith(("loop", "zram", "ram")):
            continue
        spinning = d.get("rota") in (True, "1", 1)
        if not int(d.get("size") or 0):
            continue        # 沒有插卡的讀卡機
        # 多數隨身碟會回報自己是旋轉式硬碟，所以 USB 裝置不判斷類型
        kind = "USB 裝置" if d.get("tran") == "usb" else "NVMe SSD" if d.get("tran") == "nvme" else "傳統硬碟" if spinning else "SSD"
        h.add("儲存裝置", (d.get("model") or d["name"]).strip(), fmt_bytes(int(d.get("size") or 0)) + "，" + kind)
    usage = shutil.disk_usage("/")
    h.add("磁碟區", "/", "可用 %s／共 %s" % (fmt_bytes(usage.free), fmt_bytes(usage.total)))
    short = re.sub(r"\((R|TM)\)|\s*@.*$|\bCPU\b|\bProcessor\b", "", cpu, flags=re.I)
    h.summary = "　".join(x for x in (re.sub(r"\s+", " ", short).strip(), short_gpu(gpus[0]) if gpus else "", fmt_bytes(total) + " 記憶體" if total else "") if x)
    return h


PAGE_CLEAN, PAGE_TWEAKS, PAGE_STARTUP, PAGE_PROCESSES = "clean", "tweaks", "startup", "processes"


def advise(snap, tweaks_off, startup_on):
    """回傳 (是否需要注意, 文字, 頁面)。"""
    out = []
    if snap:
        if snap.gpu.throttle:
            out.append((True, "顯示卡因為溫度過高正在降速。請清理灰塵並檢查風扇，這比任何軟體設定都有效。", None))
        elif snap.gpu.temp is not None and snap.gpu.temp >= 83:
            out.append((True, "顯示卡溫度 %.0f °C 偏高，建議檢查散熱。" % snap.gpu.temp, None))
        if snap.disk_total and snap.disk_free < snap.disk_total * 0.15:
            out.append((True, "系統磁碟只剩 %s 可用空間，建議清理。" % fmt_bytes(snap.disk_free), PAGE_CLEAN))
        if snap.mem_total and snap.mem_used > snap.mem_total * 0.85:
            out.append((True, "記憶體已用 %.0f%%，關閉不用的程式可以減少卡頓。" % (100.0 * snap.mem_used / snap.mem_total), PAGE_PROCESSES))
    out += [(False, "「%s」尚未套用。" % n, PAGE_TWEAKS) for n in tweaks_off]
    if startup_on > 8:
        out.append((False, "有 %d 個程式會在登入時自動啟動，停用不需要的可以減少背景負擔。" % startup_on, PAGE_STARTUP))
    return out


# ==================== 系統維護 ====================

class Job:
    """prepare() 回傳確認訊息（None 表示不需要做）；work() 執行並回傳結果文字。"""

    def __init__(self, group, name, description, button, work, admin=False, prepare=None):
        self.group = group
        self.name = name
        self.description = description
        self.button = button
        self.work = work
        self.admin = admin
        self.prepare = prepare


def launch(*args):
    def go():
        if not has(args[0]):
            raise UserError("這台電腦沒有安裝 " + args[0] + "。")
        subprocess.Popen(list(args), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
        return ""
    return go


def admin_job(*args):
    return lambda: tail(run_admin(list(args)).out) or "已完成。"


def old_snaps():
    """使用者自己停用的 Snap 也標示為 disabled，移除它會移除整個軟體，所以只列出另有使用中版本的。"""
    rows = [f for f in (line.split() for line in run(["snap", "list", "--all"]).out.splitlines()[1:]) if len(f) >= 6]
    active = {f[0] for f in rows if "disabled" not in f[-1]}
    return [(f[0], f[2]) for f in rows if "disabled" in f[-1] and f[0] in active]


# 名稱和版本只當作參數傳入，不會被當成指令；放在同一次授權裡，避免每個版本都問一次密碼
REMOVE_SNAPS = 'while [ $# -gt 1 ]; do /usr/bin/snap remove "$1" --revision="$2" || exit 1; shift 2; done'


def prepare_old_snaps():
    items = old_snaps()
    return "會移除以下舊版本，目前使用的版本不受影響：\n\n" + "\n".join("• %s（修訂 %s）" % i for i in items) if items else None


def remove_old_snaps():
    items = old_snaps()
    if items:
        run_admin(["/bin/sh", "-c", REMOVE_SNAPS, "sh"] + [x for item in items for x in item])
    return "已移除 %d 個舊版本。" % len(items)


def autoremove_list():
    """apt 會自動保留使用中與最新的核心，這裡再確認一次不會移除目前正在執行的核心。"""
    pkgs = simulate(["autoremove"])
    current = os.uname().release
    if any(current in p for p in pkgs):
        raise UserError("清單包含目前正在使用的核心，已停止。請重新開機後再試。")
    # 清單由 apt 判定為沒有其他軟體需要，舊核心和 systemd 的附屬套件可以移除，本體不行
    check_removal([p for p in pkgs if not re.match(r"linux-(image|headers|modules)|systemd-(?!sysv|resolved|timesyncd|oomd)", p)])
    return pkgs


def prepare_autoremove():
    pkgs = autoremove_list()
    if not pkgs:
        return None
    return "會移除以下 %d 個不再需要的套件：\n\n%s%s" % (len(pkgs), "\n".join("• " + p for p in pkgs[:15]), "\n…" if len(pkgs) > 15 else "")


def autoremove():
    autoremove_list()
    apt_admin(["autoremove"])
    return "已移除不再需要的套件。"


def trim_ssd():
    # 參數和 Ubuntu 每週自動執行的相同，只處理 /etc/fstab 裡的磁碟，不動隨身碟。64 表示部分磁碟成功
    r = run_admin(["/usr/sbin/fstrim", "--listed-in", "/etc/fstab:/proc/self/mountinfo", "--verbose", "--quiet-unsupported"], ok=(0, 64))
    text = tail(r.out) or "已完成。"
    return text + "\n\n以下磁碟沒有完成：\n" + tail(r.err, 4) if r.code == 64 else text


def vacuum_journal():
    # 不加 --rotate：它會先封存使用中的檔案，而清理以整個檔案為單位，可能連最近幾天的記錄一起刪掉
    r = run_admin(["/usr/bin/journalctl", "--vacuum-time=14d"])
    freed = [s for s in re.findall(r"freed (\S+) of archived", r.err + r.out) if s != "0B"]
    return "已刪除舊的系統記錄檔，釋放 " + "、".join(freed) + "。" if freed else "沒有需要清理的舊系統記錄檔。"


def failed_services():
    out = run(["systemctl", "--failed", "--no-legend", "--plain"]).out.strip()
    return "以下服務啟動失敗：\n\n" + out if out else "所有系統服務都正常。"


def all_jobs():
    return [
        Job("深度清理", "清除 APT 下載快取", "刪除已安裝過的套件安裝檔，不影響已安裝的軟體。", "執行", admin_job("/usr/bin/apt-get", "clean"), True),
        Job("深度清理", "移除不再需要的套件", "移除其他軟體曾經需要、現在用不到的套件。執行前會先列出清單。", "執行", autoremove, True, prepare_autoremove),
        Job("深度清理", "移除舊版 Snap", "Snap 更新後會保留舊版本。移除後無法退回舊版。", "執行", remove_old_snaps, True, prepare_old_snaps),
        Job("深度清理", "清理舊系統記錄", "刪除 14 天前開始記錄、已經封存的系統記錄檔。使用中的記錄檔不受影響。", "執行", vacuum_journal, True),
        Job("磁碟與系統健康", "SSD 最佳化（TRIM）", "通知 SSD 哪些空間已經沒有使用，維持寫入速度。系統平常每週會自動執行。", "執行", trim_ssd, True),
        Job("磁碟與系統健康", "磁碟健康檢查", "開啟「磁碟」工具，可查看硬碟的 SMART 健康狀態。", "開啟", launch("gnome-disks")),
        Job("磁碟與系統健康", "磁碟使用量分析", "用圖表查看哪些資料夾最佔空間。", "開啟", launch("baobab")),
        Job("磁碟與系統健康", "檢查系統服務", "列出啟動失敗的系統服務。", "檢查", failed_services),
        Job("磁碟與系統健康", "修復中斷的安裝", "更新或安裝途中斷電、當機後，用來完成未完成的設定。你改過的設定檔會保留。", "執行",
            admin_job("/usr/bin/env", "DEBIAN_FRONTEND=noninteractive", "/usr/bin/dpkg", "--force-confdef", "--force-confold", "--configure", "-a"), True),
        Job("網路與設定", "清除 DNS 快取", "網站搬家後連不上時使用。不影響瀏覽紀錄。", "執行",
            lambda: (_checked(["resolvectl", "flush-caches"]), "已清除 DNS 快取。")[1]),
        Job("網路與設定", "軟體更新", "安裝系統與軟體更新。", "開啟", launch("update-manager")),
        Job("網路與設定", "額外驅動程式", "安裝或切換 NVIDIA 等專用驅動程式，對遊戲效能影響很大。", "開啟", launch("software-properties-gtk", "--open-tab=4")),
        Job("網路與設定", "電源設定", "調整電源模式、螢幕關閉與自動休眠。", "開啟", launch("gnome-control-center", "power")),
    ]


class CleanLog:
    """清理紀錄。每一項刪除後立即寫入；寫不進去時先留著下次再寫，不會擋住清理，因為磁碟全滿正是最需要清理的時候。"""

    def __init__(self):
        self.path = os.path.join(data_root(), "logs", time.strftime("clean-%Y%m%d-%H%M%S.log"))
        self.pending = bytearray()
        self.file = None

    def write(self, line):
        self.pending += (line + "\n").encode("utf-8", "surrogateescape")
        self.flush()

    def flush(self):
        try:
            if self.file is None:
                os.makedirs(os.path.dirname(self.path), exist_ok=True)
                self.file = open(self.path, "ab", buffering=0)
            del self.pending[:self.file.write(self.pending) or 0]
        except OSError:
            pass

    def close(self):
        """傳回紀錄是否完整。"""
        self.flush()
        if self.file:
            self.file.close()
        return not self.pending


# ==================== 圖形介面 ====================

# 背景工作的性質：CHANGE 會變更系統，不能中途丟下；READ 只讀取；STOPPABLE 會檢查取消要求
CHANGE, READ, STOPPABLE = "change", "read", "stoppable"

# 顏色與形狀。名稱和數值與 Windows 版的 windows/src/Theme.xaml 相同，測試會檢查兩者是否一致。
# 白字放在 Accent 上只有 4.0:1，所以有文字的藍色底一律用 AccentFill。
PALETTES = {
    "Light": {
        "Window": "#F5F5F7", "Sidebar": "#EBEBF0", "Card": "#FFFFFF", "Line": "#E1E1E6", "Ink": "#1D1D1F", "Muted": "#5A5A5F",
        "Accent": "#007AFF", "AccentFill": "#0071E3", "AccentHover": "#0067D1", "AccentPressed": "#0058B0", "AccentText": "#0064C8", "AccentSoft": "#E3F0FF",
        "OnAccent": "#FFFFFF", "Good": "#1A7A35", "Warn": "#8F5200", "Fill": "#E6E6EB", "FillHover": "#DCDCE2", "FillPressed": "#CFCFD6",
        "Hover": "#E2E2E8", "Selected": "#D8D8DF", "Field": "#FFFFFF", "FieldLine": "#818187", "Track": "#E1E1E6", "Focus": "#0068D9",
        "Thumb": "#86868C", "Raised": "#FFFFFF",
    },
    "Dark": {
        "Window": "#1C1C1E", "Sidebar": "#252527", "Card": "#2A2A2C", "Line": "#3D3D40", "Ink": "#F5F5F7", "Muted": "#B6B6BC",
        "Accent": "#0A84FF", "AccentFill": "#0071E3", "AccentHover": "#0067D1", "AccentPressed": "#0062C4", "AccentText": "#5AABFF", "AccentSoft": "#17385C",
        "OnAccent": "#FFFFFF", "Good": "#32D15A", "Warn": "#FFB340", "Fill": "#3E3E42", "FillHover": "#4A4A4E", "FillPressed": "#57575C",
        "Hover": "#333336", "Selected": "#424246", "Field": "#1F1F21", "FieldLine": "#8E8E93", "Track": "#3A3A3E", "Focus": "#5EB0FF",
        "Thumb": "#74747A", "Raised": "#66666B",
    },
    # 高對比一律採用佈景主題自己的顏色
    "Contrast": {
        "Window": "@theme_bg_color", "Sidebar": "@theme_bg_color", "Card": "@theme_bg_color", "Line": "@theme_fg_color", "Ink": "@theme_fg_color", "Muted": "@theme_fg_color",
        "Accent": "@theme_selected_bg_color", "AccentFill": "@theme_selected_bg_color", "AccentHover": "@theme_selected_bg_color",
        "AccentPressed": "@theme_selected_bg_color", "AccentText": "@theme_fg_color", "AccentSoft": "@theme_bg_color",
        "OnAccent": "@theme_selected_fg_color", "Good": "@theme_fg_color", "Warn": "@theme_fg_color", "Fill": "@theme_bg_color",
        "FillHover": "mix(@theme_bg_color, @theme_fg_color, 0.15)", "FillPressed": "mix(@theme_bg_color, @theme_fg_color, 0.3)",
        "Hover": "mix(@theme_bg_color, @theme_fg_color, 0.1)", "Selected": "mix(@theme_bg_color, @theme_fg_color, 0.2)",
        "Field": "@theme_bg_color", "FieldLine": "@theme_fg_color", "Track": "@theme_bg_color", "Focus": "@theme_selected_bg_color",
        "Thumb": "@theme_fg_color", "Raised": "@theme_bg_color",
    },
}

# 字級與圓角是像素，Motion 是秒
SHAPE = {
    "TextFigure": 32, "TextTitle": 26, "TextHeading": 16, "TextSmall": 13,
    "RadiusCard": 12, "RadiusControl": 8, "RadiusSmall": 6, "RadiusCheck": 4,
    "ShadowCard": 0.07, "DisabledOpacity": 0.45, "Motion": 0.18,
}

# 規則都限定在 .pcb-root（主視窗的內容區）：Wayland 的標題列也在視窗節點底下，限定在視窗會改到關閉等按鈕。
# 對話框與下拉選單維持桌面的佈景主題。使用者關閉系統動畫（gtk-enable-animations）時，GTK 會自行停用 transition。
# GTK 只在使用鍵盤時畫出 outline，外框和控制項之間留有間隙，不靠顏色也看得出來。
# 頁面裡沒有可操作的項目時，Tab 會停在捲動區，讓方向鍵可以捲動。捲動區不會畫 outline，所以改用內側陰影當外框。
STYLE = """
window.pcb { background-color: @pcb_Window; background-image: none; }
.pcb-root { color: @pcb_Ink; }
.pcb-root window { color: @theme_fg_color; }
.pcb-root label { color: inherit; }
.pcb-root separator { background-color: @pcb_Line; background-image: none; }
.pcb-root viewport { border: none; background-color: transparent; background-image: none; }
.pcb-root spinner { color: @pcb_Accent; }

.pcb-root .dim-label { color: @pcb_Muted; opacity: 1; }
.pcb-root .pcb-title { font-size: ${TextTitle}pt; font-weight: 600; }
.pcb-root .pcb-h2 { font-size: ${TextHeading}pt; font-weight: 600; }
.pcb-root .pcb-big { font-size: ${TextFigure}pt; font-weight: 600; }
.pcb-root .pcb-small { font-size: ${TextSmall}pt; }
.pcb-root .pcb-name { font-weight: 600; }
.pcb-root .pcb-good { color: @pcb_Good; font-weight: 600; }
.pcb-root .pcb-warn { color: @pcb_Warn; }
.pcb-root .pcb-accent { color: @pcb_AccentText; }

.pcb-root button, .pcb-root check, .pcb-root switch, .pcb-root row, .pcb-root entry, .pcb-root slider {
  transition: background-color ${Motion}s ease, border-color ${Motion}s ease, opacity ${Motion}s ease;
}
.pcb-root button, .pcb-root checkbutton, .pcb-root row, .pcb-root treeview, .pcb-root switch slider {
  outline-color: @pcb_Focus; outline-style: solid; outline-width: 2px; outline-offset: 2px; -gtk-outline-radius: ${RingOutside}px;
}
.pcb-root scrolledwindow:focus { box-shadow: inset 0 0 0 2px @pcb_Focus; }

.pcb-root .pcb-card, .pcb-root .pcb-group {
  border: 1px solid @pcb_Line; border-radius: ${RadiusCard}px; background-color: @pcb_Card; box-shadow: 0 1px 4px rgba(0, 0, 0, ${ShadowCard});
}
.pcb-root .pcb-card { padding: 16px 20px; }
.pcb-root .pcb-table { padding: 4px 6px 6px 6px; }
.pcb-root .pcb-group { padding: 0 8px; }
.pcb-root list { border: none; background-color: transparent; background-image: none; color: @pcb_Ink; }
.pcb-root .pcb-row, .pcb-root .pcb-group row {
  padding: 12px; border: none; border-top: 1px solid @pcb_Line; background-color: transparent; background-image: none; color: @pcb_Ink; box-shadow: none;
}
.pcb-root .pcb-row:first-child, .pcb-root .pcb-group row:first-child { border-top-style: none; }

.pcb-root stacksidebar, .pcb-root stacksidebar viewport, .pcb-root stacksidebar list { border: none; background-color: @pcb_Sidebar; background-image: none; }
.pcb-root stacksidebar separator { min-height: 0; margin: 0; background-color: transparent; }
.pcb-root stacksidebar row {
  min-height: 20px; margin: 1px 10px; padding: 8px 12px; border: none; border-radius: ${RadiusControl}px;
  background-color: transparent; background-image: none; box-shadow: none;
}
.pcb-root stacksidebar row:first-child { margin-top: 16px; }
.pcb-root stacksidebar row:hover { background-color: @pcb_Hover; }
.pcb-root stacksidebar row:selected { background-color: @pcb_Selected; }
.pcb-root stacksidebar row label { padding: 0; color: @pcb_Ink; }
.pcb-root stacksidebar row:selected label { font-weight: 600; }
.pcb-root row { outline-offset: -3px; -gtk-outline-radius: ${RingInside}px; }

.pcb-root button {
  min-width: 16px; min-height: 22px; padding: 4px 14px; border: 1px solid transparent; border-radius: ${RadiusControl}px;
  background-color: @pcb_Fill; background-image: none; color: @pcb_Ink; box-shadow: none; text-shadow: none; -gtk-icon-shadow: none;
}
.pcb-root button:hover { background-color: @pcb_FillHover; }
.pcb-root button:active, .pcb-root button:checked { background-color: @pcb_FillPressed; }
.pcb-root button:disabled, .pcb-root checkbutton:disabled, .pcb-root switch:disabled { opacity: ${DisabledOpacity}; }
.pcb-root button.suggested-action { background-color: @pcb_AccentFill; color: @pcb_OnAccent; font-weight: 600; }
.pcb-root button.suggested-action:hover { background-color: @pcb_AccentHover; }
.pcb-root button.suggested-action:active { background-color: @pcb_AccentPressed; }
.pcb-root button.pcb-mini { min-height: 18px; padding: 4px 12px; font-size: ${TextSmall}pt; }
.pcb-root combobox arrow { color: @pcb_Muted; }

.pcb-root entry {
  min-height: 22px; padding: 4px 8px; border: 1px solid @pcb_FieldLine; border-radius: ${RadiusControl}px;
  background-color: @pcb_Field; background-image: none; color: @pcb_Ink; box-shadow: none;
}
.pcb-root entry:focus { border-color: @pcb_Focus; box-shadow: inset 0 0 0 1px @pcb_Focus; }
.pcb-root check {
  min-width: 16px; min-height: 16px; border: 1px solid @pcb_FieldLine; border-radius: ${RadiusCheck}px;
  background-color: @pcb_Field; background-image: none; color: @pcb_OnAccent; box-shadow: none; -gtk-icon-shadow: none;
}
.pcb-root check:hover { border-color: @pcb_Accent; }
.pcb-root check:active { background-color: @pcb_FillPressed; }
.pcb-root check:checked, .pcb-root check:indeterminate { border-color: @pcb_AccentFill; background-color: @pcb_AccentFill; }
.pcb-root switch {
  border: 1px solid @pcb_FieldLine; border-radius: 14px; background-color: @pcb_Track; background-image: none; color: @pcb_Muted;
  box-shadow: none; text-shadow: none; -gtk-icon-shadow: none;
}
.pcb-root switch:checked { border-color: @pcb_AccentFill; background-color: @pcb_AccentFill; color: @pcb_OnAccent; }
.pcb-root switch slider {
  min-width: 20px; min-height: 20px; margin: 1px; border: 1px solid @pcb_FieldLine; border-radius: 11px;
  background-color: @pcb_OnAccent; background-image: none; box-shadow: none; outline-offset: 3px; -gtk-outline-radius: 16px;
}
.pcb-root switch:checked slider { border-color: @pcb_OnAccent; }

.pcb-root progressbar trough { min-height: 8px; border: none; border-radius: 4px; background-color: @pcb_Track; background-image: none; box-shadow: none; }
.pcb-root progressbar progress { min-height: 8px; margin: 0; border: none; border-radius: 4px; background-color: @pcb_Accent; background-image: none; box-shadow: none; }

.pcb-root scrollbar { border: none; background-color: transparent; background-image: none; box-shadow: none; }
.pcb-root scrollbar.overlay-indicator { opacity: 1; }
.pcb-root scrollbar trough { border: none; background-color: transparent; background-image: none; box-shadow: none; }
.pcb-root scrollbar slider {
  min-width: 6px; min-height: 6px; margin: 0; border: 3px solid transparent; border-radius: 8px;
  background-color: @pcb_Thumb; background-image: none; background-clip: padding-box; box-shadow: none;
}
.pcb-root scrollbar.vertical slider { min-height: 40px; }
.pcb-root scrollbar.horizontal slider { min-width: 40px; }
.pcb-root scrollbar slider:hover, .pcb-root scrollbar slider:active { background-color: @pcb_Muted; }
.pcb-root undershoot { background-color: transparent; background-image: none; }
.pcb-root undershoot.top { box-shadow: inset 0 1px @pcb_Line; }
.pcb-root undershoot.bottom { box-shadow: inset 0 -1px @pcb_Line; }

.pcb-root treeview {
  border-top-color: @pcb_Line; border-left-color: @pcb_Line; background-color: @pcb_Card; color: @pcb_Ink;
  outline-offset: -3px; -gtk-outline-radius: ${RadiusSmall}px;
}
.pcb-root treeview:selected { background-color: @pcb_Selected; color: @pcb_Ink; }
.pcb-root treeview header button, .pcb-root treeview header button:hover, .pcb-root treeview header button:active {
  padding: 6px 10px; border: none; border-bottom: 1px solid @pcb_Line; border-radius: 0;
  background-color: @pcb_Card; color: @pcb_Muted; font-size: ${TextSmall}pt; font-weight: normal;
}
"""

# 高對比時底色都相同，按鈕、進度條和選取的頁面要有框線才分得出來。
# 表格選取的資料列用佈景主題的選取顏色；焦點環和已勾選的框原本也是這個顏色，在資料列上要改用文字的顏色才看得見。
CONTRAST_STYLE = """
.pcb-root button, .pcb-root progressbar trough { border: 1px solid @pcb_Ink; }
.pcb-root stacksidebar row:selected { box-shadow: inset 0 0 0 1px @pcb_Ink; }
.pcb-root treeview:selected { background-color: @pcb_AccentFill; color: @pcb_OnAccent; outline-color: @pcb_OnAccent; }
.pcb-root treeview check:selected { border-color: @pcb_OnAccent; }
"""


def palette_name(theme, scheme, prefer_dark):
    """依佈景主題名稱、桌面的 color-scheme 和「偏好深色」設定選擇調色盤。"""
    theme = theme.lower()
    if "highcontrast" in theme.replace("-", "").replace(" ", ""):
        return "Contrast"
    return "Dark" if scheme == "prefer-dark" or prefer_dark or theme.endswith(("-dark", ":dark")) else "Light"


def theme_css(name):
    """指定調色盤的完整樣式表。"""
    colors = "".join("@define-color pcb_%s %s;\n" % item for item in PALETTES[name].items())
    # 字級換算成 pt：一般情況下和像素值相同，使用者開啟桌面的「大型文字」時才會一起放大
    values = {key: value * 0.75 if key.startswith("Text") else value for key, value in SHAPE.items()}
    # 焦點環是同心圓角：在外側時比控制項大 4px（間隙 2px 加線寬 2px），在內側時小 1px
    style = string.Template(STYLE).substitute(values, RingOutside=SHAPE["RadiusControl"] + 4, RingInside=SHAPE["RadiusControl"] - 1)
    return colors + style + (CONTRAST_STYLE if name == "Contrast" else "")


def build_ui():
    """GTK 只在需要畫面時載入，核心功能可以在沒有桌面的環境測試。"""
    import gi
    # Gdk 也要指定版本：Ubuntu 同時裝有 GTK 4，沒有指定時會先載入新版，接著 GTK 3 就無法載入
    gi.require_version("Gtk", "3.0")
    gi.require_version("Gdk", "3.0")
    from gi.repository import Gdk, Gio, GLib, Gtk, Pango
    try:
        gi.require_foreign("cairo")
        can_draw = True
    except (ImportError, AttributeError):
        can_draw = False    # 少了繪圖模組時只顯示數值，不畫折線圖

    class Theme:
        """跟隨桌面的淺色、深色與高對比設定，改變時立即更新，不需要重新啟動。"""

        def __init__(self):
            self.name = None
            self.settings = Gtk.Settings.get_default()
            # 使用者自己的設定只在啟動時讀一次：apply 會改寫這個屬性，之後再讀就分不出是誰設定的
            self.prefer_dark = self.settings.get_property("gtk-application-prefer-dark-theme")
            self.provider = Gtk.CssProvider()
            Gtk.StyleContext.add_provider_for_screen(Gdk.Screen.get_default(), self.provider, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
            # 直接開啟不存在的 schema 會讓整個程式中止，所以先查詢；較舊的桌面沒有 color-scheme
            source = Gio.SettingsSchemaSource.get_default()
            schema = source.lookup("org.gnome.desktop.interface", True) if source else None
            self.desktop = Gio.Settings.new("org.gnome.desktop.interface") if schema and schema.has_key("color-scheme") else None
            self.settings.connect("notify::gtk-theme-name", lambda *_a: self.apply())
            if self.desktop:
                self.desktop.connect("changed::color-scheme", lambda *_a: self.apply())     # 要先連接再讀取，之後才會收到變更通知
            self.apply()

        def apply(self):
            theme = os.environ.get("GTK_THEME") or self.settings.get_property("gtk-theme-name") or ""     # GTK 以環境變數優先
            name = palette_name(theme, self.desktop.get_string("color-scheme") if self.desktop else "", self.prefer_dark)
            # 標題列與對話框由佈景主題繪製，要一起切換。高對比有自己的配色，維持使用者原本的設定
            dark = self.prefer_dark if name == "Contrast" else name == "Dark"
            if self.settings.get_property("gtk-application-prefer-dark-theme") != dark:
                self.settings.set_property("gtk-application-prefer-dark-theme", dark)
            if name != self.name:
                self.name = name
                try:
                    self.provider.load_from_data(theme_css(name).encode("utf-8"))
                except GLib.Error as e:     # 樣式有問題只影響外觀，功能照常
                    print("部分樣式沒有載入：%s" % e, file=sys.stderr)
            for window in Gtk.Window.list_toplevels():      # 折線圖是自己畫的，要另外通知
                window.queue_draw()

    def label(text="", css="", wrap=True, dim=False, xalign=0.0, chars=0):
        """chars 是最小寬度。捲動區以外的長文字一定要指定，否則 GTK 會以「一行一個字」計算視窗的最小高度。"""
        w = Gtk.Label(label=text, xalign=xalign)
        if chars:
            w.set_width_chars(chars)
        w.set_line_wrap(wrap)
        w.set_line_wrap_mode(Pango.WrapMode.WORD_CHAR)
        return styled(w, css + (" dim-label" if dim else ""))

    def button(text, action, primary=False, small=False):
        w = Gtk.Button(label=text)
        w.set_valign(Gtk.Align.CENTER)
        w.connect("clicked", lambda _b: action())
        return styled(w, "suggested-action" if primary else "pcb-mini" if small else "")

    def box(vertical=True, spacing=8, css=""):
        return styled(Gtk.Box(orientation=Gtk.Orientation.VERTICAL if vertical else Gtk.Orientation.HORIZONTAL, spacing=spacing), css)

    def styled(w, css):
        """css 是以空白分隔的樣式類別。"""
        for name in css.split():
            w.get_style_context().add_class(name)
        return w

    def inset(w, top=0, bottom=0):
        """頁面內容和視窗邊緣的距離。"""
        w.set_margin_start(28)
        w.set_margin_end(28)
        w.set_margin_top(top)
        w.set_margin_bottom(bottom)
        return w

    def scrolled(child):
        """留白放在捲動區裡面：捲軸才會靠在視窗邊緣，面板的陰影和焦點環也不會被切掉。"""
        w = Gtk.ScrolledWindow()
        w.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        w.add(inset(child, 4, 24))
        return w

    def framed(view, name):
        """放在面板裡的表格。GTK 3 不會依圓角裁切內容，所以面板四邊留有空間，避免表格的方角蓋住圓角。"""
        view.get_accessible().set_name(name)
        view.set_grid_lines(Gtk.TreeViewGridLines.HORIZONTAL)
        sw = Gtk.ScrolledWindow()
        sw.add(view)
        card = box(True, 0, "pcb-card pcb-table")
        card.pack_start(sw, True, True, 0)
        return inset(card)

    def section(parent, title):
        """標題在外、項目收在同一張面板裡的群組。傳回面板。"""
        head = label(title, "pcb-h2")
        head.set_margin_top(12 if parent.get_children() else 0)
        card = box(True, 0, "pcb-group")
        parent.pack_start(head, False, False, 0)
        parent.pack_start(card, False, False, 0)
        return card

    def fit(width, height):
        """視窗大小不超過螢幕的可用範圍，並預留標題列的高度。"""
        display = Gdk.Display.get_default()
        monitor = display.get_primary_monitor() or display.get_monitor(0)       # Wayland 沒有主要螢幕
        if not monitor:
            return width, height
        area = monitor.get_workarea()
        return min(width, area.width), min(height, area.height - 40)

    def clear(container):
        for c in container.get_children():
            container.remove(c)
            c.destroy()

    class Chart(Gtk.DrawingArea):
        """最近兩分鐘的使用率，固定 0 到 100%。"""

        def __init__(self, name):
            super().__init__()
            self.get_accessible().set_name(name)
            self.values = []
            self.hover = None
            self.set_size_request(-1, 120)
            self.add_events(Gdk.EventMask.POINTER_MOTION_MASK | Gdk.EventMask.LEAVE_NOTIFY_MASK)
            self.connect("draw", self.on_draw)
            self.connect("motion-notify-event", lambda _w, e: self.point(e.x))
            self.connect("leave-notify-event", lambda _w, _e: self.point(None))

        def point(self, x):
            self.hover = x
            self.queue_draw()
            return False

        def push(self, value):
            self.values = (self.values + [value])[-60:]
            self.queue_draw()

        def ink(self, cr, key, alpha=1.0):
            """取用樣式表目前的顏色，高對比時會是佈景主題的顏色。樣式沒有載入時改用文字顏色。"""
            context = self.get_style_context()
            found, color = context.lookup_color("pcb_" + key)
            if not found:
                color = context.get_color(Gtk.StateFlags.NORMAL)
            cr.set_source_rgba(color.red, color.green, color.blue, alpha)

        def on_draw(self, _w, cr):
            w, h = self.get_allocated_width() - 56, self.get_allocated_height() - 28
            left, top = 46, 8
            cr.set_font_size(SHAPE["TextSmall"])
            for v in (0, 50, 100):
                y = round(top + h * (1 - v / 100.0)) + 0.5
                self.ink(cr, "Line")
                cr.set_line_width(1)
                cr.move_to(left, y)
                cr.line_to(left + w, y)
                cr.stroke()
                self.ink(cr, "Muted")
                text = "%d%%" % v
                cr.move_to(left - 6 - cr.text_extents(text)[2], y + 4)
                cr.show_text(text)
            if not self.values:
                return False
            step = w / 59.0
            n = len(self.values)
            pts = [(left + w - (n - 1 - i) * step, top + h * (1 - v / 100.0)) for i, v in enumerate(self.values)]
            if n > 1:
                cr.move_to(pts[0][0], top + h)
                for p in pts:
                    cr.line_to(*p)
                cr.line_to(pts[-1][0], top + h)
                cr.close_path()
                self.ink(cr, "Accent", 0.12)
                cr.fill()
                cr.move_to(*pts[0])
                for p in pts[1:]:
                    cr.line_to(*p)
                self.ink(cr, "Accent")
                cr.set_line_width(2)
                cr.stroke()
            i = n - 1
            if self.hover is not None and step > 0:
                i = max(0, min(n - 1, n - 1 - int(round((left + w - self.hover) / step))))
            for key, radius in (("Card", 6), ("Accent", 4)):
                cr.new_path()
                cr.arc(pts[i][0], pts[i][1], radius, 0, 6.2832)
                self.ink(cr, key)
                cr.fill()
            if self.hover is not None:
                text = "%.0f%%" % self.values[i]
                self.ink(cr, "Ink")
                cr.move_to(max(left, min(left + w - 34, pts[i][0] - 14)), top + h + 16)
                cr.show_text(text)
            return False

    class Window(Gtk.ApplicationWindow):
        def __init__(self, app):
            super().__init__(application=app, title="PCBooster 電腦清理與效能工具")
            self.set_size_request(*fit(860, 560))
            self.set_default_size(*fit(1080, 740))
            self.busy = self.changing = False
            self.closing = threading.Event()
            self.cancel = threading.Event()
            self.snap = None
            self.hw = None
            self.cleaner = Cleaner()
            self.manager = TweakManager(BackupStore())
            self.autostart = Autostart()
            self.tweaks = all_tweaks()
            self.tweak_state = {}
            self.entries = []
            self.plans = {}
            self.found = []
            self.actions = []       # 忙碌時要停用的按鈕
            self.tweak_rows = {}
            self.tweak_error = ""
            self.apps_tried = False

            self.stack = Gtk.Stack()
            sidebar = Gtk.StackSidebar(stack=self.stack)
            sidebar.set_size_request(200, -1)
            body = box(False, 0)
            body.pack_start(sidebar, False, False, 0)
            body.pack_start(Gtk.Separator(orientation=Gtk.Orientation.VERTICAL), False, False, 0)
            body.pack_start(self.stack, True, True, 0)

            self.status = label("", "pcb-small", wrap=False, dim=True)
            self.status.set_ellipsize(Pango.EllipsizeMode.END)
            self.spinner = Gtk.Spinner()
            self.spinner.get_accessible().set_name("工作進行中")
            self.stop_button = button("停止", self.cancel.set, small=True)
            bar = inset(box(False, 12), 4, 4)
            bar.set_size_request(-1, 36)        # 「停止」出現時高度不變
            bar.pack_start(self.spinner, False, False, 0)
            bar.pack_start(self.status, True, True, 0)
            bar.pack_end(self.stop_button, False, False, 0)
            styled(self, "pcb")
            root = box(True, 0, "pcb-root")
            root.pack_start(body, True, True, 0)
            root.pack_start(Gtk.Separator(), False, False, 0)
            root.pack_start(bar, False, False, 0)
            self.add(root)

            self.page_overview()
            self.page_clean()
            self.page_tweaks()
            self.page_startup()
            self.page_processes()
            self.page_files()
            self.page_apps()
            self.page_hardware()
            self.page_jobs()
            self.stack.connect("notify::visible-child-name", lambda *_a: self.on_page())
            self.connect("notify::is-active", lambda *_a: self.on_focus())
            self.connect("delete-event", lambda *_a: self.on_close())
            self.connect("destroy", lambda _w: (self.closing.set(), self.cancel.set()))
            self.show_all()
            self.stop_button.hide()
            self.refresh_tweaks()
            self.load_startup()
            threading.Thread(target=self.sample_loop, daemon=True).start()
            threading.Thread(target=self.load_hardware, daemon=True).start()

        # ---------- 共用 ----------
        def page(self, key, title, subtitle, *buttons):
            outer = box(True, 16)
            head = inset(box(False, 8), 28)
            texts = box(True, 4)
            texts.set_margin_end(8)
            texts.pack_start(label(title, "pcb-title", wrap=False), False, False, 0)
            sub = label(subtitle, dim=True, chars=14)
            texts.pack_start(sub, False, False, 0)
            head.pack_start(texts, True, True, 0)
            for b in reversed(buttons):
                head.pack_end(b, False, False, 0)
            outer.pack_start(head, False, False, 0)
            self.stack.add_titled(outer, key, title)
            return outer, sub

        def act(self, text, action, primary=False, small=False):
            b = button(text, action, primary, small)
            self.actions.append(b)
            return b

        def confirm(self, text, yes):
            d = Gtk.MessageDialog(transient_for=self, modal=True, message_type=Gtk.MessageType.QUESTION, text=shown(text))
            d.add_button("取消", Gtk.ResponseType.CANCEL)
            d.add_button(yes, Gtk.ResponseType.OK)
            d.set_default_response(Gtk.ResponseType.CANCEL)
            answer = d.run()
            d.destroy()
            return answer == Gtk.ResponseType.OK

        def show_message(self, text):
            d = Gtk.MessageDialog(transient_for=self, modal=True, message_type=Gtk.MessageType.INFO, buttons=Gtk.ButtonsType.OK, text=shown(text))
            d.run()
            d.destroy()

        def post(self, fn, *args):
            def once():
                if not self.closing.is_set():
                    fn(*args)
                return False
            GLib.idle_add(once)

        def on_close(self):
            """變更系統的動作不能中途丟下：視窗一關，背景的安裝或移除就可能停在一半。"""
            if self.busy and self.changing:
                self.status.set_text("目前的動作還沒完成，完成後才能關閉視窗。")
                return True
            return False

        def set_busy(self, busy, text="", kind=CHANGE):
            self.busy = busy
            self.changing = kind == CHANGE
            self.status.set_text(text)
            for b in self.actions:
                b.set_sensitive(not busy)
            self.update_tweak_buttons()
            self.stop_button.set_visible(busy and kind == STOPPABLE)
            (self.spinner.start if busy else self.spinner.stop)()

        def work(self, text, fn, done, kind=CHANGE):
            """在背景執行；同一時間只跑一件，錯誤一律顯示給使用者。會檢查 self.cancel 的工作才標示為 STOPPABLE。"""
            if self.busy:
                return
            self.cancel.clear()
            self.set_busy(True, text, kind)

            def finish(result, error):
                self.set_busy(False)
                if isinstance(error, Cancelled):
                    self.status.set_text("已停止。")
                elif error is not None:
                    message = str(error) if isinstance(error, UserError) else "發生未預期的錯誤：%s" % error
                    self.status.set_text(message.splitlines()[0])
                    self.show_message(message)
                else:
                    done(result)
                self.load_apps_once()

            def thread():
                try:
                    result = fn()
                except Exception as e:      # 背景執行緒的例外要帶回畫面顯示
                    self.post(finish, None, e)
                else:
                    self.post(finish, result, None)
            threading.Thread(target=thread, daemon=True).start()

        def go(self, key):
            self.stack.set_visible_child_name(key)

        def on_page(self):
            name = self.stack.get_visible_child_name()
            if name == "processes":
                self.fill_processes()
            else:
                self.load_apps_once()

        def load_apps_once(self):
            """第一次開啟軟體頁時載入；當時若正在忙，會在工作結束後再載入。"""
            if self.stack.get_visible_child_name() == "apps" and not self.apps_tried and not self.busy:
                self.load_apps()

        def table(self, name, columns, types, right=(), expand=0):
            store = Gtk.ListStore(*types)
            view = Gtk.TreeView(model=store)
            for i, title in columns:
                cell = Gtk.CellRendererText()
                cell.set_padding(8, 8)
                cell.set_property("ellipsize", Pango.EllipsizeMode.END if i in expand_set(expand) else Pango.EllipsizeMode.NONE)
                if i in right:
                    cell.set_property("xalign", 1.0)
                col = Gtk.TreeViewColumn(title, cell, text=i)
                col.set_resizable(True)
                col.set_expand(i in expand_set(expand))
                if i in right:
                    col.set_alignment(1.0)
                view.append_column(col)
            return store, view, framed(view, name)

        # ---------- 總覽 ----------
        def page_overview(self):
            outer, self.summary = self.page("overview", "總覽", "正在讀取硬體資訊", self.act("掃描可清理的檔案", self.go_clean, True))
            grid = Gtk.Grid(column_spacing=16, row_spacing=16, column_homogeneous=True)
            self.meters = {}
            for i, (key, title) in enumerate((("cpu", "CPU 使用率"), ("gpu", "GPU 使用率"), ("mem", "記憶體"), ("disk", "系統磁碟"))):
                card = box(True, 4, "pcb-card")
                value, detail, bar = label("—", "pcb-big"), label("", dim=True), Gtk.ProgressBar()
                bar.get_accessible().set_name(title if title.endswith("使用率") else title + "使用率")
                chart = Chart(key.upper() + " 最近兩分鐘使用率") if can_draw and key in ("cpu", "gpu") else None
                card.pack_start(label(title, "pcb-h2"), False, False, 0)
                card.pack_start(value, False, False, 0)
                gauge = chart or bar
                gauge.set_margin_top(4)
                gauge.set_margin_bottom(4)
                card.pack_start(gauge, False, False, 0)
                card.pack_start(detail, False, False, 0)
                self.meters[key] = (value, detail, bar, chart)
                grid.attach(card, i % 2, i // 2, 1, 1)
            advice = box(True, 12, "pcb-card")
            advice.pack_start(label("可以改善的地方", "pcb-h2"), False, False, 0)
            self.advice_box = box(True, 12)
            self.advice_seen = None
            advice.pack_start(self.advice_box, False, False, 0)
            top = box(True, 12, "pcb-card")
            top.pack_start(label("目前最耗 CPU 的程式", "pcb-h2"), False, False, 0)
            self.top_grid = Gtk.Grid(column_spacing=16, row_spacing=8)
            top.pack_start(self.top_grid, False, False, 0)
            grid.attach(advice, 0, 2, 1, 1)
            grid.attach(top, 1, 2, 1, 1)
            outer.pack_start(scrolled(grid), True, True, 0)
            if not can_draw:
                hint = label("安裝 python3-gi-cairo 後可以顯示折線圖：sudo apt install python3-gi-cairo", dim=True)
                hint.set_selectable(True)
                outer.pack_start(inset(hint, bottom=20), False, False, 0)

        def go_clean(self):
            self.go("clean")
            self.scan()

        def sample_loop(self):
            try:
                sampler = Sampler()
                while not self.closing.wait(2):
                    self.post(self.accept, sampler.read())
            except Exception as e:      # 監看停止不影響其他功能，但要讓使用者知道
                self.post(self.status.set_text, "監看功能已停止：%s" % e)

        def load_hardware(self):
            try:
                hw = read_hardware()
            except Exception as e:
                self.post(self.summary.set_text, "無法讀取硬體資訊：%s" % e)
                return
            self.post(self.accept_hardware, hw)

        def meter(self, key, value, detail, fraction):
            v, d, bar, chart = self.meters[key]
            v.set_text(value)
            d.set_text(detail)
            if fraction is not None:
                if chart:
                    chart.push(fraction * 100)
                else:
                    bar.set_fraction(max(0.0, min(1.0, fraction)))

        def accept(self, s):
            self.snap = s
            self.meter("cpu", "%.0f%%" % s.cpu, "%.1f GHz" % s.ghz if s.ghz else "", s.cpu / 100)
            g = s.gpu
            parts = [fmt % v for fmt, v in (("%.0f °C", g.temp), ("%.0f MHz", g.clock), ("%.0f W", g.power)) if v is not None]
            if g.mem_used is not None and g.mem_total:
                parts.append("顯示記憶體 %s／%s" % (fmt_bytes(g.mem_used), fmt_bytes(g.mem_total)))
            self.meter("gpu", "%.0f%%" % g.load if g.load is not None else "休眠中" if g.asleep else "無法讀取", "，".join(parts) or g.name, g.load / 100 if g.load is not None else None)
            if s.mem_total:
                self.meter("mem", "%.0f%%" % (100 * s.mem_used / s.mem_total), "已用 %s，共 %s" % (fmt_bytes(s.mem_used), fmt_bytes(s.mem_total)), s.mem_used / s.mem_total)
            self.meter("disk", fmt_bytes(s.disk_free) + " 可用", "共 " + fmt_bytes(s.disk_total), 1 - s.disk_free / s.disk_total)
            clear(self.top_grid)
            for row, p in enumerate(sorted(s.groups, key=lambda p: (-p.cpu, -p.memory))[:6]):
                name = label(p.name, wrap=False)
                name.set_ellipsize(Pango.EllipsizeMode.END)
                name.set_hexpand(True)
                self.top_grid.attach(name, 0, row, 1, 1)
                self.top_grid.attach(label("%.1f%%" % p.cpu, xalign=1.0, wrap=False), 1, row, 1, 1)
                self.top_grid.attach(label(fmt_bytes(p.memory), xalign=1.0, wrap=False, dim=True), 2, row, 1, 1)
            self.top_grid.show_all()
            self.update_processes()
            self.update_advice()

        def update_advice(self):
            off = [t.name for t in self.tweaks if t.recommended and self.tweak_state.get(t.id, (False, True))[0] and not self.tweak_state[t.id][1]]
            items = advise(self.snap, off, sum(e.enabled and not e.protected for e in self.entries))
            if items == self.advice_seen:
                return
            self.advice_seen = items
            clear(self.advice_box)
            for important, text, target in items:
                row = box(False, 12)
                tag = label("需要注意" if important else "建議", "pcb-small pcb-name " + ("pcb-warn" if important else "pcb-accent"), wrap=False)
                tag.set_valign(Gtk.Align.START)
                tag.set_size_request(60, -1)
                row.pack_start(tag, False, False, 0)
                row.pack_start(label(text), True, True, 0)
                if target:
                    go = button("前往", lambda t=target: self.go(t), small=True)
                    go.get_accessible().set_description(text)
                    row.pack_end(go, False, False, 0)
                self.advice_box.pack_start(row, False, False, 0)
            if not items:
                self.advice_box.pack_start(label("目前沒有發現需要調整的地方。", dim=True), False, False, 0)
            self.advice_box.show_all()

        # ---------- 清理 ----------
        def page_clean(self):
            outer, _ = self.page("clean", "垃圾清理", "依類別勾選要清理的內容。清理可以釋放磁碟空間；套件快取與系統記錄請到「系統維護」處理。",
                                 button("清理紀錄", self.open_logs))
            line = inset(box(False, 8))
            line.pack_start(label("暫存檔只清理超過", wrap=False), False, False, 0)
            self.age = Gtk.ComboBoxText()
            self.age.get_accessible().set_name("暫存檔保留天數")
            for d in ("1", "3", "7", "30"):
                self.age.append(d, d + " 天")
            self.age.set_active_id("7")
            self.actions.append(self.age)       # 工作進行中不能改天數，避免確認的內容和實際刪除的不同
            line.pack_start(self.age, False, False, 0)
            line.pack_start(label("沒有更動的項目（變更後請重新掃描）", wrap=False, dim=True), False, False, 0)
            outer.pack_start(line, False, False, 0)
            holder = box(True, 12)
            self.clean_rows = {}
            self.clean_groups = []
            present = [t for t in targets() if self.cleaner.present(t)]
            for category in dict.fromkeys(t.category for t in present):
                card = box(True, 12, "pcb-card")
                head = Gtk.CheckButton()
                head.add(label(category, "pcb-h2"))
                total = label("", "pcb-h2", wrap=False, xalign=1.0)
                top = box(False, 8)
                top.pack_start(head, True, True, 0)
                top.pack_end(total, False, False, 0)
                card.pack_start(top, False, False, 0)
                members = [t for t in present if t.category == category]
                for t in members:
                    row = box(False, 8)
                    row.set_margin_start(24)
                    check = Gtk.CheckButton()
                    check.set_active(t.recommended)
                    check.set_valign(Gtk.Align.START)
                    check.get_accessible().set_name(t.name)
                    texts = box(True, 2)
                    texts.pack_start(label(t.name), False, False, 0)
                    texts.pack_start(label(t.description, "pcb-small", dim=True), False, False, 0)
                    size, note = label("尚未掃描", xalign=1.0), label("", "pcb-warn pcb-small", xalign=1.0)
                    side = box(True, 2)
                    side.pack_start(size, False, False, 0)
                    side.pack_start(note, False, False, 0)
                    row.pack_start(check, False, False, 0)
                    row.pack_start(texts, True, True, 0)
                    row.pack_end(side, False, False, 0)
                    card.pack_start(row, False, False, 0)
                    self.clean_rows[t.id] = (t, check, size, note)
                    check.connect("toggled", lambda _c: self.update_clean())
                group = (head, total, members)
                self.clean_groups.append(group)
                head.connect("clicked", lambda _h, g=group: self.toggle_group(g))
                holder.pack_start(card, False, False, 0)
            outer.pack_start(scrolled(holder), True, True, 0)
            foot = inset(box(False, 8), bottom=20)
            self.clean_total = label("按「掃描」查看可以釋放多少空間。掃描不會刪除任何檔案。", "pcb-name", chars=12)
            self.clean_button = self.act("清理勾選項目", self.clean, True)
            foot.pack_start(self.clean_total, True, True, 0)
            foot.pack_end(self.clean_button, False, False, 0)
            foot.pack_end(self.act("掃描", self.scan), False, False, 0)
            outer.pack_start(foot, False, False, 0)
            self.syncing = False
            self.age.connect("changed", lambda _c: self.age_changed())
            self.update_clean()

        def toggle_group(self, group):
            if self.syncing:
                return
            on = group[0].get_active()
            for t in group[2]:
                check = self.clean_rows[t.id][1]
                if check.get_sensitive():
                    check.set_active(on)
            self.update_clean()

        def chosen(self):
            return [t for t, check, _s, _n in self.clean_rows.values() if check.get_active() and check.get_sensitive() and t.id in self.plans]

        def update_clean(self):
            self.syncing = True
            for head, total, members in self.clean_groups:
                usable = [self.clean_rows[t.id][1] for t in members if self.clean_rows[t.id][1].get_sensitive()]
                on = sum(c.get_active() for c in usable)
                head.set_sensitive(bool(usable))
                head.set_inconsistent(0 < on < len(usable))
                head.set_active(bool(usable) and on == len(usable))
                scanned = all(t.id in self.plans for t in members)
                total.set_text(fmt_bytes(sum(self.plans[t.id].bytes for t in members)) if scanned else "")
            self.syncing = False
            if self.plans:
                chosen = self.chosen()
                stale = any(c.get_active() and c.get_sensitive() and id_ not in self.plans for id_, (_t, c, _s, _n) in self.clean_rows.items())
                text = "已勾選 %d 項，可釋放約 %s。" % (len(chosen), fmt_bytes(sum(self.plans[t.id].bytes for t in chosen))) if chosen \
                    else "" if stale else "沒有勾選任何項目。"
                self.clean_total.set_text(text + ("保留天數已變更，請重新掃描暫存檔。" if stale else ""))

        def scan(self, finished=""):
            days = int(self.age.get_active_id())
            items = [r[0] for r in self.clean_rows.values()]

            def done(plans):
                self.show_plans(plans)
                self.status.set_text(finished)
                if finished:
                    self.clean_total.set_text(finished)
            self.work("正在掃描可清理的檔案", lambda: {t.id: self.cleaner.scan(t, days, self.cancel.is_set) for t in items}, done, STOPPABLE)

        def reset_row(self, id_):
            self.plans.pop(id_, None)
            _t, check, size, note = self.clean_rows[id_]
            size.set_text("尚未掃描")
            note.set_text("")
            check.set_sensitive(True)

        def age_changed(self):
            """改變天數後，暫存檔原本的掃描結果就不準了。"""
            if "temp" in self.plans:
                self.reset_row("temp")
                self.update_clean()
                self.clean_total.set_text("保留天數已變更，請重新掃描暫存檔。")

        def show_plans(self, plans):
            self.plans.update(plans)
            for id_, p in plans.items():
                _t, check, size, note = self.clean_rows[id_]
                size.set_text("%s，%s 個檔案" % (fmt_bytes(p.bytes), format(p.items, ",")) if p.items else "沒有可清理的檔案")
                note.set_text(p.blocked)
                check.set_sensitive(bool(p.items) and not p.blocked)
            self.update_clean()

        def clean(self):
            chosen = self.chosen()
            if not chosen:
                self.show_message("請先掃描，並勾選至少一個有檔案可以清理的項目。")
                return
            days = int(self.age.get_active_id())

            # 刪除無法復原，所以確認視窗一律用當下重新掃描的結果，不用畫面上可能過期的數字
            def ready(plans):
                self.show_plans(plans)
                self.confirm_clean([t for t in chosen if plans[t.id].items and not plans[t.id].blocked], days)
            self.work("正在確認要清理的內容", lambda: {t.id: self.cleaner.scan(t, days, self.cancel.is_set) for t in chosen}, ready, STOPPABLE)

        def confirm_clean(self, chosen, days):
            if not chosen:
                self.show_message("勾選的項目目前沒有可以清理的檔案。")
                return
            total = sum(self.plans[t.id].bytes for t in chosen)
            text = "要永久刪除以下項目嗎？共約 %s，刪除後無法復原。\n\n%s" % (
                fmt_bytes(total), "\n".join("• %s（%s）" % (t.name, fmt_bytes(self.plans[t.id].bytes)) for t in chosen))
            if any(t.kind == "trash" for t in chosen):
                text += "\n\n包含資源回收筒，裡面的檔案清空後無法救回。"
            if not self.confirm(text, "刪除"):
                return

            def job():
                freed = deleted = skipped = 0
                notes = []
                log = CleanLog()
                for t in chosen:
                    if self.cancel.is_set():
                        notes.append("已提前停止")
                        break
                    try:
                        a, b, c, message = self.cleaner.clean(t, days, log.write, self.cancel.is_set)
                    except Cancelled:       # 前面已經刪除的數量仍然要回報
                        notes.append("已提前停止")
                        break
                    freed, deleted, skipped = freed + a, deleted + b, skipped + c
                    if message:
                        notes.append(t.name + "：" + message)
                if not log.close():
                    notes.append("磁碟空間不足或無法寫入，清理紀錄不完整")
                return freed, deleted, skipped, notes

            def done(r):
                message = "已釋放 %s，刪除 %s 個檔案%s。%s" % (fmt_bytes(r[0]), format(r[1], ","), "，略過 %s 個" % format(r[2], ",") if r[2] else "",
                                                     "；".join(r[3]))
                # 舊的數字已經不準；先把結果寫在頁面上，接下來的重新掃描被停止也看得到
                self.plans.clear()
                for id_ in self.clean_rows:
                    self.reset_row(id_)
                self.update_clean()
                self.clean_total.set_text(message)
                self.scan(message)
            self.work("正在清理", job, done, STOPPABLE)

        def open_logs(self):
            folder = os.path.join(data_root(), "logs")
            os.makedirs(folder, exist_ok=True)
            self.open_path(folder)

        def open_path(self, path):
            try:
                launch("xdg-open", path)()
            except UserError as e:
                self.show_message(str(e))

        # ---------- 效能 ----------
        def page_tweaks(self):
            outer, _ = self.page("tweaks", "效能調整", "調整 CPU 與 GPU 相關設定。變更前會先記下原本的值，隨時可以還原。",
                                 self.act("全部還原", self.restore_all), self.act("套用建議項目", self.apply_recommended, True))
            holder = box(True, 0)
            card = box(True, 0, "pcb-group")
            holder.pack_start(card, False, False, 0)
            for t in self.tweaks:
                row = box(False, 8, "pcb-row")
                texts = box(True, 4)
                texts.pack_start(label(t.name + ("（建議）" if t.recommended else ""), "pcb-name"), False, False, 0)
                texts.pack_start(label(t.description, "pcb-small", dim=True), False, False, 0)
                need = t.note or ("需要系統管理員授權，重新開機後生效" if t.admin else "")
                if need:
                    texts.pack_start(label(need, "pcb-warn pcb-small"), False, False, 0)
                state = label("讀取中", dim=True)
                state.set_size_request(170, -1)
                state.set_margin_start(8)
                undo = button("還原", lambda t=t: self.restore_tweak(t), small=True)
                do = button("套用", lambda t=t: self.apply_tweak(t), small=True)
                for b in (undo, do):
                    b.get_accessible().set_description(t.name)
                row.pack_start(texts, True, True, 0)
                row.pack_end(undo, False, False, 0)
                row.pack_end(do, False, False, 0)
                row.pack_end(state, False, False, 0)
                self.tweak_rows[t.id] = (state, do, undo)
                card.pack_start(row, False, False, 0)
            outer.pack_start(scrolled(holder), True, True, 0)

        def refresh_tweaks(self):
            def job():
                try:
                    store, error = self.manager.store.load(), ""
                except UserError as e:
                    store, error = {}, str(e)
                return {t.id: t.state() + (t.id in store,) for t in self.tweaks}, error

            def done(states, error):
                self.tweak_state = states
                self.tweak_error = error
                if error:
                    # 只寫在狀態列：跳出視窗再關閉會讓主視窗重新取得焦點，又觸發一次讀取
                    self.status.set_text(error)
                for id_, (supported, on, text, saved) in states.items():
                    state, _do, _undo = self.tweak_rows[id_]
                    state.set_text(text)
                    ctx = state.get_style_context()
                    (ctx.add_class if on else ctx.remove_class)("pcb-good")
                self.update_tweak_buttons()
                self.update_advice()

            threading.Thread(target=lambda: self.post(done, *job()), daemon=True).start()

        def tweaks_ready(self):
            if not self.tweak_state:
                self.show_message("正在讀取目前的設定，請稍候再試。")
            return bool(self.tweak_state)

        def update_tweak_buttons(self):
            for id_, (_state, do, undo) in self.tweak_rows.items():
                supported, on, _text, saved = self.tweak_state.get(id_, (False, False, "", False))
                do.set_sensitive(not self.busy and supported and not on)
                undo.set_sensitive(not self.busy and saved)

        def on_focus(self):
            """使用者可能剛從系統設定改完同一個項目回來，切回視窗時重新讀取。"""
            if self.is_active() and not (self.busy and self.changing):
                self.refresh_tweaks()

        def after_tweak(self, text):
            self.refresh_tweaks()
            self.status.set_text(text)

        def apply_tweak(self, t):
            self.work("正在套用「%s」" % t.name, lambda: self.manager.apply(t),
                      lambda _r: self.after_tweak("已套用「%s」%s。" % (t.name, "，重新開機後生效" if t.restart else "")))

        def restore_tweak(self, t):
            self.work("正在還原「%s」" % t.name, lambda: self.manager.restore(t),
                      lambda _r: self.after_tweak("「%s」已還原成套用前的設定%s。" % (t.name, "，重新開機後生效" if t.restart else "")))

        def batch(self, verb, items, action):
            def job():
                failed = []
                for t in items:
                    try:
                        action(t)
                    except Exception as e:
                        failed.append("• %s：%s" % (t.name, e))
                return failed

            def done(failed):
                self.after_tweak("已%s %d 項%s。" % (verb, len(items) - len(failed), "，%d 項失敗" % len(failed) if failed else ""))
                if failed:
                    self.show_message("以下項目沒有完成：\n\n" + "\n".join(failed))
            self.work("正在" + verb, job, done)

        def apply_recommended(self):
            if not self.tweaks_ready():
                return
            items = [t for t in self.tweaks if t.recommended and self.tweak_state.get(t.id, (False,))[0] and not self.tweak_state[t.id][1]]
            if not items:
                self.show_message("建議項目都已經套用，或這台電腦不支援。")
            elif self.confirm("要套用以下設定嗎？原本的設定會先存起來，隨時可以還原。\n\n" + "\n".join("• " + t.name for t in items), "套用"):
                self.batch("套用", items, self.manager.apply)

        def restore_all(self):
            if not self.tweaks_ready():
                return
            items = [t for t in self.tweaks if self.tweak_state.get(t.id, (0, 0, 0, False))[3]]
            if items:
                self.batch("還原", items, self.manager.restore)
            else:
                self.show_message(self.tweak_error or "沒有需要還原的項目。")

        # ---------- 開機啟動 ----------
        def page_startup(self):
            outer, _ = self.page("startup", "開機啟動", "停用登入時不需要自動啟動的程式。停用不會移除程式，隨時可以再啟用。", button("重新整理", self.load_startup))
            self.startup_box = Gtk.ListBox()
            self.startup_box.set_selection_mode(Gtk.SelectionMode.NONE)
            holder = box(True, 0)
            card = box(True, 0, "pcb-group")
            card.pack_start(self.startup_box, False, False, 0)
            holder.pack_start(card, False, False, 0)
            outer.pack_start(scrolled(holder), True, True, 0)

        def load_startup(self):
            self.entries = self.autostart.list()
            clear(self.startup_box)
            for e in self.entries:
                row = box(False, 12)
                texts = box(True, 4)
                texts.pack_start(label(e.name, "pcb-name"), False, False, 0)
                command = label(e.command, "pcb-small", dim=True, wrap=False)
                command.set_ellipsize(Pango.EllipsizeMode.END)
                texts.pack_start(command, False, False, 0)
                switch = Gtk.Switch(active=e.enabled, valign=Gtk.Align.CENTER, sensitive=not e.protected)
                switch.get_accessible().set_name(e.name)
                switch.connect("state-set", lambda s, on, e=e: self.toggle_startup(s, on, e))
                row.pack_start(texts, True, True, 0)
                row.pack_end(switch, False, False, 0)
                row.pack_end(label("系統元件" if e.protected else "系統" if e.system else "目前使用者", "pcb-small", dim=True, wrap=False), False, False, 0)
                self.startup_box.add(row)
            self.startup_box.show_all()
            self.update_advice()

        def toggle_startup(self, switch, on, entry):
            if on == entry.enabled:
                return False
            try:
                self.autostart.set_enabled(entry, on)
            except (UserError, OSError) as e:
                self.show_message(str(e))
                switch.set_active(entry.enabled)
                return True
            self.status.set_text("「%s」已%s。" % (entry.name, "啟用，下次登入會自動啟動" if on else "停用，下次登入不會自動啟動"))
            self.update_advice()
            return False

        # ---------- 執行中程式 ----------
        def page_processes(self):
            self.by_memory = Gtk.CheckButton(label="依記憶體排序")
            self.by_memory.connect("toggled", lambda _c: self.fill_processes())
            outer, _ = self.page("processes", "執行中程式", "數值每兩秒更新，順序固定以免按錯。系統必要的程式不能結束。",
                                 self.by_memory, button("重新排序", self.fill_processes))
            self.proc_store, self.proc_view, card = self.table(
                "執行中程式", ((0, "名稱"), (1, "數量"), (2, "CPU"), (3, "記憶體"), (4, "說明")), (str, str, str, str, str), (1, 2, 3))
            outer.pack_start(card, True, True, 0)
            foot = inset(box(False, 8), bottom=20)
            foot.pack_end(self.act("結束選取的程式", self.end_process), False, False, 0)
            outer.pack_start(foot, False, False, 0)

        @staticmethod
        def process_row(p):
            return [p.name, str(len(p.members)), "%.1f%%" % p.cpu, fmt_bytes(p.memory), "" if p.can_end else "系統程式"]

        def fill_processes(self):
            if not self.snap:
                return
            key = (lambda p: (-p.memory,)) if self.by_memory.get_active() else (lambda p: (-p.cpu, -p.memory))
            self.proc_store.clear()
            for p in sorted(self.snap.groups, key=key):
                self.proc_store.append(self.process_row(p))

        def update_processes(self):
            if self.stack.get_visible_child_name() != "processes":
                return
            if not len(self.proc_store):    # 第一次取樣完成前就開啟這一頁
                self.fill_processes()
                return
            current = {p.name: p for p in self.snap.groups}
            for row in self.proc_store:
                p = current.get(row[0])
                values = self.process_row(p) if p else [row[0], "0", "—", "—", "已結束"]
                for i, v in enumerate(values):
                    if row[i] != v:
                        row[i] = v

        def end_process(self):
            model, it = self.proc_view.get_selection().get_selected()
            group = next((p for p in self.snap.groups if it and p.name == model[it][0]), None) if self.snap else None
            if not group:
                self.show_message("請先在列表中選取一個執行中的程式。")
                return
            if not group.can_end:
                self.show_message("「%s」是系統需要的程式，或屬於其他使用者，不能結束。" % group.name)
                return
            many = "（共 %d 個）" % len(group.members) if len(group.members) > 1 else ""
            if self.confirm("要結束「%s」%s嗎？尚未儲存的內容會遺失。" % (group.name, many), "結束"):
                self.work("正在結束「%s」" % group.name, lambda: end_group(group),
                          lambda left: self.status.set_text("已結束「%s」。" % group.name if not left else "「%s」還有 %d 個沒有結束。" % (group.name, left)))

        # ---------- 檔案分析 ----------
        def page_files(self):
            outer, _ = self.page("files", "檔案分析", "找出佔空間的大型檔案，或內容完全相同的重複檔案。選取的檔案只會移到資源回收筒。找重複檔案時會略過隱藏資料夾、snap 和暫存資料夾。")
            line = inset(box(False, 8))
            self.mode = Gtk.ComboBoxText()
            self.mode.get_accessible().set_name("分析類型")
            self.mode.append("large", "大型檔案")
            self.mode.append("dup", "重複檔案")
            self.mode.set_active_id("large")
            self.place = Gtk.FileChooserButton(title="選擇要掃描的資料夾", action=Gtk.FileChooserAction.SELECT_FOLDER)
            self.place.set_filename(self.cleaner.env.home)
            self.place.get_accessible().set_name("掃描範圍")
            self.minimum = Gtk.ComboBoxText()
            self.minimum.get_accessible().set_name("最小檔案大小")
            for n in (1, 10, 100, 500, 1024):
                self.minimum.append(str(n), fmt_bytes(n * MB) + " 以上")
            self.minimum.set_active_id("100")
            for w in (self.mode, self.place, self.minimum, self.act("掃描", self.scan_files, True)):
                line.pack_start(w, False, False, 0)
            outer.pack_start(line, False, False, 0)
            self.file_store = Gtk.ListStore(bool, str, str, str, str, str, str)
            view = Gtk.TreeView(model=self.file_store)
            toggle = Gtk.CellRendererToggle()
            toggle.connect("toggled", self.toggle_file)
            view.append_column(Gtk.TreeViewColumn("", toggle, active=0))
            for i, title, expand in ((1, "名稱", True), (2, "大小", False), (3, "類型", False), (4, "修改日期", False), (5, "重複組別", False), (6, "所在資料夾", True)):
                cell = Gtk.CellRendererText()
                cell.set_padding(8, 8)
                if expand:
                    cell.set_property("ellipsize", Pango.EllipsizeMode.MIDDLE)
                col = Gtk.TreeViewColumn(title, cell, text=i)
                col.set_expand(expand)
                col.set_resizable(True)
                view.append_column(col)
            self.file_view = view
            outer.pack_start(framed(view, "掃描結果"), True, True, 0)
            foot = inset(box(False, 8), bottom=20)
            self.file_total = label("選擇範圍後按「掃描」。掃描只會讀取，不會變更檔案。", "pcb-name")
            outer.pack_start(inset(self.file_total), False, False, 0)     # 單獨一行：和三個按鈕擠在一起會把視窗撐高
            foot.pack_end(self.act("移到資源回收筒", self.trash_files), False, False, 0)
            foot.pack_end(self.act("每組保留最舊的一份", self.mark_duplicates), False, False, 0)
            foot.pack_end(button("開啟所在位置", self.reveal_file), False, False, 0)
            outer.pack_start(foot, False, False, 0)

        def scan_files(self):
            root = self.place.get_filename()
            if not root:
                self.show_message("請先選擇要掃描的資料夾。")
                return
            dup = self.mode.get_active_id() == "dup"
            minimum = int(self.minimum.get_active_id()) * MB
            home = self.cleaner.env.home
            last = [0.0]

            def progress(path):
                if time.monotonic() - last[0] > 0.2:
                    last[0] = time.monotonic()
                    self.post(lambda: self.busy and self.status.set_text("正在掃描 " + shown(path)))

            def job():
                if dup:
                    return find_duplicates(root, minimum, home, self.cancel.is_set, progress)
                return find_large(root, minimum, 500, home, self.cancel.is_set, progress)

            def done(found):
                self.found = found
                self.file_store.clear()
                for f in found:
                    self.file_store.append([False, shown(os.path.basename(f.path)), fmt_bytes(f.size), f.kind, time.strftime("%Y-%m-%d", time.localtime(f.mtime)),
                                            "第 %d 組" % f.group if f.group else "", shown(os.path.dirname(f.path))])
                self.update_files()
            self.work("正在掃描", job, done, STOPPABLE)

        def toggle_file(self, _cell, path):
            self.file_store[path][0] = not self.file_store[path][0]
            self.update_files()

        def picked(self):
            return [f for f, row in zip(self.found, self.file_store) if row[0]]

        def update_files(self):
            picked = self.picked()
            if not self.found:
                text = "沒有找到符合條件的檔案。"
            elif picked:
                text = "已選取 %d 個檔案，共 %s。" % (len(picked), fmt_bytes(sum(f.size for f in picked)))
            elif self.found[0].group:
                sizes = {}
                for f in self.found:
                    sizes.setdefault(f.group, []).append(f.size)
                text = "找到 %d 組重複檔案，每組只留一份可釋放 %s。" % (len(sizes), fmt_bytes(sum(s[0] * (len(s) - 1) for s in sizes.values())))
            else:
                text = "找到 %d 個檔案，共 %s%s。" % (len(self.found), fmt_bytes(sum(f.size for f in self.found)), "（只列出最大的 500 個）" if len(self.found) >= 500 else "")
            self.file_total.set_text(text)

        def mark_duplicates(self):
            seen = set()
            for f, row in zip(self.found, self.file_store):
                row[0] = bool(f.group) and f.group in seen
                seen.add(f.group)
            self.update_files()

        def reveal_file(self):
            model, it = self.file_view.get_selection().get_selected()
            if it:
                self.open_path(os.path.dirname(self.found[model.get_path(it).get_indices()[0]].path))
            else:
                self.show_message("請先在列表中點選一個檔案。")

        def trash_files(self):
            picked = self.picked()
            if not picked:
                self.show_message("請先勾選檔案。")
                return
            reason = why_not_trash(picked, self.found)
            if reason:
                self.show_message(reason)
                return
            names = "\n".join("• " + os.path.basename(f.path) for f in picked[:8]) + ("\n…以及另外 %d 個" % (len(picked) - 8) if len(picked) > 8 else "")
            if not self.confirm("要把這 %d 個檔案移到資源回收筒嗎？清空回收筒之前都可以救回。\n\n%s" % (len(picked), names), "移到回收筒"):
                return

            kept = [f for f in self.found if f not in picked]

            def job():
                results = []
                for f in picked:
                    if self.cancel.is_set():
                        break
                    results.append((f, move_to_trash(f, kept)))
                return results

            def done(results):
                moved = {f.path for f, error in results if not error}
                for i in range(len(self.found) - 1, -1, -1):
                    if self.found[i].path in moved:
                        self.file_store.remove(self.file_store.get_iter(i))
                        del self.found[i]
                self.update_files()
                errors = ["• %s：%s" % (os.path.basename(f.path), e) for f, e in results if e]
                self.status.set_text("已將 %d 個檔案移到資源回收筒。" % len(moved))
                if errors:
                    self.show_message("以下檔案沒有移動：\n\n" + "\n".join(errors[:15]))
            self.work("正在移到資源回收筒", job, done, STOPPABLE)

        # ---------- 軟體 ----------
        def page_apps(self):
            outer, _ = self.page("apps", "軟體移除", "移除用不到的軟體。執行前會先列出所有會被移除的套件。", self.act("重新整理", self.load_apps))
            self.app_store, self.app_view, card = self.table("已安裝的軟體", ((0, "名稱"), (1, "來源"), (2, "版本"), (3, "大小")), (str, str, str, str), (3,), expand=(0, 2))
            outer.pack_start(card, True, True, 0)
            foot = inset(box(False, 8), bottom=20)
            foot.pack_end(self.act("移除選取的軟體", self.remove_selected), False, False, 0)
            outer.pack_start(foot, False, False, 0)
            self.apps = []

        def load_apps(self):
            self.apps_tried = True

            def done(apps):
                self.apps = apps
                self.app_store.clear()
                for a in apps:
                    self.app_store.append([a.name, "Snap" if a.kind == "snap" else "APT", a.version, fmt_bytes(a.size) if a.size else "未提供"])
                self.status.set_text("共 %d 個軟體，依佔用空間排序。" % len(apps))
            self.work("正在讀取已安裝的軟體", list_apps, done, READ)

        def remove_selected(self):
            model, it = self.app_view.get_selection().get_selected()
            if not it:
                self.show_message("請先在列表中選取一個軟體。")
                return
            app = self.apps[model.get_path(it).get_indices()[0]]

            def ask(packages):
                listing = "\n\n會移除以下套件：\n" + "\n".join("• " + p for p in packages[:15]) + ("\n…" if len(packages) > 15 else "") if packages else ""
                if self.confirm("要移除「%s」嗎？%s" % (app.name, listing), "移除"):
                    self.work("正在移除「%s」" % app.name, lambda: remove_app(app, packages),
                              lambda _r: (self.load_apps(), self.show_message("已移除「%s」。" % app.name)))
            self.work("正在確認會影響哪些套件", lambda: check_removal(simulate(["remove", app.id])) if app.kind == "apt" else [], ask, READ)

        # ---------- 硬體 ----------
        def page_hardware(self):
            outer, _ = self.page("hardware", "硬體資訊", "維修、升級或詢問問題時，可以複製這份清單。", button("複製全部資訊", self.copy_hardware))
            self.hw_box = box(True, 8)
            outer.pack_start(scrolled(self.hw_box), True, True, 0)

        def accept_hardware(self, hw):
            self.hw = hw
            self.summary.set_text(hw.summary)
            last = None
            for group, name, value in hw.items:
                if group != last:
                    card = section(self.hw_box, group)
                    last = group
                row = box(False, 12, "pcb-row")
                key = label(name, dim=True)
                key.set_size_request(190, -1)
                row.pack_start(key, False, False, 0)
                row.pack_start(label(value), True, True, 0)
                card.pack_start(row, False, False, 0)
            self.hw_box.show_all()

        def copy_hardware(self):
            if self.hw:
                Gtk.Clipboard.get(Gdk.SELECTION_CLIPBOARD).set_text(self.hw.text(), -1)
                self.status.set_text("已複製硬體資訊，可以直接貼上。")

        # ---------- 系統維護 ----------
        def page_jobs(self):
            outer, _ = self.page("jobs", "系統維護", "使用 Ubuntu 內建工具做深度清理與檢查。標示「需授權」的項目會詢問系統管理員密碼。")
            holder = box(True, 8)
            last = None
            for j in all_jobs():
                if j.group != last:
                    card = section(holder, j.group)
                    last = j.group
                row = box(False, 12, "pcb-row")
                texts = box(True, 4)
                texts.pack_start(label(j.name, "pcb-name"), False, False, 0)
                texts.pack_start(label(j.description, "pcb-small", dim=True), False, False, 0)
                start = self.act(j.button, lambda j=j: self.start_job(j), small=True)
                start.get_accessible().set_description(j.name)
                row.pack_start(texts, True, True, 0)
                row.pack_end(start, False, False, 0)
                if j.admin:
                    row.pack_end(label("需授權", "pcb-warn pcb-small", wrap=False), False, False, 0)
                card.pack_start(row, False, False, 0)
            outer.pack_start(scrolled(holder), True, True, 0)

        def start_job(self, j):
            def finished(text):
                self.status.set_text(("「%s」已完成。" if text else "已開啟「%s」。") % j.name)
                if text:
                    self.show_message(text)

            def execute():
                self.work("正在執行「%s」" % j.name, j.work, finished)

            def asked(message):
                if message is None:
                    self.show_message("目前沒有需要處理的項目。")
                elif self.confirm(message, j.button):
                    execute()
            if j.prepare:
                self.work("正在檢查", j.prepare, asked, READ)
            else:
                execute()

    def expand_set(expand):
        return expand if isinstance(expand, tuple) else (expand,)

    class Application(Gtk.Application):
        def __init__(self):
            super().__init__(application_id=APP_ID, flags=Gio.ApplicationFlags.FLAGS_NONE)

        def do_activate(self):
            window = self.get_active_window()
            if not window:
                self.theme = Theme()        # 保留參照，才會持續收到設定變更
                window = Window(self)
            window.present()

    return Application()


APP_ID = "local.pcbooster.App"
# 檔名要和 APP_ID 相同，桌面才能把執行中的視窗和捷徑對在一起
SHORTCUT = "~/.local/share/applications/" + APP_ID + ".desktop"


def install_shortcut():
    script = os.path.realpath(__file__)
    if any(c in script for c in '"`$\\\n%'):
        raise UserError("程式所在路徑包含特殊字元，請先移到其他資料夾。")
    path = os.path.expanduser(SHORTCUT)
    write_atomic(path, "[Desktop Entry]\nType=Application\nName=PCBooster\nName[zh_TW]=PCBooster 電腦清理\n"
                       "Comment[zh_TW]=清理電腦與調整效能\nExec=/usr/bin/python3 \"%s\"\nIcon=utilities-system-monitor\nCategories=System;Utility;\n" % script)
    return path


def main(argv):
    if "--version" in argv:
        print(VERSION)
        return 0
    try:
        if "--install-shortcut" in argv:
            print("已建立捷徑：" + install_shortcut())
            return 0
        if os.geteuid() == 0:
            raise UserError("請不要用 sudo 執行。需要權限時，程式會自己詢問密碼。")
        app = build_ui()
    except UserError as e:
        print(str(e), file=sys.stderr)
        return 1
    except (ImportError, ValueError) as e:
        print("缺少圖形介面元件（%s）。請執行：sudo apt install python3-gi gir1.2-gtk-3.0" % e, file=sys.stderr)
        return 1
    return app.run([argv[0]])


if __name__ == "__main__":
    sys.exit(main(sys.argv))
