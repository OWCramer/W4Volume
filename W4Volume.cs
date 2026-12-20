// W4Volume: tray helper for the HiBy W4 USB DAC.
//  * Maps the Windows volume of the "HiBy W4" endpoint onto the W4's on-device PEQ preamp,
//    so volume keys / taskbar slider / mixer control the W4.
//  * Sends now-playing artist, title, progress and album art (from Windows media controls)
//    to the W4's screen, replacing HiByUSBMaster's media sync.
//
//   W4Volume.exe                 tray app (default range -60 dB .. 0 dB; tested down to -60 dB)
//   W4Volume.exe --min -60       dB used at 0% volume
//   W4Volume.exe --max 0         dB used at 100% volume
//   W4Volume.exe --set -4.5      send one preamp value and exit (testing)
//
// Protocol (captured from HiByUSBMaster; HID interface MI_02, feature report 5, 62 bytes):
//   byte 0 = 0x05, bytes 1..4 = command (LE u32), bytes 5..60 = payload, byte 61 = XOR of bytes 0..60.
//   Every request is followed by a GetFeature that returns the same command with a status in byte 5.
//   0x00000007 sub 03 <1/0>        EQ mode: 1 = Custom (enables preamp), 0 = Off
//   0x00000007 sub 01 <i32 LE>     preamp in 1/100 dB
//   0x00000006                     protocol version
//   0x1000000B, 0x0000000A         session setup (replayed as-is)
//   0x10000020                     media capabilities (cover width/height at bytes 27..30)
//   0x10000030 <24 bytes>          auth challenge (device signs it; we don't need to verify)
//   0x10000021 <field u8><len u32><utf8>   0 = artist, 1 = title
//   0x10000022 <pos ms u32><dur ms u32>    playback progress
//   0x10000023 03 <size u32> .. <w u16 @15><h u16 @17>   start cover, reply byte 6 = transfer id
//   0x10000024 <id u8><index u16><52 bytes JPEG>          cover chunk
//   0x10000025 <id u8>                                    finish cover
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

static class W4Hid
{
    public const int ReportLen = 62;
    static SafeFileHandle handle;
    static readonly object gate = new object();
    // Incremented on every fresh connection so users of the link can redo their setup.
    public static int Generation { get; private set; }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, string e, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr dev, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int req, IntPtr devinfo);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid cls; public int flags; public IntPtr reserved; }

    static string FindPath()
    {
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) return null;
                int req; SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(buf + 4);
                    string p = path.ToLowerInvariant();
                    if (p.Contains("vid_32bb&pid_0004") && p.Contains("mi_02")) return path;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    static bool EnsureLocked()
    {
        if (handle != null && !handle.IsInvalid && !handle.IsClosed) return true;
        string path = FindPath();
        if (path == null) return false;
        handle = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) { handle = null; return false; }
        Generation++;
        return true;
    }

    public static bool Connected { get { lock (gate) return EnsureLocked(); } }

    public static byte[] NewReport(uint cmd)
    {
        var b = new byte[ReportLen];
        b[0] = 0x05;
        BitConverter.GetBytes(cmd).CopyTo(b, 1);
        return b;
    }

    // Sends one request and returns the device's reply (null if the link failed).
    public static byte[] Request(byte[] b)
    {
        lock (gate)
        {
            if (!EnsureLocked()) return null;
            byte x = 0; for (int i = 0; i < ReportLen - 1; i++) x ^= b[i];
            b[ReportLen - 1] = x;
            if (!HidD_SetFeature(handle, b, ReportLen)) { CloseLocked(); return null; }
            var r = new byte[ReportLen]; r[0] = 0x05;
            if (!HidD_GetFeature(handle, r, ReportLen)) { CloseLocked(); return null; }
            return r;
        }
    }

    // True if the reply is for the same command and reports success.
    public static bool Ok(byte[] req, byte[] reply)
    {
        return reply != null && reply[1] == req[1] && reply[4] == req[4] && reply[5] == 0;
    }

    static void CloseLocked() { if (handle != null) { handle.Dispose(); handle = null; } }
    public static void Close() { lock (gate) CloseLocked(); }
}

static class Preamp
{

    static bool Sub(byte sub, int value)
    {
        var b = W4Hid.NewReport(0x07);
        b[5] = sub;
        BitConverter.GetBytes(value).CopyTo(b, 6);
        return W4Hid.Request(b) != null;
    }

    // Sub 03 = the W4's EQ mode: 1 selects "Custom" (where the preamp lives), 0 = "Off".
    // It's resent with every change, so a volume key press also undoes a switch to Off made on the device.
    public static bool SetDb(double db)
    {
        if (!W4Hid.Connected) return false;
        if (!Sub(3, 1)) return false;
        return Sub(1, (int)Math.Round(db * 100));
    }
}

// ---------- Now playing -> W4 screen ----------
class MediaSync
{
    volatile bool enabled;
    Thread thread;
    int setupGen = -1;
    int coverW = 200, coverH = 200;
    string lastTrack;
    string lastThumbHash;
    DateTime trackChangedAt;
    DateTime nextThumbCheck;
    public string Status = "";

    public bool Enabled
    {
        get { return enabled; }
        set { enabled = value; }
    }

    public void Start()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "MediaSync" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    static T Wait<T>(IAsyncOperation<T> op)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (op.Status == AsyncStatus.Started)
        {
            if (DateTime.UtcNow > until) { op.Cancel(); throw new TimeoutException(); }
            Thread.Sleep(5);
        }
        return op.GetResults();
    }

    void Loop()
    {
        GlobalSystemMediaTransportControlsSessionManager mgr = null;
        while (true)
        {
            try
            {
                if (!enabled) { lastTrack = null; Thread.Sleep(500); continue; }
                if (!W4Hid.Connected) { lastTrack = null; Status = "W4 not connected"; Thread.Sleep(1000); continue; }
                if (setupGen != W4Hid.Generation) { Setup(); setupGen = W4Hid.Generation; lastTrack = null; }
                if (mgr == null) mgr = Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());

                var s = mgr.GetCurrentSession();
                if (s == null) { Status = "nothing playing"; Thread.Sleep(1000); continue; }
                var props = Wait(s.TryGetMediaPropertiesAsync());
                string artist = props.Artist ?? "", title = props.Title ?? "";
                string track = s.SourceAppUserModelId + "\n" + artist + "\n" + title;

                if (track != lastTrack)
                {
                    SendText(0, artist);
                    SendText(1, title);
                    lastTrack = track;
                    lastThumbHash = null;
                    trackChangedAt = DateTime.UtcNow;
                    nextThumbCheck = DateTime.MinValue;
                    Status = Trim(artist + " - " + title);
                    Log("track: " + artist + " | " + title);
                }

                // Apps often publish the thumbnail a moment after the title, so keep checking for a while.
                if (DateTime.UtcNow >= nextThumbCheck)
                {
                    bool settling = DateTime.UtcNow - trackChangedAt < TimeSpan.FromSeconds(15);
                    nextThumbCheck = DateTime.UtcNow.AddSeconds(settling ? 1 : 10);
                    byte[] thumb = ReadThumb(props.Thumbnail);
                    if (thumb != null)
                    {
                        string hash = Convert.ToBase64String(System.Security.Cryptography.MD5.Create().ComputeHash(thumb));
                        if (hash != lastThumbHash)
                        {
                            bool ok = SendCover(thumb);
                            Log("cover " + (ok ? "sent" : "FAILED") + " (source " + thumb.Length + " bytes)");
                            if (ok) lastThumbHash = hash;
                        }
                    }
                }

                SendProgress(s);
                Thread.Sleep(1000);
            }
            catch (Exception ex)
            {
                Log("media loop error: " + ex.GetType().Name + ": " + ex.Message);
                mgr = null;
                Thread.Sleep(2000);
            }
        }
    }

    static string Trim(string s) { return s.Length > 60 ? s.Substring(0, 60) : s; }

    // Small rolling log in %TEMP%\W4Volume.log for troubleshooting.
    static void Log(string msg)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "W4Volume.log");
            if (File.Exists(path) && new FileInfo(path).Length > 200000) File.Delete(path);
            File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
        }
        catch { }
    }

    void Setup()
    {
        // Replays HiByUSBMaster's session start: version, session flags, capabilities, auth, ready.
        W4Hid.Request(W4Hid.NewReport(0x00000006));
        W4Hid.Request(W4Hid.NewReport(0x1000000B));
        var caps = W4Hid.Request(W4Hid.NewReport(0x10000020));
        if (caps != null && caps[5] == 0)
        {
            int w = BitConverter.ToUInt16(caps, 27), h = BitConverter.ToUInt16(caps, 29);
            if (w >= 32 && w <= 480 && h >= 32 && h <= 480) { coverW = w; coverH = h; }
        }
        var auth = W4Hid.NewReport(0x10000030);
        var rnd = new byte[24]; new Random().NextBytes(rnd); rnd.CopyTo(auth, 5);
        W4Hid.Request(auth);
        W4Hid.Request(W4Hid.NewReport(0x0000000A));
        Log("session setup done, cover size " + coverW + "x" + coverH);
    }

    static void SendText(byte field, string text)
    {
        byte[] utf = Encoding.UTF8.GetBytes(text ?? "");
        int n = Math.Min(utf.Length, 50);
        while (n > 0 && n < utf.Length && (utf[n] & 0xC0) == 0x80) n--; // don't split a UTF-8 character
        var b = W4Hid.NewReport(0x10000021);
        b[5] = field;
        BitConverter.GetBytes(n).CopyTo(b, 6);
        Array.Copy(utf, 0, b, 10, n);
        W4Hid.Request(b);
    }

    static void SendProgress(GlobalSystemMediaTransportControlsSession s)
    {
        var tl = s.GetTimelineProperties();
        var pb = s.GetPlaybackInfo();
        TimeSpan pos = tl.Position;
        if (pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            pos += DateTimeOffset.Now - tl.LastUpdatedTime;
        TimeSpan dur = tl.EndTime - tl.StartTime;
        if (dur <= TimeSpan.Zero) return;
        if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
        if (pos > dur) pos = dur;
        var b = W4Hid.NewReport(0x10000022);
        BitConverter.GetBytes((uint)pos.TotalMilliseconds).CopyTo(b, 5);
        BitConverter.GetBytes((uint)dur.TotalMilliseconds).CopyTo(b, 9);
        W4Hid.Request(b);
    }

    static byte[] ReadThumb(IRandomAccessStreamReference r)
    {
        if (r == null) return null;
        var st = Wait(r.OpenReadAsync());
        if (st.Size == 0 || st.Size > 20000000) return null;
        var dr = new DataReader(st.GetInputStreamAt(0));
        uint n = Wait(dr.LoadAsync((uint)st.Size));
        var bytes = new byte[n];
        dr.ReadBytes(bytes);
        return bytes;
    }

    byte[] EncodeCover(byte[] src)
    {
        using (var ms = new MemoryStream(src))
        using (var img = Image.FromStream(ms))
        using (var bmp = new Bitmap(coverW, coverH, PixelFormat.Format24bppRgb))
        {
            // Center-crop to the cover's aspect ratio (video thumbnails are 16:9).
            float want = (float)coverW / coverH;
            float sw = img.Width, sh = img.Height;
            if (sw / sh > want) sw = sh * want; else sh = sw / want;
            var srcRect = new RectangleF((img.Width - sw) / 2, (img.Height - sh) / 2, sw, sh);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(img, new RectangleF(0, 0, coverW, coverH), srcRect, GraphicsUnit.Pixel);
            }
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            for (long q = 85; ; q -= 10)
            {
                using (var outMs = new MemoryStream())
                {
                    var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, q);
                    bmp.Save(outMs, codec, ep);
                    if (outMs.Length <= 12000 || q <= 45) return outMs.ToArray();
                }
            }
        }
    }

    bool SendCover(byte[] thumb)
    {
        byte[] jpg;
        try { jpg = EncodeCover(thumb); } catch { return true; } // undecodable art: don't keep retrying
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var start = W4Hid.NewReport(0x10000023);
            start[5] = 0x03;
            BitConverter.GetBytes(jpg.Length).CopyTo(start, 6);
            BitConverter.GetBytes((ushort)coverW).CopyTo(start, 15);
            BitConverter.GetBytes((ushort)coverH).CopyTo(start, 17);
            var r = W4Hid.Request(start);
            if (!W4Hid.Ok(start, r)) { Log("cover start rejected: " + (r == null ? "no reply" : BitConverter.ToString(r, 0, 8))); Thread.Sleep(100); continue; }
            byte id = r[6];

            bool failed = false;
            int chunks = (jpg.Length + 51) / 52;
            for (int i = 0; i < chunks && !failed; i++)
            {
                var c = W4Hid.NewReport(0x10000024);
                c[5] = id;
                BitConverter.GetBytes((ushort)i).CopyTo(c, 6);
                Array.Copy(jpg, i * 52, c, 8, Math.Min(52, jpg.Length - i * 52));
                bool sent = false;
                for (int retry = 0; retry < 4 && !sent; retry++)
                {
                    sent = W4Hid.Ok(c, W4Hid.Request(c));
                    if (!sent) Thread.Sleep(15);
                }
                failed = !sent;
                if (failed) Log("cover chunk " + i + "/" + chunks + " failed, restarting (" + jpg.Length + " bytes)");
            }
            if (failed) { Thread.Sleep(200); continue; }

            var fin = W4Hid.NewReport(0x10000025);
            fin[5] = id;
            for (int retry = 0; retry < 4; retry++)
            {
                if (W4Hid.Ok(fin, W4Hid.Request(fin))) return true;
                Thread.Sleep(15);
            }
        }
        return false;
    }
}

// ---------- Core Audio (just enough to read the W4 endpoint's volume) ----------
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
    int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
}
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection
{
    int GetCount(out int count);
    int Item(int index, out IMMDevice device);
}
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    int Activate(ref Guid iid, int clsCtx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    int OpenPropertyStore(int access, out IPropertyStore store);
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    int GetState(out int state);
}
[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore
{
    int GetCount(out int c);
    int GetAt(int i, out PROPERTYKEY k);
    int GetValue(ref PROPERTYKEY k, out PROPVARIANT v);
}
[StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public int pid; }
[StructLayout(LayoutKind.Explicit, Size = 24)] struct PROPVARIANT { [FieldOffset(0)] public short vt; [FieldOffset(8)] public IntPtr p; }

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioEndpointVolume
{
    int RegisterControlChangeNotify(IntPtr n);
    int UnregisterControlChangeNotify(IntPtr n);
    int GetChannelCount(out int c);
    int SetMasterVolumeLevel(float db, ref Guid ctx);
    int SetMasterVolumeLevelScalar(float v, ref Guid ctx);
    int GetMasterVolumeLevel(out float db);
    int GetMasterVolumeLevelScalar(out float v);
    int SetChannelVolumeLevel(int ch, float db, ref Guid ctx);
    int SetChannelVolumeLevelScalar(int ch, float v, ref Guid ctx);
    int GetChannelVolumeLevel(int ch, out float db);
    int GetChannelVolumeLevelScalar(int ch, out float v);
    int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
    int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

static class W4Endpoint
{
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);
    static IAudioEndpointVolume vol;
    static IMMDevice dev;

    static IAudioEndpointVolume Find()
    {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        IMMDeviceCollection col;
        en.EnumAudioEndpoints(0 /*render*/, 1 /*active*/, out col);
        int n; col.GetCount(out n);
        var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
        for (int i = 0; i < n; i++)
        {
            IMMDevice d; col.Item(i, out d);
            IPropertyStore ps; d.OpenPropertyStore(0, out ps);
            PROPVARIANT v; ps.GetValue(ref key, out v);
            string name = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : "";
            PropVariantClear(ref v);
            if (name.IndexOf("HiBy W4", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Guid iid = typeof(IAudioEndpointVolume).GUID; object o;
                d.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o);
                dev = d;
                return (IAudioEndpointVolume)o;
            }
        }
        return null;
    }

    // Returns false if the W4 endpoint isn't present.
    public static bool Read(out float scalar, out bool muted)
    {
        scalar = 0; muted = false;
        try
        {
            if (vol != null) { int st; dev.GetState(out st); if (st != 1) vol = null; }
            if (vol == null) vol = Find();
            if (vol == null) return false;
            if (vol.GetMasterVolumeLevelScalar(out scalar) != 0) { vol = null; return false; }
            vol.GetMute(out muted);
            return true;
        }
        catch { vol = null; return false; }
    }
}

class TrayApp : ApplicationContext
{
    readonly NotifyIcon icon = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly double minDb, maxDb;
    readonly MediaSync media = new MediaSync();
    double lastSent = double.NaN;
    int lastGen = -1;
    bool wasPresent;
    string volText = "";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppKey = @"Software\W4Volume";

    public TrayApp(double minDb, double maxDb)
    {
        this.minDb = minDb; this.maxDb = maxDb;
        icon.Icon = Program.LoadIcon(SystemInformation.SmallIconSize);
        icon.Text = "W4 Volume";

        media.Enabled = GetSetting("MediaSync", 1) != 0;
        media.Start();

        var menu = new ContextMenuStrip();
        var sync = new ToolStripMenuItem("Show now playing on W4") { Checked = media.Enabled };
        sync.Click += delegate { media.Enabled = !media.Enabled; sync.Checked = media.Enabled; SetSetting("MediaSync", media.Enabled ? 1 : 0); };
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = IsStartup() };
        startup.Click += delegate { SetStartup(!startup.Checked); startup.Checked = IsStartup(); };
        var release = new ToolStripMenuItem("Release W4 (reset to 0 dB)");
        release.ToolTipText = "Use before unplugging the W4 to take it to another device. The W4 keeps its preamp level after being unplugged.";
        release.Click += delegate
        {
            if (released) { Resume(); release.Checked = false; }
            else
            {
                ReleaseW4(); release.Checked = true;
                icon.ShowBalloonTip(4000, "W4 released", "Preamp reset to 0 dB. Safe to unplug. Click the menu item again to take control back.", ToolTipIcon.Info);
                volText = "released (0 dB)"; UpdateTip();
            }
        };
        menu.Items.Add(sync);
        menu.Items.Add(release);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate { ReleaseW4(); icon.Visible = false; ExitThread(); });
        icon.ContextMenuStrip = menu;
        icon.Visible = true;
        timer.Interval = 40;
        timer.Tick += Tick;
        timer.Start();

        // Leave the W4 at 0 dB whenever we stop controlling it, so it isn't stuck quiet
        // on another computer or phone.
        SystemEvents.SessionEnding += delegate
        {
            ReleaseW4();
            // Still running 30 s later means the sign-out/shutdown was cancelled: take control again.
            var again = new System.Windows.Forms.Timer { Interval = 30000 };
            again.Tick += delegate { again.Dispose(); Resume(); };
            again.Start();
        };
        Application.ApplicationExit += delegate { ReleaseW4(); };
    }

    bool released;

    void ReleaseW4()
    {
        if (released) return;
        released = true;
        timer.Stop();
        media.Enabled = false;
        try { if (wasPresent) Preamp.SetDb(0); } catch { }
        W4Hid.Close();
    }

    void Resume()
    {
        if (!released) return;
        released = false;
        lastSent = double.NaN;
        media.Enabled = GetSetting("MediaSync", 1) != 0;
        timer.Start();
    }

    void Tick(object s, EventArgs e)
    {
        float v; bool muted;
        bool present = W4Endpoint.Read(out v, out muted);
        if (!present)
        {
            if (wasPresent) { W4Hid.Close(); lastSent = double.NaN; volText = "W4 not connected"; }
            wasPresent = false;
            timer.Interval = 1000;
            UpdateTip();
            return;
        }
        if (!wasPresent) { lastSent = double.NaN; timer.Interval = 40; }
        wasPresent = true;

        double db = muted ? minDb : minDb + (maxDb - minDb) * v;
        db = Math.Round(db, 2);
        if (db == lastSent && lastGen == W4Hid.Generation) { UpdateTip(); return; }
        if (Preamp.SetDb(db))
        {
            lastSent = db; lastGen = W4Hid.Generation;
            volText = (muted ? "muted, " : "") + db.ToString("0.0", CultureInfo.InvariantCulture) + " dB";
        }
        else volText = "can't reach W4 control interface";
        UpdateTip();
    }

    void UpdateTip()
    {
        string t = "W4 " + volText;
        if (media.Enabled && media.Status.Length > 0) t += "\n" + media.Status;
        if (t.Length > 63) t = t.Substring(0, 63);
        if (icon.Text != t) icon.Text = t;
    }

    static int GetSetting(string name, int def)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(AppKey))
            return k == null ? def : Convert.ToInt32(k.GetValue(name, def));
    }
    static void SetSetting(string name, int value)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(AppKey)) k.SetValue(name, value, RegistryValueKind.DWord);
    }

    static bool IsStartup()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("W4Volume") != null;
    }
    static void SetStartup(bool on)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            var a = Environment.GetCommandLineArgs();
            if (on) k.SetValue("W4Volume", "\"" + Application.ExecutablePath + "\" " + string.Join(" ", a, 1, a.Length - 1));
            else k.DeleteValue("W4Volume", false);
        }
    }
}

static class Program
{
    public static Icon LoadIcon(Size size)
    {
        using (var s = typeof(Program).Assembly.GetManifestResourceStream("W4Volume.ico"))
            return s != null ? new Icon(s, size) : SystemIcons.Application;
    }

    [STAThread]
    static int Main(string[] args)
    {
        double minDb = -60, maxDb = 0;
        double? set = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            double d;
            if (!double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out d)) continue;
            if (args[i] == "--min") minDb = d;
            else if (args[i] == "--max") maxDb = d;
            else if (args[i] == "--set") set = d;
        }
        if (set.HasValue) return Preamp.SetDb(set.Value) ? 0 : 1;

        bool created;
        using (new Mutex(true, "W4Volume_single", out created))
        {
            if (!created) return 0;
            Application.EnableVisualStyles();
            Application.Run(new TrayApp(minDb, maxDb));
        }
        return 0;
    }
}
