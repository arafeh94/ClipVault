using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using MyAppsSdk;

namespace ClipVault
{
    /// <summary>One of the ten places this PC has in the account for what it copies.</summary>
    [DataContract]
    public class SentCopy
    {
        [DataMember] public int Slot;              // 0 to 9
        [DataMember] public string Hash;           // of what is in it now
        [DataMember] public long Copied;           // UTC ticks
    }

    /// <summary>What this PC sent of what it copied, and what the other devices copied. In copies.json, apart from the history.</summary>
    [DataContract]
    public class CopyBook
    {
        [DataMember] public string Sender;                                // this PC while it is signed in: 8 random hex characters
        [DataMember] public List<string> Before = new List<string>();     // who it was the times before that
        [DataMember] public List<SentCopy> Sent = new List<SentCopy>();
        [DataMember] public List<ClipItem> Items = new List<ClipItem>();  // from the other devices, the newest first, at most ten
        [DataMember] public Dictionary<string, long> Seen = new Dictionary<string, long>(); // slot -> when the last copy that came in it was made, so one that was deleted, pinned or pushed out doesn't come back
    }

    /// <summary>
    /// Everything copied on a device goes to the Synced tab of the person's other devices. The rules and the format are shared with ClipVault for
    /// Android: a device writes c:{sender}:{slot}, ten slots used round and round, so nothing has to be deleted when something new comes.
    /// Runs on the UI thread; making pictures small, reading and writing them, and handing things to the SDK happen elsewhere.
    /// </summary>
    sealed class CopySync : IDisposable
    {
        public const int Most = 10;
        static readonly Regex GoodId = new Regex(@"\Ac:([0-9a-f]{8}):[0-9]\z");
        static readonly long Twice = TimeSpan.FromSeconds(2).Ticks, Forgotten = TimeSpan.FromDays(30).Ticks;

        sealed class Copy { public ClipItem Item; public string Hash, Json; public long At; }

        readonly Store store;
        readonly Cloud cloud;
        readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
        readonly DispatcherTimer soon;
        List<Copy> waiting = new List<Copy>(), making;
        string lastHash;
        long lastAt;
        int turn;                                  // goes up when what is on its way must not be sent any more
        Task line = Task.FromResult(0);            // the SDK gets things in this order

        public CopySync(Store store, Cloud cloud)
        {
            this.store = store;
            this.cloud = cloud;
            soon = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(400) };
            soon.Tick += delegate { Send(); };
        }

        CopyBook Book { get { return store.Copies; } }

        public static bool IsCopy(string id) { return id.StartsWith("c:", StringComparison.Ordinal); }

        public void Start() { if (!cloud.IsSignedIn && (Book.Sender != null || Book.Items.Count > 0)) SignedOut(); }

        // ---------------- sending ----------------

        /// <summary>Something was copied on this PC. Only notes it: this is in the way of every copy.</summary>
        public void Copied(ClipItem item)
        {
            if (item.Kind == ItemKind.Files || !store.Settings.SyncCopies) return;
            long now = Store.Now;
            if (item.Hash == lastHash && now - lastAt < Twice) return; // some apps copy twice
            lastHash = item.Hash;
            lastAt = now;
            waiting.RemoveAll(c => c.Hash == item.Hash);
            waiting.Add(new Copy { Item = item, Hash = item.Hash, At = item.Created });
            if (waiting.Count > Most) waiting.RemoveAt(0);
            if (!soon.IsEnabled) soon.Start(); // what is copied until then goes along
        }

        async void Send()
        {
            soon.Stop();
            if (making != null) return; // it looks again when it is done
            var now = making = waiting;
            waiting = new List<Copy>();
            int t = turn;
            try
            {
                await Task.Run(() => { if (cloud.IsSignedIn) foreach (var c in now) c.Json = Make(c); });
                if (t == turn) await Save(Place(now));
            }
            catch (Exception ex) { Log.Write(ex); }
            finally { making = null; }
            if (waiting.Count > 0) soon.Start();
        }

        /// <summary>What is sent, or null when it is too big or already gone.</summary>
        string Make(Copy c)
        {
            try
            {
                var f = new Dictionary<string, object> { { "kind", "copy" }, { "copied", c.At } };
                if (c.Item.Kind == ItemKind.Text)
                {
                    if (c.Item.TextInFile && !File.Exists(store.FilePath(c.Item, ".txt"))) return null;
                    f["type"] = "text";
                    f["text"] = store.GetText(c.Item);
                }
                else
                {
                    string came = store.FilePath(c.Item, ".jpg");
                    var jpeg = File.Exists(came) ? File.ReadAllBytes(came) : Pictures.Small(store.FilePath(c.Item, ".png"));
                    if (jpeg == null) return null;
                    f["type"] = "image";
                    f["data"] = Convert.ToBase64String(jpeg);
                    f["hash"] = c.Hash.Substring(2).ToLowerInvariant();
                }
                string text = Json().Serialize(f);
                return Encoding.UTF8.GetByteCount(text) > Cloud.MaxItemBytes ? null : text;
            }
            catch (Exception ex) { Log.Write("Sync: a copy couldn't be read: " + ex.Message); return null; }
        }

        /// <summary>Gives each its slot: the one that has the same content, else a free one, else the oldest.</summary>
        List<CloudChange> Place(IEnumerable<Copy> copies)
        {
            var list = new List<CloudChange>();
            foreach (var c in copies.Where(x => x.Json != null))
            {
                var slot = Book.Sent.FirstOrDefault(s => s.Hash == c.Hash);
                if (slot == null && Book.Sent.Count < Most)
                    Book.Sent.Add(slot = new SentCopy { Slot = Enumerable.Range(0, Most).First(n => Book.Sent.All(s => s.Slot != n)) });
                if (slot == null) slot = Book.Sent.OrderBy(s => s.Copied).First();
                slot.Hash = c.Hash;
                slot.Copied = c.At;
                list.Add(new CloudChange { Id = IdOf(slot), Text = c.Json });
            }
            if (list.Count > 0) store.SaveCopies();
            return list;
        }

        string IdOf(SentCopy s)
        {
            if (Book.Sender == null)
            {
                var b = new byte[4];
                using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
                Book.Sender = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            }
            return "c:" + Book.Sender + ":" + s.Slot;
        }

        Task Save(List<CloudChange> list)
        {
            if (list.Count == 0) return line;
            return line = line.ContinueWith(_ =>
            {
                try { cloud.Save(list); } catch (Exception ex) { Log.Write(ex); }
            }, TaskScheduler.Default);
        }

        static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }; }

        void Stop() { turn++; soon.Stop(); waiting.Clear(); lastHash = null; }

        /// <summary>The switch in Settings. Off: nothing more is sent and what this PC sent goes from the account.</summary>
        public void Switch(bool on)
        {
            store.Settings.SyncCopies = on;
            store.SaveSettings();
            if (on) return;
            Stop();
            var gone = Book.Sent.Select(s => new CloudChange { Id = IdOf(s) }).ToList();
            Book.Sent.Clear();
            store.SaveCopies();
            Save(gone);
        }

        /// <summary>The list goes, and the next time this PC is someone new.</summary>
        public void SignedOut()
        {
            Stop();
            if (Book.Sender != null) Book.Before.Add(Book.Sender);
            Book.Sender = null;
            Book.Sent.Clear();
            Book.Seen.Clear();
            store.ClearCopies();
        }

        /// <summary>Copied and closed at once: still handed to the SDK, which keeps it on disk.</summary>
        public void Dispose()
        {
            var last = (making ?? new List<Copy>()).Concat(waiting).Select(c => new Copy { Item = c.Item, Hash = c.Hash, At = c.At }).ToList();
            Stop();
            if (last.Count > 0 && cloud.IsSignedIn)
            {
                foreach (var c in last) c.Json = Make(c);
                Save(Place(last));
            }
            line.Wait(3000);
        }

        // ---------------- receiving ----------------

        /// <summary>Called on the SDK's thread, so pictures are read and written there.</summary>
        public void Receive(IList<CloudChange> changes)
        {
            var copies = changes.Where(c => IsCopy(c.Id)).ToList();
            if (copies.Count == 0) return;
            string me = null;
            List<string> before = null;
            Dictionary<string, string> have = null;
            Dictionary<string, long> seen = null;
            ui.Invoke(new Action(() => { me = Book.Sender; before = Book.Before.ToList(); have = Book.Items.ToDictionary(i => i.Slot, i => i.Hash); seen = new Dictionary<string, long>(Book.Seen); }));

            long now = Store.Now;
            var gone = new List<string>();      // slots with nothing for the list in them
            var old = new List<CloudChange>();  // to delete from the account
            var found = new List<Came>();
            foreach (var c in copies)
            {
                var id = GoodId.Match(c.Id);
                if (!id.Success || id.Groups[1].Value == me) continue;
                if (c.Deleted) { gone.Add(c.Id); seen.Remove(c.Id); continue; }
                if (before.Contains(id.Groups[1].Value)) { old.Add(Removed(c)); continue; } // this PC sent it before it signed out
                var came = Read(c);
                if (came == null) continue;
                if (now - came.Copied > Forgotten) { gone.Add(c.Id); old.Add(Removed(c)); continue; } // from a device that isn't used any more
                long last;
                if (seen.TryGetValue(c.Id, out last) && last == came.Copied) continue; // came before
                seen[c.Id] = came.Copied;
                found.Add(came);
            }
            found = found.OrderByDescending(x => x.Copied).ToList();
            gone.AddRange(found.Skip(Most).Select(x => x.Slot));
            var items = new List<ClipItem>();
            foreach (var x in found.Take(Most))
            {
                string known;
                bool same = have.TryGetValue(x.Slot, out known) && known == x.Hash;
                try { items.Add(store.PrepareCopy(x.Slot, x.Hash, x.Text, same ? null : x.Jpeg, Math.Min(x.Copied, now), x.Copied)); } // the other clock can be ahead
                catch (Exception ex) { if (!(ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException)) throw; Log.Write("Sync: a copied picture couldn't be read: " + ex.Message); }
            }
            ui.Invoke(new Action(() =>
            {
                if (!cloud.IsSignedIn) { foreach (var i in items) store.DropCopyFiles(i); return; }
                Book.Seen = seen;
                store.PutCopies(items, gone);
                Save(old);
            }));
        }

        /// <summary>As if it was deleted right after it was sent, so what that device copied since stays.</summary>
        static CloudChange Removed(CloudChange c) { return new CloudChange { Id = c.Id, ChangedAt = c.ChangedAt.AddMilliseconds(1) }; }

        sealed class Came { public string Slot, Hash, Text; public byte[] Jpeg; public long Copied; }

        /// <summary>Null when it is broken, or something a newer version sends.</summary>
        static Came Read(CloudChange c)
        {
            try
            {
                var f = Json().Deserialize<Dictionary<string, object>>(c.Text);
                object kind, type, copied, text, data, hash;
                if (f == null || !f.TryGetValue("kind", out kind) || !"copy".Equals(kind) || !f.TryGetValue("type", out type) || !f.TryGetValue("copied", out copied) || !(copied is long || copied is decimal || copied is double)) return null;
                var came = new Came { Slot = c.Id, Copied = Convert.ToInt64(copied) };
                if (came.Copied <= 0) return null;
                if ("text".Equals(type) && f.TryGetValue("text", out text))
                {
                    came.Text = text as string;
                    if (string.IsNullOrEmpty(came.Text)) return null;
                    came.Hash = Store.TextHash(came.Text);
                    return came;
                }
                if (!"image".Equals(type) || !f.TryGetValue("data", out data) || !f.TryGetValue("hash", out hash) || !(data is string) || string.IsNullOrEmpty(hash as string)) return null;
                came.Jpeg = Convert.FromBase64String((string)data);
                came.Hash = "I:" + ((string)hash).ToUpperInvariant();
                return came;
            }
            catch (Exception ex) { if (!(ex is ArgumentException || ex is InvalidOperationException || ex is FormatException || ex is OverflowException)) throw; Log.Write("Sync: a copy from another device couldn't be read (" + ex.GetType().Name + ")"); return null; } // the message can quote it
        }
    }
}
