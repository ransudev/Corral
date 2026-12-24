# Corral

Desktop icon fences for Windows. Corral groups your desktop icons into tidy, movable boxes. It's a single small `.exe` with no installer.

## Download

1. Get `Corral.exe` from the [latest release](https://github.com/ransudev/Corral/releases/latest).
2. Put it in a folder where it can stay, then run it.
3. On first run, Corral offers to sort your desktop icons into fences. Choose **No** to start with one empty fence instead.

The `.exe` isn't code-signed, so Windows SmartScreen may show a warning. To continue, choose **More info**, then **Run anyway**. You can also [build it yourself](#build-from-source).

Corral needs 64-bit Windows with .NET Framework 4.x, which is included in Windows 10 and 11.

## Features

- Sort desktop icons by type: games, browsers, chat, media, office and more
- Move, resize, rename and delete fences
- Roll a fence up to just its title, then hover to peek inside
- Set the color and transparency of each fence
- Drag icons between the desktop and fences
- Hide or show all fences at once
- Optionally start with Windows

## Using it

| To do this | Do this |
| --- | --- |
| Move a fence | Drag its title |
| Resize a fence | Drag its right or bottom edge |
| Roll a fence up or down | Double-click its title |
| Open an icon | Double-click it |
| Hide all fences | Double-click an empty spot in a fence |
| Show them again | Double-click the desktop or the tray icon |
| See more options | Right-click a fence, an icon in a fence, or the tray icon |

Dropping an icon from the desktop or another fence **moves** it. Dropping something from anywhere else leaves the original in place and adds a shortcut.

## Where your icons go

Each fence is a real folder inside `%USERPROFILE%\Corral`, and the layout is saved there in `corral.json`. Sorting **moves files** from your desktop into those folders, including documents as well as shortcuts. Folders on the desktop are left alone.

## Uninstall

1. Right-click the tray icon and choose **Put everything back on the desktop**.
2. Turn off **Start with Windows** if it's on, then choose **Exit Corral**.
3. Delete `Corral.exe`, and `%USERPROFILE%\Corral` once you've checked that nothing you need is left in it.

## Build from source

You don't need an SDK, because the script uses the C# compiler that comes with .NET Framework:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

## Known limits

- New fences are placed automatically on the main monitor only.
- The sorting rules are a built-in keyword list in `Corral.cs`.

## License

[MIT](LICENSE)
