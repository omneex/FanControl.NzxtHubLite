# NZXT Control Hub Lite protocol and evidence

This is an experimental fork of [FanControl.NzxtHub 0.1.1 by Yi Min Yang](https://github.com/sceiler/fancontrol-nzxt/tree/5f94329746fb6314d9c8731b20c2cbee9d90365b). The original controller uses PID 2022. This build opens only VID 1E71, PID 2029, with separate sensor IDs under `nzxt/2029/`.

## What is known about the H6 RGB+

- [NZXT specifications](https://support.nzxt.com/hc/en-us/articles/50703726953755-H6-2026-Specs) list two 8-pin fan groups and a separate 4-pin channel. The two F360 RGB Reverse units each have three fans on a shared control. The rear F120 RGB is the third group.
- [Vincenzo Puzone's liquidctl change](https://github.com/liquidctl/liquidctl/pull/929/files) adds the Lite USB ID to the existing five-slot Control Hub protocol without changing its fan packet format. The [author reported PWM operation with CoolerControl](https://github.com/liquidctl/liquidctl/pull/929). The proposal was closed without merging. That test covered the protocol. Windows and SignalRGB remain unverified.
- The mapping of numbered slots to physical locations is unverified. Discovery waits for three connected groups or a shared two-second deadline across devices. The plugin keeps all five wire offsets, shows the populated slots and preserves their original bit positions. If none are populated at the deadline, all five slots remain visible for recovery. A sensor refresh repeats detection.

## Further sources used by the upstream plugin

- [liquidctl Control Hub driver, commit 292dc561](https://github.com/liquidctl/liquidctl/blob/292dc561361cfbc0cdee155c26662131fe160989/liquidctl/driver/control_hub.py)
- [liquidctl Control Hub tests and capture notes](https://github.com/liquidctl/liquidctl/blob/292dc561361cfbc0cdee155c26662131fe160989/tests/test_control_hub.py)
- [liquidctl shared SmartDevice2 report tests](https://github.com/liquidctl/liquidctl/blob/292dc561361cfbc0cdee155c26662131fe160989/tests/test_smart_device2.py)
- [Camless Control Hub driver, commit 3fb88e81](https://github.com/kleju13/camless/blob/3fb88e81a20df862d52a2becb8eae888e94f524d/src/drivers/control_hub.rs), which reports hardware testing of fan duties and lighting and cites CAM 4.76.6 USB captures.
- [Fan Control public plugin contract](https://github.com/Rem0o/FanControl.Releases/wiki/Plugins), verified against the public types of the actual V284 `FanControl.Plugins.dll`.
- [HIDSharp upstream](https://github.com/SeekHisKingdom/HIDSharp). The V284 modern host ships version 2.6.4 targeting .NET Standard 2.0.

This is an independent C# implementation of the documented packet fields. It does not embed or run those upstream controller drivers. The status test fixture reuses hardware report data from liquidctl's shared-format test, with identity bytes redacted. The fixture comes from another device. The capture originates from [liquidctl issue #292](https://github.com/liquidctl/liquidctl/issues/292#issuecomment-786876335). Upstream set the connected fan mode to PWM, and this project's test redacts identity bytes. Credit to the liquidctl authors and contributors. Their repository's [GPLv3 license](https://github.com/liquidctl/liquidctl/blob/292dc561361cfbc0cdee155c26662131fe160989/LICENSE.txt) remains available upstream.

## Transport and initialization

Fan commands and the documented fan-status layout use 64 bytes, with the numbered report ID at byte zero. Do not prepend an additional zero byte. HID descriptor capacities describe the **maximum** report length, including the report ID. The fan payload can be shorter ([Microsoft HIDP_CAPS documentation](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidpi/ns-hidpi-_hidp_caps)).

The regular hub was observed with 512-byte HID capacities. The Lite plugin accepts input and output capacities of at least 64, allocates the full advertised input size and parses only received bytes. HidSharp handles Windows output padding.

The plugin sets HidSharp's Exclusive option to false. It listens for 750 ms before enabling fan reports and skips both initialization commands if an active fan is already reporting. A working shared handle depends on other software and Windows. There is no coordination protocol with SignalRGB. Leave its [Cooling feature](https://docs.signalrgb.com/developer/plugins/fan-control/) off for this hub.

| Operation | Prefix (hex), zero padded to 64 bytes |
| --- | --- |
| Enable periodic fan reports at 0.5 s | `60 02 01 e8 01 01 e8 01` |
| Detect fans / enable hub fan reporting | `66 01` |
| Set one port's duty | `62 01 MASK D1 D2 D3 D4 D5` |

For zero-based port `i`, `MASK = 1 << i` and duty `Di` is written at offset `3 + i`. Other duty bytes are zero but their mask bits are clear, so those ports are not targeted. Duty is an integer percentage from 0 to 100. The plugin sends changes after a valid connected status. It suppresses writes to targets already confirmed by fresh telemetry, including the first target and a confirmed failsafe, and retries unchanged, unconfirmed targets at most once per second during normal operation.

No firmware upload, flash, lighting or accessory-configuration commands are sent. Firmware/LED queries are unnecessary for fan control and omitted.

## Status

Only complete `67 02` reports are accepted.

| Field | Offset for zero-based port i |
| --- | --- |
| Connection/control mode | `16 + i`: 0 absent, 1 DC, 2 PWM |
| RPM | little-endian uint16 at `24 + 2*i` |
| Observed duty | `40 + i` |

The liquidctl Control Hub test includes a captured **`67 01`** packet but rewrites its prefix to `67 02` in its test. That does not prove the two layouts are interchangeable. This implementation **rejects `67 01`** and waits for the periodic `67 02` report used by both upstream drivers. A firmware that never provides it requires actual report evidence before extending the parser. A malformed report cannot refresh the three-second telemetry timer. The first unexpected fan report per connection logs only a two-byte prefix and byte count.

## Fallback limits

No source inspected documents an automatic/BIOS hand-back command or a stored thermal curve for this hub. Reset and clean shutdown therefore use 100% on previously claimed ports. A software watchdog cannot protect against process termination, power loss or an unusable USB connection. The hub's own behavior in those scenarios must be checked on hardware. Autonomous recovery remains unverified.

The timeouts are three seconds without valid reports and five seconds without a Fan Control heartbeat. A running worker tries to set previously managed, last-reported connected slots to 100%. After a heartbeat timeout the worker targets 100% for each previously managed slot until Fan Control sends a fresh duty target for that slot and the heartbeat is current. Reset attempts at most three successful 100% writes, spaced by at least one second, awaiting later telemetry confirmation of duty. After an additional second without confirmation it logs one warning and retains ownership for a final shutdown fallback or late confirmation. A later connected report confirming 100% completes the reset and releases ownership. Actual RPM and cooling still require a physical check.

After previously populated telemetry, three seconds of continuous valid all-empty reports trigger a reconnect and fan detection recovery. A populated report clears the empty timer. USB errors, stale reports and sustained empty reports all use the five-second reconnect delay. The worker passively listens on each new handle, uses the documented fan initialization if needed, and requires a fresh connected status before sending duty commands. Empty slots are never targeted.

## Verification record

- The upstream maintainer's working controller was the **regular** hub, USB ID 1E71:2022. Their result applies to that device.
- Beta.1 was compiled for x64 .NET Standard 2.0 using the official V284 references. Automated tests ran with V284 and [V289](https://github.com/Rem0o/FanControl.Releases/releases/tag/V289) plugin and HidSharp assemblies on Linux x64, with simulated USB reports. Tests include sparse slots, startup with and without existing telemetry, unrelated reports, speed changes, reset, stalled inputs, reconnect and close.
- No physical Lite hub, Windows Fan Control process or SignalRGB session was available. Record the hub firmware, app versions, observed group mapping and whether RPM and lighting remain stable after startup, sleep and exit when testing on hardware.

### Physical verification record (pending)

| Check | Observation |
| --- | --- |
| Hub model, USB ID, firmware | Pending |
| Windows, Fan Control, SignalRGB and plugin versions | Pending |
| Actual slot numbers, physical fan groups, 100% and 70% RPM | Pending |
| Fan Control starts first, SignalRGB Cooling disabled | Pending |
| SignalRGB starts first, Cooling disabled | Pending |
| Sleep/wake, heartbeat recovery and USB reconnect | Pending |
| Reset confirmation, clean exit, remaining cooling and lighting | Pending |
