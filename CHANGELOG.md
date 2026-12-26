# Changelog

Newest first.

## Unreleased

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
