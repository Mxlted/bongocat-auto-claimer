# Bongo Cat Patch Studio

A Windows app that adds an auto chest claimer to Bongo Cat. It finds the game in your Steam libraries, patches it, and helps you patch it again after a game update.

![Bongo Cat Patch Studio showing that auto-claim is on](docs/patch-studio.png)

## Use it

[Download BongoCatPatchStudio.exe for Windows x64](https://github.com/Mxlted/bongocat-auto-claimer/releases/latest/download/BongoCatPatchStudio.exe) and open it. Nothing else needs to be installed.

1. Choose which chests to claim, then select **Apply patch**. Your original DLL is backed up first.
2. If the game is running, it closes for the change and reopens afterwards.
3. The app shows **Auto-claim is on** once it has read the patch back from the installed DLL.

| Setting | What it does | Default |
| --- | --- | --- |
| Normal chests, Emote chests | Turns claiming on for each kind of chest | On |
| First check after | Wait after the game starts before the first check | 1 s and 2 s |
| Check every | Time between checks, from 0.5 to 3600 seconds | 5 s |
| Keep in reserve | Skips a chest if fewer pets than this would be left | 0 |

Settings are stored in the patch itself, so change them here and select **Update patch**.

### After a game update

Steam replaces the patched DLL whenever the game updates. If Patch Studio is open, it notices and offers to patch again. To skip that step, open **Tools** and create the **Desktop shortcut**. It starts Bongo Cat and, when an update has removed the patch, applies it first with your saved settings.

### Tools

| Tool | Use |
| --- | --- |
| Desktop shortcut | Patch if needed, then play. Keep the exe where it was when you made the shortcut. |
| Restore original | Put the matching backup back. Without a backup, the injected code is removed instead. |
| Old backups | Move backups from earlier game builds to the Recycle Bin. |
| Verify game files | Ask Steam to replace damaged game files. This also removes the patch. |
| Check a DLL | See whether a copy of `Assembly-CSharp.dll` is patched, and how. You can also drop the file on the window. |
| Build a patched copy | Patch a separate DLL and leave the game alone. |

Backups are kept beside the game DLL as `Assembly-CSharp.dll.pre-autoclaim*.bak`. App settings are in `%LOCALAPPDATA%\BongoCatPatchStudio\settings.json`.

## Command line

The same exe accepts commands. Patch settings are shared with the app: `patch` starts from the saved ones and remembers any you change.

```powershell
.\BongoCatPatchStudio.exe status
.\BongoCatPatchStudio.exe patch --interval 10 --emote off --reserve 5000 --launch
.\BongoCatPatchStudio.exe restore
.\BongoCatPatchStudio.exe play
```

Run `BongoCatPatchStudio.exe help` for every option. PowerShell does not wait for windowed programs, so use `Start-Process -Wait` or the batch file below in scripts that need the exit code.

## How the patch works

`BongoCat.Shop.Awake()` gets one extra call, to an injected `AutoClaimStart()`. That schedules an injected `AutoClaimTick()` with Unity's `InvokeRepeating()`:

```csharp
if (ChestIsReady && !_openingChest && _shopItem.CanBuy() && Pets.Instance.CanSpendPets(_shopItem.Price + reserve))
    _shopItem.Buy();
```

`Buy()` is the game's own purchase method, so the timer, price and Steam handling stay as they are.

The patcher works in memory and refuses a game build whose shop code has changed shape. Before touching the game it reads the result back and compares every injected instruction with what it meant to write.

## Build from source

You need Windows and the .NET 10 SDK. Double-click `install-patched-bongocat.bat` to build the app on first use and open it. After changing or updating the source, build again with:

```powershell
.\install-patched-bongocat.bat --rebuild
```

The batch file also passes commands through, such as `install-patched-bongocat.bat status`.

### Tests

The [tests](tests/PatchStudio.Smoke/Program.cs) need a clean game DLL and only write to a temporary folder. They cover file handling and the command line (`engine`), run the injected code against the game's own classes (`runtime`), and drive the window (`gui`).

```powershell
dotnet run --project .\tests\PatchStudio.Smoke -c Release -- all "C:\path\to\BongoCat_Data\Managed\Assembly-CSharp.dll"
```

If the clean DLL is stored elsewhere, add `--managed` with the path of the game's `Managed` folder.

## Upgrading from 1.0.0

Patches and settings from 1.0.0 are recognized and can be updated in place. `tools/PatchAutoClaim.ps1` and the batch file's terminal menu are gone; the command line above replaces them.

## Credits

Patch Studio uses [DM Sans](src/PatchStudio/Assets/Fonts/OFL.txt) and [Mono.Cecil](src/PatchStudio/Assets/Cecil-LICENSE.txt). The [header illustration](src/PatchStudio/Assets/bongo-studio.png) was created with ImageGen.
