"""
rdp_paste.py - Type the local clipboard into an RDP window (keystroke emulation).

Runs on the LOCAL Windows machine. Press the hotkey (default Ctrl+Shift+V) while
the RDP window is focused and the clipboard text is "typed" character by character.

Design notes:
  * Pure ctypes / Win32 - no third-party packages.
  * Global hotkey is a WH_KEYBOARD_LL hook. mstsc.exe installs its own low-level
    hook when it gets focus (full-screen mode) and swallows keys before older
    hooks see them, so we re-install our hook whenever the foreground window
    changes (and periodically) to stay first in the chain.
  * Text is sent with SendInput + KEYEVENTF_UNICODE, which RDP forwards as
    Unicode events - independent of the local/remote keyboard layout, so Hebrew,
    English, digits and symbols all work. Enter/Tab are sent as real scancodes.
  * Optional "--mode scancode": ASCII characters are sent as US-layout scancodes
    (for remote apps that ignore Unicode input, e.g. login/UAC screens);
    non-ASCII characters (Hebrew) still go as Unicode.

Usage:
    python rdp_paste.py [--hotkey ctrl+shift+v] [--delay 5] [--any-window] ...
    python rdp_paste.py --help
"""

import argparse
import ctypes
import sys
import threading
import time
from ctypes import wintypes

if sys.platform != "win32":
    sys.exit("This script runs on Windows only.")

user32 = ctypes.WinDLL("user32", use_last_error=True)
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
winmm = ctypes.WinDLL("winmm")  # timeBeginPeriod: without it time.sleep(0.005) takes ~15 ms

# ---------------------------------------------------------------------------
# Win32 constants and structures
# ---------------------------------------------------------------------------
WH_KEYBOARD_LL = 13
WM_KEYDOWN, WM_KEYUP, WM_SYSKEYDOWN, WM_SYSKEYUP = 0x0100, 0x0101, 0x0104, 0x0105
WM_TIMER, WM_QUIT = 0x0113, 0x0012
LLKHF_INJECTED = 0x10

INPUT_KEYBOARD = 1
KEYEVENTF_KEYUP = 0x0002
KEYEVENTF_UNICODE = 0x0004
KEYEVENTF_SCANCODE = 0x0008

CF_UNICODETEXT = 13
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000

VK_SHIFT, VK_CONTROL, VK_MENU = 0x10, 0x11, 0x12
VK_LWIN, VK_RWIN, VK_ESCAPE = 0x5B, 0x5C, 0x1B
VK_MASK_KEY = 0xE8  # unassigned VK, used to stop Alt/Win from opening menus

ULONG_PTR = ctypes.c_size_t
LRESULT = ctypes.c_ssize_t

INJECT_TAG = 0x52445050  # "RDPP" - marks our own injected events


class KBDLLHOOKSTRUCT(ctypes.Structure):
    _fields_ = [("vkCode", wintypes.DWORD), ("scanCode", wintypes.DWORD),
                ("flags", wintypes.DWORD), ("time", wintypes.DWORD),
                ("dwExtraInfo", ULONG_PTR)]


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", wintypes.WORD), ("wScan", wintypes.WORD),
                ("dwFlags", wintypes.DWORD), ("time", wintypes.DWORD),
                ("dwExtraInfo", ULONG_PTR)]


class MOUSEINPUT(ctypes.Structure):  # only needed so the union has the right size
    _fields_ = [("dx", wintypes.LONG), ("dy", wintypes.LONG),
                ("mouseData", wintypes.DWORD), ("dwFlags", wintypes.DWORD),
                ("time", wintypes.DWORD), ("dwExtraInfo", ULONG_PTR)]


class _INPUTUNION(ctypes.Union):
    _fields_ = [("ki", KEYBDINPUT), ("mi", MOUSEINPUT)]


class INPUT(ctypes.Structure):
    _anonymous_ = ("u",)
    _fields_ = [("type", wintypes.DWORD), ("u", _INPUTUNION)]


HOOKPROC = ctypes.WINFUNCTYPE(LRESULT, ctypes.c_int, wintypes.WPARAM, wintypes.LPARAM)

user32.SetWindowsHookExW.argtypes = (ctypes.c_int, HOOKPROC, wintypes.HINSTANCE, wintypes.DWORD)
user32.SetWindowsHookExW.restype = wintypes.HHOOK
user32.UnhookWindowsHookEx.argtypes = (wintypes.HHOOK,)
user32.UnhookWindowsHookEx.restype = wintypes.BOOL
user32.CallNextHookEx.argtypes = (wintypes.HHOOK, ctypes.c_int, wintypes.WPARAM, wintypes.LPARAM)
user32.CallNextHookEx.restype = LRESULT
user32.GetMessageW.argtypes = (ctypes.POINTER(wintypes.MSG), wintypes.HWND, wintypes.UINT, wintypes.UINT)
user32.GetMessageW.restype = wintypes.BOOL
user32.SetTimer.argtypes = (wintypes.HWND, ULONG_PTR, wintypes.UINT, ctypes.c_void_p)
user32.SetTimer.restype = ULONG_PTR
user32.PostThreadMessageW.argtypes = (wintypes.DWORD, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM)
user32.SendInput.argtypes = (wintypes.UINT, ctypes.POINTER(INPUT), ctypes.c_int)
user32.SendInput.restype = wintypes.UINT
user32.GetAsyncKeyState.argtypes = (ctypes.c_int,)
user32.GetAsyncKeyState.restype = ctypes.c_short
user32.GetForegroundWindow.restype = wintypes.HWND
user32.GetClassNameW.argtypes = (wintypes.HWND, wintypes.LPWSTR, ctypes.c_int)
user32.GetWindowThreadProcessId.argtypes = (wintypes.HWND, ctypes.POINTER(wintypes.DWORD))
user32.GetWindowThreadProcessId.restype = wintypes.DWORD
user32.OpenClipboard.argtypes = (wintypes.HWND,)
user32.OpenClipboard.restype = wintypes.BOOL
user32.GetClipboardData.argtypes = (wintypes.UINT,)
user32.GetClipboardData.restype = wintypes.HANDLE
user32.MessageBeep.argtypes = (wintypes.UINT,)

kernel32.GetModuleHandleW.argtypes = (wintypes.LPCWSTR,)
kernel32.GetModuleHandleW.restype = wintypes.HMODULE
kernel32.GetCurrentThreadId.restype = wintypes.DWORD
kernel32.GlobalLock.argtypes = (wintypes.HGLOBAL,)
kernel32.GlobalLock.restype = wintypes.LPVOID
kernel32.GlobalUnlock.argtypes = (wintypes.HGLOBAL,)
kernel32.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
kernel32.OpenProcess.restype = wintypes.HANDLE
kernel32.QueryFullProcessImageNameW.argtypes = (wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR,
                                                ctypes.POINTER(wintypes.DWORD))
kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)

# ---------------------------------------------------------------------------
# Hotkey parsing
# ---------------------------------------------------------------------------
MODIFIERS = {"ctrl": "ctrl", "control": "ctrl", "shift": "shift",
             "alt": "alt", "win": "win", "windows": "win"}

NAMED_KEYS = {
    "space": 0x20, "enter": 0x0D, "tab": 0x09, "insert": 0x2D, "ins": 0x2D,
    "delete": 0x2E, "del": 0x2E, "home": 0x24, "end": 0x23, "pageup": 0x21,
    "pagedown": 0x22, "pause": 0x13, "scrolllock": 0x91, "backquote": 0xC0,
    "`": 0xC0, "apps": 0x5D, "menu": 0x5D,
}


def parse_hotkey(spec):
    """'ctrl+shift+v' -> ({'ctrl', 'shift'}, 0x56)"""
    mods, key = set(), None
    for part in (p.strip().lower() for p in spec.split("+")):
        if part in MODIFIERS:
            mods.add(MODIFIERS[part])
        elif len(part) == 1 and part.isascii() and part.isalnum():
            key = ord(part.upper())
        elif part.startswith("f") and part[1:].isdigit() and 1 <= int(part[1:]) <= 24:
            key = 0x70 + int(part[1:]) - 1
        elif part in NAMED_KEYS:
            key = NAMED_KEYS[part]
        else:
            raise ValueError("Unknown key in hotkey: %r" % part)
    if key is None:
        raise ValueError("Hotkey must contain a non-modifier key, e.g. ctrl+shift+v")
    return mods, key


def _down(vk):
    return bool(user32.GetAsyncKeyState(vk) & 0x8000)


def current_modifiers():
    mods = set()
    if _down(VK_CONTROL):
        mods.add("ctrl")
    if _down(VK_SHIFT):
        mods.add("shift")
    if _down(VK_MENU):
        mods.add("alt")
    if _down(VK_LWIN) or _down(VK_RWIN):
        mods.add("win")
    return mods


# ---------------------------------------------------------------------------
# Clipboard / window helpers
# ---------------------------------------------------------------------------
def read_clipboard_text():
    for _ in range(10):  # another process may hold the clipboard briefly
        if user32.OpenClipboard(None):
            break
        time.sleep(0.05)
    else:
        raise OSError("Could not open the clipboard")
    try:
        handle = user32.GetClipboardData(CF_UNICODETEXT)
        if not handle:
            return None
        ptr = kernel32.GlobalLock(handle)
        if not ptr:
            return None
        try:
            return ctypes.wstring_at(ptr)
        finally:
            kernel32.GlobalUnlock(handle)
    finally:
        user32.CloseClipboard()


RDP_WINDOW_CLASSES = {"TscShellContainerClass", "RAIL_WINDOW", "IHWindowClass"}
RDP_PROCESSES = {"mstsc.exe", "msrdc.exe", "msrdcw.exe", "windows365.exe"}


def is_rdp_window(hwnd):
    if not hwnd:
        return False
    buf = ctypes.create_unicode_buffer(256)
    user32.GetClassNameW(hwnd, buf, 256)
    if buf.value in RDP_WINDOW_CLASSES:
        return True
    pid = wintypes.DWORD()
    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    hproc = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid.value)
    if not hproc:
        return False
    try:
        size = wintypes.DWORD(1024)
        path = ctypes.create_unicode_buffer(size.value)
        if kernel32.QueryFullProcessImageNameW(hproc, 0, path, ctypes.byref(size)):
            return path.value.rsplit("\\", 1)[-1].lower() in RDP_PROCESSES
    finally:
        kernel32.CloseHandle(hproc)
    return False


# ---------------------------------------------------------------------------
# Keystroke emulation
# ---------------------------------------------------------------------------
SC_ENTER, SC_TAB, SC_LSHIFT = 0x1C, 0x0F, 0x2A

# US-QWERTY scancodes for ASCII (used only in --mode scancode)
US_SCANCODES = {" ": (0x39, False)}
for _row, _shifted, _start in (("1234567890-=", "!@#$%^&*()_+", 0x02),
                               ("qwertyuiop[]", "QWERTYUIOP{}", 0x10),
                               ("asdfghjkl;'`", 'ASDFGHJKL:"~', 0x1E),
                               ("zxcvbnm,./", "ZXCVBNM<>?", 0x2C)):
    for _i, (_plain, _shift) in enumerate(zip(_row, _shifted)):
        US_SCANCODES[_plain] = (_start + _i, False)
        US_SCANCODES[_shift] = (_start + _i, True)
US_SCANCODES["\\"] = (0x2B, False)
US_SCANCODES["|"] = (0x2B, True)


def _key(scan=0, flags=0, vk=0):
    inp = INPUT(type=INPUT_KEYBOARD)
    inp.ki = KEYBDINPUT(wVk=vk, wScan=scan, dwFlags=flags, time=0, dwExtraInfo=INJECT_TAG)
    return inp


def send_inputs(events):
    arr = (INPUT * len(events))(*events)
    sent = user32.SendInput(len(events), arr, ctypes.sizeof(INPUT))
    if sent != len(events):
        raise OSError("SendInput failed (error %d). If the RDP client runs as "
                      "Administrator, run this script as Administrator too."
                      % ctypes.get_last_error())


def append_scancode(events, scan, shift=False):
    if shift:
        events.append(_key(SC_LSHIFT, KEYEVENTF_SCANCODE))
    events += [_key(scan, KEYEVENTF_SCANCODE), _key(scan, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP)]
    if shift:
        events.append(_key(SC_LSHIFT, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP))


def append_unicode(events, ch):
    data = ch.encode("utf-16-le")  # characters outside the BMP become surrogate pairs
    for i in range(0, len(data), 2):
        unit = int.from_bytes(data[i:i + 2], "little")
        events += [_key(unit, KEYEVENTF_UNICODE), _key(unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP)]


def append_char(events, ch, mode):
    if ch == "\n":
        append_scancode(events, SC_ENTER)
    elif ch == "\t":
        append_scancode(events, SC_TAB)
    elif mode == "scancode" and ch in US_SCANCODES:
        append_scancode(events, *US_SCANCODES[ch])
    else:
        append_unicode(events, ch)


def normalize(text):
    return text.replace("\r\n", "\n").replace("\r", "\n")


# ---------------------------------------------------------------------------
# The app: hook thread + typing worker
# ---------------------------------------------------------------------------
class RdpPaster:
    def __init__(self, args):
        self.args = args
        self.mods, self.vk = parse_hotkey(args.hotkey)
        self.hook = None
        self.hook_thread_id = None
        self.proc = HOOKPROC(self._hook_proc)  # keep a reference - avoids GC crash
        self.swallow_up = {}  # vk -> time its key-down was swallowed
        self.typing = threading.Event()
        self.abort = threading.Event()

    # --- hook ---------------------------------------------------------------
    def _install_hook(self):
        if self.hook:
            user32.UnhookWindowsHookEx(self.hook)
        self.hook = user32.SetWindowsHookExW(WH_KEYBOARD_LL, self.proc,
                                             kernel32.GetModuleHandleW(None), 0)
        if not self.hook:
            raise ctypes.WinError(ctypes.get_last_error())

    def _hook_proc(self, n_code, w_param, l_param):
        if n_code == 0:
            kb = ctypes.cast(l_param, ctypes.POINTER(KBDLLHOOKSTRUCT)).contents
            if not kb.flags & LLKHF_INJECTED:
                if self._handle_key(kb.vkCode, w_param):
                    return 1  # swallow
        return user32.CallNextHookEx(None, n_code, w_param, l_param)

    def _handle_key(self, vk, w_param):
        is_down = w_param in (WM_KEYDOWN, WM_SYSKEYDOWN)
        if not is_down:
            return self.swallow_up.pop(vk, None) is not None
        if vk in self.swallow_up:  # auto-repeat of a key we already swallowed
            return True

        if self.typing.is_set():
            # Esc or the hotkey again cancels an ongoing paste
            if vk == VK_ESCAPE or (vk == self.vk and current_modifiers() == self.mods):
                self.abort.set()
                self.swallow_up[vk] = time.monotonic()
                return True
            return False

        if vk != self.vk or current_modifiers() != self.mods:
            return False
        target = user32.GetForegroundWindow()
        if self.args.rdp_only and not is_rdp_window(target):
            return False

        self.swallow_up[vk] = time.monotonic()
        if self.mods & {"alt", "win"}:
            # a lone Alt/Win release would open a menu / the Start menu
            send_inputs([_key(vk=VK_MASK_KEY), _key(vk=VK_MASK_KEY, flags=KEYEVENTF_KEYUP)])
        self.typing.set()
        self.abort.clear()
        threading.Thread(target=self._paste_worker, args=(target,), daemon=True).start()
        return True

    def hook_loop(self):
        """Runs in its own thread: installs the hook and pumps messages."""
        try:
            self._run_hook_loop()
        except Exception as exc:
            log("Keyboard hook failed: %s" % exc)

    def _run_hook_loop(self):
        self.hook_thread_id = kernel32.GetCurrentThreadId()
        self._install_hook()
        user32.SetTimer(None, 0, 200, None)

        last_fg = user32.GetForegroundWindow()
        fg_changed_at = None
        last_reinstall = time.monotonic()
        msg = wintypes.MSG()
        while user32.GetMessageW(ctypes.byref(msg), None, 0, 0) > 0:
            if msg.message != WM_TIMER:
                user32.TranslateMessage(ctypes.byref(msg))
                user32.DispatchMessageW(ctypes.byref(msg))
                continue
            now = time.monotonic()
            for key, t in list(self.swallow_up.items()):  # key-up never arrived
                if now - t > 3:
                    del self.swallow_up[key]
            fg = user32.GetForegroundWindow()
            if fg != last_fg:
                last_fg, fg_changed_at = fg, now
            # Re-install shortly after a focus change (mstsc hooks on activation)
            # and every few seconds as a safety net. Not while keys are held.
            due = ((fg_changed_at and now - fg_changed_at >= 0.4)
                   or now - last_reinstall >= self.args.rehook_interval)
            if due and not self.swallow_up and not current_modifiers():
                self._install_hook()
                last_reinstall, fg_changed_at = now, None
        if self.hook:
            user32.UnhookWindowsHookEx(self.hook)

    def stop(self):
        if self.hook_thread_id:
            user32.PostThreadMessageW(self.hook_thread_id, WM_QUIT, 0, 0)

    # --- typing ---------------------------------------------------------------
    def _wait_for_window(self, target):
        """True if target is active, or becomes active again within a second."""
        if user32.GetForegroundWindow() == target:
            return True
        deadline = time.monotonic() + 1
        while time.monotonic() < deadline and not self.abort.is_set():
            time.sleep(0.02)
            if user32.GetForegroundWindow() == target:
                time.sleep(self.args.start_delay / 1000.0)
                return user32.GetForegroundWindow() == target
        return False

    def _paste_worker(self, target):
        try:
            text = read_clipboard_text()
            if not text:
                log("Clipboard is empty or contains no text.")
                user32.MessageBeep(0x10)
                return
            text = normalize(text)
            if len(text) > self.args.max_chars:
                log("Clipboard has %d chars (limit %d) - skipped. Use --max-chars to raise."
                    % (len(text), self.args.max_chars))
                user32.MessageBeep(0x10)
                return

            # Wait until the user releases the hotkey modifiers, otherwise the
            # remote side would receive Ctrl+Shift+<char>.
            deadline = time.monotonic() + 3
            while current_modifiers() and time.monotonic() < deadline:
                time.sleep(0.02)
            time.sleep(self.args.start_delay / 1000.0)

            log("Typing %d characters... (Esc to cancel)" % len(text))
            delay = self.args.delay / 1000.0
            newline_delay = self.args.newline_delay / 1000.0
            winmm.timeBeginPeriod(1)  # make the short sleeps below accurate
            try:
                i = 0
                while i < len(text):
                    if self.abort.is_set():
                        log("Cancelled after %d/%d characters." % (i, len(text)))
                        return
                    if not self._wait_for_window(target):
                        # never let the rest of the text land in another window
                        log("Stopped after %d/%d characters: the active window changed."
                            % (i, len(text)))
                        user32.MessageBeep(0x10)
                        return
                    events, after_newline, count = [], False, 0
                    while i < len(text) and count < self.args.chunk:
                        ch = text[i]
                        append_char(events, ch, self.args.mode)
                        i, count = i + 1, count + 1
                        if ch == "\n":
                            after_newline = True
                            break  # pause after Enter, the remote app may need it
                    send_inputs(events)
                    time.sleep(newline_delay if after_newline else delay)
            finally:
                winmm.timeEndPeriod(1)
            log("Done.")
        except Exception as exc:  # never let the worker die silently
            log("Error: %s" % exc)
            user32.MessageBeep(0x10)
        finally:
            self.typing.clear()


def log(message):
    if sys.stdout is not None:  # None under pythonw.exe (no console)
        print(time.strftime("[%H:%M:%S] ") + message, flush=True)


def main():
    parser = argparse.ArgumentParser(
        description="Type the local clipboard into an RDP window via keystroke emulation.")
    parser.add_argument("--hotkey", default="ctrl+shift+v",
                        help="Hotkey, e.g. ctrl+shift+v, alt+v, ctrl+alt+f12 (default: %(default)s)")
    parser.add_argument("--chunk", type=int, default=20,
                        help="Characters sent per SendInput batch, 1-500; 1 = one by one "
                             "(default: %(default)s)")
    parser.add_argument("--delay", type=float, default=5,
                        help="Delay between batches in ms (default: %(default)s)")
    parser.add_argument("--newline-delay", type=float, default=40,
                        help="Delay after Enter in ms (default: %(default)s)")
    parser.add_argument("--start-delay", type=float, default=150,
                        help="Pause before typing starts in ms (default: %(default)s)")
    parser.add_argument("--mode", choices=("unicode", "scancode"), default="unicode",
                        help="unicode: layout independent (default). scancode: ASCII as "
                             "US-layout scancodes, for remote apps that ignore Unicode input")
    parser.add_argument("--rdp-only", action="store_true", default=True,
                        help="Only react when an RDP window is in the foreground (this is the default)")
    parser.add_argument("--any-window", dest="rdp_only", action="store_false",
                        help="React to the hotkey in every window, not only RDP windows")
    parser.add_argument("--max-chars", type=int, default=50000,
                        help="Refuse to type more than this many characters (default: %(default)s)")
    parser.add_argument("--rehook-interval", type=float, default=5,
                        help="Seconds between safety re-installs of the keyboard hook (default: %(default)s)")
    args = parser.parse_args()
    if not 1 <= args.chunk <= 500:
        parser.error("--chunk must be between 1 and 500")

    try:
        paster = RdpPaster(args)
    except ValueError as exc:
        parser.error(str(exc))

    thread = threading.Thread(target=paster.hook_loop, daemon=True)
    thread.start()
    log("Listening for %s%s. Press Ctrl+C here to quit."
        % (args.hotkey.upper(), " (RDP windows only)" if args.rdp_only else ""))
    try:
        while thread.is_alive():
            thread.join(0.5)
    except KeyboardInterrupt:
        pass
    finally:
        paster.stop()
        log("Stopped.")


if __name__ == "__main__":
    main()
