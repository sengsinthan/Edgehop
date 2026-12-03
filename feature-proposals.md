# Edgehop: Feature Proposals

Status: 1–3 are done (Phase 9) and 5, 6 and 8 (Phase 10), both 2026-12-03; 4 and 7 are **proposed** (Phase 11). This document says what each feature is and why it's worth doing. The design and tasks are in [dev-plan.md](dev-plan.md), Phases 9–11. Features Edgehop already has (switch delay, corner dead zones, pause, clipboard text, latency, automatic updates) are not repeated here.

| # | Feature | Value | Effort | Wire change | Phase |
|---|---|---|---|---|---|
| 1 | Firewall check with a Fix button | High | Small | No | 9 (done) |
| 2 | Jump straight to a computer: Ctrl+Alt+Shift+1…8 | High | Small | No | 9 (done) |
| 3 | On-screen label when control switches | Medium | Small | No | 9 (done) |
| 4 | Lock the clients when the server locks (opt-in) | High (security) | Small | Yes, protocol v4 | 11 |
| 5 | No edge switching while a game or full-screen app is in front | Medium | Medium | No | 10 (done) |
| 6 | Mouse speed and scroll speed per client | Medium | Medium | No | 10 (done) |
| 7 | Copy images, not just text | Medium | Medium | Yes, protocol v4 | 11 |
| 8 | Wake-on-LAN for offline computers | Low–medium | Medium | No | 10 (done) |

**Recommended order:** 1 and 2 first. Each is small, needs no wire change, and solves a problem that has already happened. 4 is the best security gain. 4 and 7 both change the wire format, so they ship together in one protocol bump (Phase 11): every protocol bump means every PC has to update before they can connect again.

## High value, small effort

### 1. Firewall check with a Fix button
The installer is per user and has no admin rights, so it can't add a firewall rule: Windows asks the first time Edgehop listens, and the answer only covers the network types that were ticked. A "client can't reconnect" problem has already turned out to be a rule that allowed Public networks while the PC was on a Domain network. Edgehop would check whether Windows Defender Firewall lets its port in on the current network type (reading the firewall settings needs no admin rights). If not, the window shows a warning and a **Fix** button that adds the rule with one UAC prompt. This prevents the most common support problem.

### 2. Jump straight to a computer: Ctrl+Alt+Shift+1…8
Today Ctrl+Alt+Shift+→ only cycles through the clients, which gets slow with three or more. A digit jumps straight to the client with that number, shown next to each computer in the device list. It uses the same in-hook detection as the existing hotkeys.

### 3. On-screen label when control switches
A small label with the computer's name (for example "LAPTOP-B") fades in and out on the screen that just got control, with an optional ring around the cursor so you can find it. The computer that gets control draws it, so the server's hook stays fast.

### 4. Lock the clients when the server locks (opt-in)
Win+L and Ctrl+Alt+Del can't be forwarded, and that limitation stays. But when the server locks, it can tell the clients, and a client that has opted in locks itself too. Walking away from the desk then doesn't leave the other computers unlocked.

## Medium effort

### 5. No edge switching while a game or full-screen app is in front
Games that confine the cursor switch by accident or behave oddly when the cursor reaches the edge. On the server, switching by edge pauses while the foreground program confines the cursor, and optionally while any program is full screen or one from a list is in front. The hotkeys still switch.

### 6. Mouse speed and scroll speed per client
The server moves a virtual cursor in each client's pixels, so a high-resolution laptop next to a 1080p server feels slow and a small screen feels fast. A speed and a scroll multiplier per client fixes that.

### 7. Copy images, not just text
Extends clipboard sync to images (PNG), with the same opt-in and echo prevention. Screenshots are the obvious use. Large images are sent in pieces between input messages, so the mouse never stalls behind a copy.

### 8. Wake-on-LAN for offline computers
Edgehop remembers each paired computer's network card address while it's connected, and shows a **Wake** button for offline ones. It only works on the same network, and the computer's BIOS and network card have to allow it (usually wired only).

## Reconsidered from "Not Planned" (dev-plan.md §9)

- **Hiding the parked cursor on the server.** People notice a frozen cursor on the server screen while they work on a client, and it's probably the most visible rough edge. Windows has no "hide the cursor everywhere" call, so it means swapping in blank system cursors and always restoring them, including after a crash. That risk is why it isn't scheduled yet (§9 has the approach).
- **A winget manifest** (`winget install Edgehop`). It needs no code and makes installing and upgrading easier.
