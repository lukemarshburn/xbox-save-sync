## Xbox Save Sync v1.2.0

Picking the save folder is now obvious. The window says in plain words which folder is wanted (the one with a `7952987A` folder inside, usually named `data`), a **Find it for me** button looks for it, and once a folder is set it tells you what is in it.

**Testing mode is still on by default:** nothing is sent to your Xbox until you turn it off. After each session it shows what a push *would* replace, so you can check it against your real saves first.

### What's in it
- **A hint under the folder box** saying which folder to pick, and that where it is depends on your runner.
- **Find it for me** looks for any folder that holds a `7952987A` folder: the places Darner, VIctory and VODKA keep their data, the `VICTORY_DATA_DIR` / `LARP_DATA_DIR` variables, your `%LOCALAPPDATA%` and `%APPDATA%`, and a short scan of each drive and your user folders. It stops after about ten seconds. One hit is confirmed (with the save count and newest save), several are listed to pick from, none tells you what to look for.
- **A first run stands out:** the status says to choose a folder and the choose button is lit until one is set.
- **A confirmation line after choosing:** either "✓ Found N save(s), newest ...", or a note that there are no saves yet and that the pull creates them.
- **Clearer words in the folder picker** and in the warning when a folder holds no `7952987A`.
- Choose and Find are disabled while the game runs or a pull/push is busy, like the other buttons.
- Folders you already had set keep working; nothing else changed.

### Download
`XboxSaveSync.exe` below: one file, nothing to install. It isn't code-signed, so Windows SmartScreen may warn: click **More info → Run anyway**. Check it against `SHA256SUMS.txt` if you like.

Needs Windows 10/11 and the Xbox app, signed in to the account you play on.

Already on v1.1.0 or later? It updates itself: this version arrives on its own while it waits for the game. On v1.0.0, download this one by hand once.
