# TrueFrame state
Version: 0.137.1
Spec: v3.5 Final + TrueFrame_Spec_v3.5_Corrections.txt (both in repo)
SDK: .NET 10 (approved 2026-12-27; replaces the spec .NET 8 lock)
Units (= Corrections "Step 1"; spec phases 5-7 follow Steps 2-4):
- [x] P1.1 PrivilegeService
- [x] P1.2 split backup stores + --restore-all reporting
- [x] P1.3 asInvoker, TweakEngine gating, relaunch helper (button pending UI)
Last build: 0.137.0 failed on Windows (ProfileRow name clash); 0.137.1 fix not compiled. Earlier note: not compiled for Windows (comparison, update and glossary code tested on Linux; XAML only XML-parsed; G7-G11 UI unverified); 0.89.5 built and released
Next: Windows build of G7-G14; publish test; Admin test
Step 2:
- [x] P2.1 model + validation + favorites
- [x] P2.2 Network, MMCSS
- [x] P2.3 Gaming, Input, Power, Boot, Visual
- [x] P2.4 Privacy, Tasks, Services, NTFS; fields mandatory
Step 3:
- [x] P3.1 GameProfile + profiles.json store
- [x] P3.2 background process rules (not wired yet)
- [x] P3.3 watcher wiring + recovery
Step 4 (services only):
- [x] P4.0 scope  - [x] P4.1 driver guard  - [x] P4.2 PCIe link + ASPM off
- [x] P4.3 USB xHCI topology, bandwidth, 2.4GHz RF
- [x] P4.4 modified list purge, EmptyWorkingSet, SeLockMemoryPrivilege, check 0.5ms timer
- [x] P4.5 game library scanner, exclude list
- [x] P4.6 overlay tax meter, dynamic C-state (Experimental)
- [x] P4.7 uptime/S0ix, laptop profiles, Match-Ready, post-game data
- [x] P4.8 Force P0, Confirm-Keep, V/F logic, PerfLimit/hotspot
- [x] P4.9 VRR frame cap, ReBAR whitelist, Reflex/LLM guard
- [x] P4.10 NVIDIA driver stripper (keep Optimus)
- [x] P4.11 sensor fallback, throttle/brick audit, WHEA 19
- [x] P4.12 BIOS/RAM Playbook
Open: Phase 1 Named Bookmarks, Redo, Portable Mode not found in backup service.
Open: Memory Compression toggle (spec Module 2) is in no P4 unit.

Open: Streamer OBS core/VRAM protection, throttle and frametime data, post-game toast, P4.7 UI/App wiring; OverlayTaxService has no caller.
Open: P4.8 UI/App wiring; GPU revert goes to stock, previous third-party offsets are not recorded.
Open: P4.9 UI/App wiring (ask Reflex once per game, tooltips); no Reflex config parser (no format verified); rBAR/ULL DRS IDs unverified on hardware.
Open: P4.10 UI/App wiring; folder names, setup flags, tar.exe extraction and pnputil rollback untested on hardware. INF MSI edit omitted (breaks signature).
Open: P4.11 UI/App wiring (sensors, audit, WHEA watch, no OC back-off yet); no Intel IGCL or PawnIO-specific backend; WHEA IDs and perf counters unverified on hardware.
Open: P4.12 UI wiring; external tool detector not built; ReBAR BAR read, memory timing targets unverified on hardware.
Phase 5 (spec):
- [x] P5.1 NIC RSS + Realtek offloads (other NIC settings are nic_* in tweaks.json)
- [x] P5.2 Wi-Fi  - [x] P5.3.1  - [x] P5.3.2 stack  - [x] P5.4 QoS  - [x] P5.5 ping/MTR/MTU  - [x] P5.6 bufferbloat/DNS  - [x] P5.7.1 audio audit  - [x] P5.7.2 audio apply/revert  - [x] P5.8 input  - [x] P5.9.1 PresentMon capture  - [x] P5.9.2 bisect/spikes  - [x] P5.10.1 DPC/ISR blamer  - [x] P5.10.2 storage audit (TRIM, write cache, drive health/TBW, BypassIO, install drive)  - [x] P5.10.3.1 shader/temp purge, retrim, driver-change prompt, cache free-space guard  - [x] P5.10.3.2 fixed pagefile, NVMe power lock  - [x] P5.10.3.3a junction mover + restore-all (unverified; no UI)  - [x] P5.10.3.3b Unreal Engine.ini (unverified; no UI)  - [x] P5.10.3.3c Source 2/Apex hints, PSO cache backup (unverified; no UI)
Open: P5.1 UI wiring; RSS keywords unverified on hardware.
Open: P5.2 UI wiring; jitter spike times come from P5.5; driver keywords and wlanapi offsets unverified on hardware.
Open: P5.3 UI/watcher wiring (DeliveryThrottle has no caller); BITS cap not built; netsh values unverified on hardware.
Open: P5.4 UI/watcher wiring; QoS registry format and NLA value unverified on hardware.
Open: P5.5 UI wiring (spike times not yet passed to WifiService); hub hosts unverified for ICMP.
Open: P5.6 UI wiring; Winsock reset omitted (not revertible); Cloudflare endpoints unverified.
Open: P5.10.1 UI/CLI wiring; DpcLatencyService has no caller; image rundown in a real-time session and guideline limits unverified on hardware.
Open: P5.10.2 UI wiring; no queue-depth check; IOCTL offsets, NVMe health access as Standard User and fsutil bypassIo wording unverified on hardware.
Open: P5.10.3.1 UI wiring (confirm purge, ask on driver change); cache paths and handle-based delete unverified on hardware.
Open: P5.10.3.2 UI wiring; NVMe zero values and pagefile apply/revert unverified on hardware; not in tweaks.json, so catalog-based drift checks do not see them.
Open: no main window or UI wiring yet; most P4/P5 services have no caller. CI workflow added, not yet run.
Open issues list: docs/ISSUES.md

- [x] UI.1 shell: 4-group/12-page sidebar, Ctrl+1..9, Admin badge, relaunch button (unverified on Windows)
- [x] UI.2.1 read-only tweak list (unverified)
- [x] UI.2.2 apply/revert (unverified; reboot flags are not saved across restarts)
- [x] UI.2.3 inspector drawer (unverified)
  - [x] UI.2.4 Apply All Safe + Restore All Stock (unverified; preview has no current values)
- [x] UI.3.1 network checks (unverified; trace results saved to route history since P6.4.3)
- [x] UI.3.2 NIC and IP stack actions (unverified)
- [x] UI.3.3 QoS, firewall rule, download cap (unverified; cap is manual, not tied to game sessions)
  - [x] UI.4.1 mouse, USB, audio checks (unverified)
- [x] UI.4.2 audio and USB fixes, primary-display refresh check (unverified)
  - [x] UI.5.1.1 Game Boost: profiles, library scan, overlay meter (unverified)
  - [x] UI.5.1.2 background process rule editor (unverified)
   - [x] UI.5.2.1 GPU & Laptop: power profiles, PCIe ASPM, GPU temps, frame cap (unverified)
  - [x] UI.5.2.2 GPU tuning, Confirm-Keep, Force P0, driver profile (unverified)
  - [x] UI.5.2.3 throttle audit, WHEA, BIOS playbook (unverified)
  - [x] UI.5.2.4 driver stripper (unverified)
  - [x] UI.6.1 Benchmarks: PresentMon capture, compare, DPC trace (unverified)
  - [x] UI.6.2 Auto-Bisect (unverified)
  - [x] UI.6.3 Storage (unverified)
  - [x] UI.7 Backups (unverified; no batch undo or .trueframe import/export yet)  - [x] UI.8.1 Tools launcher (unverified; DISM ISO Builder not built)
  - [x] UI.8.2 Settings: size, window memory, anti-cheat status (unverified; no theme, density, language, tray, alerts)  - [x] UI.9.1 Overview: health check, score, fix-first (unverified)
- [x] UI.9.2 checks: temperature, GPU hotspot, PCIe width, USB receiver (unverified)
- [x] UI.9.3 checks: MTU, bufferbloat button, Defender exclusions, driver regression (unverified)

Phase 6 plan (P6.1.1, P6.1.2 done, unverified): P6.1.1 health/conflict/drift, P6.1.2 report export + redacted logs, P6.2 tray, P6.3.1 Ctrl+K + panic hotkey, P6.3.2 Simple mode, P6.3.3 theme/density/vi-VN, P6.4 wiring of services with no UI.
- [x] P6.2.1 --tray session and quick-menu (unverified)
- [x] P6.2.2.1 minimize to tray, second launch shows the window (unverified)
- [x] P6.2.2.2 start with Windows via HKCU Run + 30 s delay, snapshot first (unverified)
- [x] P6.2.2.3 WPF-free --tray entry point (unverified; RAM not measured, <8 MB target unproven)
- [x] P6.3.1 Ctrl+K palette + Ctrl+Shift+F12 panic reset (unverified; no Apply All Recommended, Verify or Undo commands yet)
- [x] P6.3.2 Simple mode (unverified; no live FPS or GPU temp, no applied-tweak count in the strip)
- [x] P6.3.3.1 Dark/Light/OLED themes + compact density (unverified)
- [x] P6.3.3.2.1 language setting + vi-VN core strings 112/696 (unverified)
- [x] P6.3.3.2.2 vi-VN overview, game boost, backups, tools; total 195/696 (unverified)
- [x] P6.3.3.2.3 vi-VN fixes, GPU, tuning, benchmarks; total 303/696 (unverified)
- [x] P6.3.3.2.4 vi-VN QoS, devices, driver, storage; total 388/696 (unverified)
- [x] P6.3.3.2.5 vi-VN network, audit, bisect, tweak titles; total 488/696 (unverified)
- [x] P6.3.3.2.6 vi-VN tweak tooltips part 1; total 580/696 (unverified)
- [x] P6.3.3.2.7 vi-VN remaining strings; total 696/696 (unverified)
- [x] P6.4.1 Lock Pages (Windows page) + controller tests (Input page) (unverified)
- [x] P6.4.2 NVIDIA cap, Ansel, Reflex guard; ReBAR left locked (unverified)
- [x] P6.4.3 NAT check + route history on Network page (unverified)
- [x] P6.4.4.1 session summaries (opt-in) + spike correlator on Benchmarks (unverified)
- [x] P6.4.4.2 session GPU temperature + post-game tray toast (unverified; throttle and frametime still have no source)

Verify/Undo plan:
- [x] V1.1 verify service (unverified)
- [x] V1.2 Verify button + Ctrl+K command (unverified)
- [x] V2.1 undo journal (unverified)
- [x] V2.2 Ctrl+Z + history list (unverified)
- [x] FIX-1 reboot mark clears on revert; FIX-2 row state uses backup comparison
- [x] REL-1 auto pre-release on new version
- [x] REL-2 single-file release, embedded UI text (unverified; DPC trace in single-file build untested)
- [x] AUDIT-2 part 1 (restore-all, moved folders, engine configs, shader cache, sensors)
- [x] FIX-3 elevated process refuses user-store folder journal (unverified)
- [x] AUDIT-2 part 2 (file trust only; network actions and page refresh not covered)
- [x] FIX-4 elevated bisect marker in admin store (unverified)

Gap units:
- [x] R1 portable mode (unverified, not compiled)
- [x] R2.1 redo + bookmark services (stub type-check and smoke test only)  - [x] R2.2 UI (stub type-check only)  - [x] R3.1 apply recommended + reboot queue (stub type-check only)  - [x] R3.2 reboot "After Game" (stub type-check only)  - [x] R4 filter chips + favorites (stub type-check only)
- [x] R5.1 .trueframe export/import with preview (stub type-check only)  - [x] R5.2 --diff <file> CLI (stub type-check only)  - [x] R6 memory compression (stub check only)  - [x] R7.1 ISO builder service (stub check only)  - [x] R7.2 ISO builder UI (view model stub-checked, XAML parsed only)

Gap plan: [x] G1 recovery sheet  [x] G2 pause tests in game  [x] G3 folder mover UI  [x] G4 Defender exclusion  [x] G5.1.1 display capture/store  [x] G5.1.2 apply + revert + DPI (DPI off: no tested build)  [x] G5.1.3 display Ctrl+Z journal  [x] G5.2 display screen  [x] G6 alert silence (toasts off: no tested build)  [x] G7.1 known-good service + store  [x] G7.2.1 reset service (preview, snapshot, delete)  [x] G7.2.2 UI + wiring  [x] G7.2.3 reset joins Ctrl+Z (undo only)  [x] G8.1 chart data  [x] G8.2 chart control + Benchmarks card + wiring  [x] G9.1 threshold model + evaluator  [x] G9.2 settings UI + readings, RAM purge and notice wiring  [x] G10.1 comparison rows  [x] G10.2 profile rows  [x] G10.3.1 compare view on Benchmarks  [x] G10.3.2 profile compare on Backups  [x] G11.1 release check service  [x] G11.2 download + SHA-256  [x] G11.3 settings card  [x] G12.1 glossary terms + search  [x] G12.2.1 glossary view model + strings  [x] G12.2.2 glossary window + wiring  [x] G12.3.1 setup model  [x] G12.3.2 setup window  [x] G13.1 drop routing  [x] G13.2 drop wiring  [x] G14.1 FSO service  [x] G14.2.1 FSO joins Ctrl+Z (undo only)  [x] G14.2.2 exe drop chooser  [x] G14.3.1 tour steps + timing  [x] G14.3.2 tour overlay + Reset Tour
