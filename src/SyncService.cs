using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using MyAppsSdk;

namespace ClipVault
{
    /// <summary>What the Sync card in Settings shows.</summary>
    public enum SyncState { SignedOut, NoMyApps, SigningIn, SignedIn, SignedOutElsewhere }

    /// <summary>
    /// Keeps pinned text, tags and folders the same on all of the person's devices, through the My Apps SDK (MyAppsCloud.cs).
    /// A change here is sent a moment later, and one made elsewhere arrives by itself. The newer change wins.
    /// Runs on the UI thread, like the store; only sending and the SDK's own work happen elsewhere.
    /// </summary>
    public sealed class SyncService : IDisposable
    {
        const string Package = "com.arafeh.clipvault";
        static readonly DateTime LongAgo = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc); // things from before changes had a time

        readonly Store store;
        readonly Dispatcher ui;
        readonly Cloud cloud;
        readonly DispatcherTimer soon;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly Dictionary<string, long> looked = new Dictionary<string, long>(); // path -> Updated when it was last compared, so unchanged texts aren't read again
        readonly HashSet<string> tooBig = new HashSet<string>();
        CancellationTokenSource signingIn;
        readonly Dictionary<string, string> cannot = new Dictionary<string, string>(); // pictures that can't be made small enough -> their fingerprint
        readonly DispatcherTimer nextPicture;
        bool sending, again, signingOut, shrinking;
        long lastArrival; // so that things arriving together keep their order

        /// <summary>Something the Sync card shows has changed.</summary>
        public event Action Changed;
        /// <summary>Something pinned on another device just came and is on top of the list.</summary>
        public event Action Arrived;

        public SyncService(Store store) : this(store, new CloudOptions()) { }

        /// <summary>Other options are for tests: another server and a stand-in for My Apps.</summary>
        public SyncService(Store store, CloudOptions options)
        {
            this.store = store;
            ui = Dispatcher.CurrentDispatcher;
            options.Package = Package;
            options.Folder = Path.Combine(store.Root, "sync");
            options.Log = LogProblem;
            cloud = new Cloud(options);
            cloud.Changed += list => ui.Invoke(new Action(() => Receive(list)));
            cloud.SendEverything += () =>
            {
                List<CloudChange> all = null;
                ui.Invoke(new Action(() =>
                {
                    foreach (var i in store.Index.Items.Where(x => x.Kind == ItemKind.Image)) store.Index.Synced.Remove("items/" + i.Id); // they follow a few at a time, after what the account has is here
                    all = Collect(true);
                }));
                cloud.Save(all);
                Later(store.Save);
            };
            cloud.SignedOut += () => Later(() =>
            {
                store.Settings.SyncEnded = !signingOut;
                store.SaveSettings();
                Tell();
            });
            cloud.StatusChanged += s => Later(() => { Tell(); if (s == CloudStatus.UpToDate) SendPicture(); });
            soon = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(400) };
            soon.Tick += delegate { Look(); };
            nextPicture = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(1500) };
            nextPicture.Tick += delegate { SendPicture(); };
            store.Changed += LookSoon;
        }

        public void Start()
        {
            store.ShowEarlierArrivals();
            if (!store.Settings.PicturesSync) { cloud.ReceiveEverything(); store.Settings.PicturesSync = true; store.SaveSettings(); }
            cloud.Start();
            LookSoon();
        }

        void Later(Action a) { ui.BeginInvoke(a); }
        void Tell() { if (Changed != null) Changed(); }
        void LookSoon() { soon.Stop(); soon.Start(); }
        static void LogProblem(Exception ex)
        {
            var c = ex as CloudException;
            if (c == null) Log.Write(ex); else if (c.Code != "offline") Log.Write("Sync: " + c.Message);
        }

        // ---------------- the card ----------------

        public SyncState State
        {
            get
            {
                if (signingIn != null) return SyncState.SigningIn;
                if (cloud.IsSignedIn) return SyncState.SignedIn;
                if (!cloud.HasMyApps) return SyncState.NoMyApps;
                return store.Settings.SyncEnded ? SyncState.SignedOutElsewhere : SyncState.SignedOut;
            }
        }
        /// <summary>What to say while not signed in, and on the button under it: the same in Settings and on the Synced tab.</summary>
        public string About
        {
            get
            {
                var state = State;
                return state == SyncState.NoMyApps ? "Syncing needs My Apps on this PC. Install it, then come back here."
                    : state == SyncState.SignedOutElsewhere ? "This PC was signed out. Everything you pinned is still here."
                    : "Your pins, tags and folders, the same on all your devices.";
            }
        }
        public string StartText { get { return State == SyncState.NoMyApps ? "Get My Apps" : "Sign in with My Apps"; } }
        /// <summary>What that button does.</summary>
        public Task StartSync() { return State == SyncState.NoMyApps ? OpenMyApps() : SignIn(); }
        public CloudStatus Status { get { return cloud.Status; } }
        public int NotSent { get { return cloud.NotSent + PicturesToSend().Count; } }
        public int TooBig { get { return tooBig.Count; } }
        public bool IsTooBig(ClipItem item) { return tooBig.Contains("items/" + item.Id); }
        public string Name { get { return string.IsNullOrEmpty(cloud.Name) ? cloud.Email : cloud.Name; } }
        public string Email { get { return cloud.Email; } }
        /// <summary>Why the last try to sign in didn't work, or null.</summary>
        public string Problem { get; private set; }

        /// <summary>My Apps asks the person. Doesn't throw: see State and Problem.</summary>
        public async Task SignIn()
        {
            if (signingIn != null) return;
            signingIn = new CancellationTokenSource();
            Problem = null;
            Tell();
            try
            {
                await cloud.SignIn(signingIn.Token);
                store.Settings.SyncEnded = false;
                store.SaveSettings();
            }
            catch (OperationCanceledException) { }
            catch (CloudException ex) { LogProblem(ex); if (ex.Code != "cancelled" && ex.Code != "no-store") Problem = ex.Message; }
            finally { signingIn = null; Tell(); }
        }
        public void CancelSignIn() { if (signingIn != null) signingIn.Cancel(); }

        /// <summary>Stops syncing on this PC. Everything pinned stays, here and in the account.</summary>
        public async Task SignOut()
        {
            signingOut = true;
            try { await cloud.SignOut(); }
            finally { Later(() => signingOut = false); } // after SignedOut was told
        }

        /// <summary>Opens the person's account, or the page to get My Apps.</summary>
        public async Task OpenMyApps()
        {
            Problem = null;
            try { await cloud.OpenMyApps(); }
            catch (CloudException ex) { LogProblem(ex); Problem = ex.Message; }
            catch (System.ComponentModel.Win32Exception ex) { Log.Write(ex); Problem = "The browser didn't open."; }
            Tell();
        }

        public void Dispose()
        {
            soon.Stop();
            nextPicture.Stop();
            store.Changed -= LookSoon;
            CancelSignIn();
            if (cloud.IsSignedIn && !sending) { var last = Collect(false); if (last.Count > 0) { cloud.Save(last); store.Save(); } } // copied and closed at once: sent next time
            cloud.Dispose();
        }

        // ---------------- sending ----------------

        /// <summary>Finds what changed here and hands it to the SDK, which keeps it on disk until it is sent.</summary>
        async void Look()
        {
            soon.Stop();
            if (!cloud.IsSignedIn) return; // after signing in everything is sent
            if (sending) { again = true; return; }
            var list = Collect(false);
            if (list.Count > 0)
            {
                sending = true;
                try { await Task.Run(() => cloud.Save(list)); store.Save(); }
                catch (Exception ex) { Log.Write(ex); foreach (var c in list) { store.Index.Synced.Remove(PathOf(c.Id)); looked.Remove(PathOf(c.Id)); } }
                finally { sending = false; }
                if (again) { again = false; LookSoon(); }
            }
            SendPicture();
            Tell();
        }

        /// <summary>Pinned pictures the account doesn't have as they are now.</summary>
        List<string> PicturesToSend()
        {
            var list = new List<string>();
            if (!cloud.IsSignedIn) return list;
            foreach (var i in store.Index.Items.Where(x => x.Kind == ItemKind.Image && x.Pinned))
            {
                string path = "items/" + i.Id, hash = Find(path).Hash, known;
                if (store.Index.Synced.TryGetValue(path, out known) && known == hash) continue;
                if (cannot.TryGetValue(path, out known) && known == hash) continue;
                list.Add(path);
            }
            return list;
        }

        /// <summary>Makes the small copy of one picture at a time and sends it. A few wait at most: what waits is written to disk as a whole each time.</summary>
        async void SendPicture()
        {
            nextPicture.Stop();
            if (shrinking || !cloud.IsSignedIn || cloud.FirstTime) return;
            var path = PicturesToSend().OrderByDescending(UpdatedOf).FirstOrDefault();
            if (path == null) return;
            if (cloud.NotSent >= 8) { if (cloud.Status == CloudStatus.UpToDate || cloud.Status == CloudStatus.Connecting) nextPicture.Start(); return; } // otherwise it goes on when the server is back
            shrinking = true;
            try
            {
                var item = store.Index.Items.First(i => i.Id == path.Substring(6));
                string png = store.FilePath(item, ".png"), came = store.FilePath(item, ".jpg");
                string data = await Task.Run(() =>
                {
                    try { var b = File.Exists(came) ? File.ReadAllBytes(came) : Pictures.Small(png); return b == null ? null : Convert.ToBase64String(b); }
                    catch (Exception ex) { Log.Write("Sync: a picture couldn't be read: " + ex.Message); return null; }
                });
                var e = Find(path); // it can have changed meanwhile
                if (e == null || !cloud.IsSignedIn) return;
                if (data == null) { cannot[path] = e.Hash; tooBig.Add(path); return; }
                tooBig.Remove(path);
                e.Fields["data"] = data;
                string text = json.Serialize(e.Fields);
                store.Index.Synced[path] = e.Hash;
                try { await Task.Run(() => cloud.Save(new[] { new CloudChange { Id = IdOf(path), Text = text, ChangedAt = Time(e.Updated) } })); store.Save(); }
                catch (Exception ex) { Log.Write(ex); store.Index.Synced.Remove(path); cannot[path] = e.Hash; }
            }
            finally { shrinking = false; Tell(); }
            Later(SendPicture);
        }

        /// <summary>The changes to send, marked as sent. Removals come first, so something pinned again right after wins.</summary>
        List<CloudChange> Collect(bool everything)
        {
            var list = new List<CloudChange>();
            foreach (var t in store.Index.Tombstones)
                list.Add(new CloudChange { Id = IdOf(t.Path), Text = t.State == "unpinned" ? "{\"kind\":\"unpinned\"}" : null, ChangedAt = Time(t.At) });
            store.Index.Tombstones.Clear();
            tooBig.RemoveWhere(p => Find(p) == null);
            foreach (var path in Paths().ToList())
            {
                long before;
                if (!everything && looked.TryGetValue(path, out before) && before == UpdatedOf(path)) continue;
                var e = Find(path);
                looked[path] = e.Updated;
                string synced;
                if (!everything && store.Index.Synced.TryGetValue(path, out synced) && synced == e.Hash) continue;
                string text = json.Serialize(e.Fields);
                if (Encoding.UTF8.GetByteCount(text) > Cloud.MaxItemBytes) { tooBig.Add(path); continue; }
                tooBig.Remove(path);
                list.Add(new CloudChange { Id = IdOf(path), Text = text, ChangedAt = Time(e.Updated) });
                store.Index.Synced[path] = e.Hash;
            }
            return list;
        }

        static DateTime Time(long ticks) { return ticks < LongAgo.Ticks ? LongAgo : new DateTime(ticks, DateTimeKind.Utc); }

        // The server sees ids but not what is in them: they say "item", "tag" or "folder" and are otherwise random.
        static string IdOf(string path) { return path[0] + ":" + path.Substring(path.IndexOf('/') + 1); }
        static string PathOf(string id) { return (id[0] == 'i' ? "items/" : id[0] == 't' ? "tags/" : "folders/") + id.Substring(2); }

        // ---------------- receiving ----------------

        sealed class Doc
        {
            public string Path, Id, Kind; // kind: item, tag, folder, unpinned, or null when it was deleted
            public long At;
            public Dictionary<string, object> Fields;
            public int Order { get { return Path[0] == 'i' ? (Kind == "item" || Kind == "image" ? 3 : 0) : Kind == null ? (Path[0] == 'f' ? 4 : 5) : Path[0] == 't' ? 1 : 2; } }
        }

        void Receive(IList<CloudChange> list)
        {
            var docs = new List<Doc>();
            foreach (var c in list)
            {
                if (c.Id.Length < 3 || c.Id[1] != ':' || "itf".IndexOf(c.Id[0]) < 0) { Log.Write("Sync: unknown id " + c.Id); continue; }
                var d = new Doc { Path = PathOf(c.Id), Id = c.Id.Substring(2), At = c.ChangedAt.Ticks };
                if (!c.Deleted)
                {
                    try { d.Fields = json.Deserialize<Dictionary<string, object>>(c.Text); d.Kind = Str(d.Fields, "kind"); }
                    catch (Exception ex) { if (!(ex is ArgumentException || ex is InvalidOperationException)) throw; Log.Write(ex); continue; }
                    if (d.Kind != (d.Path[0] == 'i' ? "item" : d.Path[0] == 't' ? "tag" : "folder") && !((d.Kind == "unpinned" || d.Kind == "image") && d.Path[0] == 'i')) { Log.Write("Sync: unknown kind " + d.Kind); continue; }
                }
                docs.Add(d);
            }
            if (docs.Count == 0) return;
            long before = lastArrival;
            store.Batch(() =>
            {
                foreach (var d in docs.OrderBy(x => x.Order).ThenBy(x => x.At)) Apply(d); // tags and folders before the items in them, and removing them last
                Resolve();
            });
            if (lastArrival != before && Arrived != null) Arrived();
        }

        void Apply(Doc d)
        {
            var here = Find(d.Path);
            string synced;
            store.Index.Synced.TryGetValue(d.Path, out synced);
            if (here != null && here.Hash != synced && here.Updated > d.At) return; // changed here since; that one is on its way
            if (d.Kind == null || d.Kind == "unpinned")
            {
                store.Index.Synced.Remove(d.Path); // so removing it isn't sent back as a new change
                looked.Remove(d.Path);
                if (here != null) Remove(d);
                return;
            }
            if (here == null && Twin(d)) return;
            if (here == null || here.Hash != HashOf(d)) Put(d);
            Remember(d.Path);
        }

        void Remember(string path)
        {
            var e = Find(path);
            if (e == null) return;
            store.Index.Synced[path] = e.Hash;
            looked[path] = e.Updated;
        }

        /// <summary>
        /// The same text was pinned, or a tag with the same name was made, on two devices. Both keep the one with the smaller id,
        /// so they agree without asking each other, with what was changed last.
        /// </summary>
        bool Twin(Doc d)
        {
            if (d.Kind == "item" || d.Kind == "image")
            {
                if (store.Index.Items.Any(i => i.Id == d.Id)) return false; // in the history, not pinned
                string hash = d.Kind == "image" ? ImageHash(d.Fields) : Store.TextHash(Str(d.Fields, "text") ?? "");
                var twin = store.Index.Items.FirstOrDefault(i => i.Hash == hash);
                if (twin == null) return false;
                if (!twin.Pinned) { store.ChangeId(twin, d.Id); return false; }
                bool newer = d.At > twin.Updated;
                if (string.CompareOrdinal(d.Id, twin.Id) < 0)
                {
                    string old = "items/" + twin.Id;
                    foreach (var k in new[] { "|tag", "|folder" }) { string id; if (store.Index.Unresolved.TryGetValue(old + k, out id)) { store.Index.Unresolved.Remove(old + k); store.Index.Unresolved[d.Path + k] = id; } }
                    store.ChangeId(twin, d.Id);
                    Drop(old);
                    if (newer) { Put(d); Remember(d.Path); } else store.Index.Synced[d.Path] = HashOf(d);
                }
                else
                {
                    Drop(d.Path);
                    if (newer) Put(new Doc { Path = "items/" + twin.Id, Id = twin.Id, Kind = d.Kind, At = d.At, Fields = d.Fields });
                }
                return true;
            }
            if (d.Kind == "tag")
            {
                string name = Str(d.Fields, "name"), tag = store.Index.Tags.FirstOrDefault(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
                if (tag == null) return false;
                string mine = store.TagId(tag);
                long updated;
                store.Index.TagUpdated.TryGetValue(tag, out updated);
                bool newer = d.At > updated, theirs = string.CompareOrdinal(d.Id, mine) < 0;
                store.Index.TagAliases[theirs ? mine : d.Id] = theirs ? d.Id : mine;
                Drop("tags/" + (theirs ? mine : d.Id));
                if (theirs)
                {
                    store.Index.TagIds[tag] = d.Id;
                    foreach (var i in store.Index.Items.Where(x => x.Tag == tag)) i.Updated = Store.Now; // they say which tag by its id
                    foreach (var f in store.Index.Folders.Where(x => x.Tab == tag)) f.Updated = Store.Now;
                    store.Index.Synced[d.Path] = HashOf(d);
                }
                // The icon of the newer one, or the only one there is.
                string icon = Str(d.Fields, "icon"), here = store.TagIcon(tag);
                if (icon != null && (newer || here == null)) store.Index.TagIcons[tag] = icon;
                store.Index.TagUpdated[tag] = Math.Max(d.At, updated) + TimeSpan.TicksPerMillisecond;
                return true;
            }
            return false;
        }

        /// <summary>Removes a double from the account.</summary>
        void Drop(string path)
        {
            store.Index.Synced.Remove(path);
            looked.Remove(path);
            store.Index.Tombstones.RemoveAll(t => t.Path == path);
            store.Index.Tombstones.Add(new Tombstone { Path = path, State = "deleted", At = Store.Now });
        }

        void Put(Doc d)
        {
            var f = d.Fields;
            if (d.Kind == "tag")
            {
                string tag = TagName(d.Id);
                if (tag == null) { tag = Str(f, "name") ?? "Tag"; store.Index.Tags.Add(tag); store.Index.TagIds[tag] = d.Id; }
                PutIcon(tag, d);
            }
            else if (d.Kind == "folder")
            {
                var folder = store.FindFolder(d.Id);
                if (folder == null) { folder = new Folder { Id = d.Id, Created = Num(f, "created") }; store.Index.Folders.Add(folder); }
                folder.Name = Str(f, "name") ?? "Folder";
                folder.ParentId = Refer(d.Path + "|parent", Str(f, "parent"));
                folder.Tab = Refer(d.Path + "|tab", Str(f, "tab"));
                folder.Updated = d.At;
            }
            else
            {
                var item = store.Index.Items.FirstOrDefault(i => i.Id == d.Id);
                bool here = item != null && item.Pinned;           // then this is only an edit, which doesn't bring it up again
                long created = Math.Min(Num(f, "created"), Store.Now); // the other clock can be ahead
                if (item != null && (item.Kind == ItemKind.Image) != (d.Kind == "image")) return;
                if (d.Kind == "image")
                {
                    if (item == null || item.Hash != ImageHash(f))
                    {
                        try { item = store.PutImageFromSync(d.Id, ImageHash(f), Convert.FromBase64String(Str(f, "data") ?? ""), created); }
                        catch (Exception ex) { if (!(ex is FormatException || ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException)) throw; Log.Write("Sync: a picture couldn't be read: " + ex.Message); return; }
                    }
                }
                else
                {
                    string text = Str(f, "text") ?? "";
                    if (item == null) item = store.AddFromSync(d.Id, text, created);
                    else if (store.GetText(item) != text) store.UpdateText(item, text);
                }
                if (!here) { item.Arrived = Arrival(d.At); item.PinnedAt = item.Arrived > 0 ? item.Arrived : Math.Min(d.At, Store.Now); }
                item.Pinned = true;
                item.Tag = Refer(d.Path + "|tag", Str(f, "tag"));
                item.FolderId = Refer(d.Path + "|folder", Str(f, "folder"));
                item.Note = Str(f, "note");
                item.Updated = d.At;
            }
        }

        /// <summary>
        /// When a pin that wasn't here came, or 0 when it isn't news: everything the account has comes at once after signing in, and a device
        /// that signs in later sends its old pins.
        /// </summary>
        long Arrival(long changedAt)
        {
            long now = Store.Now;
            if (cloud.FirstTime || now - changedAt >= Listing.ArrivalStays) return 0;
            return lastArrival = Math.Max(now, lastArrival + 1);
        }

        void PutIcon(string tag, Doc d)
        {
            string icon = Str(d.Fields, "icon"), here = store.TagIcon(tag);
            if (icon != null) store.Index.TagIcons[tag] = icon;                                   // built-in icons sync
            else if (here != null && !here.StartsWith("file:")) store.Index.TagIcons.Remove(tag); // a custom image stays on its PC
            store.Index.TagUpdated[tag] = d.At;
        }

        void Remove(Doc d)
        {
            if (d.Path[0] == 't') store.DeleteTag(TagName(d.Id));
            else if (d.Path[0] == 'f')
            {
                var folder = store.FindFolder(d.Id);
                foreach (var i in store.Index.Items.Where(x => x.FolderId == folder.Id)) i.FolderId = folder.ParentId;
                foreach (var sub in store.Index.Folders.Where(x => x.ParentId == folder.Id)) sub.ParentId = folder.ParentId;
                store.Index.Folders.Remove(folder);
            }
            else
            {
                var item = store.Index.Items.First(i => i.Id == d.Id);
                if (d.Kind == "unpinned") store.SetPin(item, false, null); else store.Delete(item);
            }
        }

        // ---------------- tags and folders that things point to ----------------
        // An item can arrive before the folder or tag it is in. What it points to is kept until that is here.

        string TagName(string id)
        {
            string other;
            for (int i = 0; i < 20 && id != null && store.Index.TagAliases.TryGetValue(id, out other); i++) id = other;
            return id == null ? null : store.Index.Tags.FirstOrDefault(t => store.TagId(t) == id);
        }
        string Lookup(string reference, string id)
        {
            if (reference.EndsWith("|tag") || reference.EndsWith("|tab")) return TagName(id);
            return store.FindFolder(id) == null ? null : id;
        }
        string Refer(string reference, string id)
        {
            string found = id == null ? null : Lookup(reference, id);
            if (id != null && found == null) store.Index.Unresolved[reference] = id; else store.Index.Unresolved.Remove(reference);
            return found;
        }
        void Resolve()
        {
            foreach (var u in store.Index.Unresolved.ToList())
            {
                string path = u.Key.Substring(0, u.Key.IndexOf('|')), id = path.Substring(path.IndexOf('/') + 1), found = Lookup(u.Key, u.Value);
                var item = path[0] == 'i' ? store.Index.Items.FirstOrDefault(i => i.Id == id && i.Pinned) : null;
                var folder = path[0] == 'f' ? store.FindFolder(id) : null;
                if (item == null && folder == null) { store.Index.Unresolved.Remove(u.Key); continue; }
                if (found == null) continue;
                if (u.Key.EndsWith("|tag")) item.Tag = item.Tag ?? found;
                else if (u.Key.EndsWith("|folder")) item.FolderId = item.FolderId ?? found;
                else if (u.Key.EndsWith("|tab")) folder.Tab = folder.Tab ?? found;
                else folder.ParentId = folder.ParentId ?? found;
                store.Index.Unresolved.Remove(u.Key);
            }
        }
        /// <summary>The id to send for a tag or folder: of the one here, or of the one that isn't here yet.</summary>
        string Reference(string reference, string id)
        {
            string waiting;
            return id ?? (store.Index.Unresolved.TryGetValue(reference, out waiting) ? waiting : null);
        }

        // ---------------- what syncs ----------------

        sealed class Entity
        {
            public string Hash;
            public long Updated;
            public Dictionary<string, object> Fields;
        }

        IEnumerable<string> Paths()
        {
            return store.Index.Tags.Select(t => "tags/" + store.TagId(t)).Concat(store.Index.Folders.Select(f => "folders/" + f.Id))
                .Concat(store.Index.Items.Where(i => i.Kind == ItemKind.Text && i.Pinned).Select(i => "items/" + i.Id));
        }

        long UpdatedOf(string path)
        {
            string id = path.Substring(path.IndexOf('/') + 1);
            long updated = 0;
            if (path[0] == 't') store.Index.TagUpdated.TryGetValue(TagName(id), out updated);
            else if (path[0] == 'f') updated = store.FindFolder(id).Updated;
            else updated = store.Index.Items.First(i => i.Id == id).Updated;
            return updated;
        }

        /// <summary>A pinned text or picture, tag or folder as it is now, or null when it isn't here (or not pinned).</summary>
        Entity Find(string path)
        {
            string id = path.Substring(path.IndexOf('/') + 1);
            if (path[0] == 't')
            {
                string tag = store.Index.Tags.FirstOrDefault(t => store.TagId(t) == id), icon = store.TagIcon(tag);
                if (tag == null) return null;
                if (icon != null && !icon.StartsWith("glyph:")) icon = null;
                return Make(path, new Dictionary<string, object> { { "kind", "tag" }, { "name", tag }, { "icon", icon } });
            }
            if (path[0] == 'f')
            {
                var f = store.FindFolder(id);
                return f == null ? null : Make(path, new Dictionary<string, object> { { "kind", "folder" }, { "name", f.Name }, { "parent", Reference(path + "|parent", f.ParentId) },
                    { "tab", Reference(path + "|tab", f.Tab == null ? null : store.TagId(f.Tab)) }, { "created", f.Created } });
            }
            var i = store.Index.Items.FirstOrDefault(x => x.Id == id && x.Kind != ItemKind.Files && x.Pinned);
            if (i != null && i.Kind == ItemKind.Image) // without the picture itself: that is added when it is sent
                return Make(path, new Dictionary<string, object> { { "kind", "image" }, { "hash", i.Hash.Substring(2).ToLowerInvariant() }, { "tag", Reference(path + "|tag", i.Tag == null ? null : store.TagId(i.Tag)) },
                    { "folder", Reference(path + "|folder", i.FolderId) }, { "note", i.Note }, { "created", i.Created } });
            return i == null ? null : Make(path, new Dictionary<string, object> { { "kind", "item" }, { "text", store.GetText(i) ?? "" }, { "tag", Reference(path + "|tag", i.Tag == null ? null : store.TagId(i.Tag)) },
                { "folder", Reference(path + "|folder", i.FolderId) }, { "note", i.Note }, { "created", i.Created } });
        }

        Entity Make(string path, Dictionary<string, object> fields) { return new Entity { Fields = fields, Hash = Hash(fields), Updated = UpdatedOf(path) }; }
        static string HashOf(Doc d) { return Hash(d.Fields); }
        static string ImageHash(Dictionary<string, object> f) { return "I:" + (Str(f, "hash") ?? "").ToUpperInvariant(); }

        /// <summary>A fingerprint of what counts as a change. When it was copied doesn't.</summary>
        static string Hash(Dictionary<string, object> fields)
        {
            string kind = Str(fields, "kind");
            var parts = (kind == "tag" ? new[] { "name", "icon" } : kind == "folder" ? new[] { "name", "parent", "tab" } : kind == "image" ? new[] { "hash", "tag", "folder", "note" } : new[] { "text", "tag", "folder", "note" }).Select(k => Str(fields, k) ?? "\u0000");
            using (var sha = SHA1.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(kind + "\u001F" + string.Join("\u001F", parts.ToArray()))));
        }

        static string Str(Dictionary<string, object> f, string key)
        {
            object v;
            string s = f != null && f.TryGetValue(key, out v) ? v as string : null;
            return string.IsNullOrEmpty(s) ? null : s;
        }
        static long Num(Dictionary<string, object> f, string key)
        {
            object v;
            return f.TryGetValue(key, out v) && v != null ? Convert.ToInt64(v) : 0;
        }
    }
}
