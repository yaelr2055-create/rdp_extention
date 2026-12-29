// RdpPaste - type the local clipboard into an RDP window (keystroke emulation).
//
// C# port of rdp_paste.py that needs no Python: build it with the C# compiler
// that ships with Windows (.NET Framework 4.x) by running build.bat.
//
// Runs as a tray icon. Press the hotkey (default Ctrl+Shift+V) while the RDP
// window is focused and the clipboard text is typed character by character:
//   * Global hotkey via a WH_KEYBOARD_LL hook, re-installed after every focus
//     change (mstsc installs its own hook on activation and would otherwise
//     swallow the keys first) and periodically as a safety net.
//   * Text is sent with SendInput + KEYEVENTF_UNICODE, so Hebrew/English work
//     regardless of the local or remote keyboard layout. Enter/Tab are real
//     scancodes. "--mode scancode" sends ASCII as US-layout scancodes.
//
// Usage: RdpPaste.exe [--hotkey ctrl+shift+v] [--delay 5] [--any-window] ...

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("RDP Paste")]
[assembly: System.Reflection.AssemblyProduct("RDP Paste")]
[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]

namespace RdpPaste
{
    static class Native
    {
        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
        public const uint LLKHF_INJECTED = 0x10;
        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004, KEYEVENTF_SCANCODE = 0x0008;
        public const uint CF_UNICODETEXT = 13;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint MB_ICONHAND = 0x10;

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode, scanCode, flags, time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT // only needed so the union has the right size
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll")]
        public static extern bool CloseClipboard();
        [DllImport("user32.dll")]
        public static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("user32.dll")]
        public static extern bool MessageBeep(uint uType);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll")]
        public static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll")]
        public static extern bool GlobalUnlock(IntPtr hMem);
        [DllImport("kernel32.dll")]
        public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr handle);

        // Without this, Thread.Sleep(5) actually sleeps ~15 ms (timer granularity).
        [DllImport("winmm.dll")]
        public static extern uint timeBeginPeriod(uint period);
        [DllImport("winmm.dll")]
        public static extern uint timeEndPeriod(uint period);
    }

    [Flags]
    enum Mods { None = 0, Ctrl = 1, Shift = 2, Alt = 4, Win = 8 }

    class Options
    {
        public string Hotkey = "ctrl+shift+v";
        public int Chunk = 20, Delay = 5, NewlineDelay = 40, StartDelay = 150, MaxChars = 50000, RehookInterval = 5;
        public bool RdpOnly = true, ScancodeMode, ShowHelp;
        public Mods HotkeyMods;
        public uint HotkeyVk;

        public const string Usage =
            "RdpPaste.exe [options]\n\n" +
            "--hotkey ctrl+shift+v     e.g. alt+v, ctrl+alt+f12, win+v\n" +
            "--chunk 20                characters sent per batch (1 = one by one)\n" +
            "--delay 5                 ms between batches\n" +
            "--newline-delay 40        ms after Enter\n" +
            "--start-delay 150         ms before typing starts\n" +
            "--mode unicode|scancode   scancode = ASCII as US-layout keys\n" +
            "--any-window              react in every window, not only RDP windows\n" +
            "--max-chars 50000         refuse longer clipboard text\n" +
            "--rehook-interval 5       seconds between safety hook re-installs";

        static readonly Dictionary<string, uint> NamedKeys = new Dictionary<string, uint>
        {
            {"space", 0x20}, {"enter", 0x0D}, {"tab", 0x09}, {"insert", 0x2D}, {"ins", 0x2D},
            {"delete", 0x2E}, {"del", 0x2E}, {"home", 0x24}, {"end", 0x23}, {"pageup", 0x21},
            {"pagedown", 0x22}, {"pause", 0x13}, {"scrolllock", 0x91}, {"backquote", 0xC0},
            {"`", 0xC0}, {"apps", 0x5D}, {"menu", 0x5D},
        };

        public static Options Parse(string[] args) { return Parse(args, new Options()); }

        // Command-line values override those already in o (the saved settings).
        public static Options Parse(string[] args, Options o)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string name = args[i], val = null;
                int eq = name.IndexOf('=');
                if (eq > 0) { val = name.Substring(eq + 1); name = name.Substring(0, eq); }
                name = name.ToLowerInvariant();

                if (name == "--rdp-only") { o.RdpOnly = true; continue; } // the default; kept for old shortcuts
                if (name == "--any-window") { o.RdpOnly = false; continue; }
                if (name == "--help" || name == "-h" || name == "/?") { o.ShowHelp = true; continue; }
                if (val == null)
                {
                    if (i + 1 >= args.Length) throw new ArgumentException("Missing value for " + name);
                    val = args[++i];
                }
                switch (name)
                {
                    case "--hotkey": o.Hotkey = val; break;
                    case "--chunk": o.Chunk = ParseInt(name, val, 1, 500); break;
                    case "--delay": o.Delay = ParseInt(name, val, 0); break;
                    case "--newline-delay": o.NewlineDelay = ParseInt(name, val, 0); break;
                    case "--start-delay": o.StartDelay = ParseInt(name, val, 0); break;
                    case "--max-chars": o.MaxChars = ParseInt(name, val, 1); break;
                    case "--rehook-interval": o.RehookInterval = ParseInt(name, val, 1); break;
                    case "--mode":
                        if (val == "unicode") o.ScancodeMode = false;
                        else if (val == "scancode") o.ScancodeMode = true;
                        else throw new ArgumentException("--mode must be unicode or scancode");
                        break;
                    default: throw new ArgumentException("Unknown option: " + name);
                }
            }
            ParseHotkey(o.Hotkey, out o.HotkeyMods, out o.HotkeyVk);
            return o;
        }

        static int ParseInt(string name, string val, int min) { return ParseInt(name, val, min, int.MaxValue); }

        static int ParseInt(string name, string val, int min, int max)
        {
            int n;
            if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < min || n > max)
                throw new ArgumentException("Invalid value for " + name + ": " + val);
            return n;
        }

        static void ParseHotkey(string spec, out Mods mods, out uint vk)
        {
            mods = Mods.None;
            vk = 0;
            foreach (string raw in spec.Split('+'))
            {
                string p = raw.Trim().ToLowerInvariant();
                int n;
                uint named;
                if (p == "ctrl" || p == "control") mods |= Mods.Ctrl;
                else if (p == "shift") mods |= Mods.Shift;
                else if (p == "alt") mods |= Mods.Alt;
                else if (p == "win" || p == "windows") mods |= Mods.Win;
                else if (p.Length == 1 && ((p[0] >= 'a' && p[0] <= 'z') || (p[0] >= '0' && p[0] <= '9')))
                    vk = char.ToUpperInvariant(p[0]);
                else if (p.Length >= 2 && p[0] == 'f' &&
                         int.TryParse(p.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out n) &&
                         n >= 1 && n <= 24)
                    vk = (uint)(0x70 + n - 1);
                else if (NamedKeys.TryGetValue(p, out named)) vk = named;
                else throw new ArgumentException("Unknown key in hotkey: " + raw.Trim());
            }
            if (vk == 0) throw new ArgumentException("Hotkey must contain a non-modifier key, e.g. ctrl+shift+v");
        }
    }

    class SpeedPreset
    {
        public readonly string Name;
        public readonly int Chunk, Delay, NewlineDelay;

        SpeedPreset(string name, int chunk, int delay, int newlineDelay)
        {
            Name = name; Chunk = chunk; Delay = delay; NewlineDelay = newlineDelay;
        }

        public static readonly SpeedPreset[] All =
        {
            new SpeedPreset("מדויק במיוחד (איטי)", 1, 15, 60),
            new SpeedPreset("רגיל (מומלץ)", 20, 5, 40),
            new SpeedPreset("מהיר (עלולים לחסר תווים)", 60, 3, 20),
        };

        // Index of the preset with exactly these values, or -1 for custom values.
        public static int Find(int chunk, int delay, int newlineDelay)
        {
            return Array.FindIndex(All, p => p.Chunk == chunk && p.Delay == delay && p.NewlineDelay == newlineDelay);
        }
    }

    // Per-user settings: %APPDATA%\RdpPaste\settings.ini
    static class SettingsFile
    {
        public const int MaxChunk = 500, MaxDelay = 1000, MaxNewlineDelay = 5000;

        public static string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RdpPaste", "settings.ini");

        // Returns false when there is no settings file yet (first run).
        // Unknown, damaged or out-of-range lines are ignored and keep the default.
        public static bool Load(Options o)
        {
            if (!File.Exists(FilePath)) return false;
            string[] lines;
            try { lines = File.ReadAllLines(FilePath); }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            bool currentVersion = false;
            int defaultChunk = o.Chunk, defaultDelay = o.Delay, defaultNewlineDelay = o.NewlineDelay;
            foreach (string line in lines)
            {
                string[] kv = line.Split('=');
                int n;
                if (kv.Length != 2 || !int.TryParse(kv[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out n)) continue;
                switch (kv[0].Trim())
                {
                    case "chunk": if (n >= 1 && n <= MaxChunk) o.Chunk = n; break;
                    case "delay": if (n <= MaxDelay) o.Delay = n; break;
                    case "newline-delay": if (n <= MaxNewlineDelay) o.NewlineDelay = n; break;
                    case "version": currentVersion = n >= 2; break;
                }
            }
            // Version 1.0 saved presets that turned out to lose characters
            // (its "normal" and "fast"): move those users to the default speed.
            if (!currentVersion && ((o.Chunk == 60 && o.Delay == 3 && o.NewlineDelay == 20) ||
                                    (o.Chunk == 100 && o.Delay == 1 && o.NewlineDelay == 0)))
            {
                o.Chunk = defaultChunk;
                o.Delay = defaultDelay;
                o.NewlineDelay = defaultNewlineDelay;
            }
            return true;
        }

        public static void Save(Options o)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllLines(FilePath, new[]
            {
                "version=2",
                "chunk=" + o.Chunk.ToString(CultureInfo.InvariantCulture),
                "delay=" + o.Delay.ToString(CultureInfo.InvariantCulture),
                "newline-delay=" + o.NewlineDelay.ToString(CultureInfo.InvariantCulture),
            });
        }
    }

    class SettingsForm : Form
    {
        readonly ComboBox speed;
        readonly NumericUpDown chunk, delay, newlineDelay;
        bool updating;

        public int Chunk { get { return (int)chunk.Value; } }
        public int Delay { get { return (int)delay.Value; } }
        public int NewlineDelay { get { return (int)newlineDelay.Value; } }

        public SettingsForm(Options opt, string hotkeyText, Icon icon)
        {
            Text = "RDP Paste 1.1 - הגדרות";
            Icon = icon;
            Font = new Font("Segoe UI", 10);
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16) };

            AddWide(grid, new Label { Text = "איך משתמשים", Font = new Font(Font, FontStyle.Bold) });
            AddWide(grid, new Label { Text =
                "1. מעתיקים טקסט במחשב המקומי (Ctrl+C).\n" +
                "2. עוברים לחלון החיבור המרוחק ולוחצים במקום הרצוי.\n" +
                "3. לוחצים " + hotkeyText + " ומשחררים. הטקסט יוקלד.\n" +
                "לעצירה באמצע: Esc. לא לעבור חלון עד שההקלדה מסתיימת." });
            AddWide(grid, new Label { Text = "מהירות ההקלדה", Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) });

            speed = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
            foreach (SpeedPreset p in SpeedPreset.All) speed.Items.Add(p.Name);
            speed.Items.Add("מותאם אישית");
            AddRow(grid, "קצב:", speed);
            chunk = Number(1, SettingsFile.MaxChunk, opt.Chunk);
            delay = Number(0, SettingsFile.MaxDelay, opt.Delay);
            newlineDelay = Number(0, SettingsFile.MaxNewlineDelay, opt.NewlineDelay);
            AddRow(grid, "כמה תווים בכל פעם (1-500):", chunk);
            AddRow(grid, "המתנה בין פעם לפעם (אלפיות שנייה):", delay);
            AddRow(grid, "המתנה אחרי ירידת שורה (אלפיות שנייה):", newlineDelay);
            AddWide(grid, new Label { Text = "חסרים תווים בטקסט שהוקלד? בחרו קצב איטי יותר.", ForeColor = SystemColors.GrayText });

            var save = new Button { Text = "שמירה", AutoSize = true, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "ביטול", AutoSize = true, DialogResult = DialogResult.Cancel };
            var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);
            AddWide(grid, buttons);
            Controls.Add(grid);
            AcceptButton = save;
            CancelButton = cancel;

            ShowMatchingPreset();
            speed.SelectedIndexChanged += delegate { ApplyPreset(); };
            EventHandler changed = delegate { if (!updating) ShowMatchingPreset(); };
            chunk.ValueChanged += changed;
            delay.ValueChanged += changed;
            newlineDelay.ValueChanged += changed;
        }

        void ApplyPreset()
        {
            if (updating || speed.SelectedIndex >= SpeedPreset.All.Length) return; // custom: keep the numbers
            SpeedPreset p = SpeedPreset.All[speed.SelectedIndex];
            updating = true;
            chunk.Value = p.Chunk;
            delay.Value = p.Delay;
            newlineDelay.Value = p.NewlineDelay;
            updating = false;
        }

        void ShowMatchingPreset()
        {
            int i = SpeedPreset.Find(Chunk, Delay, NewlineDelay);
            updating = true;
            speed.SelectedIndex = i >= 0 ? i : SpeedPreset.All.Length;
            updating = false;
        }

        static NumericUpDown Number(int min, int max, int value)
        {
            return new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, value)), Width = 90 };
        }

        static void AddWide(TableLayoutPanel grid, Control c)
        {
            c.AutoSize = true;
            grid.Controls.Add(c);
            grid.SetColumnSpan(c, 2);
        }

        static void AddRow(TableLayoutPanel grid, string label, Control c)
        {
            c.AccessibleName = label;
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left });
            grid.Controls.Add(c);
        }
    }

    static class Keyboard
    {
        const ushort SC_ENTER = 0x1C, SC_TAB = 0x0F, SC_LSHIFT = 0x2A;
        const uint InjectTag = 0x52445050; // "RDPP"
        const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
        public const ushort VK_MASK_KEY = 0xE8; // unassigned VK, stops Alt/Win from opening menus

        // US-QWERTY scancodes for ASCII (used only in scancode mode). Bit 0x100 = needs Shift.
        static readonly Dictionary<char, int> UsScancodes = BuildScancodes();

        static Dictionary<char, int> BuildScancodes()
        {
            var map = new Dictionary<char, int>();
            string[] plain = { "1234567890-=", "qwertyuiop[]", "asdfghjkl;'`", "zxcvbnm,./" };
            string[] shifted = { "!@#$%^&*()_+", "QWERTYUIOP{}", "ASDFGHJKL:\"~", "ZXCVBNM<>?" };
            int[] start = { 0x02, 0x10, 0x1E, 0x2C };
            for (int r = 0; r < plain.Length; r++)
                for (int i = 0; i < plain[r].Length; i++)
                {
                    map[plain[r][i]] = start[r] + i;
                    map[shifted[r][i]] = (start[r] + i) | 0x100;
                }
            map[' '] = 0x39;
            map['\\'] = 0x2B;
            map['|'] = 0x2B | 0x100;
            return map;
        }

        static bool Down(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

        public static Mods CurrentMods()
        {
            Mods m = Mods.None;
            if (Down(VK_CONTROL)) m |= Mods.Ctrl;
            if (Down(VK_SHIFT)) m |= Mods.Shift;
            if (Down(VK_MENU)) m |= Mods.Alt;
            if (Down(VK_LWIN) || Down(VK_RWIN)) m |= Mods.Win;
            return m;
        }

        public static Native.INPUT Key(ushort vk, ushort scan, uint flags)
        {
            var inp = new Native.INPUT();
            inp.type = Native.INPUT_KEYBOARD;
            inp.u.ki.wVk = vk;
            inp.u.ki.wScan = scan;
            inp.u.ki.dwFlags = flags;
            inp.u.ki.dwExtraInfo = (UIntPtr)InjectTag;
            return inp;
        }

        public static void Send(params Native.INPUT[] inputs)
        {
            uint sent = Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
            if (sent != inputs.Length)
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "לא ניתן להקליד לחלון הזה. אם החיבור המרוחק הופעל כמנהל, צריך להפעיל גם את RDP Paste כמנהל.");
        }

        static void AppendScancode(List<Native.INPUT> ev, ushort scan, bool shift)
        {
            if (shift) ev.Add(Key(0, SC_LSHIFT, Native.KEYEVENTF_SCANCODE));
            ev.Add(Key(0, scan, Native.KEYEVENTF_SCANCODE));
            ev.Add(Key(0, scan, Native.KEYEVENTF_SCANCODE | Native.KEYEVENTF_KEYUP));
            if (shift) ev.Add(Key(0, SC_LSHIFT, Native.KEYEVENTF_SCANCODE | Native.KEYEVENTF_KEYUP));
        }

        static void AppendUnicode(List<Native.INPUT> ev, char unit)
        {
            ev.Add(Key(0, unit, Native.KEYEVENTF_UNICODE));
            ev.Add(Key(0, unit, Native.KEYEVENTF_UNICODE | Native.KEYEVENTF_KEYUP));
        }

        // Appends the events for the character at index i (consuming both halves of
        // a surrogate pair) and returns the index of the next character.
        public static int AppendChar(List<Native.INPUT> ev, string text, int i, bool scancodeMode)
        {
            char c = text[i];
            int sc;
            if (c == '\n') AppendScancode(ev, SC_ENTER, false);
            else if (c == '\t') AppendScancode(ev, SC_TAB, false);
            else if (scancodeMode && UsScancodes.TryGetValue(c, out sc)) AppendScancode(ev, (ushort)(sc & 0xFF), (sc & 0x100) != 0);
            else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                AppendUnicode(ev, c);
                AppendUnicode(ev, text[i + 1]);
                return i + 2;
            }
            else AppendUnicode(ev, c);
            return i + 1;
        }
    }

    class RdpPasteApp : ApplicationContext
    {
        static readonly HashSet<string> RdpWindowClasses = new HashSet<string> { "TscShellContainerClass", "RAIL_WINDOW", "IHWindowClass" };
        static readonly HashSet<string> RdpProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mstsc.exe", "msrdc.exe", "msrdcw.exe", "windows365.exe" };

        readonly Options opt;
        readonly NotifyIcon tray;
        readonly Control invoker;
        readonly Native.LowLevelKeyboardProc proc; // field keeps the delegate alive (GC)
        readonly System.Windows.Forms.Timer timer;
        readonly string idleText, hotkeyText;
        readonly Icon icon;
        readonly List<ToolStripMenuItem> speedItems = new List<ToolStripMenuItem>();
        SettingsForm settingsForm;

        // Touched only on the UI thread (hook callback + timer)
        IntPtr hook = IntPtr.Zero;
        readonly Dictionary<uint, DateTime> swallowUp = new Dictionary<uint, DateTime>();
        IntPtr lastForeground;
        DateTime? foregroundChangedAt;
        DateTime lastReinstall;
        bool hookErrorShown;

        volatile bool typing, abort;

        public RdpPasteApp(Options options, bool firstRun)
        {
            opt = options;
            invoker = new Control();
            invoker.CreateControl();
            IntPtr forceHandle = invoker.Handle;

            hotkeyText = opt.Hotkey.ToUpperInvariant();
            idleText = Truncate("RDP Paste - " + hotkeyText);

            var menu = new ContextMenuStrip();
            menu.RightToLeft = RightToLeft.Yes;
            menu.Items.Add(new ToolStripMenuItem("להקלדת הלוח: " + hotkeyText) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            foreach (SpeedPreset preset in SpeedPreset.All)
            {
                SpeedPreset p = preset;
                var item = new ToolStripMenuItem("קצב " + p.Name, null, delegate { SetSpeed(p.Chunk, p.Delay, p.NewlineDelay); });
                speedItems.Add(item);
                menu.Items.Add(item);
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("הגדרות והוראות...", null, delegate { ShowSettings(); });
            menu.Items.Add("יציאה", null, delegate { Exit(); });
            CheckCurrentSpeed();

            icon = CreateTrayIcon();
            tray = new NotifyIcon { Icon = icon, Text = idleText, ContextMenuStrip = menu, Visible = true };

            proc = HookCallback;
            InstallHook();
            lastForeground = Native.GetForegroundWindow();
            lastReinstall = DateTime.UtcNow;

            timer = new System.Windows.Forms.Timer { Interval = 200 };
            timer.Tick += OnTimer;
            timer.Start();

            tray.DoubleClick += delegate { ShowSettings(); };

            if (firstRun) OnUi(ShowSettings); // once the message loop is running
            else tray.ShowBalloonTip(3000, "RDP Paste",
                "הכלי פועל. בחלון המרוחק לוחצים " + hotkeyText + " להקלדת הלוח. Esc עוצר.", ToolTipIcon.Info);
        }

        // ---- settings -------------------------------------------------------------
        void ShowSettings()
        {
            if (settingsForm != null) { settingsForm.Activate(); return; }
            using (settingsForm = new SettingsForm(opt, hotkeyText, icon))
            {
                bool save = settingsForm.ShowDialog() == DialogResult.OK;
                // Cancel keeps the current values, but still writes the file on a
                // first run so the window does not open by itself again.
                if (save) SetSpeed(settingsForm.Chunk, settingsForm.Delay, settingsForm.NewlineDelay);
                else if (!File.Exists(SettingsFile.FilePath)) SaveSettings();
            }
            settingsForm = null;
        }

        // Takes effect from the next paste.
        void SetSpeed(int chunk, int delay, int newlineDelay)
        {
            opt.Chunk = chunk;
            opt.Delay = delay;
            opt.NewlineDelay = newlineDelay;
            CheckCurrentSpeed();
            SaveSettings();
        }

        void SaveSettings()
        {
            try { SettingsFile.Save(opt); }
            catch (Exception ex) { Notify("ההגדרה פעילה, אבל לא נשמרה להפעלה הבאה: " + ex.Message, true); }
        }

        void CheckCurrentSpeed()
        {
            int current = SpeedPreset.Find(opt.Chunk, opt.Delay, opt.NewlineDelay);
            for (int i = 0; i < speedItems.Count; i++) speedItems[i].Checked = i == current;
        }

        void Exit()
        {
            abort = true;
            timer.Stop();
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }

        // ---- keyboard hook ------------------------------------------------------
        void InstallHook()
        {
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not install the keyboard hook");
        }

        IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode == 0)
            {
                // Every character we type passes through here too, so check the
                // "injected" flag (offset 8) before marshalling the whole struct.
                if (((uint)Marshal.ReadInt32(lParam, 8) & Native.LLKHF_INJECTED) == 0)
                {
                    var kb = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    bool swallow = false;
                    try { swallow = HandleKey(kb.vkCode, (int)wParam); }
                    catch { }
                    if (swallow) return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        bool HandleKey(uint vk, int msg)
        {
            bool isDown = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            if (!isDown) return swallowUp.Remove(vk);
            if (swallowUp.ContainsKey(vk)) return true; // auto-repeat of a key we already swallowed

            if (typing)
            {
                // Esc or the hotkey again cancels an ongoing paste
                if (vk == 0x1B || (vk == opt.HotkeyVk && Keyboard.CurrentMods() == opt.HotkeyMods))
                {
                    abort = true;
                    swallowUp[vk] = DateTime.UtcNow;
                    return true;
                }
                return false;
            }

            if (vk != opt.HotkeyVk || Keyboard.CurrentMods() != opt.HotkeyMods) return false;
            IntPtr target = Native.GetForegroundWindow();
            if (opt.RdpOnly && !IsRdpWindow(target)) return false;

            swallowUp[vk] = DateTime.UtcNow;
            if ((opt.HotkeyMods & (Mods.Alt | Mods.Win)) != 0)
            {
                // a lone Alt/Win release would open a menu / the Start menu
                try { Keyboard.Send(Keyboard.Key(Keyboard.VK_MASK_KEY, 0, 0), Keyboard.Key(Keyboard.VK_MASK_KEY, 0, Native.KEYEVENTF_KEYUP)); }
                catch { }
            }
            typing = true;
            abort = false;
            var worker = new Thread(delegate() { PasteWorker(target); }) { IsBackground = true };
            worker.Start();
            return true;
        }

        void OnTimer(object sender, EventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            foreach (uint key in new List<uint>(swallowUp.Keys)) // key-up never arrived
                if ((now - swallowUp[key]).TotalSeconds > 3) swallowUp.Remove(key);

            IntPtr fg = Native.GetForegroundWindow();
            if (fg != lastForeground)
            {
                lastForeground = fg;
                foregroundChangedAt = now;
            }
            // Re-install shortly after a focus change (mstsc hooks on activation)
            // and every few seconds as a safety net. Not while keys are held.
            bool due = (foregroundChangedAt.HasValue && (now - foregroundChangedAt.Value).TotalMilliseconds >= 400)
                       || (now - lastReinstall).TotalSeconds >= opt.RehookInterval;
            if (!due || swallowUp.Count > 0 || Keyboard.CurrentMods() != Mods.None) return;
            try
            {
                InstallHook();
                hookErrorShown = false;
            }
            catch (Exception ex)
            {
                if (!hookErrorShown) Notify(ex.Message, true);
                hookErrorShown = true;
            }
            lastReinstall = now;
            foregroundChangedAt = null;
        }

        static bool IsRdpWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            var cls = new StringBuilder(256);
            Native.GetClassName(hwnd, cls, cls.Capacity);
            if (RdpWindowClasses.Contains(cls.ToString())) return true;

            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            IntPtr hProc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return false;
            try
            {
                var path = new StringBuilder(1024);
                uint size = (uint)path.Capacity;
                if (!Native.QueryFullProcessImageName(hProc, 0, path, ref size)) return false;
                string exe = path.ToString();
                return RdpProcesses.Contains(exe.Substring(exe.LastIndexOf('\\') + 1));
            }
            finally { Native.CloseHandle(hProc); }
        }

        // ---- typing (background thread) ------------------------------------------
        void PasteWorker(IntPtr target)
        {
            try
            {
                string text = ReadClipboardText();
                if (string.IsNullOrEmpty(text)) { Notify("אין טקסט בלוח. מעתיקים טקסט במחשב המקומי ומנסים שוב.", true); return; }
                text = text.Replace("\r\n", "\n").Replace('\r', '\n');
                if (text.Length > opt.MaxChars)
                {
                    Notify("הטקסט ארוך מדי: " + text.Length + " תווים, והמגבלה היא " + opt.MaxChars + ". אפשר להעביר אותו בחלקים.", true);
                    return;
                }

                // Wait until the hotkey modifiers are released, otherwise the
                // remote side would receive Ctrl+Shift+<char>.
                DateTime deadline = DateTime.UtcNow.AddSeconds(3);
                while (Keyboard.CurrentMods() != Mods.None && DateTime.UtcNow < deadline) Thread.Sleep(20);
                Thread.Sleep(opt.StartDelay);

                SetTrayText("RDP Paste - מקליד " + text.Length + " תווים (Esc לעצירה)");
                TypeText(text, target);
            }
            catch (Exception ex)
            {
                Notify("שגיאה: " + ex.Message, true);
            }
            finally
            {
                typing = false;
                SetTrayText(idleText);
            }
        }

        // Types the text into the target window. If another window becomes active,
        // waits briefly for the target to return and otherwise stops, so the rest
        // is neither lost nor typed in the wrong place.
        void TypeText(string text, IntPtr target)
        {
            Native.timeBeginPeriod(1); // make the short sleeps below accurate
            try
            {
                // Snapshot: the settings may be changed while typing
                int chunk = opt.Chunk, delay = opt.Delay, newlineDelay = opt.NewlineDelay;
                var batch = new List<Native.INPUT>(chunk * 4);
                int i = 0;
                while (i < text.Length)
                {
                    if (abort)
                    {
                        Notify("ההקלדה נעצרה אחרי " + i + " מתוך " + text.Length + " תווים.", false);
                        return;
                    }
                    if (!WaitForWindow(target))
                    {
                        Notify("ההקלדה נעצרה כי החלון הפעיל התחלף. הוקלדו " + i + " מתוך " + text.Length + " תווים.", true);
                        return;
                    }
                    batch.Clear();
                    bool afterNewline = false;
                    for (int n = 0; n < chunk && i < text.Length; n++)
                    {
                        afterNewline = text[i] == '\n';
                        i = Keyboard.AppendChar(batch, text, i, opt.ScancodeMode);
                        if (afterNewline) break; // pause after Enter, the remote app may need it
                    }
                    Keyboard.Send(batch.ToArray());
                    Thread.Sleep(afterNewline ? newlineDelay : delay);
                }
            }
            finally { Native.timeEndPeriod(1); }
        }

        bool WaitForWindow(IntPtr target)
        {
            if (Native.GetForegroundWindow() == target) return true;
            for (int waited = 0; waited < 1000 && !abort; waited += 20)
            {
                Thread.Sleep(20);
                if (Native.GetForegroundWindow() != target) continue;
                Thread.Sleep(opt.StartDelay); // let the window take the keyboard again
                return Native.GetForegroundWindow() == target;
            }
            return false;
        }

        static string ReadClipboardText()
        {
            bool opened = false;
            for (int i = 0; i < 10 && !(opened = Native.OpenClipboard(IntPtr.Zero)); i++)
                Thread.Sleep(50); // another process may hold the clipboard briefly
            if (!opened) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the clipboard");
            try
            {
                IntPtr handle = Native.GetClipboardData(Native.CF_UNICODETEXT);
                if (handle == IntPtr.Zero) return null;
                IntPtr ptr = Native.GlobalLock(handle);
                if (ptr == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(ptr); }
                finally { Native.GlobalUnlock(handle); }
            }
            finally { Native.CloseClipboard(); }
        }

        // ---- UI helpers (safe to call from any thread) ----------------------------
        void OnUi(MethodInvoker action)
        {
            try { invoker.BeginInvoke(action); }
            catch (InvalidOperationException) { } // app is shutting down
        }

        void Notify(string message, bool error)
        {
            if (error) Native.MessageBeep(Native.MB_ICONHAND);
            OnUi(delegate
            {
                if (tray.Visible)
                    tray.ShowBalloonTip(4000, "RDP Paste", message, error ? ToolTipIcon.Error : ToolTipIcon.Info);
            });
        }

        void SetTrayText(string text)
        {
            OnUi(delegate { if (tray.Visible) tray.Text = Truncate(text); });
        }

        static string Truncate(string s) { return s.Length <= 63 ? s : s.Substring(0, 63); } // NotifyIcon limit

        static Icon CreateTrayIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            using (var bg = new SolidBrush(Color.FromArgb(0, 120, 212)))
            using (var font = new Font("Segoe UI", 20, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.FillRectangle(bg, 1, 1, 30, 30);
                g.DrawString("V", font, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var opt = new Options();
            bool firstRun = !SettingsFile.Load(opt);
            try { Options.Parse(args, opt); }
            catch (ArgumentException ex)
            {
                MessageBox.Show(ex.Message + "\n\n" + Options.Usage, "RDP Paste", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (opt.ShowHelp)
            {
                MessageBox.Show(Options.Usage, "RDP Paste", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            bool createdNew;
            using (new Mutex(true, @"Local\RdpPaste.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("הכלי כבר פועל. להגדרות: לחיצה כפולה על האייקון הכחול V ליד השעון.\n" +
                                    "אם הוא לא מופיע, לוחצים על החץ ^ שליד השעון.", "RDP Paste",
                                    MessageBoxButtons.OK, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1,
                                    MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
                    return;
                }
                try { Application.Run(new RdpPasteApp(opt, firstRun)); }
                catch (Exception ex)
                {
                    MessageBox.Show("RDP Paste failed to start: " + ex.Message, "RDP Paste",
                                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }
    }
}
