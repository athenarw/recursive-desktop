# Recursive Desktop

![Recursive Desktop: a recursive orange arrow](assets/social-preview.png)

**Opens your programs in stages when you log on, and puts every window back on its own virtual desktop, monitor, position and size.**

If you work across several virtual desktops (terminals on one, editors on another, chat and browser windows on a third), rebuilding that layout after every restart is tedious. Recursive Desktop does it for you, without bogging down your computer while it does.

## What it does

- **Opens programs in stages.** Terminals first, then chat, then editors, then the browser, or any order you like.
  - Between stages it waits for the CPU to settle.
  - Programs start at low priority and go back to normal once everything is up, so your computer stays usable.
- **Places every window exactly.** Each window goes to its virtual desktop, monitor, position and size.
  - Missing desktops are created and named.
  - Positions are stored as percentages of each monitor's usable area, so they survive resolution changes.
  - A window can also be set to *All monitors*, which treats them as one screen. If only one monitor is connected, it uses that one.
- **Starts from what you already have.** *Scan open windows* reads every window on every virtual desktop and builds the layout from it.
- **Arranges a desktop in one click.** The *Arrange* list on the right of the canvas has three equal columns, the same with one column split into 3 or 4 stacked windows (left, middle or right), two halves with either side split into 2, 3 or 4 stacked windows, and the Windows 11 Snap layouts (halves, ⅔ + ⅓, quarters, ¼ + ½ + ¼, top + bottom). It fills them with the ticked programs in left-to-right order, and *Undo* puts them back.
  - With several monitors, it arranges one at a time: click a monitor in the picture (it gets an orange outline), then a layout. Drag a program's box across to use it on another monitor.
  - *Across all monitors* has one program per monitor (maximized), halves on each, and one or three programs stretched over all of them. To use any other layout that way, pick *All monitors* in the list, or click outside the monitors in the picture.
- **Lets you arrange things visually.** The editor shows your real monitors to scale. Drag windows around, resize them from any edge or corner, or type exact pixel positions.
- **Lets you switch things off.** Untick a program or a whole desktop to leave it out of startup without deleting it.
  - The *Check* and *Uncheck* menus tick or untick everything with a given status, such as "not open" or "in place".
- **Gets you back to a clean slate.** *Close extra windows* lists every open window that isn't part of startup and closes the ones you tick. It's a normal close, as if you'd clicked X, so apps can still ask you to save.
- **Can start itself on a schedule (optional).** *Schedule* in the editor runs the full startup on weekdays, every day or chosen days at a time you set, through Windows Task Scheduler. It's off until you turn it on, and stores no passwords or tokens.
- **Re-runs at any time.** *Apply* moves open windows back where they belong; *Run* does the whole startup without a reboot.
- **Supports several layouts.** Keep one for work and one for home, and use *File → Save as / Open*.
- **Runs without AI or a resident process.** It's a small .NET program, JSON layout files and two scheduled tasks. It does its job and exits.

## Requirements

- Windows 11 23H2 or later. Moving windows between virtual desktops depends on the Windows build; on other versions everything else works, but windows stay on the desktop they open on.
- The .NET 10 SDK, to build it: `winget install Microsoft.DotNet.SDK.10`

## Install (build from source)

Recursive Desktop is distributed as source code only; there are no prebuilt downloads. Building it takes about a minute:

1. **Install the tools** (once):
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   winget install Git.Git          # if you don't have git
   ```
   Close and reopen PowerShell afterwards so `dotnet` and `git` are on your PATH.
2. **Get the code and build it:**
   ```powershell
   git clone https://github.com/athenarw/recursive-desktop.git
   cd recursive-desktop
   .\scripts\build.ps1
   ```
   This creates `dist\` with three programs:
   - `RecursiveDesktop.exe`, the editor;
   - `recdesk.exe`, the command line;
   - `recdeskw.exe`, the same command line without a console window (for Task Scheduler and shortcuts).

   They're small "framework-dependent" builds that use the .NET 10 runtime installed with the SDK.
3. **Set up your layout:** run `.\dist\RecursiveDesktop.exe` (see [Setting up a layout](#setting-up-a-layout)), then **File → Save**.
4. **Run it at logon:** from an *admin* PowerShell, run `.\scripts\install-tasks.ps1`.
5. **Optional:** `.\scripts\make-shortcuts.ps1` adds Start menu shortcuts. Ctrl+Alt+L runs Apply.

If PowerShell refuses to run the scripts, run `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned` once.

**To update later:** run `git pull`, close the editor, run `.\scripts\build.ps1`, then run `.\scripts\install-tasks.ps1` again (admin) so the admin helper's copy is refreshed.

If the build fails, check that `dotnet --list-sdks` shows a 10.x SDK. The lines in the build output containing `error CS…` or `error MC…` name the file and line.

Turn off your programs' own "launch at login" settings (*Settings → Apps → Startup*), so they don't race Recursive Desktop.

## Setting up a layout

1. Arrange your windows the way you like them, across as many virtual desktops as you use.
2. In the editor, click **Scan open windows**.
   - Desktops are added and new windows become programs in an *Imported* stage.
   - You choose what happens to programs in the layout that aren't open: move them to a *Not open* folder, keep them, or remove them.
3. Tidy up:
   - Untick anything you don't want at startup.
   - On the **Stages** tab, drag programs (or a whole group, such as every Slack window) into stages.
   - Check the launch command of anything new. File Explorer and VS Code windows may need a folder path.
4. **Save**. Then try **Preview on screen**, **Apply now** and **Run all now**.

The editor is dark by default; *View* switches to Light or System.

## Where things are saved

| What | Where | In git? |
|---|---|---|
| Your layouts | `layouts-private\*.json` (the editor opens the last one you used) | No (ignored) |
| Logs | `layouts-private\logs\layout.log` | No |
| Window snapshots (*File → Save a snapshot*) | `layouts-private\snapshots\` | No |
| Editor preferences (theme, recent files) | `%APPDATA%\RecursiveDesktop\editor.json` | No |
| Example layout | `layouts\example.json` | Yes |

Layouts and snapshots contain window titles, folder paths and sometimes user or host names, which is why they stay out of the repo.

## Command line

```
recdesk run       [--profile P] [--only a,b] [--skip a,b] [--no-launch] [--dry-run]
recdesk apply     [--profile P] [--only a,b] [--wait 30]
recdesk scan      [--not-open keep|park|remove] [--dry-run]
recdesk capture   [--only a,b] [--dry-run]
recdesk snapshot  [--out folder]
recdesk tidy      [--yes]                 lists windows that aren't part of startup; --yes closes them
recdesk schedule  [--days weekdays|daily|mon,wed,fri] [--at 07:30] [--off]   optional daily start
recdesk status | preview | windows | monitors | desktops | validate
```

Every command takes `--config <layout.json>`; the default is `layouts-private\default.json`. `recdeskw.exe` is the same program without a console window.

## How a run works

1. Missing virtual desktops are created and named.
2. Each stage runs in order. Programs on a switched-off desktop are skipped. For each stage:
   - From the second stage on, wait for the CPU to settle.
   - Launch the stage's programs, skipping any that are already open.
   - Programs marked *opened by another program* aren't launched; they wait for that program to reopen them (for example, extra Firefox or VS Code windows that the app's own session restore brings back).
   - As each window appears and its title settles, move it into place.
3. A few seconds later, put back any windows that moved themselves while restoring their session.
4. Admin windows (Task Manager) are handed to the admin helper.
5. Programs go back to normal priority.

## Things to know

- **Windows Terminal.** Each terminal gets its own named window with a fixed tab title, which is how Recursive Desktop tells them apart. In Terminal's settings, turn off *Startup → Open windows from a previous session*.
- **Firefox and other browsers.** Only one entry needs to launch the browser; session restore reopens the other windows, and Recursive Desktop waits for them.
  - Turn on Firefox's *Open previous windows and tabs*.
  - Windows labelled like `[Research] … — Mozilla Firefox` (for example by Ninetails) are matched by the label alone, so switching tabs doesn't matter. Scanning also shortens older rules that matched a whole title.
- **VS Code.** Windows are matched by folder (`my-project - Visual Studio Code`) or by remote suffix (`[SSH: host] - Visual Studio Code`), so the open file doesn't matter. Started with no folder, VS Code reopens your previous windows. To open a specific folder, add it to the arguments: `--new-window C:\path`, `--remote wsl+Ubuntu /home/you/project` or `--remote ssh-remote+host /path`.
- **Store apps** (Settings, Calculator) need a launch command filled in by hand.
- **Virtual desktops.** Windows has no public API for moving other programs' windows between desktops, so Recursive Desktop uses the same internal interfaces as other desktop tools. A major Windows update can break them. If that happens, `recdesk desktops` reports it, and you can point `virtualDesktopCliPath` at [MScholtes/VirtualDesktop](https://github.com/MScholtes/VirtualDesktop) as a fallback.

## Security

- **Everything runs as you.** Recursive Desktop only starts the programs listed in your own layout file, with your normal rights.
- **The admin helper** (`\RecursiveDesktop\ElevatedApply`) exists only to move admin windows such as Task Manager. It:
  - runs a copy of the program in `C:\Program Files\RecursiveDesktop`, which only admins can change;
  - only moves windows: it never launches programs, writes files, or runs the external desktop tool.
  - You can skip it with `install-tasks.ps1 -NoElevatedHelper`.
- **No network, no telemetry.** Recursive Desktop never connects to anything.

Remove everything with `.\scripts\uninstall-tasks.ps1` (admin).

## Credits

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## License

Copyright © 2026 athenarw. All rights reserved.

The source is published so you can read it and build it for your own use. It is not released under an open-source license, so you may not redistribute or republish it, or modified versions of it, without permission. If you'd like to use it in another way, open an issue and ask.
