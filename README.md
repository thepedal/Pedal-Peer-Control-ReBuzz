# BTDSys PeerCtrl – ReBuzz Managed Machine Port

A faithful C# re-implementation of the classic **BTDSys PeerCtrl v1.5/1.6**
Buzz machine, written as a ReBuzz *managed machine*.

Original C++ source © 2002–2008 Ed Powley (BTDSys).  
This port carries the same BSD-style permissive licence.

---

## What is PeerCtrl?

PeerCtrl is a **general-purpose control machine** – it controls the parameters
of other machines in the session without producing any audio of its own.  
Classic use-cases include:

| Goal | How |
|------|-----|
| Drive several parameters at once from one slider | Add one assignment per target parameter on the same track |
| Smooth (glide) any parameter | Set the **Inertia** global parameter |
| Non-linear mapping | Draw a curve in the **Mapping** editor |
| MIDI CC → Buzz parameter | Assign a CC number per track |
| Hardware controller feedback | Enable **Feedback** – controller lights snap to saved positions on reload |
| Endless rotary encoders (inc/dec) | Enable **Inc/Dec** mode on the MIDI panel |
| Tie tracks together | Enable **Slaved** on a track |

---

## Feature mapping vs. the original

| Original feature | Port status |
|---|---|
| Up to 255 tracks | 64 tracks (configurable via `MAX_TRACKS` constant) |
| Global Inertia parameter | ✅ identical behaviour |
| Per-track Slaved parameter | ✅ identical behaviour |
| Per-track Value parameter (0–65534) | ✅ identical behaviour |
| Multiple assignments per track | ✅ full support |
| Piecewise-linear mapping curve | ✅ interactive WPF editor with Mirror/Invert/Reset |
| MIDI CC input (absolute) | ✅ |
| MIDI CC learn (click Learn, move control) | ✅ |
| MIDI CC inc/dec (CC 96/97) | ✅ |
| MIDI inc/dec wrap mode | ✅ |
| MIDI feedback output | ✅ sends to all MIDI output devices |
| Ctrl Rate attribute (sub-tick updates) | Mapped to **Send Freq** attribute |
| Stop on Mute attribute | ✅ |
| Plugin interface (XY pad, Mixer GUI…) | Not ported – ReBuzz has native alternatives |
| bmx/bmxml state persistence | ✅ via `MachineState` / XML serialisation |
| ImportFinished (rename fix-up) | ✅ |

---

## Parameters

### Global
| Name | Range | Default | Description |
|------|-------|---------|-------------|
| Inertia | 0–1280 | 0 | Glide time in ticks/10. 0 = off; 10 = 1 tick; 1280 = 128 ticks |

### Track (per track)
| Name | Range | Default | Description |
|------|-------|---------|-------------|
| Slaved | 0/1 | 0 | When 1, this track mirrors the previous track's Value |
| Value | 0–65534 | 32767 | The 0–100% value sent through the mapping to the target parameter |

### Attributes (in Assignment Settings dialog)
| Name | Range | Default | Description |
|------|-------|---------|-------------|
| MIDI Inc/Dec Amount | 0–65534 | 1024 | Step size for endless-encoder CC 96/97 messages |
| Send Freq | 0–64 | 2 | How often (in Work() calls) inertia is pushed out. 0 = tick only |
| Stop on mute | 0/1 | 0 | When 1, no control changes are sent while the machine is muted |

---

## Assignment Settings dialog

Open with **right-click → Assignment Settings…**

The dialog shows one instance at a time; opening it again while it is
already visible brings it to the front.

### Track selector

Tracks that already have assignments are shown in **bright green**.
Empty tracks are shown in the default colour. This lets you see at a
glance which slots are free before adding a new assignment.

Each track entry also shows what the track controls, e.g.
`Track 1 – PGain_12_ab / Volume [tr 0]`. By default this is the first
assignment on the track that has a target machine.

To name a track yourself, type in the **Label** box under the dropdown
(e.g. `Track 1 – Drum bus level`). Clear the box to go back to the
automatic label, which is shown greyed-out in the empty box. Custom
labels are per track, are saved with the song, and are restored by
**Cancel** like every other change made in the dialog. Songs saved with
earlier versions load unchanged and simply use the automatic labels.

Machines in the Machine dropdown are listed **alphabetically**.

### Adding assignments

**Add** on an empty track creates a blank assignment. On a track that
already has assignments, the new one starts with the same Machine,
Parameter, target Track and MIDI CC settings (controller, channel,
Feedback, Inc/Dec, Wrap) as the last assignment in the list, so you
only need to change what differs. The mapping curve is not copied; a
new assignment always starts linear.

### MIDI Learn

1. Select an assignment in the list.
2. Click **Learn** (turns red).
3. Move a knob or fader on your hardware controller.
4. The Controller and Channel fields update automatically.

### Keyboard navigation in dropdowns

After selecting an item with the mouse, you can immediately use:
- **Arrow keys** – move one item at a time
- **Page Up / Page Down** – jump a page at a time
- **Enter** – confirm selection
- **Escape** – close the dropdown

### Mapping curve editor

- **Left-click** on empty canvas → adds a control point
- **Drag** an existing point → moves it
- **Right-click** on a point → removes it (endpoints are locked)
- **Right-click** on empty canvas → context menu with:
  - **Mirror** – flip the curve horizontally
  - **Invert** – flip the curve vertically
  - **Reset to linear** – restore the default straight line

The default mapping is linear: `Value=0 → 0%` of parameter range,
`Value=65534 → 100%`. The curve is always drawn, including for a
mapping that has never been edited (v1.5.3).

### Value follows the target

If a track has exactly one assignment, its **Value** moves along when the
target parameter is changed some other way: by its own slider, a pattern
or a preset (v1.5.6). A saved song then reloads as you left it, instead
of the target jumping back to an older Value.

Value stays put on tracks with several assignments (it can't match them
all), on slaved tracks and the track they mirror, during an Inertia
glide, and while Assignment Settings is open. If the mapping curve can't
reach the target's value, Value goes to the closest point. The move is
not recorded into patterns.

### MIDI Feedback

Enable **Feedback** on an assignment to keep the hardware in step with
the target parameter. The controller is updated whenever the parameter
changes, whether from Peer Control's own Value, the target machine's own
slider, a pattern or a preset (v1.5.5; earlier versions only reacted to
Peer Control's own Value). Positions are also sent when a song loads.

While you turn a knob nothing is sent back to it, so it doesn't fight
your hand.

Feedback goes to **all** MIDI outputs. Outputs ticked in ReBuzz's
preferences are sent through ReBuzz; the others are opened by Peer
Control. If an output can't be opened, a line appears in ReBuzz's debug
console.

> **BCR2000 note:** use the BCR2000 in **absolute CC mode** (0–127).
> The **Inc/Dec** option is for Doepfer Pocket Dial-style endless
> encoders only (CC 96/97 protocol).

---

## Recording controller moves (v1.6.0)

**Right-click → Record CC Moves** arms the log. It is one switch for the
whole song: every Peer Control shows the same tick and all of them are
recorded into the same files. It is saved with the song.

**With the Hard Disk Recorder**, press **Record**, then start the song
(F5 or F6). The files are saved next to the audio with the same name:
`song-0001.wav` gets `song-0001.cc.csv`, `.cc.mid` and `.cc.json`. Time
zero is the first sample of the audio file, so the silence before you
pressed Play is counted too. **Record Loop** works the same way. The two
Render buttons are not logged.

**Without it**, a log runs from Play to Stop and is saved in
`Music\ReBuzz Recordings`.

**Show Last CC Recording...** opens the folder. A line in ReBuzz's debug
console says how many moves were saved and where.

| File | Contents |
|------|----------|
| `.cc.csv` | One row per move and target. First a `start` row for every assignment, with its value when the recording began |
| `.cc.mid` | The CC messages with the song's tempo, starting positions first. Put it at the same start point as the audio in a DAW |
| `.cc.json` | What each control does (curve, range, inertia) and the song position and tempo over time |

Columns of the `.cc.csv`:

| Column | Meaning |
|--------|---------|
| `time_s`, `sample` | Position in the audio file from which the move is heard |
| `clock_s` | Real time, for the speed of a gesture. Audio is made one driver buffer at a time, so several quick moves can share a `sample` |
| `song_tick`, `bpm`, `tpb` | Song position and tempo. The tick is empty while stopped |
| `event` | `start`, `play`, `stop`, `cc`, or `glide` (a step of an Inertia glide that a controller started) |
| `channel`, `cc`, `cc_value` | The MIDI message |
| `peer`, `track`, `value_pct` | The Peer Control, its track (as numbered in Assignment Settings) and the Value asked for |
| `target`, `target_value`, `target_text` | The parameter, the value it was given, and for `start` rows its text |

Only controllers that are assigned in a Peer Control are recorded. Moves
made with the mouse or by patterns are not. While recording, the `.cc.csv`
is saved every 10 seconds. Don't mute every Peer Control during a
recording: the log takes its timing from them.

If a later ReBuzz changes the Hard Disk Recorder so that it can't be
followed, the log still runs from Play to Stop.

Songs from earlier versions open unchanged, and songs saved by v1.6.0 open
in v1.5.7.

---

## Inertia

When **Inertia** is non-zero, every value change is interpolated over
`Inertia / 10` ticks, using the host's `SamplesPerTick`. Peer Control
doesn't need to be connected to anything for this (v1.5.7; in earlier
versions Inertia only worked with a connection to the Master).

Setting **Inertia = 0** in a pattern immediately snaps all tracks to
their target values.

---

## Building

### Prerequisites
- `dotnet` CLI ≥ 10.0
- ReBuzz installed at `C:\Program Files\ReBuzz`
  (adjust `ReBuzzDir` in `Directory.Build.props` if different)

### Steps

```powershell
cd PeerCtrl
dotnet build -c Release
```

Run as Administrator so the post-build step can copy the DLL to
`C:\Program Files\ReBuzz\Gear\Generators\`.

---

## File overview

| File | Purpose |
|------|---------|
| `PeerCtrl.cs` | Machine class, track state, data structures, inertia, MIDI |
| `CcLog.cs` | Recording of controller moves, lined up with the Hard Disk Recorder |
| `CcFiles.cs` | Writes the `.cc.csv`, `.cc.mid` and `.cc.json` files |
| `SettingsWindow.xaml` | Placeholder XAML (excluded from compilation) |
| `SettingsWindow.xaml.cs` | Full code-only settings dialog + `CurveCanvas` + `DarkCombo` |
| `PeerCtrl.csproj` | .NET 10 / WPF project |
| `Directory.Build.props` | Sets `ReBuzzDir` for the project |

---

## Licence

BSD 3-Clause (matching the original BTDSys source code).

```
Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

* Redistributions of source code must retain the above copyright notice,
  this list of conditions and the following disclaimer.
* Redistributions in binary form must reproduce the above copyright notice,
  this list of conditions and the following disclaimer in the documentation
  and/or other materials provided with the distribution.
* Neither the name of BTDSys nor the names of its contributors may be used
  to endorse or promote products derived from this software without
  specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
ARE DISCLAIMED.
```
