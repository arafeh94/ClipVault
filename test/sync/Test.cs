using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipVault;
using MyAppsSdk;

/// <summary>Stands in for My Apps: gives the app a key of this person's account.</summary>
sealed class PretendStore
{
    public readonly string Pipe = "MyApps.clipvault-test." + Guid.NewGuid().ToString("N"); public string Who; readonly string machine; public readonly ManualResetEvent Go = new ManualResetEvent(true);
    public PretendStore(string machine, string who) { this.machine = machine; Who = who; new Thread(Serve) { IsBackground = true }.Start(); }
    void Serve()
    {
        while (true)
            using (var p = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 1))
                try
                {
                    p.WaitForConnection(); if (new StreamReader(p, new UTF8Encoding(false)).ReadLine() == null) continue; Go.WaitOne();
                    var b = Encoding.UTF8.GetBytes(T.Control("/key?who=" + Who + "&machine=" + machine) + "\n"); p.Write(b, 0, b.Length); p.WaitForPipeDrain();
                }
                catch (IOException) { }
    }
}

sealed class Pc
{
    public Store Store; public SyncService Sync; public readonly PretendStore MyApps; readonly string root; public string Exe = Assembly.GetExecutingAssembly().Location;
    public Pc(string name, string who) { root = Path.Combine(T.Root, name); MyApps = new PretendStore(name, who); Open(); }
    public void Open() { T.Ui(() => { Store = new Store(root); Store.Load(); Sync = new SyncService(Store, new CloudOptions { Server = T.Server, MyApps = Exe, MyAppsPipe = MyApps.Pipe }); Sync.Start(); }); }
    public void Close() { T.Ui(() => Sync.Dispose()); }
    public void SignIn() { T.Ui(() => { var go = Sync.SignIn(); }); T.Until(null, () => Sync.State == SyncState.SignedIn); }
    public ClipItem Pin(string text, string tag = null) { ClipItem i = null; T.Ui(() => { i = Store.AddText(text, null, null); Store.SetPin(i, true, tag); }); return i; }
    public ClipItem PinPicture(int w, int h, System.Drawing.Color c)
    {
        byte[] png; using (var b = new System.Drawing.Bitmap(w, h)) using (var ms = new MemoryStream()) { b.SetPixel(3, 3, c); b.Save(ms, System.Drawing.Imaging.ImageFormat.Png); png = ms.ToArray(); }
        ClipItem i = null; T.Ui(() => { i = Store.AddPreparedImage(Store.PrepareImage(png, w, h)); Store.SetPin(i, true, null); }); return i;
    }
    public ClipItem ById(string id) { return Store.Index.Items.FirstOrDefault(i => i.Id == id && i.Pinned); }
    public ClipItem Item(string text) { return Store.Index.Items.FirstOrDefault(i => Store.GetText(i) == text); }
    public bool Has(string text) { var i = Item(text); return i != null && i.Pinned; }
    public bool Quiet { get { return Sync.Status == CloudStatus.UpToDate && Sync.NotSent == 0; } }
    /// <summary>Everything that should be the same everywhere, in words.</summary>
    public string All()
    {
        Func<string, string> folder = id => { var f = Store.FindFolder(id); return f == null ? "-" : Store.FolderPath(f); };
        return string.Join("\n", Store.Index.Items.Where(i => i.Pinned && i.Kind != ItemKind.Files).Select(i => i.Id + " " + (Store.GetText(i) ?? "").Length + " " + i.Hash + " tag " + (i.Tag ?? "-").ToLowerInvariant() + " in " + folder(i.FolderId) + " note " + (i.Note ?? "-"))
            .Concat(Store.Index.Tags.Select(t => "tag " + t.ToLowerInvariant() + " " + Store.TagId(t) + " " + (Store.TagIcon(t) ?? "-"))).Concat(Store.Index.Folders.Select(f => "folder " + folder(f.Id) + " " + f.Id + " " + (Store.TabOf(f) ?? "-").ToLowerInvariant())).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }
}

static class T
{
    public static string Root, Server, control; static Dispatcher ui; static int passed;
    public static string Control(string path) { using (var w = new WebClient { Encoding = Encoding.UTF8 }) return w.DownloadString(control + path); }
    public static void Ui(Action a) { ui.Invoke(a); }
    static TResult Ask<TResult>(Func<TResult> f) { return ui.Invoke(f); }
    static void Check(string what, bool ok) { if (!ok) throw new Exception("FAILED: " + what); passed++; Console.WriteLine("ok " + what); }
    public static void Until(string what, Func<bool> f, int seconds = 20)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds); while (!Ask(f)) { if (DateTime.UtcNow > end) throw new Exception("Waited for: " + (what ?? "signing in")); Thread.Sleep(20); } if (what != null) Check(what, true);
    }
    static void Same(string what, params Pc[] pcs)
    {
        try { Until(what, () => pcs.All(p => p.Quiet) && pcs.Select(p => p.All()).Distinct().Count() == 1); }
        catch (Exception) { foreach (var p in pcs) Console.WriteLine("--- " + Ask(() => p.Sync.Status + " " + p.Sync.NotSent + "\n" + p.All())); throw; }
    }

    [STAThread]
    static int Main(string[] a)
    {
        Root = a[0]; Server = a[1]; control = a[2]; Log.Folder = Root; ServicePointManager.DefaultConnectionLimit = 20; var code = 1;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; ui = app.Dispatcher;
        using (var s = typeof(Store).Assembly.GetManifestResourceStream("Styles.xaml")) app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(s)); Theme.Apply();
        new Thread(() =>
        {
            try { Run(); if (a.Length > 3) Shots(a[3]); Console.WriteLine(passed + " checks pass"); code = 0; } catch (Exception e) { Console.WriteLine(e); }
            app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }) { IsBackground = true }.Start();
        app.Run(); return code;
    }

    static void Run()
    {
        var a = new Pc("pc", "ann"); var b = new Pc("laptop", "ann");
        // Before signing in, both have things. Two of them are the same.
        Ui(() =>
        {
            a.Store.AddTag("Work"); a.Store.SetTagIcon("Work", "glyph:E8EC"); b.Store.AddTag("work"); b.Store.AddTag("Home");
            var f = a.Store.AddFolder("Servers", null, "Work"); var sub = a.Store.AddFolder("Test", f.Id, null); a.Store.AddText("only copied", null, null);
            a.Store.MoveToFolder(a.Pin("ssh \u0645\u0631\u062d\u0628\u0627 \ud83d\ude00"), sub.Id);
        });
        a.Pin("the same text", "Work"); b.Pin("the same text", "Home"); a.Pin("from the pc", "Work"); b.Pin("from the laptop", "work"); a.Pin(new string('x', 100000)); Ui(() => a.Store.SetNote(a.Item("from the pc"), "why I kept it"));
        Ui(() => b.Store.AddText("from the pc", null, null)); // copied there too, not pinned
        Check("nothing is sent before signing in", a.Sync.State == SyncState.SignedOut && a.Sync.NotSent == 0);
        a.SignIn(); Until("everything pinned is sent", () => a.Quiet); b.SignIn(); Same("both have everything", a, b);
        Check("the same text is there once", Ask(() => a.Store.Index.Items.Count(i => a.Store.GetText(i) == "the same text") == 1 && b.Store.Index.Items.Count(i => b.Store.GetText(i) == "the same text") == 1 && b.Store.Index.Items.Count(i => b.Store.GetText(i) == "from the pc") == 1));
        Check("the two tags became one", Ask(() => a.Store.Index.Tags.Count == 2 && b.Store.Index.Tags.Count == 2 && b.Item("from the laptop").Tag == "work" && a.Item("from the laptop").Tag == "Work"));
        Check("a folder, its tab, a note and a long text arrive", Ask(() => b.Store.FolderPath(b.Store.FindFolder(b.Store.Index.Items.First(i => i.Text.StartsWith("ssh")).FolderId)) == "Servers \u203A Test" && b.Item("from the pc").Note == "why I kept it" && b.Has(new string('x', 100000)) && b.Store.TagIcon("work") == "glyph:E8EC"));
        Check("what was only copied stays here", Ask(() => b.Item("only copied") == null));

        var from = DateTime.UtcNow; a.Pin("a new pin"); Until("a new pin arrives by itself", () => b.Has("a new pin"), 5); Console.WriteLine("   it took " + (int)(DateTime.UtcNow - from).TotalMilliseconds + " ms");
        Ui(() => b.Store.UpdateText(b.Item("a new pin"), "edited")); Until("an edit goes back", () => a.Has("edited"));
        Ui(() => a.Store.SetPin(a.Item("edited"), false, null)); Until("unpinning keeps the text in the history", () => b.Item("edited") != null && !b.Has("edited"));
        Ui(() => a.Store.SetPin(a.Item("edited"), true, "Work")); Until("and pinning again", () => b.Has("edited")); Same("all the same", a, b);
        Ui(() => { a.Store.SetPin(a.Item("edited"), false, null); a.Store.SetPin(a.Item("edited"), true, null); }); Thread.Sleep(800); Same("unpinned and pinned at once stays", a, b); Check("still pinned", Ask(() => a.Has("edited") && b.Has("edited")));
        Ui(() => b.Store.Delete(b.Item("edited"))); Until("deleting removes the text", () => a.Item("edited") == null);
        Ui(() => { a.Store.SetTagIcon("Work", null); a.Store.RenameFolder(a.Store.Index.Folders.First(f => f.Name == "Test"), "Tests"); }); Until("a new folder name and icon", () => b.Store.Index.Folders.Any(f => f.Name == "Tests") && b.Store.TagIcon("work") == null); Same("all the same again", a, b);
        Ui(() => b.Store.DeleteTag("work")); Until("deleting a tag keeps its pins", () => a.Store.Index.Tags.Count == 1 && a.Has("from the pc") && a.Item("from the pc").Tag == null); Same("the same without it", a, b);
        Ui(() => a.Store.DeleteFolder(a.Store.Index.Folders.First(f => f.ParentId == null))); Until("deleting a folder removes what is in it", () => b.Store.Index.Folders.Count == 0 && !b.Store.Index.Items.Any(i => i.Text.StartsWith("ssh"))); Same("the same after it", a, b);

        // Away
        Control("/down"); Until("it says that it is offline", () => a.Sync.Status == CloudStatus.Offline && b.Sync.Status == CloudStatus.Offline, 40); a.Pin("offline here"); b.Pin("offline there"); b.Pin("in both"); a.Pin("in both"); Ui(() => { a.Store.SetNote(a.Item("from the pc"), "older"); }); Thread.Sleep(50); Ui(() => { b.Store.SetNote(b.Item("from the pc"), "newer"); });
        Until("changes wait", () => a.Sync.NotSent == 3 && b.Sync.NotSent == 3); a.Close(); a.Open(); Check("also after closing ClipVault", Ask(() => a.Sync.NotSent == 3 && a.Sync.State == SyncState.SignedIn)); Control("/up");
        Until("and arrive later, the newer one wins", () => a.Has("offline there") && b.Has("offline here") && a.Item("from the pc").Note == "newer" && b.Item("from the pc").Note == "newer", 60); Same("the same after being away", a, b); Check("pinned in both places is there once", Ask(() => a.Store.Index.Items.Count(i => a.Store.GetText(i) == "in both") == 1));

        // Pictures: the original stays where it was pinned, the others get a small copy
        var red = System.Drawing.Color.Red; var pic = a.PinPicture(3200, 1000, red); Until("a pinned picture arrives", () => b.ById(pic.Id) != null); Same("the same with a picture", a, b);
        Check("it arrives small and on white, the original stays", Ask(() => { using (var s = new System.Drawing.Bitmap(b.Store.FilePath(b.ById(pic.Id), ".png"))) using (var o = System.Drawing.Image.FromFile(a.Store.FilePath(pic, ".png"))) return s.Width == 1600 && s.Height == 500 && b.ById(pic.Id).Width == 1600 && s.GetPixel(800, 250).R > 250 && o.Width == 3200; }));
        var came = File.ReadAllBytes(b.Store.FilePath(pic, ".jpg")); Ui(() => b.Store.SetNote(b.ById(pic.Id), "seen")); Until("a note on it goes back", () => a.Store.Index.Items.First(i => i.Id == pic.Id).Note == "seen"); Same("the same with its note", a, b);
        var twice = a.PinPicture(50, 50, red); Until(null, () => b.ById(twice.Id) != null); Ui(() => b.Store.Delete(b.ById(twice.Id))); Until("deleting a picture", () => a.ById(twice.Id) == null);
        for (var i = 1; i <= 20; i++) a.PinPicture(100 + i, 90, red); Until("twenty pictures", () => b.Store.Index.Items.Count(i => i.Pinned && i.Kind == ItemKind.Image) == 21, 60); Same("the same with twenty", a, b);
        // A PC that had a version without pictures: it passed over them
        b.Close(); Ui(() => { foreach (var i in b.Store.Index.Items.Where(x => x.Kind == ItemKind.Image).ToList()) { b.Store.Index.Items.Remove(i); b.Store.Index.Synced.Remove("items/" + i.Id); } b.Store.Settings.PicturesSync = false; b.Store.Save(); b.Store.SaveSettings(); });
        b.Open(); Until("the first start of this version gets them", () => b.Store.Index.Items.Count(i => i.Pinned && i.Kind == ItemKind.Image) == 21, 60); Same("the same after the update", a, b);
        Check("a picture is passed on as it came", File.ReadAllBytes(b.Store.FilePath(pic, ".jpg")).SequenceEqual(came));

        // Many, over several pages, with folders and tags that arrive after what is in them
        Ui(() => a.Store.Batch(() => { a.Store.AddTag("Many"); var f = a.Store.AddFolder("Box", null, "Many"); for (var i = 0; i < 1200; i++) { var x = a.Store.AddText("many " + i, null, null); a.Store.SetPin(x, true, "Many"); a.Store.MoveToFolder(x, f.Id); x.Updated -= TimeSpan.FromHours(2).Ticks; } }));
        Until("1200 pins", () => b.Store.Index.Items.Count(i => i.Pinned && i.Text != null && i.Text.StartsWith("many ")) == 1200, 60); Same("with their folder and tag", a, b);
        var c = new Pc("third", "ann"); c.SignIn(); Same("a new PC gets it all", a, b, c); Check("nothing waits for a folder", Ask(() => c.Store.Index.Unresolved.Count == 0 && c.Store.Index.Items.Count(i => i.FolderId != null && i.Tag == "Many") == 1200));

        a.Pin(new string('\u0645', 300000)); Until("too big is told, not sent", () => a.Sync.TooBig == 1 && a.Quiet); Ui(() => a.Store.Delete(a.Store.Index.Items.First(i => i.Pinned && i.Text != null && i.Text.Length == 2000 && i.Text[0] == '\u0645'))); Until("until it is gone", () => a.Sync.TooBig == 0);

        // Signing out
        var had = Ask(() => a.All()); Ui(() => { var go = a.Sync.SignOut(); }); Until("signing out", () => a.Sync.State == SyncState.SignedOut && !a.Store.Settings.SyncEnded); Check("keeps every pin", Ask(() => a.All()) == had);
        Ui(() => a.Store.Delete(a.Item("offline here"))); a.Pin("while signed out"); a.SignIn(); Until("what changed meanwhile is sent, also what was deleted", () => b.Has("while signed out") && b.Item("offline here") == null && c.Item("offline here") == null, 40); Same("the same again", a, b, c);
        Control("/sign-out-others?who=ann"); Until("signed out from another device is told", () => b.Sync.State == SyncState.SignedOutElsewhere && b.Has("while signed out")); b.Close(); b.Open(); Check("also after a restart", Ask(() => b.Sync.State == SyncState.SignedOutElsewhere));
        b.MyApps.Who = "nobody"; Ui(() => { var go = b.Sync.SignIn(); }); Until("saying no in My Apps", () => b.Sync.State == SyncState.SignedOutElsewhere && b.Sync.Problem == null); b.MyApps.Who = "ann"; b.SignIn(); Until("and in again", () => b.Quiet && !b.Store.Settings.SyncEnded, 40);
        var other = new Pc("other", "bob"); other.SignIn(); Until("another person gets nothing of it", () => other.Quiet && other.Store.Index.Items.Count == 0);

        var raw = File.ReadAllText(Path.Combine(b.Store.Root, "sync", "cloud.dat"), Encoding.GetEncoding(28591)); Check("the key on this PC is encrypted", !raw.Contains("ma_") && !File.ReadAllText(Path.Combine(b.Store.Root, "settings.json")).Contains("ma_"));
        from = DateTime.UtcNow; a.Close(); b.Close(); c.Close(); other.Close(); Check("closing is quick", (DateTime.UtcNow - from).TotalSeconds < 5); Check("no surprises in the server", Control("/errors") == "none");
        var log = Path.Combine(Root, "log.txt"); var odd = File.Exists(log) ? File.ReadAllLines(log).Where(l => l.Contains("Exception") || l.Contains("unknown")).ToList() : new List<string>(); foreach (var l in odd) Console.WriteLine(l); Check("no surprises in ClipVault", odd.Count == 0);
    }

    static void Shots(string folder)
    {
        var pc = new Pc("shots", "Sam"); SettingsPage page = null; Window w = null;
        Ui(() =>
        {
            page = new SettingsPage(pc.Store, pc.Sync); page.Refresh(); w = new Window { Left = -20000, Top = 0, Width = 380, Height = 900, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, Content = page.Root, Background = Theme.IsDark ? new SolidColorBrush(Color.FromRgb(0x1f, 0x1f, 0x1f)) : Brushes.WhiteSmoke }; w.Show();
        });
        Func<string, Button> button = n => (Button)page.Root.FindName(n); Action<string> press = n => Ui(() => button(n).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Action<string> shot = name => { Thread.Sleep(400); Ui(() =>
        {
            w.UpdateLayout(); DependencyObject card = (DependencyObject)page.Root.FindName("SyncAbout"); while (!(card is Border)) card = VisualTreeHelper.GetParent(card); var e = (FrameworkElement)card;
            var at = e.TransformToAncestor(w).Transform(new Point()); var v = new DrawingVisual(); using (var d = v.RenderOpen()) { d.DrawRectangle(w.Background, null, new Rect(0, 0, e.ActualWidth + 24, e.ActualHeight + 24)); d.DrawRectangle(new VisualBrush(e), null, new Rect(12, 12, e.ActualWidth, e.ActualHeight)); }
            var b = new RenderTargetBitmap((int)((e.ActualWidth + 24) * 2), (int)((e.ActualHeight + 24) * 2), 192, 192, PixelFormats.Pbgra32); b.Render(v); var p = new PngBitmapEncoder(); p.Frames.Add(BitmapFrame.Create(b)); using (var s = File.Create(Path.Combine(folder, name + ".png"))) p.Save(s);
        }); };
        shot("1-signed-out"); pc.MyApps.Go.Reset(); press("SyncSignIn"); shot("3-waiting"); pc.MyApps.Go.Set(); Until("the page shows who is signed in", () => button("SyncSignOut").IsVisible && pc.Quiet); shot("4-signed-in");
        Control("/down"); pc.Pin("one"); pc.Pin("two"); pc.Pin("three"); Until(null, () => pc.Sync.Status == CloudStatus.Offline && pc.Sync.NotSent == 3, 40); shot("5-offline"); Control("/up"); Until(null, () => pc.Quiet, 60);
        Control("/phone?who=Sam"); Control("/sign-out-others?who=Sam"); Until("the page shows that it was signed out", () => pc.Sync.State == SyncState.SignedOutElsewhere && button("SyncSignIn").IsVisible); shot("7-signed-out-elsewhere"); pc.Close();
        pc.Exe = Path.Combine(Root, "none.exe"); pc.Open(); Ui(() => { page = new SettingsPage(pc.Store, pc.Sync); page.Refresh(); w.Content = page.Root; }); shot("2-no-my-apps"); Ui(() => w.Close()); pc.Close();
    }
}
