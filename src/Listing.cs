using System;
using System.Collections.Generic;
using System.Linq;

namespace ClipVault
{
    /// <summary>Which items a tab shows, and in what order. Apart from the window, so it can be tested without one.</summary>
    public static class Listing
    {
        public const string All = "\u0001all", Text = "\u0001text", Images = "\u0001images", Files = "\u0001files", Synced = "\u0001synced";

        /// <summary>How long a pin from another device stays among the copied items (the same on the phone).</summary>
        public static readonly long ArrivalStays = TimeSpan.FromDays(7).Ticks;

        /// <summary>All, Text, Images and Files (as opposed to Synced and a tag's tab).</summary>
        public static bool IsBuiltIn(string tab) { return tab == null || tab == All || tab == Text || tab == Images || tab == Files; }

        public static bool Has(string tab, ClipItem i)
        {
            if (tab == null || tab == All) return true;
            if (tab == Text) return i.Kind == ItemKind.Text;
            if (tab == Images) return i.Kind == ItemKind.Image;
            if (tab == Files) return i.Kind == ItemKind.Files;
            if (tab == Synced) return i.Pinned && i.Kind != ItemKind.Files; // files stay on their PC
            return i.Tag == tab;
        }

        /// <summary>A pin that came from another device lately.</summary>
        public static bool JustArrived(ClipItem i, long now) { return i.Pinned && i.Arrived > 0 && now - i.Arrived < ArrivalStays; }

        /// <summary>
        /// History first, the last copied on top, then the pins. A pin that just arrived from another device is among the history by when it
        /// arrived, also when it has a tag or is in a folder. Tag tabs and folders keep their own order. Searching looks in every folder. Synced has the pins of all tags and folders, the last pinned on top.
        /// </summary>
        public static IEnumerable<ClipItem> Items(IEnumerable<ClipItem> items, string tab, string folder, bool searching, long now)
        {
            if (tab == Synced) return items.Where(i => Has(tab, i)).OrderByDescending(i => i.PinnedAt);
            bool builtIn = IsBuiltIn(tab);
            Func<ClipItem, bool> onTop = i => builtIn && folder == null && JustArrived(i, now);
            return items.Where(i => Has(tab, i))
                .Where(i => searching || onTop(i) || (i.FolderId == folder && (!builtIn || i.Tag == null))) // other tagged items live only in their tag's tab
                .OrderBy(i => i.Pinned && !onTop(i))
                .ThenByDescending(i => onTop(i) ? Math.Max(i.Created, i.Arrived) : i.Created);
        }
    }
}
