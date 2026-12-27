using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace ClipVault
{
    public class SyncException : Exception { public SyncException(string message) : base(message) { } }

    /// <summary>One entry read from the cloud. Fields are already decoded (and decrypted).</summary>
    public class RemoteDoc
    {
        public string Path;                       // "items/{id}", "tags/{id}" or "folders/{id}"
        public string Id;
        public string State;                      // "active", "deleted" or "unpinned"
        public long Updated;                      // UTC ticks
        public Dictionary<string, object> Fields;
    }

    /// <summary>What a Push or Pull would do, shown to the user before anything changes.</summary>
    public class SyncPlan
    {
        public bool IsPush;
        public int Added, Changed, Removed, Unpinned, SkippedNewer;
        internal string BasedOn;                  // the cloud copy this Push was worked out from
        internal readonly Dictionary<string, Dictionary<string, object>> Writes = new Dictionary<string, Dictionary<string, object>>(); // path -> entry, null = remove it
        internal readonly List<Action> LocalChanges = new List<Action>();
        internal readonly Dictionary<string, string> RecordSynced = new Dictionary<string, string>();
        internal readonly List<string> ForgetSynced = new List<string>();
        internal readonly List<Tombstone> TombstonesDone = new List<Tombstone>();

        public bool HasChanges { get { return Writes.Count > 0 || LocalChanges.Count > 0; } }

        public string Summary
        {
            get
            {
                var parts = new List<string>();
                if (Added > 0) parts.Add(Added + " new");
                if (Changed > 0) parts.Add(Changed + " changed");
                if (Unpinned > 0) parts.Add(Unpinned + " unpinned");
                if (Removed > 0) parts.Add(Removed + " deleted");
                string what = parts.Count == 0 ? "Nothing to " + (IsPush ? "push" : "pull") : string.Join(", ", parts.ToArray());
                if (SkippedNewer > 0)
                    what += ". " + SkippedNewer + (IsPush ? " kept as is: the cloud has a newer change" : " kept: this PC has a newer change");
                return what;
            }
        }
    }

    /// <summary>Where the sync setup stands, which decides what the Settings page shows.</summary>
    public enum SyncStage
    {
        NoKey,            // enter the API key
        ChooseEncryption, // nothing in the cloud yet: optional passphrase (empty = no encryption)
        Unlock,           // the cloud data is encrypted: enter the passphrase on this PC
        Ready             // Push / Pull
    }

    /// <summary>
    /// Manual sync of pinned text, tags and folders through the ocikv key-value server, using an API key.
    /// Everything is one JSON value, so a Push or a passphrase change happens completely or not at all.
    /// Nothing happens automatically: Push and Pull are started from Settings and show a preview first.
    /// Conflicts: the newer change wins. Optional end-to-end encryption with a passphrase that never leaves the PC
    /// (PBKDF2-SHA256 -> AES-256-CBC + HMAC-SHA256 bound to each entry's path). Without a passphrase, data is
    /// stored gzip-compressed but readable.
    /// </summary>
    public class SyncService
    {
        // Not secret: access needs an API key, which is entered in Settings and must never be in this (public) code.
        const string DefaultUrl = "https://kv.204-216-104-109.sslip.io/v1/clipvault/sync";
        const int FormatVersion = 1;
        const int MaxBytes = 16 * 1000 * 1000; // the server's limit for one value
        const int Iterations = 310000;
        const string MetaPath = "meta/key";

        readonly Store store;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly string url;
        string apiKey;
        Snapshot fetched;              // the cloud copy that the next plan is worked out from
        byte[] encKey, macKey;         // null = syncing without encryption (when the mode is "plain")
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ClipVault sync");

        public SyncService(Store store) : this(store, DefaultUrl) { }

        /// <summary>Another address: used to test sync without touching real data.</summary>
        public SyncService(Store store, string url)
        {
            this.store = store;
            this.url = url;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            apiKey = Unprotect(S.SyncServerKey);
            var key = UnprotectBytes(S.SyncKey);
            if (key != null && key.Length == 64) { encKey = key.Take(32).ToArray(); macKey = key.Skip(32).ToArray(); }
        }

        Settings S { get { return store.Settings; } }
        public bool Encrypted { get { return S.SyncMode == "aes"; } }

        public SyncStage Stage
        {
            get
            {
                if (string.IsNullOrEmpty(apiKey)) return SyncStage.NoKey;
                if (S.SyncMode == null) return SyncStage.ChooseEncryption;
                if (S.SyncMode == "aes" && encKey == null) return SyncStage.Unlock;
                return SyncStage.Ready;
            }
        }

        // ---------------- API key ----------------

        /// <summary>Checks the API key with the server and remembers it. Network: off the UI thread.</summary>
        public void Connect(string key)
        {
            key = (key ?? "").Trim();
            if (key.Length == 0 || key.Any(c => c <= ' ' || c > '~')) throw new SyncException("That isn't a valid API key.");
            string old = apiKey;
            apiKey = key;
            Snapshot snap;
            try { snap = Load(); }
            catch { apiKey = old; throw; }
            S.SyncServerKey = Protect(key);
            S.SyncMode = snap == null ? null : snap.Mode;
            S.LastPush = S.LastPull = 0;
            SetKey(null);
            store.SaveSettings();
        }

        /// <summary>Forgets the API key and passphrase on this PC. Items and the cloud data stay.</summary>
        public void Unlink()
        {
            apiKey = null;
            S.SyncServerKey = S.SyncMode = S.SyncCloudId = null;
            S.LastPush = S.LastPull = 0;
            SetKey(null);
            store.Index.Synced.Clear();
            store.Index.Tombstones.Clear();
            store.SaveSettings();
            store.Save();
        }

        /// <summary>Deletes everything sync stored in the cloud. Network: off the UI thread.</summary>
        public void DeleteCloudData()
        {
            try { Request("DELETE", null); }
            catch (NotFound) { }
        }

        // ---------------- encryption ----------------

        /// <summary>
        /// Chooses how the cloud data is stored: with a passphrase (end-to-end encrypted) or without (empty passphrase).
        /// Used on the first PC, and later to turn encryption on/off or change the passphrase: everything already in the
        /// cloud is re-uploaded in the new mode. Network: off the UI thread.
        /// </summary>
        public void ChooseEncryption(string passphrase)
        {
            var meta = new Dictionary<string, object>();
            byte[] newEnc = null, newMac = null;
            if (string.IsNullOrEmpty(passphrase)) meta["mode"] = "plain";
            else
            {
                byte[] salt = new byte[16];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
                Derive(passphrase, salt, out newEnc, out newMac);
                meta["mode"] = "aes";
                meta["salt"] = Convert.ToBase64String(salt);
                meta["iter"] = Iterations;
                meta["check"] = Convert.ToBase64String(Seal(MetaPath, Encoding.UTF8.GetBytes("clipvault-ok"), newEnc, newMac));
            }

            var snap = Load();
            if (snap == null) snap = new Snapshot { Id = Guid.NewGuid().ToString("N") };
            else
            {
                if (S.SyncMode == null)
                {
                    S.SyncMode = snap.Mode;
                    store.SaveSettings();
                    throw new SyncException("Another PC has set up sync in the meantime, so its choice is used.");
                }
                CheckMode(snap);
                foreach (var path in snap.Docs.Keys.ToList())
                {
                    var d = snap.Docs[path];
                    if (GetStr(d, "state") == "active") snap.Docs[path] = Entry(path, Decode(path, d), GetLong(d, "updated"), newEnc, newMac);
                }
            }
            snap.Meta = meta;
            Save(snap);
            S.SyncMode = newEnc == null ? "plain" : "aes";
            SetKey(newEnc == null ? null : newEnc.Concat(newMac).ToArray());
            store.SaveSettings();
        }

        /// <summary>Enters the passphrase on this PC. Throws if it's wrong. Network: off the UI thread.</summary>
        public void Unlock(string passphrase)
        {
            var snap = Load();
            if (snap == null || snap.Mode != "aes")
            {
                S.SyncMode = snap == null ? null : snap.Mode;
                store.SaveSettings();
                return;
            }
            byte[] e, m;
            Derive(passphrase, GetBytes(snap.Meta, "salt"), out e, out m, (int)GetLong(snap.Meta, "iter"));
            if (!Opens(snap, e, m)) throw new SyncException("Wrong passphrase.");
            S.SyncMode = "aes";
            SetKey(e.Concat(m).ToArray());
            store.SaveSettings();
        }

        static bool Opens(Snapshot snap, byte[] enc, byte[] mac)
        {
            byte[] check = Open(MetaPath, GetBytes(snap.Meta, "check"), enc, mac);
            return check != null && Encoding.UTF8.GetString(check) == "clipvault-ok";
        }

        /// <summary>Another PC may have deleted the cloud data or changed its encryption: notice before reading or writing anything.</summary>
        void CheckMode(Snapshot snap)
        {
            string mode = snap == null ? null : snap.Mode;
            if (mode == S.SyncMode && (mode != "aes" || Opens(snap, encKey, macKey))) return;
            S.SyncMode = mode;
            SetKey(null);
            store.SaveSettings();
            throw new SyncException(mode == null ? "The cloud data was deleted. Choose whether to encrypt, then Push."
                : mode == "aes" ? "The passphrase was changed on another PC. Enter the new one."
                : "Encryption was turned off on another PC. Press Push or Pull again to continue without it.");
        }

        void SetKey(byte[] key64)
        {
            encKey = key64 == null ? null : key64.Take(32).ToArray();
            macKey = key64 == null ? null : key64.Skip(32).ToArray();
            S.SyncKey = key64 == null ? null : Convert.ToBase64String(ProtectedData.Protect(key64, Entropy, DataProtectionScope.CurrentUser));
        }

        static void Derive(string passphrase, byte[] salt, out byte[] enc, out byte[] mac, int iterations = Iterations)
        {
            using (var kdf = new Rfc2898DeriveBytes(passphrase, salt, iterations, HashAlgorithmName.SHA256))
            {
                byte[] k = kdf.GetBytes(64);
                enc = k.Take(32).ToArray();
                mac = k.Skip(32).ToArray();
            }
        }

        /// <summary>AES-256-CBC with a random IV, then HMAC-SHA256 over path + IV + ciphertext (so a blob can't be moved to another entry).</summary>
        static byte[] Seal(string path, byte[] plain, byte[] enc, byte[] mac)
        {
            using (var aes = Aes.Create())
            {
                aes.Key = enc; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                aes.GenerateIV();
                byte[] ct;
                using (var e = aes.CreateEncryptor()) ct = e.TransformFinalBlock(plain, 0, plain.Length);
                byte[] body = aes.IV.Concat(ct).ToArray();
                byte[] tag = Mac(mac, path, body);
                return body.Concat(tag).ToArray();
            }
        }

        /// <summary>Checks the HMAC and decrypts; null if it doesn't verify (wrong key or tampered).</summary>
        static byte[] Open(string path, byte[] blob, byte[] enc, byte[] mac)
        {
            if (blob == null || blob.Length < 16 + 16 + 32) return null;
            byte[] body = blob.Take(blob.Length - 32).ToArray(), tag = blob.Skip(blob.Length - 32).ToArray();
            byte[] expect = Mac(mac, path, body);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= tag[i] ^ expect[i]; // constant-time compare
            if (diff != 0) return null;
            using (var aes = Aes.Create())
            {
                aes.Key = enc; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                aes.IV = body.Take(16).ToArray();
                using (var d = aes.CreateDecryptor()) return d.TransformFinalBlock(body, 16, body.Length - 16);
            }
        }

        static byte[] Mac(byte[] key, string path, byte[] body)
        {
            using (var h = new HMACSHA256(key)) return h.ComputeHash(Encoding.UTF8.GetBytes(path).Concat(new byte[] { 0 }).Concat(body).ToArray());
        }

        // ---------------- push ----------------

        /// <summary>Reads the cloud state. Network: off the UI thread.</summary>
        public Dictionary<string, RemoteDoc> FetchRemote()
        {
            RequireReady();
            var snap = Load();
            CheckMode(snap);
            var all = new Dictionary<string, RemoteDoc>();
            foreach (var kv in snap.Docs)
            {
                string state = GetStr(kv.Value, "state") ?? "active";
                all[kv.Key] = new RemoteDoc
                {
                    Path = kv.Key, Id = kv.Key.Substring(kv.Key.IndexOf('/') + 1), State = state, Updated = GetLong(kv.Value, "updated"),
                    Fields = state == "active" ? Decode(kv.Key, kv.Value) : new Dictionary<string, object>()
                };
            }
            fetched = snap;
            return all;
        }

        void RequireReady()
        {
            if (Stage == SyncStage.NoKey) throw new SyncException("Enter the API key first.");
            if (Stage == SyncStage.ChooseEncryption) throw new SyncException("Choose whether to encrypt first.");
            if (Stage == SyncStage.Unlock) throw new SyncException("Enter your sync passphrase first.");
        }

        /// <summary>
        /// The "already synced" notes only hold for the cloud copy they were made with. A new copy (first use of this
        /// server, or the cloud data was deleted) starts fresh, so everything is compared and sent again.
        /// </summary>
        void MatchCloudCopy()
        {
            if (S.SyncCloudId == fetched.Id) return;
            store.Index.Synced.Clear();
            store.Index.Tombstones.Clear();
            S.SyncCloudId = fetched.Id;
            store.Save();
            store.SaveSettings();
        }

        /// <summary>Works out what a Push would send (UI thread: reads the store).</summary>
        public SyncPlan PlanPush(Dictionary<string, RemoteDoc> remote)
        {
            MatchCloudCopy();
            var plan = new SyncPlan { IsPush = true, BasedOn = fetched.Raw };
            foreach (var e in LocalEntities())
            {
                string synced;
                if (store.Index.Synced.TryGetValue(e.Path, out synced) && synced == e.Hash) continue;
                RemoteDoc r;
                remote.TryGetValue(e.Path, out r);
                if (r != null && r.State == "active" && RemoteHash(r) == e.Hash) { plan.RecordSynced[e.Path] = e.Hash; continue; }
                if (r != null && r.Updated > e.Updated) { plan.SkippedNewer++; continue; }
                plan.Writes[e.Path] = Entry(e.Path, e.Fields(), e.Updated, encKey, macKey);
                plan.RecordSynced[e.Path] = e.Hash;
                if (r != null && r.State == "active") plan.Changed++; else plan.Added++;
            }
            foreach (var t in store.Index.Tombstones)
            {
                RemoteDoc r;
                remote.TryGetValue(t.Path, out r);
                plan.TombstonesDone.Add(t);
                if (r == null || r.State != "active") continue;
                if (r.Updated > t.At) { plan.SkippedNewer++; continue; }
                plan.Writes[t.Path] = new Dictionary<string, object> { { "state", t.State }, { "updated", t.At } };
                if (t.State == "unpinned") plan.Unpinned++; else plan.Removed++;
            }
            long cutoff = DateTime.UtcNow.AddDays(-30).Ticks; // removal markers that every regularly syncing PC has seen
            foreach (var r in remote.Values.Where(x => x.State != "active" && x.Updated < cutoff)) if (!plan.Writes.ContainsKey(r.Path)) plan.Writes[r.Path] = null;
            return plan;
        }

        /// <summary>Sends a planned Push, unless another PC changed the cloud since the preview. Network: off the UI thread.</summary>
        public void ExecutePush(SyncPlan plan)
        {
            var snap = Load();
            if (snap == null || snap.Raw != plan.BasedOn) throw new SyncException("Another PC changed the cloud data just now. Press Push again.");
            foreach (var kv in plan.Writes)
                if (kv.Value == null) snap.Docs.Remove(kv.Key); else snap.Docs[kv.Key] = kv.Value;
            Save(snap);
        }

        public void FinishPush(SyncPlan plan)
        {
            foreach (var kv in plan.RecordSynced) store.Index.Synced[kv.Key] = kv.Value;
            foreach (var t in plan.TombstonesDone) store.Index.Tombstones.Remove(t);
            S.LastPush = DateTime.UtcNow.Ticks;
            store.Save();
            store.SaveSettings();
        }

        // ---------------- pull ----------------

        /// <summary>Works out what a Pull would change here (UI thread: reads the store).</summary>
        public SyncPlan PlanPull(Dictionary<string, RemoteDoc> remote)
        {
            MatchCloudCopy();
            var plan = new SyncPlan { IsPush = false };
            var local = LocalEntities().ToDictionary(e => e.Path);
            foreach (var r in remote.Values.OrderBy(d => d.Path.StartsWith("tags/") ? 0 : d.Path.StartsWith("folders/") ? 1 : 2))
            {
                LocalEntity l;
                local.TryGetValue(r.Path, out l);
                string synced;
                store.Index.Synced.TryGetValue(r.Path, out synced);
                bool changedHere = l != null && l.Hash != synced;
                var doc = r;

                if (r.State == "active")
                {
                    string rh = RemoteHash(r);
                    if (l != null && l.Hash == rh) { plan.RecordSynced[r.Path] = rh; continue; }
                    if (l == null && AdoptTwin(plan, r, rh)) continue;
                    if (changedHere && l.Updated > r.Updated) { plan.SkippedNewer++; continue; }
                    plan.LocalChanges.Add(() => ApplyActive(doc));
                    plan.RecordSynced[r.Path] = rh;
                    if (l == null && !(r.Path.StartsWith("items/") && store.Index.Items.Any(i => i.Id == r.Id))) plan.Added++; else plan.Changed++;
                }
                else
                {
                    if (l == null) { plan.ForgetSynced.Add(r.Path); continue; }
                    if (changedHere && l.Updated > r.Updated) { plan.SkippedNewer++; continue; }
                    plan.LocalChanges.Add(() => ApplyRemoved(doc));
                    plan.ForgetSynced.Add(r.Path);
                    if (r.State == "unpinned") plan.Unpinned++; else plan.Removed++;
                }
            }
            return plan;
        }

        public void ApplyPull(SyncPlan plan)
        {
            store.Batch(() =>
            {
                foreach (var change in plan.LocalChanges) change();
                foreach (var kv in plan.RecordSynced) store.Index.Synced[kv.Key] = kv.Value;
                foreach (var p in plan.ForgetSynced) store.Index.Synced.Remove(p);
            });
            S.LastPull = DateTime.UtcNow.Ticks;
            store.SaveSettings();
        }

        /// <summary>
        /// The same thing was made separately on both PCs (same pinned text, or a tag with the same name):
        /// use the cloud's id for the local one instead of adding a copy.
        /// </summary>
        bool AdoptTwin(SyncPlan plan, RemoteDoc r, string rh)
        {
            var doc = r;
            if (r.Path.StartsWith("items/"))
            {
                string text = GetStr(r.Fields, "text") ?? "";
                var twin = store.Index.Items.FirstOrDefault(i => i.Kind == ItemKind.Text && i.Pinned
                    && !store.Index.Synced.ContainsKey("items/" + i.Id) && store.GetText(i) == text);
                if (twin == null) return false;
                plan.LocalChanges.Add(() => { store.ChangeId(twin, doc.Id); ApplyActive(doc); });
            }
            else if (r.Path.StartsWith("tags/"))
            {
                string name = GetStr(r.Fields, "name");
                string twin = store.Index.Tags.FirstOrDefault(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
                if (twin == null || store.Index.Synced.ContainsKey("tags/" + store.TagId(twin))) return false;
                plan.LocalChanges.Add(() => { store.Index.TagIds[twin] = doc.Id; ApplyActive(doc); });
            }
            else return false;
            plan.RecordSynced[r.Path] = rh;
            plan.Changed++;
            return true;
        }

        void ApplyActive(RemoteDoc r)
        {
            var f = r.Fields;
            if (r.Path.StartsWith("tags/"))
            {
                string name = GetStr(f, "name") ?? "Tag";
                string tag = store.Index.Tags.FirstOrDefault(t => store.TagId(t) == r.Id)
                    ?? store.Index.Tags.FirstOrDefault(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
                if (tag == null) { store.Index.Tags.Add(name); tag = name; }
                store.Index.TagIds[tag] = r.Id;
                string icon = GetStr(f, "icon"), localIcon = store.TagIcon(tag);
                if (icon != null) store.Index.TagIcons[tag] = icon;                                              // built-in icons sync
                else if (localIcon != null && !localIcon.StartsWith("file:")) store.Index.TagIcons.Remove(tag); // a custom image stays
                store.Index.TagUpdated[tag] = r.Updated;
            }
            else if (r.Path.StartsWith("folders/"))
            {
                var folder = store.FindFolder(r.Id);
                if (folder == null) { folder = new Folder { Id = r.Id, Created = GetLong(f, "created") }; store.Index.Folders.Add(folder); }
                folder.Name = GetStr(f, "name") ?? "Folder";
                folder.ParentId = GetStr(f, "parent");
                folder.Tab = TagNameForId(GetStr(f, "tab"));
                folder.Updated = r.Updated;
            }
            else
            {
                string text = GetStr(f, "text") ?? "";
                var item = store.Index.Items.FirstOrDefault(i => i.Id == r.Id);
                if (item == null) item = store.AddFromSync(r.Id, text, GetLong(f, "created"));
                else if (store.GetText(item) != text) store.UpdateText(item, text);
                item.Pinned = true;
                item.Tag = TagNameForId(GetStr(f, "tag"));
                if (f.ContainsKey("note")) item.Note = GetStr(f, "note"); // missing = written by a version without notes: keep ours
                string folderId = GetStr(f, "folder");
                item.FolderId = folderId != null && store.FindFolder(folderId) != null ? folderId : null;
                item.Updated = r.Updated;
            }
        }

        /// <summary>Items and folders refer to tags by their sync id; turn it back into this PC's tag name.</summary>
        string TagNameForId(string tagId)
        {
            return tagId == null ? null : store.Index.Tags.FirstOrDefault(t => store.TagId(t) == tagId);
        }

        void ApplyRemoved(RemoteDoc r)
        {
            store.Index.Synced.Remove(r.Path); // so the local change below isn't sent back as a new removal
            if (r.Path.StartsWith("tags/"))
            {
                string tag = store.Index.Tags.FirstOrDefault(t => store.TagId(t) == r.Id);
                if (tag != null) store.DeleteTag(tag);
            }
            else if (r.Path.StartsWith("folders/"))
            {
                var folder = store.FindFolder(r.Id);
                if (folder == null) return;
                foreach (var i in store.Index.Items.Where(x => x.FolderId == folder.Id)) i.FolderId = folder.ParentId;
                foreach (var sub in store.Index.Folders.Where(x => x.ParentId == folder.Id)) sub.ParentId = folder.ParentId;
                store.Index.Folders.Remove(folder);
            }
            else
            {
                var item = store.Index.Items.FirstOrDefault(i => i.Id == r.Id);
                if (item == null) return;
                if (r.State == "unpinned") store.SetPin(item, false, null);
                else store.Delete(item);
            }
        }

        // ---------------- what syncs ----------------

        class LocalEntity
        {
            public string Path, Hash;
            public long Updated;
            public Func<Dictionary<string, object>> Fields;
        }

        IEnumerable<LocalEntity> LocalEntities()
        {
            foreach (var t in store.Index.Tags.ToList())
            {
                string tag = t, id = store.TagId(t), icon = GlyphOnly(store.TagIcon(t));
                long upd;
                store.Index.TagUpdated.TryGetValue(t, out upd);
                yield return new LocalEntity
                {
                    Path = "tags/" + id, Hash = Fingerprint("tag", tag, icon), Updated = upd,
                    Fields = () => new Dictionary<string, object> { { "name", tag }, { "icon", icon } }
                };
            }
            foreach (var x in store.Index.Folders.ToList())
            {
                var f = x;
                string tab = f.Tab == null ? null : store.TagId(f.Tab);
                yield return new LocalEntity
                {
                    Path = "folders/" + f.Id, Hash = Fingerprint("folder", f.Name, f.ParentId, tab), Updated = f.Updated,
                    Fields = () => new Dictionary<string, object> { { "name", f.Name }, { "parent", f.ParentId }, { "tab", tab }, { "created", f.Created } }
                };
            }
            foreach (var x in store.Index.Items.Where(i => i.Kind == ItemKind.Text && i.Pinned).ToList())
            {
                var i = x;
                string text = store.GetText(i) ?? "", tag = i.Tag == null ? null : store.TagId(i.Tag);
                yield return new LocalEntity
                {
                    Path = "items/" + i.Id, Hash = ItemHash(text, tag, i.FolderId, i.Note), Updated = i.Updated,
                    Fields = () => new Dictionary<string, object> { { "text", text }, { "tag", tag }, { "folder", i.FolderId }, { "note", i.Note }, { "created", i.Created } }
                };
            }
        }

        static string GlyphOnly(string icon) { return icon != null && icon.StartsWith("glyph:") ? icon : null; }

        string RemoteHash(RemoteDoc r)
        {
            var f = r.Fields;
            if (r.Path.StartsWith("tags/")) return Fingerprint("tag", GetStr(f, "name"), GetStr(f, "icon"));
            if (r.Path.StartsWith("folders/")) return Fingerprint("folder", GetStr(f, "name"), GetStr(f, "parent"), GetStr(f, "tab"));
            return ItemHash(GetStr(f, "text") ?? "", GetStr(f, "tag"), GetStr(f, "folder"), GetStr(f, "note"));
        }

        /// <summary>Items without a note keep the fingerprint they had before notes existed, so they don't all sync again.</summary>
        static string ItemHash(string text, string tag, string folder, string note)
        {
            return note == null ? Fingerprint("item", text, tag, folder) : Fingerprint("item", text, tag, folder, note);
        }

        static string Fingerprint(params string[] parts)
        {
            using (var sha = SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\u001F", parts.Select(p => p ?? "\u0000").ToArray()))));
        }

        // ---------------- entry encoding ----------------
        // An entry is { data, state, updated }. data = base64 of 1 flag byte + payload, where the payload is the
        // gzip-compressed JSON of the entry's fields, encrypted (flag 2) or not (flag 1). state/updated stay
        // readable: they're needed to merge, and say nothing about the content.

        Dictionary<string, object> Entry(string path, Dictionary<string, object> fields, long updated, byte[] enc, byte[] mac)
        {
            byte[] packed = Gzip(Encoding.UTF8.GetBytes(json.Serialize(fields)));
            byte[] data = enc == null ? new byte[] { 1 }.Concat(packed).ToArray() : new byte[] { 2 }.Concat(Seal(path, packed, enc, mac)).ToArray();
            return new Dictionary<string, object> { { "data", Convert.ToBase64String(data) }, { "state", "active" }, { "updated", updated } };
        }

        Dictionary<string, object> Decode(string path, Dictionary<string, object> raw)
        {
            byte[] data = GetBytes(raw, "data");
            if (data == null || data.Length < 2) return new Dictionary<string, object>();
            byte[] packed;
            if (data[0] == 1) packed = data.Skip(1).ToArray();
            else if (data[0] == 2)
            {
                if (encKey == null) throw new SyncException("The cloud data is encrypted. Enter your sync passphrase.");
                packed = Open(path, data.Skip(1).ToArray(), encKey, macKey);
                if (packed == null) throw new SyncException("Some synced data couldn't be decrypted.");
            }
            else throw new SyncException("This synced data was made by a newer ClipVault. Update ClipVault.");
            return json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(Gunzip(packed)));
        }

        static byte[] Gzip(byte[] raw)
        {
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionMode.Compress, true)) gz.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }
        }

        static byte[] Gunzip(byte[] data)
        {
            using (var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var ms = new MemoryStream()) { gz.CopyTo(ms); return ms.ToArray(); }
        }

        static string GetStr(Dictionary<string, object> f, string key)
        {
            object v;
            string s = f != null && f.TryGetValue(key, out v) ? v as string : null;
            return string.IsNullOrEmpty(s) && key != "text" ? null : s; // empty tag/folder/name means "none"
        }

        static long GetLong(Dictionary<string, object> f, string key)
        {
            object v;
            return f != null && f.TryGetValue(key, out v) && v != null ? Convert.ToInt64(v) : 0;
        }

        static byte[] GetBytes(Dictionary<string, object> f, string key)
        {
            string s = GetStr(f, key);
            return s == null ? null : Convert.FromBase64String(s);
        }

        // ---------------- server ----------------

        /// <summary>The whole cloud copy: { version, id, meta: { mode, salt, iter, check }, docs: { path: entry } }.</summary>
        class Snapshot
        {
            public string Id;   // random, made when the cloud copy is first created
            public string Raw;  // exactly as read, to notice changes by another PC
            public Dictionary<string, object> Meta;
            public Dictionary<string, Dictionary<string, object>> Docs = new Dictionary<string, Dictionary<string, object>>();
            public string Mode { get { return GetStr(Meta, "mode"); } }
        }

        /// <summary>Reads the cloud copy; null when there is none yet.</summary>
        Snapshot Load()
        {
            string raw;
            try { raw = Request("GET", null); }
            catch (NotFound) { return null; }
            Snapshot snap = null;
            long version = 0;
            try
            {
                var r = json.Deserialize<Dictionary<string, object>>(raw);
                version = GetLong(r, "version");
                if (version == FormatVersion)
                {
                    snap = new Snapshot { Id = GetStr(r, "id"), Raw = raw, Meta = (Dictionary<string, object>)r["meta"] };
                    foreach (var kv in (Dictionary<string, object>)r["docs"]) snap.Docs[kv.Key] = (Dictionary<string, object>)kv.Value;
                }
            }
            catch (Exception ex) { Log.Write(ex); snap = null; }
            if (version > FormatVersion) throw new SyncException("The cloud data was made by a newer ClipVault. Update ClipVault.");
            if (snap == null || snap.Id == null || (snap.Mode != "plain" && snap.Mode != "aes")) throw new SyncException("The cloud data couldn't be read. Nothing was changed.");
            return snap;
        }

        void Save(Snapshot snap)
        {
            byte[] body = Encoding.UTF8.GetBytes(json.Serialize(new Dictionary<string, object> {
                { "version", FormatVersion }, { "id", snap.Id }, { "meta", snap.Meta }, { "docs", snap.Docs } }));
            if (body.Length > MaxBytes) throw new SyncException("Your pinned text is too large to sync (the limit is 16 MB). Nothing was sent.");
            Request("PUT", body);
        }

        class NotFound : Exception { }

        string Request(string method, byte[] body)
        {
            if (string.IsNullOrEmpty(apiKey)) throw new SyncException("Enter the API key first.");
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.AllowAutoRedirect = false;
            req.Headers["Authorization"] = "Bearer " + apiKey;
            try
            {
                if (body != null)
                {
                    req.ContentType = "application/json";
                    req.ContentLength = body.Length;
                    using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var rd = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    if ((int)resp.StatusCode >= 300) throw new SyncException("The sync server gave an unexpected answer.");
                    return rd.ReadToEnd();
                }
            }
            catch (WebException ex)
            {
                var http = ex.Response as HttpWebResponse;
                if (http == null) throw new SyncException("Couldn't reach the sync server. Check your internet connection.");
                string text;
                using (var rd = new StreamReader(http.GetResponseStream(), Encoding.UTF8)) text = rd.ReadToEnd();
                // Only the server's own "no such key" means there's no data yet; any other 404 must not look like an empty cloud.
                if (http.StatusCode == HttpStatusCode.NotFound && text.Contains("no such key")) throw new NotFound();
                if (http.StatusCode == HttpStatusCode.Unauthorized) throw new SyncException("The sync server doesn't accept this API key.");
                if (http.StatusCode == HttpStatusCode.Forbidden)
                    throw new SyncException(text.Contains("read-only") ? "This API key is read-only: it can Pull but not Push." : "This API key isn't for ClipVault.");
                Log.Write("Sync error: " + ex.Message + " " + text);
                throw new SyncException("Sync server error (" + (int)http.StatusCode + "). Try again in a moment.");
            }
        }

        // ---------------- local secret storage (Windows DPAPI, this user only) ----------------

        static string Protect(string s)
        {
            return string.IsNullOrEmpty(s) ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), Entropy, DataProtectionScope.CurrentUser));
        }

        static string Unprotect(string s)
        {
            var b = UnprotectBytes(s);
            return b == null ? null : Encoding.UTF8.GetString(b);
        }

        static byte[] UnprotectBytes(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return ProtectedData.Unprotect(Convert.FromBase64String(s), Entropy, DataProtectionScope.CurrentUser); }
            catch { return null; }
        }
    }
}
