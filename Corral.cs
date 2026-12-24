// Corral - desktop icon fences for Windows.
// Builds with the C# compiler that ships with .NET Framework 4.x (see build.ps1).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Corral")]
[assembly: AssemblyProduct("Corral")]
[assembly: AssemblyDescription("Desktop icon fences for Windows")]
[assembly: AssemblyCopyright("Copyright (c) 2026 ransudev")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]

namespace Corral
{
    // ------------------------------------------------------------------ config

    public class FenceConfig
    {
        public string Name { get; set; }
        public string Folder { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        public bool Rolled { get; set; }
        public string ColorHex { get; set; }       // "#RRGGBB"; null = default charcoal
        public int? Transparency { get; set; }     // 0-90 percent; null = default

        public const string DefaultColor = "#12141B";
        public const int DefaultTransparency = 40;

        public Color Tint()
        {
            try { return ColorTranslator.FromHtml(string.IsNullOrEmpty(ColorHex) ? DefaultColor : ColorHex); }
            catch { return ColorTranslator.FromHtml(DefaultColor); }
        }

        public int BackAlpha()
        {
            int t = Math.Max(0, Math.Min(90, Transparency ?? DefaultTransparency));
            return Math.Max(12, 255 * (100 - t) / 100); // never fully clear, so the fence still catches the mouse
        }
    }

    public class AppConfig
    {
        public List<FenceConfig> Fences { get; set; }
        public bool HideHintShown { get; set; }
        public AppConfig() { Fences = new List<FenceConfig>(); }
    }

    // ------------------------------------------------------------------ native

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string win);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int CX, CY; public SIZE(int x, int y) { CX = x; CY = y; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)] public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon; public int iIcon; public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO psfi, uint cb, uint flags);
        [DllImport("shell32.dll")] public static extern int SHGetImageList(int iImageList, ref Guid riid, out IntPtr ppv);
        [DllImport("comctl32.dll")] public static extern IntPtr ImageList_GetIcon(IntPtr himl, int i, int flags);

        public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        public const int WM_WINDOWPOSCHANGING = 0x0046;
        public const uint SWP_NOZORDER = 0x0004;
    }

    // ------------------------------------------------------------------ desktop layer

    // Finds a full-screen "desktop" window drawn by a desktop replacement (WacOS's "Mesa", for example):
    // a visible, non-topmost window covering the whole screen that sits at the bottom of the window stack,
    // just above Windows' own desktop. Fences go directly above it.
    static class DesktopLayer
    {
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        const uint GW_HWNDLAST = 1, GW_HWNDPREV = 3;

        static readonly int ownPid = Process.GetCurrentProcess().Id;
        static IntPtr cached = IntPtr.Zero;
        static long cachedAt = -10000;
        static readonly Stopwatch clock = Stopwatch.StartNew();

        static string ClassOf(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, 256); return sb.ToString(); }
        static bool Ours(IntPtr h) { int pid; GetWindowThreadProcessId(h, out pid); return pid == ownPid; }

        public static IntPtr Find()
        {
            // Window positions change often (every animation frame); the stack itself rarely does.
            if (clock.ElapsedMilliseconds - cachedAt < 1500) return cached;
            cachedAt = clock.ElapsedMilliseconds;
            cached = IntPtr.Zero;
            var screen = Screen.PrimaryScreen.Bounds;
            IntPtr progman = Native.FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return cached;
            IntPtr h = GetWindow(progman, GW_HWNDLAST);
            for (int i = 0; i < 300 && h != IntPtr.Zero; i++, h = GetWindow(h, GW_HWNDPREV))
            {
                if (!IsWindowVisible(h) || Ours(h) || Native.IsIconic(h)) continue;
                string cls = ClassOf(h);
                if (cls == "Progman" || cls == "WorkerW") continue;          // Windows' own desktop
                RECT r;
                GetWindowRect(h, out r);
                bool fullScreen = r.L <= screen.Left && r.T <= screen.Top && r.R >= screen.Right && r.B >= screen.Bottom;
                bool topmost = (GetWindowLong(h, -20) & 0x8) != 0;
                if (fullScreen && !topmost) { cached = h; continue; }        // a desktop layer; keep looking upward
                if (r.R - r.L <= 0 || r.B - r.T <= 0) continue;               // zero-size helper windows
                break;                                                         // first real window: the desktop stack ends here
            }
            return cached;
        }

        // True if `layer` currently sits above `self` (so it covers the fence).
        public static bool IsAbove(IntPtr layer, IntPtr self)
        {
            IntPtr h = GetWindow(self, GW_HWNDPREV);
            for (int i = 0; i < 500 && h != IntPtr.Zero; i++, h = GetWindow(h, GW_HWNDPREV))
                if (h == layer) return true;
            return false;
        }

        public static void Forget() { cachedAt = -10000; }

        // The window directly above `layer` (skipping `self`), or Zero if `layer` is at the top.
        // Returns `self` if `self` already sits directly above `layer`.
        public static IntPtr WindowAbove(IntPtr layer, IntPtr self)
        {
            IntPtr prev = GetWindow(layer, GW_HWNDPREV);
            if (prev == self) return self;
            return prev;
        }
    }

    // ------------------------------------------------------------------ desktop double-click

    // Watches for a double-click on an empty spot of the desktop, only while the fences are hidden.
    // It only looks at clicks: every click still goes through to where it was going.
    static class DesktopClicks
    {
        delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern uint GetDoubleClickTime();
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Native.POINT p);
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [StructLayout(LayoutKind.Sequential)] struct MSLL { public Native.POINT pt; public uint mouseData, flags, time; public IntPtr extra; }

        static HookProc proc;            // kept alive so the garbage collector doesn't free it
        static IntPtr hook = IntPtr.Zero;
        static Action onDouble;
        static SynchronizationContext ui;
        static uint lastTime;
        static Native.POINT lastPt;
        static bool hasLast;

        public static void Start(Action onDesktopDoubleClick)
        {
            onDouble = onDesktopDoubleClick;
            if (hook != IntPtr.Zero) return;
            ui = SynchronizationContext.Current;
            proc = Callback;
            hasLast = false;
            hook = SetWindowsHookEx(14 /*WH_MOUSE_LL*/, proc, GetModuleHandle(null), 0);
        }

        public static void Stop()
        {
            if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
        }

        static IntPtr Callback(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0 && (long)w == 0x0201 /*WM_LBUTTONDOWN*/)
            {
                var s = (MSLL)Marshal.PtrToStructure(l, typeof(MSLL));
                bool dbl = hasLast && unchecked(s.time - lastTime) <= GetDoubleClickTime() &&
                           Math.Abs(s.pt.X - lastPt.X) <= GetSystemMetrics(36 /*SM_CXDOUBLECLK*/) &&
                           Math.Abs(s.pt.Y - lastPt.Y) <= GetSystemMetrics(37 /*SM_CYDOUBLECLK*/);
                lastTime = s.time; lastPt = s.pt; hasLast = !dbl;
                if (dbl)
                {
                    var pt = s.pt;
                    // Do the work after the click has gone through, never inside the hook.
                    if (ui != null) ui.Post(_ => { if (IsDesktopAt(pt) && onDouble != null) onDouble(); }, null);
                }
            }
            return CallNextHookEx(hook, code, w, l);
        }

        // True if the point is on the desktop itself: Windows' desktop, or a desktop replacement's (WacOS's) layer.
        static bool IsDesktopAt(Native.POINT pt)
        {
            IntPtr root = GetAncestor(WindowFromPoint(pt), 2 /*GA_ROOT*/);
            if (root == IntPtr.Zero) return false;
            var sb = new StringBuilder(256);
            GetClassName(root, sb, 256);
            string cls = sb.ToString();
            if (cls == "Progman" || cls == "WorkerW") return true;
            DesktopLayer.Forget();
            return root == DesktopLayer.Find();
        }
    }

    // ------------------------------------------------------------------ icons

    static class ShellIcons
    {
        static IntPtr imageList = IntPtr.Zero;

        public static Bitmap Get(string path)
        {
            try
            {
                var info = new Native.SHFILEINFO();
                IntPtr r = Native.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf(info), 0x4000 /*SYSICONINDEX*/);
                if (r == IntPtr.Zero) return null;
                if (imageList == IntPtr.Zero)
                {
                    Guid iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
                    Native.SHGetImageList(2 /*SHIL_EXTRALARGE, 48px*/, ref iid, out imageList);
                }
                if (imageList == IntPtr.Zero) return null;
                IntPtr hIcon = Native.ImageList_GetIcon(imageList, info.iIcon, 1 /*ILD_TRANSPARENT*/);
                if (hIcon == IntPtr.Zero) return null;
                try { using (var ico = Icon.FromHandle(hIcon)) return ico.ToBitmap(); }
                finally { Native.DestroyIcon(hIcon); }
            }
            catch { return null; }
        }
    }

    // ------------------------------------------------------------------ sorting rules

    static class Sorter
    {
        public static readonly string[] Order =
            { "Games", "Game Launchers", "AI & Coding", "Chat & Social", "Browsers", "Media & Creative", "Office & Notes", "Utilities", "Other" };

        static readonly Dictionary<string, string> Exact = new Dictionary<string, string>
        {
            { "l", "AI & Coding" },
        };

        // Checked in this order; first match wins. Keywords match whole words of the icon's name.
        static readonly List<KeyValuePair<string, string[]>> Rules = new List<KeyValuePair<string, string[]>>
        {
            R("Game Launchers", "steam", "epic games launcher", "riot client", "modrinth", "modrinth app", "hydra", "exitlag",
                "prism launcher", "minecraft launcher", "battle net", "gog galaxy", "ea app", "ubisoft connect", "xbox",
                "playnite", "curseforge", "heroic", "itch"),
            R("Browsers", "chrome", "google chrome", "edge", "microsoft edge", "firefox", "opera", "opera gx", "brave",
                "vivaldi", "zen browser", "tor browser", "safe exam browser"),
            R("Chat & Social", "discord", "telegram", "zoom", "zoom workplace", "teams", "slack", "whatsapp", "signal",
                "skype", "messenger", "element"),
            R("AI & Coding", "antigravity", "cline", "deepseek", "gemini", "chatgpt", "claude", "openchamber", "opencodex",
                "open design", "cursor", "windsurf", "visual studio", "vs code", "ollama", "git bash", "git gui", "terminal",
                "python", "node js", "pgadmin", "postman", "docker", "copilot"),
            R("Media & Creative", "obs", "obs studio", "tiktok", "vlc", "paint", "adobe express", "photoshop", "premiere",
                "lightroom", "illustrator", "after effects", "wallpaper engine", "spotify", "figma", "blender", "gimp",
                "krita", "audacity", "clipchamp", "davinci", "capcut", "handbrake", "media player", "streamlabs", "canva"),
            R("Office & Notes", "acrobat", "adobe acrobat", "libreoffice", "obsidian", "mochibook", "word", "excel",
                "powerpoint", "onenote", "outlook", "notion", "notepad", "evernote", "sticky notes"),
            R("Utilities", "crystaldiskinfo", "crystaldiskmark", "wiztree", "everything", "windscribe", "e9pro", "m hub",
                "7 zip", "winrar", "steelseries", "powertoys", "cpu z", "hwinfo", "hwmonitor", "afterburner", "qbittorrent",
                "nordvpn", "protonvpn", "vpn", "logitech", "razer", "icue", "ccleaner", "treesize", "rufus", "geforce"),
        };

        static readonly string[] GameWords =
        {
            "fortnite", "osu", "valorant", "cyberpunk", "spiderman", "minecraft", "roblox", "terraria", "stardew",
            "league of legends", "genshin", "ultrakill", "marvel rivals", "the finals", "phasmophobia", "lethal company",
            "peak", "hollow knight", "silksong", "plateup", "game", "play",
        };

        static KeyValuePair<string, string[]> R(string cat, params string[] words)
        {
            return new KeyValuePair<string, string[]>(cat, words);
        }

        static string Normalize(string s)
        {
            return " " + Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", " ").Trim() + " ";
        }

        public static string Categorize(string path)
        {
            string name = Directory.Exists(path) ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string norm = Normalize(name);

            string exact;
            if (Exact.TryGetValue(norm.Trim(), out exact)) return exact;

            foreach (var rule in Rules)
                foreach (var w in rule.Value)
                    if (norm.Contains(" " + w + " ")) return rule.Key;

            if (ext == ".url")
            {
                string url = ReadUrl(path);
                if (url.StartsWith("steam://rungameid") || url.StartsWith("steam://run") ||
                    url.StartsWith("com.epicgames.launcher://apps") || url.StartsWith("uplay://") ||
                    url.StartsWith("origin://") || url.StartsWith("battlenet://") || url.StartsWith("roblox"))
                    return "Games";
            }
            if (ext == ".lnk")
            {
                string target = ShortcutTarget(path).ToLowerInvariant();
                if (target.Contains("\\steamapps\\common\\") || target.Contains("\\epic games\\") ||
                    target.Contains("\\riot games\\") || target.Contains("\\xboxgames\\") ||
                    target.Contains("\\gog games\\") || target.Contains("\\games\\"))
                    return "Games";
            }
            foreach (var w in GameWords)
                if (norm.Contains(" " + w + " ")) return "Games";

            return "Other";
        }

        static string ReadUrl(string path)
        {
            try
            {
                foreach (var line in File.ReadAllLines(path))
                    if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                        return line.Substring(4).Trim().ToLowerInvariant();
            }
            catch { }
            return "";
        }

        static string ShortcutTarget(string path)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { path });
                object target = lnk.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, lnk, null);
                return (target as string) ?? "";
            }
            catch { return ""; }
        }
    }

    // ------------------------------------------------------------------ file helpers

    static class Files
    {
        public static string Unique(string dest)
        {
            if (!File.Exists(dest) && !Directory.Exists(dest)) return dest;
            string dir = Path.GetDirectoryName(dest);
            bool isDir = Directory.Exists(dest) && !File.Exists(dest);
            string stem = isDir ? Path.GetFileName(dest) : Path.GetFileNameWithoutExtension(dest);
            string ext = isDir ? "" : Path.GetExtension(dest);
            for (int i = 2; ; i++)
            {
                string c = Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(c) && !Directory.Exists(c)) return c;
            }
        }

        public static string MoveInto(string src, string destFolder)
        {
            Directory.CreateDirectory(destFolder);
            string dest = Unique(Path.Combine(destFolder, Path.GetFileName(src)));
            if (Directory.Exists(src)) Directory.Move(src, dest);
            else File.Move(src, dest);
            return dest;
        }

        public static bool SameDir(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        // Put a shortcut to `target` in `folder`. Shortcut files (.lnk/.url) are copied as they are.
        public static string AddShortcut(string target, string folder)
        {
            string ext = Path.GetExtension(target).ToLowerInvariant();
            if (File.Exists(target) && (ext == ".lnk" || ext == ".url"))
            {
                string copy = Unique(Path.Combine(folder, Path.GetFileName(target)));
                File.Copy(target, copy);
                return copy;
            }
            string name = Directory.Exists(target) ? Path.GetFileName(target.TrimEnd('\\')) : Path.GetFileNameWithoutExtension(target);
            string dest = Unique(Path.Combine(folder, SafeName(name) + ".lnk"));
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(t);
            object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { dest });
            Type lt = lnk.GetType();
            lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
            string wd = Directory.Exists(target) ? target : Path.GetDirectoryName(target);
            if (wd != null) lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { wd });
            lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            return dest;
        }

        public static bool Skip(string path)
        {
            string name = Path.GetFileName(path);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                var a = File.GetAttributes(path);
                if ((a & FileAttributes.Hidden) != 0 || (a & FileAttributes.System) != 0) return true;
            }
            catch { return true; }
            return false;
        }

        public static string SafeName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
            name = name.Trim().TrimEnd('.');
            return name.Length == 0 ? "Fence" : name;
        }
    }

    // ------------------------------------------------------------------ the app

    class CorralApp : ApplicationContext
    {
        public static string Root, DesktopDir, PublicDir, ConfigPath, ExtraArgs = "";
        public static float S = 1f;

        public AppConfig Config = new AppConfig();
        public readonly List<FenceForm> Forms = new List<FenceForm>();
        public bool Exiting;
        NotifyIcon tray;
        bool fencesHidden;

        public int Px(float v) { return (int)Math.Round(v * S); }
        public int TitleH { get { return Px(32); } }
        public int CellW { get { return Px(88); } }
        public int CellH { get { return Px(96); } }
        public int Pad { get { return Px(8); } }

        public CorralApp(bool sortNow)
        {
            Directory.CreateDirectory(Root);
            Load();
            BuildTray();

            bool first = Config.Fences.Count == 0;
            bool moved = false;
            foreach (var fc in Config.Fences.ToList()) moved |= Open(fc).KeepOnScreen();
            if (moved) Save();

            if (sortNow) SortDesktop(true);
            else if (first)
            {
                var r = MessageBox.Show(
                    "Welcome to Corral!\n\nSort your desktop icons into fences by type (Games, Browsers, Chat and so on) now?\n\n" +
                    "You can put everything back on the desktop any time from Corral's tray icon.",
                    "Corral", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r == DialogResult.Yes) SortDesktop(true);
                else NewFence("My Fence", null);
            }
        }

        // ---- config

        void Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                    Config = new JavaScriptSerializer().Deserialize<AppConfig>(File.ReadAllText(ConfigPath)) ?? new AppConfig();
            }
            catch { Config = new AppConfig(); }
            if (Config.Fences == null) Config.Fences = new List<FenceConfig>();
            foreach (var fc in Config.Fences) Directory.CreateDirectory(FolderOf(fc));
        }

        public void Save()
        {
            try { File.WriteAllText(ConfigPath, new JavaScriptSerializer().Serialize(Config)); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }

        public string FolderOf(FenceConfig fc) { return Path.Combine(Root, fc.Folder); }

        // ---- fences

        FenceForm Open(FenceConfig fc)
        {
            var f = new FenceForm(this, fc);
            Forms.Add(f);
            if (!fencesHidden) f.Show();
            return f;
        }

        FenceForm FormOf(FenceConfig fc) { return Forms.FirstOrDefault(f => f.Cfg == fc); }

        public int DefaultW { get { return Pad * 2 + CellW * 4; } }
        public int HeightFor(int count)
        {
            int rows = Math.Max(1, Math.Min(5, (count + 3) / 4));
            return TitleH + Pad * 2 + rows * CellH;
        }

        FenceConfig CreateFenceConfig(string name)
        {
            string folder = Path.GetFileName(Files.Unique(Path.Combine(Root, Files.SafeName(name))));
            var fc = new FenceConfig { Name = name, Folder = folder, X = int.MinValue, Y = 0, W = DefaultW, H = HeightFor(0) };
            Directory.CreateDirectory(FolderOf(fc));
            Config.Fences.Add(fc);
            return fc;
        }

        public void NewFence(string name, Point? at)
        {
            var fc = CreateFenceConfig(name);
            if (at.HasValue) { fc.X = at.Value.X; fc.Y = at.Value.Y; }
            else AutoLayout(new List<FenceConfig> { fc });
            Save();
            Open(fc);
        }

        public void PromptNewFence(Point at)
        {
            string name = Ui.Prompt("New fence", "Name for the new fence:", "New Fence");
            if (name != null) NewFence(name, at);
        }

        // Place fences that have no position yet into free space, flowing down columns from the top-left.
        void AutoLayout(List<FenceConfig> todo)
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int gap = Px(12);
            var taken = Config.Fences.Where(f => f.X != int.MinValue && !todo.Contains(f))
                                     .Select(f => new Rectangle(f.X, f.Y, f.W, f.Rolled ? TitleH : f.H)).ToList();
            foreach (var fc in todo)
            {
                bool placed = false;
                for (int x = area.Left + gap; x + fc.W <= area.Right && !placed; x += Px(20))
                    for (int y = area.Top + gap; y + fc.H <= area.Bottom && !placed; y += Px(10))
                    {
                        var r = new Rectangle(x, y, fc.W, fc.H);
                        var padded = Rectangle.Inflate(r, gap, gap);
                        if (!taken.Any(t => t.IntersectsWith(padded)))
                        {
                            fc.X = x; fc.Y = y; taken.Add(r); placed = true;
                        }
                    }
                if (!placed) { fc.X = area.Left + gap; fc.Y = area.Top + gap; }
            }
        }

        public void RenameFence(FenceForm form, string newName)
        {
            var fc = form.Cfg;
            string oldFolder = FolderOf(fc);
            string newFolder = Files.Unique(Path.Combine(Root, Files.SafeName(newName)));
            form.StopWatcher();
            try
            {
                if (!string.Equals(oldFolder, newFolder, StringComparison.OrdinalIgnoreCase))
                    Directory.Move(oldFolder, newFolder);
                fc.Folder = Path.GetFileName(newFolder);
            }
            catch (Exception ex) { Ui.Error("Couldn't rename the fence's folder: " + ex.Message); }
            fc.Name = newName;
            Save();
            form.StartWatcher();
            form.Reload();
        }

        public void DeleteFence(FenceForm form)
        {
            var fc = form.Cfg;
            int n = form.ItemCount;
            string msg = n == 0
                ? "Delete the fence \"" + fc.Name + "\"?"
                : "Delete the fence \"" + fc.Name + "\"?\n\nIts " + n + " icon(s) will be moved back onto your desktop.";
            if (MessageBox.Show(msg, "Corral", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            form.StopWatcher();
            MoveAllToDesktop(FolderOf(fc));
            try { if (!Directory.EnumerateFileSystemEntries(FolderOf(fc)).Any()) Directory.Delete(FolderOf(fc)); } catch { }
            Config.Fences.Remove(fc);
            Save();
            Forms.Remove(form);
            form.FadeOut(() => form.CloseForReal());
        }

        void MoveAllToDesktop(string folder)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var p in Directory.GetFileSystemEntries(folder))
            {
                if (Files.Skip(p)) continue;
                try { Files.MoveInto(p, DesktopDir); } catch { }
            }
        }

        public void MoveItem(string path, FenceConfig to)
        {
            try { Files.MoveInto(path, FolderOf(to)); }
            catch (Exception ex) { Ui.Error("Couldn't move " + Path.GetFileName(path) + ": " + ex.Message); }
        }

        public void MoveToDesktop(string path)
        {
            try { Files.MoveInto(path, DesktopDir); }
            catch (Exception ex) { Ui.Error("Couldn't move " + Path.GetFileName(path) + ": " + ex.Message); }
        }

        // ---- sorting

        public void SortDesktop(bool includePublic)
        {
            var created = new List<FenceConfig>();
            var needAdmin = new List<KeyValuePair<string, string>>(); // file -> destination folder
            int moved = 0, failed = 0;

            var dirs = new List<string> { DesktopDir };
            if (includePublic && !string.IsNullOrEmpty(PublicDir) && Directory.Exists(PublicDir)) dirs.Add(PublicDir);

            foreach (var f in Forms) f.StopWatcher();
            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var path in Directory.GetFileSystemEntries(dir).OrderBy(p => p))
                {
                    if (Files.Skip(path) || Directory.Exists(path)) continue; // leave folders alone
                    string cat = Sorter.Categorize(path);
                    var fc = Config.Fences.FirstOrDefault(x => string.Equals(x.Name, cat, StringComparison.OrdinalIgnoreCase));
                    if (fc == null) { fc = CreateFenceConfig(cat); created.Add(fc); }
                    try { Files.MoveInto(path, FolderOf(fc)); moved++; }
                    catch (UnauthorizedAccessException) { needAdmin.Add(new KeyValuePair<string, string>(path, FolderOf(fc))); }
                    catch (IOException) { failed++; }
                }
            }

            if (needAdmin.Count > 0)
            {
                var names = string.Join(", ", needAdmin.Take(6).Select(k => Path.GetFileNameWithoutExtension(k.Key)));
                if (needAdmin.Count > 6) names += ", ...";
                var r = MessageBox.Show(
                    needAdmin.Count + " icon(s) are on the desktop shared by all users (" + names + ").\n\n" +
                    "Windows needs administrator permission to move those. Move them now?",
                    "Corral", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r == DialogResult.Yes) moved += RunElevatedMoves(needAdmin);
            }

            // Drop fences this run created that ended up empty, then size and place the new ones.
            foreach (var fc in created.ToList())
            {
                int count = Directory.GetFileSystemEntries(FolderOf(fc)).Count(p => !Files.Skip(p));
                if (count == 0)
                {
                    try { Directory.Delete(FolderOf(fc)); } catch { }
                    Config.Fences.Remove(fc);
                    created.Remove(fc);
                }
                else fc.H = HeightFor(count);
            }
            created = created.OrderBy(fc => Array.IndexOf(Sorter.Order, fc.Name)).ToList();
            AutoLayout(created);
            Save();

            foreach (var f in Forms) { f.StartWatcher(); f.Reload(); }
            foreach (var fc in created) Open(fc);

            ShowTip("Sorted " + moved + " icon(s) into fences." + (failed > 0 ? " " + failed + " couldn't be moved." : ""));
        }

        public bool IsDesktopOrFence(string dir)
        {
            return Files.SameDir(dir, DesktopDir) || Files.SameDir(dir, PublicDir) ||
                   Config.Fences.Any(fc => Files.SameDir(dir, FolderOf(fc)));
        }

        public int RunElevatedMoves(List<KeyValuePair<string, string>> moves)
        {
            string list = Path.Combine(Root, ".pending-moves.txt");
            File.WriteAllLines(list, moves.Select(m => m.Key + "|" + m.Value));
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "--move-list \"" + list + "\"")
                { UseShellExecute = true, Verb = "runas" };
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit();
                    return Math.Max(0, p.ExitCode);
                }
            }
            catch (Win32Exception) { return 0; } // the user said no to the permission prompt
            finally { try { File.Delete(list); } catch { } }
        }

        public void PutEverythingBack()
        {
            var r = MessageBox.Show(
                "Move every icon out of every fence and back onto your desktop, and remove all fences?",
                "Corral", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            foreach (var f in Forms.ToList())
            {
                f.StopWatcher();
                MoveAllToDesktop(FolderOf(f.Cfg));
                try { if (!Directory.EnumerateFileSystemEntries(FolderOf(f.Cfg)).Any()) Directory.Delete(FolderOf(f.Cfg)); } catch { }
                f.CloseForReal();
            }
            Forms.Clear();
            Config.Fences.Clear();
            Save();
            ShowTip("All icons are back on your desktop.");
        }

        // ---- tray

        void BuildTray()
        {
            tray = new NotifyIcon { Icon = Ui.MakeAppIcon(), Text = "Corral", Visible = true };
            var menu = new ContextMenuStrip();
            menu.Opening += (s, e) =>
            {
                menu.Items.Clear();
                menu.Items.Add("New fence", null, (a, b) => PromptNewFence(Cursor.Position));
                menu.Items.Add("Sort desktop icons into fences", null, (a, b) => SortDesktop(true));
                menu.Items.Add(fencesHidden ? "Show fences" : "Hide fences", null, (a, b) => ToggleHidden());
                menu.Items.Add("Open fences folder", null, (a, b) => Process.Start("explorer.exe", "\"" + Root + "\""));
                menu.Items.Add(new ToolStripSeparator());
                var startup = new ToolStripMenuItem("Start with Windows") { Checked = Startup.Enabled };
                startup.Click += (a, b) => Startup.Enabled = !Startup.Enabled;
                menu.Items.Add(startup);
                menu.Items.Add("Put everything back on the desktop", null, (a, b) => PutEverythingBack());
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Exit Corral", null, (a, b) => Quit());
                e.Cancel = false;
            };
            menu.Items.Add("..."); // placeholder so Opening fires
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ToggleHidden();
        }

        void ToggleHidden() { SetHidden(!fencesHidden); }

        public void SetHidden(bool hide)
        {
            if (fencesHidden == hide) return;
            fencesHidden = hide;
            foreach (var f in Forms)
            {
                var form = f;
                if (hide) form.FadeOut(() => form.Hide());
                else { form.FadeIn(); form.Show(); }
            }
            if (hide)
            {
                // While hidden, a double-click on an empty spot of the desktop brings the fences back.
                DesktopClicks.Start(() => SetHidden(false));
                if (!Config.HideHintShown)
                {
                    ShowTip("Fences hidden. Double-click the desktop (or Corral's tray icon) to bring them back.");
                    Config.HideHintShown = true;
                    Save();
                }
            }
            else DesktopClicks.Stop();
        }

        public void ShowTip(string text)
        {
            tray.BalloonTipTitle = "Corral";
            tray.BalloonTipText = text;
            tray.ShowBalloonTip(3000);
        }

        public void Quit()
        {
            Exiting = true;
            DesktopClicks.Stop();
            Save();
            tray.Visible = false;
            foreach (var f in Forms.ToList()) f.CloseForReal();
            ExitThread();
        }
    }

    static class Startup
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static bool Enabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && k.GetValue("Corral") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (value) k.SetValue("Corral", "\"" + Application.ExecutablePath + "\"" + CorralApp.ExtraArgs);
                    else k.DeleteValue("Corral", false);
                }
            }
        }
    }

    // ------------------------------------------------------------------ one fence

    class FenceForm : Form
    {
        class Item { public string Path; public string Name; public Bitmap Icon; }

        enum DragMode { None, Move, Resize, Item }

        readonly CorralApp app;
        public readonly FenceConfig Cfg;
        List<Item> items = new List<Item>();
        readonly Dictionary<string, Bitmap> iconCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        int hover = -1, sel = -1, scrollY, scrollTarget;
        float scrollF;
        // animation state
        readonly System.Windows.Forms.Timer animTimer = new System.Windows.Forms.Timer { Interval = 15 };
        readonly System.Windows.Forms.Timer guardTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Stopwatch clock = Stopwatch.StartNew();
        long lastTick, hStart = -1;
        float shownH, hFrom, hTo;
        bool anchorUp;
        float fade, fadeTarget = 1f;
        Action afterFade;
        readonly Dictionary<string, float> hoverAmt = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        bool dropHover, reallyClosing;
        bool peeking, suppressPeek, menuOpen;
        int insideTicks, outsideTicks;
        readonly System.Windows.Forms.Timer peekTimer = new System.Windows.Forms.Timer { Interval = 100 };
        DragMode drag;
        bool resizeX, resizeY;
        Point dragStart;
        Rectangle startRect;
        int dragItem = -1;
        FileSystemWatcher fsw;
        readonly System.Windows.Forms.Timer reloadTimer;
        readonly ToolTip tip = new ToolTip { InitialDelay = 600 };
        readonly Font titleFont, labelFont, hintFont;

        public int ItemCount { get { return items.Count; } }

        public FenceForm(CorralApp app, FenceConfig cfg)
        {
            this.app = app;
            Cfg = cfg;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AllowDrop = true;
            Text = "Corral - " + cfg.Name;
            shownH = TargetH;
            Bounds = CurRect();
            animTimer.Tick += (s, e) => AnimTick();
            // Backup for minimizes that arrive without a WM_SIZE we can catch: check once a second.
            guardTimer.Tick += (s, e) =>
            {
                if (!Visible) return;
                RestoreIfMinimized();
                // If a desktop replacement's full-screen window got stacked over this fence, step back above it.
                DesktopLayer.Forget();
                IntPtr layer = DesktopLayer.Find();
                if (layer != IntPtr.Zero && DesktopLayer.IsAbove(layer, Handle))
                    Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /*NOSIZE|NOMOVE|NOACTIVATE*/);
            };
            titleFont = new Font("Segoe UI Semibold", 13f * CorralApp.S, GraphicsUnit.Pixel);
            labelFont = new Font("Segoe UI", 12f * CorralApp.S, GraphicsUnit.Pixel);
            hintFont = new Font("Segoe UI", 13f * CorralApp.S, GraphicsUnit.Pixel);
            reloadTimer = new System.Windows.Forms.Timer { Interval = 350 };
            reloadTimer.Tick += (s, e) => { reloadTimer.Stop(); Reload(); };
            peekTimer.Tick += (s, e) => PeekTick();
            if (cfg.Rolled) peekTimer.Start();
            Reload();
            StartWatcher();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 /*WS_EX_LAYERED*/ | 0x00000080 /*WS_EX_TOOLWINDOW*/;
                // Owned by the desktop window: stays just above the wallpaper and survives "show desktop".
                cp.Parent = Native.FindWindow("Progman", null);
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            // Fences are part of the desktop: they never minimize. Desktop shells, "minimize all" and
            // show-desktop tools would otherwise turn them into little title bars at the bottom of the screen.
            if (m.Msg == 0x0112 /*WM_SYSCOMMAND*/ && ((long)m.WParam & 0xFFF0) == 0xF020 /*SC_MINIMIZE*/) return;
            if (m.Msg == 0x0005 /*WM_SIZE*/ && (long)m.WParam == 1 /*SIZE_MINIMIZED*/)
            {
                base.WndProc(ref m);
                BeginInvoke((Action)RestoreIfMinimized);
                return;
            }
            if (m.Msg == Native.WM_WINDOWPOSCHANGING && m.LParam != IntPtr.Zero)
            {
                var wp = (Native.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(Native.WINDOWPOS));
                // Stay behind every normal window. If a desktop replacement (like WacOS) has its own full-screen
                // desktop window, sit just above that instead of at the very bottom, or it would cover the
                // fence and take its clicks.
                IntPtr layer = DesktopLayer.Find();
                if (layer == IntPtr.Zero)
                {
                    wp.hwndInsertAfter = Native.HWND_BOTTOM;
                    wp.flags &= ~Native.SWP_NOZORDER;
                }
                else
                {
                    IntPtr above = DesktopLayer.WindowAbove(layer, Handle);
                    if (above == Handle) wp.flags |= Native.SWP_NOZORDER;                 // already right there
                    else { wp.hwndInsertAfter = above == IntPtr.Zero ? IntPtr.Zero /*HWND_TOP*/ : above; wp.flags &= ~Native.SWP_NOZORDER; }
                }
                Marshal.StructureToPtr(wp, m.LParam, false);
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); FadeIn(); guardTimer.Start(); }

        public void RestoreIfMinimized()
        {
            if (IsDisposed || !IsHandleCreated || !Native.IsIconic(Handle)) return;
            Native.ShowWindow(Handle, 4 /*SW_SHOWNOACTIVATE: un-minimize without stealing focus*/);
            Render();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyClosing && !app.Exiting) { e.Cancel = true; return; } // ignore Alt+F4 on a fence
            base.OnFormClosing(e);
        }

        public void CloseForReal()
        {
            reallyClosing = true;
            StopWatcher();
            animTimer.Stop();
            peekTimer.Stop();
            guardTimer.Stop();
            Close();
            foreach (var b in iconCache.Values) b.Dispose();
            iconCache.Clear();
        }

        // ---- contents

        string Folder { get { return app.FolderOf(Cfg); } }

        public void StartWatcher()
        {
            StopWatcher();
            try
            {
                Directory.CreateDirectory(Folder);
                fsw = new FileSystemWatcher(Folder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                };
                FileSystemEventHandler h = (s, e) => Poke();
                fsw.Created += h; fsw.Deleted += h; fsw.Changed += h;
                fsw.Renamed += (s, e) => Poke();
                fsw.EnableRaisingEvents = true;
            }
            catch { fsw = null; }
        }

        public void StopWatcher()
        {
            if (fsw != null) { fsw.EnableRaisingEvents = false; fsw.Dispose(); fsw = null; }
        }

        void Poke()
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke((Action)(() => { reloadTimer.Stop(); reloadTimer.Start(); })); } catch { }
        }

        public void Reload()
        {
            var list = new List<Item>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Directory.GetFileSystemEntries(Folder))
                {
                    if (Files.Skip(p)) continue;
                    seen.Add(p);
                    Bitmap icon;
                    if (!iconCache.TryGetValue(p, out icon)) { icon = ShellIcons.Get(p); iconCache[p] = icon; }
                    string name = Directory.Exists(p) ? Path.GetFileName(p) : Path.GetFileNameWithoutExtension(p);
                    list.Add(new Item { Path = p, Name = name, Icon = icon });
                }
            }
            catch { }
            foreach (var k in iconCache.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                if (iconCache[k] != null) iconCache[k].Dispose();
                iconCache.Remove(k);
            }
            foreach (var k in hoverAmt.Keys.Where(k => !seen.Contains(k)).ToList()) hoverAmt.Remove(k);
            items = list.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (sel >= items.Count) sel = -1;
            hover = -1;
            Kick(); // let any leftover hover glow fade out
            ClampScroll();
            Text = "Corral - " + Cfg.Name;
            Render();
        }

        // ---- geometry

        // Rolled up and not currently opened by hovering.
        bool Collapsed { get { return Cfg.Rolled && !peeking; } }

        // The height the fence should end up at; shownH animates toward it.
        float TargetH { get { return Collapsed ? app.TitleH : Cfg.H; } }

        Rectangle CurRect()
        {
            int h = Math.Max(app.TitleH, (int)Math.Round(shownH));
            // A rolled-up fence near the bottom of the screen opens upward (anchored at its title's bottom edge).
            int y = anchorUp ? Cfg.Y + app.TitleH - h : Cfg.Y;
            return new Rectangle(Cfg.X, y, Cfg.W, h);
        }
        int Cols { get { return Math.Max(1, (Cfg.W - app.Pad * 2) / app.CellW); } }
        int ContentH { get { return ((items.Count + Cols - 1) / Cols) * app.CellH + app.Pad * 2; } }
        int ViewH { get { return Cfg.H - app.TitleH; } }
        int MaxScroll { get { return Math.Max(0, ContentH - ViewH); } }
        void ClampScroll()
        {
            scrollTarget = Math.Max(0, Math.Min(scrollTarget, MaxScroll));
            scrollY = Math.Max(0, Math.Min(scrollY, MaxScroll));
            scrollF = scrollY;
        }

        // Keep the fence inside the screen's usable area: never under a top bar, the taskbar or a dock.
        // Returns true if it had to move.
        public bool KeepOnScreen()
        {
            var area = Screen.FromRectangle(new Rectangle(Cfg.X, Cfg.Y, Cfg.W, app.TitleH)).WorkingArea;
            int h = Cfg.Rolled ? app.TitleH : Cfg.H;
            int x = Math.Max(area.Left, Math.Min(Cfg.X, area.Right - Cfg.W));
            int y = Math.Max(area.Top, Math.Min(Cfg.Y, area.Bottom - h));
            if (x == Cfg.X && y == Cfg.Y) return false;
            Cfg.X = x; Cfg.Y = y;
            Render();
            return true;
        }

        // ---- animation
        // One timer (~60 fps) drives everything that moves: roll up/down, fade in/out, hover glow and scrolling.
        // It only runs while something is still moving.

        void Kick()
        {
            if (IsDisposed) return;
            if (!animTimer.Enabled) { lastTick = clock.ElapsedMilliseconds; animTimer.Start(); }
        }

        void AnimateHeight()
        {
            float to = TargetH;
            if (shownH <= app.TitleH + 0.5f && to > shownH)
            {
                // Opening from rolled up: open upward if there isn't room below.
                var area = Screen.FromRectangle(new Rectangle(Cfg.X, Cfg.Y, Cfg.W, app.TitleH)).WorkingArea;
                anchorUp = Cfg.Y + Cfg.H > area.Bottom;
            }
            hFrom = shownH; hTo = to; hStart = clock.ElapsedMilliseconds;
            Kick();
        }

        void HeightDone()
        {
            if (!Cfg.Rolled && anchorUp)
            {
                // Unrolled for good while opening upward: its new top edge becomes its saved position.
                Cfg.Y = Cfg.Y + app.TitleH - Cfg.H;
                anchorUp = false;
                app.Save();
            }
            if (shownH <= app.TitleH + 0.5f) anchorUp = false;
        }

        public void FadeOut(Action done) { fadeTarget = 0f; afterFade = done; Kick(); }
        public void FadeIn() { fade = 0f; fadeTarget = 1f; afterFade = null; Render(); Kick(); }

        void AnimTick()
        {
            if (IsDisposed) { animTimer.Stop(); return; }
            long now = clock.ElapsedMilliseconds;
            float dt = Math.Max(1f, Math.Min(50f, now - lastTick));
            lastTick = now;
            bool busy = false;

            if (hStart >= 0)
            {
                float t = Math.Min(1f, (now - hStart) / 200f);
                float e = 1f - (float)Math.Pow(1f - t, 3);              // ease-out cubic
                shownH = hFrom + (hTo - hFrom) * e;
                if (t >= 1f) { hStart = -1; HeightDone(); } else busy = true;
            }

            if (fade != fadeTarget)
            {
                float step = dt / 180f;
                fade = fadeTarget > fade ? Math.Min(fadeTarget, fade + step) : Math.Max(fadeTarget, fade - step);
                if (fade == fadeTarget && afterFade != null) { var a = afterFade; afterFade = null; a(); if (IsDisposed) return; }
                else if (fade != fadeTarget) busy = true;
            }

            if (scrollY != scrollTarget)
            {
                scrollF += (scrollTarget - scrollF) * Math.Min(1f, dt / 70f);
                if (Math.Abs(scrollTarget - scrollF) < 0.6f) scrollF = scrollTarget;
                scrollY = (int)Math.Round(scrollF);
                if (scrollY != scrollTarget) busy = true;
            }

            for (int i = 0; i < items.Count; i++)
            {
                float want = i == hover ? 1f : 0f;
                float cur;
                hoverAmt.TryGetValue(items[i].Path, out cur);
                if (cur == want) continue;
                float step = dt / 120f;
                cur = want > cur ? Math.Min(want, cur + step) : Math.Max(want, cur - step);
                hoverAmt[items[i].Path] = cur;
                if (cur != want) busy = true;
            }

            Render();
            if (!busy) animTimer.Stop();
        }

        Rectangle ItemRect(int i)
        {
            int c = i % Cols, r = i / Cols;
            int x0 = (Cfg.W - Cols * app.CellW) / 2;
            return new Rectangle(x0 + c * app.CellW, app.TitleH + app.Pad + r * app.CellH - scrollY, app.CellW, app.CellH);
        }

        int HitItem(Point p)
        {
            if (Collapsed || p.Y < app.TitleH) return -1;
            for (int i = 0; i < items.Count; i++) if (ItemRect(i).Contains(p)) return i;
            return -1;
        }

        void ResizeZone(Point p, out bool rx, out bool ry)
        {
            int z = app.Px(7);
            rx = !Cfg.Rolled && p.X >= Cfg.W - z;
            ry = !Cfg.Rolled && p.Y >= Cfg.H - z; // no resizing while a rolled-up fence is only peeking open
        }

        // ---- drawing

        static GraphicsPath RoundRect(Rectangle r, int rad)
        {
            var path = new GraphicsPath();
            int d = rad * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        static void ShadowText(Graphics g, string s, Font f, RectangleF r, StringFormat fmt, Color c)
        {
            using (var sh = new SolidBrush(Color.FromArgb(Math.Min(170, (int)c.A), 0, 0, 0)))
                g.DrawString(s, f, sh, new RectangleF(r.X + 1, r.Y + 1, r.Width, r.Height), fmt);
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, r, fmt);
        }

        public void Render()
        {
            if (!IsHandleCreated || IsDisposed) return;
            var r = CurRect();
            if (r.Width < 10 || r.Height < 10) return;
            using (var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.Clear(Color.Transparent);
                    int th = app.TitleH;
                    var full = new Rectangle(0, 0, r.Width - 1, r.Height - 1);
                    using (var path = RoundRect(full, app.Px(10)))
                    {
                        Color tint = Cfg.Tint();
                        int alpha = Math.Min(255, Cfg.BackAlpha() + (dropHover ? 35 : 0));
                        using (var b = new SolidBrush(Color.FromArgb(alpha, tint))) g.FillPath(b, path);
                        g.SetClip(path);
                        // Title band: the fence color, a bit darker and more solid so the name stays readable.
                        int titleAlpha = Math.Min(255, alpha + 40);
                        var titleColor = Color.FromArgb(titleAlpha, tint.R * 7 / 10, tint.G * 7 / 10, tint.B * 7 / 10);
                        using (var b = new SolidBrush(titleColor)) g.FillRectangle(b, 0, 0, r.Width, th);

                        if (!Collapsed)
                        {
                            g.SetClip(path);
                            g.IntersectClip(new Rectangle(0, th, r.Width, r.Height - th));
                            DrawItems(g, r);
                        }
                        g.ResetClip();

                        // title
                        var fmt = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                        string chevron = Cfg.Rolled ? "▸  " : "▾  ";
                        string count = items.Count.ToString();
                        var countSize = g.MeasureString(count, labelFont);
                        ShadowText(g, chevron + Cfg.Name, titleFont,
                            new RectangleF(app.Px(10), 0, r.Width - app.Px(24) - countSize.Width, th), fmt, Color.White);
                        var fmtR = new StringFormat(fmt) { Alignment = StringAlignment.Far };
                        ShadowText(g, count, labelFont, new RectangleF(0, 0, r.Width - app.Px(12), th), fmtR, Color.FromArgb(160, 255, 255, 255));

                        using (var pen = new Pen(dropHover ? Color.FromArgb(230, 110, 170, 255) : Color.FromArgb(70, 255, 255, 255), dropHover ? app.Px(2) : 1))
                            g.DrawPath(pen, path);
                    }
                }
                ApplyBitmap(bmp, r.X, r.Y);
            }
        }

        void DrawItems(Graphics g, Rectangle r)
        {
            int th = app.TitleH;
            if (items.Count == 0)
            {
                var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                ShadowText(g, "Drop icons here", hintFont, new RectangleF(0, th, r.Width, r.Height - th), fmt, Color.FromArgb(150, 255, 255, 255));
                return;
            }
            var lf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisWord };
            var lfOneLine = new StringFormat(lf) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            int isz = app.Px(48);
            for (int i = 0; i < items.Count; i++)
            {
                var ir = ItemRect(i);
                if (ir.Bottom < th || ir.Top > r.Height) continue;
                float glow;
                hoverAmt.TryGetValue(items[i].Path, out glow);
                if (i == sel || glow > 0.01f)
                {
                    // Hover glow fades in and out; a selected icon stays highlighted in blue.
                    var col = i == sel ? Color.FromArgb(95, 100, 160, 255) : Color.FromArgb((int)(45 * glow), 255, 255, 255);
                    using (var hp = RoundRect(Rectangle.Inflate(ir, -app.Px(3), -app.Px(3)), app.Px(6)))
                    using (var hb = new SolidBrush(col))
                        g.FillPath(hb, hp);
                }
                var iconRect = new Rectangle(ir.X + (ir.Width - isz) / 2, ir.Y + app.Px(7), isz, isz);
                if (items[i].Icon != null) g.DrawImage(items[i].Icon, iconRect);
                var lr = new RectangleF(ir.X + app.Px(4), iconRect.Bottom + app.Px(4), ir.Width - app.Px(8), ir.Bottom - iconRect.Bottom - app.Px(6));
                string label = items[i].Name;
                var fmtUse = lf;
                // A single long word would otherwise wrap mid-word ("CrystalDiskInf / o"); keep it on one line with an ellipsis.
                if (label.IndexOf(' ') < 0 && g.MeasureString(label, labelFont).Width > lr.Width) fmtUse = lfOneLine;
                ShadowText(g, label, labelFont, lr, fmtUse, Color.White);
            }
            if (MaxScroll > 0)
            {
                int track = ViewH - app.Px(8);
                int thumb = Math.Max(app.Px(24), track * ViewH / ContentH);
                int y = th + app.Px(4) + (track - thumb) * scrollY / MaxScroll;
                using (var sp = RoundRect(new Rectangle(r.Width - app.Px(7), y, app.Px(4), thumb), app.Px(2)))
                using (var sb = new SolidBrush(Color.FromArgb(110, 255, 255, 255)))
                    g.FillPath(sb, sp);
            }
        }

        void ApplyBitmap(Bitmap bmp, int x, int y)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            IntPtr memDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(memDc, hBmp);
            try
            {
                var size = new Native.SIZE(bmp.Width, bmp.Height);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(x, y);
                float ef = fade * fade * (3f - 2f * fade); // smoothstep, so fades ease in and out
                var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = (byte)Math.Round(255 * ef), AlphaFormat = 1 };
                Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
            }
            finally
            {
                Native.SelectObject(memDc, old);
                Native.DeleteObject(hBmp);
                Native.DeleteDC(memDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // ---- mouse

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            bool rx, ry;
            ResizeZone(e.Location, out rx, out ry);
            startRect = new Rectangle(Cfg.X, Cfg.Y, Cfg.W, Cfg.H); // saved position, even if it's peeking open upward
            dragStart = Cursor.Position;
            if (rx || ry) { drag = DragMode.Resize; resizeX = rx; resizeY = ry; Capture = true; return; }
            if (e.Y < app.TitleH) { drag = DragMode.Move; Capture = true; return; }
            int i = HitItem(e.Location);
            sel = i;
            Render();
            if (i >= 0) { drag = DragMode.Item; dragItem = i; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point cur = Cursor.Position;
            int dx = cur.X - dragStart.X, dy = cur.Y - dragStart.Y;
            switch (drag)
            {
                case DragMode.Move:
                    Cfg.X = startRect.X + dx; Cfg.Y = startRect.Y + dy; Render();
                    return;
                case DragMode.Resize:
                    if (resizeX) Cfg.W = Math.Max(app.CellW + app.Pad * 2, startRect.Width + dx);
                    if (resizeY) Cfg.H = Math.Max(app.TitleH + app.CellH / 2, startRect.Height + dy);
                    shownH = Cfg.H; // resizing follows the mouse directly, no animation
                    ClampScroll(); Render();
                    return;
                case DragMode.Item:
                    if (Math.Abs(dx) + Math.Abs(dy) > app.Px(6))
                    {
                        drag = DragMode.None;
                        DragItemOut(dragItem);
                    }
                    return;
            }
            bool rx, ry;
            ResizeZone(e.Location, out rx, out ry);
            Cursor = rx && ry ? Cursors.SizeNWSE : rx ? Cursors.SizeWE : ry ? Cursors.SizeNS : Cursors.Default;
            int h = HitItem(e.Location);
            if (h != hover)
            {
                hover = h;
                Kick();
                tip.SetToolTip(this, h >= 0 ? items[h].Name : null);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (drag == DragMode.Move || drag == DragMode.Resize) { KeepOnScreen(); app.Save(); }
            drag = DragMode.None;
            Capture = false;
            if (e.Button == MouseButtons.Right)
            {
                // Open the menu after this click has fully finished, so the fence has let go of the mouse
                // and the menu gets the clicks.
                int i = HitItem(e.Location);
                if (i >= 0) { sel = i; Render(); }
                BeginInvoke((Action)(() => { if (i >= 0 && i < items.Count) ShowItemMenu(i); else ShowFenceMenu(); }));
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            if (e.Y < app.TitleH) { ToggleRoll(); return; }
            int i = HitItem(e.Location);
            if (i >= 0) Launch(items[i].Path, false);
            else app.SetHidden(true); // double-click on an empty spot in a fence hides all fences
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1 && drag == DragMode.None) { hover = -1; Kick(); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (MaxScroll == 0) return;
            scrollTarget = Math.Max(0, Math.Min(MaxScroll, scrollTarget - e.Delta / 120 * (app.CellH / 2)));
            Kick(); // glides there
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Enter && sel >= 0) Launch(items[sel].Path, false);
            if (e.KeyCode == Keys.F2) RenamePrompt();
        }

        void ToggleRoll()
        {
            Cfg.Rolled = !Cfg.Rolled;
            peeking = false;
            // Just rolled it up with the mouse still on it: don't pop it straight back open until the mouse leaves.
            suppressPeek = Cfg.Rolled;
            if (Cfg.Rolled) peekTimer.Start(); else peekTimer.Stop();
            AnimateHeight();
            app.Save();
        }

        // ---- hover to open a rolled-up fence

        void StartPeekWatch()
        {
            if (Cfg.Rolled && !peekTimer.Enabled) { insideTicks = 0; outsideTicks = 0; peekTimer.Start(); }
        }

        void PeekTick()
        {
            if (!Cfg.Rolled) { peeking = false; peekTimer.Stop(); return; }
            bool inside = CurRect().Contains(Cursor.Position) || dropHover || drag != DragMode.None || menuOpen;
            // The timer keeps running while the fence is rolled up: checking the cursor position every 100 ms
            // works however the mouse got there, where mouse-enter events can be missed.
            if (suppressPeek)
            {
                if (!inside) suppressPeek = false;
                return;
            }
            if (!peeking)
            {
                if (!inside) { insideTicks = 0; return; }
                if (++insideTicks >= 3) { peeking = true; outsideTicks = 0; AnimateHeight(); }      // ~0.3 s hover opens it
            }
            else
            {
                if (inside) { outsideTicks = 0; return; }
                if (++outsideTicks >= 4) { peeking = false; insideTicks = 0; hover = -1; AnimateHeight(); } // ~0.4 s away closes it
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); StartPeekWatch(); }

        // ---- appearance

        public void ApplyLook(string colorHex, int transparency)
        {
            Cfg.ColorHex = colorHex;
            Cfg.Transparency = transparency;
            Render();
        }

        void EditLook()
        {
            var before = app.Config.Fences.ToDictionary(f => f, f => new KeyValuePair<string, int?>(f.ColorHex, f.Transparency));
            bool ok = Ui.EditAppearance(Cfg, (hex, t, all) =>
            {
                // Live preview while the dialog is open.
                foreach (var f in app.Forms)
                {
                    if (f == this || all) f.ApplyLook(hex, t);
                    else { var b = before[f.Cfg]; f.ApplyLook(b.Key, b.Value ?? FenceConfig.DefaultTransparency); f.Cfg.Transparency = b.Value; }
                }
            });
            if (!ok)
            {
                foreach (var f in app.Forms) { var b = before[f.Cfg]; f.Cfg.ColorHex = b.Key; f.Cfg.Transparency = b.Value; f.Render(); }
                return;
            }
            app.Save();
        }

        void Launch(string path, bool admin)
        {
            try
            {
                var psi = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Folder };
                if (admin) psi.Verb = "runas";
                Process.Start(psi);
            }
            catch (Win32Exception ex) { if (ex.NativeErrorCode != 1223) Ui.Error("Couldn't open " + Path.GetFileName(path) + ": " + ex.Message); }
            catch (Exception ex) { Ui.Error("Couldn't open " + Path.GetFileName(path) + ": " + ex.Message); }
        }

        // ---- drag & drop

        void DragItemOut(int i)
        {
            if (i < 0 || i >= items.Count) return;
            var data = new DataObject(DataFormats.FileDrop, new[] { items[i].Path });
            DoDragDrop(data, DragDropEffects.Move | DragDropEffects.Copy | DragDropEffects.Link);
            Poke();
        }

        string[] DroppedFiles(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
            return e.Data.GetData(DataFormats.FileDrop) as string[];
        }

        bool AllOurs(string[] files)
        {
            return files.All(f => Files.SameDir(Path.GetDirectoryName(f), Folder));
        }

        protected override void OnDragEnter(DragEventArgs e) { base.OnDragEnter(e); UpdateDrag(e); }
        protected override void OnDragOver(DragEventArgs e) { base.OnDragOver(e); UpdateDrag(e); }

        void UpdateDrag(DragEventArgs e)
        {
            var files = DroppedFiles(e);
            StartPeekWatch(); // dragging an icon over a rolled-up fence opens it too
            if (files == null || files.Length == 0 || AllOurs(files)) { e.Effect = DragDropEffects.None; SetDropHover(false); return; }
            bool moving = files.All(f => app.IsDesktopOrFence(Path.GetDirectoryName(f)));
            if (moving && (e.AllowedEffect & DragDropEffects.Move) != 0) e.Effect = DragDropEffects.Move;
            else if ((e.AllowedEffect & DragDropEffects.Link) != 0) e.Effect = DragDropEffects.Link;
            else e.Effect = DragDropEffects.Copy;
            SetDropHover(true);
        }

        protected override void OnDragLeave(EventArgs e) { base.OnDragLeave(e); SetDropHover(false); }

        void SetDropHover(bool on) { if (dropHover != on) { dropHover = on; Render(); } }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            SetDropHover(false);
            var files = DroppedFiles(e);
            if (files == null) return;
            var needAdmin = new List<KeyValuePair<string, string>>();
            foreach (var f in files)
            {
                string dir = Path.GetDirectoryName(f);
                if (Files.SameDir(dir, Folder)) continue;
                try
                {
                    // Icons from the desktop or another fence are moved, so they disappear from where they were.
                    // Anything else (a program in Program Files, a document in Downloads...) stays put and gets a shortcut here.
                    if (app.IsDesktopOrFence(dir)) Files.MoveInto(f, Folder);
                    else Files.AddShortcut(f, Folder);
                }
                catch (UnauthorizedAccessException) { needAdmin.Add(new KeyValuePair<string, string>(f, Folder)); }
                catch (Exception ex) { Ui.Error("Couldn't add " + Path.GetFileName(f) + ": " + ex.Message); }
            }
            // We did the work ourselves; report "copy" so the drag source never deletes anything.
            e.Effect = DragDropEffects.Copy;
            // Icons on the all-users desktop need admin rights to move. Ask Windows once the drop has finished,
            // so the program you dragged from isn't kept waiting.
            if (needAdmin.Count > 0)
                BeginInvoke((Action)(() => { app.RunElevatedMoves(needAdmin); Reload(); }));
            Reload();
        }

        // ---- menus

        void ShowItemMenu(int i)
        {
            string path = items[i].Path;
            var m = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Open", null, (s, e) => Launch(path, false));
            open.Font = new Font(open.Font, FontStyle.Bold);
            m.Items.Add(open);
            m.Items.Add("Run as administrator", null, (s, e) => Launch(path, true));
            m.Items.Add("Open file location", null, (s, e) => Process.Start("explorer.exe", "/select,\"" + path + "\""));
            m.Items.Add(new ToolStripSeparator());
            var moveTo = new ToolStripMenuItem("Move to");
            foreach (var other in app.Config.Fences.Where(f => f != Cfg))
            {
                var target = other;
                moveTo.DropDownItems.Add(target.Name, null, (s, e) => app.MoveItem(path, target));
            }
            if (moveTo.DropDownItems.Count == 0) moveTo.Enabled = false;
            m.Items.Add(moveTo);
            m.Items.Add("Move back to desktop", null, (s, e) => app.MoveToDesktop(path));
            ShowMenu(m);
        }

        void ShowFenceMenu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add("Rename fence...", null, (s, e) => RenamePrompt());
            m.Items.Add(Cfg.Rolled ? "Unroll" : "Roll up", null, (s, e) => ToggleRoll());
            m.Items.Add("Color && transparency...", null, (s, e) => EditLook());
            m.Items.Add("New fence", null, (s, e) => app.PromptNewFence(new Point(Cfg.X + app.Px(30), Cfg.Y + app.Px(30))));
            m.Items.Add("Open fence folder", null, (s, e) => Process.Start("explorer.exe", "\"" + Folder + "\""));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Sort desktop icons into fences", null, (s, e) => app.SortDesktop(true));
            m.Items.Add("Delete fence", null, (s, e) => app.DeleteFence(this));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Exit Corral", null, (s, e) => app.Quit());
            ShowMenu(m);
        }

        void ShowMenu(ContextMenuStrip m)
        {
            menuOpen = true;
            m.Closed += (s, e) => { menuOpen = false; BeginInvoke((Action)(() => m.Dispose())); };
            m.Show(Cursor.Position);
        }

        void RenamePrompt()
        {
            string name = Ui.Prompt("Rename fence", "New name:", Cfg.Name);
            if (name != null && name != Cfg.Name) app.RenameFence(this, name);
        }
    }

    // ------------------------------------------------------------------ small UI helpers

    static class Ui
    {
        public static void Error(string msg) { MessageBox.Show(msg, "Corral", MessageBoxButtons.OK, MessageBoxIcon.Warning); }

        public static string Prompt(string title, string label, string def)
        {
            using (var f = new Form())
            {
                f.Text = title;
                f.Font = SystemFonts.MessageBoxFont;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.MinimizeBox = false; f.MaximizeBox = false; f.TopMost = true;
                f.AutoScaleDimensions = new SizeF(96f, 96f);
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.ClientSize = new Size(320, 108);
                var lbl = new Label { Text = label, Left = 12, Top = 12, AutoSize = true };
                var tb = new TextBox { Left = 12, Top = 36, Width = 296, Text = def };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 152, Top = 72, Width = 75 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 233, Top = 72, Width = 75 };
                f.Controls.AddRange(new Control[] { lbl, tb, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Shown += (s, e) => { tb.SelectAll(); tb.Focus(); };
                if (f.ShowDialog() != DialogResult.OK) return null;
                string v = tb.Text.Trim();
                return v.Length == 0 ? null : v;
            }
        }

        static readonly string[][] Swatches =
        {
            new[] { "Charcoal", "#12141B" }, new[] { "Slate", "#3A4250" }, new[] { "Midnight", "#14213D" },
            new[] { "Ocean", "#0F4C75" }, new[] { "Teal", "#10504F" }, new[] { "Forest", "#1D4A2B" },
            new[] { "Purple", "#3A1D5C" }, new[] { "Plum", "#5C1D4E" }, new[] { "Rose", "#7A2346" },
            new[] { "Crimson", "#6B1A1A" }, new[] { "Amber", "#7A4A10" }, new[] { "Black", "#000000" },
        };

        // Color & transparency dialog. `preview(hex, transparency, applyToAll)` runs on every change.
        public static bool EditAppearance(FenceConfig cfg, Action<string, int, bool> preview)
        {
            string hex = string.IsNullOrEmpty(cfg.ColorHex) ? FenceConfig.DefaultColor : cfg.ColorHex;
            int trans = cfg.Transparency ?? FenceConfig.DefaultTransparency;

            using (var f = new Form())
            {
                f.Text = "Color & transparency - " + cfg.Name;
                f.Font = SystemFonts.MessageBoxFont;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.MinimizeBox = false; f.MaximizeBox = false; f.TopMost = true;
                f.AutoScaleDimensions = new SizeF(96f, 96f);
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.ClientSize = new Size(360, 268);

                var colorLbl = new Label { Text = "Color", Left = 12, Top = 12, AutoSize = true };
                var swatchButtons = new List<Button>();
                var all = new CheckBox { Text = "Apply to all fences", Left = 12, Top = 196, AutoSize = true };
                var transLbl = new Label { Left = 12, Top = 124, AutoSize = true };
                var track = new TrackBar { Left = 6, Top = 144, Width = 348, Minimum = 0, Maximum = 90, TickFrequency = 10, SmallChange = 5, LargeChange = 10, Value = trans };

                Action refresh = () =>
                {
                    transLbl.Text = "Transparency: " + track.Value + "%";
                    foreach (var b in swatchButtons)
                    {
                        bool on = string.Equals((string)b.Tag, hex, StringComparison.OrdinalIgnoreCase);
                        b.FlatAppearance.BorderSize = on ? 3 : 1;
                        b.FlatAppearance.BorderColor = on ? Color.DodgerBlue : Color.Gray;
                    }
                    preview(hex, track.Value, all.Checked);
                };

                for (int i = 0; i < Swatches.Length; i++)
                {
                    var b = new Button
                    {
                        Left = 12 + (i % 6) * 40, Top = 34 + (i / 6) * 40, Width = 34, Height = 34,
                        FlatStyle = FlatStyle.Flat, BackColor = ColorTranslator.FromHtml(Swatches[i][1]), Tag = Swatches[i][1]
                    };
                    new ToolTip().SetToolTip(b, Swatches[i][0]);
                    b.Click += (s, e) => { hex = (string)((Button)s).Tag; refresh(); };
                    swatchButtons.Add(b);
                    f.Controls.Add(b);
                }
                var custom = new Button { Text = "Custom...", Left = 256, Top = 34, Width = 92, Height = 34 };
                custom.Click += (s, e) =>
                {
                    using (var cd = new ColorDialog { FullOpen = true, Color = ColorTranslator.FromHtml(hex) })
                        if (cd.ShowDialog(f) == DialogResult.OK)
                        {
                            hex = "#" + cd.Color.R.ToString("X2") + cd.Color.G.ToString("X2") + cd.Color.B.ToString("X2");
                            refresh();
                        }
                };
                var reset = new Button { Text = "Default", Left = 256, Top = 74, Width = 92, Height = 34 };
                reset.Click += (s, e) => { hex = FenceConfig.DefaultColor; track.Value = FenceConfig.DefaultTransparency; refresh(); };

                track.ValueChanged += (s, e) => refresh();
                all.CheckedChanged += (s, e) => refresh();

                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Left = 192, Top = 228, Width = 75 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Left = 273, Top = 228, Width = 75 };
                f.Controls.AddRange(new Control[] { colorLbl, custom, reset, transLbl, track, all, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                refresh();
                return f.ShowDialog() == DialogResult.OK;
            }
        }

        public static Icon MakeAppIcon()
        {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(Color.FromArgb(235, 30, 34, 44))) g.FillRectangle(b, 2, 4, 28, 24);
                    using (var b = new SolidBrush(Color.FromArgb(255, 110, 170, 255))) g.FillRectangle(b, 2, 4, 28, 6);
                    using (var b = new SolidBrush(Color.White))
                    {
                        g.FillRectangle(b, 6, 14, 6, 5); g.FillRectangle(b, 14, 14, 6, 5); g.FillRectangle(b, 22, 14, 5, 5);
                        g.FillRectangle(b, 6, 21, 6, 5); g.FillRectangle(b, 14, 21, 6, 5);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    // ------------------------------------------------------------------ entry point

    static class Program
    {
        static string Arg(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        [STAThread]
        static int Main(string[] args)
        {
            // Elevated helper: move files on the all-users desktop, then exit.
            string moveList = Arg(args, "--move-list");
            if (moveList != null)
            {
                int n = 0;
                foreach (var line in File.ReadAllLines(moveList))
                {
                    var parts = line.Split('|');
                    if (parts.Length != 2) continue;
                    try { Files.MoveInto(parts[0], parts[1]); n++; } catch { }
                }
                return n;
            }

            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) CorralApp.S = g.DpiX / 96f;

            CorralApp.Root = Arg(args, "--root") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Corral");
            CorralApp.DesktopDir = Arg(args, "--desktop") ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CorralApp.PublicDir = Arg(args, "--public") ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (CorralApp.PublicDir == "none") CorralApp.PublicDir = null;
            CorralApp.ConfigPath = Path.Combine(CorralApp.Root, "corral.json");

            bool created;
            string mutexName = "Corral-" + CorralApp.Root.ToLowerInvariant().GetHashCode().ToString("x");
            using (var mutex = new Mutex(true, mutexName, out created))
            {
                if (!created)
                {
                    MessageBox.Show("Corral is already running. Look for its icon in the system tray.", "Corral");
                    return 0;
                }
                Application.Run(new CorralApp(args.Contains("--sort")));
            }
            return 0;
        }
    }
}
