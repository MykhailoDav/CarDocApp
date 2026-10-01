# CarDoc.PidScanner

A console utility that hunts for **undocumented manufacturer parameters** on a live car: it asks
every control module in turn for every identifier in a window and writes down exactly what came
back, one CSV row per request.

Standard OBD-II (mode `01`) is a small, fixed table. It says nothing about gearbox oil temperature,
DPF soot load, injector correction or rail pressure, because those live in manufacturer-specific
services — `21` (read local identifier) and `22` (UDS ReadDataByIdentifier) — at addresses the
standard never mentions. Finding them means asking every identifier and looking at who answers.
Doing that by hand in a terminal takes hours; this does it in minutes and keeps the evidence.

It also earns its keep a second way. It is a plain .NET console app that references
**CarDoc.Core directly**, so the day Core picks up a MAUI, Android, SQLite or UI dependency, this
project stops building. That failed build is the guard rail — the layering violation is caught by
CI, not by a reviewer.

---

## The transport: the same RFCOMM link, reached differently

The app talks to the adapter through `ClassicBluetoothTransport`, which is Android-only. A desktop
console cannot use it — and does not have to.

A paired Bluetooth SPP device is published by the operating system as an ordinary **serial device**:

| OS | Where the adapter appears |
|---|---|
| macOS | `/dev/tty.OBDII-SPPslave` (the name follows the device name, so `/dev/tty.OBDII-*`) |
| Linux | `/dev/rfcomm0`, after `rfcomm bind` |
| Windows | a COM port, e.g. `COM5` |

Writing bytes there puts them on **exactly the same RFCOMM channel** to exactly the same ELM327.
`SerialObdTransport` in this project is therefore not a different protocol or a simulation: it is the
same link, reached through the OS serial layer instead of through the Android Bluetooth stack.

It lives here, in the tools project, and **nowhere else**: `CarDoc.Core` must stay free of platform
I/O (that is what `IObdTransport` exists for), and the Android app has no tty to open. It obeys the
identical transport contract as every other implementation:

- the command is written **verbatim** — the caller already terminated it with a single bare CR
  (`Elm327Connection.CommandTerminator`); appending another one makes an ELM327 repeat the previous
  command, and a CRLF makes it go silent altogether;
- the answer is read **until the `>` prompt** — never by timeout, never line by line, because one
  logical answer can be several lines (multi-frame, or several modules replying);
- the adapter is **half-duplex**, so a `SemaphoreSlim` keeps exactly one exchange in flight.

Everything protocol-related is Core's and is reused, not re-implemented: the AT handshake comes from
`Elm327Initializer`, the ECU probe from `UdsClient`, the frame parsing from `ObdResponseParser`.

---

## Pairing the adapter on macOS and finding the tty

1. Turn the ignition on (engine running is better — see *Reading the results* below) and plug the
   adapter into the OBD socket. The adapter has no power until you do.
2. **System Settings → Bluetooth**, pair the device named **`OBDII`**, PIN **`1234`**.
3. Find the tty the pairing created:

   ```bash
   ls -1 /dev/tty.OBDII* /dev/cu.OBDII* 2>/dev/null
   # /dev/tty.OBDII-SPPslave
   ```

   Use the `tty.` name. (`cu.` also works; the difference only matters for modem control lines,
   which an SPP link does not have.)
4. If nothing appears, the adapter is paired but no serial port profile was created: remove the
   device and pair it again. A port that exists but refuses to open almost always means **another
   session still has it** — a previous run, or the phone.

On Linux: `sudo rfcomm bind 0 <MAC> 1`, then use `/dev/rfcomm0`.
On Windows: pair, then take the *outgoing* COM port from Bluetooth settings.

---

## Worked example

Start with a probe. It takes a few seconds and tells you which addresses are populated:

```bash
dotnet run --project tools/CarDoc.PidScanner -- \
  --port /dev/tty.OBDII-SPPslave \
  --probe-only
```

```
Opening /dev/tty.OBDII-SPPslave @ 38400 baud (Bluetooth SPP / RFCOMM via the OS serial layer) ...
  ok   ATZ       842 ms  ELM327 v1.5
  ok   ATE0       58 ms  OK
  ...
Ready: ELM327 v1.5, protocol ISO 15765-4 (CAN 11 bit, 250 kbps), 14.1 V at the adapter.
Probing 8 address(es) with 22 F1 90 ...

  ECU   verdict     detail
  7E0   answered    17 bytes: 5646314A5A...  [312 ms]
  7E1   answered    refused 0x31 - Request out of range (the ECU exists but does not know this identifier)  [58 ms]
  7E2   silent      nothing lives at this address  [1042 ms]
  ...
  Responding: 7E0, 7E1
```

> A `7F` reply means the module **exists** and answered — it understood the frame and refused this
> particular identifier. That is a **positive** probe result. Only `NO DATA` means nobody is there.
> Treating a refusal as a failure is how half a car's modules go undiscovered.

Then sweep the modules that answered, and keep the log:

```bash
dotnet run --project tools/CarDoc.PidScanner -- \
  --port /dev/tty.OBDII-SPPslave \
  --out scan-idle.csv \
  --service 22 \
  --headers 7E0,7E1 \
  --range 0000-00FF \
  --delay 60
```

Progress, the probe table and every hit go to **stderr**; the CSV goes to the file. stdout stays
clean, so the CSV can be piped or tailed while the scan runs (`tail -f scan-idle.csv`).

### Options

| Option | Default | Meaning |
|---|---|---|
| `--port <device>` | *required* | The serial device the paired adapter appears at. |
| `--out <file.csv>` | *required unless `--probe-only`* | Where the log goes. Flushed after every row. |
| `--service 21\|22` | both | Which manufacturer service to sweep. |
| `--headers 7E0,7E1` | `7E0`–`7E7` | Addresses to probe and sweep. |
| `--range 0000-00FF` | `00-FF` for `21`, `0000-00FF` for `22` | Identifier window, inclusive. A single value sweeps one identifier. |
| `--delay 60` | 60 ms | Pause between requests. |
| `--baud 38400` | 38400 | Line speed. |
| `--probe-only` | off | Stop after finding which modules answer. |
| `--help` | | Usage. |

**Why the service 22 default is only the low page.** A service 22 identifier is two bytes: the full
space is 65536 requests per module, about 70 minutes each, nine hours for eight modules. Sweep it in
windows you choose (`--range 2000-20FF`, `--range F100-F1FF`, ...) rather than all at once.

**Exit codes:** `0` success (a cancelled scan counts — it still flushed what it found), `1` bad
arguments, `2` the serial port could not be opened, `3` the ELM327 handshake failed, `4` the scan
itself failed.

**Ctrl+C stops cleanly.** The first press stops after the current request and unwinds through the
`finally` blocks; a second press kills the process. See *The ATCRA rule* below for why that matters.

---

## What the CSV columns mean

```
header,service,pid,kind,negativeCode,negativeDescription,byteCount,payloadHex,responseMs,rawResponse
7E0,22,F190,Data,,,17,5646314A5A...,312.4,7E8 10 14 62 F1 90 56 46 31 ...
7E1,22,0001,NegativeResponse,31,Request out of range (the ECU exists but does not know this identifier),0,,58.1,7E9 03 7F 22 31
7E1,22,21C4,Data,,,2,0B7A,57.9,7E9 05 62 21 C4 0B 7A
7E2,21,0C,NoData,,,0,,1042.7,NO DATA
```

| Column | Meaning |
|---|---|
| `header` | The address that was **asked** (the `ATSH` target). A module answers from an address 8 higher: ask `7E1`, hear `7E9`. |
| `service` | `21` or `22`, in **hex**, as it went on the wire. |
| `pid` | The identifier, in hex, without the service byte: two digits for service `21`, four for `22`. |
| `kind` | `Data` — a positive answer. `NegativeResponse` — `7F`, the module exists and refused. `NoData` — the bus is alive and nobody answered. `TransportError` — the request never reached the bus, so this identifier is still **unknown** and worth retrying. |
| `negativeCode` | The refusal code, hex, only for `NegativeResponse`. `31` = request out of range (the usual "I do not know that identifier"), `33` = security access denied (**the module knows it and is guarding it**), `78` = response pending, retry. |
| `negativeDescription` | The same code in words. |
| `byteCount` | How many payload bytes were decoded, with the service and identifier echo already stripped. |
| `payloadHex` | Those payload bytes. **This is the value.** |
| `responseMs` | Measured round trip. The bench adapter answers in ~56 ms; a much longer time usually means a multi-frame transfer or a retry. |
| `rawResponse` | The untouched adapter text, flattened to one line. The evidence — keep it. |

Rows for silent and refused identifiers are not noise to be filtered out: they are the proof that an
identifier *was tried*, which stops the next person from sweeping it again.

---

## Reading the results: a real parameter versus noise

A module will happily answer with a plausible-looking number that means something else entirely.
Nothing in a single scan proves you found a temperature. What proves it is **coherent change**.

1. **Scan twice, in different states.** One scan at idle on a cold engine, one after a few minutes
   of running (or at 2500 rpm, or with the air conditioning on), then diff them:

   ```bash
   ... --out scan-cold.csv    # engine cold, idling
   ... --out scan-warm.csv    # engine warm, or at 2500 rpm
   diff <(cut -d, -f1-3,8 scan-cold.csv) <(cut -d, -f1-3,8 scan-warm.csv)
   ```

2. **Judge what changed:**
   - **Constant in both** (`0000`, `FFFF`, `00`) — almost certainly not a live measurement. Padding,
     a configuration byte, or an unused slot.
   - **Changed randomly and wildly** — a counter, a buffer the module reuses, or a frame that got
     out of step. Re-read it; if it never repeats a plausible value, drop it.
   - **Changed the way the engine changed** — warmer engine, higher number; higher rpm, higher
     number; back to idle, back down. That is a **candidate**.
   - **Identical payload across many identifiers** — the module is echoing the same buffer. Noise.
3. **Sanity-check the scale.** Almost every OEM value is one of a handful of shapes:
   `A` (a raw byte), `A - 40` (°C), `(256*A + B) / 4` (rpm), `A / 2.55` (%), `(256*A + B) / 100`
   (bar, volts). If `0B7A` is 2938 and the engine is idling, `/4` gives 734 rpm — that is a
   tachometer. If no plausible scale lands in a sane range, it is probably not what you hope.
4. **Cross-check against a standard PID you already trust.** If a candidate tracks `0105` (coolant)
   exactly, you found the same sensor, not a new one — useful to know, not worth a tile.
5. **`33 security access denied` is interesting.** The module knows that identifier and is guarding
   it. It will not answer without a seed/key exchange, which this tool deliberately does not do.

The final confirmation is not done here. Add the candidate to the catalog with the formula `A` and
watch it move live in the app — see the next section.

---

## The workflow: scanner finds it, a human writes it down, the app shows it

```
CarDoc.PidScanner            a human                        CarDoc.Maui
──────────────────           ─────────                      ──────────
finds an identifier   ──►    adds one entry to       ──►    shows the parameter
that answers                 src/CarDoc.Core/                with NO code change
coherently                   Resources/oem-parameters.json
```

**No OEM PID may ever be hardcoded in C#.** Not in the app, not in Core, not in a switch statement,
not "temporarily". The scanner does not generate code and there is nothing to generate: the catalog
is data, and `OemParameterProvider` reads it, validates it and compiles each formula at load time.
The shipped catalog is empty on purpose — that is why the OEM screen currently hides itself, and it
is the correct behaviour, not a gap.

One entry looks like this (JSON has no comments; these are for you):

```jsonc
{
  "id": "renault.7e1.2221c4",   // stable id, referenced from a vehicle profile
  "manufacturer": "Renault",    // matched case-insensitively
  "vinPrefix": "VF1",           // optional; when set it decides on its own
  "ecuHeader": "7E1",           // the ATSH target - the module answers from 7E9
  "service": 34,                // DECIMAL: 34 = 0x22, 33 = 0x21. This is the classic mix-up.
  "pidHex": "21 C4",            // identifier bytes; spaces are ignored
  "byteOffset": 0,              // where the value starts inside the stripped payload
  "byteCount": 2,               // how many bytes it spans (A, B, C, D)
  "formula": "(256*A+B)/4",     // A B C D, decimal literals, + - * / and parentheses. Nothing else.
  "scale": 1.0,                 // value = formula * scale + offset
  "offset": 0.0,
  "name": "Оберти турбіни",     // display name, Ukrainian like the standard catalog
  "unit": "об/хв",
  "min": 0, "max": 8000,
  "category": "Engine"
}
```

Mapping a CSV row onto that entry:

| CSV | JSON |
|---|---|
| `header` = `7E1` | `"ecuHeader": "7E1"` |
| `service` = `22` (hex) | `"service": 34` (**decimal**) |
| `pid` = `21C4` | `"pidHex": "21 C4"` |
| `payloadHex` = `0B7A` | `"byteOffset": 0, "byteCount": 2`, then a formula over `A`=`0B`, `B`=`7A` |

Then: start with `"formula": "A"` (or `"(256*A+B)"`), no scale, no offset; open the OEM screen in the
app and watch the raw number move while the engine does something. Once you know the shape, write
the real formula, set `min`/`max`, and commit the JSON. **The app needs no rebuild of anything but
the resource** — that is the whole point of the pipeline.

A word on honesty: a parameter found this way is *unverified by construction*. The car answered a
number; nobody from Renault confirmed what it means. The UI presents these as experimental, and the
app never renders an empty tile for a PID the car does not support — the bench Espace, for instance,
has no fuel level (`2F`), no module voltage (`42`) and no oil temperature (`5C`), and pretending
otherwise with a dash is worse than not showing the tile at all.

---

## The ATCRA rule

A receive filter set with `ATCRA 7E9` silently hides the engine ECU, which answers from `7E8`. Every
standard `01xx` request then comes back as `NO DATA` on a perfectly healthy bus — in this tool, in
the app, and in whatever the next person plugs in. It survives until it is cleared or the adapter is
reset.

So the scanner always restores it with a **bare `ATCRA`**: on success, on exception, and on Ctrl+C
(which is why the first Ctrl+C does not kill the process, and why the restore is sent with
`CancellationToken.None`). If you ever see a run warn that it could not restore the filter, send a
bare `ATCRA`, or power-cycle the adapter, before the next session.

---

## Safety and bench notes

- **This tool only reads.** It sends `21` and `22` (read) and the `AT` housekeeping the handshake
  needs. It never sends `2E` (write), `2F` (actuator control), `31` (routine control) or mode `04`
  (clear DTCs). Sweeping read identifiers on a running engine is safe; those other services are not,
  and they are not here.
- **Do not scan while driving.** Park it. A sweep takes minutes of attention you do not have.
- **The engine should be running** for the diff in *Reading the results* to mean anything, and the
  adapter needs the ignition on to have power at all.
- **`--delay 0` is a trap.** The adapter answers in about 56 ms; hammering it produces garbage that
  looks exactly like an exciting discovery. 60 ms is the default for a reason.
- **A stale answer shifts everything.** If an exchange times out, the tool discards the receive
  buffer before the next request — otherwise every answer after it belongs to the request before it,
  which reads like a car full of undiscovered parameters.
- Verified hardware: FNIRSI OBD2, genuine ELM327 v1.5, Bluetooth Classic SPP only (not BLE, not
  Wi-Fi). Test car: Renault Grand Espace IV, 2010, 2.0 dCi, protocol 8 (ISO 15765-4, CAN 11 bit,
  250 kbps).
