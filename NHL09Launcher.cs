// NHL 09 launcher: sets resolution / refresh rate / vsync, then starts the game.
//
// The game reads its display presets from sgsm*.cfg entries packed inside preload\fmisc.viv
// (the loose sgsm*.cfg files in the game folder are ignored). Each entry has a fixed-size slot,
// so this rewrites the text in place and never moves other data. nhl2009.exe is not modified.
//
// Six things are corrected only in the running game's memory (see LiveFixes):
//  - Match size: the match camera can be left at the menus' 800x600 instead of the screen's size.
//  - Widescreen: the 3D cameras are hard-coded to 4:3.
//  - Texture filtering: ordinary (linear) filtering is raised to 16x anisotropic.
//  - Controllers: pads missing from the game's 2008 list get a layout where Xbox pads have B as accept.
//  - Salary cap: Dynasty Mode's upper limit and its team minimum can each be turned off.
//  - ReShade: a search repeated for every texture is skipped, which froze matches while loading.
//
// Command line: --play | --apply | --restore   [--mode 3840x2160@60] [--novsync] [--pad xbox|playstation|original] [--aa 0|2|4|8] [--no-af] [--no-cap] [--no-floor] [--game "Z:\NHL 09"]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

class Mode
{
    public int W, H, Hz;
    public static Mode Parse(string s)
    {
        string[] p = s.Split('x', '@');
        int w, h, hz;
        if (p.Length != 3 || !int.TryParse(p[0], out w) || !int.TryParse(p[1], out h) || !int.TryParse(p[2], out hz))
            throw new Exception("Expected a mode like 3840x2160@60, got: " + s);
        return new Mode { W = w, H = h, Hz = hz };
    }
    public bool Is43 { get { return Math.Abs(W * 3 - H * 4) <= 8; } }
    public bool IsWide { get { return W * 2 >= H * 3; } }
    public string Size { get { return W + "x" + H; } }
    public override string ToString() { return Size + "@" + Hz; }
}

static class Display
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields; public int X, Y; public uint Orientation, FixedOutput;
        public short Color, Duplex, YRes, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels; public uint Bpp, W, H, Flags, Hz;
        public uint R1, R2, R3, R4, R5, R6, R7, R8;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string name, int index, ref DEVMODE mode);

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] pathData, ref uint modes, byte[] modeData, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(byte[] request);

    static string DeviceInfo(int type, int size, byte[] path, int idOffset, int textOffset, int textBytes)
    {
        var b = new byte[size];
        BitConverter.GetBytes(type).CopyTo(b, 0); BitConverter.GetBytes(size).CopyTo(b, 4);
        Array.Copy(path, idOffset, b, 8, 12);
        return DisplayConfigGetDeviceInfo(b) == 0 ? Encoding.Unicode.GetString(b, textOffset, textBytes).Split('\0')[0] : "";
    }

    // Real name of the monitor showing the main display. DISPLAY1-style numbers are not tied to
    // one monitor (two can share a number), so this follows the path that is active right now.
    public static string MainMonitor()
    {
        const int PathSize = 72, ModeSize = 64; const uint ActiveOnly = 2;
        uint paths, modes; var names = new List<string>();
        if (GetDisplayConfigBufferSizes(ActiveOnly, out paths, out modes) == 0)
        {
            var p = new byte[paths * PathSize]; var m = new byte[modes * ModeSize];
            if (QueryDisplayConfig(ActiveOnly, ref paths, p, ref modes, m, IntPtr.Zero) == 0)
                for (int i = 0; i < paths; i++)
                    if (DeviceInfo(1, 84, p, i * PathSize, 20, 64) == Screen.PrimaryScreen.DeviceName)
                        names.Add(DeviceInfo(2, 420, p, i * PathSize + 20, 36, 128));
        }
        names.RemoveAll(n => n == "");
        return names.Count > 0 ? string.Join(" + ", names) : "main display";
    }

    // Modes of the primary display, which is the one the game opens on.
    public static List<Mode> Modes()
    {
        var found = new Dictionary<string, Mode>();
        var d = new DEVMODE(); d.Size = (ushort)Marshal.SizeOf(typeof(DEVMODE));
        for (int i = 0; EnumDisplaySettings(null, i, ref d); i++)
        {
            if (d.Bpp != 32 || d.H < 600 || d.Hz < 50 || (d.Flags & 2) != 0) continue; // 2 = interlaced
            var m = new Mode { W = (int)d.W, H = (int)d.H, Hz = (int)d.Hz };
            found[m.ToString()] = m;
        }
        return found.Values.OrderByDescending(m => (long)m.W * m.H).ThenByDescending(m => m.W).ThenByDescending(m => m.Hz).ToList();
    }
}

static class Game
{
    static readonly string[] Presets = { "sgsm0.cfg", "sgsm1.cfg", "sgsm2.cfg", "sgsm3.cfg", "sgsm4.cfg", "sgsmFE.cfg" };

    const string Menus = "sgsmFE.cfg";

    class Entry { public string Name; public int Offset, Size, Slot, SizeField; }

    // Looks next to the launcher, then in the records the installer leaves in Windows, then on the drives
    // themselves, which finds a copied or moved game that Windows has no record of.
    public static string FindFolder()
    {
        string here = AppDomain.CurrentDomain.BaseDirectory;
        return new[] { here, Path.GetDirectoryName(here.TrimEnd('\\')) }.Concat(Records()).FirstOrDefault(IsFolder)
            ?? Search(DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName), 5);
    }
    static List<string> Records()
    {
        var found = new List<string>();
        const string Windows = @"Microsoft\Windows\CurrentVersion\";
        foreach (string software in new[] { @"SOFTWARE\WOW6432Node\", @"SOFTWARE\" })
        {
            Collect(found, software + @"EA Sports\NHL 09", "Install Dir");
            Collect(found, software + Windows + @"App Paths\nhl2009.exe", "");
            Collect(found, software + Windows + @"Uninstall\{4AE5C6C0-37AF-11DD-AE16-0800200C9A66}", "InstallLocation");
        }
        return found;
    }
    static void Collect(List<string> found, string key, string value)
    {
        try
        {
            using (var root = Registry.LocalMachine.OpenSubKey(key))
            {
                if (root == null) return;
                foreach (string sub in new[] { "" }.Concat(root.GetSubKeyNames()))
                    using (var k = root.OpenSubKey(sub))
                    {
                        string path = k == null ? null : k.GetValue(value) as string;
                        if (string.IsNullOrWhiteSpace(path)) continue;
                        path = path.Trim().Trim('"');
                        found.Add(path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(path) : path);
                    }
            }
        }
        catch (Exception) { } // an unreadable record is the same as none
    }
    // Checks folders level by level, down to four deep, and gives up when the time is over.
    static string Search(IEnumerable<string> roots, double seconds)
    {
        var clock = Stopwatch.StartNew();
        var level = roots.ToList();
        for (int depth = 0; depth <= 4; depth++)
        {
            var next = new List<string>();
            foreach (string dir in level)
            {
                if (clock.Elapsed.TotalSeconds > seconds) return null;
                if (IsFolder(dir)) return dir;
                if (depth == 4) continue;
                try
                {
                    foreach (var sub in new DirectoryInfo(dir).GetDirectories())
                        if ((sub.Attributes & (FileAttributes.System | FileAttributes.ReparsePoint)) == 0 && !sub.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                            next.Add(sub.FullName);
                }
                catch (Exception) { } // no access to this folder
            }
            level = next;
        }
        return null;
    }
    public static bool IsFolder(string dir)
    {
        try { return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "nhl2009.exe")) && File.Exists(Archive(dir)); }
        catch (ArgumentException) { return false; } // not a valid path
    }
    static string Archive(string dir) { return Path.Combine(dir, "preload", "fmisc.viv"); }
    static string Backup(string dir) { return Archive(dir) + ".launcher-backup"; }
    public static bool HasBackup(string dir) { return File.Exists(Backup(dir)); }
    public static bool IsRunning() { return Process.GetProcessesByName("nhl2009").Length > 0; }

    static int ReadBE(byte[] d, int p) { return d[p] << 24 | d[p + 1] << 16 | d[p + 2] << 8 | d[p + 3]; }
    static void WriteBE(byte[] d, int p, int v) { d[p] = (byte)(v >> 24); d[p + 1] = (byte)(v >> 16); d[p + 2] = (byte)(v >> 8); d[p + 3] = (byte)v; }

    static List<Entry> ReadIndex(byte[] d)
    {
        if (d.Length < 16 || Encoding.ASCII.GetString(d, 0, 4) != "BIGF") throw new Exception("fmisc.viv is not in the expected format.");
        var all = new List<Entry>();
        int p = 16;
        for (int n = ReadBE(d, 8); n > 0; n--)
        {
            int end = Array.IndexOf(d, (byte)0, p + 8);
            all.Add(new Entry { Offset = ReadBE(d, p), Size = ReadBE(d, p + 4), SizeField = p + 4, Name = Encoding.ASCII.GetString(d, p + 8, end - p - 8) });
            p = end + 1;
        }
        foreach (Entry e in all)
            e.Slot = all.Where(o => o.Offset > e.Offset).Select(o => o.Offset).DefaultIfEmpty(d.Length).Min() - e.Offset;
        var presets = Presets.Select(name => all.FirstOrDefault(e => e.Name == name)).ToList();
        if (presets.Contains(null)) throw new Exception("fmisc.viv does not contain the expected display presets.");
        return presets;
    }

    static void Save(string dir, byte[] data)
    {
        if (IsRunning()) throw new Exception("NHL 09 is already running. Close it first.");
        string tmp = Archive(dir) + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Replace(tmp, Archive(dir), null);
    }

    public static void Apply(string dir, Mode m, bool vsync, int samples)
    {
        byte[] d = File.ReadAllBytes(Archive(dir));
        var presets = ReadIndex(d);
        if (!HasBackup(dir)) File.Copy(Archive(dir), Backup(dir));
        byte[] text = Encoding.ASCII.GetBytes(
            "DeviceWidth " + m.W + "\r\nDeviceHeight " + m.H +
            // The slot is too small for every line. Without a back buffer format the game uses the
            // desktop's, which is this same one, so that line gives way to the anti-aliasing one.
            (samples > 0 ? "\r\nSetMultiSampleType PC_MULTISAMPLE_" + samples + "_SAMPLES" : "\r\nBackBufferFormat PC_X8R8G8B8") + "\r\nDepthBufferFormat PC_DBTYPE_DEPTHSTENCIL_32BIT" +
            "\r\nEnableVsync " + (vsync ? "true" : "false") + "\r\nWindowed false\r\nSetRefreshRate " + m.Hz + "\r\n");
        // The menus always draw at 800x600, so at any other size they fill only the top-left corner.
        // Keep their original preset and change only the ones used in matches.
        CopyPresets(File.ReadAllBytes(Backup(dir)), d, name => name == Menus);
        foreach (Entry e in presets.Where(p => p.Name != Menus))
        {
            if (text.Length > e.Slot) throw new Exception("Settings do not fit in " + e.Name + ".");
            Array.Clear(d, e.Offset, e.Slot);
            Array.Copy(text, 0, d, e.Offset, text.Length);
            WriteBE(d, e.SizeField, text.Length);
        }
        Save(dir, d);
    }

    // Puts back only the display presets, so other mods made to the archive since then survive.
    public static void Restore(string dir)
    {
        if (!HasBackup(dir)) throw new Exception("There is no backup, so the display settings have not been changed by this launcher.");
        byte[] d = File.ReadAllBytes(Archive(dir)), b = File.ReadAllBytes(Backup(dir));
        CopyPresets(b, d, name => true);
        Save(dir, d);
    }

    static void CopyPresets(byte[] b, byte[] d, Func<string, bool> wanted)
    {
        var live = ReadIndex(d); var orig = ReadIndex(b);
        for (int i = 0; i < live.Count; i++)
        {
            if (!wanted(live[i].Name)) continue;
            if (live[i].Slot != orig[i].Slot) throw new Exception("fmisc.viv has been changed by something else. The original is saved as fmisc.viv.launcher-backup.");
            Array.Copy(b, orig[i].Offset, d, live[i].Offset, orig[i].Slot);
            WriteBE(d, live[i].SizeField, orig[i].Size);
        }
    }

    public static void Play(Settings s)
    {
        Apply(s.Folder, s.Mode, s.Vsync, s.Samples);
        Start(s.Folder);
        LiveFixes.Run(s.Mode.IsWide ? (float)s.Mode.W / s.Mode.H : 0, s.Pad, s.Anisotropic, s.NoCap, s.NoFloor);
    }

    static void Start(string dir)
    {
        Process.Start(new ProcessStartInfo(Path.Combine(dir, "nhl2009.exe")) { WorkingDirectory = dir, UseShellExecute = true });
    }
}

static class LiveFixes
{
    // Every perspective camera is set up by one function: (vector, fov, aspect, near, far).
    // A detour at its entry swaps a 4:3 aspect for the screen's and leaves others alone. Some cameras
    // hold 4/3 and others 1.3333, so it accepts 1.328 to 1.338. (The function overwrites eax itself.)
    const int Function = 0x7F5792;
    static readonly byte[] Entry = { 0x55, 0x8B, 0xEC, 0xD9, 0x45, 0x0C }; // push ebp; mov ebp,esp; fld [ebp+0Ch]

    // Last row of the game's controller table: { name "GENERIC", dead zone, layout, button count }, used
    // for every pad the game has no name for. Its layout has the button order of PlayStation pads (square,
    // cross, circle, triangle), so for Xbox pads it is pointed at "Controller (XBOX 360 For Windows)"'s.
    const int GenericLayout = 0xA45890, GenericMap = 0xA44040, Xbox360Map = 0xA44160;
    // A layout is rows of { button, type, game function }. In the menus function 0 is accept and 3 is
    // back. Both layouts have back on the top button (Y, triangle) and 1 on the right one (B, circle);
    // trading those two puts back on the right. Rows are A, B, X, Y and square, cross, circle, triangle.
    static int FunctionOf(int map, int row) { return map + row * 12 + 8; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr h, IntPtr at, byte[] data, IntPtr size, out IntPtr done);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr h, IntPtr at, byte[] data, IntPtr size, out IntPtr done);
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr at, IntPtr size, int type, int protect);
    [DllImport("kernel32.dll")] static extern bool VirtualProtectEx(IntPtr h, IntPtr at, IntPtr size, int protect, out int old);
    [DllImport("kernel32.dll")] static extern bool FlushInstructionCache(IntPtr h, IntPtr at, IntPtr size);
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr h);

    public static byte[] Detour(int address, float aspect)
    {
        var c = new List<byte> {
            0x8B, 0x44, 0x24, 0x0C,         // mov eax, [esp+0Ch]     aspect
            0x2D, 0x00, 0x00, 0xAA, 0x3F,   // sub eax, 3FAA0000h     1.328
            0x3D, 0x00, 0x40, 0x01, 0x00,   // cmp eax, 14000h        up to 1.338
            0x77, 0x08,                     // ja  +8
            0xC7, 0x44, 0x24, 0x0C };       // mov [esp+0Ch], new aspect
        c.AddRange(BitConverter.GetBytes(aspect));
        c.AddRange(Entry);
        c.AddRange(Jump(address + c.Count, Function + Entry.Length));
        return c.ToArray();
    }
    public static byte[] Jump(int from, int to) { return new byte[] { 0xE9 }.Concat(BitConverter.GetBytes(to - from - 5)).ToArray(); }

    // The controller fix has to be in before the game looks for controllers, so it goes in as soon as
    // the process exists. The camera fix waits for the window, when the game's code is fully loaded.
    public static void Run(float aspect, string pad, bool anisotropic, bool noCap, bool noFloor)
    {
        bool padDone = pad == "original";
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 60)
        {
            foreach (Process p in Process.GetProcessesByName("nhl2009"))
                using (p)
                {
                    if (!padDone) padDone = PatchPad(p.Id, pad == "xbox");
                    if (p.MainWindowHandle == IntPtr.Zero) continue;
                    bool limitsDone = PatchCode(p.Id, aspect, anisotropic, noCap, noFloor);
                    if (!padDone) throw new Exception("The controller button layout could not be turned on, so the buttons will be the game's own.");
                    if (!limitsDone) throw new Exception("A salary limit could not be turned off, so Dynasty Mode will still use it.");
                    return;
                }
            System.Threading.Thread.Sleep(5);
        }
        throw new Exception("The game's window did not appear, so the launcher's picture and controller fixes are not on.");
    }

    static bool PatchPad(int pid, bool xbox)
    {
        IntPtr h = OpenProcess(0x0438, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            // Both layouts are corrected either way: a PlayStation pad can reach the game as an Xbox 360 one.
            return Swap(h, FunctionOf(Xbox360Map, 1), 1, 3) && Swap(h, FunctionOf(Xbox360Map, 3), 3, 1)
                && Swap(h, FunctionOf(GenericMap, 2), 1, 3) && Swap(h, FunctionOf(GenericMap, 3), 3, 1)
                && (!xbox || Swap(h, GenericLayout, GenericMap, Xbox360Map));
        }
        finally { CloseHandle(h); }
    }
    // Replaces a number only if it is the expected one (or was already replaced).
    static bool Swap(IntPtr h, int address, int expected, int value)
    {
        IntPtr n, at = new IntPtr(address), four = new IntPtr(4); var now = new byte[4];
        if (!ReadProcessMemory(h, at, now, four, out n)) return false;
        int found = BitConverter.ToInt32(now, 0);
        return found == value || found == expected && WriteProcessMemory(h, at, BitConverter.GetBytes(value), four, out n);
    }

    // The engine's calls to IDirect3DDevice9::SetSamplerState, each "call [reg+114h]" (6 bytes).
    static readonly int[] SamplerCalls = { 0x7F1103, 0x7F1115, 0x7F1127, 0x800448, 0x800668, 0x800B77, 0x800B8F, 0x800BA7, 0x800BBF, 0x800BD7, 0x800BEF, 0x800C07 };

    // Stands in for those calls: (device, sampler, state, value). Linear minification becomes
    // anisotropic at 16x; everything else, including point filtering, goes through unchanged.
    static readonly byte[] SamplerHook = {
        0x8B, 0x44, 0x24, 0x0C,                         // mov eax, [esp+0Ch]        state
        0x83, 0xF8, 0x06,  0x75, 0x28,                  // cmp eax, MINFILTER; jne notMin
        0x83, 0x7C, 0x24, 0x10, 0x02,  0x75, 0x2E,      // cmp [value], LINEAR; jne go
        0x6A, 0x10,  0x6A, 0x0A,                        // push 16; push MAXANISOTROPY
        0xFF, 0x74, 0x24, 0x10,  0xFF, 0x74, 0x24, 0x10,// push sampler; push device
        0x8B, 0x04, 0x24,  0x8B, 0x00,                  // eax = device vtable
        0xFF, 0x90, 0x14, 0x01, 0x00, 0x00,             // call SetSamplerState
        0xC7, 0x44, 0x24, 0x10, 0x03, 0x00, 0x00, 0x00, // value = ANISOTROPIC
        0xEB, 0x0D,                                     // jmp go
        0x83, 0xF8, 0x0A,  0x75, 0x08,                  // notMin: cmp eax, MAXANISOTROPY; jne go
        0xC7, 0x44, 0x24, 0x10, 0x10, 0x00, 0x00, 0x00, // value = 16
        0x8B, 0x44, 0x24, 0x04,  0x8B, 0x00,            // go: eax = device vtable
        0xFF, 0xA0, 0x14, 0x01, 0x00, 0x00 };           // jmp SetSamplerState

    // The match camera asks ViewportSize for its area, which answers from DrawWidth/DrawHeight. The
    // game can leave those at the menus' 800x600, which puts a small picture in the corner of a larger
    // screen. This stands in for that call and first copies in the real screen size.
    const int ViewportCall = 0x71CD9C, ViewportSize = 0x548D00;
    const int ScreenWidth = 0xA98010, ScreenHeight = 0xA98014, DrawWidth = 0xA58864, DrawHeight = 0xA58868;

    static byte[] SizeHook(int address)
    {
        var c = new List<byte>();
        foreach (int[] copy in new[] { new[] { ScreenWidth, DrawWidth }, new[] { ScreenHeight, DrawHeight } })
        {
            c.Add(0xA1); c.AddRange(BitConverter.GetBytes(copy[0])); // mov eax, [from]
            c.Add(0xA3); c.AddRange(BitConverter.GetBytes(copy[1])); // mov [to], eax
        }
        c.AddRange(Jump(address + c.Count, ViewportSize));
        return c.ToArray();
    }
    static byte[] Call(int from, int to) { byte[] c = Jump(from, to); c[0] = 0xE8; return c; } // same encoding as a jump

    static byte[] Read(IntPtr h, int address, int size)
    {
        IntPtr n; var data = new byte[size];
        return ReadProcessMemory(h, new IntPtr(address), data, new IntPtr(size), out n) ? data : new byte[size];
    }

    // Dynasty Mode's salary cap: { address, the game's code, its replacement }. Only the upper limit goes;
    // the limits for one player stay, and the team minimum has its own switch. Computer teams still plan their signings with
    // the normal cap (that code, at 0x653ABD, is left alone), so they do not run up huge payrolls.
    static readonly string[][] CapCode = {
        new[] { "5EF0A0", "E8 DB 8F EC FF 8B C8 E8 34 90 EC FF 8B 40 34 C3", "B8 60 43 99 3B C3" }, // the cap the menus show and check: $999.9M
        new[] { "6297C7", "0F 9E C0", "B0 01 90" },                 // signing a player: always affordable
        new[] { "62A74E", "3B 4E 34 7F 02 B3 01", "3B 4E 34 90 90" }, // is the team within the cap
        new[] { "641795", "3B C7 7E 0A", "3B C7 EB" },              // roster check
        new[] { "644F55", "3B C6 7E 0A", "3B C6 EB" },              // roster check
        new[] { "6362B6", "8B 40 34 3B C8 8B 4C 24", "8B 40 34 EB 2D" }, // trades: skip to "accepted"
        new[] { "65FDFA", "3B 44 24 20 0F 8E 66 02 00 00", "3B 44 24 20 90 E9" } }; // no dropping players to get under the cap

    // The same for the least a team must spend.
    static readonly string[][] FloorCode = {
        new[] { "5EF0B0", "E8 CB 8F EC FF 8B C8 E8 24 90 EC FF 8B 40 38 C3", "33 C0 C3" }, // the minimum the menus show and check: $0
        new[] { "62A74A", "3B C8 7C 07 3B 4E 34", "3B C8 90 90" },    // is the team within the limits
        new[] { "633225", "3B C7 7D 18", "3B C7 EB" },              // releasing a player or sending one down
        new[] { "636215", "3B 48 38 0F 8D 98 00 00 00", "3B 48 38 90 E9" }, // trades
        new[] { "64177D", "3B C3 7D 0A", "3B C3 EB" },              // roster check
        new[] { "644F3D", "3B C7 7D 0A", "3B C7 EB" },              // roster check
        new[] { "65FCFD", "3B C3 89 54 24 10 0F 8D EB 00 00 00", "3B C3 89 54 24 10 90 E9" } }; // no signing players just to reach the minimum

    // The game's texture code asks d3d9.dll for "DebugSetMute", which only matters to developers. Windows'
    // own file has it, so it asks once. ReShade's does not, and then it searches again for every texture,
    // which makes a match look frozen while it loads. This skips the search; the code allows for "not found".
    static readonly string[] MuteSearch = { "86CCB8", "A3 20 CD AB 00 75 63 83 3D 24 CD AB 00 00 75 5A", "A3 20 CD AB 00 EB" };

    static bool Matches(IntPtr h, string[] c) { byte[] old = Hex(c[1]); return Read(h, Convert.ToInt32(c[0], 16), old.Length).SequenceEqual(old); }
    static byte[] Hex(string s) { return s.Split(' ').Select(b => Convert.ToByte(b, 16)).ToArray(); }

    // False if a salary limit was meant to be turned off but could not be.
    static bool PatchCode(int pid, float aspect, bool anisotropic, bool noCap, bool noFloor)
    {
        const string Failed = "The launcher's picture fixes could not be turned on. ";
        IntPtr h = OpenProcess(0x0C38, false, pid); // query, suspend, and memory operation/read/write
        if (h == IntPtr.Zero) throw new Exception(Failed + "Windows refused access to the game (error " + Marshal.GetLastWin32Error() + ").");
        try
        {
            // Check everything first, so an unexpected game version is left completely alone.
            bool known = aspect == 0 || Read(h, Function, Entry.Length).SequenceEqual(Entry);
            known &= Read(h, ViewportCall, 5).SequenceEqual(Call(ViewportCall, ViewportSize));
            if (anisotropic)
                foreach (int call in SamplerCalls)
                {
                    byte[] c = Read(h, call, 6);
                    known &= c[0] == 0xFF && c[1] >= 0x90 && c[1] <= 0x97 && BitConverter.ToInt32(c, 2) == 0x114;
                }
            if (!known) throw new Exception(Failed + "This version of the game is different from the one supported.");

            bool cap = noCap && CapCode.All(c => Matches(h, c)), floor = noFloor && FloorCode.All(c => Matches(h, c)), mute = Matches(h, MuteSearch);

            IntPtr n, cave = VirtualAllocEx(h, IntPtr.Zero, new IntPtr(4096), 0x3000, 0x40);
            if (cave == IntPtr.Zero) throw new Exception(Failed);
            int camera = cave.ToInt32(), sampler = camera + 256, size = camera + 384;
            byte[] code = new byte[512];
            Detour(camera, aspect).CopyTo(code, 0);
            SamplerHook.CopyTo(code, 256);
            SizeHook(size).CopyTo(code, 384);
            if (!WriteProcessMemory(h, cave, code, new IntPtr(code.Length), out n)) throw new Exception(Failed);

            var nop = new byte[] { 0x90 };
            NtSuspendProcess(h);
            try
            {
                bool ok = aspect == 0 || WriteCode(h, Function, Jump(Function, camera).Concat(nop).ToArray());
                ok &= WriteCode(h, ViewportCall, Call(ViewportCall, size));
                if (anisotropic)
                    foreach (int call in SamplerCalls)
                        ok &= WriteCode(h, call, Call(call, sampler).Concat(nop).ToArray());
                if (mute) ok &= WriteCode(h, Convert.ToInt32(MuteSearch[0], 16), Hex(MuteSearch[2]));
                if (!ok) throw new Exception(Failed);
                if (cap)foreach (string[] c in CapCode) cap &= WriteCode(h, Convert.ToInt32(c[0], 16), Hex(c[2]));
                if (floor) foreach (string[] c in FloorCode) floor &= WriteCode(h, Convert.ToInt32(c[0], 16), Hex(c[2]));
            }
            finally { NtResumeProcess(h); }
            return (cap || !noCap) && (floor || !noFloor);
        }
        finally { CloseHandle(h); }
    }

    static bool WriteCode(IntPtr h, int address, byte[] code)
    {
        int old, ignored; IntPtr n, at = new IntPtr(address), len = new IntPtr(code.Length);
        if (!VirtualProtectEx(h, at, len, 0x40, out old)) return false;
        bool ok = WriteProcessMemory(h, at, code, len, out n);
        VirtualProtectEx(h, at, len, old, out ignored);
        FlushInstructionCache(h, at, len);
        return ok;
    }
}
class Settings
{
    static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NHL09Launcher.ini");
    public string Folder; public Mode Mode; public bool Vsync = true, Anisotropic = true, NoCap, NoFloor; public string Pad = "xbox"; // or playstation, original
    public int Samples = 4; // anti-aliasing: 0, 2, 4 or 8

    public static int ParseSamples(string v) { return v == "0" ? 0 : v == "2" ? 2 : v == "8" ? 8 : 4; }
    public static string ParsePad(string v) { return v == "playstation" || v == "original" ? v : "xbox"; }
    public static Settings Load()
    {
        var s = new Settings();
        if (File.Exists(FilePath))
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('='); if (eq < 0) continue;
                string v = line.Substring(eq + 1);
                switch (line.Substring(0, eq))
                {
                    case "folder": s.Folder = v; break;
                    case "mode": try { s.Mode = Mode.Parse(v); } catch { } break;
                    case "vsync": s.Vsync = v != "false"; break;
                    case "aa": s.Samples = ParseSamples(v); break;
                    case "af": s.Anisotropic = v != "false"; break;
                    case "nocap": s.NoCap = v == "true"; break;
                    case "nofloor": s.NoFloor = v == "true"; break;
                    case "xboxpad": if (v == "false") s.Pad = "original"; break; // written by earlier versions
                    case "pad": s.Pad = ParsePad(v); break;
                }
            }
        if (s.Folder == null || !Game.IsFolder(s.Folder)) s.Folder = Game.FindFolder();
        var modes = Display.Modes();
        if (s.Mode == null || !modes.Any(m => m.ToString() == s.Mode.ToString()))
        {
            // Default: the desktop resolution at its highest refresh rate.
            Rectangle desk = Screen.PrimaryScreen.Bounds;
            s.Mode = modes.FirstOrDefault(m => m.W == desk.Width && m.H == desk.Height) ?? modes.FirstOrDefault();
        }
        return s;
    }
    public void Save()
    {
        File.WriteAllLines(FilePath, new[] { "folder=" + Folder, "mode=" + Mode, "vsync=" + (Vsync ? "true" : "false"), "pad=" + Pad, "aa=" + Samples, "af=" + (Anisotropic ? "true" : "false"), "nocap=" + (NoCap ? "true" : "false"), "nofloor=" + (NoFloor ? "true" : "false") });
    }
}

// The look: the ice, and the match scoreboard's navy bar with teal score cells. Everything is drawn here.
// The only picture used is the game's icon, read from the player's own game folder.
static class Theme
{
    public const int Width = 760, Height = 610, Header = 176;
    public static float K = Scale(); // size of one design pixel on this screen
    public static readonly Color Top = Color.FromArgb(14, 52, 150), Bottom = Color.FromArgb(5, 16, 52), Navy = Color.FromArgb(9, 27, 74),
        Line = Color.FromArgb(82, 116, 190), Soft = Color.FromArgb(178, 202, 242), Red = Color.FromArgb(208, 24, 38), Ink = Color.FromArgb(4, 22, 34),
        TealLight = Color.FromArgb(178, 226, 224), Teal = Color.FromArgb(74, 154, 156), Kick = Color.FromArgb(246, 198, 32);

    static float Scale()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero))
            return Math.Min(g.DpiX / 96, (Screen.PrimaryScreen.WorkingArea.Height - 48) / (float)Height);
    }
    public static int S(float v) { return (int)Math.Round(v * K); }
    public static Font Text(float size, FontStyle style = FontStyle.Regular) { return new Font("Segoe UI", size * K, style, GraphicsUnit.Pixel); }
    static Font Board(float size, string family = "Arial") { return new Font(family, size, FontStyle.Bold, GraphicsUnit.Pixel); }

    public static void Cell(Graphics g, Rectangle r)
    {
        using (var b = new LinearGradientBrush(new Rectangle(r.X, r.Y - 1, r.Width, r.Height + 2), TealLight, Teal, 90f)) g.FillRectangle(b, r);
    }
    public static void Focus(Graphics g, Rectangle r)
    {
        using (var p = new Pen(Kick, S(2))) g.DrawRectangle(p, S(1), S(1), r.Width - S(2), r.Height - S(2));
    }

    // A point on the ice (x across, z away from the viewer) as seen from the stands.
    static PointF Ice(double x, double z) { return new PointF((float)(380 + x * 380 / z), (float)(-60 + 236 / z)); }
    static void Stripe(Graphics g, Color c, double near, double far)
    {
        using (var b = new SolidBrush(c)) g.FillPolygon(b, new[] { Ice(-6, near), Ice(6, near), Ice(6, far), Ice(-6, far) });
    }
    static PointF[] Ring(double x, double z, double r)
    {
        return Enumerable.Range(0, 90).Select(i => Ice(x + r * Math.Cos(i * Math.PI / 45), z + r * Math.Sin(i * Math.PI / 45))).ToArray();
    }

    public static Bitmap Background()
    {
        var bmp = new Bitmap(S(Width), S(Height));
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(K, K);
            var body = new Rectangle(0, Header - 2, Width + 2, Height - Header + 4);
            using (var b = new LinearGradientBrush(body, Top, Bottom, 90f)) g.FillRectangle(b, body);

            var ice = new Rectangle(0, 0, Width + 2, Header);
            g.SetClip(ice);
            using (var b = new LinearGradientBrush(new Rectangle(0, -1, Width, Header + 2), Color.FromArgb(188, 206, 222), Color.FromArgb(244, 249, 252), 90f)) g.FillRectangle(b, ice);
            foreach (int x in new[] { 120, 420, 690 }) // arena lights reflected in the ice
                using (var p = new GraphicsPath())
                {
                    p.AddEllipse(x - 120, -50, 240, 210);
                    using (var b = new PathGradientBrush(p) { CenterColor = Color.FromArgb(150, Color.White), SurroundColors = new[] { Color.FromArgb(0, Color.White) } }) g.FillPath(b, p);
                }
            Color red = Color.FromArgb(205, 196, 30, 44), blue = Color.FromArgb(205, 34, 74, 168);
            Stripe(g, blue, 1.12, 1.20);
            Stripe(g, red, 1.70, 1.80);
            using (var white = new SolidBrush(Color.FromArgb(210, 240, 246, 250))) // the center line is checkered
                for (double x = -3; x < 3; x += 0.16) g.FillPolygon(white, new[] { Ice(x, 1.735), Ice(x + 0.08, 1.735), Ice(x + 0.08, 1.765), Ice(x, 1.765) });
            using (var p = new GraphicsPath(FillMode.Alternate))
            using (var b = new SolidBrush(blue))
            {
                p.AddPolygon(Ring(0.80, 1.75, 0.43)); p.AddPolygon(Ring(0.80, 1.75, 0.40)); g.FillPath(b, p);
                g.FillPolygon(b, Ring(0.80, 1.75, 0.035));
            }
            var random = new Random(9); // skate marks, the same every time
            for (int i = 0; i < 130; i++)
            {
                double x = random.NextDouble() * 5 - 2.5, z = 1 + random.NextDouble() * 2.6, dx = random.NextDouble() * 0.5 - 0.25, dz = random.NextDouble() * 0.3 - 0.15, bend = random.NextDouble() * 0.1;
                using (var p = new Pen(i % 3 == 0 ? Color.FromArgb(70, 120, 150, 180) : Color.FromArgb(150, Color.White), 0.9f))
                    g.DrawCurve(p, new[] { Ice(x, z), Ice(x + dx / 2 + bend, z + dz / 2), Ice(x + dx, z + dz) });
            }
            Puck(g, 590, 132, 28);
            g.ResetClip();
            using (var b = new SolidBrush(Kick)) g.FillRectangle(b, 0, Header, Width + 2, 5); // the boards' yellow kickplate
        }
        return bmp;
    }

    public static void Puck(Graphics g, float x, float y, float w)
    {
        float h = w * 0.46f, t = w * 0.2f;
        using (var shade = new SolidBrush(Color.FromArgb(60, 20, 40, 70))) g.FillEllipse(shade, x - w * 0.12f, y + t * 1.3f, w * 1.3f, h);
        using (var side = new SolidBrush(Color.FromArgb(12, 13, 16))) { g.FillEllipse(side, x, y + t, w, h); g.FillRectangle(side, x, y + h / 2, w, t); }
        using (var top = new SolidBrush(Color.FromArgb(58, 61, 68))) g.FillEllipse(top, x, y, w, h);
    }

    // The match scoreboard, with the chosen picture in place of the teams and score.
    public static void Scoreboard(Graphics g, string height, string rate, string shape)
    {
        var state = g.Save();
        g.ScaleTransform(K, K); g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        const int y = 40, h = 92, cell = 92, clock = 208, right = 424;
        using (var bar = new GraphicsPath())
        {
            bar.AddLine(-6, y, right - 40, y); bar.AddBezier(right - 40, y, right - 8, y, right, y + 24, right, y + h / 2);
            bar.AddBezier(right, y + h / 2, right, y + h - 24, right - 8, y + h, right - 40, y + h); bar.AddLine(right - 40, y + h, -6, y + h); bar.CloseFigure();
            using (var b = new LinearGradientBrush(new Rectangle(0, y - 1, right, h + 2), Color.FromArgb(246, 44, 66, 112), Color.FromArgb(246, 15, 30, 68), 90f)) g.FillPath(b, bar);
            Cell(g, new Rectangle(cell, y, clock - cell, h / 2)); Cell(g, new Rectangle(cell, y + h / 2, clock - cell, h / 2));
            using (var white = new Pen(Color.White, 4))
            {
                g.DrawLine(white, cell, y, cell, y + h); g.DrawLine(white, clock, y, clock, y + h); g.DrawLine(white, cell, y + h / 2, clock, y + h / 2);
                g.DrawPath(white, bar);
            }
        }
        using (var middle = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        using (var end = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
        using (Font team = Board(24), score = Board(27), name = Board(38, "Arial Black"), period = Board(16))
        using (var ink = new SolidBrush(Ink)) using (var red = new SolidBrush(Color.FromArgb(255, 72, 80)))
        {
            g.DrawString("RES", team, Brushes.White, new RectangleF(0, y + 2, cell - 6, h / 2), end);
            g.DrawString("HZ", team, Brushes.White, new RectangleF(0, y + h / 2 + 1, cell - 6, h / 2), end);
            g.DrawString(height, score, ink, new RectangleF(cell, y + 2, clock - cell, h / 2), middle);
            g.DrawString(rate, score, ink, new RectangleF(cell, y + h / 2 + 1, clock - cell, h / 2), middle);
            using (var tight = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
            {
                float a = g.MeasureString("NHL", name, 400, tight).Width, b = g.MeasureString("09", name, 400, tight).Width, x = clock + (right - 6 - clock - a - b - 10) / 2;
                g.DrawString("NHL", name, Brushes.White, x, y + 6, tight); g.DrawString("09", name, red, x + a + 10, y + 6, tight);
            }
            g.DrawString(shape, period, Brushes.White, new RectangleF(clock, y + 60, right - 6 - clock, 24), middle);
        }
        g.Restore(state);
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
    public static void TitleBar(IntPtr h)
    {
        try
        {
            int dark = 1, color = ColorTranslator.ToWin32(Navy);
            DwmSetWindowAttribute(h, 20, ref dark, 4); DwmSetWindowAttribute(h, 35, ref color, 4); // Windows 10, Windows 11; ignored elsewhere
        }
        catch (Exception) { }
    }
}

// One choice in a row of choices. The chosen one looks like a score cell.
class Choice : RadioButton
{
    bool hover;
    public Choice() { Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var r = ClientRectangle;
        if (Checked) Theme.Cell(e.Graphics, r);
        else using (var b = new SolidBrush(hover ? Color.FromArgb(24, 52, 122) : Theme.Navy)) e.Graphics.FillRectangle(b, r);
        using (var p = new Pen(Theme.Line)) e.Graphics.DrawRectangle(p, 0, 0, r.Width - 1, r.Height - 1);
        TextRenderer.DrawText(e.Graphics, Text, Font, r, Checked ? Theme.Ink : Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues) Theme.Focus(e.Graphics, r);
    }
}

// An on/off switch with a puck for a handle.
class Switch : CheckBox
{
    public Switch() { Cursor = Cursors.Hand; BackColor = Color.Transparent; }
    protected override void OnPaint(PaintEventArgs e)
    {
        OnPaintBackground(e);
        Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        int w = Theme.S(48), h = Theme.S(22), y = (Height - h) / 2;
        using (var track = new GraphicsPath())
        {
            track.AddArc(1, y, h, h, 90, 180); track.AddArc(w - h - 1, y, h, h, 270, 180); track.CloseFigure();
            using (var b = new LinearGradientBrush(new Rectangle(0, y - 1, w, h + 2), Checked ? Theme.TealLight : Color.FromArgb(40, 62, 116), Checked ? Theme.Teal : Color.FromArgb(28, 46, 94), 90f)) g.FillPath(b, track);
            using (var p = new Pen(Checked ? Color.White : Theme.Line, Theme.S(1))) g.DrawPath(p, track);
        }
        float puck = Theme.S(20);
        Theme.Puck(g, Checked ? w - puck - Theme.S(5) : Theme.S(5), y + h / 2f - puck * 0.33f, puck);
        var text = new Rectangle(w + Theme.S(10), 0, Width - w - Theme.S(10), Height);
        TextRenderer.DrawText(g, Text, Font, text, Checked ? Color.White : Theme.Soft, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        if (Focused && ShowFocusCues) Theme.Focus(g, ClientRectangle);
    }
}

class Dropdown : ComboBox
{
    public Dropdown()
    {
        DropDownStyle = ComboBoxStyle.DropDownList; DrawMode = DrawMode.OwnerDrawFixed; FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand;
        BackColor = Theme.Navy; ForeColor = Color.White; ItemHeight = Theme.S(30);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; var r = ClientRectangle;
        using (var b = new SolidBrush(Theme.Navy)) g.FillRectangle(b, r);
        using (var p = new Pen(Theme.Line)) g.DrawRectangle(p, 0, 0, r.Width - 1, r.Height - 1);
        TextRenderer.DrawText(g, SelectedItem as string, Font, new Rectangle(Theme.S(10), 0, r.Width - Theme.S(34), r.Height), Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float x = r.Width - Theme.S(22), y = r.Height / 2f - Theme.S(2);
        using (var p = new Pen(Theme.TealLight, Theme.S(2))) g.DrawLines(p, new[] { new PointF(x, y), new PointF(x + Theme.S(5), y + Theme.S(5)), new PointF(x + Theme.S(10), y) });
        if (Focused && ShowFocusCues) Theme.Focus(g, r);
    }
    protected override void OnSelectedIndexChanged(EventArgs e) { Invalidate(); base.OnSelectedIndexChanged(e); }
    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool on = (e.State & DrawItemState.Selected) != 0;
        if (on) Theme.Cell(e.Graphics, e.Bounds); else using (var b = new SolidBrush(Theme.Navy)) e.Graphics.FillRectangle(b, e.Bounds);
        var text = new Rectangle(e.Bounds.X + Theme.S(10), e.Bounds.Y, e.Bounds.Width - Theme.S(10), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, (string)Items[e.Index], Font, text, on ? Theme.Ink : Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
    }
}

class PushButton : Button
{
    readonly bool main; bool hover, down;
    public PushButton(bool main) { this.main = main; Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var r = ClientRectangle; Color fill = main ? Theme.Red : Theme.Navy;
        if (down) fill = ControlPaint.Dark(fill, 0.05f); else if (hover) fill = main ? Color.FromArgb(232, 40, 54) : Color.FromArgb(24, 52, 122);
        using (var b = new SolidBrush(fill)) e.Graphics.FillRectangle(b, r);
        using (var p = new Pen(main ? Color.White : Theme.Line, main ? Theme.S(2) : 1) { Alignment = PenAlignment.Inset }) e.Graphics.DrawRectangle(p, 0, 0, r.Width - 1, r.Height - 1);
        TextRenderer.DrawText(e.Graphics, Text, Font, r, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues) Theme.Focus(e.Graphics, r);
    }
}

class MainForm : Form
{
    readonly Settings s = Settings.Load();
    readonly List<Mode> modes = Display.Modes();
    readonly Choice wide = new Choice { Text = "Widescreen" }, classic = new Choice { Text = "4:3" };
    readonly Choice[] aa = new[] { "Off", "2x", "4x", "8x" }.Select(t => new Choice { Text = t }).ToArray();
    readonly Dropdown size = new Dropdown { AccessibleName = "Resolution" }, rate = new Dropdown { AccessibleName = "Refresh rate" };
    readonly Switch vsync = new Switch { Text = "VSync (caps frame rate at refresh rate)" };
    readonly Switch af = new Switch { Text = "Sharper textures at an angle (16x)" };
    readonly Switch cap = new Switch { Text = "No salary cap (Dynasty Mode)" }, floor = new Switch { Text = "No salary minimum (Dynasty Mode)" };
    readonly Choice[] pad = new[] { "Xbox", "PlayStation", "Original" }.Select(t => new Choice { Text = t }).ToArray();
    readonly Label folder = new Label { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft }, note = new Label();
    readonly ToolTip tips = new ToolTip();
    Bitmap badge;

    public MainForm()
    {
        Text = "NHL 09 Launcher"; Font = Theme.Text(15); AutoScaleMode = AutoScaleMode.None; ClientSize = new Size(Theme.S(Theme.Width), Theme.S(Theme.Height));
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true; BackColor = Theme.Bottom; ForeColor = Color.White; BackgroundImageLayout = ImageLayout.None; BackgroundImage = Theme.Background();

        Caption("Picture", 32, 196); Row("Picture", 32, 218, 332, 36, wide, classic);
        Caption("Resolution", 32, 268); Add(size, 32, 290, 206, 36);
        Caption("Refresh rate", 250, 268); Add(rate, 250, 290, 114, 36);
        Caption("Monitor: " + Display.MainMonitor(), 32, 330); Add(cap, 32, 349, 332, 26); Add(floor, 32, 375, 332, 26);
        Caption("Anti-aliasing", 396, 196); Row("Anti-aliasing", 396, 218, 332, 36, aa);
        Add(af, 396, 262, 332, 28); Add(vsync, 396, 292, 332, 28); Caption("Controller buttons", 396, 330); Row("Controller buttons", 396, 352, 332, 36, pad);
        note.ForeColor = Theme.Soft; note.Font = Theme.Text(14); Add(note, 32, 402, 696, 46);
        Add(folder, 32, 460, 580, 30); Add(Button("Browse", false, Browse), 628, 460, 100, 30);
        var play = Button("PLAY", true, () => { Commit(); Hide(); try { Game.Play(s); } catch { Show(); throw; } Close(); });
        play.Font = Theme.Text(23, FontStyle.Bold); Add(play, 32, 504, 472, 52); AcceptButton = play;
        Add(Button("Restore original settings", false, () => { NeedFolder(); Game.Restore(s.Folder); Info("Original display settings restored."); }), 520, 504, 208, 52);
        Link("ReShade: extra visual effects", "https://reshade.me/", 32, 332);
        Link("Splinterice: arenas, ice, jerseys and rosters", "https://splinterice.com/files/category/57-ea-nhl-09/", 396, 332);

        aa[s.Samples == 0 ? 0 : s.Samples == 2 ? 1 : s.Samples == 8 ? 3 : 2].Checked = true;
        af.Checked = s.Anisotropic; cap.Checked = s.NoCap; floor.Checked = s.NoFloor; pad[s.Pad == "xbox" ? 0 : s.Pad == "playstation" ? 1 : 2].Checked = true;
        wide.Checked = s.Mode == null || !s.Mode.Is43; classic.Checked = !wide.Checked;
        FillSizes();
        wide.CheckedChanged += delegate { FillSizes(); };
        size.SelectedIndexChanged += delegate { FillRates(); };
        rate.SelectedIndexChanged += delegate { ShowNote(); };
        vsync.CheckedChanged += delegate { ShowNote(); }; foreach (var a in aa.Concat(pad)) a.CheckedChanged += delegate { ShowNote(); };
        vsync.Checked = s.Vsync;
        if (s.Mode != null) { size.SelectedItem = s.Mode.Size; rate.SelectedItem = s.Mode.Hz + " Hz"; }
        ShowFolder(); ShowNote(); ActiveControl = play;
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.TitleBar(Handle); }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        bool chosen = size.SelectedItem != null && rate.SelectedItem != null; Mode m = chosen ? Selected() : null;
        Theme.Scoreboard(e.Graphics, chosen ? m.H + "p" : "-", chosen ? m.Hz.ToString() : "-", classic.Checked ? "4:3" : "WIDESCREEN");
        if (badge != null) e.Graphics.DrawImage(badge, Theme.S(664), Theme.S(18), Theme.S(72), Theme.S(72));
    }

    void Add(Control c, int x, int y, int w, int h)
    {
        c.SetBounds(Theme.S(x), Theme.S(y), Theme.S(w), Theme.S(h));
        if (c is Label) c.BackColor = Color.Transparent;
        Controls.Add(c);
    }
    // Opens the page in the player's own browser. Nothing is downloaded or installed by the launcher.
    void Link(string text, string url, int x, int w)
    {
        var l = new LinkLabel { Text = text, LinkColor = Theme.TealLight, ActiveLinkColor = Color.White, Font = Theme.Text(14), LinkBehavior = LinkBehavior.AlwaysUnderline, TextAlign = ContentAlignment.MiddleLeft };
        l.LinkClicked += delegate { try { Process.Start(url); } catch (Exception) { Info("Your browser could not be opened. The address is " + url); } };
        tips.SetToolTip(l, url); Add(l, x, 570, w, 24);
    }
    void Caption(string text, int x, int y) { Add(new Label { Text = text, ForeColor = Theme.Soft, Font = Theme.Text(14), AutoEllipsis = true }, x, y, x == 250 ? 114 : text.StartsWith("Monitor") ? 332 : 206, 20); }
    void Row(string name, int x, int y, int w, int h, params Choice[] choices)
    {
        var row = new Panel { AccessibleName = name }; Add(row, x, y, w, h);
        for (int i = 0; i < choices.Length; i++)
        {
            int left = row.Width * i / choices.Length;
            choices[i].SetBounds(left, 0, row.Width * (i + 1) / choices.Length - left, row.Height); row.Controls.Add(choices[i]);
        }
    }
    Button Button(string text, bool main, Action act)
    {
        var b = new PushButton(main) { Text = text };
        b.Click += delegate { try { act(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); } };
        return b;
    }
    void Info(string t) { MessageBox.Show(this, t, Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }
    // Starts on the size that matches the desktop's height, so 1440p stays 1440p in either shape.
    void FillSizes()
    {
        var fit = modes.Where(m => classic.Checked ? m.Is43 : !m.Is43).ToList();
        int desk = Screen.PrimaryScreen.Bounds.Height;
        size.Items.Clear(); rate.Items.Clear();
        foreach (string z in fit.Select(m => m.Size).Distinct()) size.Items.Add(z);
        Mode best = fit.FirstOrDefault(m => m.H == desk) ?? fit.FirstOrDefault();
        if (best != null) { size.SelectedItem = best.Size; FillRates(); }
        ShowNote();
    }
    void FillRates()
    {
        rate.Items.Clear();
        foreach (Mode m in modes.Where(m => m.Size == (string)size.SelectedItem)) rate.Items.Add(m.Hz + " Hz");
        if (rate.Items.Count > 0) rate.SelectedIndex = 0;
    }
    Mode Selected() { return Mode.Parse(size.SelectedItem + "@" + ((string)rate.SelectedItem).Replace(" Hz", "")); }
    void ShowNote()
    {
        if (size.SelectedItem == null || rate.SelectedItem == null) return;
        Mode m = Selected(); var t = new List<string> { "Menus stay at 800x600; this applies to matches." };
        t.Add(pad[1].Checked ? "Cross accepts, Circle goes back." : pad[0].Checked ? "A accepts, B goes back." : "Controller buttons are the game's own.");
        if (m.Hz > 61 || !vsync.Checked) t.Add("If matches run too fast, pick 60 Hz with VSync on.");
        if (m.IsWide) t.Add("Widescreen shows more rink.");
        if (!aa[0].Checked) t.Add("If reflections or effects go missing, turn anti-aliasing off.");
        note.Text = string.Join(" ", t);
        Invalidate(new Rectangle(0, 0, Width, Theme.S(Theme.Header)));
    }
    void ShowFolder()
    {
        folder.Text = s.Folder == null ? "NHL 09 folder not found. Press Browse to choose it." : "Game folder: " + s.Folder;
        try
        {
            Icon = new Icon(Path.Combine(s.Folder, "nhl2009.ico"), 32, 32);
            using (var i = new Icon(Path.Combine(s.Folder, "nhl2009.ico"), 64, 64)) badge = i.ToBitmap();
        }
        catch (Exception) { badge = null; Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } // no folder yet, or no icon in it
        Invalidate();
    }
    void NeedFolder() { if (s.Folder == null) throw new Exception("Choose your NHL 09 folder first."); }
    void Browse()
    {
        using (var d = new FolderBrowserDialog { Description = "Choose the NHL 09 folder (it contains nhl2009.exe)" })
            if (d.ShowDialog(this) == DialogResult.OK)
            {
                if (!Game.IsFolder(d.SelectedPath)) throw new Exception("That folder does not contain NHL 09.");
                s.Folder = d.SelectedPath; ShowFolder();
            }
    }
    void Commit()
    {
        NeedFolder();
        if (size.SelectedItem == null || rate.SelectedItem == null) throw new Exception("Choose a resolution and refresh rate first.");
        s.Mode = Selected(); s.Vsync = vsync.Checked; s.Pad = pad[1].Checked ? "playstation" : pad[2].Checked ? "original" : "xbox"; s.Anisotropic = af.Checked; s.NoCap = cap.Checked; s.NoFloor = floor.Checked; s.Samples = aa[0].Checked ? 0 : 1 << Array.FindIndex(aa, a => a.Checked); s.Save();
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] args)
    {
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 0) { Application.Run(new MainForm()); return 0; }
        try
        {
            var s = Settings.Load(); string action = null;
            for (int i = 0; i < args.Length; i++)
                switch (args[i])
                {
                    case "--play": case "--apply": case "--restore": action = args[i]; break;
                    case "--novsync": s.Vsync = false; break;
                    case "--pad": s.Pad = Settings.ParsePad(args[++i]); break;
                    case "--no-af": s.Anisotropic = false; break;
                    case "--no-cap": s.NoCap = true; break;
                    case "--no-floor": s.NoFloor = true; break;
                    case "--mode": case "--game": case "--aa":
                        if (i + 1 >= args.Length) throw new Exception(args[i] + " needs a value.");
                        if (args[i] == "--mode") s.Mode = Mode.Parse(args[++i]); else if (args[i] == "--aa") s.Samples = Settings.ParseSamples(args[++i]); else s.Folder = args[++i];
                        break;
                    default: throw new Exception("Unknown option: " + args[i]);
                }
            if (s.Folder == null || !Game.IsFolder(s.Folder)) throw new Exception("NHL 09 folder not found.");
            if (action == "--restore") { Game.Restore(s.Folder); return 0; }
            if (action == null) throw new Exception("Use --play, --apply or --restore.");
            if (s.Mode == null || !Display.Modes().Any(m => m.ToString() == s.Mode.ToString()))
                throw new Exception(Display.MainMonitor() + " does not support " + s.Mode + ".");
            if (action == "--play") Game.Play(s); else Game.Apply(s.Folder, s.Mode, s.Vsync, s.Samples);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            MessageBox.Show(ex.Message, "NHL 09 Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }
}
