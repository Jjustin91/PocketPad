# Project: osu! Touchpad (phone as absolute-position touch tablet)

## Goal
Use an Android phone's touchscreen as an absolute-position pointer for osu! on Windows 11.
Phone captures touches at the lowest latency possible and streams them over a wired USB
link to a C# PC receiver, which maps them to a screen area, smooths them, and moves the
Windows cursor with absolute positioning.

## Non-goals
- No OpenTabletDriver integration, no virtual HID driver.
- No mouse click injection. The phone only moves the cursor. The user taps with keyboard
  keys and disables mouse buttons in osu! (F10 in stable).
- No Wi-Fi support in v1.
- No iOS.

## Tech stack
- Phone: Expo (SDK 52+) with a development build (NOT Expo Go), TypeScript UI,
  plus a LOCAL EXPO MODULE written in Kotlin (`npx create-expo-module@latest --local`).
- PC: C# on .NET 8, console app first, then optional WPF/WinForms settings window.
  Windows input via P/Invoke `SendInput`.
- Link: `adb reverse tcp:5005 tcp:5005` over USB. Phone connects to 127.0.0.1:5005.
  (adb reverse does not forward UDP, so TCP with TCP_NODELAY is used.)

## Critical design rule
The touch hot path must NEVER cross the React Native bridge/JS thread.
Touch events go from the native view's `onTouchEvent` directly to the socket writer
thread in Kotlin. JS only handles UI (connect/disconnect, status, settings).

## Repository layout
```
osu-touchpad/
├── SPEC.md
├── app/                          # Expo app
│   ├── App.tsx                   # UI: connect button, status, packets/sec, fullscreen toggle
│   └── modules/touch-sender/     # local Expo module
│       ├── android/src/main/java/.../
│       │   ├── TouchSenderModule.kt   # JS API: connect(host, port), disconnect(), getStats()
│       │   ├── TouchSurfaceView.kt    # fullscreen native touch view
│       │   └── PacketSender.kt        # socket + writer thread + queue
│       ├── src/index.ts               # JS API + view component export
│       └── expo-module.config.json
└── pc/
    ├── OsuTouchpad.sln
    ├── OsuTouchpad.Receiver/     # .NET 8 console app
    │   ├── Program.cs
    │   ├── TcpServer.cs          # accepts one client, reads 12-byte packets
    │   ├── PacketParser.cs
    │   ├── AreaMapper.cs
    │   ├── OneEuroFilter.cs
    │   ├── CursorOutput.cs       # SendInput P/Invoke
    │   └── Config.cs             # loads config.json
    └── OsuTouchpad.Tests/        # xUnit: parser, mapper, filter
```

## Wire protocol (little-endian, fixed 12 bytes per packet)
| Offset | Field      | Type | Notes                                   |
|--------|------------|------|-----------------------------------------|
| 0      | type       | u8   | 0 = down, 1 = move, 2 = up              |
| 1      | pointerId  | u8   | PC only uses the first active pointer   |
| 2      | x          | u16  | normalized 0..65535 of view width       |
| 4      | y          | u16  | normalized 0..65535 of view height      |
| 6      | pressure   | u16  | 0..65535, reserved, may be 0            |
| 8      | timestamp  | u32  | ms, from MotionEvent.getEventTime()     |
Receiver reads exactly 12 bytes at a time (handle partial TCP reads with a loop).

## Phone app requirements
1. `TouchSurfaceView` (native Android View, fills the screen):
   - In `onTouchEvent`, call `requestUnbufferedDispatch(event)`.
   - For ACTION_MOVE, iterate `event.historySize` using `getHistoricalX/Y/EventTime`
     BEFORE the current sample, so no batched samples are lost.
   - Normalize coordinates to u16 using the view's width/height, clamped.
   - Track only the first pointer; ignore others (or send with their pointerId).
   - Return true to consume events.
2. `PacketSender`:
   - Single TCP socket, `tcpNoDelay = true`, connects to 127.0.0.1:port.
   - Dedicated writer thread fed by a bounded queue (e.g. 256 packets).
   - If the queue is full, drop OLDEST move packets. NEVER drop down/up packets.
   - Write directly to a BufferedOutputStream, flush after each batch.
   - Auto-reconnect with backoff; expose state (disconnected/connecting/connected).
3. App UI (React Native, minimal):
   - Connect/Disconnect button, connection state, packets/sec counter (polled ~2 Hz from native).
   - Enter fullscreen touch mode: immersive sticky mode, hide system bars, exclude
     edge gesture areas (`systemGestureExclusionRects`), keep screen on, lock orientation
     to landscape.
   - Exit touch mode via a small corner button or long-press with 3 fingers.
4. Android config: `INTERNET` permission; cleartext to localhost is fine.

## PC receiver requirements
1. `TcpServer`: listen on 127.0.0.1:5005, accept one client at a time, `NoDelay = true`,
   read loop on a dedicated high-priority thread. Allocate nothing per packet in the hot path.
2. `AreaMapper` (config-driven):
   - Source rect on the phone, normalized 0..1: `srcX, srcY, srcW, srcH`.
   - Target rect on the PC in pixels (default: primary monitor; option for specific monitor
     or osu! playfield area).
   - Options: `lockAspectRatio`, `rotationDegrees` (0/90/180/270), `invertX`, `invertY`.
   - Touches outside the source rect are clamped to its edge.
3. `OneEuroFilter`: params `minCutoff`, `beta`, `dCutoff`. Per-axis, using packet timestamps
   (not PC arrival time) for dt. Reset filter state on every touch-down so the cursor
   doesn't glide from the previous position. Make it toggleable.
4. `CursorOutput`: `SendInput` with `MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE |
   MOUSEEVENTF_VIRTUALDESK`, coordinates scaled to 0..65535 across the virtual desktop.
   Only move the cursor; never send button events.
5. Touch behavior:
   - On down: cursor jumps to the mapped position.
   - On move: filtered mapped position.
   - On up: hold last position, send nothing.
6. `config.json` (hot-reload on file change): area, filter params, monitor, port.
7. Console diagnostics: packets/sec, avg and max inter-packet gap (ms), last x/y.
8. Make the process DPI-aware (per-monitor v2 manifest) so coordinates are accurate.

## Milestones (do them in order, stop after each for me to test)
**M1 - Protocol + PC skeleton.**
Build the C# receiver that parses packets and prints them. Include a test client
(a small C# console app) that sends a fake circular motion. Unit tests for the parser
(including split/partial reads). 
Done when: test client output appears correctly in the receiver.

**M2 - Android native module.**
Create the Expo app + local module with `TouchSurfaceView` and `PacketSender`. Produce a
development build and give me exact commands (`npx expo prebuild`, `npx expo run:android`
or EAS dev client) plus the `adb reverse` command.
Done when: touching the phone prints correct normalized coordinates in the PC console.

**M3 - Cursor control.**
Add `CursorOutput` with `SendInput`. Hardcode full-screen mapping.
Done when: the Windows cursor follows my finger across the whole primary monitor.

**M4 - Area mapping + config.**
Add `AreaMapper`, `config.json`, hot reload, aspect lock, rotation, multi-monitor.
Unit tests for mapper math.
Done when: I can restrict the phone to a sub-area and it maps correctly.

**M5 - Smoothing.**
Add `OneEuroFilter` with config params and reset-on-down. Unit tests.
Done when: jitter is reduced at slow speeds with no noticeable lag on fast flicks.

**M6 - Polish.**
Phone-side settings UI (send area changes to the PC via a control packet type,
or keep config on the PC only, whichever is simpler), reconnect handling,
a README with setup steps, and a latency test: add a diagnostic mode that logs
touch timestamp vs PC receive time.

## Rules for the agent
- Work one milestone at a time and tell me how to verify it before moving on.
- Do not add dependencies beyond Expo defaults and .NET BCL unless you justify them.
- Keep the hot path allocation-free on both sides.
- Do not invent APIs: if unsure about an Expo module or Android API, check the docs.
- Explain any command I need to run on my machine (adb, expo, dotnet).