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
            try { Run(); if (a.Length > 3) { Panel(a[3]); Shots(a[3]); } Console.WriteLine(passed + " checks pass"); code = 0; } catch (Exception e) { Console.WriteLine(e); }
            app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        }) { IsBackground = true }.Start();
        app.Run(); return code;
    }

    static bool NothingArrived(Pc p) { return Ask(() => p.Store.Index.Items.All(i => i.Arrived == 0)); }
    static string Show(IEnumerable<ClipItem> items, string tab = Listing.All, string folder = null, bool searching = false, long now = 0)
    {
        return string.Join(", ", Listing.Items(items, tab, folder, searching, now == 0 ? Store.Now : now).Select(i => i.Text ?? i.Id).ToArray());
    }

    /// <summary>What a tab shows, without a window or a server.</summary>
    static void Lists()
    {
        long now = Store.Now, day = TimeSpan.FromDays(1).Ticks;
        Func<string, long, ClipItem> copy = (t, at) => new ClipItem { Id = t, Text = t, Created = now + at };
        Func<string, long, ClipItem> pin = (t, at) => { var i = copy(t, at); i.Pinned = true; return i; };
        var own = pin("own pin", -1); var came = pin("came", -90 * day); came.Arrived = now - 10; came.Tag = "Work"; came.FolderId = "f"; var photo = pin("photo", -80 * day); photo.Kind = ItemKind.Image; photo.Arrived = now - 5;
        var file = copy("file", -3); file.Kind = ItemKind.Files; var tagged = pin("tagged", -2); tagged.Tag = "Work"; var older = pin("in it", -5 * day); older.FolderId = "f";
        var all = new List<ClipItem> { own, came, copy("before", -20), tagged, older, photo, file, copy("last week", -8 * day) };
        Check("All: what came is on top by when it came, own pins stay after the history", Show(all, now: now) == "file, photo, came, before, last week, own pin");
        Check("Text and Images too, Files has none", Show(all, Listing.Text, now: now) == "came, before, last week, own pin" && Show(all, Listing.Images, now: now) == "photo" && Show(all, Listing.Files, now: now) == "file");
        Check("a tag's tab and a folder stay as they were", Show(all, "Work", now: now) == "tagged" && Show(all, "Work", "f", now: now) == "came" && Show(all, Listing.All, "f", now: now) == "in it");
        Check("search finds everything once", Show(all, searching: true, now: now) == "file, photo, came, before, last week, own pin, tagged, in it");
        own.PinnedAt = now - 30; came.PinnedAt = now - 10; photo.PinnedAt = now - 5; tagged.PinnedAt = now - 40; older.PinnedAt = now - 50; var filed = pin("pinned file", -1); filed.Kind = ItemKind.Files;
        Check("Synced: every pinned text and picture, the last pinned on top", Show(all.Concat(new[] { filed }), Listing.Synced, now: now) == "photo, came, own pin, tagged, in it");
        all.Add(copy("newer", 5)); Check("a newer copy goes above it", Show(all, now: now + 10).StartsWith("newer, file, photo, came, before"));
        came.Created = now + 20; Check("copying it again brings it up", Show(all, now: now + 30).StartsWith("came, newer")); came.Created = now - 90 * day;
        Check("after a week it is only a pin", Show(all, now: now - 10 + 7 * day - 1).Contains("came") && Show(all, now: now + 7 * day) == "newer, file, before, last week, own pin, photo");
    }

    /// <summary>The history of an older version, and the pictures that had come to it.</summary>
    static void Older()
    {
        var root = Path.Combine(Root, "older"); var s = new Store(root); long now = Store.Now;
        File.WriteAllText(Path.Combine(root, "index.json"), "{\"Items\":[{\"Id\":\"c\",\"Kind\":0,\"Created\":" + (now - 10) + ",\"Pinned\":false,\"Hash\":\"T:1\",\"Text\":\"copy\"}," +
            string.Join(",", new[] { "own", "second", "first", "long-ago" }.Select(id => "{\"Id\":\"" + id + "\",\"Kind\":1,\"Created\":7,\"Pinned\":true,\"Hash\":\"I:" + id + "\",\"Note\":\"why\",\"Updated\":8}").ToArray()) + "],\"Tags\":[\"Work\"],\"Folders\":[]}");
        Action<string, double> jpg = (id, days) => { var f = Path.Combine(root, "items", id + ".jpg"); File.WriteAllText(f, "x"); File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-days)); };
        jpg("first", 2); jpg("second", 1); jpg("long-ago", 8); s.Load();
        Check("an older history opens whole", s.Index.Items.Count == 5 && s.Index.Tags.Count == 1 && s.Index.Items.All(i => i.Arrived == 0) && s.Index.Items[1].Note == "why" && s.Index.Items[1].Updated == 8 && s.Index.Items[1].PinnedAt == 8);
        s.ShowEarlierArrivals(); s = new Store(root); s.Load();
        Check("pictures that came lately are on top once, the last one first", Show(s.Index.Items) == "second, first, copy, own, long-ago" && s.Index.Items[1].Updated == 8);
        s.ClearUnpinned(); s.ShowEarlierArrivals(); Check("and not again", s.Index.Items.Count == 4 && s.Index.Items.All(i => i.Arrived == 0));
    }

    /// <summary>What b gets from a while both are signed in.</summary>
    static void Arrivals(Pc a, Pc b)
    {
        long day = TimeSpan.FromDays(1).Ticks; ClipItem sent = null; Func<string, ClipItem> there = t => b.Item(t); Func<string> top = () => Show(b.Store.Index.Items.Where(i => Listing.JustArrived(i, Store.Now) || !i.Pinned));
        Ui(() => { a.Store.ClearUnpinned(); b.Store.ClearUnpinned(); b.Store.AddText("copied here", null, null); });
        Check("Clear all ends it for what came before", NothingArrived(a) && NothingArrived(b));
        Ui(() => { var f = a.Store.AddFolder("Letters", null, "Work"); sent = a.Store.AddText("sent", null, null); sent.Created = Store.Now - 90 * day; a.Store.SetPin(sent, true, "Work"); a.Store.MoveToFolder(sent, f.Id); });
        Until("a pin with a tag and a folder arrives", () => b.Has("sent") && there("sent").FolderId != null && there("sent").Tag != null); Check("and is on top, though it was copied long ago", Ask(top) == "sent, copied here" && Ask(() => there("sent").Created == sent.Created));
        Check("not where it was pinned", NothingArrived(a)); Check("first on Synced in both places", Ask(() => Show(a.Store.Index.Items, Listing.Synced).StartsWith("sent, ") && Show(b.Store.Index.Items, Listing.Synced).StartsWith("sent, ")));
        Ui(() => b.Store.AddText("newer", null, null)); long came = Ask(() => there("sent").Arrived); Ui(() => a.Store.SetNote(sent, "a note")); Until("a note on it arrives", () => there("sent").Note == "a note");
        Ui(() => a.Store.SetNote(a.Item("from the pc"), "again")); Until(null, () => b.Item("from the pc").Note == "again"); Check("Synced keeps its order after an edit", Ask(() => Show(a.Store.Index.Items, Listing.Synced).StartsWith("sent, ") && Show(b.Store.Index.Items, Listing.Synced).StartsWith("sent, ")));
        Ui(() => a.Store.SetNote(a.Item("from the pc"), "why I kept it")); Until(null, () => b.Item("from the pc").Note == "why I kept it");
        Check("and doesn't bring it up again", Ask(() => there("sent").Arrived) == came && Ask(top) == "newer, sent, copied here");
        Ui(() => b.Store.SetNote(there("sent"), "seen")); Until("an answer goes back", () => sent.Note == "seen"); Check("without when it came", NothingArrived(a));
        Ui(() => { var x = a.Store.AddText("old pin", null, null); a.Store.SetPin(x, true, null); x.Updated -= 8 * day; var y = a.Store.AddText("clock ahead", null, null); y.Created += day; a.Store.SetPin(y, true, null); });
        Until("an old pin and one from a clock that is ahead", () => b.Has("old pin") && b.Has("clock ahead")); Check("the old one isn't news", Ask(() => there("old pin").Arrived) == 0);
        Ui(() => b.Store.AddText("copied after", null, null)); Check("a copy still goes above the other", Ask(top) == "copied after, clock ahead, newer, sent, copied here");
        Ui(() => b.Store.AddText("both", null, null)); Ui(() => b.Store.AddText("last", null, null)); a.Pin("both"); Until("what was only copied here becomes that pin", () => b.Has("both")); Check("on top, once", Ask(top).StartsWith("both, last, copied after") && Ask(() => b.Store.Index.Items.Count(i => i.Text == "both")) == 1);
        var before = Ask(top); b.Close(); b.Open(); Check("the same after a restart", Ask(top) == before); Until(null, () => b.Quiet);
        Ui(() => { a.Store.SetPin(a.Item("both"), false, null); }); Until("unpinned there, it is a copy like others", () => !b.Has("both") && there("both").Arrived == 0);
        Ui(() => b.Store.ClearUnpinned()); Check("Clear all keeps the pins and ends it", NothingArrived(b) && Ask(() => b.Has("sent") && there("both") == null)); Thread.Sleep(700); Same("and changes nothing elsewhere", a, b);
        Ui(() => { foreach (var t in new[] { "old pin", "clock ahead" }) a.Store.Delete(a.Item(t)); a.Store.DeleteFolder(a.Store.Index.Folders.First(f => f.Name == "Letters")); }); Until("tidied up", () => !b.Has("sent") && !b.Has("old pin") && !b.Has("clock ahead"));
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
        a.SignIn(); Until("everything pinned is sent", () => a.Quiet); b.SignIn(); Same("both have everything", a, b); Check("what was there before signing in doesn't count as just arrived", NothingArrived(b));
        Check("the same text is there once", Ask(() => a.Store.Index.Items.Count(i => a.Store.GetText(i) == "the same text") == 1 && b.Store.Index.Items.Count(i => b.Store.GetText(i) == "the same text") == 1 && b.Store.Index.Items.Count(i => b.Store.GetText(i) == "from the pc") == 1));
        Check("the two tags became one", Ask(() => a.Store.Index.Tags.Count == 2 && b.Store.Index.Tags.Count == 2 && b.Item("from the laptop").Tag == "work" && a.Item("from the laptop").Tag == "Work"));
        Check("a folder, its tab, a note and a long text arrive", Ask(() => b.Store.FolderPath(b.Store.FindFolder(b.Store.Index.Items.First(i => i.Text.StartsWith("ssh")).FolderId)) == "Servers \u203A Test" && b.Item("from the pc").Note == "why I kept it" && b.Has(new string('x', 100000)) && b.Store.TagIcon("work") == "glyph:E8EC"));
        Check("what was only copied stays here", Ask(() => b.Item("only copied") == null));

        var from = DateTime.UtcNow; a.Pin("a new pin"); Until("a new pin arrives by itself", () => b.Has("a new pin"), 5); Console.WriteLine("   it took " + (int)(DateTime.UtcNow - from).TotalMilliseconds + " ms");
        Arrivals(a, b);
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
        b.Open(); Until("the first start of this version gets them", () => b.Store.Index.Items.Count(i => i.Pinned && i.Kind == ItemKind.Image) == 21, 60); Same("the same after the update", a, b); Check("they don't flood the top", Ask(() => b.Store.Index.Items.Where(i => i.Kind == ItemKind.Image).All(i => i.Arrived == 0)));
        Check("a picture is passed on as it came", File.ReadAllBytes(b.Store.FilePath(pic, ".jpg")).SequenceEqual(came));

        // Many, over several pages, with folders and tags that arrive after what is in them
        Ui(() => a.Store.Batch(() => { a.Store.AddTag("Many"); var f = a.Store.AddFolder("Box", null, "Many"); for (var i = 0; i < 1200; i++) { var x = a.Store.AddText("many " + i, null, null); a.Store.SetPin(x, true, "Many"); a.Store.MoveToFolder(x, f.Id); x.Updated -= TimeSpan.FromHours(2).Ticks; } }));
        Until("1200 pins", () => b.Store.Index.Items.Count(i => i.Pinned && i.Text != null && i.Text.StartsWith("many ")) == 1200, 60); Same("with their folder and tag", a, b);
        var c = new Pc("third", "ann"); c.SignIn(); Same("a new PC gets it all", a, b, c); Check("nothing waits for a folder", Ask(() => c.Store.Index.Unresolved.Count == 0 && c.Store.Index.Items.Count(i => i.FolderId != null && i.Tag == "Many") == 1200)); Check("and none of it on top", NothingArrived(c));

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
        ClipItem i = null; Ui(() => { i = pc.Store.AddPreparedImage(pc.Store.PrepareImage(png, 1128, 416)); pc.Store.SetPin(i, true, null); }); return i;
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
        press("EmptyCancel"); Until("cancel goes back", () => button("EmptySignIn").IsVisible); pc.MyApps.Go.Set(); press("EmptySignIn"); Until("signed in from the tab", () => pc.Quiet && says() != null && says().StartsWith("Nothing synced yet") && !button("EmptySignIn").IsVisible); shot("synced-empty"); tab(0);
        pc.Pin("A pin made on this PC."); Photo(phone, false); Until(null, () => pc.Store.Index.Items.Count(i => i.Kind == ItemKind.Image) == 1);
        phone.Pin("Gate B12, boarding from 14:20.\nSeats 18A and 18B.", "Travel"); Until(null, () => pc.Has("Gate B12, boarding from 14:20.\nSeats 18A and 18B."));
        Ui(() => { pc.Store.AddText("Paint for the hall: warm white, 5 litres, matt.", null, null); pc.Store.AddText("https://example.com/recipes/lentil-soup", null, null); });
        Photo(phone, true); Until(null, () => pc.Store.Index.Items.Count(i => i.Kind == ItemKind.Image) == 2);
        shot("all"); tab(2); shot("images"); tab(4); shot("synced");
        Check("Synced shows all four, also the tagged one", Ask(() => ((ListBox)root.FindName("List")).Items.Count) == 4);
        Ui(() => { foreach (var t in new[] { "Home:E80F", "Letters:E715", "Saved:E734" }) { pc.Store.AddTag(t.Split(':')[0]); pc.Store.SetTagIcon(t.Split(':')[0], "glyph:" + t.Split(':')[1]); } }); Thread.Sleep(300); tab(10); shot("many-tags");
        Check("the panel never had the keyboard", Ask(() => !w.IsActive && !w.IsKeyboardFocusWithin) && GetForegroundWindow() != hwnd);
        Ui(() => { w.Close(); Theme.Force = null; Theme.Apply(); }); phone.Close(); pc.Close();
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
