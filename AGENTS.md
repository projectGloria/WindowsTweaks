# AGENTS.md — WindowsTweaks

Standalone Windows 11 desktop tweaking utility and custom shortcut creator built in C# / WPF (.NET Framework 4.x) targeting Windows x64.

## Commands
- Build standalone EXE: `.\src\build.ps1`
- Run app (elevated via UAC): `.\WindowsTweaks.exe`
- Build current Inno installer: `iscc /DMyAppVersion=0.1.0-alpha.1 installer\setup.iss`

## Architecture
- `src/WindowsTweaks.cs` — Main WPF Fluent UI, `TweakEngine` (64-bit registry tweaks, `TweakProfile` JSON import/export), and Win32 `NativeMethods`.
- `src/CustomShortcutCreator.cs` — Embedded helper EXE (`--edit` / `--open`) compiled as a resource inside `WindowsTweaks.exe` for custom `.lnk` shortcut creation.
- `src/ShortcutIntegration.cs` — Shared module that duplicates/impersonates Explorer's unelevated token to install per-user folder context-menu verbs and launch the helper unelevated.
- `src/build.ps1` & `src/app.manifest` — Two-stage inbox `csc.exe` build; embeds `Windows Tweaks.ico` and `CustomShortcutCreator.exe` (`asInvoker`), while `WindowsTweaks.exe` runs as `requireAdministrator`.
- Root `*.reg` & `WinUtil-Advanced.bat` — Standalone registry presets and WinUtil launcher bundled alongside `WindowsTweaks.exe`.
- **Version Manifests:** `installer/setup.iss` (`MyAppVersion` fallback; CI injects version) and `src/app.manifest` (`assemblyIdentity version`).

## Personal Rules (Brain)
- **Commit Format:** Write one plain sentence stating what changed and why; do not use `feat:`/`fix:`/`chore:` conventional-commit prefixes.
- **Commit & Push Policy:** Never run `git commit`, `git tag`, or `git push` unless explicitly asked; never force-push to `main`. When the user says "commit and push", verify the build and tests pass, commit on `main`, and push to `origin main`. Pushing never releases anything.
- **Releases:** Only through `/gloria-github-release` (`brain release`); never create release tags or releases by hand.
- **Path Privacy:** Always use `C:\Users\you` in documentation, comments, and examples—never hardcode the local machine's real username.
- **Release Workflow:** `.github/workflows/release.yml` is a copy of `GloriaSetup/templates/release.yml`; edit only its `build` job (see `.brain/github-actions.md`).
- **Git Branching:** Never create new branches or git worktrees. Always work directly on `main` until explicitly told otherwise.
- **Versioning:** Never bump versions during normal work. The user picks the version at release time and `/gloria-github-release` sets it in every version file at once; keep version files in sync with each other otherwise.

## Playbooks (Read Before Task)
- **Building & Packaging:** Read `.brain/building-the-project.md` before packaging, compiling release binaries, or building an installer.
- **GitHub Actions & Releases:** Read `.brain/github-actions.md` before creating/modifying `.github/workflows/*.yml`, setting up release automation, or debugging a failed release.

## Repo Guardrails & Gotchas
- **C# 5 / Inbox Compiler Only:** `src/*.cs` compiles with Windows inbox `.NET Framework 4.0.30319\csc.exe`—never use C# 6+ syntax (`?.`, `$""` interpolation, `nameof`, expression-bodied members) or external NuGet packages.
- **Elevated Main vs. Unelevated Helper:** Keep `WindowsTweaks.exe` elevated (`requireAdministrator`) using `RegistryView.Registry64`, and always use `ShortcutIntegration.cs` Explorer-token impersonation when writing per-user shell verbs or spawning `CustomShortcutCreator.exe`.
- **Two-Stage Build Requirement:** Always rebuild via `.\src\build.ps1` so `CustomShortcutCreator.exe` is recompiled and embedded into `WindowsTweaks.exe`; do not compile `src/WindowsTweaks.cs` standalone.

## Done Criteria
Run `.\src\build.ps1` and confirm zero compiler errors and an updated root `WindowsTweaks.exe`. Verify version manifests are updated/synced when code or packaging changes.

<!-- brain-sync: 5c5ab84327c4 repo: 19539e96f04f -->
