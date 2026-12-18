## Xbox Save Sync v1.5.0

**Save files panel.** Click the **SAVE FILES** strip on the right edge of the window to open a panel that compares your saves:

- Every save (Autosave, Save slot 1, 2, ...) with its **PC copy next to its Xbox copy**: mission, completion % and save time. Each is marked **Same on both**, **PC is newer**, **Xbox is newer**, **Only on PC** or **Only on Xbox**.
- **What's different**, in plain words: *Xbox has 2.0% more progress*, *PC saved 2h 47m later*, *Changed on PC since the last sync*.
- Select a save for a **side-by-side table**, down to each file inside it (size and checksum on each side) and which ones differ.

The PC side updates by itself while the game writes saves. **Compare with Xbox** reads the Xbox side fresh over a read-only connection. The panel only reads: it never changes a save. It remembers whether you left it open, and the strip shows how many saves need a look.

**Testing mode is still on by default:** nothing is sent to your Xbox until you turn it off.

### Download
`XboxSaveSync.exe` below: one file, nothing to install. It isn't code-signed, so Windows SmartScreen may warn: click **More info → Run anyway**. Check it against `SHA256SUMS.txt` if you like.

Needs Windows 10/11 and the Xbox app, signed in to the account you play on.

Already on v1.1.0 or later? It updates itself: this version arrives on its own while it waits for the game.
