## Xbox Save Sync v1.4.0

**Start with Windows.** A new **Start with Windows** checkbox, also in the tray menu, makes the app open straight into the tray when you sign in. It pulls your save and waits for the game, with no window popping up. It's off by default.

- It adds one entry to your user's startup list, with no admin rights needed. It shows under **Startup apps** in Windows Settings, where you can turn it off too.
- Unticking it removes the entry.
- If you move the exe, the entry follows it the next time the app runs.
- If no save folder is set yet, the window opens so you can choose one.

**Testing mode is still on by default:** nothing is sent to your Xbox until you turn it off.

### Download
`XboxSaveSync.exe` below: one file, nothing to install. It isn't code-signed, so Windows SmartScreen may warn: click **More info → Run anyway**. Check it against `SHA256SUMS.txt` if you like.

Needs Windows 10/11 and the Xbox app, signed in to the account you play on.

Already on v1.1.0 or later? It updates itself: this version arrives on its own while it waits for the game.
