# 04 · Slave simulator

The simulator lets Gekpull act as one or more Modbus slaves, for testing masters (including Gekpull's own) without
hardware.

## 1. Network

| Property | Values | Status |
|----------|--------|--------|
| Transport | Modbus TCP, Modbus UDP, RTU over TCP, RTU over UDP, RTU (serial), ASCII (serial) | Implemented |
| | Modbus/TCP Security (TLS) | Planned (phase 6) |
| Bind address (network) | 127.0.0.1 (this computer only) or 0.0.0.0 (all interfaces) | Implemented |
| Port (network) | 1–65535, default 1502 | Implemented |
| Serial settings | port, baud, data bits, parity, stop bits | Implemented |
| Networks | several in parallel, each in its own tab with its own name, transport, port and slaves | Implemented |

- **Networks:** the toolbar's Simulator button opens the first network. **+ New network** adds one (named
  "Simulator N", on the next port no other network uses) and opens its tab; the **Network** list opens another
  network's tab; **Remove network** stops and removes one (never the last). Each network's lines in Traffic are
  tagged `SIM`, `SIM2`, `SIM3`, … so requests and answers pair within a network. Loading a workspace replaces all
  networks with the file's. Scripts' `sim.*` calls use the first network.
- **Start:** a TCP or UDP port that is already in use fails at once with an error, at bind time.
- **Stop:** closes the listener or port. Register values are kept.
- **Adding or removing a slave while running** restarts the network.
- **TCP:** any number of masters can connect at once; each is logged in Traffic when it connects and disconnects.
- **RTU over TCP:** same as TCP for connections; frames on the stream are split by function-code length, or by
  50 ms with nothing more arriving.
- **UDP and RTU over UDP:** one request per datagram; the answer goes to the sender.
- **RTU (serial):** frames are split by function-code length, or by silence (3.5 characters, at least 20 ms).
- **ASCII (serial):** a frame runs from `:` to CR LF; a new `:` restarts the frame, and bytes before `:` are dropped.
  Choosing ASCII sets 7E1 if the line was 8N1. The 1 s inter-character timeout is not enforced.
- On every serial framing (RTU, ASCII, RTU over TCP/UDP), a bad CRC/LRC counts as a comm error and gets no answer.
  A bad MBAP frame is logged and ignored.
- Unknown unit IDs get no answer, as a real bus would.

## 2. Slave engine

The engine is transport-independent: a request PDU and a unit ID go in, and a response PDU comes out (or nothing).
It serves the codes marked ✔ in the S column of [01 §3](01-standards-and-conformance.md#3-function-codes).

| Rule | Behaviour |
|------|-----------|
| Unit 0 | broadcast: every slave runs the request, none answers |
| Unknown unit | no answer |
| Listen-only (after 08/04) | everything except 08/01 is ignored and counted as "no response" |
| Out of range | exception 02; bad quantity or value: exception 03; unsupported function: exception 01 |
| FC23 | the write is applied before the read |
| FC22 | read-modify-write is atomic with respect to other masters |

## 3. Slaves

| Property | Description |
|----------|-------------|
| Unit ID | 1–247, unique |
| Register count | 1–10000 per table (addresses 0 to count-1); coils and discrete inputs have the same count |
| Tables | holding (4x), input (3x), coils (0x), discrete inputs (1x) |
| Identity | FC43/14 objects 0–6, FC17 server ID (empty = unit ID) and run indicator, FC07 exception status byte; edited under **Identity…** or MCP `sim_set_identity` |
| File records | FC20/21: files 1–65535 × records 0–9999, all 0 until written; storage is allocated per file on its first write. Not saved in the workspace. |
| FIFO queues | FC24 reads holding registers: the count at the pointer, the values after it |
| Counters | bus messages, comm errors, exceptions, slave messages, no response, events; listen-only flag |

### 3.1 Register rows

Each holding and input register has a row:
- name;
- comment, text colour and background (the master table's swatches, or `#RRGGBB`/`#AARRGGBB`);
- format (any of the 27, see [06](06-data-formats-and-addressing.md));
- byte order;
- string length;
- value;
- generator.

A multi-word format owns the rows after it, which are shown as continuation rows. A value is typed in the row's format,
or as hex.

### 3.2 Coils and discrete inputs

The **Coils (0x)** and **Discrete inputs (1x)** tabs show a grid of switches, 16 a row, labelled with the address in
the current address mode. Clicking one switches it. Master writes (FC05/15) show at once. MCP `sim_set_bits` sets
them too.

### 3.3 Master writes

- Writes from a master change the store and are shown at once.
- A register with a generator keeps it: the generator overwrites the master's value on its next tick (100 ms).
  Planned: a per-slave option so that a master write stops that register's generator.

## 4. Value generators

Generators run every 100 ms and write the register in its own format and byte order. Only numeric formats can
have one.

| Kind | Parameters |
|------|-----------|
| Ramp | min, max, duration, direction (increment/decrement), at the end: stay / repeat / ping-pong |
| Sine | amplitude, offset, period |
| Random | min, max |
| Easing | min, max, duration, direction, end behaviour, function |
| Script | a JavaScript expression or function body (§4.1) |

The 19 easing functions: Linear; In, Out and InOut variants of Quad, Cubic, Sine, Back, Bounce and Elastic. They
follow the common definitions (easings.net).

### 4.1 Script generator

A JavaScript expression computes the register's value on every tick (100 ms), in the register's format.

- **Text:** an expression (`50 + 20 * Math.sin(t)`), or a function body with `return` (several lines).
- **Variables:** `t` (seconds since the generator was set), `unit`, `address`, `prev` (the register's decoded value
  before this tick; `undefined` the first time or when it can't be decoded). `Math`, `Date`, `JSON` are there.
  `globalThis` keeps state between ticks, e.g. `globalThis.n = (globalThis.n ?? 0) + 1`.
- **Sandbox:** each register has its own Jint engine with no .NET access and none of the script API (`modbus.*`,
  `sim.*`, `log`). Each call may take at most 50 ms, 100 000 statements and 8 MB.
- **Result:** a number or a boolean (1/0), encoded like any generator value (integers round and saturate). Anything
  else, an exception or a limit is an error: the register keeps its last value and the Generator column shows
  `⚠ <reason>` until a tick succeeds. Text that doesn't compile is refused by the dialog's OK.
- **Dialog:** the preview runs the script in a fresh engine for 10 s at 0.1 s steps (with `prev` carried along) and
  shows the first error with its time.
- Saved in the workspace as the generator's `expression`. MCP `sim_set_generator` refuses the Script kind: MCP
  doesn't run JavaScript.

## 5. Fault injection

Each slave has a **Faults…** flyout. While any fault is on, the button shows ⚠ and the slave's header lists the
faults. Faults apply to requests addressed to that slave, not to broadcasts.

| Fault | Values | Effect |
|-------|--------|--------|
| Response delay | 0–10000 ms | the answer is sent this late (on a serial line, the line is busy meanwhile) |
| Drop 1 request in N | 0 = never, 1 = all | every Nth request gets no answer; logged as `[fault] unit U: request dropped` |
| Forced exception | 01–06, 08, 0A, 0B, or off | answered instead of serving the request, so nothing is written |
| … for addresses | from–to, both empty = every request | only requests for FC01–06, 15, 16, 22, 23 whose addresses overlap the range; functions without addresses get the exception only when no range is set |
| Corrupt checksum | on/off | answers get a wrong CRC (RTU) or LRC (ASCII); on MBAP framing, a length field one too big |

A slave in listen-only mode stays silent even with a forced exception. Faults are saved in the workspace, and set
from MCP with `sim_set_faults`.

## 6. Register maps

**Map ▾** imports and exports the selected slave's map as an Excel sheet; see
[10 §3](10-files-workspace-and-csv.md#3-register-maps-excel-xlsx).

## 7. Persistence

The workspace saves:
- the transport and its settings;
- whether the simulator is running (it restarts on load);
- each slave's register count;
- registers that aren't all defaults (raw word, name, format, byte order, generator, string length);
- the addresses of coils and discrete inputs that are on;
- the identity, when it differs from the default (including the FC07 status byte);
- the faults, when any is on.

File records are not saved.

The counters are not saved.

## 8. Planned (phase 4)

