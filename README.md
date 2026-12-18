<p align="center"><img src="docs/banner.png" alt="Xbox Save Sync" width="840"></p>

Xbox Save Sync keeps your Xbox cloud save and your PC save in step for any larp or VIctory fork. It pulls your Xbox save before you play, waits in the tray while you play, and sends your progress back to the Xbox when the game closes.

<p align="center">
  <a href="../../releases/latest"><b>Download XboxSaveSync.exe</b></a> ·
  Windows 10 / 11 · no install
</p>

It doesn't launch anything, so it works with whatever launcher you use: Larp (LarpCity), VODKA, CNF, Larp-AMD, Darner, ReVIctory, Americas Launcher, or a fork that came out yesterday. It only needs to know which folder your saves are in.

## How to use it
1. Download **XboxSaveSync.exe** from [Releases](../../releases/latest) and run it. It's a single file with nothing to install.
2. Click **Find it for me** and it looks for the folder that holds your saves, or **Choose...** and pick it yourself. It is the folder with a `7952987A` folder inside, usually named `data`; where it is depends on your runner, and it isn't always next to the exe. It shows what it found there before starting. This is only needed once.
3. It **pulls** your Xbox save into that folder. First, on the Xbox, save, quit the game to the Home screen, and wait about a minute for the cloud to catch up.
4. It hides in the tray. **Start the game from any launcher** and play.
5. When the game closes, it **sends your progress back** to the Xbox. In testing mode it doesn't; it shows what it *would* send instead.

<p align="center"><img src="docs/find-folders.png" alt="Find it for me listing the save folders it found" width="460"></p>

It then waits for your next session. Double-click the tray icon to open the window, or right-click it for **Pull now**, **Push now**, **Testing mode**, **Install updates automatically**, **Check for updates now** and **Exit**.

The current version is in the corner of the window.

## Updates
It keeps itself up to date. Shortly after starting, and every six hours, it asks GitHub for a newer release and checks the download against the SHA-256 in that release's `SHA256SUMS.txt`. A verified update is only put in place while it is waiting for the game, so a session, a pull, a push or a restore is never interrupted, and then it restarts itself.

- **Turn it off** with **Install updates automatically** in the tray menu. A new version is then only logged and shown as a tray notification.
- **Check now** with **Check for updates now**.
- An update never touches your saves, your backups, your settings (except that one switch) or testing mode.
- If the exe's folder can't be written to, it tells you a version is available and links the releases page instead.

<p align="center"><img src="docs/screenshot.png" alt="Xbox Save Sync with a save folder chosen, waiting for the game" width="640"></p>

## Save files panel
Click the **SAVE FILES** strip on the right edge of the window to open a panel that shows the state of every save:
- Each save (Autosave, Save slot 1, 2, ...) with its PC copy next to its Xbox copy: mission, completion % and save time. It's marked **Same on both**, **PC is newer**, **Xbox is newer**, **Only on PC** or **Only on Xbox**.
- The differences in plain words, for example *Xbox has 2.0% more progress* or *PC saved 2h 47m later*. It also flags saves that **changed on PC since the last sync**.
- Select a save to see a side-by-side table, including each file inside it (size and checksum on each side) and which files differ.

The PC side updates by itself while the game writes saves. The Xbox side is the copy the last pull, push or preview read. **Compare with Xbox** downloads a fresh copy over a read-only connection. The panel never changes anything, and it remembers whether you left it open.

## Start with Windows (off by default)
Tick **Start with Windows** in the window, or in the tray menu, and the app opens straight into the tray when you sign in, ready to pull and wait for the game. It adds one entry to your user's startup list (`HKCU\...\CurrentVersion\Run`), with no admin rights needed, and it shows under **Startup apps** in Windows Settings. Untick it to remove the entry. If you move the exe, the entry follows it the next time the app runs.

## Testing mode (on by default)
Start with testing mode on. It is the default.
- **Nothing is ever written to your Xbox.** Pushes and Xbox-backup restores are refused before any connection is made, and the cloud is opened read-only.
- **After every session it shows what a push would do.** It reads your cloud saves and logs which slots it would replace, comparing the mission name, completion % and save time on each side. It also lists any safety check that would stop and ask you.
- **Turn it off** once those previews match what you actually played. The app asks you to confirm. If the settings file is missing or unreadable, testing mode counts as on.

## Safety
- **A newer save is never silently overwritten.** Both copies of each slot are compared by the save time in their headers.
  - *Pull*: if the PC copy is newer or has progress you never pushed, a popup shows both saves (mission, completion %, save time) and you choose **Use Xbox save** or **Keep PC save**.
  - *Push*: it stops and asks if the Xbox copy is newer, if the Xbox saved since your last pull, or if you've never pulled.
- **Backups first.** Whichever side is about to change is backed up and the backup read back before anything is written. **Restore a backup...** puts one back, and **Open backups** shows them all.
- **Nothing is converted.** The runners use the same save containers as the Xbox, so files are copied as they are.
- **No passwords.** Sign-in goes through the **Xbox app** on your PC, using the account it's signed in to. Nothing is typed here and no token is stored.
- **It never touches a running game.** Pull, push and restore all wait until the game is closed.

## Requirements
- Windows 10 or 11.
- The **Xbox app** from the Microsoft Store, signed in to the account you play on, with Gaming Services installed.
- A larp or VIctory fork with a save folder (`...\data\7952987A\saves`).

## How it spots the game
A running program counts as the game when any of these is true:
- its name is a known runner: larp, vodka, darner, victory, revictory, leila or foxhound;
- its command line names the game's exe;
- it runs from inside your runner's folder.

Launchers, shells and this app never count, so closing a launcher doesn't trigger anything. For a fork with an unusual exe name, add it as `"GameProcess": "myfork"` in `%LOCALAPPDATA%\XboxSaveSync\settings.json`.

## Troubleshooting
| What you see | What to do |
|---|---|
| *Could not start inside the Xbox app* | Install the Xbox app and Gaming Services from the Microsoft Store, then sign in. |
| *Sign in to the Xbox app...* | Open the Xbox app and sign in to the account you play on. |
| A popup asks which save to keep | Your PC and Xbox saves differ. Pick the one with the progress you want; **Use Xbox save** backs up the PC save first. |
| *changed in the cloud while downloading* | The game is still running on your Xbox. Quit it to the Home screen and try again. |
| Windows SmartScreen warns | The exe isn't code-signed. Click **More info → Run anyway**, and check it against `SHA256SUMS.txt` if you like. |
| The game isn't noticed | Make sure the save folder is your runner's folder, or add its exe name as `GameProcess` (above). |

Settings, the state of your last sync and the backups are in `%LOCALAPPDATA%\XboxSaveSync`.

## Building it yourself
```powershell
dotnet run --project tests/Core                  # tests: simulated Xbox cloud, game detection
dotnet publish src/SaveSync -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```
Pushing a `v*` tag makes GitHub Actions build the exe on Windows, run the tests, and run an end-to-end check of the real exe. That check pulls, notices a stand-in game start and close, and runs the testing-mode preview, at normal and 175% text sizes. A second check serves a fake release, lets the exe update itself and restart, then serves one with a wrong hash and confirms nothing is installed. It then publishes the release.

## Status
- The sign-in, reading your cloud saves, game detection and the testing-mode preview have been used against a real Xbox account.
- **Pushing to a real Xbox account is new.** It follows Save Garage's upload code, which players have used on Xbox, and passes against a simulated cloud. Keep testing mode on until the previews look right, and keep the backups.

## Credits and licence
GPL-3.0. `src/SaveSync/assets/xbox/*.ps1` come from [Save Garage](https://github.com/NotHGM/save-garage) (engine/xbox_cloud/windows) by LotteWS, GPL-3.0, with only comment and message wording changed. The cloud protocol follows its storage.py and uploads.py, and the save-header offsets follow its xboxsave.py. The save layout follows [larpcity/larp](https://github.com/larpcity/larp) `xgamesave.rs`. Export folders follow [ardax12/xbox-cloud-save-downloader](https://github.com/ardax12/xbox-cloud-save-downloader) (MIT).

This project is not affiliated with Microsoft, Xbox, or the game's developer or publisher. It doesn't include or download any game files.
