# Known issues (audit of 0.36.2)
Fixed in 0.36.2
- Failed overclock recovery closed the app at startup, on every start.
- A failed background-process recovery could also block startup.
- CPU idle states could stay disabled after a crash until the next game session or --restore-all.
- --restore-all: a damaged snapshot store skipped the other restore steps; a log write failure reported failure.
- No handling of unhandled errors or Windows sign-out.

Open, by unit
- BUILD: no real Windows build or run; SpikeCorrelatorService and DpcLatencyService never type-checked.
- UI.1: shell added in 0.37.0; needs Windows build and hardware check.
- UI.2+: most P4/P5 services have no caller (feature pages and wiring).
- FIX.1: Portable mode, Redo, Named bookmarks missing.
- FIX.2: vi-VN.json missing.
- P5.10.3.3: junction mover and engine configs missing.
- FIX.3: Memory Compression toggle is in no unit.
- HW: registry names, IOCTL offsets and driver IDs marked unverified in 00_STATE.md need real hardware.
- LOW: analyzer style warnings (culture formatting, static members, unchecked native returns).
