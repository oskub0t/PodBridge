# PodBridge handover

State as of **28 Nov 2026, version 0.5.4** (`main`; v0.5.3 published). Read this first when picking the project up.
`CLAUDE.md` has the short version of the working rules.

## What it is

A per-user Windows tray app (C#/.NET 10, WPF) that makes AirPods behave on Windows the way they do
on Apple devices, **without administrator rights**. Built for the owner's locked-down work laptop
(Windows 11 26200, ThinkPad, AirPods Pro 3; a colleague uses AirPods 5). Public, MIT-licensed:
https://github.com/oskub0t/PodBridge

## What works (confirmed on the owner's PC unless marked)

| Feature | How | Status |
|---|---|---|
| Recognise *your* AirPods, ignore others | BLE proximity-pairing adverts, learned model ID + RSSI | confirmed |
| L / R / case battery (10 % steps), last known values with age | advert bytes; `BatteryMemory` persisted to `%LOCALAPPDATA%\PodBridge\battery.json` | confirmed |
| Case-open card + "lid opens, buds rise" animation | lid byte (see below), 60 pre-rendered frames | animation OK on 0.4.6; 0.4.7 lid tracker not yet tested |
| Card closes the instant the lid closes | lid byte bit 0x08 | confirmed (0.3.8+) |
| Auto-connect when a bud goes in (or case opens / never) | KS one-shot reconnect via Core Audio | confirmed |
| Sound follows your ears (stays on speakers while in case) | default endpoint switching (`IPolicyConfig`) | confirmed |
| Ear detection pause/resume (~0.5 s) | in-ear bits merged from both pods + system media sessions | confirmed (0.3.11 fix) |
| Teams/Zoom call mode and back to stereo | mic-usage registry (watched with RegNotifyChangeKeyValue) | built; call flow not re-verified recently |
| Laptop mic as everyday default outside calls | `LaptopMicOutsideCalls` | built |
| Silent-mic warning in calls | peak meter on AirPods capture endpoint | built, untested |
| High-quality calls (*Microphone in calls: This PC*) | `CallMic = ThisPc`: AirPods stay on stereo "Headphones" for every role, the PC's mic records (`AudioModeController`); off by default | built, untested on hardware |
| Mic repair (AirPods connected without their mic) | `Audio/MicRepair`: quiet moment → KS disconnect → reconnect → check mic; once per connection, every step in the timeline; skipped with high-quality calls | built, untested on hardware |
| Quality guard (an app holding the AirPods mic outside calls) | `Audio/QualityGuard`: names the non-call app once per app per hour; diagnostics list every session on the AirPods mic | built, untested on hardware |
| Walk-away lock (opt-in): lock Windows when you leave wearing them | `Features/WalkAwayLock` (armed only when worn ≥60 s and connected to this PC; delay 10 s–2 min; input, call, sleep and scanner-stall guards) + `LockWorkStation`; Settings → Security | built, untested on hardware |
| Move to This PC (worn elsewhere + PC plays) | SwitchAdvisor + notification | built, untested |
| Low battery alerts | `LowBatteryMonitor` | built |
| Battery history, "About 2 h 10 min left", 24 h chart | `Battery/BatteryHistory` (week, `battery-history.json`), `BatteryEstimator` (drain per pod from step-to-step timing, hidden until 2 measured steps), `BatteryChart`; UI `Ui/BatteryInsights` + `BatteryChartView` (preview: `docs/design/battery-chart-*.png`) | built, untested on hardware |
| Windows notifications (toasts) | Microsoft.Toolkit.Uwp.Notifications, fallback to own HUD | built; **owner's PC reports notifications "off"** (Windows setting/Focus/policy), so it falls back |
| Install for this user, Start menu, Settings → Apps, uninstall | `Installer.cs` (HKCU only) | installed copy confirmed running |
| Update check (daily, GitHub Releases) + one-click update | `Updater.cs`, `ReleaseInfo` | release flow confirmed for v0.4.1 |
| Apple-only Bluetooth filter | `BluetoothFilter` config, on by default | perf figures look fine (11.6 adverts/s, AirPods every ~172 ms, CPU 0.8 %) |
| Fluent/Mica Settings window, Acrylic cards, dark mode, focus ring, screen-reader labels | WPF Fluent theme + DWM | confirmed visually earlier; reorganised layout (30 Nov, "More" disclosures) untested on hardware |
| *Experimental, off by default:* slide clicker (stem press → → / ← in a PowerPoint slide show or presenter view) | media keys via `WH_KEYBOARD_LL` (own thread, swallowed only while a slide show is in front) + unhandled `WM_APPCOMMAND` via shell hook; `PresentationClicker`, `StemPressTest`; Settings → More → Experimental → Test stem press | built, untested: unknown which channel (if any) AVRCP presses use; every press is in the timeline |
| *Experimental, off by default:* Find My AirPods (warmer/colder meter per pod) | advert RSSI per pod (status bit 0x20), median-of-3 + 2 s / 6 s EMAs, −90…−40 dBm; `PodFinder`, `FindPodsWindow`, tray menu | built, untested |

## Settings window structure (since 30 Nov; preview `docs/design/settings-*.png`)

One scrolling page, modelled on the AirPods pane in macOS System Settings:

1. **Hero**: artwork, name, state, Connect/Disconnect.
2. **Battery**: rings, time left, 24-hour chart (`BatteryRow` + `BatteryInsights`).
3. *(no header)* everyday options: show battery when you open the case, automatic ear detection,
   connect automatically, move to this PC.
4. **Calls**: switch to call audio automatically, microphone in calls (AirPods / This PC), silent-mic warning.
5. **Security**: walk-away lock + delay (`SettingsWindow.WalkAway.cs`).
6. **Notifications**: low battery alerts, Windows notification settings.
7. **PodBridge**: update check, update status/Check now/Update, install/uninstall, open at login.
8. **More**, collapsed disclosures (`Disclosure` Expander style in the XAML): Sound quality (this PC's
   mic outside calls), Appearance (translucent cards, 3D artwork), Controls on your AirPods,
   Advanced features (driver), Experimental (slide clicker, stem press test, Find My AirPods).
9. **About** (version, model, Bluetooth name, artwork credit) and **Help** (set up different AirPods,
   Bluetooth settings, Copy diagnostics): always visible, so recovery never needs a disclosure.

Text is sentence case; capitals only for names (AirPods, PodBridge, Windows, GitHub, Find My,
Conversation Awareness). No HFP/A2DP in the UI. A new option goes in the group where people would
look for it; if it's technical or rarely changed, into a disclosure under More. Update
`docs/design/settings.html` with it and re-render (`node docs/design/render.js`).

## Architecture

```
src/PodBridge.Core      platform-free logic, all unit-tested (315 tests)
  Ble/       ProximityPairingParser, AirPodsModels, PresenceTracker, LidTracker, AdvertCadence,
             ModelSightings, BatteryMemory
  Features/  EarDetection, EarStateMerger, AutoConnect, LowBatteryMonitor, SwitchAdvisor
  Audio/     EndpointResolver, AudioModeController, MicWatchdog
  Calls/     CallDetector
  Updates/   ReleaseInfo (GitHub release JSON, version compare, daily policy)
  Aap/       AapCodec, AapSession (optional driver protocol, see "Driver" below)
src/PodBridge.App       WPF app
  AppController.cs   orchestrates everything (~1000 lines, should be split, see "Open work")
  Platform/  BleScanner, WindowsAudio (Core Audio COM), MediaSessions, RegistryWatcher,
             Notifications, Installer, Updater (+SingleInstance), Plumbing (config, log, autostart,
             mic usage), WindowsBluetooth, AapDriverTransport
  Ui/        SettingsWindow, StatusPanel (tray), ConnectCard (case card), Hud, BatteryRow/Ring,
             Artwork (frames/still), CardChrome (Acrylic), CardPlacement, Theme/*.xaml
tests/PodBridge.Core.Tests
driver/                 optional KMDF driver (parked, see below)
tools/icon, tools/render3d   app icon and 3D artwork generators
assets/3d/airpods_4.glb CC BY 4.0 model (credit in THIRD-PARTY-NOTICES.md)
```

Runtime files: config `%APPDATA%\PodBridge\config.json`; log, battery memory, battery history and update downloads
in `%LOCALAPPDATA%\PodBridge\`; installed copy `%LOCALAPPDATA%\Programs\PodBridge\PodBridge.exe`.
Command-line modes: `--background`, `--uninstall`, `--apply-update <target>`, `--wait-for-previous`,
`--updated`.

## AirPods advertisement findings (from the owner's diagnostics)

Apple manufacturer data, type `0x07`, plain variant only (prefix `0x01`, 25 bytes). The 17-byte
`0x06` variant is encrypted and must be ignored (misreading it saved a bogus model ID once).

- **Bluetooth name varies:** the same AirPods appear in Windows as "Ossian’s AirPods Pro - Find My"
  in one session and "Ossian’s AirPods Pro" in another (owner, 30 Nov; firmware adds the suffix for
  non-Apple hosts, not consistently). Always match with `EndpointResolver.BelongsTo`, which ignores
  the suffix; an exact match broke Connect, the case card ("not paired") and the walk-away lock in 0.5.2.
- **Model ID** bytes 3–4, always ends in `0x20`: Pro 3 = `0x2720`, AirPods 5 = `0x3620` (both
  confirmed), table in `AirPodsModels.cs` and the README. BTHENUM PID = byte-swapped ID (`2027`).
- **Status byte**: `0x20` = advertiser is the LEFT pod. For a pod OUT of the case: `0x02` = this pod
  in ear, `0x08` = other pod in ear (OpenPods mapping, confirmed). A pod IN the case uses the bits
  differently → `EarStateMerger` lets an in-case/charging pod speak only for itself. Both pods
  advertise alternately.
- **Lid byte** (payload byte 6): `0x08` = lid closed, `0x20` = advertiser is in the case (pods out
  of the case send `0x1x`, ignore for lid), `0x07` = a counter that changes per opening (wraps 7→0).
  One pod often lags behind the other by a second or more. The two pods' counters are **not** in
  sync (0.4.6 log: left #1 while right #2; left went 3 → 1 with the case closed), so 0.4.5's
  cross-pod counter ordering dropped real openings (no card for ~25 s). Since 0.4.7 `LidTracker`
  follows each pod on its own and uses the counter only to spot the other pod's late reports
  within a 3 s grace; it errs towards showing a card. The diagnostics timeline now shows its
  decisions (`LID OPENED → showing card`, `lid report ignored: …`). Only adverts at or above
  MinRssi feed it (`LidTracker.Feeds`, 0.4.9); raw lines show the signal.
- **Cadence**: ~127–375 ms with lid open, ~750 ms worn, keeps advertising ~4 s after lid close.
- Windows does **not** report a battery level for these AirPods (HFP battery property empty).
- Windows creates an "AAP Server" device node (`BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}_VID&0001004c_PID&2027`) with no driver.

Field captures are kept as unit tests (`FeatureTests.cs`, `LidAndConnectTests.cs`,
`EarStateMergerTests.cs`); add new captures the same way.

## Building, releasing, CI

- Build/test anywhere: `dotnet test`; Windows exe: `dotnet publish src/PodBridge.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out` (deliberately **not** compressed: see Decisions).
  WPF/WinRT build fine on Linux (`EnableWindowsTargeting`); the app can only run on Windows.
- **Release flow** (works since v0.4.1):
  1. bump `<Version>` in `src/PodBridge.App/PodBridge.App.csproj`, commit, push. CI uploads the exe
     as a run artifact (`PodBridge-win-x64`): that's how the owner tests builds before a Release;
  2. the owner publishes a Release on github.com with tag `vX.Y.Z` (target `main`);
  3. `.github/workflows/build.yml` (on `release: published`) builds on Windows, tests, and attaches
     `PodBridge.exe` and `PodBridge.zip`; installed copies get an update notification within a day.
     ≤0.4.7 updaters only know `PodBridge.exe` (~160 MB), 0.4.8+ download the zip (~65 MB).
- Latest published Release: **v0.5.3** (30 Nov; v0.5.2 also published, with the AirPods-name bug).
  CI stamps release exes with the tag's version (the csproj number only labels test builds), so
  the tag decides the version. Since v0.5.0/v0.5.1 shipped exes still labelled 0.4.10/0.4.11.
  Only the `release: published` run attaches files; a tag-push trigger used to race it (HTTP 404).
- `driver.yml` builds the driver on `windows-2022` (compiles cleanly at /W4 /WX; InfVerif fails to
  load on the runner, so the INF is unchecked). Node 20 deprecation warning on actions (harmless).
- Claude Code cloud sessions: branch pushes work; **tag pushes and release creation are refused
  (HTTP 403)** — that's why the owner publishes Releases. Don't work around it.

## Decisions (and why)

- **No admin, ever, for the main app.** Manifest `asInvoker`, guarded by a test.
- **No test-signing / driver work** for now (owner: "no test mode"). The AAP driver
  (`driver/`, `docs/advanced-features.md`) is parked: written, compiles in CI, never run. The app
  side (`AapSession`, Settings "Advanced features", off by default) stays dormant without it.
- **Exe no longer committed** (since 0.4.8, owner agreed). It's built uncompressed (compressed
  single-file unpacks every loaded assembly into private memory), ~160 MB, over GitHub's 100 MB
  file limit anyway. Old copies remain in history (~80 MB each).
- **No WinForms** (since 0.4.8): it was only the tray icon and the uninstall TaskDialog. Tray icon
  is Shell_NotifyIcon (`Ui/TrayIcon.cs`, notify-icon version 4, native menu, re-added when Explorer
  restarts); uninstall is a WPF dialog. The exe shrank from ~192 to ~160 MB.
- **One 3D artwork for every model** (owner's call): "AirPods 4" by Falah3D, CC BY 4.0, pre-rendered
  with three.js (no runtime 3D). Credit required in-app (Settings → About), README, notices.
- **Commits** as `oskub0t <184001172+oskub0t@users.noreply.github.com>` with
  `Co-Authored-By: Claude …`; no session links.
- Apple-style UX but Windows-native chrome (like Apple's own Windows apps); no SF Pro, no Apple art.

## Open work / next steps

1. **0.4.9 is published and confirmed** (owner, 28 Nov): a card on every lid opening, card on
   screen 110–320 ms after the advert, translucent case card, memory 292 MB WS / 179 MB private,
   CPU 0.4 % at rest. Still unverified: the uninstall dialog, and the updater's zip path (first
   exercised by the release after 0.4.9; ≤0.4.8 copies update from the plain exe).
   Small things seen in the last log: a "Connected" card auto-closes after 4 s even with the lid
   still open (iOS keeps it until the lid closes: owner to decide); Windows sometimes reports an
   advert at -127 dBm, its "no signal reading" placeholder (ignored, below MinRssi).
1b. **0.4.10** (30 Nov, not yet tested): Teams call where Windows listed only the AirPods' stereo
   "Headphones" endpoint, no "Headset" mic (hands-free part not connected); PodBridge still said
   "AirPods mic on". Now it warns instead (`AudioModeController.CallHasAirPodsMic`). Diagnostics
   show each active mic's level. Fixed: reopening the case 4–30 s after closing it dismissed the
   new card at once (the "no adverts" clock started from the previous, stale advert).
   **Missing AirPods mic, findings (0.4.10, 30 Nov):** every AirPods "Headset"/hands-free
   endpoint is "not present", only stereo "Headphones" is active. Not disabled. On this PC a
   profile that isn't connected shows exactly like that (all AirPods endpoints were "not present"
   when disconnected on 28 Nov). So the stereo (A2DP) link connected but the call (HFP) link
   didn't; nothing was deleted. Re-pairing fixes it (owner). Plan, in order:
   a. Owner test: PodBridge Disconnect → 5 s → Connect (KS one-shot, already built); and lid
      closed 10 s → reopen. Does either bring "Headset" back without re-pairing?
   b. Timeline: log when the AirPods mic appears/disappears, next to connects, ears and calls,
      to find the trigger (connected from the iPhone side? connected mid-call? HFP late?).
   c. If (a) works: auto-repair. Connected ≥10 s with no mic → reconnect, only when not in a
      call and nothing is playing, with a notice. In a call: a card "Fix mic" (≈5 s audio gap).
   d. If not: try toggling the Hands-free service (BluetoothSetServiceState) and check whether a
      standard user may; otherwise nothing left short of re-pairing (needs the case button).
   e. "High-quality calls" (laptop mic + stereo) makes a missing AirPods mic harmless.
   **1 Dec (0.5.3 log):** connected again with sound only (Headset "not present") during a Teams
   call; repair waited for the call. Disconnect requests are accepted, but worn AirPods reconnect by
   themselves (likely; 0.5.4 logs connects/disconnects with "N s after a disconnect request" to
   confirm). Open questions for the owner: does Windows Settings say "Connected voice, music" or only
   "music" when the mic is missing; does Windows' own Disconnect → Connect fix it; does it happen with
   the iPhone's Bluetooth off (iPhone holding the call link?).
   **Owner test (1 Dec): with the iPhone's Bluetooth off, the AirPods connected to the PC with
   their mic.** So the iPhone most likely holds the AirPods' call (hands-free) link; one trial, to
   be repeated. iPhone fix: Settings → Bluetooth → AirPods ⓘ → Connect to This iPhone → "When Last
   Connected to This iPhone". The no-mic notice now mentions the iPhone.
   Case card: kept when the lid closes while connecting or with an AirPod in an ear (0.5.4);
   Connect gives a notice when no card is open, and another if it hasn't connected after 15 s.
   "In a call" = a call app holds a mic (Windows privacy record). New Teams also holds it in its
   device-settings meter / pre-join screen → false calls. Choosing Music in the tray now marks it
   "not a call" until the app releases the mic (`_notACall`).
   **Update (0.4.11):** a reconnect brought the mic back (owner); afterwards the AirPods' Headset
   endpoints were "unplugged" (driver present) instead of "not present". PodBridge's Disconnect
   "didn't work": its result was ignored; now logged per driver in the timeline plus a notice
   when refused. `MicHeal`: connected ≥8 s without mic → if the Headset endpoint is unplugged,
   KS reconnect (no audio gap); if not present, only logged for now. Next: once the timeline shows
   whether KS disconnect is accepted, add the full disconnect → connect cycle (outside calls).
   Also 0.4.10 showed "BLE running: False" with no warning: Windows stopped the watcher cleanly
   and nothing restarted it. Now restarted within 5 s (`BleScanner.Restart`), logged.
   Watch: private memory 179 MB after start (28 Nov) vs 277 MB after ~2 days (30 Nov); ask for
   another reading before suspecting a leak (cards are new windows each time).
2. **Memory**: 0.4.6 reported 460 MB working set, 268 MB private, only 6 MB .NET heap, GPU tier 2.
   0.4.8 (uncompressed, no WinForms) measured: **302 MB WS / 186 MB private** (−34 % / −31 %),
   CPU 1.3 % while flipping the lid. Still loaded but probably avoidable: System.Drawing.Common,
   GdiPlus, Net.WebClient, Serialization.Formatters, ConfigurationManager — likely pulled in by
   Microsoft.Toolkit.Uwp.Notifications (could be replaced with the WinRT toast API directly).
3. **Notifications show "off"** on the owner's PC; verify in Windows Settings → Notifications.
4. **Split `AppController`** (connection, ears/lid, cards, calls, updates, diagnostics).
5. Ideas not started: global shortcuts, iPhone media/battery via BLE (AMS); exact 1 % battery by
   decrypting adverts with a key fetched once elsewhere (owner asked about it, 30 Nov).
6. Code signing (SignPath Foundation, free for OSS) to avoid SmartScreen/AppLocker issues.
7. Optional: history clean-up of committed exes; bump GitHub Actions to Node 24 versions.

## Asking the owner for data

The owner tests on Windows and pastes **Settings → Copy Diagnostics**: performance, endpoints,
config, raw adverts, and a timeline of ears/lid/ear-detection actions. Most fixes so far came
from that output; ask for it (or a specific section) rather than guessing. The work laptop blocks
unsigned PowerShell scripts: give paste-in one-liners instead.
