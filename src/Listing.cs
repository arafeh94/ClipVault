using System;
using System.Collections.Generic;
using System.Linq;

namespace ClipVault
{
    /// <summary>Which items a tab shows, and in what order. Apart from the window, so it can be tested without one.</summary>
    public static class Listing
    {
        public const string All = "\u0001all", Text = "\u0001text", Images = "\u0001images", Files = "\u0001files", Synced = "\u0001synced";

        /// <summary>All, Text, Images and Files (as opposed to Synced and a tag's tab).</summary>
        public static bool IsBuiltIn(string tab) { return tab == null || tab == All || tab == Text || tab == Images || tab == Files; }

        public static bool Has(string tab, ClipItem i)
        {
            if (tab == null || tab == All) return true;
            if (tab == Text) return i.Kind == ItemKind.Text;
            if (tab == Images) return i.Kind == ItemKind.Image;
            if (tab == Files) return i.Kind == ItemKind.Files;
            if (tab == Synced) return i.Slot != null;
            return i.Tag == tab;
        }

        /// <summary>History first, the last copied on top, then the pins. Tag tabs and folders show their own. Searching looks in every folder.</summary>
        public static IEnumerable<ClipItem> Items(IEnumerable<ClipItem> items, string tab, string folder, bool searching)
        {
            bool builtIn = IsBuiltIn(tab);
            return items.Where(i => Has(tab, i))
                .Where(i => searching || (i.FolderId == folder && (!builtIn || i.Tag == null))) // tagged items live only in their tag's tab
                .OrderBy(i => i.Pinned)
                .ThenByDescending(i => i.Created);
        }

        /// <summary>The Synced tab: what other devices copied, the newest first, without what is pinned here.</summary>
        public static IEnumerable<ClipItem> Copies(Store store)
        {
            var pinned = new HashSet<string>(store.Index.Items.Where(i => i.Pinned).Select(i => i.Hash));
            return store.Copies.Items.Where(i => !pinned.Contains(i.Hash)).OrderByDescending(i => i.Created);
        }
    }
}
