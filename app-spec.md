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

This should feel seamless, with no noticeable delay.

## 2. Technology Stack

Use the following technologies:

**Desktop application**
- C# / .NET (latest stable LTS)
- Windows desktop application
- React + TypeScript for the user interface, if using a web-based desktop shell is justified.
- Keep the desktop application lightweight.

**Windows Input Integration**
- Windows Low-Level Keyboard Hook (`WH_KEYBOARD_LL`)
- Windows Low-Level Mouse Hook (`WH_MOUSE_LL`)
- Windows `SendInput` API for injecting input events
- Windows APIs for screen resolution and monitor information.

**Networking**
- TCP or WebSocket for real-time communication.
- Use a persistent connection between computers.
- Implement automatic reconnection.
- Support LAN device discovery.
- Support manual IP address connection.

**Security**
- Device pairing with a generated authentication token.
- Encrypt communication using TLS.
- Never accept input events from untrusted devices.

## 3. Architecture

Design the application with clearly separated components:

- InputCapture: Captures physical mouse and keyboard events.
- InputInjector: Simulates mouse and keyboard events on the remote computer.
- NetworkManager: Handles network communication.
- DeviceDiscovery: Discovers other computers on the LAN.
- ScreenManager: Manages screen dimensions and computer positioning.
- EdgeDetector: Detects when the mouse reaches a configured screen edge.
- ConnectionManager: Manages device connections and reconnections.
- ConfigurationManager: Stores application and device settings.

Avoid unnecessary abstractions, excessive design patterns, and over-engineering.

## 4. Core Features

### Phase 1: Basic Connectivity
- Allow two computers to connect over LAN.
- Identify each computer by its hostname.
- Display connection status.
- Support manual IP address connection.
- Establish a persistent connection.

### Phase 2: Mouse Sharing
- Capture mouse movement.
- Forward relative mouse movement or appropriately mapped absolute coordinates.
- Forward left-click, right-click, and middle-click.
- Forward mouse wheel scrolling.
- Inject received mouse events on the remote computer.
- Prevent feedback loops between captured and injected events.

### Phase 3: Keyboard Sharing
- Forward keyboard key-down and key-up events.
- Preserve modifier keys such as Ctrl, Alt, Shift, and Windows.
- Support common keyboard shortcuts.
- Handle special keys and different keyboard layouts.
- Ensure all pressed keys are released when a connection disconnects.

### Phase 4: Seamless Screen Switching
- Detect mouse movement toward configured screen edges.
- Automatically transfer control to another computer.
- Support left, right, top, and bottom screen arrangements.
- Correctly map cursor coordinates between different screen resolutions.
- Allow the user to return to the previous computer by moving the cursor across the boundary.
- Prevent accidental switching.

### Phase 5: Device Management
- Automatically discover available computers.
- Display connected and available devices.
- Configure screen positions using a drag-and-drop interface.
- Allow manual device pairing.
- Allow disconnecting and reconnecting devices.
- Remember previously paired devices.

### Phase 6: Additional Features
- Clipboard text synchronization.
- Global hotkey to temporarily disable sharing.
- Connection quality and latency indicator.
- Automatic startup with Windows.
- System tray integration.
- Automatic reconnection after network interruptions.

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
- Support multiple monitors where practical.
- Handle Windows security restrictions and elevated applications appropriately.
- Never bypass Windows security mechanisms.

## 7. Security and Reliability

- Only paired devices can exchange input events.
- Authenticate connections.
- Encrypt network communication.
- Provide an emergency local hotkey to regain control.
- Release all injected keys and buttons when a connection is lost.
- Validate all received network messages.
- Do not expose the input-sharing service to the public internet by default.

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

Keep the code maintainable, modular, and easy to extend.

## 10. Expected MVP Result

The first successful MVP should demonstrate:

1. Two Windows computers connected over LAN.
2. One physical mouse and keyboard controlling both computers.
3. Moving the mouse to the right edge of Computer A transfers control to Computer B.
4. Mouse clicks, scrolling, and keyboard input work remotely.
5. Moving back to the left edge returns control to Computer A.
6. Disconnecting either computer does not leave stuck keys or buttons.

Start by analyzing the requirements and proposing the architecture. Do not generate the entire codebase before explaining the implementation plan.