## Xbox Save Sync v1.1.0

Updates itself now. It asks GitHub for a new version shortly after starting and every six hours, checks the download against its published SHA-256, and puts the new exe in place on its own. That only happens while it is waiting for the game: never during a session and never while it is pulling, pushing or restoring.

**Testing mode is still on by default:** nothing is sent to your Xbox until you turn it off. After each session it shows what a push *would* replace, so you can check it against your real saves first.

### What's in it
- **Automatic updates.** Verified downloads from the releases page, installed only when the game isn't running. Turn it off with **Install updates automatically** in the tray menu, or use **Check for updates now** to look by hand.
- An update never touches your saves, backups, settings or testing mode.
- The version is shown in the corner of the window, and the log says what each update step did.
- Works with any launcher and any larp / VIctory fork: you pick the save folder once.
- Pull before you play, push after the game closes, then wait for the next session.
- Newer-copy checks on both sides, and checked backups of whichever side is about to change.
- **Restore a backup...** to undo a pull or push.
- Sign-in through the Xbox app: no password, no stored token.
- Fits Windows display scaling up to 200%.
- Refuses a whole drive (like `D:\`) as the save folder.

### Download
`XboxSaveSync.exe` below: one file, nothing to install. It isn't code-signed, so Windows SmartScreen may warn: click **More info → Run anyway**. Check it against `SHA256SUMS.txt` if you like.

Needs Windows 10/11 and the Xbox app, signed in to the account you play on.

If you're on v1.0.0, download this one by hand once: v1.0.0 has no updater. From here on it looks after itself.
