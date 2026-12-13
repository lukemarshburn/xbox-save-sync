## Xbox Save Sync v1.3.0

**You choose which save to keep.** When your PC save and your Xbox save differ, and pulling would replace PC progress, a popup now shows both copies side by side: the mission, completion % and save time of each. It marks which one is **newer** and which has **more progress**, and you pick:

- **Use Xbox save:** the Xbox save replaces the PC one. The PC save is backed up first, so **Restore a backup...** can put it back.
- **Keep PC save:** nothing changes, and you play with the PC save.

Before, the automatic pull quietly skipped whenever the PC save had a newer time, even when the Xbox save was further along. That happens when you replay or load an older save on PC.

**Testing mode is still on by default:** nothing is sent to your Xbox until you turn it off.

### Download
`XboxSaveSync.exe` below: one file, nothing to install. It isn't code-signed, so Windows SmartScreen may warn: click **More info → Run anyway**. Check it against `SHA256SUMS.txt` if you like.

Needs Windows 10/11 and the Xbox app, signed in to the account you play on.

Already on v1.1.0 or later? It updates itself: this version arrives on its own while it waits for the game. On v1.0.0, download this one by hand once.
