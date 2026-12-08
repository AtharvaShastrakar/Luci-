# Luci, your desktop penguin

Luci is a pixel-art penguin that lives on your desktop on **macOS** and **Windows**. It walks, runs,
jumps, naps, stretches, plays, chases your mouse, and reacts when you click or throw it.
**Double-click it to search for a file. Luci runs to Finder/Explorer, grabs it, and opens it for you.**
**Link two Lucis (Mac ↔ Windows) and chat: Luci carries your notes across in a little envelope.**

| Folder | What's in it |
|---|---|
| [`mac-pet/`](mac-pet/README.md) | Native Mac app (Swift: `main.swift`, `FileFinder.swift`, `Chat.swift`). `Luci.app` is prebuilt, or run `./build-mac.sh` |
| [`windows-pet/`](windows-pet/README.md) | Windows app (C#: `Luci.cs`, `FileFinder.cs`, `ChatProtocol.cs`, `Chat.cs`). Double-click `build.bat` on the PC to build and start it |
| `sprites/` | The sprite sheet, frame data (JSON), per-animation GIFs and single frames |
| `penguin_sprites.py` | Draws the sprite sheet. Edit and rerun to change the art |
| `preview.html` | Browser preview of every animation |

Both apps share the same behaviour and the same sprite sheet:

- Transparent, frameless, always on top. Never steals focus, and clicks pass through everywhere except Luci.
- Stands on top of the taskbar (Windows) or the Dock (Mac), on whichever monitor it's on.
- Hides during full-screen apps.
- File fetching: double-click Luci (or press ⌃⌥F on Mac, Ctrl+Alt+F on Windows), search, pick a file, and Luci fetches and opens it.
- Luci Chat: press ⌃⌥M (Mac) or Ctrl+Alt+M (Windows), link with a pairing code, and send notes, pokes and hearts.
  Notes are end-to-end encrypted and relayed through the free ntfy.sh service. See the platform READMEs.
- Menu from the tray (Windows) or menu bar (Mac): call it over, play, sleep, wake, toggle mouse chasing, size, start at login, quit.

To change the art, edit `penguin_sprites.py`, run `.venv/bin/python penguin_sprites.py`,
copy `sprites/penguin_spritesheet.png` into `mac-pet/` and `windows-pet/`, and rebuild.
Keep the 56×56 grid layout.
