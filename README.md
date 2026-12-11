# Xbox Save Sync

A small Windows tray app that keeps your Xbox cloud save and your PC save in step, for **any larp or VIctory fork**: Larp (larpcity), VODKA, CNF, Larp-AMD, Darner, ReVIctory and others. It doesn't launch anything, so it works with whatever launcher you use this week.

1. Start **XboxSaveSync.exe** and choose your save folder once. You can pick the runner's folder, its `data` folder, or the `7952987A` / `saves` folder inside it.
2. It **pulls** your Xbox cloud save into that folder.
3. It hides in the tray and **waits** for the game. Start the game from any launcher.
4. When the game closes, it **pushes** your progress back to the Xbox. In testing mode it doesn't push; it shows what a push *would* replace instead.

It then waits for the next session. Double-click the tray icon to open the window, or right-click it for Pull now, Push now, Testing mode and Exit.

## Testing mode (on by default)
- Nothing is ever written to the Xbox. Pushes and Xbox-backup restores are refused before any connection is made, and the cloud is opened read-only.
- After each session it reads the cloud and logs what a push would replace, and which safety checks would ask first. This lets you check it against your real account before trusting it.
- Turning it off asks first. If the settings file is missing or unreadable, testing mode counts as on.

## Safety
- **Pull** never replaces a newer PC save. When the PC copy is newer, the automatic pull is skipped. If the PC has progress that was never pushed, it asks first.
- **Push** stops and asks if the Xbox copy is newer, if the Xbox saved since your last pull, or if you've never pulled.
- The side being changed is backed up and the backup read back before anything is written. Use **Restore a backup...** to put one back.
- Saves are copied as they are. The runners use the same save containers as the Xbox, so nothing is converted.
- Sign-in goes through the **Xbox app** on this PC, signed in to your account. No password is typed here and no token is stored.

## How it spots the game
A program counts as the game when any of these is true:
- its name is a known runner (larp, vodka, darner, victory, revictory, leila, foxhound);
- its command line names the game's exe;
- it runs from the runner's folder (the folder above `data`).

Launchers, shells and this app never count. A fork with an unusual exe name can be added as `GameProcess` in `%LOCALAPPDATA%\XboxSaveSync\settings.json`.

## Status
- Tested by `tests/Core` (a simulated Xbox cloud) and by an end-to-end run of the real exe on GitHub's Windows machine. That run pulls, spots a stand-in runner starting and closing, and runs the testing-mode preview.
- **Not yet run against the real Xbox cloud.** The cloud code follows Save Garage's, which players have used on Xbox. Keep testing mode on until the previews look right.

## Credits and licence
GPL-3.0. `assets/xbox/*.ps1` come from [Save Garage](https://github.com/NotHGM/save-garage) (engine/xbox_cloud/windows) by LotteWS, GPL-3.0, with only comment and message wording changed. The cloud protocol follows its storage.py and uploads.py. The save layout follows [larpcity/larp](https://github.com/larpcity/larp) `xgamesave.rs`. Export folders follow [ardax12/xbox-cloud-save-downloader](https://github.com/ardax12/xbox-cloud-save-downloader) (MIT).
