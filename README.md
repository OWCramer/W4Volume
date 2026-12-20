<img src="icon-preview.png" width="96" align="right" alt="W4Volume icon">

# W4Volume

A small Windows tray app for the **HiBy W4** USB DAC/amp.

The W4 handles its own volume, so the Windows volume slider and volume keys normally do nothing to it. W4Volume fixes that, and it also replaces HiByUSBMaster's "now playing" display.

- **Volume keys work.** Your Windows volume for the W4 (volume keys, taskbar slider, Volume Mixer) controls the W4's on-device preamp: 0% is −60 dB, 100% is 0 dB, and 0% or mute is near-silent.
- **Now playing on the W4's screen.** Artist, title, progress and album art come from Windows' media controls, so they work with Apple Music, Spotify, browsers and more. Art is center-cropped to the W4's 200×200 cover.
- **Safe to unplug.** It resets the W4 to 0 dB when you exit, sign out or shut down. Use **Release W4** in the tray menu before unplugging it to use elsewhere, because the W4 remembers its preamp level.
- No installer and no admin rights. It's a single small `.exe`.

> Unofficial. Not affiliated with or endorsed by HiBy. The protocol was worked out by watching what HiByUSBMaster sends to the W4. Use at your own risk.

## Requirements

- Windows 10 or 11, 64-bit
- A HiBy W4 connected over USB, in UAC (USB audio) mode
- On the W4, **Settings → Equalizer** must be **Custom**. W4Volume selects it automatically on every volume change. Keep Custom's EQ bands flat unless you want EQ.

## Usage

Run `W4Volume.exe`. It sits in the tray. Right-click the icon for:

| Menu item | What it does |
|---|---|
| Show now playing on W4 | Turns sending track info and artwork on or off |
| Release W4 (reset to 0 dB) | Hands the W4 back at 0 dB before you unplug it; click again to take control back |
| Start with Windows | Adds or removes a per-user autostart entry |
| Exit | Resets the W4 to 0 dB and quits |

**Recommended setup:** set Windows volume to 100%, set the W4's own volume (its buttons) to the loudest level you'd ever want, then use only the Windows volume controls.

Command-line options:

```
W4Volume.exe --min -60 --max 0   dB values at 0% and 100% Windows volume (defaults shown)
W4Volume.exe --set -12           send one preamp value and exit (testing)
```

Settings are stored in `HKCU\Software\W4Volume`. A troubleshooting log is written to `%TEMP%\W4Volume.log`.

Don't run HiByUSBMaster at the same time, or both will send track info to the W4.

## Audio quality

The preamp is digital gain in the W4's processor. Down to about −30 dB the loss of resolution is below what the DAC can reproduce. For best results, set the W4's own volume so that your usual listening level sits in the upper half of the Windows slider.

## Building

Nothing to install. The C# compiler that ships with Windows (.NET Framework 4.x) is enough:

```powershell
.\build.ps1        # builds W4Volume.exe (and W4Volume.ico via make-icon.ps1 if missing)
```

## Protocol notes

HID interface `MI_02` (VID `32BB`, PID `0004`, usage page `FF32`) uses 62-byte feature reports with report ID 5:

```
byte 0      0x05
bytes 1-4   command (little-endian u32)
bytes 5-60  payload
byte 61     XOR of bytes 0-60
```

Each request is followed by a GetFeature that returns the same command, with a status in byte 5 (0 = OK).

| Command | Payload | Meaning |
|---|---|---|
| `0x00000007` | `03 <1/0>` | EQ mode: 1 = Custom (enables preamp), 0 = Off |
| `0x00000007` | `01 <i32>` | Preamp in 1/100 dB (tested −60 dB … +0.35 dB) |
| `0x00000006` | – | Protocol version (reply: 2.0) |
| `0x10000020` | – | Media capabilities (cover width/height at reply bytes 27–30) |
| `0x10000030` | 24 bytes | Authentication challenge. The device signs it, and HiByUSBMaster checks the signature; W4Volume skips that check. |
| `0x10000021` | `<field u8><len u32><utf8>` | Track text: 0 = artist, 1 = title |
| `0x10000022` | `<pos ms u32><dur ms u32>` | Playback progress |
| `0x10000023` | `03 <size u32> … <w u16 @15><h u16 @17>` | Start cover; reply byte 6 = transfer id |
| `0x10000024` | `<id u8><index u16><52 bytes>` | Cover JPEG chunk |
| `0x10000025` | `<id u8>` | Finish cover |

`0x1000000B` and `0x0000000A` are part of HiByUSBMaster's session start and are replayed as-is.

The other HID interface (`MI_03`) is input-only consumer control: the W4's buttons reaching Windows as media keys.
