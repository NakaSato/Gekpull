# 06 · Data formats and addressing

## 1. Formats

Each register row has one format. A multi-word format **owns** the rows after it: they show as continuation rows and
can't be given their own format. The same rule is used to decode the table, to compute plotted values, to group
rows and to lay out the simulator, so the four always agree.

| # | Format | Words | Numeric | Byte order applies | Display |
|---|--------|-------|---------|--------------------|---------|
| 1 | UInt16 | 1 | ✔ | — | 0–65535 |
| 2 | Int16 | 1 | ✔ | — | −32768–32767 |
| 3 | Hex16 | 1 | — | — | `0x1A2B` |
| 4 | Binary16 | 1 | — | — | `0001 1010 0010 1011` |
| 5 | UInt8Hi | 1 | ✔ | — | high byte, 0–255 |
| 6 | UInt8Lo | 1 | ✔ | — | low byte, 0–255 |
| 7 | Int8Hi | 1 | ✔ | — | high byte, signed |
| 8 | Int8Lo | 1 | ✔ | — | low byte, signed |
| 9 | Bcd16 | 1 | ✔ | — | 4 BCD digits, 0–9999; a nibble above 9 can't be decoded |
| 10 | Float16 | 1 | ✔ | — | IEEE 754 half precision |
| 11 | Int32 | 2 | ✔ | ✔ | |
| 12 | UInt32 | 2 | ✔ | ✔ | |
| 13 | Float32 | 2 | ✔ | ✔ | IEEE 754 single |
| 14 | Bcd32 | 2 | ✔ | ✔ | 8 BCD digits |
| 15 | UnixTime32 | 2 | — | ✔ | seconds since 1970 as `yyyy-MM-dd HH:mm:ss UTC` |
| 16 | Int64 | 4 | ✔ | ✔ | exact, not rounded through double |
| 17 | UInt64 | 4 | ✔ | ✔ | exact |
| 18 | Float64 | 4 | ✔ | ✔ | IEEE 754 double |
| 19 | Int48 | 3 | ✔ | ✔ | 48-bit two's complement |
| 20 | UInt48 | 3 | ✔ | ✔ | |
| 21 | UInt32M10 | 2 | ✔ | ✔ | Modicon Mod10: hi × 10⁴ + lo; hi 0–65535, lo 0–9999 |
| 22 | Int32M10 | 2 | ✔ | ✔ | Mod10, both registers signed: hi −32768–32767, lo −9999–9999 |
| 23 | UInt48M10 | 3 | ✔ | ✔ | Mod10 in 3 registers (×10⁸, ×10⁴, ×1) |
| 24 | UInt64M10 | 4 | ✔ | ✔ | Mod10 in 4 registers, exact (up to 65535 9999 9999 9999) |
| 25 | Ipv4 | 2 | — | ✔ | `192.168.1.10`; typed the same way |
| 26 | Mac | 3 | — | ✔ | `00:1A:2B:3C:4D:5E`; typed with `:`, `-` or nothing between bytes |
| 27 | String | 1–64 (per row) | — | ✔ (BADC/DCBA swap the bytes of each register) | ASCII, 2 characters per register; ends at the first NUL; unprintable bytes show as `·` |

- **Numeric** formats can be scaled, have alarms and be plotted. The others are shown as text.
- Mod10: the most significant register (first in ABCD and BADC, last in CDAB and DCBA) may go up to 65535; every
  other register must be 0–9999, else the value can't be decoded. Byte order works as for any multi-word value.
- A value that can't be decoded (invalid BCD, a Mod10 register above 9999, NaN) shows as `(not <Format>: 0x…)` and is not plotted.
- Coils and discrete inputs are always shown as 0/1.

### 1.1 About "28 formats"

Some poll tools count each format × byte-order combination separately, plus variants such as "Long Inverse" and
"Double Inverse". Gekpull keeps format and byte order as two settings instead:
- 27 formats;
- 4 byte orders for the multi-word ones;
- string length per row.

Together these cover every combination those tools list, plus Int48/UInt48, the Modicon "Mod10" formats used by some
meters, and IP/MAC addresses.

## 2. Byte order

| Name | Order of bytes A (most significant) to D | Also known as |
|------|------------------------------------------|---------------|
| ABCD | A B C D | big-endian, Modbus default |
| CDAB | C D A B | word swap ("Long Inverse") |
| BADC | B A D C | byte swap |
| DCBA | D C B A | little-endian |

For 48- and 64-bit values the same pattern is applied across three or four words: ABCD is fully big-endian, and DCBA is fully
little-endian. The order only applies to multi-word formats; for strings, BADC and DCBA swap the two bytes inside
each register.

## 3. Engineering values

`engineering = raw × scale + offset`, shown with 0–6 decimals or **Auto**.

- **Unit:** free text, shown after the value.
- **Alarms:** below a low limit or above a high limit; the row is highlighted.
- **Writes:** the reverse is applied, `raw = (value − offset) ÷ scale`, then the value is rounded and encoded in the
  format. The Write dialog shows what the device will read back after rounding.

## 4. Addressing

| Mode | Example (holding register at protocol address 0) | Use |
|------|--------------------------------------------------|-----|
| Protocol | 0 | What goes on the wire (0–65535) |
| PLC | 40001 | Modicon notation: a table prefix digit, then a 1-based address |

- The prefix digit is 0 for coils, 1 for discrete inputs, 3 for input registers and 4 for holding registers.
- PLC addresses have 5 digits for addresses up to 9999 (`40001`–`49999`), and 6 digits above (`400001`–`465536`).
- PLC mode accepts the prefixed form or a plain 1-based number when typing a start address.
- Address mode is **display only**: it is app-wide and saved in the workspace. Requests, the workspace file, MCP and
  the Traffic decoder always use protocol addresses.
- Typed addresses are checked: an invalid entry shows a validation error and changes nothing.

## 5. Register metadata

| Field | Description |
|-------|-------------|
| Alias (name) | e.g. "Voltage L1" |
| Unit | e.g. V, A, kWh |
| Group | business category; the table can show rows grouped under group headers |
| Comment | free text, shown in its own column |
| Text colour, background colour | `#RRGGBB` or `#AARRGGBB`, or chosen from swatches |
| Format, byte order, string length, scale, offset, decimals, alarm limits | as above |

Settings belong to the **address**, not to the row's position: they survive changes to the poll's start or count,
and are saved even for addresses currently outside the range.

## 6. Converter

A document (Ctrl+7) for working through these rules by hand:
- **Value → registers:** type a value, choose a format and byte order; shows the words in hex and decimal and the bytes
  on the wire.
- **Registers → value:** type words (hex or decimal); shows the value in every format.
- **Checksums:** for typed bytes, shows CRC16 (Modbus), LRC, 8-bit sum and 8-bit XOR. It also checks whether the last
  two bytes are already a valid CRC, and says which bytes they should be if not.
