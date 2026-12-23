<img src="logo/name-dark.png" alt="Screen Noodle" width="560">

Draw, write and place pictures on top of anything on your Windows screen: games, videos, any app. Free, with no ads and no account.

Only left click draws. Right click, the mouse wheel and the keyboard still go to the game or app underneath, so you can keep moving while you draw.

## Download

**[Download the installer](https://github.com/mihaibutsilenth/screen-noodle/raw/main/ScreenNoodle-Setup.exe)**, open it and click **Install**. It works on 64-bit Windows 10 (version 1607 or newer) and Windows 11, and doesn't need administrator rights.

The installer isn't signed, so Windows may show a "Windows protected your PC" message. Click **More info**, then **Run anyway**. If you prefer, you can [build it yourself](#build-it-yourself).

## What it does

- **Draw:** pen, highlighter, line, arrow, rectangle, circle and eraser, in 7 colors and 3 sizes.
- **Write:** click anywhere and type. `Enter` finishes, `Shift+Enter` starts a new line.
- **Stickers:** add pictures, then move and resize them.
- **Save:** takes a screenshot of the screen with your drawings and puts it in `Pictures\Screen Noodle`.
- **One monitor at a time:** your other monitors keep working normally.
- **Starts with Windows** if you want it to, and waits hidden until you need it.

## Shortcuts

| Key | What it does |
|---|---|
| `F8` | Turn Screen Noodle on or off |
| `Esc` | Stop drawing. Your drawings stay on screen |
| `Ctrl+F9` | Start or stop drawing |
| `Ctrl+Z` / `Ctrl+Y` | Undo or redo while drawing |
| `Ctrl+F10` | Clear this screen |

To quit completely, right-click the icon next to the clock.

## Good to know

- Games need to run in windowed or "Fullscreen (Windowed)" mode. Exclusive fullscreen hides every overlay.
- While drawing is on, the app uses a standard Windows mouse hook to catch left clicks. It doesn't read or change any game, but no game company has reviewed it either.

## Build it yourself

You need 64-bit Windows 10 (version 1607 or newer) or Windows 11. There is nothing to install: the build uses the C# compiler that comes with Windows.

```
build.cmd
```

This makes `ScreenNoodle.exe` (the app) and `ScreenNoodle-Setup.exe` (the installer, which doesn't need administrator rights).

| File | What it is |
|---|---|
| `ScreenNoodle.cs` | The app |
| `Setup.cs` | The installer and uninstaller |
| `ScreenNoodle.ico` | The app icon |
| `logo` | Logos as PNG and SVG |

## License

Screen Noodle is free software under the [GPL-3.0 license](LICENSE).
