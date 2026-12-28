using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace ClipVault
{
    /// <summary>The picture editor from My Apps. When it is not on this PC, its page opens instead: in My Apps, or on the web without My Apps.</summary>
    public static class Retouch
    {
        public const string Package = "com.arafeh.retouch";
        /// <summary>Where My Apps installs it, and how it is started. Only tests change these.</summary>
        public static string Exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Retouch", "Retouch.exe");
        public static Action<string, string> Start = delegate(string exe, string picture)
        {
            using (Process.Start(new ProcessStartInfo(exe, Native.QuoteArg(picture)) { UseShellExecute = true })) { }
        };

        /// <summary>Opens a copy of the picture under this name.</summary>
        public static async Task Open(string picture, string name, SyncService sync)
        {
            if (!File.Exists(Exe)) { await sync.OpenApp(Package); return; }
            string copy = Path.Combine(Path.GetTempPath(), "ClipVault", name);
            await Task.Run(delegate { Directory.CreateDirectory(Path.GetDirectoryName(copy)); File.Copy(picture, copy, true); });
            Start(Exe, copy);
        }
    }
}
