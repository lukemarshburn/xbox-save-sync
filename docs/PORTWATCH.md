# PortWatch submission: Xbox Save Sync

Paste each part into its field on PortWatch's **Submit a mod** form.

PortWatch only accepts a public repository. The image links below work once `lukemarshburn/xbox-save-sync` is public.

---

**Mod name**
```
Xbox Save Sync
```

**Category:** Other

**Public Git repository URL**
```
https://github.com/lukemarshburn/xbox-save-sync
```

**Short summary**
```
Plays your Xbox save on PC and sends it back: pulls your Xbox cloud save into any larp / VIctory fork, waits in the tray while you play, and pushes your progress back when the game closes. Testing mode on by default.
```

**Offsite banner / cover URL** (1280×720)
```
https://raw.githubusercontent.com/lukemarshburn/xbox-save-sync/main/docs/banner.png
```

**Offsite icon URL** (256×256)
```
https://raw.githubusercontent.com/lukemarshburn/xbox-save-sync/main/docs/icon.png
```

**More gallery image URLs**
```
https://raw.githubusercontent.com/lukemarshburn/xbox-save-sync/main/docs/screenshot.png
```

**Initial version tag**
```
v1.0.0
```

**Offsite release URL**
```
https://github.com/lukemarshburn/xbox-save-sync/releases/tag/v1.0.0
```

**Licence**
```
GPL-3.0
```

**Tested / supported ports:** tick **vodka** (used against a real Xbox account) and **LarpCity**. Other larp and VIctory forks use the same save layout but haven't been checked.

**Full description** (PortWatch's Markdown has headings, bold, italic, lists, `code` and links, but no images: those go in the fields above)

```markdown
## Your Xbox save, on any PC port, and back

Xbox Save Sync keeps your **Xbox cloud save** and your **PC save** in step. It doesn't launch anything, so it works with whatever launcher and whichever larp or VIctory fork you're using this week: LarpCity, VODKA, CNF, Larp-AMD, Darner, ReVIctory, Americas Launcher and more.

## How it works
1. Run **XboxSaveSync.exe**. It's one file with nothing to install.
2. Click **Choose...** and pick your runner's folder (for example `D:\Larp`). You only do this once.
3. It **pulls your Xbox save** into that folder.
4. It waits in the tray. **Start the game from any launcher** and play.
5. When the game closes, it **sends your progress back** to the Xbox, then waits for your next session.

## Testing mode is on by default
- **Nothing is sent to your Xbox** until you turn testing mode off.
- After every session it shows what a push **would** replace: the mission, completion % and save time on both sides.
- Turn it off once those previews match what you played.

## Your saves are safe
- **A newer save is never silently overwritten.** If the PC copy is newer, the pull is skipped. If the Xbox copy is newer, the push stops and asks.
- **Backups first.** Whichever side is about to change is backed up and checked before anything is written. *Restore a backup...* undoes a pull or push.
- **Nothing is converted.** The ports use the same save files as the Xbox.
- **No passwords.** Sign-in goes through the Xbox app on your PC. No token is stored.

## Requirements
- Windows 10 or 11
- The **Xbox app**, signed in to the account you play on (with Gaming Services)
- Any larp or VIctory fork with a save folder (`data\7952987A\saves`)

## Notes
- The exe isn't code-signed, so SmartScreen may warn: click **More info**, then **Run anyway**.
- Pushing to the Xbox is new. Keep testing mode on for a session or two first.
- Problems or a fork it doesn't notice? Open an issue on [GitHub](https://github.com/lukemarshburn/xbox-save-sync/issues).

Open source (GPL-3.0). The Xbox sign-in uses [Save Garage](https://github.com/NotHGM/save-garage)'s method by LotteWS.
```
