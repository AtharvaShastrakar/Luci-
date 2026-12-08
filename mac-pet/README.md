# Luci, your desktop penguin (macOS)

Luci, the same penguin as the Windows version, as a native Mac app. It lives on top of your Dock,
appears on every desktop Space, and stays above your windows. It has no Dock icon and no
window frame, and it never takes keyboard focus. Clicks anywhere except on Luci's own
pixels go straight through to the app underneath. It stays out of full-screen apps.

## Install

**Already built:** `Luci.app` in this folder is ready. Drag it to `/Applications` and
open it.

**Build it yourself** (needs only the Xcode command line tools: `xcode-select --install`):

```bash
./build-mac.sh
```

That builds `Luci.app` and starts it. Run `./build-mac.sh --no-launch` to only build.
If your toolchain supports it, the build is universal (Apple silicon + Intel). Otherwise it
targets the Mac you build on.

### Opening it on another Mac

The app is ad-hoc signed, not notarized, so macOS warns the first time you open it on a Mac
other than the one that built it. Right-click the app → **Open** → **Open**. On recent macOS,
go to **System Settings → Privacy & Security** and click **Open Anyway**.

## Find a file (Luci fetches it for you)

Double-click Luci, press **⌃⌥F (Control-Option-F)** from anywhere, or choose **Find a file** from the menu.
A search box pops up above Luci. Type part of a file or folder name and matches appear,
newest first. Pick one and press **Return** (or click **Fetch it!**), and Luci:

1. opens Finder with the file selected,
2. runs over underneath that window,
3. leaps up and grabs the file (you'll see its icon in Luci's flippers),
4. carries it back to where it started,
5. does a little "ta-da" hop and opens the file for you.

If you click or drag Luci partway through, the file still opens. **⌘-Return** or
**Show in Finder** only shows the file in Finder, without opening it. **Esc** closes the box.

It uses Spotlight, the same index as ⌘-Space, and searches your home folder and your apps.
It skips the hidden clutter inside `~/Library`. Luci rummages while it searches,
hops when it finds something, and sits beside the box until you close it. Searching only
reads file names, and nothing leaves your Mac.

## Luci Chat (message someone on another Mac or a Windows PC)

Press **⌃⌥M (Control-Option-M)** or choose **Chat…** from Luci's menu.

**Link the two Lucis (once):**
1. On one computer, type your name and click **Create a pairing code**. Click **Copy** and send the
   code to the other person (text it, say it out loud...).
2. On the other computer, open Chat, type a name, paste the code under **Got a code from someone?**
   and click **Join**.
3. Both Lucis cheer and the chat opens. That's it, they stay linked.

**Chatting:** type and press Return. Your Luci grabs an envelope and runs off the edge of the screen
with it. On the other computer, Luci runs off, comes back carrying the envelope, hops, and shows
your note in a speech bubble. Click the bubble to open the chat and reply. **👉** sends a poke
(their Luci jumps) and **❤️** sends a heart. The header shows whether they're online, away, or when
they were last seen. Notes sent while the other computer is off arrive when it comes back, for up to
12 hours. If the chat window is open and in front, notes just appear in it (Luci hops) instead of
being delivered by hand. The ⋯ menu changes your name, shows the code again, or unlinks.

**Privacy:** notes travel through [ntfy.sh](https://ntfy.sh), a free public relay, but they're
locked first (AES-256 + HMAC-SHA256, with keys made from your pairing code). The relay and anyone
else only see scrambled text, so keep the code between the two of you. Chat history is saved only on
your computers (`~/Library/Application Support/Luci/chat.json`). The free relay allows around
250 notes a day per internet connection, which is plenty for chatting.

## Interacting

| You do | Luci does |
|---|---|
| Click it | Happy hop then plays, or stretches |
| **Double-click it** (or ⌃⌥F) | **Opens “Find a file”; Luci fetches what you pick** |
| Click it while asleep | Startled awake, then stretches |
| Click it 5 times quickly | Gets fed up and runs to the other side of the screen |
| Drag it | Dangles from your cursor, wide-eyed |
| Drag and let go / flick | Gets thrown, bounces off screen edges, lands with a squash |
| Move the mouse fast near it | Sometimes starts chasing the cursor |
| Hold the cursor just above its head | Pounces at it |
| Leave the Mac for 2 minutes | Falls asleep until you move the mouse |
| ⌃⌥M, or click its speech bubble | Opens Luci Chat |
| Right-click it, or click 🐧 in the menu bar | Menu |

Menu: **Find a File…**, **Chat…** (shows how many new notes), **Come here**, **Play**, **Go to sleep**, **Wake up**, **Chase my mouse**,
**Size** (Small to Huge), **Open at Login**, and **Quit**.

"Open at Login" adds `~/Library/LaunchAgents/com.luci.desktoppet.plist`, and turning
it off removes that file. Other settings are stored with `defaults` under
`com.luci.desktoppet`.

## Uninstall

Turn off **Open at Login**, choose **Quit Luci**, and delete the app. Optionally run
`defaults delete com.luci.desktoppet` to remove its settings.
