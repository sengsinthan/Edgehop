# Edgehop: Development Plan

Companion to [app-spec.md](app-spec.md). This document covers the pre-implementation deliverables required by spec §8 (analysis, architecture, protocol, Windows API limitations, project structure, risks, roadmap) and breaks each phase into tasks with exit criteria.

---

## 1. Requirements Analysis

**Core problem:** one machine (the server) owns the physical mouse and keyboard. It must decide, per input event and within microseconds, whether that event belongs to itself or to a remote machine (a client). If the event belongs to a client, it must suppress it locally and forward it with low latency over an encrypted, authenticated connection.

**MVP scope (Phases 1–4):** one server, one client, client placed on one edge, mouse and keyboard forwarding, edge switching, no stuck keys, emergency hotkey.

**Explicitly deferred from the MVP:** 3+ computers, discovery, drag-and-drop layout editor (done in Phase 5), clipboard, tray, autostart, latency UI (done in Phase 6).

**Explicitly out of scope:** IME/layout translation, file drag-and-drop between computers, secure desktop / lock screen / Ctrl+Alt+Del injection, internet (non-LAN) connections, IPv6 (MVP is IPv4 only). The one planned internet connection is outgoing HTTPS to GitHub for update checks (Phases 7–8), which can be turned off; input sharing stays LAN only.

**Non-functional targets:**

| Target | Value |
|---|---|
| Added input latency (wired LAN) | < 5 ms |
| Idle CPU | ~0% |
| CPU while forwarding | < 2% of one core |
| Memory | < 100 MB working set |
| Hook callback duration | < 1 ms, never blocks |

---

## 2. Architecture

### 2.1 Topology

A star topology. The **server** has the physical devices, runs the hooks, owns the layout, and makes every switching decision. **Clients** only listen, inject input, and report their screen geometry. Clients never install input hooks, so a feedback loop on a client is structurally impossible.

```
            ┌──────────────── Server (Computer A) ────────────────┐
 physical   │ InputCapture ──► ScreenManager ──► ConnectionManager │══ TLS/TCP ══╗
 mouse/kbd ─►  (LL hooks)      (edges, virtual    (framing, heart- │             ║
            │                   cursor, mapping)   beat, reconnect)│             ║
            └──────────────────────────────────────────────────────┘             ║
                                                                                 ║
            ┌──────────────── Client (Computer B) ────────────────┐              ║
            │ ConnectionManager ──► InputInjector (SendInput)      │◄════════════╝
            │        ▲                                            │
            │        └── ScreenInfo (monitor rects) ──► server     │
            └──────────────────────────────────────────────────────┘
```

The role (server or client) is chosen in the UI and stored in config. The **client connects to the server**: the server listens and the client owns reconnection. This keeps the server simple.

### 2.2 Components (plain classes)

| Class | Responsibility | Runs on |
|---|---|---|
| `InputCapture` | Installs `WH_MOUSE_LL` / `WH_KEYBOARD_LL`. Decides to suppress or pass through via a mode flag. Turns raw events into `InputEvent` and enqueues them. Detects the emergency hotkey. | Dedicated hook thread with a message loop |
| `InputInjector` | Turns received messages into `SendInput`. Tracks pressed keys and buttons, and releases them all on `Leave` or disconnect. | Connection read loop |
| `ScreenManager` | Monitor enumeration, layout links, edge detection with a dwell timer, coordinate mapping, and the server's **virtual cursor** on the active client. Pure logic, unit tested. | Called from the hook thread (cheap, no I/O) |
| `ConnectionManager` | TCP listener or connector, `SslStream`, framing, handshake, pairing, heartbeat, reconnect with backoff, send queue with mouse-move coalescing. | async I/O |
| `DeviceDiscovery` | UDP broadcast announce and listen (Phase 5). | async I/O |
| `ConfigurationManager` | Loads and saves `config.json`. Owns the device ID and paired devices. | any |
| `CertificateStore` (small helper) | Creates and loads the device's self-signed certificate. Computes fingerprints and the pairing code. | any |
| `Log` (small static helper) | Rolling file log. | any |

### 2.3 Threading Model

```
Hook thread  ──(cheap state machine, decides suppress)──► Channel<Message> ──► Send loop (async) ──► SslStream
                                                                                     ▲
                                                               coalesce MouseMove ───┘

Read loop (async) ──► validate ──► InputInjector.SendInput   (client)
                  └──► Pong / ScreenInfo / state            (server)

UI thread (WPF Dispatcher) ◄── status events (marshalled via Dispatcher.InvokeAsync)
```

Rules:
- The hook callback reads `volatile` mode state and runs `ScreenManager` math. It only *writes* to an unbounded `Channel` (`TryWrite`). There is no network, logging, locking, or UI work in the callback.
- The send loop drains everything available. When several `MouseMove` messages are queued, only the last is sent. This is safe because positions are absolute.
- One connection = one read loop and one send loop.

### 2.4 Mouse Model (why coordinates alone aren't enough)

When control is on a client:
1. The server **parks** its real cursor at the centre of its primary monitor (`SetCursorPos`) and suppresses all mouse events (the hook returns `1`).
2. Each suppressed move gives `pt` (the position the cursor *would* move to, after the server's pointer acceleration). `delta = pt - cursor`, where `cursor` is the real cursor position (`GetCursorPos`). That is normally the park point, but a display change or another app can move the parked cursor, and a delta from a stale park point would push the virtual cursor further on every event.
3. The server applies `delta` to a **virtual cursor** in the client's pixel space, clamped to the client's monitors (from `ScreenInfo`). A move that lands in a gap of a non-rectangular layout stops at the edge of the current monitor, like the real Windows cursor.
4. The server sends the **absolute** virtual-cursor position. The client injects it with `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` (normalized 0–65535).
5. Because the server knows exactly where the virtual cursor is, it detects the **return edge itself**. The client never decides when to switch.

Edge switching (both directions) works on the *requested* position: the low-level hook's `pt` is not clamped to the screen (verified: pushing right at x=1919 reports `pt.X=1973` while the cursor stays at 1919), and on the client side the requested position is `virtual cursor + delta` before clamping. A position past a switch edge is a **push**; a position on the edge pixel is just "on the edge" (e.g. using a scrollbar) and never switches. The push must last the dwell time without a gap over 100 ms.

After a switch moves the real cursor (park on Enter, restore on Leave), the next move event may have been computed from the old position while it waited for the hook thread. It is dropped if its timestamp is not newer than the switch.

Benefits: no drift, acceleration is applied once (on the server), the client feels identical to local use, and switching logic lives in one place.

### 2.5 Keyboard Model

- Forward `vkCode`, `scanCode`, and the extended flag. The client injects with `KEYEVENTF_SCANCODE` (plus `KEYEVENTF_EXTENDEDKEY` when needed), and falls back to the virtual-key code when the scan code is 0.
- **Key routing table** on the server: a key-up always goes to the machine that received the matching key-down, even if control switched in between. This prevents stuck keys on either side.
- **Modifiers alone:** the hotkey's arrow/Esc is swallowed, so Ctrl/Alt/Shift look pressed and released alone (Alt menu, input-language switch). An unassigned key (VK 0xE8) is tapped wherever the modifiers went to cancel that.
- The server suppresses Win, Alt+Tab, Ctrl+Esc, and similar keys while remote, so they act on the client. Ctrl+Alt+Del and Win+L cannot be intercepted (see §4).

---

## 3. Communication Protocol

### 3.1 Transport

- TCP, default port **24850** (configurable). IPv4. `NoDelay = true`.
- TLS 1.3 (1.2 minimum) via `SslStream`, **mutual**: the server requires a client certificate.
- The TLS layer accepts any certificate. The **pin check happens right after the handshake**, before any message other than `Hello`/`PairConfirm` is accepted.
- Fingerprint = SHA-256 of the certificate's DER bytes (not the SHA-1 `Thumbprint` property).
- Reject connections from non-private source addresses (10/8, 172.16/12, 192.168/16, 169.254/16, 127/8).

### 3.2 Framing

```
┌────────────┬──────────┬───────────────────┐
│ length u32 │ type u8  │ payload (length-1) │   little-endian
└────────────┴──────────┴───────────────────┘
```

- `length` covers type + payload. Max 64 KB for every type (since v4: large clipboard items travel in pieces).
- Encode and decode with `BinaryPrimitives`. The reader checks the length first, so one fixed 64 KB buffer per connection is enough.

### 3.3 Messages (protocol version 4)

Version 2 (Phase 5) added `RejectReason.Disconnected` (6): the server user disconnected this client; the client keeps retrying (with backoff) until the server allows it again. Version 3 (Phase 6) added `Clipboard` (0x40). Version 4 (Phase 11) added `SessionLock` (0x12), the lock-key byte in `Enter`, and made `Clipboard` a piece of a transfer (text or PNG).

| Type | Name | Direction | Payload | Valid in state |
|---|---|---|---|---|
| 0x01 | Hello | both | version u16, deviceId Guid(16), role u8, peerPinned u8, nameLen u8, name UTF-8 (≤ 64 B) | Handshake |
| 0x02 | Reject | both | reason u8 (Version, NotPaired, Role, PairingCancelled, Busy, Disconnected) then close | any |
| 0x03 | PairConfirm | both | none | Pairing |
| 0x04 | Ping | both | timestamp i64 | Pairing, Ready |
| 0x05 | Pong | both | echoed timestamp i64 | Pairing, Ready |
| 0x06 | ScreenInfo | client→server | count u8 (1–16), then x, y, w, h i32 per monitor | Ready |
| 0x10 | Enter | server→client | x, y i32 (client pixels), locks u8 (bit0 Caps Lock on, bit1 Num Lock on, bit4 set Caps Lock, bit5 set Num Lock; a state bit without its set bit is invalid) | Ready |
| 0x11 | Leave | server→client | none | Ready |
| 0x12 | SessionLock | server→client | none: the server's session locked | Ready |
| 0x20 | MouseMove | server→client | x, y i32 (absolute, client pixels) | Ready |
| 0x21 | MouseButton | server→client | button u8 (1 L, 2 R, 3 M, 4 X1, 5 X2), down u8 | Ready |
| 0x22 | MouseWheel | server→client | delta i16, horizontal u8 | Ready |
| 0x30 | Key | server→client | vk u16, scan u16, flags u8 (bit0 up, bit1 extended) | Ready |
| ~~0x31~~ | ~~ReleaseAll~~ | | Not needed: Leave releases everything | |
| 0x40 | Clipboard | both | format u8 (1 text UTF-8, 2 PNG), transfer ID u32, total length i32 (text ≤ 1 MB, PNG ≤ 8 MB), offset i32, data (1 B–60 KB, within the total) | Ready |

### 3.4 Connection State Machine

```
TCP connect ─► TLS handshake (10 s) ─► client sends Hello ─► server validates (5 s timeout)
                                   │
          version mismatch / role conflict ──► Reject, close
          blocked by Disconnect ──────────────► Reject(Disconnected), close (client retries)
          second pairing / over 8 clients ───► Reject(Busy), close   (same device: replaces old connection)
                                   │
          both pinned ────────────────────────► server sends Hello ─► Ready
          otherwise, server in pairing window ► server sends Hello ─► Pairing ─► both PairConfirm ─► pin + save ─► Ready
          otherwise ──────────────────────────► Reject(NotPaired), close
```

The server only answers with Hello once it has accepted the client, so the client never shows a pairing code for a connection that is about to be rejected. "Both pinned" = this side pins the peer's certificate **and** the peer's Hello says `peerPinned=1`. Both sides compute it the same way.

- **Pairing code:** `SHA-256(sort(fpServer, fpClient))` → first 4 bytes mod 1,000,000 → 6 digits, shown on both screens.
- The server's pairing window opens only when the user clicks **"Pair new device"** and closes after 2 minutes. Unknown devices can't trigger prompts otherwise.
- **Validation:** an unknown type, an oversize frame, a payload length that doesn't match the type, an out-of-range enum, a message in the wrong state, or an input message from a client all **close the connection** and are logged.
- **Heartbeat:** a Ping every 1 s, from the end of the handshake (so also during pairing). 3 s with no traffic means the connection is dead. Round-trip time feeds the latency indicator.
- **Reconnect** (client): backoff of 1 s, 2 s, 5 s, then 10 s repeating, to the last known server address. No retry after NotPaired, Version, Role, or a cancelled pairing, because retrying can't fix those.
- **Graceful close:** flush the last message (e.g. Reject), half-close the socket, and drain incoming data until the peer closes (1 s limit). Closing a socket with unread data makes Windows send a TCP reset, which can discard the Reject before the peer reads it.

---

## 4. Windows API Limitations

| Limitation | Impact | Handling |
|---|---|---|
| **Hook timeout** (`LowLevelHooksTimeout`, ~1 s). Windows 7+ silently removes slow hooks. | All capture stops with no error. | Callback does no I/O (see §2.3). Optional watchdog: if no hook events while the mouse moves, reinstall. |
| **UIPI on the server:** non-elevated LL hooks may not receive input while an elevated window has focus. | Capture pauses over admin windows. | Documented limitation. Optional "Run as administrator". |
| **UIPI on the client:** `SendInput` into elevated windows is silently dropped (the return value doesn't show it). | Can't type into admin apps on the client. | Documented. Optional "Run as administrator" on the client. |
| **Secure desktop** (UAC prompt, lock screen, Ctrl+Alt+Del). Hooks and `SendInput` don't operate there. | No control on those screens. | By design. On a session lock (`SystemEvents.SessionSwitch`) or any input-desktop switch (`EVENT_SYSTEM_DESKTOPSWITCH` WinEvent on the hook thread), the server forces local mode, so the client releases everything on `Leave`. On a desktop switch the hook also drops its key routing and modifier state and re-reads the real key state: releases made on the secure screen never reach it, and stale Ctrl/Alt would fire hotkeys later. |
| **Ctrl+Alt+Del and Win+L** can't be blocked by hooks. | Pressed while remote, they act on the **server**. | Documented. Win+L locks the server, which triggers the session-lock handling above. |
| **`MOUSEEVENTF_ABSOLUTE` normalization** rounds to 0–65535. | Off-by-one pixel, cursor can't reach the last pixel or edge. | Correct rounding formula. Unit-tested. Clamp inside bounds. |
| **DPI virtualization:** without Per-Monitor V2, coordinates are scaled. | Wrong edges and mapping. | PMv2 in `app.manifest`. All geometry in physical pixels. |
| **SChannel + ephemeral keys:** `SslStream` on Windows fails with an in-memory-only private key. | TLS handshake error. | Export to PFX and always load from it (`UserKeySet`, not `EphemeralKeySet`). Avoid `PersistKeySet`, which leaves a key file in the profile on every load. |
| **Session 0:** services can't hook or inject desktop input. | | Normal desktop app only (spec §2). |
| **SetCursorPos** while parking may produce a synthetic move. | A fake delta. | After a warp (park or restore), drop the first move if its timestamp isn't newer than the warp (§2.4). A synthetic move to the park point gives a zero delta anyway. |
| **Pinned cursor visible on server** while remote. | Cosmetic. The cursor sits at the centre of the server's screen. | Accept for MVP. Revisit later (polish). |

---

## 5. Project Structure

```
Edgehop.slnx
Edgehop/                             WPF app, net11.0-windows
  App.xaml(.cs)                      startup, single-instance, global exception log
  MainWindow.xaml(.cs)               one scrolling page: banners, status, screens, computers, add a computer, shortcuts, then the Settings section; snackbar for notices
  UI/AppTheme.cs                     light or dark as Windows' app mode says, and again when it changes: MaterialDesign base theme, primary and warning colours, dark title bars
  app.manifest                       PerMonitorV2, asInvoker
  Assets/
    Edgehop.ico                      app icon (exe, windows, shortcuts, setup): the tray picture in primary blue
    make-icon.ps1                    redraws Edgehop.ico from the same shapes as TrayIcon.CreateIcon
  Input/
    NativeMethods.cs                 P/Invoke (LibraryImport): hooks, SendInput, monitors, cursor
    InputCapture.cs
    InputInjector.cs
    ForegroundWatch.cs               server: no edge switching with a game or full-screen program in front (Phase 10)
    InputEvent.cs                    small structs / enums
  Network/
    ConnectionManager.cs             listener/connector, reconnect, connection list
    PeerConnection.cs                one TLS connection: handshake, read/send loops, heartbeat
    Protocol.cs                      message types, encode/decode, validation
    DeviceDiscovery.cs               UDP announce / listen, discovered server list
    FirewallCheck.cs                 Windows Firewall check and the elevated Fix (Phase 9)
    WakeOnLan.cs                     MAC address learning and the magic packet (Phase 10)
  Security/
    CertificateStore.cs              self-signed cert, fingerprint, pairing code
  Screens/
    ScreenManager.cs                 edges, dwell, mapping, virtual cursor
    ScreenLayout.cs                  layout links, edge routing, editor geometry (derive, snap, arrange)
    MonitorInfo.cs
  Config/
    ConfigurationManager.cs
    AppConfig.cs                     JSON model
    Autostart.cs                     HKCU Run key
    AppPaths.cs                      data and log folders, move from the former name
  Logging/
    Log.cs
  UI/                                LayoutWindow (screen arrangement editor), TrayIcon, ClipboardSync, SwitchOverlay (Phase 9), SpeedWindow (Phase 10)
  Update/                            update check (Phase 7) and one-click install (Phase 8)
    UpdateChecker.cs                 pure: release JSON, versions, release files, checksums, signature, install folder check
    Updater.cs                       schedule, HTTP, offer and skip, download and verify
    UpdateKey.cs                     public key for update signatures
Edgehop.Tests/                       xUnit, net11.0-windows, references Edgehop
  ProtocolTests.cs
  ScreenManagerTests.cs
  CertificateStoreTests.cs
installer/
  build.ps1                          publish + Inno Setup → dist\Edgehop-Setup-<version>.exe
  Edgehop.iss                        Inno Setup script
  release.ps1                        build + zip + SHA256SUMS.txt + signature → dist\
  update-signing.cs                  .NET file-based program: creates the signing key once, signs SHA256SUMS.txt
```

**Data locations**
- Config: `%AppData%\Edgehop\config.json` (deviceId, displayName, role, port, paired devices `{id, name, certSha256, lastAddress, screenWidth, screenHeight}`, layout links `{from, edge, to, offset}`, switch delay and corner size, update check on/off, skipped update version, last run version).
- Certificate: `%AppData%\Edgehop\device.pfx`. Its random password is protected with DPAPI (`ProtectedData`, CurrentUser).
- Logs: `%LocalAppData%\Edgehop\logs\yyyyMMdd.log`, 7 days kept.
- Updates: the downloaded setup in `%LocalAppData%\Edgehop\updates\`, emptied before each download and at start; the silent setup's log (`Edgehop-Setup-<version>.log`) in the logs folder.
- Former name: the app was called DeviceShare. On first start Edgehop moves `%AppData%\DeviceShare` and `%LocalAppData%\DeviceShare` to the new names (pairings survive) and replaces a `DeviceShare` Run value with its own. If the settings can't be moved (a file is open), that run uses the old folder and the next start tries again. It refuses to start while DeviceShare still runs (its single-instance mutex exists). The certificate password's DPAPI entropy stays `DeviceShare.device.pfx`, and the discovery magic stays `DSHR` (wire format); both are invisible to users.

**Installer:** `installer\build.ps1` publishes a self-contained single-file win-x64 release (no .NET needed on the target; the WPF native DLLs sit next to the exe instead of unpacking to `%TEMP%`, and so do WPF's two C++/CLI assemblies, `DirectWriteForwarder.dll` and `System.Printing.dll`, which can't be loaded from inside the bundle: `Edgehop.csproj` excludes them from it) and compiles `installer\Edgehop.iss` with Inno Setup 6 into `dist\Edgehop-Setup-<version>.exe`. The version comes from `<Version>` in `Edgehop.csproj` (or `-Version`). It is a per-user install without admin rights, to `%LocalAppData%\Programs\Edgehop`, with a Start menu shortcut and an uninstaller in Settings > Apps. Setup and uninstall refuse to run while the app (or DeviceShare) runs, through `AppMutex`. Uninstall removes the `Edgehop` Run value and keeps `%AppData%\Edgehop`, so a reinstall keeps the pairings. Not handled: firewall rules (a per-user install can't add them, so Windows still prompts on the server's first run), code signing (unsigned setup files get a SmartScreen warning). A silent install (`/VERYSILENT`, used by the updater, Phase 8) starts the app again in the tray afterwards. `installer\release.ps1` builds all release files, signed (Phase 8). About 53 MB to download and 180 MB installed, because the .NET runtime is included.

**Dependencies:** the BCL plus one UI package, MaterialDesignThemes (MaterialDesignInXamlToolkit, MIT, which brings MaterialDesignColors and Microsoft.Xaml.Behaviors.Wpf). It gives the windows a Material Design 2 look: the theme is set in `App.xaml` (light, Material UI's default palette), with cards, Material buttons, text fields and icons, and Roboto embedded in the package. Nothing outside the UI uses it. xUnit for tests.

---

## 6. Technical Risks

| # | Risk | Likelihood | Mitigation |
|---|---|---|---|
| R1 | **Edge detection:** when the cursor is pinned at the screen edge, `pt` may be clamped, so the push direction is unclear. | ~~High~~ Resolved | Prototyped in Phase 4: `pt` is **not** clamped (it lies past the edge while pushing), so a push is "`pt` beyond a switch edge". Confirm with real hardware in the Phase 4 two-PC test. |
| R2 | **Multi-monitor edges:** an edge between two local monitors must not switch. Non-rectangular layouts. | Medium | An edge counts only when no local monitor contains the neighbouring pixel. Table-driven tests with real layouts. |
| R3 | **Stuck keys/buttons** across switch, disconnect, lock, or crash. | High | Key routing table, client releases everything on Leave/disconnect (the server leaves on lock and on a secure-desktop switch), client releases on its own when the heartbeat times out, no switching while a button is held. |
| R4 | **Hook removed** due to a slow callback or GC'd delegate. | Medium | Delegate held in a static field. No I/O in the callback. Watchdog/reinstall. Log hook (re)installs. |
| R5 | **Losing control** (input suppressed, client unreachable). | Medium | Emergency hotkey from Phase 2. Disconnect forces local mode. Heartbeat timeout forces local mode. |
| R6 | **Injection blocked silently** by UIPI. | Certain (in some cases) | Document. Optional elevation. Log the foreground window's integrity level when injection seems ineffective (diagnostics only). |
| R7 | **Latency spikes** from Nagle, GC, or a queue backlog. | Low | `NoDelay`, move coalescing, struct messages, pooled buffers, `GCSettings.LatencyMode = SustainedLowLatency` if needed. |
| R8 | **Pairing-code collision** (a MITM grinding certificates to match 6 digits). | Low on a LAN | Accept for v1. Possible upgrade: a commitment-based code (as in Bluetooth numeric comparison). |
| R9 | **Client-local mouse** moved while controlled leaves the server's virtual cursor out of sync. | Medium | The next server move snaps it back (absolute positioning). Documented. |
| R10 | **Firewall** blocks incoming connections on the server. | High on first run | Document the prompt. Show the listening port and addresses in the UI. Clear error on the client. |
| R11 | **Malicious update:** someone who can publish a release (or alter a download) gets code run on every PC. | Low | Phase 8 installs only a setup whose hash is in a `SHA256SUMS.txt` signed with an offline key whose public half is compiled in. Never downgrade. |
| R12 | **Broken release spread by the updater:** a release that crashes on start can't update itself (as 1.0.0 would have). | Medium | Release checklist: pre-release first, install on a PC that never ran Edgehop, update one PC through the updater, then mark as latest. |
| R13 | **Update interrupts a session:** restarting the server takes control from every client. | Medium | Never install without a click; the server's confirmation says so; the normal exit releases all input first. |

---

## 7. Roadmap

| Phase | Goal | Exit criteria (summary) |
|---|---|---|
| 0 | Skeleton | App and tests build. Config, log, and certificate created on first run. |
| 1 | Secure connectivity | Two PCs pair, connect over TLS, show status, reconnect. |
| 2 | Mouse sharing | Hotkey toggles control. Mouse moves, clicks, and scrolls on the client. Emergency hotkey works. |
| 3 | Keyboard sharing | Typing and shortcuts work. No stuck keys on any switch or disconnect. |
| 4 | Edge switching | **MVP:** the right edge goes to the client and the left edge returns, with mapping, dwell, and corners. |
| 5 | Device management | Discovery, 3+ computers, drag-and-drop layout, pair/unpair, remembered devices. |
| 6 | Extras | Clipboard, disable hotkey, latency, autostart, tray, robust reconnect. |
| 7 | Update check | A newer GitHub release is announced in the window and tray; skip and opt-out work. |
| 8 | One-click update | A signed release installs silently and Edgehop restarts; unsigned or changed files are refused. |
| 9 | Setup and switching aids | A missing firewall rule is reported and fixed with one UAC prompt; Ctrl+Alt+Shift+1…8 jumps to a client; a label shows where control went. |
| 10 | Input comfort | Games don't switch by accident; pointer and scroll speed per client; offline computers can be woken. |
| 11 | Protocol v4 | Clients can lock with the server; clipboard images sync without stalling input; Caps Lock and Num Lock match after every switch. |
| 12 | Screen positions | Every monitor is drawn in the layout editor, the position along a side is saved, and crossing is one-to-one. |
| 13 | Tray switching and diagnostics | The tray menu switches to any client; one button copies a support report. |
| 14 | Connection and switching comfort | A client follows its server to a new address; volume and media keys can stay on the server; edges can switch only with a key held or a double push. |

Each phase ends with: build passes, unit tests pass, the manual two-PC checklist passes, a summary of what was implemented and its limitations, then **wait for confirmation**.

---

## 8. Phases in Detail

### Phase 0: Skeleton

Tasks:
- [x] `app.manifest` with PerMonitorV2. Single-instance guard (named mutex).
- [x] `Log` static helper. Global exception handlers (`DispatcherUnhandledException`, `AppDomain`, `TaskScheduler`) log to file.
- [x] `ConfigurationManager` + `AppConfig`: generate deviceId on first run, default displayName = hostname, default port 24850.
- [x] `CertificateStore`: create an ECDSA P-256 self-signed certificate (10-year validity), persist as PFX with a DPAPI-protected password, load it on start, expose the SHA-256 fingerprint.
- [x] `Edgehop.Tests` project added to the solution.

Exit: `dotnet build` and `dotnet test` succeed. First run creates config, certificate, and log. Second run reuses them.

### Phase 1: Basic Connectivity (secure)

Tasks:
- [x] `Protocol`: frame encode/decode, Hello/Reject/PairConfirm/Ping/Pong, validation rules.
- [x] `PeerConnection`: TLS (mutual) → Hello → state machine (§3.4), read loop, send loop over a `Channel`, heartbeat, timeouts.
- [x] `ConnectionManager` (server): `TcpListener`, private-address check, one active client for now (`Reject(Busy)` for others), pairing window.
- [x] `ConnectionManager` (client): connect by IP:port, reconnect with backoff, remembers the last address.
- [x] Pairing: compute the code, show the pairing panel on both sides, both confirm, store `{id, name, certSha256}`.
- [x] UI (MainWindow):
  - This computer: name, short device ID, short fingerprint, role selector (Server / Client).
  - Server: listening port and local IPv4 addresses, "Pair new device" button, connected-client status.
  - Client: IP:port box, Connect/Disconnect, status (Disconnected / Connecting / Pairing / Connected / Reconnecting in N s).
- [x] Unit tests: frame round-trip for every message, oversize/truncated/unknown frames rejected, pairing code is deterministic and order-independent.
- [x] Loopback integration tests (real TCP + TLS on 127.0.0.1, no firewall prompt): unpaired client rejected, pair then reconnect after restart, cancelled pairing, client reconnects after server restart.

Two-PC test checklist:
1. PC-A Server, PC-B Client. Allow the firewall prompt on PC-A.
2. PC-B: enter PC-A's IP → Connect. It's rejected (NotPaired) with a clear message.
3. PC-A: "Pair new device". PC-B: Connect. Both show the **same** 6-digit code → confirm on both → Connected.
4. Restart both apps → they reconnect automatically **without** pairing.
5. Unplug PC-A's network cable for 10 s → PC-B shows Reconnecting → plug back in → Connected within about 10 s.
6. Close the app on PC-A, delete `%AppData%\Edgehop\config.json`, start it again (it defaults to Server) → PC-B is rejected and asked to pair again.
7. Check the log files on both PCs for the handshake and pairing entries.

### Phase 2: Mouse Sharing

Tasks:
- [x] `NativeMethods` (`LibraryImport`): hooks, message loop, `SendInput`, cursor, `GetAsyncKeyState`, monitor enumeration. Hook callbacks are `[UnmanagedCallersOnly]` function pointers, so there is no delegate for the GC to collect.
- [x] `InputCapture`: hook thread with a message loop, mode `Local` / `Remote`, ignores injected events. Hook callbacks only do math and a non-blocking enqueue. Switching (`SetCursorPos`, logging, events) is posted to the hook thread's own message loop (`WM_APP+n`), and other threads (disconnect, session lock) use the same route, so all mode state belongs to one thread.
- [x] Client sends `ScreenInfo` (primary monitor first) on connect and on display changes (`SystemEvents.DisplaySettingsChanged`).
- [x] `ScreenManager`: monitor queries, `Clamp`, `ToAbsolute`, and `VirtualCursor`. A move that lands on no monitor stops at the edge of the current monitor (like Windows) instead of jumping across a gap.
- [x] Park/delta logic (§2.4). A synthetic move to the park point gives a zero delta and is ignored, so no extra filter was needed.
- [x] Messages: Enter, Leave, MouseMove, MouseButton, MouseWheel (vertical and horizontal). Send-loop move coalescing (consecutive moves → latest only, order with other messages kept).
- [x] `InputInjector` (client): absolute move with `ceil(p·65536/size)` normalization, buttons, wheel, `dwExtraInfo` marker. Tracks held buttons and releases them on Leave, disconnect, heartbeat timeout and exit.
- [x] **Temporary dev switch:** Ctrl+Alt+Shift+→ / ← (entry at the centre of the client's primary monitor). Edges arrive in Phase 4.
- [x] **Emergency hotkey** Ctrl+Alt+Shift+Esc, detected in the keyboard hook: forces Local and sends Leave (the client releases held buttons). Hotkey key presses and releases are suppressed.
- [x] No switching while a mouse button is held (emergency excepted). Disconnect while Remote forces Local. Session lock forces Local (brought forward from Phase 3).
- [x] Unit tests: normalization lands on every pixel (truncating or rounding), clamping incl. non-rectangular layouts, Win32 struct sizes, new message validation. Loopback: client reports screens, input arrives in order, moves coalesce with the latest winning, disconnect event.

Two-PC test checklist:
1. Connected. Press the dev switch → PC-A's cursor parks, PC-B's cursor moves smoothly with the physical mouse.
2. Left, right, and middle click and drag a window on PC-B. Scroll vertically and horizontally in a browser.
3. The cursor reaches every edge and corner of PC-B, on each monitor if PC-B has several.
4. Press the dev switch back → the cursor is local on PC-A.
5. Hold the left button on PC-B, pull PC-B's network cable → the button is released on PC-B within 3 s, and PC-A is back in local mode.
6. Emergency hotkey while remote → instantly local.
7. Task Manager: CPU < 2% while moving the mouse continuously on both PCs.

### Phase 3: Keyboard Sharing

Tasks:
- [x] Keyboard hook: full capture. Suppress while Remote. Pass through while Local.
- [x] `Key` message: vk + scan + extended flag. Client injects with `KEYEVENTF_SCANCODE` and falls back to the VK when the scan code is 0, and always for Pause (its scan code 0x45 would otherwise toggle NumLock).
- [x] Key routing table (`KeyRouter`): a key-up and auto-repeat go where the key-down went. When control leaves, keys still held for the client are swallowed on release (the client already released them).
- [x] `InputInjector` tracks held keys and releases them (reverse order) on Leave, disconnect, heartbeat timeout and exit. A separate `ReleaseAll` message wasn't needed: Leave does the same job.
- [x] Session lock forces Local (done in Phase 2).
- [x] Special keys: extended keys via the extended flag, Pause via VK, AltGr's fake LCtrl (scan | 0x200) not forwarded (the client's layout adds its own).
- [x] Hotkeys keep working while remote: modifiers are tracked from the hook itself, because suppressed keys never reach `GetAsyncKeyState`.
- [x] Mask key (unassigned VK 0xE8) tapped where the modifiers went whenever a hotkey is used, and on the client before releasing held modifiers, so Ctrl/Alt/Shift released "alone" don't open the Alt menu or switch the input language.
- [x] Unit tests: key routing table, key flag encoding and validation, scan code vs VK choice. Loopback: key messages arrive in order with mouse messages.

Two-PC test checklist:
1. Remote: type in Notepad on PC-B, including Shift symbols and Caps Lock.
2. Shortcuts on PC-B: Ctrl+C/V, Ctrl+Shift+Esc, Alt+Tab, Win+E, Win+R, Win+D. They act on PC-B, **not** PC-A.
3. Hold Shift, switch back to local, release Shift → neither PC has a stuck Shift (test typing on both).
4. Hold Ctrl+A on PC-B, pull the cable → Ctrl is released on PC-B within 3 s.
5. Different layouts: set PC-B to another layout (e.g. French AZERTY) → the keys produce PC-B's layout characters.
6. Win+L while remote → PC-A locks (expected). On unlock, PC-A is local and PC-B has no stuck Win key.
7. Use the hotkeys repeatedly on both sides → no Alt menu pops up and the input language doesn't change.

### Phase 4: Seamless Screen Switching (MVP complete)

Tasks:
- [x] Layout model: with one client, a single `ClientEdge` setting (Left / Right / Top / Bottom of the server) in `config.json`. MVP UI: "The other computer is to the right / to the left / above / below". The link list arrives with multiple clients in Phase 5.
- [x] `ScreenManager.GetEdgeContact`: a monitor side is a switch edge only where no other monitor of the same computer lies beyond it (handles side-by-side, stacked and offset layouts).
- [x] `EdgeDwell`: push for `SwitchDelayMs` (default 150) with no gap over 100 ms; `CornerSize` (default 10 px) dead zones at each end of a monitor side; no switching with a button held (local buttons tracked by the hook, remote ones as before). Both settings live in `config.json` (no UI yet).
- [x] `ScreenManager.MapAcrossEdge`: proportional mapping between the two computers' bounding boxes, both directions, clamped onto a monitor. The return lands one pixel inside the server's edge. *Replaced in Phase 12 by a one-to-one mapping at the position set in the editor.*
- [x] Return detection on the virtual cursor at the client's opposite edge (same dwell and corner rules).
- [x] Hotkeys kept as a normal feature (they're handy and cost nothing): Ctrl+Alt+Shift+→ / ← still switch, entering at the centre of the client's primary monitor.
- [x] Stale-move guard after each switch (see §2.4).
- [x] Unit tests: edge detection (single, side by side, stacked, offset), corners, dwell timing (flick, along the edge, gaps, wraparound), mapping 1920×1080 ↔ 2560×1440 ↔ 4K and a 150% DPI screen, settings repair.

Two-PC test checklist (the spec §10 MVP):
1. Client set to the Right. Push the cursor against PC-A's right edge → after a brief dwell it appears on PC-B's left edge at the proportional height.
2. Click, scroll, and type on PC-B.
3. Push to PC-B's left edge → back on PC-A at the proportional height.
4. Quickly flick across the edge → no switch until the dwell is met. Corners never switch.
5. Drag a window to the right edge of PC-A while holding the button → no switch.
6. If PC-A has two monitors: moving between PC-A's own monitors never switches.
7. Repeat with the client on Left, Top, and Bottom.
8. Disconnect either PC at any point → no stuck keys or buttons, and PC-A ends in local mode.
9. Emergency hotkey always returns control to PC-A.
10. On PC-A, move along the edge (e.g. drag a scrollbar at the right edge of a maximized window, without pressing) → no switch.

### Phase 5: Device Management

Tasks:
- [x] `DeviceDiscovery`: the server announces `{deviceId, name, port}` on UDP 24851 every 2 s, to each network's directed broadcast address and 255.255.255.255. Datagram: magic `DSHR` (u32 LE), format version 1, device ID (16), port (u16), name length (u8), UTF-8 name. Clients list servers heard in the last 6 s. Discovery only fills in an address: connecting still needs TLS and pairing.
- [x] Multiple clients on the server, up to 8 (`MaxClients`). One pairing at a time: a second unpaired device gets `Reject(Busy)`. The hook reads a lock-free snapshot of ready connections. The virtual cursor moves between clients directly (B → C); Ctrl+Alt+Shift+→ cycles through the reachable clients.
- [x] Layout links between any devices, `LayoutLink(From, Edge, To)`, stored in both directions in `config.json`. Validation: one computer per side, links must be symmetric. Invalid or dangling links are repaired on load. A newly paired client is placed automatically on the first free side (the server's sides first, then its neighbours', breadth-first). An offline neighbour is skipped: its edge doesn't switch.
- [x] Drag-and-drop screen arrangement editor (`UI/LayoutWindow`: rectangles scaled to each computer's resolution, only this computer and connected clients shown (an offline client keeps its saved links unless a shown screen takes the side it was on), snap to the nearest side, a drop onto another screen is undone), which produces the link list. Touching rectangles become links; validation runs live.
- [x] Device list. Server: paired clients (connected / disconnected by you / offline) with Disconnect/Reconnect and Unpair. Client: discovered and paired servers with Connect and Unpair. Unpair removes the pin and the layout links and closes the connection with `Reject(NotPaired)`. Disconnect is session-only: the server answers the client's retries with `Reject(Disconnected)` (protocol v2), which the client treats as non-fatal, until Reconnect or a server restart.
- [x] Unit tests: layout → links derivation, validation, placement, snapping, multi-client edge routing, discovery datagrams and expiry, loopback tests with two clients (routing, disconnect/reconnect, unpair on either side, busy pairing).

Decision: the Phase 4 `ClientEdge` setting is dropped, not migrated. An existing client is placed automatically (to the right) when it next connects; rearrange it in the editor if needed.

Two-PC (plus an optional third) checklist: discovery shows the server within 5 s, connect from discovery, arrange A | B with C below B and move A → B → C → B → A, unpair B and confirm B can't connect, restart and confirm the layout and pairings persist, Disconnect B and confirm it stays out until Reconnect.

### Phase 6: Additional Features

Tasks:
- [x] Clipboard text sync (opt-in, off by default, `ShareClipboard` per computer: text only flows between two computers that both have it on). `Clipboard` message 0x40 (protocol v3), sent on every clipboard change through `AddClipboardFormatListener` on a message-only window. Loop prevention: the last text synced in either direction is remembered, so writing received text is never sent back. Over 1 MB: not sent, the user is told once. Star topology: the server passes a client's text on to its other clients (only if the server has sharing on too). A reader checks the length against the type before reading the body, and a frame larger than 64 KB is only accepted once the connection is Ready (both pinned).
- [x] Global pause hotkey Ctrl+Alt+Shift+S, detected in the hook like the others. Pausing returns control here; while paused, edges and Ctrl+Alt+Shift+→ don't switch (← and Esc still return). Session-only. Shown in the window (button + text) and the tray (amber icon, menu item).
- [x] Latency indicator from Ping round-trip time (good < 5 ms, fair < 20 ms, poor ≥ 20 ms): text and dot colour in the status line and per connected computer.
- [x] Autostart: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` value `Edgehop` = `"<exe>" --tray`, toggled in Settings. The registry is the source of truth (Task Manager changes show up). A value pointing at a moved copy of the exe is repointed at startup.
- [x] System tray: WinForms `NotifyIcon` (the Windows Desktop runtime, no extra dependency; `WFO0003` is suppressed because WPF needs DPI awareness in the manifest). Icons are drawn at startup (grey idle, green connected, blue remote, amber paused). Close hides to the tray (a balloon says so the first time); Exit from the tray menu quits and releases everything. `--tray` starts hidden. Starting the exe again shows the running copy's window (named event) instead of an error.
- [x] Reconnect hardening: `NetworkChange.NetworkAddressChanged`/`NetworkAvailabilityChanged` and wake from sleep call `ConnectionManager.RetryNow`, which ends the client's backoff wait and resets it. Before sleep the server returns control (`LeaveReason.Suspended`) and the client releases injected input. The server's address list refreshes on network changes; discovery already recomputes broadcast addresses on every announcement.
- [x] Unit tests: clipboard framing and limits, clipboard filter (echo, repeats, non-text, failed writes, size), latency thresholds, autostart command, tray state; loopback tests for clipboard both ways, 1 MB with input behind it, relay skipping the sender, and `RetryNow`.

Checklist: clipboard copy both directions (only when enabled on both), the pause hotkey blocks switching, latency is shown, autostart after reboot, tray behaviour, sleep/resume either PC → reconnects with no stuck input.

### Automatic updates (Phases 7–8): design

Status: Phases 7 and 8 done. The signing key was created for 1.2.1, the first release with `UpdateKey.PublicKey` set: one-click install works from that version on, and 1.2.0 or older is updated by hand once (see Signing key). Phase 7 finds and announces new releases; Phase 8 installs them with one click.

**Why built in, not a framework.** Velopack/Squirrel would add a third-party dependency (ruled out in §5) and replace the Inno installer. ClickOnce doesn't suit a self-contained single-file app. The existing pieces already do most of the work: GitHub Releases host the files, and the setup installs per user, without admin rights, and can run silently. The updater uses only `HttpClient`, `System.Text.Json` and `System.Security.Cryptography`.

**Source.** `GET https://api.github.com/repos/sengsinthan/Edgehop/releases/latest`. That endpoint already leaves out drafts and pre-releases, so a release can be tested as a pre-release before anyone is offered it. Headers: `Accept: application/vnd.github+json` and `User-Agent: Edgehop/<version>` (GitHub requires a User-Agent; it carries nothing about the device or user). Timeout 15 s, response capped at 1 MB. Fields used: `tag_name`, `draft` and `prerelease` (both must be false); Phase 8 adds `assets[]` (`name`, `size`, `browser_download_url`). The release page link is built from the repository and the tag (`https://github.com/<repo>/releases/tag/<tag>`), not taken from the response, so only an HTTPS GitHub page is ever opened. The repository is a constant; the `EDGEHOP_UPDATE_REPO` environment variable (`owner/name`) overrides it for testing against a fork. That is safe because Phase 8 installs only files signed with the embedded key.

**Version.** The tag must look like `v1.2.3`; anything else is ignored. The current version is the assembly's informational version without the `+commit` suffix. Only a strictly higher version is offered (`System.Version` comparison), so the updater never downgrades.

**When.** First check 1 minute after start (startup stays fast, and an autostart at login has a network by then), then whenever 24 hours have passed since the last check (an hourly timer compares wall-clock time, so a PC that sleeps every night still checks daily), plus a "Check now" button in Settings. The button works even with automatic checks turned off, and clears "Skip this version" for the version it finds. Unattended checks fail quietly: a log line at Info, nothing shown. Only the button shows an error. 24 hours stays far below GitHub's 60 unauthenticated requests per hour per IP, even with many PCs behind one NAT address. `HttpClient` uses the system proxy. All of it runs on the thread pool with results posted to the UI dispatcher, and none of it touches the hook thread.

**Config** (`config.json`): `CheckForUpdates` (default true; Settings explains that it contacts GitHub), `SkippedUpdateVersion` ("Skip this version"), `LastRunVersion` (to say "Updated to 1.2.0" once after any upgrade, automatic or manual).

**Announcing (Phase 7).** A banner at the top of the main window: "Edgehop 1.2.0 is available · Open download page · Skip this version". The download page is the release page (notes and files). A tray balloon appears once per version per session (clicking it opens the window), and the tray menu gets "Edgehop 1.2.0 is available…", which also opens the window. Never installed without a click: if the server restarts mid-session, every client loses the mouse and keyboard.

**Installing (Phase 8).**
1. **Files.** The release must have `Edgehop-Setup-<version>.exe` (at most 200 MB), `SHA256SUMS.txt` (at most 64 KB) and `SHA256SUMS.txt.sig` (exactly 64 bytes), each listed once, with the setup's version equal to the tag. Their URLs are built from the repository, tag and these names (`https://github.com/<repo>/releases/download/<tag>/<name>`), never taken from the response. Install is also offered only when the signing key is compiled in and this copy runs from the folder the installer recorded (`InstallLocation` under `HKCU\...\Uninstall\{AppId}_is1`), so an unzipped copy or a development build never installs a second copy elsewhere. Otherwise the banner says why and offers only the download page (Phase 7 behaviour).
2. **Download.** The checksum list and its signature first, into memory, and the signature is checked before the large download. Then the setup to `%LocalAppData%\Edgehop\updates\` (emptied first) as `<name>.partial`, hashed while it streams, with progress and Cancel in the banner. The byte count must equal the asset's `size`, and 30 s without data ends the download. Only the GitHub API request sends `Accept: application/vnd.github+json`; downloads follow GitHub's redirect to its file host.
3. **Verify.** `SHA256SUMS.txt.sig` is an ECDSA P-256 signature (SHA-256, IEEE P1363 format) of `SHA256SUMS.txt`, checked against the public key compiled into the app (`Update/UpdateKey.cs`, SubjectPublicKeyInfo in Base64). Then the setup's SHA-256 must match its line in the signed file, looked up by exact file name. A checksum file from the same release on its own only catches damaged downloads: whoever can publish a release can publish matching checksums. Note that `HttpClient` downloads get no Mark of the Web, so SmartScreen never checks them; this signature is the only check (Defender still scans the file). A failed check deletes the file, logs a warning and shows "The update couldn't be verified … Nothing was installed." in the banner, next to the download page button. A verified setup is kept for the session: answering "No" at the confirmation and clicking Install again re-hashes it instead of downloading again.
4. **Confirm.** "Install Edgehop 1.2.0 now? Edgehop closes, installs the update and starts again in the notification area." On the server it adds "The other computers lose the mouse and keyboard until Edgehop is back, usually in under a minute."
5. **Hand over.** The app runs its normal exit (as tray Exit: control returns to the server, clients release held input, connections close, and the single-instance mutex is released). As the very last step of `OnExit`, after the mutex is gone, it starts the setup with `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART "/LOG=%LocalAppData%\Edgehop\logs\Edgehop-Setup-<version>.log"`. The order matters: setup checks `AppMutex` when it starts, and in silent mode "app is running" means Cancel. If setup does cancel (another copy still running), nothing changes, the setup log says why, and the next start offers the update again. If the setup can't even be started, the error is logged and Edgehop stays closed until it's started again.
6. **Restart.** `Edgehop.iss` has a second `[Run]` entry, `Parameters: "--tray"; Flags: nowait skipifnotsilent`, so a silent install starts the app again in the tray. The new version sees `LastRunVersion` differ and shows "Edgehop was updated to 1.2.0" in a balloon. If setup fails, Inno rolls the files back but the app isn't restarted until the next login (autostart) or a manual start. Accepted: it's rare and logged.

**Signing key.** Windows PowerShell 5.1 runs on .NET Framework, which can't import or export ECDSA keys in standard formats, so the key work is a .NET file-based program run by the scripts (not a project in the solution): `dotnet run --file installer\update-signing.cs -- new-key` creates the key pair once. It writes the private key as an encrypted PKCS#8 PEM (AES-256, PBKDF2-SHA256, 600,000 iterations, a password of at least 12 characters) to `%USERPROFILE%\.edgehop\update-signing.key` (or `--key`), and the public key into `UpdateKey.cs`. It refuses to replace an existing key without `--replace`. `-- sign <file>` writes `<file>.sig` and checks it against `UpdateKey.cs`, so a release the installed copies would reject is never produced. The password comes from `EDGEHOP_UPDATE_KEY_PASSWORD` or a prompt. `.gitignore` has `*.key` as a guard. `installer\release.ps1` builds a whole release into `dist\`: runs `build.ps1`, zips the publish folder without `*.pdb` into `Edgehop-<version>-win-x64.zip`, writes `SHA256SUMS.txt` (lowercase hash, two spaces, file name, LF), signs it, and prints the `gh release create --prerelease` command. Publishing stays manual. If the private key is lost or leaked there is no revocation: ship a release with a new public key, which every user installs by hand once.

**Mixed versions.** Each PC updates on its own, so versions differ for a while. Releases that keep the protocol version (most of them) work together. When a release bumps it, its notes say so. A client whose connection ends on a protocol mismatch (it sees the server's `Hello` version, or gets `Reject(Version)`; `ConnectionManager.VersionMismatch`) runs an update check at once if automatic checks are on: if a newer release exists the banner offers it and a notice says to install it and connect again, otherwise the notice says to update Edgehop on the server. No wire change is needed.

**Release checklist** (an auto-updater spreads a broken release to everyone, and a crashed app can't update itself): build with `installer\release.ps1`, publish as a pre-release, install the setup on a PC that has never run Edgehop and confirm the window opens, update one PC from the previous release through the updater, then mark it as the latest release.

**Not planned:** delta updates, silent background installs, update channels beyond GitHub's pre-release flag, the server pushing updates to clients, and code signing (§9). A winget manifest (`winget upgrade Edgehop`) needs no code and can be added independently.

### Phase 7: Update check and notification

Tasks:
- [x] `Update/UpdateChecker.cs` (pure, static): parse the release JSON, parse and compare versions, read the response with a size cap.
- [x] `Update/Updater.cs`: `HttpClient` request, the 1-minute and 24-hour schedule, "Check now", the `EDGEHOP_UPDATE_REPO` override. Raises an event with the newer release, if any.
- [x] Config: `CheckForUpdates`, `SkippedUpdateVersion`, `LastRunVersion` (with the "Updated to" balloon).
- [x] UI: main-window banner (Open download page, Skip this version), tray balloon and menu item, Settings toggle and "Check for updates" button, current version shown in Settings.
- [x] Unit tests: version parsing (tags, informational version with `+commit`) and comparison, release JSON (valid, missing fields, drafts and pre-releases, malformed, oversized), the repository override, skipped-version and "updated to" logic.

Checklist (two PCs, a test repository through `EDGEHOP_UPDATE_REPO`): a pre-release isn't offered; a newer release appears in the banner and the tray within about a minute on both PCs; Skip hides it until a newer one; with checking off, the log shows no requests; offline, nothing is shown, and the button shows an error; an equal or older release isn't offered.

### Phase 8: One-click install

Tasks:
- [x] `UpdateChecker`: pick the setup and checksum files from `assets[]` by name; parse `SHA256SUMS.txt` (LF and CRLF, case-insensitive hash, exact file names, duplicate names rejected), verify the ECDSA signature, match the setup's hash, the installed-copy check.
- [x] `Updater`: download with progress, Cancel and a stall timeout, size checks, verification, then the exit-and-hand-over sequence in `App.OnExit`.
- [x] `Update/UpdateKey.cs` (the public key, committed for 1.2.1); `installer\update-signing.cs` (new-key, sign); `installer\release.ps1` (build, zip, sums, signature); `.gitignore` `*.key`.
- [x] `Edgehop.iss`: the `skipifnotsilent` `[Run]` entry that restarts the app with `--tray`.
- [x] Client: an update check on a protocol mismatch and the matching notice.
- [x] Unit tests: release files, checksum parsing, signature verification with test key pairs (valid, changed sums, changed signature, other key, other curve, empty input), hash matching, the installed-copy check, the setup's command line, and that `UpdateKey` is unset or a valid P-256 key.

Checklist: install from the banner on the client while connected → the server shows it offline, it's back in the tray within a minute, reconnects, and Settings shows the new version; the same on the server → clients lose control and reconnect, with no stuck keys; a release with a wrong signature or changed checksums → refused, nothing runs, the file is deleted; a release without `.sig` → only Download is offered; a client on an older protocol against an updated server → "Update this computer to connect", and updating fixes it.

### Phases 9–11

Status: Phases 9 and 10 done (2026-12-03); Phase 11 done (2026-12-04). The reasons for each feature are in [feature-proposals.md](feature-proposals.md). Phases 9 and 10 change nothing on the wire, so mixed versions keep working. Phase 11 collects all three wire changes into a single bump to protocol version 4, because every bump makes PCs on the old version unable to connect until they update (Phases 7–8, Mixed versions). Same rules as before: one phase at a time, nothing in the hook callback beyond reading flags and cheap math, settings per computer in `config.json`, unit tests for the pure logic only.

### Phase 9: Setup and switching aids

Tasks:
- [x] **Firewall check** (`Network/FirewallCheck.cs`). Reads Windows Defender Firewall through the `HNetCfg.FwPolicy2` COM object (late-bound with `dynamic`: no reference or dependency, and reading needs no admin rights; this needs built-in COM, so the app must stay untrimmed and not AOT): `CurrentProfileTypes`, and per active profile `FirewallEnabled`, `BlockAllInboundTraffic` and `DefaultInboundAction`, then `LocalPolicyModifyState` and the rules. What must be let in: on the server, TCP on its port; on the client, UDP 24851 (it listens for discovery announcements). A pure function decides from a list of rule records, for **every** active profile (a PC can be on a domain network by cable and a public one by Wi-Fi at once): an enabled inbound rule for that profile, for this exe (path compared case-insensitively, since Windows stores rule paths in lower case, with environment variables expanded) or any program, with a matching protocol and local port (or any). Rules limited to a service, and Store-app rules (they have a `LocalUserOwner` or `LocalAppPackageId`; they name no program and often allow every port, but never apply to a desktop app) don't count. Remote address and interface limits aren't evaluated. An enabled inbound **block** rule wins over any allow rule; the Windows prompt creates one for this exe for each network type that wasn't ticked. Verdicts, worst first: `ManagedByPolicy` (group policy, and no local rule allows it: ask the administrator), `BlockAll` ("block all incoming connections" is on), `BlockedByRule` (a block rule for every program, named in the warning), `Blocked` (a block rule for this exe), `NotAllowed`, and `Allowed` or `Unknown` (COM failed, e.g. another firewall product: nothing is shown). Checked at start, on a role change, 2 s after network changes settle, and when the window is activated while the warning shows (making a network private changes no address). The warning in the main window names the network types ("Windows Firewall blocks Edgehop on domain networks"); Hide hides it until the result changes.
- [x] **Fix** button: starts this exe again with `Verb = "runas"` and `--fix-firewall tcp|udp <port>`, so there is one UAC prompt. The elevated copy handles that before the single-instance check and quits. Through the same COM object it narrows every enabled inbound block rule **for this exe** that covers domain or private networks to the profiles it has beyond those (disabling it if none are left), so a public block stays. It replaces any earlier `Edgehop (TCP <port>)` / `Edgehop (UDP 24851)` with a new allow rule for this exe and port on domain and private networks (group `Edgehop`). It never touches rules for other programs or for every program, and only ever allows its own exe, so the elevated entry point can't be used to open anything else. Public stays off, matching the private-addresses-only rule: on a public network the warning says to set it to Private, with an "Open network settings" button (`ms-settings:network`). The check runs again when the elevated copy exits; a cancelled UAC prompt changes nothing. Accepted: the rule stays after uninstalling (the per-user uninstaller has no admin rights).
- [x] **Direct hotkeys** Ctrl+Alt+Shift+1…8: digit N moves control to client N. The numbering is `AppConfig.NumberedClients()`: the paired computers sorted by name (ties by device ID), the order → also uses, shown as a number in the device list. Offline clients keep their number, so numbers don't shift when one goes offline. Detected in the keyboard hook exactly like the existing hotkeys (top-row VK `0x31`–`0x38`, the hook's own modifier state, the key and its repeats swallowed). The callback only posts the digit (`WM_APP+10`); the hook thread's message loop looks the client up. Same rules as →: no switch while paused or while a mouse button is held; it enters at the centre of the client's primary monitor. A number with no computer, or a computer that isn't connected, gives a notice.
- [x] **Switch label** (`UI/SwitchOverlay.cs`): borderless, transparent, topmost WPF windows with `WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, so they never take focus or clicks; the one exception to "every window uses `MaterialDesignWindow`". It shows this computer's name centred just below the entry point (above it at the bottom of a monitor, always kept on that monitor) for about a second, fading in and out. Placed in physical pixels with `SetWindowPos`: the window is first shown invisibly on the target monitor so WPF picks up that monitor's DPI, then measured. The client shows it on `Enter`; the server shows it when control comes back (`ModeChanged`, raised from the hook thread's message loop, never from the callback). "Highlight the cursor" adds a ring that shrinks onto the entry point. Settings `ShowSwitchLabel` (default on) and `HighlightCursor` (default off). Any exception while showing it is logged and ignored. Accepted: it doesn't appear over exclusive full-screen games or on the secure desktop.
- [x] Unit tests: firewall rule matching (profiles, program path forms and case, port lists, ranges and keywords, protocol any, block beats allow, disabled, outbound, service and Store-app rules ignored), verdicts (several active networks, public only, block all, group policy, firewall off, default allow), the block-rule narrowing, the elevated command line, the warning text, hotkey digits and numbering (sorting, ties), label placement (below, above, kept on the monitor, nearest monitor).

Checklist: on the server, untick the current network type in the firewall prompt (or disable Edgehop's rules in "Allow an app through firewall") → the warning appears within seconds, Fix shows one UAC prompt, the warning goes away and the client connects; No at the UAC prompt changes nothing; the same for discovery on the client (servers appear in the list after Fix); on a Public network → the "set it to Private" text and Open network settings, and after making it Private and coming back to the window the warning goes away; three computers → the device list numbers them 1–3, Ctrl+Alt+Shift+1/2/3 reach each client from the server and from another client, 4 says there is no computer 4, an offline client's digit says it isn't connected, digits don't switch while paused or while a button is held; the label appears on every switch in both directions (hotkey and edge), on the right monitor at mixed DPI, and never steals focus from the window being typed in; with "Highlight the cursor" on, the ring shrinks onto the cursor.

### Phase 10: Input comfort

Tasks:
- [x] **Pointer and scroll speed per client.** `PointerSpeed` (0.5–2.0, default 1) and `WheelSpeed` (0.5–3.0, default 1) on each `PairedDevice`, stored on the server (the server owns the virtual cursor, so no wire change); out-of-range values are reset to 1 on load. `MotionScaler` (in `ScreenManager.cs`) multiplies each delta and carries the fraction to the next event, so slow movements aren't lost and movement adds up exactly; a change of direction drops the leftover. Wheel deltas go through a second scaler (high-resolution wheels send less than 120 per notch), clamped to i16, and nothing is sent until a step adds up. The edge test uses the scaled delta, but at least one pixel in the raw direction (`MotionScaler.PushDelta`): at speed 0.5 a slow push would otherwise alternate between pushing and not and never finish the dwell. The hook thread loads the target's speeds when control moves to it and on `Refresh`. UI: a **Speed…** button per paired computer opens `UI/SpeedWindow` with two sliders (steps of 0.1); every change is saved and applied at once, so it can be tried on the client while the dialog is open. Speeds other than 1 are shown in the device list.
- [x] **Game and full-screen guard** (`Input/ForegroundWatch.cs`, server only, on the UI thread): `SetWinEventHook(EVENT_SYSTEM_FOREGROUND, WINEVENT_OUTOFCONTEXT)` plus a 1 s timer (a program can go full screen or confine the cursor without a focus change). It reads the foreground window (rectangle, monitor, class, exe name through `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW`, which also works for elevated programs; cached per process) and `GetClipCursor`, and a pure `Decide` gives the reason or none. `InputCapture.SetEdgeGuard` stores the request and posts `WM_APP+11`; the hook thread copies it into its own flag (also when the hooks restart after a role change), and while it's set, `OnLocalMove` doesn't switch. Reasons: the cursor is confined (clip smaller than the virtual screen; `PauseWhenCursorConfined`, default on, since this is what games do); one of `NoSwitchApps` is in front (exe names, `.exe` and case optional; empty by default); the foreground window covers its whole monitor, taskbar included, so a maximized window doesn't count (`PauseInFullScreen`, default off, because full-screen video would block switching too; `Progman`, `WorkerW` and the taskbars never count). Edgehop's own windows never count. Hotkeys still switch: they're a deliberate choice. The switching box says why ("Switching at the screen edges is paused: game.exe confines the cursor. The hotkeys still work."). Settings has both checkboxes and the program list (server only). Accepted: it only covers the server; a game in front on a client would need the client to report it, which is a wire change and not planned.
- [x] **Wake-on-LAN** (`Network/WakeOnLan.cs`). When a peer becomes ready (either side), a thread-pool task finds the local network that contains its address (from this computer's IPv4 addresses and masks) and reads its MAC address with `SendARP` (from the ARP cache; it's on the same network). Both are saved with the paired device (`MacAddress`, `WakeBroadcast`), only when they change. Loopback and routed peers are skipped: Wake-on-LAN can't cross a router. No wire change. A **Wake** button appears for offline paired computers whose address is known: on the server, offline clients; on a client, paired servers not found on the network. The magic packet (6 × `0xFF`, then the MAC 16 times, 102 bytes) goes by UDP to port 9 on the saved broadcast address and on 255.255.255.255; the button pauses for 3 s after a click. Accepted: same subnet only; the target's BIOS and network card must allow it (usually wired only); a computer woken from shutdown connects only after someone signs in (Edgehop starts at sign-in), from sleep it reconnects by itself; the button can't tell whether it woke, so the device list just shows it coming online.
- [x] Unit tests: speed scaling (passthrough, fraction carry both ways, direction change, invalid factors, the push delta, the edge pixel still reached), speed config (old configs, repair on load, clamping, saving the wake address only on change), guard decision (confined, full screen on and off, maximized, shell windows, the program list with and without `.exe`, Edgehop's own window, list parsing), magic packet bytes, MAC parsing and formatting, the broadcast address of the network containing the peer.

Checklist: a 4K laptop client at speed 1.5 feels like the server's own screen; at 0.5 a slow push still switches at the edge; scroll speed 2 doubles scrolling on that client only; the Speed dialog changes apply while it's open; a game that confines the cursor doesn't switch at the edge (the switching box says why) and the hotkey still does; with the full-screen option off, full-screen video doesn't block switching, with it on it does; a listed program blocks the edges only while it's in front; on the same subnet, a wired client with WoL enabled shows **Wake** once offline, and Wake brings it back from sleep and it reconnects.

### Phase 11: Protocol v4

Status: done (2026-12-04). Bumps `Protocol.Version` to 4. A peer on version 3 gets `Reject(Version)`, and the existing mismatch handling offers the update. The release notes must say that all PCs need the update. §3 describes the new messages.

Tasks:
- [x] **Lock with the server.** New message `SessionLock` (0x12, server → client, no payload, Ready). In `App.OnSessionSwitch`, on `SessionLock` (after `ForceLocal(LeaveReason.SessionLocked)` is posted), the server sends it to every ready client (`ConnectionManager.SendSessionLock`). The client (`ConnectionManager.SessionLockReceived`, on its read thread) releases everything held and calls `LockWorkStation()` if its own setting `LockWithServer` is on (default off; a row in the Switching card, client only); otherwise it only logs. The locked computer decides, so a server can't lock a client whose user didn't agree. Unlocking the server never unlocks a client: unlocking happens on the secure desktop, which Edgehop can't touch.
- [x] **Clipboard images, in pieces** (`Network/ClipboardTransfer.cs`). The `Clipboard` message (0x40) is one piece of a transfer: format u8 (1 text UTF-8, 2 PNG), transfer ID u32, total length i32, offset i32, data (1 B–60 KB). The 1 MB frame exception is gone: every frame is at most 64 KB, and the reader uses one fixed buffer. Limits: text 1 MB, PNG 8 MB; the decoder refuses a total over the format's limit or a piece outside the total.
  - Sending: `PeerConnection.TrySendClipboard` stores the item as the connection's queued `OutgoingClipboard` and wakes the send loop. Each round of the send loop writes everything queued (input, pings) in one batch, then at most one piece, so input never waits behind more than one piece. A newer item replaces one still being sent (only the latest copy matters); the receiver drops the unfinished one. While closing, no more pieces go out.
  - Receiving: one `ClipboardAssembler` per connection. A piece at offset 0 starts a transfer (and drops an unfinished one); any other piece must continue the current transfer exactly (same ID, format and total, next offset), or the transfer is dropped. A whole item is raised as `ConnectionManager.ClipboardReceived(from, ClipboardContent)`. A dropped transfer is logged once; it doesn't close the connection.
  - `ClipboardSync`: text is preferred when the clipboard holds both (Excel cells copy as text and a bitmap). Otherwise, with "Include images" on (`ShareClipboardImages`, default on, a row under clipboard sharing), the registered `PNG` format if present, else the bitmap (Print Screen gives only that), frozen and encoded with WPF's `PngBitmapEncoder` on the thread pool; a newer clipboard change meanwhile discards the result. Writing puts both `PNG` and the bitmap on the clipboard, so every program can paste; an image over 64 million pixels isn't written (a small PNG can unpack to gigabytes). Echo prevention keys an image by the SHA-256 of its PNG; every PNG read from the clipboard is trimmed after its `IEND` chunk first (`PngData.Trim`), because clipboard memory can be longer than what was put there and the read-back copy would otherwise hash differently and bounce between the computers. An image over 8 MB as PNG isn't sent, and the user is told once. The server relays images like text.
- [x] **Lock keys follow control** (`Input/LockKeys.cs`). `Enter` (0x10) carries a lock byte: bit0 Caps Lock on, bit1 Num Lock on, bit4 set Caps Lock, bit5 set Num Lock (a key whose set bit is clear is left alone). Scroll Lock isn't synced.
  - Server: the hook thread's `LockKeyTracker` holds the lock-key state the user last set, here or on a client. It's seeded from `GetKeyState(vk) & 1` when the hooks start and after a desktop switch (keys pressed on a secure screen aren't seen). The keyboard callback calls `OnKey` for every event that isn't injected: it flips a key on its press, not on repeats or the release (a bit mask of held lock keys), whether the key stays here or is forwarded. That's a few bit operations, within the hook rules. `Enter` carries the tracked state, with the set bits from the server's settings `SyncCapsLock` and `SyncNumLock` (both default on; rows in the Switching card, server only). Moving from one client to another sends the same state, so the next client matches the last one.
  - Return: when control comes back, the hook thread reads this computer's real state and taps (`SendInput`, injected, so the hook ignores it) each synced lock key that differs from the tracked state, i.e. was pressed on a client. Keys that aren't synced take this computer's state. When returning for session lock, sleep, a secure screen or a stop, nothing is tapped (nothing can be injected then) and the tracker takes this computer's state; the next `Enter` syncs the client.
  - Client: on `Enter`, before moving the cursor, `InputInjector` reads its own state with `GetKeyState(vk) & 1` and taps each key whose set bit is on and whose state differs (by virtual key; Num Lock with the extended flag). The taps aren't held keys. The client has no setting: the server decides which keys sync.
  - Checked on Windows 11 before building it: `GetKeyState`'s toggle bit is current on any thread, including a background thread with no message loop and one created after the change, so no UI-thread fallback is needed.
  - Accepted: a lock key changed on the client by its own keyboard or by software isn't seen, and the next `Enter` corrects it. While remote, the lock-key lights on the server's keyboard show the server's own state, which catches up when control comes back.
- [x] Unit tests: `SessionLock` encoding and payload validation, `Enter` with the lock byte (round trips, invalid bits, a state bit that isn't synced, an old 8-byte payload rejected), clipboard pieces (round trips, a full piece fits one frame, every invalid size, offset and format refused on writing and reading, v3 plain text refused), one 64 KB limit for every type; splitting into pieces, reassembly (in order, gap, interleaved transfer IDs, a new transfer replacing an unfinished one, same ID with another size or format, text and PNG); the image echo filter (received image not sent back, same image once, text and image never confused, over 8 MB warned once); PNG encode and decode, trimming after `IEND`, non-PNG and truncated data refused; the lock-key tracker (press, release, repeats, independent keys, seeding, adopting) and the taps needed; old configs get the new settings' defaults. Loopback: 1 MB text, an 8 MB image with a mouse move and Leave queued behind it (both arrive before the image), a newer copy replacing an image still being sent, the relay that skips the sender, `SessionLock` reaching the client, and a version 3 Hello answered with `Reject(Version)`.

Checklist: lock the server with Win+L → a client with "Lock this computer when the server locks" on locks, one with it off doesn't; unlock the server → the client stays locked; copy a screenshot (Print Screen and the Snipping Tool) on the server and paste it into Paint and Word on the client, and the other way; a transparent PNG copied from a browser keeps its transparency when pasted into a program that reads PNG; with three computers, an image copied on one client reaches the other through the server; while an 8 MB image transfers over Wi-Fi the mouse doesn't stall; an image over 8 MB isn't sent and the user is told once; copy cells in Excel → the other computer gets the text; turn "Include images" off on either computer → images stop, text still flows; Caps Lock on at the server, off at the client → switch and type: capitals on the client; press Caps Lock on the client and come back → the server matches; switch client to client by hotkey → the second client matches; the same for Num Lock on the numeric keypad; with "Num Lock follows the mouse and keyboard" off, a client's Num Lock stays as it was; hold Caps Lock down for a second → it toggles once; lock the server while on a client, unlock it → the state is right after the next switch; a version 3 PC sees "Update this computer to connect".

### Phase 12: Screen positions

Status: done (2026-12-03), no wire change (the layout lives on the server only), so it can ship before Phase 11.

Why: a link only said which side a computer was on, and `MapAcrossEdge` stretched the neighbour proportionally over the whole side of the bounding box. With two monitors stacked on the server (1920×1200 with 1920×1080 above) and a 1080p client on the right, the client was spread over 2280 px: the top of the main monitor entered the client halfway down, and the client's upper half returned to the upper monitor. The editor drew each computer as one block, so the second monitor didn't show, and a dragged position along the side was thrown away (only the side was saved, and the block was centred again on the next open).

Tasks:
- [x] `LayoutLink(From, Edge, To, Offset)`: where `To`'s origin (its primary monitor's top-left, which Windows always puts at (0,0)) lies along the shared side, in `From`'s pixels (y for Left/Right, x for Top/Bottom). The reverse link carries `-Offset`, and `Validate` requires it. Using the primary's corner rather than the bounding box keeps the position when a secondary monitor is unplugged. A missing offset (configs from 1.4.0 and older, or a newly placed client) is 0: the primary monitors' top or left sides line up, like Windows' default arrangement.
- [x] One-to-one mapping, like Windows between its own monitors: crossing at y enters at `y − Offset`, on the outermost monitor on the entry side that spans that position (`ScreenManager.TryEnter`). `FindEdge` takes a screens lookup instead of a reachable flag (null = unreachable) and returns the whole link; an edge switches only where a monitor of the neighbour faces it, so the rest of the side is a wall. The hook thread stores the link's offset with the switch target, and both crossing directions and returns use it. Allocation-free: `ConnectionManager.GetClientScreens` is the same lock-free snapshot scan `IsClientReachable` was.
- [x] Editor: one scale for every computer; each tile is the bounding box of the computer's monitors with every monitor drawn in place (name and state on the primary, resolution on each). `LayoutTile` carries the origin inside the tile; `DeriveLinks` turns the distance between two origins into a pixel offset (rounded symmetrically, so both directions stay negated), and `Arrange` places neighbours at their offset. `Snap` also lines up the primary monitors, besides starts and ends.
- [x] Unit tests: mapping both ways with and without an offset, the stacked-server case, entering an offset multi-monitor client, nothing facing (wall and fallback), routing only where the neighbour faces the edge, the reverse offset on return, validation of negated offsets, derive and arrange round trips with origins and scale, snapping primaries together, old configs without an offset, offsets saved and reloaded.

Accepted: offsets are in pixels, so on two computers with different scaling the boxes are placed by pixel count, as Windows does between its own monitors. Crossing where no monitor faces the edge doesn't switch, even if the bounding boxes overlap there. A layout saved by an older version opens with the primary monitors lined up rather than centred; a computer that would now overlap another is put in the row underneath to be placed again.

Checklist (server with two monitors stacked, client 1080p on the right): Arrange screens shows both server monitors inside the server's box; drag the client next to the main monitor, tops lined up, and Save; push right from the main monitor at its top → enter the client at its top, at the same height; push right from the upper monitor or from the part of the main monitor below the client → no switch; push left from anywhere on the client → back on the main monitor at the same height; reopen Arrange screens → the client is where it was left; drag it next to the upper monitor instead → crossing follows; unplug the upper monitor → the client is still beside the main monitor; a client on the left, top or bottom works the same way.

### Phase 13: Tray switching and diagnostics

Status: done (2026-12-04). No wire change, so it works with any 1.6.x computer. The reasons are in [feature-proposals.md](feature-proposals.md) (9 and 10).

Tasks:
- [x] **Switch to, in the tray menu** (`UI/TrayIcon.cs`, server only). A "Switch to" submenu sits between Open and Pause. It's rebuilt each time the tray menu opens (`ContextMenuStrip.Opening`), from a pure `TrayIcon.BuildSwitchItems(config, reachable)`: `AppConfig.NumberedClients()` with the clients control can move to now (`ConnectionManager.GetReachableClients`), so it's never stale. Each item reads "1  LAPTOP-B" (an `&` in a name is doubled so it isn't taken as a shortcut letter), shows Ctrl+Alt+Shift+N as `ShortcutKeyDisplayString` for numbers 1–8, and is greyed out with "(offline)" when it can't take control. A click calls `InputCapture.JumpTo(number)`, which only posts `WM_APP_JUMP`, the same message as the digit hotkey, so `JumpToClient` does everything: the paused, held-button and not-connected notices, and entering at the centre of the primary monitor. Numbers above 8 work from the menu too. The submenu is hidden on a client (it has no hooks) and when nothing is paired. The menu can only be used while control is on the server, so there's no "back to this computer" item; the hotkey that returns puts the cursor back by the tray icon, where it was.
- [x] **Copy diagnostics** (`UI/Diagnostics.cs`). In the Startup and updates card, under the version, a row "Something not working?" has a **Copy diagnostics** button (outlined) and an **Open log folder** icon button. Copy diagnostics puts a plain-text report on the clipboard and shows a snackbar: "Diagnostics copied. They include computer names and local network addresses, but no keys or clipboard contents." The UI thread collects what the connections, capture and foreground watch know (`DiagnosticsPeers`); a fresh firewall check (`FirewallCheck.Read` + `Evaluate`, for TCP on the server, UDP discovery on a client) and the log are read on the thread pool. Each section is a pure function from what was collected, wrapped in `Diagnostics.Section`, which turns any exception (also one raised while enumerating) into a one-line error so the rest of the report still goes out. `Diagnostics.Format` writes "== Title ==" headings. Sections:
  - **Edgehop:** version, protocol version, install path, whether it runs elevated (`Environment.IsPrivilegedProcess`; not elevated means input can't reach programs running as administrator), autostart.
  - **Windows:** version, .NET version, whether the thread is Per-Monitor V2 DPI aware (`AreDpiAwarenessContextsEqual`).
  - **Network:** role, TCP and UDP ports, the connection state and message, on a client the last server address, the active network types, the firewall verdict with the network types it fails on and a blocking rule's name, this computer's LAN addresses.
  - **Computers:** server: the clients numbered as in the device list; client: the paired servers. Each: name, online (address, latency) or offline (last address), "no screens reported yet", "disconnected by the user", device ID, fingerprint cut to its first 8 hex digits, pointer and scroll speed (server), whether a wake address is known.
  - **Screens:** this computer's monitors; on the server each client's reported monitors (or its last known size) and every layout link by name with its offset.
  - **Settings:** server: where the mouse is now and why the edges are paused, switch delay and corners, the game and full-screen options and program list, the lock-key options; client: lock with the server. Both: clipboard and images, the switch label options, update checks and a skipped version.
  - **Log:** the last 200 lines of today's log (`Log.CurrentFile`, opened with `FileShare.ReadWrite | FileShare.Delete` because the logger may be writing).

  Every 64-hex-digit run in the report (a SHA-256 fingerprint, also in log lines) is cut to its first 8 digits. If clipboard sharing is on, the report is shared like any copied text (harmless, and handy when it's wanted on another computer). Open log folder creates `AppPaths.LogDirectory` if needed and opens it in Explorer; if that fails, the notice gives the path.
- [x] Unit tests: the tray items (order by name, numbers, shortcut text only for 1–8, offline items greyed out and keeping their number, `&` doubled, none on a client or with nothing paired); the diagnostics (sections in order, a failed section reported in one line also when it fails while enumerating, fingerprints shortened but GUIDs and 63-digit runs left alone, the computer lines with state, speeds and a short fingerprint and no full one, connected without screens, nothing paired, screens and layout by name, the firewall line, settings by role, the log tail limited to 200 lines, read while another stream writes it, missing and empty logs).

Checklist: on the server with three clients, one offline → right-click the tray icon: Switch to lists 1–3 with their shortcuts, the offline one greyed; clicking a connected one moves control there at the centre of its primary monitor; with switching paused, clicking says it's paused; on a client the submenu isn't there. Copy diagnostics on both computers and paste into Notepad: every section is filled in, the firewall line matches the warning (or its absence) in the window, no full fingerprint appears anywhere, the log tail ends with the latest lines; Open log folder opens the folder in Explorer.

### Phase 14: Connection and switching comfort

Status: done (2026-12-04). No wire change: the server and a client on 1.6.x keep working together, and each part works on its own side (following on the client, the keys and edges on the server). The reasons are in [feature-proposals.md](feature-proposals.md) (12–14).

Tasks:
- [x] **Follow the server's new address** (client). A pure `ServerFollow.Decide(config, state, currentAddress, servers, ignored)` (`Network/ServerFollow.cs`) returns the paired server and the address to try, or null.
  - Which server: a new config field `LastServerDeviceId`, saved in `OnReady` next to `LastServerAddress`. An old config has none: then it's the paired device whose `LastAddress` is the saved address's host, if exactly one is; otherwise nothing is followed. A server that has been unpaired since is never followed.
  - When: only while the client is `Reconnecting` (its last attempt failed), the loop is trying the saved address (not one the user just typed), that address is an IPv4 literal (a host name already follows the server through DNS), and discovery hears that paired server at a different address or port. Never while `Connected`, `Connecting`, `Pairing` or `Disconnected` (the user disconnected, or the server refused for good).
  - Wiring: `App` sets `ConnectionManager.DiscoveredServers` (the list discovery hears) and passes `DeviceDiscovery.ServersChanged` to `OnServersHeard`, which cuts the reconnect wait short when `Decide` has a target. The client loop asks `Decide` at the top of every attempt, so it also follows on a regular retry, and one attempt finishes before the next decision (a server announcing two addresses can't make it flip). It logs "The server moved to 192.168.1.42:24850; connecting there." On Ready, `OnReady` saves the followed address as `LastServerAddress`, the loop keeps using it, and the address box shows it (refreshed whenever the client is connected and the box doesn't have the focus).
  - Safety: discovery is unauthenticated UDP, so anyone on the LAN can announce the server's device ID. A followed connection is a `PeerConnection` with `RequiredServer` set: right after the TLS handshake, before the client sends its Hello, the server's certificate must be the one pinned for that server; and the server must report the client as pinned too. Anything else closes it with "… claimed to be the paired server, but its certificate doesn't match." and no pairing prompt, ever. A wrong role or version at a followed address doesn't stop the client either. A followed address that failed is skipped: for the rest of the session if it answered as someone else, for a minute if it couldn't be reached. Then the client goes back to retrying the saved address. Only a successful pinned handshake replaces the saved address.
  - No setting: following is always on, since it only replaces an address that doesn't work.
- [x] **Volume and media keys stay on the server** (server, `MediaKeysStayHere`, default off, a switch row "Volume and media keys always act on this computer" in the settings, server only). The keys: `VK_VOLUME_MUTE` through `VK_MEDIA_PLAY_PAUSE` (0xAD–0xB3: mute, volume down and up, next, previous, stop, play/pause; `KeyRouter.IsMediaKey`). In `OnKey`, such a key is routed as if control were local (`_router.Down(vk, remote)` with `remote = _remote && !(_mediaKeysHere && IsMediaKey(vk))`), so the key routing table still sends its release to the same computer across a switch. The flag is copied in by `LoadSettings` (hook thread) like the other settings; the callback only reads it. Accepted: keys that a keyboard's own software or a Bluetooth headset handles never reach the hook (they act where they are anyway); browser keys and app-launch keys still go to the computer in control.
- [x] **When an edge switches** (server, `EdgeSwitchCondition`: `Push` (default, as before), `PushWithCtrl`, `PushWithAlt`, `PushWithShift`, `DoublePush`; a combo box "Switch at the screen edges" in the settings, server only; the edge hint under Screens says which, e.g. "Hold Ctrl and push the mouse for 150 ms against a screen edge…"). An unknown value in config.json falls back to `Push`.
  - With a key: a push counts only while the key is held (`EdgeSwitchGate.KeyAllows`, from the hook's own modifier state `_modifiers`, which also tracks keys suppressed while remote, so returning from a client works the same way). Without the key the dwell is reset, so letting go mid-push starts it over. The corners and the drag rule are unchanged. The key's release goes where its press went (key routing table), so it never sticks.
  - Double push: `EdgeSwitchGate.Pass` (`Screens/ScreenManager.cs`, next to `EdgeDwell`, pure and allocation-free). The first completed dwell on an edge arms it instead of switching (pushing on re-arms it each time the dwell completes again, so one long push never switches). When the push ends (not pushing: away from the edge or resting on the edge pixel) and a second push on the same edge starts within 600 ms (`DoublePushWindowMs`) of the first one's last completed dwell, the second one switches when its own dwell completes. Another edge, a drag, a pause, a mode change (`ResetPush` resets the dwell and the gate together) or a slow second push disarms it; a slow second push arms it again, so a third quick one switches. Timestamps are the hook events' (wrapping tick counts).
  - Hotkeys and the tray's Switch to always switch. Changing the setting goes through `InputCapture.Refresh`, which resets the dwell and the gate.
  - Copy diagnostics reports both server settings.
- [x] Unit tests: `Decide` (following, each other state, same address, another port, a saved port, host name, an address the user typed, another or an unpaired server, an old config matched by address, two matches, an ignored address, the server role), old configs without the new fields, an unknown edge condition; the media-key list and routing (release follows the press across a switch, option off unchanged); the edge gate (each key, key released mid-push, single-push conditions unchanged, double push in time, easing off onto the edge pixel, one long push, too slow then a third, another edge, a reset in between, across the tick-count wrap). Loopback: `LastServerDeviceId` saved on Ready; a client whose saved address is stale follows the address discovery reports and saves it; a followed address whose certificate isn't the pinned one (with pairing open there) never brings up pairing, isn't saved, and the client reconnects to the real server at the saved address.

Checklist: on the client, connect to the server; change the server's address (renew its DHCP lease to a new address, or move it from Wi-Fi to a cable) → within a few seconds the client reconnects without a click, the log says "The server moved to …", and the address box shows the new address; disconnect the client by hand, then change the server's address → it doesn't reconnect by itself; with "Volume and media keys always act on this computer" on, control on a client, press volume up and play/pause → they act on the server, and with the option off on the client; hold volume up across a switch → nothing sticks; with "With Ctrl held and a push", pushing alone doesn't switch, Ctrl + push does, in both directions, and Ctrl doesn't stay held anywhere; with "With two quick pushes", one push (even a long one) doesn't switch, two quick pushes do, two slow ones don't; the hotkeys and the tray menu switch with every setting.

---

## 9. Not Planned (possible later)

- Hiding the parked cursor on the server. Reconsidered in [feature-proposals.md](feature-proposals.md) but not scheduled. Approach: Windows has no global "hide cursor", so while remote, `SetSystemCursor` would put a blank cursor in place of each standard `OCR_*` cursor, and `SystemParametersInfo(SPI_SETCURSORS)` would restore them on return, exit, the emergency hotkey and at every start (a crash would otherwise leave the cursor invisible until logoff). That crash risk is why it isn't planned yet.
- File drag-and-drop between computers.
- Commitment-based pairing code (R8).
- IPv6.
- Code signing, and an all-users install to Program Files (both needed for the `uiAccess` option, which allows control over elevated windows without running as admin).
- Delta updates, silent background installs, and a winget manifest (see Phases 7–8 for the planned updater). The winget manifest is reconsidered in [feature-proposals.md](feature-proposals.md): it needs no code (a pull request to `microsoft/winget-pkgs` per release, installer type `inno`, scope `user`), so it can be added to the release checklist at any time.
