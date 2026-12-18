# Philips earbud control protocol (TAQ2000)

Notes on the control protocol used by the Philips Headphones app, as observed on a **TAQ2000** (firmware V2.0.4.6, Bluetrum AB5716D chip, API V5.0). Shared for interoperability. Other models may differ.

## Transport

| | UUID |
|---|---|
| Service | `80727376-7380-8372-6965-688072797869` |
| Characteristic (read / write / notify) | `80727376-7380-8365-8665-667669658073` |

The UUIDs are ASCII text written as decimal byte values: the service spells "PHILIPSHEADPHONE".

- The earbuds use a separate Bluetooth LE address from the classic (audio) one. Their LE advertisements carry manufacturer data that starts with the last 4 bytes of the classic address, which is how to match the two.
- Enable notifications on the characteristic, write request frames with *write with response*, and replies arrive as notifications.
- The earbuds stop LE advertising while the control channel is connected.
- The same frames are also pushed on the classic **SPP** (serial port, `0x1101`) channel.

> **Do not write to service `FF12` (characteristics `FF14`/`FF15`).** That is the chip's firmware-update (OTA) channel.

## Frame format

```
FF 01 <len> 04 71 <cmd hi> <cmd lo> [data ...] <xor>
```

- `len`: total frame length in bytes, including the checksum.
- `xor`: XOR of every byte before it.
- Replies use the same layout; the value is in `data[0]` (byte 7).

Examples:

| | Frame |
|---|---|
| Get left battery | `FF 01 08 04 71 80 E2 E1` |
| Set game mode on | `FF 01 09 04 71 81 18 01 1A` |

## Commands

| Command | Get | Set | Value |
|---|---|---|---|
| Left battery | `80E2` | | ×10 = % |
| Right battery | `80E1` | | ×10 = % |
| Case battery | `80E3` | | ×10 = % |
| Charging | `80E0` | | bit 0 = left, bit 1 = right charging |
| Game mode (low latency) | `8117` | `8118` | 0 off, 1 on |
| Sound preset (EQ) | `8091` | `8092` | 0 Off, 1 Bass, 2 Voice, 3 Powerful, 4 Treble |
| Dynamic bass | `816D` | `816E` | 0 off, 1 on |
| Auto power-off | `80EC` | `80ED` | 0 never, 1 30 min, 2 1 h, 3 2 h, 4 4 h, 5 6 h |
| Firmware version | `8012` | | ASCII |
| Chip vendor / model | `8010` / `8011` | | ASCII |

Set commands carry the new value as one data byte. Read the value back afterwards to confirm it applied.

### Feature support

| Command | Meaning |
|---|---|
| `8110` | Feature flags 1 — bit 4: game mode supported |
| `8160` | Feature flags 2 — bit 5: dynamic bass supported |
| `8090` | EQ support (non-zero = supported) |
| `80EB` | Auto power-off support (1 = supported) |

### Notifications the earbuds send on their own

| Command | Meaning |
|---|---|
| `80E4` | Battery level changed (re-read the battery commands) |
| `80E7` | Charging state changed |
| `811D` | Game mode switched (value = new state), e.g. after a triple-tap on the left bud |
| `8188` | Media info changed |
