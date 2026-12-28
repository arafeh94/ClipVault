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
    public readonly string Pipe = "MyApps.clipvault-test." + Guid.NewGuid().ToString("N"); public string Who; public volatile string Last; readonly string machine; public readonly ManualResetEvent Go = new ManualResetEvent(true);
    public PretendStore(string machine, string who) { this.machine = machine; Who = who; new Thread(Serve) { IsBackground = true }.Start(); }
    void Serve()
    {
        while (true)
            using (var p = new NamedPipeServerStream(Pipe, PipeDirection.InOut, 1))
                try
                {
                    p.WaitForConnection(); var line = new StreamReader(p, new UTF8Encoding(false)).ReadLine(); if (line == null) continue; Last = line; Go.WaitOne();
                    var b = Encoding.UTF8.GetBytes(T.Control("/key?who=" + Who + "&machine=" + machine) + "\n"); p.Write(b, 0, b.Length); p.WaitForPipeDrain();
                }
                catch (IOException) { }
    }
}

sealed class Pc
{
    public Store Store; public SyncService Sync; public readonly PretendStore MyApps; readonly string root; public readonly string Name; public string Exe = Assembly.GetExecutingAssembly().Location;
    public readonly List<string> Pages = new List<string>();
    public Pc(string name, string who, string myApps = null) { Name = name; Exe = myApps ?? Exe; root = Path.Combine(T.Root, name); MyApps = new PretendStore(name, who); Open(); }
    public void Open() { T.Ui(() => { Store = new Store(root); Store.Load(); Sync = new SyncService(Store, new CloudOptions { Server = T.Server, MyApps = Exe, MyAppsPipe = MyApps.Pipe, OpenPage = Pages.Add }); T.ManyDevices(); Sync.Start(); Running.Add(this); }); }
    public void Close() { T.Ui(() => { Running.Remove(this); Sync.Dispose(); }); }
    /// <summary>Said when a check fails.</summary>
    public static readonly List<Pc> Running = new List<Pc>();
    public void SignIn() { T.Ui(() => { var go = Sync.SignIn(); }); T.Until(null, () => Sync.State == SyncState.SignedIn); }
    public ClipItem Pin(string text, string tag = null) { ClipItem i = null; T.Ui(() => { i = Store.AddText(text, null, null); Store.SetPin(i, true, tag); }); return i; }
    /// <summary>Copied by hand on this PC: what the clipboard tells ClipVault.</summary>
    public ClipItem Copy(string text) { ClipItem i = null; T.Ui(() => { i = Store.AddText(text, null, null); Sync.Copied(i); }); return i; }
    public ClipItem PinPicture(int w, int h, System.Drawing.Color c) { ClipItem i = null; T.Ui(() => { i = Store.AddPreparedImage(Picture(w, h, c)); Store.SetPin(i, true, null); }); return i; }
    public ClipItem Picture(int w, int h, System.Drawing.Color c)
    {
        byte[] png; using (var b = new System.Drawing.Bitmap(w, h)) using (var ms = new MemoryStream()) { b.SetPixel(3, 3, c); b.Save(ms, System.Drawing.Imaging.ImageFormat.Png); png = ms.ToArray(); }
        return Store.PrepareImage(png, w, h);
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
    /// <summary>The SDK allows eight connections, enough for the one device a program is. Here each pretend device keeps one open.</summary>
    public static void ManyDevices() { ServicePointManager.FindServicePoint(new Uri(Server)).ConnectionLimit = 60; }
    public static void Ui(Action a) { ui.Invoke(a); }
    static TResult Ask<TResult>(Func<TResult> f) { return ui.Invoke(f); }
    static void Check(string what, bool ok) { if (!ok) throw new Exception("FAILED: " + what); passed++; Console.WriteLine("ok " + what); }
    public static void Until(string what, Func<bool> f, int seconds = 20)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds); while (!Ask(f)) { if (DateTime.UtcNow > end) throw new Exception(Ask(() => string.Join("\n", Pc.Running.Select(p => p.Name + ": " + p.Sync.Status + " " + p.Sync.NotSent + " | " + (Synced(p.Store) + new string(' ', 300)).Substring(0, 300).Trim()).ToArray())) + "\n" + "Waited for: " + (what ?? "signing in")); Thread.Sleep(20); } if (what != null) Check(what, true);
    }
    static void Same(string what, params Pc[] pcs)
    {
        try { Until(what, () => pcs.All(p => p.Quiet) && pcs.Select(p => p.All()).Distinct().Count() == 1); }
        catch (Exception) { foreach (var p in pcs) Console.WriteLine("--- " + Ask(() => p.Sync.Status + " " + p.Sync.NotSent + "\n" + p.All())); throw; }
    }

    [STAThread]
    static int Main(string[] a)
    {
        Root = a[0]; Server = a[1]; control = a[2]; if (Server == "clipboard") { var to = new StreamWriter(control) { AutoFlush = true }; Console.SetOut(to); } Log.Folder = Root; ServicePointManager.DefaultConnectionLimit = 20; var code = 1;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; ui = app.Dispatcher;
        using (var s = typeof(Store).Assembly.GetManifestResourceStream("Styles.xaml")) app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(s)); Theme.Apply();
        new Thread(() =>
        {
            try { if (a[1] == "clipboard") RealClipboard(); else Run(); if (a.Length > 3) { Panel(a[3]); Shots(a[3]); } Console.WriteLine(passed + " checks pass"); code = 0; } catch (Exception e) { Console.WriteLine(e); }
            app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }) { IsBackground = true }.Start();
        app.Run(); return code;
    }

    static string Show(IEnumerable<ClipItem> items, string tab = Listing.All, string folder = null, bool searching = false)
    {
        return string.Join(", ", Listing.Items(items, tab, folder, searching).Select(i => i.Text ?? i.Id).ToArray());
    }

    /// <summary>What a tab shows, without a window or a server.</summary>
    static void Lists()
    {
        long now = Store.Now, day = TimeSpan.FromDays(1).Ticks;
        Func<string, long, ClipItem> copy = (t, at) => new ClipItem { Id = t, Text = t, Hash = t, Created = now + at };
        Func<string, long, ClipItem> pin = (t, at) => { var i = copy(t, at); i.Pinned = true; return i; };
        var photo = pin("photo", -80 * day); photo.Kind = ItemKind.Image; var file = copy("file", -3); file.Kind = ItemKind.Files; var tagged = pin("tagged", -2); tagged.Tag = "Work"; var inside = pin("in it", -5 * day); inside.FolderId = "f";
        var all = new List<ClipItem> { pin("own pin", -1), copy("before", -20), tagged, inside, photo, file, copy("last week", -8 * day) };
        Check("All: the history, then the pins", Show(all) == "file, before, last week, own pin, photo");
        Check("Text, Images and Files", Show(all, Listing.Text) == "before, last week, own pin" && Show(all, Listing.Images) == "photo" && Show(all, Listing.Files) == "file");
        Check("a tag's tab and a folder", Show(all, "Work") == "tagged" && Show(all, Listing.All, "f") == "in it"); Check("search finds everything once", Show(all, searching: true) == "file, before, last week, own pin, tagged, in it, photo");
    }

    /// <summary>The history of an older version, with pictures that had come to it.</summary>
    static void Older()
    {
        var root = Path.Combine(Root, "older"); var s = new Store(root); long now = Store.Now;
        File.WriteAllText(Path.Combine(root, "index.json"), "{\"Items\":[{\"Id\":\"copy\",\"Kind\":0,\"Created\":" + (now - 10) + ",\"Pinned\":false,\"Hash\":\"T:1\",\"Text\":\"copy\"}," +
            string.Join(",", new[] { "own", "came", "let-go" }.Select((id, n) => "{\"Id\":\"" + id + "\",\"Kind\":1,\"Created\":" + (9 - n) + ",\"Pinned\":" + (id == "let-go" ? "false" : "true") + ",\"Hash\":\"I:" + id + "\",\"Note\":\"why\",\"Updated\":8,\"PinnedAt\":" + now + ",\"Arrived\":" + (id == "came" ? now : 0) + "}").ToArray()) + "],\"Tags\":[\"Work\"],\"Folders\":[]}");
        File.WriteAllText(Path.Combine(root, "settings.json"), "{\"MaxItems\":500,\"ArrivalsShown\":true,\"PicturesSync\":true}"); foreach (var id in new[] { "came", "let-go" }) foreach (var ext in new[] { ".png", ".jpg" }) File.WriteAllText(Path.Combine(root, "items", id + ext), "x");
        s.Load(); Check("an older history opens whole", s.Index.Items.Count == 4 && s.Index.Tags.Count == 1 && s.Index.Items[1].Note == "why" && s.Index.Items[1].Updated == 8 && s.Settings.SyncCopies && !s.Settings.CopiesSync);
        Check("what had come is where its copy time puts it, nothing is on top", Show(s.Index.Items) == "copy, let-go, own, came" && Synced(s) == ""); s.Save(); s = new Store(root); s.Load(); Check("and it stays, with its files", s.Index.Items.Count == 4 && Directory.GetFiles(s.ItemsDir).Length == 4);
    }

    /// <summary>What b gets from a while both are signed in: pins are only with the pins.</summary>
    static void Pins(Pc a, Pc b)
    {
        long day = TimeSpan.FromDays(1).Ticks; ClipItem sent = null; Func<string> top = () => Show(b.Store.Index.Items.Where(i => !i.Pinned));
        Ui(() => { a.Store.ClearUnpinned(); b.Store.ClearUnpinned(); b.Store.AddText("copied here", null, null); var f = a.Store.AddFolder("Letters", null, "Work"); sent = a.Store.AddText("sent", null, null); sent.Created = Store.Now - 90 * day; a.Store.SetPin(sent, true, "Work"); a.Store.MoveToFolder(sent, f.Id); });
        a.Pin("sent too"); Until("a pin with a tag and a folder arrives", () => b.Has("sent too") && b.Has("sent") && b.Item("sent").FolderId != null && b.Item("sent").Tag != null);
        Check("pins come after the history, by when they were copied", Ask(() => Show(b.Store.Index.Items).StartsWith("copied here, sent too, ") && b.Item("sent").Created == sent.Created)); Check("and are not on Synced", Ask(() => Synced(a.Store) + Synced(b.Store)) == "");
        Ui(() => { b.Store.AddText("both", null, null); b.Store.AddText("last", null, null); }); a.Pin("both"); Until("what was only copied here becomes that pin", () => b.Has("both")); Check("once", Ask(top) == "last, copied here" && Ask(() => b.Store.Index.Items.Count(i => i.Text == "both")) == 1);
        Ui(() => a.Store.SetPin(a.Item("both"), false, null)); Until("unpinned there, it is a copy like others", () => !b.Has("both")); Check("where it was copied", Ask(top) == "last, both, copied here");
        Ui(() => b.Store.ClearUnpinned()); Check("Clear all keeps the pins", Ask(() => b.Has("sent") && b.Item("both") == null)); Thread.Sleep(700); Same("and changes nothing elsewhere", a, b);
        Ui(() => { a.Store.Delete(a.Item("sent too")); a.Store.DeleteFolder(a.Store.Index.Folders.First(f => f.Name == "Letters")); }); Until("tidied up", () => !b.Has("sent") && !b.Has("sent too"));
    }

    static string Synced(Store s) { return string.Join(", ", Listing.Copies(s).Select(i => i.Text ?? "[" + i.Width + "]").ToArray()); }

    /// <summary>What is copied on one device goes to the Synced tab of the others.</summary>
    static void Copies()
    {
        var a = new Pc("copy-a", "cat"); var b = new Pc("copy-b", "cat"); Func<Pc, string> on = p => Ask(() => Synced(p.Store)); Func<Pc, int> files = p => Directory.GetFiles(Path.Combine(T.Root, p.Name, "items")).Length;
        a.Copy("before signing in"); Thread.Sleep(600); a.SignIn(); b.SignIn(); Until(null, () => a.Quiet && b.Quiet); Check("old copies are not sent", on(b) == "");
        // A device seen from the wire
        var wire = new List<CloudChange>(); var raw = new Cloud(new CloudOptions { Package = "com.arafeh.clipvault", Folder = Path.Combine(Root, "raw"), Server = Server, MyApps = Assembly.GetExecutingAssembly().Location, MyAppsPipe = new PretendStore("raw", "cat").Pipe });
        raw.Changed += l => { lock (wire) wire.AddRange(l); }; ManyDevices(); raw.Start(); raw.SignIn().Wait(); Func<Func<CloudChange, bool>, int> seen = f => { lock (wire) return wire.Count(f); }; Action<string, string> put = (id, text) => raw.Save(id, text);
        Func<string, string, long, string> doc = (type, rest, at) => "{\"kind\":\"copy\",\"type\":\"" + type + "\"," + rest + ",\"copied\":" + at + "}";

        var from = DateTime.UtcNow; a.Copy("one"); Until("a copied text is on Synced on the other PC", () => Synced(b.Store) == "one", 5); Console.WriteLine("   it took " + (int)(DateTime.UtcNow - from).TotalMilliseconds + " ms");
        Check("not in its history, not on Synced here, not pinned", Ask(() => b.Item("one") == null && Synced(a.Store) == "" && a.Item("one") != null && !a.Has("one")));
        Until(null, () => seen(c => true) == 1); string me = Ask(() => a.Store.Copies.Sender); Check("in the agreed form", System.Text.RegularExpressions.Regex.IsMatch(me, "^[0-9a-f]{8}$") && wire[0].Id == "c:" + me + ":0" && wire[0].Text == "{\"kind\":\"copy\",\"copied\":" + Ask(() => a.Item("one").Created) + ",\"type\":\"text\",\"text\":\"one\"}");
        b.Copy("two \u0645\u0631\u062d\u0628\u0627"); Until("and the other way", () => Synced(a.Store) == "two \u0645\u0631\u062d\u0628\u0627"); Check("each has only the other's", on(b) == "one");
        var red = System.Drawing.Color.Red; ClipItem pic = null; Ui(() => { pic = a.Store.AddPreparedImage(a.Picture(3200, 1000, red)); var w = System.Diagnostics.Stopwatch.StartNew(); a.Sync.Copied(pic); Check("noting a copied picture takes no time", w.ElapsedMilliseconds < 20); });
        Until("a copied picture arrives, small", () => Synced(b.Store) == "[1600], one"); Check("with its files, the original stays", files(b) == 2 && Ask(() => { using (var o = System.Drawing.Image.FromFile(a.Store.FilePath(pic, ".png"))) return o.Width == 3200; }));
        Until(null, () => seen(c => c.Id == "c:" + me + ":1") == 1); Check("in the agreed form too", wire.Last().Text.Contains("\"type\":\"image\"") && wire.Last().Text.Contains("\"hash\":\"" + pic.Hash.Substring(2).ToLowerInvariant() + "\"") && !wire.Last().Text.Contains("\"text\":"));
        ClipItem file = null; Ui(() => { file = a.Store.AddFiles(new[] { "C:\\nothing.txt" }); a.Sync.Copied(file); }); a.Copy(new string('\u0645', 300000)); a.Copy(new string('y', 100000)); Until("a long text arrives", () => b.Store.Copies.Items.Count == 3 && b.Store.GetText(b.Store.Copies.Items[0]).Length == 100000); Check("files and what is too big don't", Ask(() => a.Store.Copies.Sent.Count == 3));

        int sent = seen(c => true); a.Copy("again"); a.Copy("again"); Until(null, () => Synced(b.Store).StartsWith("again, ")); a.Copy("again"); Thread.Sleep(900); Check("twice in a moment is sent once", seen(c => true) == sent + 1);
        a.Copy("one"); Until("copied again later it goes up", () => Synced(b.Store).StartsWith("one, again, ") && b.Store.Copies.Items.Count == 4); Until(null, () => seen(c => c.Id == "c:" + me + ":0") == 2);
        Ui(() => b.Store.AddText("in the history", null, null)); Check("the history is only what was copied here", Ask(() => Show(b.Store.Index.Items)) == "in the history, two \u0645\u0631\u062d\u0628\u0627");

        // Quick copies, the eleventh, a third device
        sent = seen(c => true); Ui(() => { for (var i = 1; i <= 5; i++) a.Copy("quick " + i); }); Until("quick copies arrive in order", () => Synced(b.Store).StartsWith("quick 5, quick 4, quick 3, quick 2, quick 1, one, again, "));
        a.Copy("tenth"); Until(null, () => Synced(b.Store).StartsWith("tenth, ")); Check("ten are there", Ask(() => b.Store.Copies.Items.Count) == 10); a.Copy("eleventh"); Until("the eleventh takes the place of the oldest", () => Synced(b.Store).StartsWith("eleventh, tenth, ") && b.Store.Copies.Items.Count == 10 && !Synced(b.Store).Contains("[1600]"));
        Check("whose files are gone", files(b) == 1); a.Copy("twelfth"); Until(null, () => Synced(b.Store).StartsWith("twelfth, ")); Check("the long text's too", files(b) == 0); Until(null, () => a.Quiet); Check("at most ten in the account", Ask(() => a.Store.Copies.Sent.Select(s => s.Slot).Distinct().Count()) == 10);
        var d = new Pc("copy-c", "cat"); d.SignIn(); Until("a third PC gets the ten newest of both", () => Synced(d.Store) == Synced(b.Store)); d.Copy("from the third"); Until("and sends to both", () => Synced(a.Store).StartsWith("from the third, two ") && Synced(b.Store).StartsWith("from the third, twelfth, ") && b.Store.Copies.Items.Count == 10);
        d.Copy("twelfth"); Until("the same from two devices is there once", () => Synced(b.Store).StartsWith("twelfth, from the third, eleventh, "));

        // Broken things, a clock that is ahead, a device that isn't used any more
        var had = on(a); long now = Store.Now; put("c:0badbad0:0", "not json"); put("c:0badbad0:1", "[]"); put("c:0badbad0:2", doc("film", "\"text\":\"x\"", now)); put("c:0badbad0:3", doc("text", "\"text\":7", now)); put("c:0badbad0:4", doc("image", "\"data\":\"AAAA\",\"hash\":\"ab\"", now)); put("c:0badbad0:5", doc("image", "\"data\":\"?\",\"hash\":\"ab\"", now));
        put("c:0badbad0:6", "{\"kind\":\"copy\",\"type\":\"text\",\"text\":\"x\"}"); put("c:0badbad0:7", "{\"kind\":\"copy\",\"type\":\"text\",\"text\":\"x\",\"copied\":\"soon\"}"); put("c:0badbad0:8", "{\"kind\":\"later\"}"); put("c:0badbad0:10", doc("text", "\"text\":\"x\"", now)); put("c:WRONG:0", doc("text", "\"text\":\"x\"", now));
        put("c:0badbad0:9", doc("text", "\"text\":\"clock ahead\"", now + TimeSpan.FromDays(3).Ticks)); Until("broken things are passed over", () => Synced(a.Store) == "clock ahead, " + had); d.Copy("after it"); Until("a clock that is ahead doesn't stay on top", () => Synced(a.Store).StartsWith("after it, clock ahead, "));
        put("c:01d01d01:0", doc("text", "\"text\":\"forgotten\"", now - TimeSpan.FromDays(31).Ticks)); Until("what is over 30 days old is removed from the account", () => seen(c => c.Id == "c:01d01d01:0" && c.Deleted) > 0);
        raw.Save(new[] { new CloudChange { Id = "c:01d01d01:1", Text = doc("text", "\"text\":\"left behind\"", now - TimeSpan.FromDays(40).Ticks), ChangedAt = DateTime.UtcNow.AddDays(-40) } }); Until("as if right after it was sent", () => seen(c => c.Id == "c:01d01d01:1" && c.Deleted && c.ChangedAt < DateTime.UtcNow.AddDays(-39)) > 0); Check("and not shown", !on(a).Contains("forgotten"));
        raw.Delete("c:0badbad0:9"); Until("what a device takes back goes", () => !Synced(a.Store).Contains("clock ahead"));

        // Pinning, deleting, clearing
        Action<string> pin = t => Ui(() => b.Store.SetPin(Listing.Copies(b.Store).First(i => i.Text == t), true, null)); pin("tenth"); Check("pinning stores it and it leaves Synced", Ask(() => b.Has("tenth")) && !on(b).Contains("tenth")); Until("it becomes a pin where it was copied", () => a.Has("tenth") && d.Has("tenth"));
        Check("and is not on Synced there either", !on(d).Contains("tenth")); Same("the same pins", a, b, d); a.Copy("tenth"); Thread.Sleep(1200); Check("copied again, it is still only a pin", !on(b).Contains("tenth"));
        ClipItem small = null; Ui(() => { small = a.Store.AddPreparedImage(a.Picture(40, 30, red)); a.Sync.Copied(small); }); Until(null, () => Synced(b.Store).StartsWith("[40], ")); Ui(() => { var f = b.Store.AddFolder("Kept", null, null); b.Store.MoveToFolder(Listing.Copies(b.Store).First(), f.Id); }); Until("a picture put in a folder is stored too", () => a.ById(small.Id) != null || a.Store.Index.Items.Any(i => i.Hash == small.Hash && i.Pinned && i.FolderId != null)); Same("the same with it", a, b, d); Check("once", Ask(() => a.Store.Index.Items.Count(i => i.Hash == small.Hash)) == 1);
        Ui(() => a.Store.SetPin(a.Item("tenth"), false, null)); Until(null, () => !b.Has("tenth") && !d.Has("tenth")); Check("unpinned again, it doesn't come back to Synced", !on(b).Contains("tenth") && !on(d).Contains("tenth"));
        b.Copy("eleventh"); pin("eleventh"); Check("pinning what is in the history too pins that", Ask(() => b.Store.Index.Items.Count(i => i.Text == "eleventh" && i.Pinned)) == 1); Ui(() => b.Store.Delete(b.Store.Copies.Items.First(i => i.Text == "quick 5"))); Thread.Sleep(700); Check("deleting hides it only here", !on(b).Contains("quick 5") && on(d).Contains("quick 5") && Ask(() => a.Item("quick 5") != null));
        Ui(() => b.Store.ClearUnpinned()); Check("Clear all of the history leaves Synced", on(b) != ""); had = on(b); b.Close(); b.Open(); Check("the same after a restart", on(b) == had); Until(null, () => b.Quiet); Check("and after hearing from the server", on(b) == had); Ui(() => b.Store.ClearCopies()); Check("clearing Synced empties it here", on(b) == "" && on(d) != "");
        had = on(d); Ui(() => d.Store.Delete(d.Store.Copies.Items[0])); had = on(d); foreach (var p in new[] { b, d }) { p.Close(); p.Store.Settings.CopiesSync = false; p.Store.SaveSettings(); p.Open(); Until(null, () => p.Quiet && p.Store.Settings.CopiesSync); } Thread.Sleep(1000); Check("what was deleted, pinned or pushed out doesn't come back when everything comes again", on(b) == "" && on(d) == had);

        // Away, and closed at once
        Control("/down"); Until(null, () => a.Sync.Status == CloudStatus.Offline && b.Sync.Status == CloudStatus.Offline, 40); for (var i = 1; i <= 12; i++) a.Copy("away " + i); Thread.Sleep(900); a.Copy("just before closing"); a.Close(); a.Open(); Control("/up");
        Until("what fits the newest ten is sent later, also after a restart", () => Synced(b.Store) == "just before closing, " + string.Join(", ", Enumerable.Range(4, 9).Reverse().Select(i => "away " + i).ToArray()), 60); Until(null, () => a.Quiet);

        // The switch
        me = Ask(() => a.Store.Copies.Sender); Ui(() => a.Sync.SyncCopies(false)); Until("switched off, its copies go from the others", () => Synced(b.Store) == ""); Until("and from the account", () => seen(c => c.Deleted && c.Id.StartsWith("c:" + me)) >= 10); sent = seen(c => true); a.Copy("not sent"); Thread.Sleep(900); Check("nothing more is sent", seen(c => true) == sent);
        b.Copy("still received"); Until("it still receives", () => Synced(a.Store).StartsWith("still received, ")); a.Close(); a.Open(); Check("the switch stays off", !Ask(() => a.Store.Settings.SyncCopies)); Ui(() => a.Sync.SyncCopies(true)); a.Copy("on again"); Until("and on again", () => Synced(b.Store).StartsWith("on again"));

        // Signing out
        Ui(() => { var go = a.Sync.SignOut(); }); Until("signing out empties Synced", () => a.Sync.State == SyncState.SignedOut && a.Store.Copies.Items.Count == 0 && a.Store.Copies.Sender == null); Check("the history stays", Ask(() => a.Item("on again") != null)); a.Copy("signed out"); Thread.Sleep(600); a.SignIn(); Until("signed in again it has the others' copies", () => Synced(a.Store).StartsWith("still received, "));
        Until("not its own of before, which go from the account", () => seen(c => c.Deleted && c.Id == "c:" + me + ":0") >= 2); Check("nor on Synced", !on(a).Contains("on again")); a.Copy("someone new"); Until("it sends as someone new", () => Synced(b.Store).StartsWith("someone new")); Check("with another name", Ask(() => a.Store.Copies.Sender) != me);
        // An update from a version that passed over copies
        b.Close(); Ui(() => { b.Store.ClearCopies(); b.Store.Copies.Seen.Clear(); b.Store.SaveCopies(); b.Store.Settings.CopiesSync = false; b.Store.SaveSettings(); }); b.Open(); Until("after updating it gets what was copied before", () => Synced(b.Store).StartsWith("someone new, "));
        raw.Dispose(); a.Close(); b.Close(); d.Close();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetProcessWindowStation();
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr o, int what, StringBuilder to, int size, out int needs);

    /// <summary>What counts as copied, with a real clipboard: that of a window station of its own (see run.py), never the one of whoever uses this PC.</summary>
    static void RealClipboard()
    {
        var name = new StringBuilder(200); int n; GetUserObjectInformation(GetProcessWindowStation(), 2, name, 400, out n); if (name.Length == 0 || name.ToString() == "WinSta0") throw new Exception("This is the clipboard of the person here");
        var got = new List<ClipItem>(); Store s = null; ClipboardService clip = null; Ui(() => { s = new Store(Path.Combine(Root, "clipboard")); s.Load(); clip = new ClipboardService(s); clip.Captured += i => got.Add(i); clip.Start(); });
        Action<string, string, byte[]> app = (text, format, data) => { var t = new Thread(() => { var o = new DataObject(); o.SetText(text); if (format != null) o.SetData(format, new MemoryStream(data)); Clipboard.SetDataObject(o, true); }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); Thread.Sleep(500); };
        app("copied in an app", null, null); Until("a copy in an app counts", () => got.Count == 1 && got[0].Text == "copied in an app");
        app("a password", "CanIncludeInClipboardHistory", new byte[4]); app("another", "ExcludeClipboardContentFromMonitorProcessing", new byte[] { 0 }); Check("private things don't", Ask(() => got.Count == 1 && s.Index.Items.Count == 1));
        ClipItem mine = null; Ui(() => { mine = s.AddText("pasted from ClipVault", null, null); var go = clip.PutAsync(mine, false); }); Thread.Sleep(700); Check("nor what ClipVault pastes", Ask(() => got.Count) == 1);
        Ui(() => clip.Paused = true); app("while paused", null, null); Check("nor anything while saving is paused", Ask(() => got.Count) == 1); Ui(() => clip.Paused = false); app("copied after", null, null); Until("and it goes on", () => got.Count == 2); Ui(clip.Stop);
    }

    static void Run()
    {
        Ui(Lists); Ui(Older);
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
        Pins(a, b);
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
        from = DateTime.UtcNow; a.Close(); b.Close(); c.Close(); other.Close(); Check("closing is quick", (DateTime.UtcNow - from).TotalSeconds < 5); Copies(); Check("no surprises in the server", Control("/errors") == "none");
        var log = Path.Combine(Root, "log.txt"); var odd = File.Exists(log) ? File.ReadAllLines(log).Where(l => l.Contains("Exception") || l.Contains("unknown")).Where(l => !l.Contains("Sync: a copy from another device")).ToList() : new List<string>(); foreach (var l in odd) Console.WriteLine(l); Check("no surprises in ClipVault", odd.Count == 0);
    }

    /// <summary>A made-up picture: hills, or a boat at sea.</summary>
    static ClipItem Photo(Pc pc, bool sea)
    {
        byte[] png;
        using (var b = new System.Drawing.Bitmap(1128, 416)) using (var g = System.Drawing.Graphics.FromImage(b)) using (var ms = new MemoryStream())
        {
            Func<string, System.Drawing.Brush> c = h => new System.Drawing.SolidBrush(System.Drawing.ColorTranslator.FromHtml(h)); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.ColorTranslator.FromHtml(sea ? "#BFD9E6" : "#F3C9A5"));
            if (sea) { g.FillRectangle(c("#4F87A3"), 0, 224, 1128, 120); g.FillRectangle(c("#E9D9B8"), 0, 336, 1128, 80); g.FillPolygon(c("#FFFFFF"), new[] { new System.Drawing.Point(656, 88), new System.Drawing.Point(656, 216), new System.Drawing.Point(600, 216) }); g.FillRectangle(c("#A4553F"), 590, 226, 130, 26); }
            else { g.FillEllipse(c("#FFF3DC"), 784, 88, 136, 136); g.FillEllipse(c("#B98C8E"), -200, 200, 900, 500); g.FillEllipse(c("#B98C8E"), 600, 220, 800, 500); g.FillEllipse(c("#5F5670"), 100, 290, 1000, 500); }
            b.Save(ms, System.Drawing.Imaging.ImageFormat.Png); png = ms.ToArray();
        }
        ClipItem i = null; Ui(() => { i = pc.Store.AddPreparedImage(pc.Store.PrepareImage(png, 1128, 416)); pc.Sync.Copied(i); }); return i;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnableWindow(IntPtr window, bool on);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    /// <summary>The real panel with made-up things, far off the screen. Disabled for Windows, so it can never take the keyboard from whoever uses this PC.</summary>
    static void Panel(string folder)
    {
        var phone = new Pc("phone", "Kim"); var pc = new Pc("panel", "Kim"); PopupWindow w = null; FrameworkElement root = null; var hwnd = IntPtr.Zero;
        Ui(() =>
        {
            foreach (var t in new[] { "Bank", "Code", "Links" }) pc.Store.AddTag(t); pc.Store.SetTagIcon("Bank", "glyph:E72E"); pc.Store.SetTagIcon("Code", "glyph:E756"); pc.Store.SetTagIcon("Links", "glyph:E71B");
            w = new PopupWindow(pc.Store, new ClipboardService(pc.Store), pc.Sync) { ShowActivated = false }; hwnd = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle(); EnableWindow(hwnd, false); w.Show(); root = (FrameworkElement)w.Content;
        });
        Action<int> tab = n => Ui(() => ((RadioButton)((StackPanel)root.FindName("Tabs")).Children[n]).IsChecked = true);
        Action<string> shot = name =>
        {
            foreach (var dark in new[] { true, false })
            {
                Ui(() => { Theme.Force = dark; Theme.Apply(); pc.Store.Batch(() => { }); }); Thread.Sleep(900); // the panel draws its list again, as it does each time it opens
                Ui(() =>
                {
                    w.UpdateLayout(); var at = new Rect(0, 0, root.ActualWidth, root.ActualHeight); var v = new DrawingVisual();
                    using (var d = v.RenderOpen()) { d.DrawRectangle(new SolidColorBrush(dark ? Color.FromRgb(0x1f, 0x1f, 0x1f) : Color.FromRgb(0xf0, 0xf0, 0xf0)), null, at); d.DrawRectangle(new VisualBrush(root), null, at); }
                    var b = new RenderTargetBitmap((int)(at.Width * 2), (int)(at.Height * 2), 192, 192, PixelFormats.Pbgra32); b.Render(v); var p = new PngBitmapEncoder(); p.Frames.Add(BitmapFrame.Create(b)); using (var s = File.Create(Path.Combine(folder, "panel-" + name + (dark ? "-dark" : "-light") + ".png"))) p.Save(s);
                });
            }
        };
        Func<string> says = () => ((UIElement)root.FindName("Empty")).IsVisible ? ((TextBlock)root.FindName("EmptyText")).Text : null; Func<string, Button> button = n => (Button)root.FindName(n); Action<string> press = n => Ui(() => button(n).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        phone.SignIn(); tab(4); Check("Synced asks to sign in", Ask(() => says() == pc.Sync.About && button("EmptySignIn").IsVisible)); shot("synced-signed-out");
        pc.MyApps.Go.Reset(); press("EmptySignIn"); Until("and waits for My Apps", () => says() == "Continue in My Apps" && button("EmptyCancel").IsVisible && !button("EmptySignIn").IsVisible); shot("synced-waiting");
        press("EmptyCancel"); Until("cancel goes back", () => button("EmptySignIn").IsVisible); pc.MyApps.Go.Set(); press("EmptySignIn"); Until("signed in from the tab", () => pc.Quiet && says() != null && says() == "What you copy on your other devices shows up here." && !button("EmptySignIn").IsVisible); shot("synced-empty"); tab(0);
        pc.Pin("A pin made on this PC."); phone.Pin("A pin of the phone."); Until(null, () => pc.Has("A pin of the phone.")); Func<int> cards = () => Ask(() => ((ListBox)root.FindName("List")).Items.OfType<ItemVM>().Count());
        phone.Copy("https://example.com/recipes/lentil-soup"); Photo(phone, false); phone.Copy("Gate B12, boarding from 14:20.\nSeats 18A and 18B."); Photo(phone, true); Until(null, () => pc.Store.Copies.Items.Count == 4);
        pc.Copy("Paint for the hall: warm white, 5 litres, matt."); Thread.Sleep(300);
        shot("all"); Check("All has what was copied here and the pins", cards() == 3); tab(2); Thread.Sleep(300); Check("Images has none of the phone's copies", cards() == 0); tab(4); Thread.Sleep(300); Check("Synced has the phone's four copies, no pins", cards() == 4); shot("synced");
        press("ClearAll"); Thread.Sleep(300); Check("Clear all on Synced clears only that", cards() == 0 && Ask(() => pc.Store.Index.Items.Count) == 3);
        Ui(() => { foreach (var t in new[] { "Home:E80F", "Letters:E715", "Saved:E734" }) { pc.Store.AddTag(t.Split(':')[0]); pc.Store.SetTagIcon(t.Split(':')[0], "glyph:" + t.Split(':')[1]); } }); Thread.Sleep(300); tab(10); shot("many-tags");
        // The picture button: Retouch when it is here, else its page in My Apps, else on the web
        var photo = pc.PinPicture(60, 40, System.Drawing.Color.Red); tab(2); Thread.Sleep(500);
        Action retouch = () => { Ui(w.Show); tab(0); Thread.Sleep(400); tab(2); Thread.Sleep(600); Ui(() => { w.UpdateLayout(); var b = Buttons(root).First(x => x.Tag as string == "retouch" && ((ItemVM)x.DataContext).Item == photo); b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b)); }); };
        var usual = Retouch.Start; string exe = null, opened = null; Retouch.Start = (e, f) => { exe = e; opened = f; };
        Retouch.Exe = Assembly.GetExecutingAssembly().Location; retouch(); Until("a picture opens in Retouch", () => opened != null);
        Check("as a copy, the same picture", exe == Retouch.Exe && opened != pc.Store.FilePath(photo, ".png") && Path.GetFileName(opened).StartsWith("Clipboard ") && File.ReadAllBytes(opened).SequenceEqual(File.ReadAllBytes(pc.Store.FilePath(photo, ".png")))); File.Delete(opened); opened = null;
        Retouch.Exe = Path.Combine(Root, "none", "Retouch.exe"); var pages = pc.Pages.Count; retouch(); Until("without Retouch its page opens in My Apps", () => pc.MyApps.Last != null && pc.MyApps.Last.Contains("\"want\":\"open\"") && pc.MyApps.Last.Contains("com.arafeh.retouch")); Check("and not on the web", pc.Pages.Count == pages && opened == null);
        var none = new Pc("nostore", "Kim", Path.Combine(Root, "none", "MyApps.exe")); var going = Retouch.Open("x.png", "x.png", none.Sync); going.Wait(20000); Check("without My Apps it is the web page", none.Pages.SequenceEqual(new[] { Server + "/app/com.arafeh.retouch" }) && opened == null && none.MyApps.Last == null); none.Close(); Retouch.Start = usual;
        Check("the panel never had the keyboard", Ask(() => !w.IsActive && !w.IsKeyboardFocusWithin) && GetForegroundWindow() != hwnd);
        Ui(() => { w.Close(); Theme.Force = null; Theme.Apply(); }); phone.Close(); pc.Close();
    }

    static IEnumerable<Button> Buttons(DependencyObject o)
    {
        if (o is Button) yield return (Button)o;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) foreach (var b in Buttons(VisualTreeHelper.GetChild(o, i))) yield return b;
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
