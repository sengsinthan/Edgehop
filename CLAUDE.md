# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

Edgehop: a Windows desktop app that shares one physical mouse and keyboard across computers on a LAN (similar to Synergy / Mouse Without Borders). WPF on .NET 11 (`net11.0-windows`), no web shell. The only third-party runtime dependency is MaterialDesignThemes (MaterialDesignInXamlToolkit) for the UI look; add no others. WinForms is referenced only for the tray `NotifyIcon`.

- `app-spec.md` holds the requirements, and `dev-plan.md` holds the design (architecture, wire protocol, Windows limitations, risks, phased tasks with two-PC test checklists). Read the relevant `dev-plan.md` section before implementing a phase. Keep both documents in sync if a design decision changes.
- Current state: all planned phases (0–8) are implemented, plus an installer. The update signing key exists and its public half is committed in `Edgehop/Update/UpdateKey.cs`, so one-click update install (Phase 8) works from 1.2.1 on; 1.2.0 and older are updated by hand once (`dev-plan.md`, Signing key). Phases 9 (firewall check and Fix, Ctrl+Alt+Shift+1…8, switch label) and 10 (pointer and scroll speed per client, game and full-screen guard, Wake-on-LAN) are done; Phase 11 (protocol v4: lock with the server, clipboard images in pieces, Caps/Num Lock sync) is done. Phase 12 (screen positions: monitors drawn in the layout editor, the position along a side saved, one-to-one crossing) is done. Phase 13 (Switch to in the tray menu, Copy diagnostics) is done. Phase 14 (a client follows its server to a new address, media keys stay on the server, edge switching only with a key or a double push) is done; it needs no wire change. `feature-proposals.md` says what and why, `dev-plan.md` holds the design and tasks. `dev-plan.md` §9 lists what is not planned.
- Former name: DeviceShare (renamed to Edgehop). A few identifiers deliberately keep it: the certificate's DPAPI entropy (changing it loses every pairing), the discovery magic `DSHR` (wire format), and `AppPaths.FormerName`, used to move old settings and the old Run value on first start (`dev-plan.md` §5).

## Commands

```powershell
dotnet build Edgehop.slnx
dotnet run --project Edgehop
dotnet test Edgehop.slnx
dotnet test Edgehop.slnx --filter "FullyQualifiedName~ScreenManagerTests"   # single class
dotnet test Edgehop.slnx --filter "FullyQualifiedName~ScreenManagerTests.MethodName"
.\installer\build.ps1                                                 # dist\Edgehop-Setup-<version>.exe (needs Inno Setup 6)
.\installer\release.ps1                                               # all release files, with SHA256SUMS.txt signed (needs the signing key)
dotnet run --file installer\update-signing.cs -- new-key             # once: create the update signing key (asks for a password)
```

The solution is `.slnx` (XML). Docs are listed under the `Solution Items` folder there, so add new top-level docs to it.

## Workflow rules (from the spec)

- Work one phase at a time. After each phase: build, fix errors, run tests, write the two-PC test instructions, summarise what was implemented and its limitations, then **stop and wait for confirmation** before the next phase.
- Keep it an MVP: plain classes, no interfaces/DI/Clean Architecture layers, no extra projects beyond `Edgehop` and `Edgehop.Tests`.
- Unit tests cover pure logic only (protocol encode/decode, edge detection, coordinate mapping, pairing code). No mocking framework.

## Architecture essentials

These are the non-obvious invariants that span several components. Full detail is in `dev-plan.md` §2–4.

- **Star topology.** The server (the machine with the physical devices) runs the low-level hooks and makes *every* switching decision. Clients never install hooks. They only inject input (`SendInput`) and report their monitor rectangles (`ScreenInfo`). The client connects to the server, and the client owns reconnection.
- **Hook callbacks must never block.** `WH_MOUSE_LL` / `WH_KEYBOARD_LL` run on a dedicated thread with a message loop. The callback reads a volatile mode flag, runs cheap `ScreenManager` math, and `TryWrite`s to a `Channel`. No network, logging, locks or UI work inside it, because Windows silently removes slow hooks. Callbacks are `[UnmanagedCallersOnly]` function pointers (no delegate to be garbage-collected) and must catch everything, since an exception escaping them crashes the process. Mode switches and requests from other threads are posted to the hook thread's message loop (`PostThreadMessage`, `WM_APP+n`), so all capture state belongs to that one thread.
- **Mouse model.** While remote, the server parks its cursor, suppresses events, and computes deltas from `pt` minus the real cursor position (normally the park point). It maintains a *virtual cursor* in the client's pixel space and sends **absolute** positions. Return-edge detection happens on the server against that virtual cursor. Edge switching in both directions keys off the *requested* position: the hook's `pt` is not clamped to the screen, so `pt` past a switch edge means "pushing" (on the edge pixel alone never switches). Queued `MouseMove` messages are coalesced (send only the latest).
- **Keyboard model.** Send VK + scan code + extended flag. The client injects with `KEYEVENTF_SCANCODE` so its own layout applies. A key-up must go to whichever machine received the matching key-down (key routing table), which prevents stuck keys across switches.
- **Stuck-input safety.** The client releases all held keys/buttons on Leave, disconnect, heartbeat timeout (3 s) and app exit; the server returns control on disconnect, session lock and sleep. No switching while a mouse button is held. The hotkeys (Ctrl+Alt+Shift+→ / 1…8 / ← / S pause / Esc emergency) are detected *inside* the keyboard hook (`RegisterHotKey` won't fire while input is suppressed), using modifier state tracked by the hook itself, because suppressed keys never reach `GetAsyncKeyState`.
- **Security.** TCP + mutual TLS (`SslStream`) with self-signed device certificates. The TLS layer accepts any certificate, and the SHA-256 fingerprint pin check happens right after the handshake. Until both sides are pinned, only `Hello`/`PairConfirm`/`Reject` are accepted. Any invalid frame closes the connection. Only private source IPs are accepted. Always load the certificate from its PFX file (`X509CertificateLoader`, `UserKeySet`), because SChannel fails with the ephemeral key that `CreateSelfSigned` returns. Don't use `PersistKeySet` either: it leaves a key file in the user profile on every load.
- **Geometry.** The app is Per-Monitor V2 DPI aware, so all coordinates are physical pixels. A server edge counts as a switch edge only if no local monitor lies beyond it.
- **Accepted limitations** (don't try to work around them): no injection into elevated windows when not elevated (UIPI), nothing works on the secure desktop / lock screen / Ctrl+Alt+Del, Win+L and Ctrl+Alt+Del always act on the server, and it must never run as a Windows Service.

## Conventions

- Branch off `master` for work. Use conventional-style commit messages (`docs:`, `feat:`, `chore:` …).
- UI: Material Design 2 from MaterialDesignThemes. The main window is one scrolling page of cards (no navigation rail or tabs: the user prefers sections on a single page): update, firewall and pairing banners first, then status, screens, computers, adding a computer and shortcuts, and a Settings section; short notices go to a `Snackbar`; scrolling areas use the `OverlayScrollViewer` style from `App.xaml` (a thin bar over the content, shown only while the mouse is over it); settings are rows with a switch on the right (`MaterialDesignSwitchToggleButton`), and secondary row actions are icon buttons with a tooltip and `AutomationProperties.Name`. The theme (Material UI's default palette, primary `#1976D2`) and the shared text styles live in `App.xaml`. Light or dark follows Windows' app mode, live (`UI/AppTheme.cs`: base theme, a lighter primary `#90CAF9` and warning colour in dark, dark title bars); colours set in code need a dark variant or a theme brush (`AppTheme.Brush`). Use the toolkit's controls and styles (`materialDesign:Card`, `MaterialDesignOutlinedButton`, `MaterialDesignFlatButton`, `MaterialDesign.Brush.*`) instead of hand-made ones. Every window sets `Style="{StaticResource MaterialDesignWindow}"`, except the click-through overlay in `UI/SwitchOverlay.cs`. Status colours set in code (MainWindow, LayoutWindow, TrayIcon) are hex constants from the same palette. The app icon `Edgehop/Assets/Edgehop.ico` is the tray picture in primary blue: if `TrayIcon.CreateIcon`'s drawing changes, change `Assets/make-icon.ps1` to match and run it.
- Release version: `<Version>` in `Edgehop/Edgehop.csproj`. The installer takes it from there, and its `AppId` GUID must never change.
- Default ports are TCP 24850 and UDP 24851 (discovery). Protocol version 4. Bump the version in `Hello` on any wire-format change.
