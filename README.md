# FanControl.NzxtHubLite 0.2.0-beta.2

Fan speeds and RPM for the NZXT Control Hub Lite in the H6 RGB+. Designed for x64 Fan Control on Windows with SignalRGB handling lighting. No CAM, Python, or background bridge is required to run the plugin.

**Experimental.** Automated tests use simulated HID reports and the real Fan Control plugin libraries. Physical fan response, channel mapping and simultaneous use with SignalRGB still need a Windows hardware test. Use this build for case fans only. Keep CPU cooling and pump control independent.

## Install

1. Save your Fan Control configuration. Exit CAM from the system tray and turn off its automatic startup for the test. Close any other software that sets speeds on this hub. In SignalRGB, leave lighting enabled and disable its fan control or Cooling feature if enabled. If SignalRGB currently manages other essential cooling, arrange separate control for those devices before disabling Cooling.
2. Download the install ZIP (`FanControl.NzxtHubLite-<version>.zip`) from [GitHub Releases](https://github.com/omneex/FanControl.NzxtHubLite/releases), including prereleases. Extract it. In Fan Control, open **Settings → Install plugin** and choose **FanControl.NzxtHubLite.dll**. Restart Fan Control. If Windows blocks the DLL, check its source and use **Properties → Unblock → Apply** if available.
3. Look for **NZXT Hub Lite Fan** controls with paired RPM readings. With stock wiring, expect three groups. The front-right F360, bottom F360 and rear F120 each use one speed setting. Slot numbers may skip. Identify the groups by testing one at a time.

## First test

Keep the PC idle, watch temperatures and skip automatic calibration. Check that you have live RPM readings before changing speeds.

1. On one populated control, manually select 100%, wait for RPM to settle, then try 70% and return to 100%. Verify the intended fans physically change speed, RPM follows, other groups stay stable and the lighting effect keeps running.
2. Repeat for each populated control. Rename the controls to match their locations. Assign curves only after verifying each one. The plugin permits 0–100%, including speeds that may stop a fan. Choose a minimum you have verified keeps that group spinning.
3. If a fan unexpectedly stops, two controls affect the same group, readings freeze, or lighting breaks, stop the test. Restore full speed while the hub responds. If adequate cooling cannot be confirmed, shut down and revert to the previous setup.

**On reset, a detected timeout, or clean exit, the plugin attempts 100% on the connected fans it manages.** Reset waits for reported 100% duty, tries up to three successful writes one second apart, and logs a warning if confirmation is still missing. The plugin retains shutdown fallback until telemetry confirms the reset. After a five-second heartbeat gap, the plugin targets 100% until Fan Control supplies a fresh duty target for each managed fan. A crash, USB failure or denied access can leave fans at their last setting. No automatic CAM curve restoration is documented. Verify actual RPM and cooling after sleep or a restart.

## Troubleshooting

- **No controls** — Confirm the hub appears in Windows. In PowerShell run `Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -like '*VID_1E71&PID_2029*' } | Select-Object Status,FriendlyName`. This is the only supported USB ID. Use **Refresh sensors detection** after reconnecting.
- **Five blanks or missing groups** — Discovery waits for three connected groups or a shared two-second deadline. It preserves the five wire slot numbers and shows all five if none respond. Previously populated telemetry that reports all slots empty for three seconds triggers detection recovery after a five-second reconnect delay. Wait a few seconds, then refresh sensor detection. Do not assign a curve to a blank slot.
- **Fans stay at 100% after sleep** — Check live RPM and duty readings, then reapply the desired manual duty or curve so Fan Control sends a fresh target. If the fans remain at full speed, refresh sensor detection and check the tagged logs.
- **Works only with SignalRGB closed** — With CAM still closed, exit SignalRGB, refresh Fan Control and repeat the idle check. Then restart SignalRGB with Cooling disabled. If the problem returns, stop using the two apps together on this hub. The plugin requests shared access but cannot make another app share the USB device.
- **Logs** — Look for `[NzxtHubLite]` in `log.txt` or `service_log.txt` beside FanControl.exe. The device count, HID sizes, first valid status, populated slots and any errors help diagnose problems. A lone ignored 67 01 followed by valid 67 02 can be normal. Include just the tagged lines, app versions and whether SignalRGB was open when reporting a problem.

## Remove

Set managed fans to 100% and check RPM. Exit Fan Control from the tray and stop its service if used. Remove only `FanControl.NzxtHubLite.dll` from Fan Control's Plugins folder or its subfolder, then restart Fan Control and its service if used. Restore your previous cooling controller and verify fan speeds. If returning to CAM, exit SignalRGB first.

## Source and build

Adapted from [Yi Min Yang's FanControl.NzxtHub](https://github.com/sceiler/fancontrol-nzxt/tree/5f94329746fb6314d9c8731b20c2cbee9d90365b) under the [MIT license](LICENSE). See [protocol notes and credits](docs/protocol.md). This independent project is unaffiliated with NZXT, SignalRGB and Fan Control.

From the source directory, use Python 3 and x64 .NET SDK 10.0.403, pinned by `global.json`. The reference script verifies a pinned Fan Control V284 download. Fan Control supplies both reference DLLs at runtime.

```sh
python3 scripts/prepare_references.py
dotnet build -c Release
dotnet test -c Release
python3 scripts/package.py
python3 -m unittest discover -s scripts -p 'test_*.py'
```

The packages and their SHA-256 checksums are written to `dist/`. Package checks cover the expected contents, checksums and repeatability under the same build environment. GitHub Actions uses Python 3.12 and runs the build, simulated-device tests and packaging checks on Windows and Linux.

## Publish a release

Commit the intended version in `Directory.Build.props`, update this README to match and push the tested commit to the repository. Create an annotated tag matching the version exactly, with a `v` prefix, and push the tag. The following commands publish version `0.2.0-beta.2`.

```sh
git tag -a v0.2.0-beta.2 -m "Release 0.2.0-beta.2"
git push origin v0.2.0-beta.2
```

The version tag push triggers CI. After both Windows and Linux builds, tests and package checks pass, the workflow publishes the Windows-built install and source ZIPs with their SHA-256 files. Versions with prerelease suffixes appear as prereleases. Branch pushes, pull requests and tags without a `v` prefix run CI without publishing.
