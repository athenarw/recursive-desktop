# Changelog

Newest first.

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
