# Changelog

Newest first.

## Unreleased

- **Arrangements across monitors.** With more than one monitor, the *Arrange* list starts with *One per monitor*
  (maximized), *Halves on each*, *Stretched across all* and *Thirds across all*. Picking *All monitors* (in the list, or
  by clicking outside the monitors in the picture) makes every other layout treat them as one screen. The *All monitors*
  button under *Position* stretches just the selected program. Layout files can now have `"monitor": "All monitors"`;
  older versions don't know it and put those windows on the primary monitor.
- **Rounder, roomier editor.** Rounded buttons, fields, program boxes and monitors, wider gaps between buttons, and
  toolbar buttons that look like buttons.
- **Arrange one monitor at a time.** Click a monitor in the picture, or any program on it, and it gets an orange
  outline; the *Arrange* buttons then move only that monitor's programs. This changes behaviour: the *Auto* choice,
  which picked the monitor with the most programs, is gone, and arranging an empty monitor no longer takes programs
  from the others. Drag a program's box across to use it on another monitor.
- **More half-and-half arrangements.** The *Arrange* list now has two halves with either side split into 2, 3 or 4
  stacked windows. The 3 and 4 versions are new. The two existing 2-stacked ones ("Half + 2 stacked" and
  "2 stacked + half") are now called "Halves, 2 stacked right" and "Halves, 2 stacked left", to match, and sit
  right under "Halves".
- **Fix: the admin helper was invisible to normal runs.** `install-tasks.ps1` registers `\RecursiveDesktop\ElevatedApply`
  from an admin window, and Windows could then hide it from your normal account. Recursive Desktop runs with normal
  rights, so it couldn't find the helper and kept warning that Task Manager "can't be moved from a normal process".
  The script now gives your account read and run permission on that one task (not permission to change it).
  Re-run `install-tasks.ps1` from an admin PowerShell to apply it.

## 0.2.0 (2026-12-15)

- **Scheduled start (new, optional).** The editor's *Schedule* menu and `recdesk schedule` can run the full startup
  on weekdays, every day or chosen days at a set time, using Windows Task Scheduler. Off by default. The task runs
  as the logged-on user with normal rights and stores no passwords or tokens. If the computer was off or asleep at
  that time, it runs when you're back. `uninstall-tasks.ps1` removes it too.
- **Fix: source files missing from the repo.** The `.gitignore` line for the old personal-layout folder (`config/`)
  also matched `src/RecursiveDesktop.Core/Config/` on Windows, so `LayoutConfig.cs` and `ConfigStore.cs` were never
  committed and a fresh clone couldn't build. The rule is now anchored to the repo root (`/config/`).

## 0.1.0 (2026-11-30)

- First public version: staged launch, window placement across virtual desktops and monitors, scan, editor.
