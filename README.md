# Bongo Cat Patch Studio

A Windows desktop patcher for Bongo Cat’s auto chest claimer. It finds the game in your Steam libraries, checks the installed DLL, and lets you set when normal and emote chests are claimed.

![Bongo Cat Patch Studio with the game detected and claim timing ready to edit](docs/patch-studio.png)

## Run the patcher

Download and open **BongoCatPatchStudio.exe** on Windows x64. The portable build includes its .NET desktop runtime, patch script, and Mono.Cecil. It uses Windows PowerShell 5.1 and runs without ILSpyCmd. [Download for Windows x64](https://github.com/Mxlted/bongocat-auto-claimer/releases/latest/download/BongoCatPatchStudio.exe)

1. Check the **Game installation** folder. Use **Change folder** to select a different Bongo Cat installation. The picker also accepts its `BongoCat_Data` or `Managed` folder.
2. Set the **Repeat interval**, **Normal chest delay**, and **Emote chest delay**. The defaults are 5, 1, and 2 seconds respectively. Fractional seconds are supported.
3. Choose whether to **Launch after patching**, then select **Apply patch**. Patch Studio asks a running copy of the selected game to close before installing. If the game stays open, quit it from its tray menu and retry.
4. **Patch installed** confirms that the game DLL contains the verified patch. You can close Patch Studio while playing.

To change an existing schedule, edit its timings and choose **Update patch**. After a Steam update, use **Refresh installation** to check the new DLL. Folder selection, timing preferences, and the launch option are saved under `%LOCALAPPDATA%\BongoCatPatchStudio\settings.json`. Opening an already patched installation shows its actual timing values.

## File tools and recovery

| Tool | Use |
| --- | --- |
| Check a DLL | Check a standalone game assembly and read the timings of a recognized patch. |
| Build a patched copy | Choose a source DLL and a destination. The copy uses the timings from **Patcher**. |
| Export installed DLL | Save a verified copy of the assembly currently in the game folder. |
| Install patched DLL | Install a verified patched file with the same module build ID as the installed assembly. |
| Restore original DLL | Replace the installed patch with a matching original backup. The confirmation shows the exact backup path. |
| Relaunch Bongo Cat | Start or restart the selected installation. |

Patch Studio writes to a temporary copy, reopens it to verify the patch, and replaces the destination only after verification. The first clean game DLL is backed up beside the original as `Assembly-CSharp.dll.pre-autoclaim.bak`. When another clean build needs a backup, a hash suffix distinguishes it. Restore also recognizes compatible `.original.bak` files from the terminal installer.

If an installation was already patched and has no matching clean backup, Steam’s **Verify integrity of game files** can recover the current original. **Activity** shows the session’s checks, file changes, backup paths, and errors. **Copy log** copies that history.

## How auto-claim works

The patch schedules `BongoCat.Shop.AutoClaimTick()` using Unity’s `InvokeRepeating()`. A tick calls the game’s existing `ShopItem.Buy()` flow when a chest is ready, the shop item is affordable, and a chest opening is not already in progress. This also covers chests gifted by lobby members. The separate initial delays stagger normal and emote chest checks. The game keeps its original timer coroutine and Steam handling.

## Build from source

Use Windows and the .NET 10 SDK. Double-click `install-patched-bongocat.bat` to build the portable app on first use and open it. Use the following commands to rebuild and launch it after editing the source.

```powershell
dotnet publish .\src\PatchStudio\PatchStudio.csproj -c Release -p:PublishProfile=Portable -o .\dist
.\dist\BongoCatPatchStudio.exe
```

The GUI uses the same [PowerShell patcher](tools/PatchAutoClaim.ps1) as the terminal installer. The first build restores Mono.Cecil from NuGet. The portable executable can then run on its own.

## Terminal workflow

The original interactive menu is available with `install-patched-bongocat.bat --menu`. Existing action switches still work. Run `install-patched-bongocat.bat --help` for the full list. The batch installer’s local DLL is `Assembly-CSharp.dll` beside the batch file.

The PowerShell script can also inspect or patch a standalone DLL directly.

```powershell
dotnet restore .\src\PatchStudio\PatchStudio.csproj
pwsh -File .\tools\PatchAutoClaim.ps1 -AssemblyPath .\Assembly-CSharp.dll -ValidateOnly
pwsh -File .\tools\PatchAutoClaim.ps1 -AssemblyPath .\Assembly-CSharp.dll -IntervalSeconds 10 -NormalInitialDelaySeconds 1 -EmoteInitialDelaySeconds 2
```

The script reads Mono.Cecil from the restored NuGet package. It honors `NUGET_PACKAGES` and accepts `-CecilPath` for an explicit Mono.Cecil DLL.

## Verify changes

The [Windows smoke test](tests/PatchStudio.Smoke/Program.cs) exercises the real patch engine and GUI against a disposable installation. Supply a compatible clean game DLL. A patched DLL from another build can be supplied as the second argument to check mismatched-file rejection.

```powershell
dotnet run --project .\tests\PatchStudio.Smoke -c Release -- "C:\path\to\clean\Assembly-CSharp.dll"
```

## Credits

Patch Studio uses [DM Sans](src/PatchStudio/Assets/Fonts/OFL.txt) and [Mono.Cecil](src/PatchStudio/Assets/Cecil-LICENSE.txt). The [header illustration](src/PatchStudio/Assets/bongo-studio.png) was created with ImageGen.
