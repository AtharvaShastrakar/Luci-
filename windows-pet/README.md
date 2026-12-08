# Luci, your desktop penguin (Windows)

Luci, your blue-and-white penguin, lives on top of your taskbar. It wanders, runs, hops, plays,
stretches, naps, and chases your mouse cursor. It stays on top of other windows, has no
window frame or taskbar button, and never takes keyboard focus. Clicks on the empty space
around it go through to whatever is underneath.

## Install

1. Copy this whole `windows-pet` folder to your Windows PC.
2. Double-click **`build.bat`**. It compiles `Luci.exe` with the C# compiler built into
   Windows (.NET Framework 4.x, which Windows 10 and 11 already include), then starts the pet.
3. From then on, just run `Luci.exe`. The sprite sheet is built into the exe, so you can
   move the exe by itself. If a `penguin_spritesheet.png` sits next to the exe, that file is
   used instead, so you can swap in new art without rebuilding.

Windows SmartScreen may warn about an unsigned app the first time it runs. Choose
**More info → Run anyway**.

## Find a file (Luci fetches it for you)

Double-click Luci, press **Ctrl+Alt+F** from anywhere, or choose **Find a file** from the menu.
A search box pops up above Luci. Type part of a file or folder name and matches appear,
newest first. Pick one and press **Enter** (or click **Fetch it!**), and Luci:

1. opens File Explorer with the file selected,
2. runs over underneath that window,
3. leaps up and grabs the file (you'll see its icon in Luci's flippers),
4. carries it back to where it started,
5. does a little "ta-da" hop and opens the file for you.

If you click or drag Luci partway through, the file still opens. **Ctrl+Enter** or
**Show in folder** only shows the file in File Explorer, without opening it. **Esc** closes the box.

It uses the Windows Search index, the same one the Start menu uses, so it covers every
indexed location and is near-instant. If indexing is turned off, it searches your
Desktop, Documents, Downloads, Pictures, Music, Videos and user folder instead.
Luci rummages while you search, hops when it finds something, and sits beside the box
until you close it. Searching only reads file names, and nothing leaves your PC.

## Luci Chat (message someone on another PC or a Mac)

Press **Ctrl+Alt+M** or choose **Chat…** from Luci's menu.

**Link the two Lucis (once):**
1. On one computer, type your name and click **Create a pairing code**. Click **Copy** and send the
   code to the other person (text it, say it out loud...).
2. On the other computer, open Chat, type a name, paste the code under **Got a code from someone?**
   and click **Join**.
3. Both Lucis cheer and the chat opens. That's it, they stay linked.

**Chatting:** type and press Enter. Your Luci grabs an envelope and runs off the edge of the screen
with it. On the other computer, Luci runs off, comes back carrying the envelope, hops, and shows
your note in a speech bubble. Click the bubble to open the chat and reply. **Poke** sends a poke
(their Luci jumps) and **♥** sends a heart. The header shows whether they're online, away, or when
they were last seen. Notes sent while the other computer is off arrive when it comes back, for up to
12 hours. If the chat window is open and in front, notes just appear in it (Luci hops) instead of
being delivered by hand. During full-screen apps you get a tray notification instead. The ⋯ button changes your name, shows the code again, or unlinks.

**Privacy:** notes travel through [ntfy.sh](https://ntfy.sh), a free public relay, but they're
locked first (AES-256 + HMAC-SHA256, with keys made from your pairing code). The relay and anyone
else only see scrambled text, so keep the code between the two of you. Chat history is saved only on
your computers (`%APPDATA%\Luci\chat.json`). The free relay allows around
250 notes a day per internet connection, which is plenty for chatting.

## Interacting

| You do | Luci does |
|---|---|
| Click it | Happy hop then plays, or stretches |
| **Double-click it** (or Ctrl+Alt+F) | **Opens “Find a file”; Luci fetches what you pick** |
| Click it while asleep | Startled awake, then stretches |
| Click it 5 times quickly | Gets fed up and runs to the other side of the screen |
| Drag it | Dangles from your cursor, wide-eyed |
| Drag and let go / flick | Gets thrown, bounces off screen edges, lands with a squash |
| Move the mouse fast near it | Sometimes starts chasing the cursor |
| Hold the cursor just above its head | Pounces at it |
| Cursor down at its level | Bats at it (play animation) |
| Leave the computer for 2 minutes | Curls up and sleeps until you move the mouse |
| Ctrl+Alt+M, or click its speech bubble | Opens Luci Chat |
| Right-click it, or use the tray icon | Menu |

On its own, it picks between walking, running, sitting, napping, playing, stretching, hopping
and chasing. An energy level shapes those choices: running and playing tire it out, and
sitting and sleeping recharge it. When energy runs low it sits down and falls asleep on the taskbar.

## Tray menu

- **Find a file...**: opens the file finder.
- **Chat...**: opens Luci Chat (shows how many new notes).
- **Come here**: drops Luci in on the screen your mouse is on. Double-clicking the tray icon does the same.
- **Play / Go to sleep / Wake up**
- **Chase my mouse**: turns cursor chasing on or off.
- **Size**: Small / Medium / Large / Huge. It scales with display DPI, so it stays crisp.
- **Start with Windows**: adds or removes a per-user startup entry.
- **Exit**

Settings are saved in `HKEY_CURRENT_USER\Software\Luci`.

## Staying out of your way

- Per-pixel transparent layered window: only Luci's own pixels catch the mouse.
- No taskbar button, no Alt-Tab entry, never steals focus (`WS_EX_NOACTIVATE`).
- Hides automatically while a full-screen app (game, video, slideshow) is in front on its monitor.
- Multi-monitor aware: it walks on the taskbar edge of whichever monitor it is on.

## Files

- `Luci.cs`: Luci (C# 5, WinForms + Win32 `UpdateLayeredWindow`)
- `FileFinder.cs`: the "Find a file" window
- `ChatProtocol.cs`: Luci Chat's encryption and relay connection (same protocol as the Mac)
- `Chat.cs`: the chat window, the speech bubble and Luci's mail runs
- `build.bat`: compiles and launches it
- `penguin_spritesheet.png`: 8 rows × up to 8 frames, 56×56 px cells (layout in `../sprites/penguin_spritesheet.json`)
- `luci.ico`: icon for the exe and the tray

## Uninstall

Untick **Start with Windows**, choose **Exit**, then delete the folder. Optionally delete the
`HKEY_CURRENT_USER\Software\Luci` registry key.
