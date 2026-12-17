using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ClipVault
{
    /// <summary>A background thread with a message loop: the clipboard is only read and written from here.</summary>
    sealed class StaWorker
    {
        Dispatcher dispatcher;

        public StaWorker(string name)
        {
            var ready = new ManualResetEventSlim();
            var t = new Thread(() => { dispatcher = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }) { IsBackground = true, Name = name };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.Wait();
        }

        public Task<T> Run<T>(Func<T> f) { return dispatcher.InvokeAsync(f).Task; }
        public void Stop() { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
    }

    /// <summary>The plain Win32 clipboard functions (no OLE, no COM calls). Pictures are delay-rendered (see ClipboardService).</summary>
    static class Win32Clipboard
    {
        public const uint CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15;
        public const int WM_RENDERFORMAT = 0x0305, WM_RENDERALLFORMATS = 0x0306, WM_DESTROYCLIPBOARD = 0x0307;
        const uint GMEM_MOVEABLE = 0x0002;

        [DllImport("user32.dll")] public static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] public static extern IntPtr GetOpenClipboardWindow();
        [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);

        /// <summary>
        /// Whether a window's thread answers a do-nothing message within the time limit. A gone window counts as
        /// responding (there is nobody left to wait for).
        /// </summary>
        public static bool Responds(IntPtr hwnd, int timeoutMs)
        {
            if (!IsWindow(hwnd)) return true;
            IntPtr result;
            const uint WM_NULL = 0, SMTO_ABORTIFHUNG = 0x0002;
            return SendMessageTimeout(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, (uint)timeoutMs, out result) != IntPtr.Zero;
        }

        /// <summary>The process name behind a window, for the log.</summary>
        public static string ProcessName(IntPtr hwnd)
        {
            try
            {
                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                return pid == 0 ? "an unknown app" : System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
            }
            catch { return "an app that has closed"; }
        }

        [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool CloseClipboard();
        [DllImport("user32.dll", SetLastError = true)] public static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint format, IntPtr mem);
        [DllImport("user32.dll")] public static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClipboardFormatName(uint format, StringBuilder name, int max);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr mem);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr mem);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr mem);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr mem);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder file, uint max);

        public static uint Format(string name) { return RegisterClipboardFormat(name); }
        public static bool Has(uint format) { return IsClipboardFormatAvailable(format); }

        /// <summary>Opens the clipboard, retrying briefly while another app has it open.</summary>
        public static bool Open(IntPtr owner)
        {
            for (int i = 0; i < 25; i++)
            {
                if (OpenClipboard(owner)) return true;
                Thread.Sleep(20);
            }
            return false;
        }

        public static byte[] GetBytes(uint format)
        {
            IntPtr h = GetClipboardData(format);
            if (h == IntPtr.Zero) return null;
            IntPtr p = GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try
            {
                var data = new byte[(long)GlobalSize(h)];
                Marshal.Copy(p, data, 0, data.Length);
                return data;
            }
            finally { GlobalUnlock(h); }
        }

        /// <summary>Text stored up to its terminating zero.</summary>
        public static string GetString(uint format, Encoding enc)
        {
            var b = GetBytes(format);
            if (b == null) return null;
            string s = enc.GetString(b);
            int z = s.IndexOf('\0');
            return z >= 0 ? s.Substring(0, z) : s;
        }

        public static string[] GetFiles()
        {
            IntPtr h = GetClipboardData(CF_HDROP);
            if (h == IntPtr.Zero) return null;
            uint n = DragQueryFile(h, 0xFFFFFFFF, null, 0);
            var files = new string[n];
            for (uint i = 0; i < n; i++)
            {
                var sb = new StringBuilder((int)DragQueryFile(h, i, null, 0) + 1);
                DragQueryFile(h, i, sb, (uint)sb.Capacity);
                files[i] = sb.ToString();
            }
            return files;
        }

        public static bool SetBytes(uint format, byte[] data)
        {
            IntPtr h = GlobalAlloc(GMEM_MOVEABLE, new UIntPtr((uint)Math.Max(1, data.Length)));
            if (h == IntPtr.Zero) return false;
            IntPtr p = GlobalLock(h);
            Marshal.Copy(data, 0, p, data.Length);
            GlobalUnlock(h);
            if (SetClipboardData(format, h) != IntPtr.Zero) return true; // the clipboard owns the memory now
            GlobalFree(h);
            return false;
        }

        public static bool SetString(uint format, string s, Encoding enc) { return SetBytes(format, enc.GetBytes(s + "\0")); }

        /// <summary>Promises a format without its data: Windows asks the owner window for it (WM_RENDERFORMAT) only when an app reads it.</summary>
        public static void SetDelayed(uint format) { SetClipboardData(format, IntPtr.Zero); }

        /// <summary>CF_HDROP: a DROPFILES header followed by zero-separated wide paths and a final zero.</summary>
        public static bool SetFiles(string[] files) { return SetBytes(CF_HDROP, FilesBytes(files)); }

        public static byte[] FilesBytes(string[] files)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(20); w.Write(0); w.Write(0); w.Write(0); w.Write(1); // pFiles, pt.x, pt.y, fNC, fWide
            foreach (var f in files) w.Write(Encoding.Unicode.GetBytes(f + "\0"));
            w.Write((short)0);
            return ms.ToArray();
        }

        public static string FormatNames()
        {
            var names = new StringBuilder();
            for (uint f = EnumClipboardFormats(0); f != 0; f = EnumClipboardFormats(f))
            {
                var sb = new StringBuilder(128);
                names.Append(GetClipboardFormatName(f, sb, sb.Capacity) > 0 ? sb.ToString() : "#" + f).Append(" | ");
            }
            return names.ToString();
        }
    }

    /// <summary>Listens for clipboard changes, saves new content to the store, and puts items back on the clipboard.</summary>
    /// <remarks>
    /// Reading the clipboard can mean waiting for the app that copied the data, so reads/writes run on a separate
    /// thread with a time limit and the panel can never freeze. The clipboard's owner is always ClipVault's
    /// listener window on the UI thread (never the worker), and data is placed immediately, so a slow or
    /// abandoned worker can never block later copies and pastes. The one exception is a pasted picture: its PNG and
    /// bitmap are only promised (delayed rendering) and the listener window hands them over when an app reads them.
    /// The paste no longer waits for the costly bitmap (it is built in the background and copied onto the clipboard
    /// only for the old apps that ask for it), and ClipVault learns when the picture was taken (multi-select paste
    /// waits for that instead of a fixed time).
    /// </remarks>
    public class ClipboardService
    {
        const string SelfFormat = "ClipVault.Internal";
        const int ReadTimeoutMs = 4000, WriteTimeoutMs = 3000;
        static readonly uint FmtSelf = Win32Clipboard.Format(SelfFormat);
        static readonly uint FmtHtml = Win32Clipboard.Format("HTML Format");
        static readonly uint FmtRtf = Win32Clipboard.Format("Rich Text Format");
        static readonly uint FmtPng = Win32Clipboard.Format("PNG");
        static readonly uint FmtDropEffect = Win32Clipboard.Format("Preferred DropEffect");
        static readonly uint FmtExclude = Win32Clipboard.Format("ExcludeClipboardContentFromMonitorProcessing");
        static readonly uint FmtViewerIgnore = Win32Clipboard.Format("Clipboard Viewer Ignore");
        static readonly uint FmtCanInclude = Win32Clipboard.Format("CanIncludeInClipboardHistory");

        readonly Store store;
        readonly DispatcherTimer debounce;
        HwndSource source;
        IntPtr owner; // the listener window (UI thread): owns what ClipVault puts on the clipboard
        StaWorker worker = new StaWorker("ClipVault clipboard");
        static readonly uint ownPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        /// <summary>The picture ClipVault last put on the clipboard and has not handed over in full yet.</summary>
        sealed class DelayedPicture
        {
            public byte[] Png;
            public Task<byte[]> Dib; // built in the background as soon as the picture is put, never on the UI thread
            public bool PngDone, DibDone;
            public Prepared Owner;
        }
        const int DibWaitMs = 3000; // longest an app asking for the bitmap waits for it to be built
        // Set by the clipboard thread while it holds the clipboard; used and cleared by the listener window (UI thread).
        volatile DelayedPicture delayed;

        /// <summary>A file list ClipVault only promised (multi-select paste), so it learns whether the app takes it.</summary>
        sealed class DelayedFiles
        {
            public byte[] Hdrop;
            public bool Done;
            public Prepared Owner;
        }
        volatile DelayedFiles delayedFiles; // same threading as `delayed`

        /// <summary>An item read from disk and ready to go on the clipboard (PrepareAsync, then PutAsync).</summary>
        public sealed class Prepared
        {
            internal ItemKind Kind;
            internal string Text, Html, Rtf, Path;
            internal byte[] Png;
            internal string[] Files;
            internal bool Quiet;
            internal bool FilesPromised; // the file list is only promised: FilesRead says when an app takes it
            internal readonly TaskCompletionSource<bool> FilesReadSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <summary>Completes when another app takes the promised file list off the clipboard.</summary>
            public Task FilesRead { get { return FilesReadSource.Task; } }
            internal readonly TaskCompletionSource<bool> ReadSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int LastReadTick; // Environment.TickCount of the latest read by another app (UI thread only)
            /// <summary>True when the PNG and bitmap go on the clipboard (not a picture pasted as its file path).</summary>
            public bool IsPicture { get { return Png != null; } }
            /// <summary>Completes when another app takes the picture (PNG or bitmap) off the clipboard.</summary>
            public Task Read { get { return ReadSource.Task; } }
        }

        public bool Paused;
        public event Action<ClipItem> Captured;

        public ClipboardService(Store store)
        {
            this.store = store;
            // Apps often write several formats in quick succession; wait for them to finish.
            debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            debounce.Tick += delegate { debounce.Stop(); CaptureAsync(); };
        }

        public void Start()
        {
            var p = new HwndSourceParameters("ClipVaultListener") { ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */ };
            source = new HwndSource(p);
            source.AddHook(WndProc);
            owner = source.Handle;
            Native.AddClipboardFormatListener(owner);
        }

        public void Stop()
        {
            if (source == null) return;
            Native.RemoveClipboardFormatListener(source.Handle);
            source.Dispose();
            source = null;
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_CLIPBOARDUPDATE && !Paused) { debounce.Stop(); debounce.Start(); }
            else if (msg == Win32Clipboard.WM_RENDERFORMAT)
            {
                // An app is reading a picture ClipVault only promised; it waits until this returns. The clipboard
                // is already open (by that app), so the data is just set.
                handled = true;
                uint format = (uint)w.ToInt64();
                if (format == Win32Clipboard.CF_HDROP)
                {
                    var f = delayedFiles;
                    if (f != null && RenderFiles(f) && !ReaderIsSelf()) f.Owner.FilesReadSource.TrySetResult(true);
                    return IntPtr.Zero;
                }
                var p = delayed;
                if (p != null && Render(p, format))
                {
                    IntPtr reader = Win32Clipboard.GetOpenClipboardWindow();
                    uint pid = 0;
                    if (reader != IntPtr.Zero) Native.GetWindowThreadProcessId(reader, out pid);
                    if (pid != ownPid) { p.Owner.LastReadTick = Environment.TickCount; p.Owner.ReadSource.TrySetResult(true); }
                }
            }
            else if (msg == Win32Clipboard.WM_RENDERALLFORMATS)
            {
                // ClipVault is closing while it still owns a promised picture: hand over the rest so it stays pasteable.
                handled = true;
                var p = delayed;
                var f = delayedFiles;
                if ((p != null || f != null) && Win32Clipboard.Open(hwnd))
                {
                    try
                    {
                        if (Win32Clipboard.GetClipboardOwner() == hwnd)
                        {
                            if (p != null) { Render(p, FmtPng); Render(p, Win32Clipboard.CF_DIB); }
                            if (f != null) RenderFiles(f);
                        }
                    }
                    finally { Win32Clipboard.CloseClipboard(); }
                }
            }
            else if (msg == Win32Clipboard.WM_DESTROYCLIPBOARD)
            {
                delayed = null; // the clipboard was emptied (by another app, or by ClipVault's next paste)
                delayedFiles = null;
            }
            return IntPtr.Zero;
        }

        /// <summary>True when ClipVault itself has the clipboard open (its own capture), not another app.</summary>
        static bool ReaderIsSelf()
        {
            IntPtr reader = Win32Clipboard.GetOpenClipboardWindow();
            uint pid = 0;
            if (reader != IntPtr.Zero) Native.GetWindowThreadProcessId(reader, out pid);
            return pid == ownPid;
        }

        /// <summary>Sets the promised file list. True when it went on the clipboard.</summary>
        static bool RenderFiles(DelayedFiles f)
        {
            try
            {
                if (!f.Done) f.Done = Win32Clipboard.SetBytes(Win32Clipboard.CF_HDROP, f.Hdrop);
                return f.Done;
            }
            catch (Exception ex) { Log.Write(ex); return false; }
        }

        /// <summary>Sets one promised picture format. True when the data went on the clipboard.</summary>
        static bool Render(DelayedPicture p, uint format)
        {
            try
            {
                if (format == FmtPng)
                {
                    if (p.PngDone) return true;
                    p.PngDone = Win32Clipboard.SetBytes(FmtPng, p.Png);
                    return p.PngDone;
                }
                if (format == Win32Clipboard.CF_DIB)
                {
                    if (p.DibDone) return true;
                    var dibTask = p.Dib;
                    if (dibTask == null) return false;
                    // Usually built already; otherwise wait for it, with a limit (the asking app is waiting too).
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    if (!dibTask.Wait(DibWaitMs)) { Log.Write("Paste: an app asked for the picture as a bitmap, but building it took over " + DibWaitMs + " ms"); return false; }
                    if (sw.ElapsedMilliseconds > 300) Log.Write("Paste: an app asked for the picture as a bitmap and waited " + sw.ElapsedMilliseconds + " ms for it");
                    p.DibDone = dibTask.Result != null && Win32Clipboard.SetBytes(Win32Clipboard.CF_DIB, dibTask.Result);
                    p.Dib = null; // the clipboard has its own copy now
                    if (!p.DibDone) Log.Write("Paste: the picture's bitmap did not make it onto the clipboard");
                    return p.DibDone;
                }
            }
            catch (Exception ex) { Log.Write(ex); }
            return false;
        }

        /// <summary>Runs f on the clipboard thread. Gives up after the time limit (returns default) and replaces a stuck thread.</summary>
        async Task<T> OnClipboardThread<T>(Func<T> f, int timeoutMs, string what)
        {
            var w = worker;
            var task = w.Run(f);
            if (await Task.WhenAny(task, Task.Delay(timeoutMs)) == task) return await task;
            Log.Write("Clipboard " + what + " took over " + timeoutMs + " ms (another app is holding the clipboard). Skipped it and started a fresh clipboard thread.");
            if (worker == w) worker = new StaWorker("ClipVault clipboard");
            var ignored = task.ContinueWith(_ => w.Stop()); // retire the stuck thread whenever it finishes
            return default(T);
        }

        // ---------- reading ----------

        /// <summary>What was on the clipboard (plain data, safe to hand between threads).</summary>
        sealed class Snapshot
        {
            public string[] Files;
            public string Text, Html, Rtf;
            public byte[] Png, Dib;
        }

        async void CaptureAsync()
        {
            try
            {
                IntPtr o = owner;
                var copier = await WaitForCopierAsync(Win32Clipboard.GetClipboardSequenceNumber());
                if (copier == null) return;
                var snap = await OnClipboardThread(() => ReadSnapshot(o), ReadTimeoutMs, "read (copied by " + copier + ")");
                if (snap == null) return;
                ClipItem added = null;
                if (snap.Files != null) added = store.AddFiles(snap.Files);
                else if (snap.Text != null) added = store.AddText(snap.Text, snap.Html, snap.Rtf);
                else { SaveImage(snap.Png, snap.Dib); return; }
                if (added != null && Captured != null) Captured(added);
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        static readonly int[] CopierRetryMs = { 250, 500, 1000 };

        /// <summary>
        /// Many apps (all WPF and WinForms apps, through OLE) only promise what they copy and hand it over when it is
        /// read. If that app is busy, reading blocks with the clipboard open, and every paste waits behind it. So the
        /// clipboard is only read once the app that copied answers; while it doesn't, this tries again a few times
        /// (about 3.5 s in all) and then skips saving that copy. Returns the copying app's name, or null to skip
        /// (also when a newer copy came, which its own capture handles).
        /// </summary>
        async Task<string> WaitForCopierAsync(uint seq)
        {
            IntPtr copier = Win32Clipboard.GetClipboardOwner();
            if (copier == owner) return "ClipVault";
            if (copier == IntPtr.Zero) return "an app without a clipboard window"; // its data is already on the clipboard
            string name = Win32Clipboard.ProcessName(copier);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int attempt = 0; ; attempt++)
            {
                if (await Task.Run(() => Win32Clipboard.Responds(copier, 250)))
                {
                    if (attempt > 0) Log.Write("Saving a copy: " + name + " (the app that copied it) was busy for " + sw.ElapsedMilliseconds + " ms; saved it once it answered");
                    return name;
                }
                if (attempt == CopierRetryMs.Length) break;
                await Task.Delay(CopierRetryMs[attempt]);
                if (Win32Clipboard.GetClipboardSequenceNumber() != seq) return null;
            }
            Log.Write("Skipped saving a copy: " + name + " (the app that copied it) didn't answer for " + sw.ElapsedMilliseconds + " ms. Reading it would have made pastes wait for that app.");
            return null;
        }

        /// <summary>Runs on the clipboard thread. Only copies bytes out; decoding happens after the clipboard is closed.</summary>
        static Snapshot ReadSnapshot(IntPtr owner)
        {
            if (!Win32Clipboard.Open(owner)) { Log.Write("Couldn't open the clipboard to save a copy (another app kept it open)."); return null; }
            try
            {
                // Respect content that asks not to be recorded (password managers, our own pastes).
                if (Win32Clipboard.Has(FmtSelf)) return null;
                if (Win32Clipboard.Has(FmtExclude)) { Log.Write("Skipped: app asked not to be monitored"); return null; }
                if (Win32Clipboard.Has(FmtViewerIgnore)) { Log.Write("Skipped: Clipboard Viewer Ignore"); return null; }
                if (Win32Clipboard.Has(FmtCanInclude))
                {
                    var allow = Win32Clipboard.GetBytes(FmtCanInclude);
                    if (allow != null && allow.Length >= 4 && BitConverter.ToInt32(allow, 0) == 0) { Log.Write("Skipped: CanIncludeInClipboardHistory=0"); return null; }
                }

                if (Win32Clipboard.Has(Win32Clipboard.CF_HDROP))
                {
                    var files = Win32Clipboard.GetFiles();
                    if (files != null && files.Length > 0) return new Snapshot { Files = files };
                }
                if (Win32Clipboard.Has(Win32Clipboard.CF_UNICODETEXT))
                {
                    string text = Win32Clipboard.GetString(Win32Clipboard.CF_UNICODETEXT, Encoding.Unicode);
                    if (string.IsNullOrWhiteSpace(text)) return null;
                    return new Snapshot
                    {
                        Text = text,
                        Html = Win32Clipboard.Has(FmtHtml) ? Win32Clipboard.GetString(FmtHtml, Encoding.UTF8) : null,
                        Rtf = Win32Clipboard.Has(FmtRtf) ? Win32Clipboard.GetString(FmtRtf, Encoding.Default) : null
                    };
                }
                if (Win32Clipboard.Has(FmtPng)) return new Snapshot { Png = Win32Clipboard.GetBytes(FmtPng) };
                if (Win32Clipboard.Has(Win32Clipboard.CF_DIB)) return new Snapshot { Dib = Win32Clipboard.GetBytes(Win32Clipboard.CF_DIB) };
                Log.Write("Nothing usable on the clipboard. Formats: " + Win32Clipboard.FormatNames());
                return null;
            }
            finally { Win32Clipboard.CloseClipboard(); }
        }

        void SaveImage(byte[] png, byte[] dib)
        {
            if (png == null && dib == null) return;
            var ui = Dispatcher.CurrentDispatcher;
            // Decoding, encoding and writing large screenshots happens off the UI thread so Win+V stays instant.
            Task.Run(() =>
            {
                try
                {
                    int w, h;
                    if (png == null)
                    {
                        var bmp = DibToBitmap(dib);
                        if (bmp == null) return;
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        using (var ms = new MemoryStream()) { enc.Save(ms); png = ms.ToArray(); }
                        w = bmp.PixelWidth; h = bmp.PixelHeight;
                    }
                    else
                    {
                        using (var ms = new MemoryStream(png))
                        {
                            var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                            w = frame.PixelWidth; h = frame.PixelHeight;
                        }
                    }
                    var prepared = store.PrepareImage(png, w, h);
                    ui.BeginInvoke(new Action(() =>
                    {
                        var item = store.AddPreparedImage(prepared);
                        if (Captured != null) Captured(item);
                    }));
                }
                catch (Exception ex) { Log.Write(ex); }
            });
        }

        /// <summary>Turns a CF_DIB block into a bitmap by adding the missing .bmp file header.</summary>
        static BitmapSource DibToBitmap(byte[] dib)
        {
            try
            {
                int headerSize = BitConverter.ToInt32(dib, 0);
                int bpp = BitConverter.ToInt16(dib, 14);
                int compression = BitConverter.ToInt32(dib, 16);
                int colorsUsed = BitConverter.ToInt32(dib, 32);
                int masks = (compression == 3 && headerSize == 40) ? 12 : 0;
                int palette = colorsUsed != 0 ? colorsUsed * 4 : (bpp <= 8 ? (1 << bpp) * 4 : 0);
                int offset = 14 + headerSize + masks + palette;
                var bmp = new byte[14 + dib.Length];
                bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
                BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
                BitConverter.GetBytes(offset).CopyTo(bmp, 10);
                Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
                var frame = new BmpBitmapDecoder(new MemoryStream(bmp), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                frame.Freeze();
                return frame;
            }
            catch (Exception ex) { Log.Write(ex); return null; }
        }

        /// <summary>A 32-bit bottom-up CF_DIB for apps that don't read PNG from the clipboard.</summary>
        static byte[] PngToDib(byte[] png)
        {
            var frame = BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var bgr = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
            int w = bgr.PixelWidth, h = bgr.PixelHeight, stride = w * 4;
            var px = new byte[stride * h];
            bgr.CopyPixels(px, stride, 0);
            var dib = new byte[40 + px.Length];
            using (var bw = new BinaryWriter(new MemoryStream(dib)))
            {
                bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((short)1); bw.Write((short)32); bw.Write(0);
                bw.Write(px.Length); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                for (int y = h - 1; y >= 0; y--) bw.Write(px, y * stride, stride); // DIBs are stored bottom-up
            }
            return dib;
        }

        // ---------- writing ----------

        /// <summary>Puts an item on the clipboard. Never blocks the UI thread; gives up (false) if the clipboard stays busy.</summary>
        public async Task<bool> PutAsync(ClipItem item, bool plainText)
        {
            var p = await PrepareAsync(item, plainText, false);
            return p != null && await PutAsync(p);
        }

        /// <summary>
        /// Reads what an item needs from disk (a picture's PNG off the UI thread). Null when the picture file is gone.
        /// quiet: also ask clipboard history and other clipboard tools not to record it (multi-select paste).
        /// </summary>
        public async Task<Prepared> PrepareAsync(ClipItem item, bool plainText, bool quiet)
        {
            var p = new Prepared { Kind = item.Kind, Files = item.Files, Quiet = quiet };
            switch (item.Kind)
            {
                case ItemKind.Text:
                    p.Text = store.GetText(item);
                    if (!plainText)
                    {
                        if (item.HasHtml) p.Html = store.GetExtra(item, ".html");
                        if (item.HasRtf) p.Rtf = store.GetExtra(item, ".rtf");
                    }
                    break;
                case ItemKind.Image:
                    string path = store.FilePath(item, ".png");
                    p.Path = path;
                    if (!plainText) p.Png = await Task.Run(() => ReadPicture(path));
                    else if (!File.Exists(path)) return null;
                    if (!plainText && p.Png == null) return null;
                    break;
            }
            return p;
        }

        /// <summary>
        /// A picture's PNG, or null when it can't be pasted: the picture is only promised on the clipboard, so a bad
        /// file must be caught here, before Ctrl+V is sent, not when an app asks for it.
        /// </summary>
        static byte[] ReadPicture(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var png = File.ReadAllBytes(path);
                int w, h;
                using (var ms = new MemoryStream(png))
                {
                    var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                    w = frame.PixelWidth; h = frame.PixelHeight;
                }
                // The bitmap for old apps is one array of w * h * 4 bytes, which .NET caps below 2 GB.
                if (w <= 0 || h <= 0 || 40L + 4L * w * h > int.MaxValue - 64)
                {
                    Log.Write("Paste: the picture is too big to put on the clipboard (" + w + " x " + h + ")");
                    return null;
                }
                return png;
            }
            catch (Exception ex) { Log.Write("Paste: couldn't read the picture " + path + ": " + ex.Message); return null; }
        }

        /// <summary>
        /// After an app took a picture: waits until it has stopped reading (apps that use OLE open the clipboard once
        /// per format) and closed the clipboard, so the next item doesn't replace the picture halfway through.
        /// </summary>
        public async Task SettleAsync(Prepared p)
        {
            const int QuietMs = 250, MaxMs = 1500;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < MaxMs)
            {
                bool quiet = unchecked(Environment.TickCount - p.LastReadTick) >= QuietMs;
                IntPtr open = Win32Clipboard.GetOpenClipboardWindow();
                if (quiet && (open == IntPtr.Zero || open == owner)) return;
                await Task.Delay(20);
            }
        }

        /// <summary>Plain text, ready for PutAsync (multi-select paste).</summary>
        public Prepared PrepareText(string text, bool quiet) { return new Prepared { Kind = ItemKind.Text, Text = text, Quiet = quiet }; }

        /// <summary>
        /// A file list that is only promised, kept out of clipboard history, ready for PutAsync (multi-select paste).
        /// FilesRead completes when the app being pasted into takes it; an app that can't use files never does.
        /// </summary>
        public Prepared PreparePromisedFiles(string[] files) { return new Prepared { Kind = ItemKind.Files, Files = files, Quiet = true, FilesPromised = true }; }

        /// <summary>Puts a prepared item on the clipboard. Never blocks the UI thread; gives up (false) if the clipboard stays busy.</summary>
        public async Task<bool> PutAsync(Prepared p)
        {
            IntPtr o = owner;
            DelayedPicture picture = null;
            if (p.Png != null)
            {
                byte[] png = p.Png;
                // Built off the UI thread right away, so an old app asking for the bitmap rarely has to wait.
                // Nothing waits for it before the paste: apps that read the PNG never use it.
                var dib = Task.Run(() =>
                {
                    try { return PngToDib(png); }
                    catch (Exception ex) { Log.Write("Paste: couldn't build the picture's bitmap: " + ex.Message); return null; }
                });
                picture = new DelayedPicture { Png = png, Dib = dib, Owner = p };
            }
            return await OnClipboardThread(() =>
            {
                if (!Win32Clipboard.Open(o)) return false;
                try
                {
                    // ClipVault's listener window becomes the owner. If it owned a promised picture before, this
                    // sends it WM_DESTROYCLIPBOARD (and waits for it), which forgets that picture.
                    Win32Clipboard.EmptyClipboard();
                    Win32Clipboard.SetBytes(FmtSelf, new byte[] { 1 });
                    if (p.Quiet)
                    {
                        Win32Clipboard.SetBytes(FmtCanInclude, BitConverter.GetBytes(0));
                        Win32Clipboard.SetBytes(FmtExclude, new byte[] { 0 });
                    }
                    switch (p.Kind)
                    {
                        case ItemKind.Text:
                            Win32Clipboard.SetString(Win32Clipboard.CF_UNICODETEXT, p.Text ?? "", Encoding.Unicode);
                            if (p.Html != null) Win32Clipboard.SetString(FmtHtml, p.Html, Encoding.UTF8);
                            if (p.Rtf != null) Win32Clipboard.SetString(FmtRtf, p.Rtf, Encoding.Default);
                            break;
                        case ItemKind.Image:
                            // The file path goes along as text: apps that can't take a picture
                            // (Notepad, terminals, plain text boxes) paste the image's location instead.
                            Win32Clipboard.SetString(Win32Clipboard.CF_UNICODETEXT, p.Path, Encoding.Unicode);
                            if (picture != null)
                            {
                                // Promised only: the listener window sets the PNG, or builds the bitmap, when an app reads it.
                                delayed = picture;
                                Win32Clipboard.SetDelayed(FmtPng);
                                Win32Clipboard.SetDelayed(Win32Clipboard.CF_DIB);
                                // The data itself was checked in ReadPicture; this checks the promise was taken.
                                if (!Win32Clipboard.Has(FmtPng) || !Win32Clipboard.Has(Win32Clipboard.CF_DIB))
                                {
                                    Log.Write("Paste: the picture did not make it onto the clipboard");
                                    return false;
                                }
                            }
                            break;
                        case ItemKind.Files:
                            if (p.FilesPromised)
                            {
                                delayedFiles = new DelayedFiles { Hdrop = Win32Clipboard.FilesBytes(p.Files), Owner = p };
                                Win32Clipboard.SetDelayed(Win32Clipboard.CF_HDROP);
                                if (!Win32Clipboard.Has(Win32Clipboard.CF_HDROP)) { Log.Write("Paste: the file list did not make it onto the clipboard"); return false; }
                            }
                            else Win32Clipboard.SetFiles(p.Files);
                            Win32Clipboard.SetBytes(FmtDropEffect, BitConverter.GetBytes(1)); // copy, not move
                            break;
                    }
                    return true;
                }
                finally { Win32Clipboard.CloseClipboard(); }
            }, WriteTimeoutMs, "write");
        }

        /// <summary>Puts plain text on the clipboard without adding it to any history (multi-select paste).</summary>
        public Task<bool> PutTextAsync(string text) { return PutAsync(PrepareText(text, true)); }
    }
}
