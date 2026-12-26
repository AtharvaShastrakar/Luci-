# Luci 🐧

A pixel-art penguin that lives on your desktop, on **macOS** and **Windows**. Luci walks, runs, naps,
stretches, plays and chases your mouse. Link two Lucis and they carry chat notes between you.

![Idle](sprites/gifs/idle.gif) ![Walk](sprites/gifs/walk.gif) ![Play](sprites/gifs/play.gif) ![Sleep](sprites/gifs/sleep.gif)

## Install

Click **Code → Download ZIP** and extract it first.

### Windows 10 / 11

1. Open `windows-pet` and double-click `build.bat`. It builds `Luci.exe` and starts it.
2. After that, just open `Luci.exe`.

There is nothing else to install: it uses the C# compiler that comes with Windows. If Windows shows
"Windows protected your PC", click **More info → Run anyway**.

### macOS 11 or later

Build it with Apple's command line tools (`xcode-select --install` if you don't have them):

```bash
cd mac-pet
./build-mac.sh
```

A prebuilt `Luci.app` for Apple silicon is also in `mac-pet`. It isn't notarized, so macOS may block it
the first time. Allow it under **System Settings → Privacy & Security → Open Anyway**.

## Playing with Luci

| You do | Luci does |
|---|---|
| Click | Hops, plays or stretches |
| Double-click | Opens chat |
| Click 5 times quickly | Runs away |
| Drag and let go | Dangles, then gets thrown |
| Move the mouse fast nearby | May chase it |
| Leave for 2 minutes | Falls asleep |
| Right-click | Opens the menu |

The menu, also in the Windows tray or the Mac menu bar, has size, mouse chasing, start at login and quit.
Luci stays on top of your windows, but clicks pass through everywhere except on Luci itself.

## Luci Chat

Open it with **⌃⌥M** on Mac or **Ctrl+Alt+M** on Windows. It works between any two computers with internet.

1. On one computer, enter your name and click **Create a pairing code**.
2. Send the code to the other person privately.
3. They enter their name, paste the code and click **Join**.

Luci runs off your screen with an envelope, and the other Luci brings it in and shows your note in a
speech bubble. You can also send pokes and hearts. Notes sent while the other computer is off arrive if
it comes back within about 12 hours.

### Privacy

- Notes are encrypted on your computer (AES-256 with HMAC-SHA256) using keys made from the pairing code.
- They travel through [ntfy.sh](https://ntfy.sh), a free public relay. It can't read them, but it can see
  IP addresses, timing and message sizes.
- Anyone with the pairing code can read and send notes, so keep it private.
- The code and chat history are stored unencrypted on each computer.
- The encryption hasn't been independently reviewed. Don't use it for passwords or other sensitive information.

## Project layout

| Path | Contents |
|---|---|
| `mac-pet/` | Mac app (Swift) |
| `windows-pet/` | Windows app (C#) |
| `sprites/` | Sprite sheet, animation data, frames and GIFs |
| `penguin_sprites.py` | Draws the sprites (needs Python and Pillow) |
| `preview.html` | Animation preview in the browser |

To change how Luci looks, edit the colours in `penguin_sprites.py`, run it, copy
`sprites/penguin_spritesheet.png` into `mac-pet/` and `windows-pet/`, and rebuild.

## Troubleshooting

On Windows, errors are saved in `%APPDATA%\Luci\error.log`.
