# Edgehop: Feature Proposals

Status: 1–3 are done (Phase 9) and 5, 6 and 8 (Phase 10), both 2026-12-03; 4, 7 and 11 are done (Phase 11, 2026-12-04); 9 and 10 are done (Phase 13, 2026-12-04); 12–14 are done (Phase 14, 2026-12-04). 9–11 and 12–14 were added 2026-12-04. This document says what each feature is and why it's worth doing. The design and tasks are in [dev-plan.md](dev-plan.md), Phases 9–11, 13 and 14. Features Edgehop already has (switch delay, corner dead zones, pause, clipboard text, latency, automatic updates) are not repeated here.

| # | Feature | Value | Effort | Wire change | Phase |
|---|---|---|---|---|---|
| 1 | Firewall check with a Fix button | High | Small | No | 9 (done) |
| 2 | Jump straight to a computer: Ctrl+Alt+Shift+1…8 | High | Small | No | 9 (done) |
| 3 | On-screen label when control switches | Medium | Small | No | 9 (done) |
| 4 | Lock the clients when the server locks (opt-in) | High (security) | Small | Yes, protocol v4 | 11 (done) |
| 5 | No edge switching while a game or full-screen app is in front | Medium | Medium | No | 10 (done) |
| 6 | Mouse speed and scroll speed per client | Medium | Medium | No | 10 (done) |
| 7 | Copy images, not just text | Medium | Medium | Yes, protocol v4 | 11 (done) |
| 8 | Wake-on-LAN for offline computers | Low–medium | Medium | No | 10 (done) |
| 9 | Switch to a computer from the tray menu | Medium | Small | No | 13 (done) |
| 10 | Copy diagnostics for support | Medium | Small | No | 13 (done) |
| 11 | Caps Lock and Num Lock follow you to the client | Medium | Small | Yes, protocol v4 | 11 (done) |
| 12 | Follow the server when its address changes | High | Small | No | 14 (done) |
| 13 | Volume and media keys stay on the server (option) | Medium | Small | No | 14 (done) |
| 14 | Switch at the edges only with a key held, or with a double push (option) | Medium | Small | No | 14 (done) |

**Recommended order:** 1 and 2 first. Each is small, needs no wire change, and solves a problem that has already happened. 4 is the best security gain. 4, 7 and 11 all change the wire format, so they ship together in one protocol bump (Phase 11): every protocol bump means every PC has to update before they can connect again. 9 and 10 need no wire change, so Phase 13 can ship before or after Phase 11; 10 is the more useful of the two, because it shortens every support question. Of 12–14, 12 comes first: it fixes a connection that breaks silently.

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

## Added 2026-12-04

### 9. Switch to a computer from the tray menu
The tray menu has only Open, Pause, Update and Exit. A **Switch to** submenu would list the paired computers with the same numbers as Ctrl+Alt+Shift+1…8 and the shortcut next to each, so it teaches the hotkeys too. It helps when the hotkey is forgotten or a game is blocking the edges. It goes through exactly the same path as the digit hotkey, so pause, held buttons and offline computers behave the same.

### 10. Copy diagnostics for support
"It doesn't connect" is hard to help with from a distance: the Domain-profile firewall problem took real digging. A **Copy diagnostics** button in Settings would put a plain-text report on the clipboard: version, Windows version, role, ports, whether Edgehop runs elevated, the firewall verdict and network types, the state and latency of each paired computer, monitors and layout, settings, and the end of today's log. It leaves out keys, clipboard contents and full fingerprints. An **Open log folder** button would sit next to it.

### 11. Caps Lock and Num Lock follow you to the client
This is a classic annoyance: Caps Lock is on on the server and off on the client, so the first word typed after a switch comes out in the wrong case. When control moves to a client, the server would send its lock-key state and the client would press the lock keys that differ. When control comes back, the server catches up with any lock key pressed while you were on a client. Each lock key can be turned off, because laptops with a keypad built into the letter keys need Num Lock left alone. This changes the `Enter` message, so it goes into the Phase 11 protocol bump.

### 12. Follow the server when its address changes
A client only ever reconnects to the address it saved. When the server's address changes (a new DHCP lease, or a laptop server moving from Wi-Fi to a cable), the client keeps retrying the old one forever. Meanwhile discovery already hears that same paired server at its new address, and the device list even shows it there, but nothing acts on it until someone clicks Connect. The client would follow it by itself: while it's failing to reach its server and discovery announces that server elsewhere, it connects there and saves the new address. The pinned certificate still decides who the server is, so a computer that only claims to be the server gets nowhere: the client never offers to pair with an address it followed, ignores that address from then on, and goes back to the saved one.

### 13. Volume and media keys stay on the server (option)
Every key goes to whichever computer has control, so while working on a client, the volume keys change the client's volume. When the speakers or headphones are on the server, that's the wrong computer. A server setting, "Volume and media keys always act on this computer", would keep volume, mute, play/pause, next, previous and stop local. Off by default, so nothing changes for anyone who doesn't turn it on.

### 14. Switch at the edges only with a key held, or with a double push (option)
The switch delay and corner dead zones already prevent most accidental switches, but someone who works near a screen edge (scroll bars, a docked toolbar, a maximized window's close button on a shared side) still crosses by accident. A server setting would choose when an edge switches: just push (as now), push while holding Ctrl, Alt or Shift, or push twice in quick succession. The hotkeys and the tray menu always switch.

## Reconsidered from "Not Planned" (dev-plan.md §9)

- **Hiding the parked cursor on the server.** People notice a frozen cursor on the server screen while they work on a client, and it's probably the most visible rough edge. Windows has no "hide the cursor everywhere" call, so it means swapping in blank system cursors and always restoring them, including after a crash. That risk is why it isn't scheduled yet (§9 has the approach).
- **A winget manifest** (`winget install Edgehop`). It needs no code and makes installing and upgrading easier.
