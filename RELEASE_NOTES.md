## Xbox Save Sync v1.0.0

Keeps your Xbox cloud save and your PC save in step for any larp or VIctory fork. It pulls your Xbox save, waits in the tray while you play, and sends your progress back when the game closes.

**Testing mode is on by default:** nothing is sent to your Xbox until you turn it off. After each session it shows what a push *would* replace, so you can check it against your real saves first.

### What's in it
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
