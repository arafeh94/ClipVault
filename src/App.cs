using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

// Without this attribute .NET Framework applies old compatibility behavior (e.g. no per-monitor DPI in WPF).
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyTitle("ClipVault")]
[assembly: AssemblyProduct("ClipVault")]
[assembly: AssemblyDescription("Clipboard history for Windows")]
[assembly: AssemblyVersion("1.12.0.0")]
[assembly: AssemblyFileVersion("1.12.0.0")]

namespace ClipVault
{
    public static class Program
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static Store store;
        static ClipboardService clipboard;
        static HotkeyHook hook;
        static PopupWindow popup;
        static SyncService sync;
        static Forms.NotifyIcon tray;
        static bool trayLight = Theme.TaskbarIsLight;

        [STAThread]
        public static int Main(string[] args)
        {
            // Downloaded exe: install (or update) into %LOCALAPPDATA%\Programs\ClipVault and run from there.
            if (Installer.InstallIfNeeded(args)) return 0;
            bool first;
            using (var mutex = new Mutex(true, @"Local\ClipVault.Singleton", out first))
            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipVault.Show"))
            using (var settingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipVault.Settings"))
            {
                bool wantSettings = args.Contains("--settings");
                if (!first)
                {
                    // Already running: open its history (or settings) instead of starting twice.
                    (wantSettings ? settingsSignal : showSignal).Set();
                    return 0;
                }
                try { Run(showSignal, settingsSignal, args.Contains("--startup"), wantSettings, args.Contains("--installed")); }
                catch (Exception ex) { Log.Write(ex); MessageBox.Show(ex.Message, "ClipVault failed to start", MessageBoxButton.OK, MessageBoxImage.Error); return 1; }
                return 0;
            }
        }

        static void Run(EventWaitHandle showSignal, EventWaitHandle settingsSignal, bool fromStartup, bool openSettings, bool justInstalled)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) => { Log.Write(e.Exception); e.Handled = true; };
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Styles.xaml"))
                app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(s));
            Theme.Apply();

            store = new Store();
            store.Load();
            ApplyStartup(store.Settings.StartWithWindows);

            clipboard = new ClipboardService(store);
            sync = new SyncService(store);
            clipboard.Captured += sync.Copied;
            popup = new PopupWindow(store, clipboard, sync);
            new WindowInteropHelper(popup).EnsureHandle();
            clipboard.Start();

            hook = new HotkeyHook();
            hook.Pressed += fg => popup.ShowAt(fg);

            SetupTray(fromStartup);
            sync.Start();
            // Render emoji right after startup so the Emoji tab opens instantly.
            var preload = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            preload.Tick += delegate { preload.Stop(); popup.PreloadEmoji(); };
            preload.Start();

            var idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            idle.Tick += delegate { idle.Stop(); Native.TrimMemory(); };
            idle.Start();

            // A second launch (e.g. double-clicking the exe again) opens the history.
            // A newer download being installed asks this copy to exit so it can replace the exe.
            var quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEvent);
            var waiter = new Thread(() =>
            {
                var handles = new WaitHandle[] { showSignal, settingsSignal, quitSignal };
                while (true)
                {
                    int which = WaitHandle.WaitAny(handles);
                    if (which == 0) app.Dispatcher.BeginInvoke(new Action(() => popup.ShowAt(Native.GetForegroundWindow())));
                    else if (which == 1) app.Dispatcher.BeginInvoke(new Action(OpenSettings));
                    else { app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown())); return; }
                }
            }) { IsBackground = true };
            waiter.Start();
            if (openSettings) OpenSettings();
            if (justInstalled)
                app.Dispatcher.BeginInvoke(new Action(() => MessageBox.Show(
                    "ClipVault is installed and running.\n\nPress Win+V to open your clipboard history.\nIt starts with Windows; right-click its tray icon for settings or to uninstall.",
                    "ClipVault", MessageBoxButton.OK, MessageBoxImage.Information)));

            // Follow light/dark and accent changes.
            SystemEvents.UserPreferenceChanged += (s, e) => app.Dispatcher.BeginInvoke(new Action(() =>
            {
                Theme.Apply();
                if (tray != null)
                {
                    bool light = Theme.TaskbarIsLight;
                    if (light != trayLight) // only redraw the tray icon when the taskbar color really changed
                    {
                        trayLight = light;
                        var old = tray.Icon;
                        tray.Icon = Theme.MakeTrayIcon();
                        if (old != null) old.Dispose();
                    }
                }
            }));

            app.Run();

            hook.Dispose();
            clipboard.Stop();
            sync.Dispose();
            tray.Visible = false;
            tray.Dispose();
        }

        static void SetupTray(bool quiet)
        {
            tray = new Forms.NotifyIcon { Icon = Theme.MakeTrayIcon(), Text = "ClipVault \u2014 Win+V to open", Visible = true };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open history  (Win+V)", null, delegate { popup.ShowAt(Native.GetForegroundWindow()); });
            var pause = new Forms.ToolStripMenuItem("Pause saving") { CheckOnClick = true };
            pause.CheckedChanged += delegate { clipboard.Paused = pause.Checked; tray.Text = pause.Checked ? "ClipVault \u2014 paused" : "ClipVault \u2014 Win+V to open"; };
            menu.Items.Add(pause);
            menu.Items.Add("Settings\u2026", null, delegate { OpenSettings(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Uninstall ClipVault\u2026", null, delegate { AskUninstall(); });
            menu.Items.Add("Exit", null, delegate { Application.Current.Shutdown(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) popup.ShowAt(IntPtr.Zero); };

        }

        static void OpenSettings() { popup.OpenSettings(); }

        static void AskUninstall()
        {
            if (MessageBox.Show("Uninstall ClipVault?\n\nWin+V will open the Windows clipboard again.", "Uninstall ClipVault",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            int n = store.Index.Items.Count;
            bool deleteHistory = MessageBox.Show("Also delete your clipboard history (" + n + (n == 1 ? " item" : " items") + ", including pinned items and folders)?\n\nChoose No to keep it in case you reinstall.",
                "Uninstall ClipVault", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            Installer.Uninstall(deleteHistory, store.Root);
            Application.Current.Shutdown();
        }

        public static void ApplyStartup(bool enabled)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (enabled) k.SetValue("ClipVault", "\"" + (File.Exists(Installer.Exe) ? Installer.Exe : Assembly.GetExecutingAssembly().Location) + "\" --startup"); // never a download that is about to be deleted
                    else if (k.GetValue("ClipVault") != null) k.DeleteValue("ClipVault");
                }
            }
            catch (Exception ex) { Log.Write(ex); }
        }
    }

    /// <summary>The settings page inside the clipboard panel. Every change is saved immediately.</summary>
    public class SettingsPage
    {
        public readonly FrameworkElement Root;
        public event Action BackRequested;
        public event Action ScaleChanged;
        readonly Store store;
        readonly TextBlock dataInfo;
        readonly StackPanel tagList;
        readonly TextBox max, folder;
        TextBlock status;

        void UpdateFolderWarning()
        {
            string exe = Claude.FindExe();
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            if (exe == null) status.Text = "Claude Code was not found on this PC";
            else if (string.Equals(folder.Text.Trim().TrimEnd('\\'), home, StringComparison.OrdinalIgnoreCase))
                status.Text = "Claude Code asks to trust your home folder every time. Pick another folder to avoid that.";
            else status.Text = "Claude Code found";
            status.ToolTip = exe;
        }

        public SettingsPage(Store store, SyncService sync)
        {
            this.store = store;
            this.sync = sync;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Settings.xaml"))
                Root = (FrameworkElement)XamlReader.Load(s);

            var start = (CheckBox)Root.FindName("StartWithWindows");
            max = (TextBox)Root.FindName("MaxItems");
            folder = (TextBox)Root.FindName("ClaudeFolder");
            dataInfo = (TextBlock)Root.FindName("DataInfo");
            tagList = (StackPanel)Root.FindName("TagList");
            var status = (TextBlock)Root.FindName("ClaudeStatus");

            ((Button)Root.FindName("Back")).Click += delegate { if (BackRequested != null) BackRequested(); };

            start.IsChecked = store.Settings.StartWithWindows;
            start.Click += delegate
            {
                store.Settings.StartWithWindows = start.IsChecked == true;
                store.SaveSettings();
                Program.ApplyStartup(store.Settings.StartWithWindows);
            };

            // History size: saved when you press Enter or leave the box.
            max.LostKeyboardFocus += delegate { SaveMax(); };
            max.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { SaveMax(); e.Handled = true; } };

            var sizeOptions = (StackPanel)Root.FindName("SizeOptions");
            foreach (var pct in new[] { 100, 110, 125, 150 })
            {
                double value = pct / 100.0;
                var rb = new RadioButton
                {
                    Content = pct + "%",
                    ToolTip = pct == 100 ? "Same size as the Windows clipboard" : null,
                    GroupName = "size",
                    Style = (Style)Application.Current.Resources["Tab"],
                    IsChecked = Math.Abs(store.Settings.UiScale - value) < 0.01
                };
                rb.Checked += delegate
                {
                    store.Settings.UiScale = value;
                    store.SaveSettings();
                    if (ScaleChanged != null) ScaleChanged();
                };
                sizeOptions.Children.Add(rb);
            }

            var translate = (TextBox)Root.FindName("TranslateTo");
            translate.Text = store.Settings.TranslateTo;
            Action saveTranslate = () =>
            {
                string lang = translate.Text.Trim();
                if (lang.Length == 0) { translate.Text = store.Settings.TranslateTo; return; }
                if (lang != store.Settings.TranslateTo) { store.Settings.TranslateTo = lang; store.SaveSettings(); }
            };
            translate.LostKeyboardFocus += delegate { saveTranslate(); };
            translate.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { saveTranslate(); e.Handled = true; } };
            folder.LostKeyboardFocus += delegate { SaveFolder(); };
            folder.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { SaveFolder(); e.Handled = true; } };
            ((Button)Root.FindName("Browse")).Click += delegate
            {
                using (var dlg = new Forms.FolderBrowserDialog { SelectedPath = folder.Text, Description = "Folder to run claude --continue in" })
                    if (dlg.ShowDialog() == Forms.DialogResult.OK) { folder.Text = dlg.SelectedPath; SaveFolder(); }
            };
            this.status = status;
            UpdateFolderWarning();

            ((Button)Root.FindName("OpenData")).Click += delegate { using (Process.Start("explorer.exe", Native.QuoteArg(store.Root))) { } };
            SetupSync();
        }

        /// <summary>Refreshes the values that can change while the app runs (tags, item count, size on disk).</summary>
        public void Refresh()
        {
            RefreshSync();
            max.Text = store.Settings.MaxItems.ToString();
            folder.Text = store.Settings.ClaudeFolder;
            UpdateFolderWarning();

            long bytes = 0;
            try { bytes = new DirectoryInfo(store.Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
            int n0 = store.Index.Items.Count;
            dataInfo.Text = n0 + (n0 == 1 ? " item, " : " items, ") + (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
            dataInfo.ToolTip = store.Root;

            tagList.Children.Clear();
            if (store.Index.Tags.Count == 0)
                tagList.Children.Add(new TextBlock { Text = "No tags yet. Use + next to the tabs.", Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Fg2Brush"] });
            foreach (var t in store.Index.Tags.ToList())
            {
                string tag = t;
                int count = store.Index.Items.Count(i => i.Tag == tag);
                var row = new Grid { Margin = new Thickness(0, 1, -6, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
                // Icon button: shows the tag's icon (or a plain tag icon) and opens the icon picker.
                var iconBtn = new Button
                {
                    Content = TagIcons.Make(store.TagIcon(tag) ?? TagIcons.GlyphSpec("E8EC"), 16),
                    Style = (Style)Application.Current.Resources["IconButton"],
                    ToolTip = "Change icon",
                    Margin = new Thickness(-8, 0, 4, 0)
                };
                iconBtn.Click += delegate { TagIcons.ShowPicker(iconBtn, store, tag); };
                row.Children.Add(iconBtn);
                var label = new TextBlock { Text = tag + "   \u00B7   " + count + (count == 1 ? " item" : " items"), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(label, 1);
                row.Children.Add(label);
                var del = new Button { Content = "\uE74D", Style = (Style)Application.Current.Resources["IconButton"], ToolTip = "Delete tag " + tag };
                Grid.SetColumn(del, 2);
                del.Click += delegate { store.DeleteTag(tag); Refresh(); };
                row.Children.Add(del);
                tagList.Children.Add(row);
            }
        }

        // ---------------- sync ----------------

        readonly SyncService sync;
        readonly DispatcherTimer lookForMyApps = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        bool waiting;

        T F<T>(string name) where T : class { return Root.FindName(name) as T; }
        void Show(string name, bool on) { F<FrameworkElement>(name).Visibility = on ? Visibility.Visible : Visibility.Collapsed; }

        public static System.Windows.Media.ImageSource MyAppsIcon()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MyApps.png"))
                return System.Windows.Media.Imaging.BitmapFrame.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        }

        void SetupSync()
        {
            F<Image>("SyncIcon").Source = MyAppsIcon();
            F<Button>("SyncSignIn").Click += async delegate { await sync.StartSync(); };
            F<Button>("SyncCancel").Click += delegate { sync.CancelSignIn(); };
            F<Button>("SyncSignOut").Click += async delegate { await sync.SignOut(); };
            F<Button>("SyncOpen").Click += async delegate { await sync.OpenMyApps(); };
            F<CheckBox>("SyncCopies").Click += delegate { sync.SyncCopies(F<CheckBox>("SyncCopies").IsChecked == true); };
            sync.Changed += RefreshSync;
            lookForMyApps.Tick += delegate { if (!Root.IsVisible) lookForMyApps.Stop(); else if (sync.State != SyncState.NoMyApps) RefreshSync(); };
            RefreshSync();
        }

        void RefreshSync()
        {
            var state = sync.State;
            F<TextBlock>("SyncAbout").Text = sync.About;
            Show("SyncAbout", state != SyncState.SignedIn);
            Show("SyncSignIn", state != SyncState.SignedIn && state != SyncState.SigningIn);
            F<TextBlock>("SyncSignInText").Text = sync.StartText;
            Show("SyncAccount", state == SyncState.SignedIn);
            Show("SyncWaiting", state == SyncState.SigningIn);
            Wait(state == SyncState.SigningIn);
            F<TextBlock>("SyncProblem").Text = sync.Problem ?? "";
            Show("SyncProblem", sync.Problem != null);
            lookForMyApps.IsEnabled = state == SyncState.NoMyApps; // it may get installed while this page is open
            if (state != SyncState.SignedIn) return;
            F<CheckBox>("SyncCopies").IsChecked = store.Settings.SyncCopies;

            F<TextBlock>("SyncInitial").Text = new System.Globalization.StringInfo(sync.Name).SubstringByTextElements(0, 1).ToUpperInvariant();
            F<TextBlock>("SyncName").Text = sync.Name;
            F<TextBlock>("SyncEmail").Text = sync.Email;
            Show("SyncEmail", sync.Name != sync.Email);
            int n = sync.NotSent, big = sync.TooBig;
            var status = sync.Status;
            bool full = status == MyAppsSdk.CloudStatus.Full, offline = status == MyAppsSdk.CloudStatus.Offline, good = status == MyAppsSdk.CloudStatus.UpToDate;
            F<TextBlock>("SyncStatus").Text = full ? "Your account is full. New things stay here."
                : offline ? (n == 0 ? "Offline" : "Offline. " + n + (n == 1 ? " change" : " changes") + " will be sent later.")
                : !good || n > 0 ? "Syncing"
                : big == 0 ? "Up to date" : "Up to date. " + big + (big == 1 ? " pin is" : " pins are") + " too big to sync.";
            F<System.Windows.Shapes.Ellipse>("SyncDot").SetResourceReference(System.Windows.Shapes.Shape.FillProperty, full || offline ? "WarnBrush" : good ? "OkBrush" : "Fg3Brush");

            // A full account: freeing space in My Apps is the thing to do, so that button comes first.
            var open = F<Button>("SyncOpen");
            var buttons = F<Panel>("SyncButtons");
            if ((buttons.Children[0] == open) != full) { var first = buttons.Children[0]; buttons.Children.RemoveAt(0); buttons.Children.Add(first); }
            open.SetResourceReference(Control.BackgroundProperty, full ? "AccentFillBrush" : "InputBrush");
            open.SetResourceReference(Control.ForegroundProperty, full ? "OnAccentBrush" : "FgBrush");
        }

        /// <summary>The moving line. It only runs while it is needed.</summary>
        void Wait(bool on)
        {
            if (on == waiting) return;
            waiting = on;
            var move = F<System.Windows.Media.TranslateTransform>("SyncMoving");
            move.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, !on || !SystemParameters.ClientAreaAnimation ? null
                : new System.Windows.Media.Animation.DoubleAnimation(-90, 320, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        }

        void SaveMax()
        {
            int n;
            if (int.TryParse(max.Text.Trim(), out n))
            {
                n = Math.Max(10, Math.Min(100000, n));
                if (n != store.Settings.MaxItems)
                {
                    store.Settings.MaxItems = n;
                    store.SaveSettings();
                    store.Trim();
                    store.Save();
                }
            }
            max.Text = store.Settings.MaxItems.ToString();
        }

        void SaveFolder()
        {
            string f = folder.Text.Trim();
            if (f.Length > 0 && f != store.Settings.ClaudeFolder) { store.Settings.ClaudeFolder = f; store.SaveSettings(); }
            UpdateFolderWarning();
        }
    }
}
