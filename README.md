# ClipVault

A clipboard history for Windows 11 that looks and works like the built-in **Win+V** panel, without its limits.

- **No 4 MB limit.** Full-screen and multi-monitor screenshots are kept.
- **Large history** (500 items by default, adjustable) that survives restarts.
- **Text, images, files and folders.** Ctrl+C in Explorer is saved too, and pasting it later copies the files again.
- **Pin and tag.** Click the pin on any card to pin it (click again to unpin) so it's never removed. Create your own tags (e.g. `CMDS`) and pin items into them, and each tag gets its own tab.
- **Notes on pinned items.** Click **⋯** and then the note button (or press **F2**) to write why you kept it. Search finds notes too, and pasting never includes them.
- **Search** and **All / Text / Images / Files** tabs.
- **Synced** tab (the cloud): the 10 newest things you copied on your other devices, texts and pictures. Pin one to keep it.
- **Emoji picker** with full-color Windows emoji, search and recently used.
- **Card actions.** Click **⋯** on a card to slide out:
  - **Ask Claude**: sends the item to your latest Claude Code conversation (`claude --continue "<item>"`)
  - **Paste as plain text** (text), **Save as…** (images), **Open location** (files)
  - **Open in Retouch** (images): edits a copy; without Retouch, its page in My Apps opens
  - **Tag** (pin into one of your tags), and **Delete**
- **Clear all** removes everything except pinned items. On the Synced tab it empties only that list, on this PC.
- **Opens at your text cursor**, found the way Windows does it (UI Automation), in Chrome, VS Code, Terminal, Office and classic apps.
- **Size** setting (100-150%) to make text and the popup bigger.
- Follows Windows **light/dark mode** and **accent color**, with the Windows 11 acrylic backdrop.
- **Sync** (optional): what you copy, and your pins (with their notes), tags and folders, on all your devices. Changes arrive by themselves; the newer change wins.
- **Private.** No telemetry, and no network access unless you sign in to Sync. Everything else stays in `%LOCALAPPDATA%\ClipVault`.

## Screenshots

| History, pinned items and folders | Card actions | Inside a folder |
| :---: | :---: | :---: |
| <img src="docs/screenshots/history.png" width="260" alt="Clipboard history with a folder at the bottom"> | <img src="docs/screenshots/card-actions.png" width="260" alt="An image card with its actions open"> | <img src="docs/screenshots/folder.png" width="260" alt="Inside a folder: back button and breadcrumb"> |

## Usage

| Key | Action |
| --- | --- |
| **Win+V** | Open the history (next to your text cursor) |
| **Enter** / click | Paste the selected item |
| **Shift+Enter** | Paste as plain text |
| **↑ ↓** | Move through items |
| Type anything | Search |
| **F2** | Write a note on the selected pinned item |
| **Delete** | Delete the selected item |
| **Menu key** | Show the actions for the selected item |
| **Esc** / click outside | Close |

Right-click the tray icon for **Pause saving**, **Settings** and **Exit**.

### How Win+V is taken over

ClipVault catches Win+V with a keyboard hook while it runs, the same technique Microsoft PowerToys uses.
**No Windows settings or registry keys are changed for this.** When ClipVault exits, Win+V opens the Windows panel again.
The only registry entry ClipVault writes is the optional *Start with Windows* entry in `HKCU\...\Run`.

### Privacy

ClipVault skips clipboard content that apps mark as private (password managers use
`ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory = 0`), just like Windows does.

## Sync (optional)

Sync keeps your **pinned text and pictures, tags (with built-in icons) and folders** the same on all your devices. A picture stays as it is
where you pinned it; the others get a small copy (JPEG, at most 1600 px). Files, the history and settings stay on each PC. It's **off until you sign in**.

While you are signed in, **the texts and pictures you copy also go to the Synced tab of your other devices**, which shows the 10 newest from all of them.
Your account holds the last 10 copies of each device, until newer ones take their place. Nothing is sent that ClipVault doesn't save: what apps mark as
private, or what you copy while saving is paused. To stop it, turn off **⚙ → Sync → Sync what I copy**: this PC then sends no more copies and takes back
the ones it sent. It still receives.

1. Install [My Apps](https://is.gd/appstor), and ClipVault from it.
2. **Win+V → ⚙ → Sync → Sign in with My Apps**, then **Allow**.

After that a change is sent right away and arrives on your other devices by itself. Offline changes are sent later. When the same item changed in
two places, **the newer change wins**. Unpinning an item unpins it on the other devices (it stays in their history); deleting deletes.
**Sign out** stops syncing on this PC: everything you pinned stays, here and in your account. The Synced tab becomes empty.

Your data is encrypted in the database with a key for your account. The server holds that key, so whoever runs the server could read it.

**Coming from version 1.7 or older?** Push and Pull with an API key are gone. Press **Pull** once before you update, so that everything you want to
keep is on this PC.

## Install

**Download `ClipVault.exe` from the [latest release](https://github.com/arafeh94/ClipVault/releases/latest) and run it.** That's it:

- It installs itself to `%LOCALAPPDATA%\Programs\ClipVault` (no admin rights), starts with Windows and takes over Win+V.
- Running a newer `ClipVault.exe` later updates it in place; your history and settings are kept.
- It isn't code-signed, so the first time Windows may show *"Windows protected your PC"*: click **More info → Run anyway**.
- To uninstall: right-click the tray icon → **Uninstall ClipVault…** (you can keep or delete your history).
- Needs Windows 10/11 with .NET Framework 4.8 (built into Windows 10 1903+ and Windows 11).

### Build from source

No SDK needed. It builds with the C# compiler and .NET Framework 4.8 that ship with Windows:

```powershell
git clone https://github.com/arafeh94/ClipVault
cd ClipVault
powershell -ExecutionPolicy Bypass -File install.ps1     # build, install, start with Windows, take over Win+V
```

Uninstall a source install with `powershell -ExecutionPolicy Bypass -File uninstall.ps1` (your history is kept; add `-RemoveData` to delete it too).
To only build, run `build.ps1`; the output is `bin\ClipVault.exe`. Run it with `--portable` to try it without installing.

AI agents: see [AGENTS.md](AGENTS.md).
## Project layout

| File | What it does |
| --- | --- |
| `src/App.cs` | Startup, single instance, tray icon, settings window |
| `src/ClipboardService.cs` | Watches the clipboard, reads/writes text, images and files |
| `src/HotkeyHook.cs` | Win+V keyboard hook |
| `src/Store.cs` | History on disk (`index.json` + one file per image) |
| `src/SyncService.cs`, `src/CopySync.cs` | Sync of pins, and of what is copied |
| `src/PopupWindow.cs` | The popup: list, tabs, actions, emoji, paste |
| `src/Emoji.cs` | Color emoji rendering through Direct2D/DirectWrite |
| `src/Theme.cs` | Light/dark, accent color, icons, Ask Claude launcher |
| `src/*.xaml` | Styles and layout |

## License

MIT
