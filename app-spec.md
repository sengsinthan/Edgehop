# Project: Cross-Computer Mouse & Keyboard Sharing

Act as a Senior Desktop Software Engineer. I want you to design and build a lightweight Windows desktop application that allows users to share one physical mouse and keyboard across multiple computers over a local network (LAN).

The application should provide an experience similar to Synergy, Barrier, or Microsoft Mouse Without Borders.

## 1. Core Concept

The user should be able to control multiple computers using one physical mouse and keyboard.

Example:
- Computer A is the primary computer with a physical mouse and keyboard.
- Computer B is a secondary computer connected over LAN.
- When the user moves the mouse cursor to the right edge of Computer A's screen, control automatically transfers to Computer B.
- The mouse cursor appears on Computer B.
- Mouse movement, clicks, scrolling, and keyboard input are forwarded to Computer B.
- Moving the cursor back across the configured screen boundary returns control to Computer A.

This should feel seamless, with no noticeable delay. Target: less than 5 ms of added latency on a wired LAN.

**Topology:** star (server/client). The computer with the physical mouse and keyboard is the **server**. All other computers are **clients** that only receive and inject input. Clients never forward input to each other.

## 2. Technology Stack

Use the following technologies:

**Desktop application**
- C# / .NET 11
- WPF for the user interface. No web-based shell (no WebView2/React).
- Keep the desktop application lightweight.
- Per-Monitor V2 DPI awareness (declared in the app manifest).
- Runs as a normal user-session desktop application. **Do not implement it as a Windows Service** (services run in Session 0 and cannot hook or inject desktop input).

**Windows Input Integration**
- Windows Low-Level Keyboard Hook (`WH_KEYBOARD_LL`)
- Windows Low-Level Mouse Hook (`WH_MOUSE_LL`)
- Windows `SendInput` API for injecting input events
- Keyboard events are sent and injected as **scan codes** (`KEYEVENTF_SCANCODE`), so the receiving computer's keyboard layout interprets them.
- Windows APIs for screen resolution and monitor information.

**Networking**
- TCP with length-prefixed binary messages, `NoDelay = true` (Nagle disabled).
- Use a persistent connection between computers.
- Handshake includes a protocol version; reject incompatible versions with a clear error.
- Heartbeat messages for dead-connection detection and latency measurement.
- Implement automatic reconnection.
- Support LAN device discovery (UDP broadcast).
- Support manual IP address connection.
- Configurable port (with a sensible default). Document the Windows Firewall prompt/rule.

**Security**
- Each device generates a self-signed certificate on first run.
- Pairing: both computers show a short code (e.g. 6 digits derived from both certificate fingerprints); the user confirms they match.
- After pairing, each side **pins the peer's certificate thumbprint**. All connections use TLS (`SslStream`) and are rejected unless the peer's certificate matches a pinned thumbprint.
- Never accept input events from untrusted (unpaired) devices.

## 3. Architecture

Design the application with clearly separated components. These are plain classes, not interfaces, layers, or separate projects:

- InputCapture: Captures physical mouse and keyboard events (server).
- InputInjector: Simulates mouse and keyboard events on the receiving computer (client).
- ConnectionManager: TCP/TLS connections, message framing, heartbeat, and reconnection.
- DeviceDiscovery: Discovers other computers on the LAN.
- ScreenManager: Screen dimensions, the layout of computers, edge detection, and coordinate mapping.
- ConfigurationManager: Stores application settings, paired devices, and layout (JSON file).

Avoid unnecessary abstractions, excessive design patterns, and over-engineering.

**Hard rules for low-level hooks**
- Hooks run on a dedicated thread with its own message loop.
- Hook callbacks must return immediately: no blocking, no network I/O, no locks that can wait. They only enqueue events. Windows silently removes hooks whose callbacks are too slow.
- Injected events (`LLMHF_INJECTED` / `LLKHF_INJECTED`, plus a marker in `dwExtraInfo`) are ignored by InputCapture to prevent feedback loops.

## 4. Core Features

### Phase 1: Basic Connectivity
- Allow two computers to connect over LAN (one server, one client).
- Identify each computer by a generated device ID (GUID) plus a display name (defaults to hostname).
- Display connection status.
- Support manual IP address connection.
- Establish a persistent TLS connection with certificate pinning and a minimal pairing flow (confirm code on both sides).
- Protocol version handshake.
- Heartbeat and basic automatic reconnection.

### Phase 2: Mouse Sharing
- Capture mouse movement.
- Forward relative mouse movement or appropriately mapped absolute coordinates.
- Forward left-click, right-click, and middle-click.
- Forward mouse wheel scrolling.
- Inject received mouse events on the client.
- Prevent feedback loops between captured and injected events.

### Phase 3: Keyboard Sharing
- Forward keyboard key-down and key-up events as scan codes.
- Preserve modifier keys such as Ctrl, Alt, Shift, and Windows.
- Support common keyboard shortcuts.
- Handle special keys (extended keys, e.g. arrows, right Ctrl/Alt, numpad).
- Ensure all pressed keys are released when a connection disconnects.
- Out of scope: IME and keyboard-layout translation (the client's layout interprets scan codes).

### Phase 4: Seamless Screen Switching
- Detect mouse movement toward configured screen edges.
- Automatically transfer control to another computer.
- Support left, right, top, and bottom screen arrangements. The layout model is a simple list of (device, edge, neighbour) links so it can grow to more computers later.
- Correctly map cursor coordinates between different screen resolutions.
- Allow the user to return to the previous computer by moving the cursor across the boundary.
- Prevent accidental switching:
  - The cursor must press against the edge for about 150 ms (configurable) before switching.
  - Screen corners are dead zones.
  - No switching while a mouse button is held.

### Phase 5: Device Management
- Automatically discover available computers.
- Display connected and available devices.
- Support more than two computers (one server, multiple clients).
- Configure screen positions using a drag-and-drop interface.
- Allow manual device pairing and unpairing.
- Allow disconnecting and reconnecting devices.
- Remember previously paired devices.

### Phase 6: Additional Features
- Clipboard text synchronization (opt-in, off by default, because the clipboard often contains passwords).
- Global hotkey to temporarily disable sharing.
- Connection quality and latency indicator (based on heartbeat round-trip time).
- Automatic startup with Windows (`HKCU\...\Run` registry key).
- System tray integration.
- Robust reconnection after network interruptions (backoff, network-change handling).

### Phases 7–8: Automatic Updates (planned)
- Check GitHub Releases for a newer version (at start and daily, can be turned off) and announce it in the window and tray.
- Install an update only after the user clicks, silently through the existing installer, then restart the app.
- Install only updates whose files are signed with the project's own key; never downgrade.

## 5. User Interface

Create a clean, modern desktop interface.

Main dashboard should include:

- Local computer information.
- Available computers.
- Connected devices.
- Connection status.
- Screen arrangement editor.
- Device pairing controls.
- Settings.

The screen arrangement editor should allow users to visually arrange computers, for example:

[ Computer A ] [ Computer B ]
                  [ Computer C ]

The mouse should move naturally between computers based on their relative positions.

Use a minimal, professional design. Avoid unnecessary animations and complicated UI.

## 6. Technical Requirements

- Prioritize low latency and low CPU/memory consumption.
- Use asynchronous networking.
- Handle network interruptions gracefully.
- Avoid unnecessary mouse event transmission.
- Handle different screen resolutions and DPI scaling.
- Correctly handle mouse and keyboard state synchronization.
- Prevent stuck keys and stuck mouse buttons.
- Ensure remote input injection does not trigger input forwarding loops.
- Support multiple monitors where practical (use virtual screen bounds; handle non-rectangular monitor arrangements).
- Never bypass Windows security mechanisms. Known, accepted limitations:
  - The app runs non-elevated by default, so input cannot be injected into elevated windows (UIPI). Offer an optional "Run as administrator" mode.
  - Input cannot be injected into the UAC secure desktop, the lock screen, or Ctrl+Alt+Del. This is by design and will not be worked around.
- Simple rolling file log (for debugging across two machines).
- Unit tests for pure logic only: coordinate mapping, edge detection, and message encoding/decoding. No mocking framework.

## 7. Security and Reliability

- Only paired devices can exchange input events.
- Authenticate connections (pinned certificate thumbprints).
- Encrypt network communication (TLS).
- Provide an emergency local hotkey to regain control: **Ctrl+Alt+Shift+Esc** (configurable). It must be detected inside the low-level keyboard hook, because `RegisterHotKey` does not fire while the hook is suppressing input.
- Release all injected keys and buttons when a connection is lost.
- Validate all received network messages (length limits, known message types, value ranges).
- Do not expose the input-sharing service to the public internet by default (LAN only; reject non-private source addresses).
- The only internet traffic is the optional update check and download (outgoing HTTPS to GitHub). It sends no device or user information.

## 8. Development Instructions

Work incrementally.

Before implementation:

1. Analyze the requirements.
2. Propose the architecture.
3. Explain the communication protocol.
4. Identify Windows API limitations.
5. Define the project structure.
6. Identify technical risks, particularly mouse boundary detection and input injection.
7. Provide an implementation roadmap.

Then start implementing Phase 1.

Do not implement everything in one massive step.

After completing each phase:
- Build the solution.
- Fix compilation errors.
- Provide testing instructions for two Windows computers.
- Explain what has been implemented.
- Identify remaining limitations.
- Wait for confirmation before moving to the next major phase.

## 9. Important Engineering Decisions

Prioritize a working MVP over architectural complexity.

Do not:
- Introduce microservices.
- Use unnecessary Clean Architecture layers.
- Overuse interfaces or dependency injection.
- Build features before the basic input-sharing mechanism works.
- Assume that sending mouse coordinates alone is sufficient for seamless multi-computer switching.
- Build a custom PKI or disable certificate validation.
- Run as a Windows Service.

Keep the code maintainable, modular, and easy to extend.

## 10. Expected MVP Result

The first successful MVP should demonstrate:

1. Two Windows computers connected over LAN, paired, using an encrypted connection.
2. One physical mouse and keyboard controlling both computers.
3. Moving the mouse to the right edge of Computer A transfers control to Computer B.
4. Mouse clicks, scrolling, and keyboard input work remotely.
5. Moving back to the left edge returns control to Computer A.
6. Disconnecting either computer does not leave stuck keys or buttons.
7. The emergency hotkey always returns control to Computer A.

Start by analyzing the requirements and proposing the architecture. Do not generate the entire codebase before explaining the implementation plan.
