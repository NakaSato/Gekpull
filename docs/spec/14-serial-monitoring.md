# 14 · Serial line monitoring (phase 5)

Requirements for watching Modbus RTU/ASCII traffic that Gekpull did not send itself: a SCADA host, an HMI, or two
field devices talking over RS-485. [05](05-traffic-analyzer.md) covers the analyzer that shows the frames. This
document covers how the frames are captured, split and timed, and what the monitor adds around them.

Status: phase 5, in progress. **Done (first slice):** the bus tap (CAP-1) as the **Bus Monitor** document
(**Tools → Bus Monitor**, Ctrl+9): one receive-only port, RTU or ASCII, content-based framing with resync (FR-1 to
FR-7), timestamps (TM-1), the decoded frame list (V-1), per-slave statistics (V-5, without bus utilisation),
direction / slave / problems filters with the filter shown above the list (FL-1, FL-5), port settings saved in the
workspace, baud/format auto-detect (MON-3), capture files that can be decoded again (SE-1), CSV and PCAP export of
the frames shown (SE-3, SE-4), troubleshooting hints (§7), the **TCP Pass-through** (CAP-4) and **Serial Pass-through** (CAP-3) documents (MON-4), and MCP `monitor_start`, `monitor_stop`, `monitor_auto_detect`, `get_monitor`. Everything else below is still planned; each row
says which.

Implementation: `Services/BusFrameSplitter` (pure: chunks with Stopwatch timestamps in, frames out),
`Services/BusMonitorService` (the receive loop; `SerialBusSource` has no write path and keeps RTS/DTR off),
`ViewModels/BusMonitorViewModel` (list capped at 20 000 frames, filters, statistics), `Services/BusCapture` (capture file,
re-splitting, PCAP and CSV writers).

## 1. Capture methods

Kernel-level sniffers (Windows serial filter drivers that intercept IRPs) can attach to a COM port another program
already holds open. Gekpull runs on Windows, macOS and Linux without drivers or admin rights, so it uses methods that
need neither.

| # | Method | What it sees | Needs | Status |
|---|--------|--------------|-------|--------|
| CAP-1 | **Bus tap (listen-only port).** A second USB-RS485 adapter wired in parallel on the bus (A to A, B to B, no termination added), opened by Gekpull receive-only. | Every frame on the wire in both directions, **including device-to-device traffic** that never passes through a PC. | A spare adapter. Gekpull never transmits on this port. | **Implemented** (Bus Monitor) |
| CAP-2 | **Two-port tap (RS-232 / full duplex).** Two receive-only ports, one on each signal direction (TX and RX lines, via a Y-cable or tap). | Both directions, each tagged with its direction for certain. | Two adapters or a dual-channel tap. | **Implemented** (Bus Monitor, Mode: Two-port tap) |
| CAP-3 | **Pass-through (man in the middle).** Gekpull opens the real port and one side of a virtual serial pair; the monitored application opens the other side. Bytes are forwarded both ways and logged. | Exactly what the application sends and receives, with direction known. | A virtual pair: com0com on Windows; a pty created by Gekpull on macOS/Linux, whose `/dev/ttysNNN` path the application opens. | **Implemented** (Serial Pass-through) |
| CAP-4 | **TCP pass-through** for Modbus TCP, RTU over TCP and serial-to-Ethernet gateways: Gekpull listens on a port and forwards to the real device. | Both directions, decoded with the right framing. | Point the application at Gekpull instead of the device. | **Implemented** (TCP Pass-through) |
| CAP-5 | Attach to a port already opened by another program, with no rewiring and no restart (kernel hook). | Application-level I/O, including IOCTLs (baud changes, control lines). | A signed Windows kernel driver and admin rights. | **Not planned**: Windows-only, needs driver signing, and a faulty filter driver can crash the host. CAP-3 covers the same need with an application restart. |

Requirements:

| # | Requirement |
|---|-------------|
| MON-1 | A monitor session has one or more capture ports, each with a role: *bus* (both directions mixed), *direction A*, or *direction B*. |
| MON-2 | Monitor ports are opened **receive-only**: Gekpull shall never write to them, and the UI shall have no send control for them. |
| MON-3 | Port settings (baud, data bits, parity, stop bits, RTU or ASCII) are set per session. An "auto-detect" helper should try the common settings (9600/19200/38400/115200 × 8N1/8E1/8N2) and pick the one with the most valid CRCs over 2 seconds of traffic. |
| MON-4 | In pass-through mode (CAP-3, CAP-4), a dropped application side shall not close the device side, and the reverse. The session shows which side is connected. |
| MON-5 | Monitoring and polling are separate: a monitor session doesn't use a master connection, and can run beside one. |

## 2. Framing on a monitored line

A monitored byte stream has no "request sent / response expected" context, and the timestamps are distorted by OS
and USB buffering (§3). Frames shall therefore be split mainly by **content**, with silence only as a hint.

| # | Requirement |
|---|-------------|
| FR-1 | **RTU:** at each position, try to read a frame as request and as response. Use the function code and byte counts to get its length (`ExpectedRequestLength` / `ExpectedResponseLength`), and accept it if the CRC is valid. |
| FR-2 | **Resync:** when no valid frame starts at the current byte, skip one byte and try again (sliding window). Skipped bytes are shown as one "garbage" entry with their count. |
| FR-3 | **Silence hint:** a gap longer than the silence threshold ends a frame of unknown length (unknown function codes, exceptions). The threshold is 3.5 characters, using the specification's fixed value of 1.75 ms above 19200 baud, and is raised to the adapter's latency when that is known (§3). |
| FR-4 | **Direction (bus tap):** a frame is a response if it validly answers the last request from the same slave address (same function or the exception bit set, consistent byte count). Otherwise it is a request. Ambiguous frames are marked "?". |
| FR-5 | **ASCII:** frames go from `:` to CR LF, and the LRC is checked. Bytes outside a frame are shown as garbage. Reception restarts at each `:`, as the serial specification requires. |
| FR-6 | **Broadcast:** a request to address 0 is not expected to get a response. |
| FR-7 | **Errors kept, not dropped:** frames with a bad CRC/LRC, wrong parity (when the OS reports it), or wrong length are shown and counted, with their bytes. |

## 3. Timing and timestamps

Software capture inherits OS scheduling and USB adapter buffering. For example, FTDI drivers hold received bytes for
up to a 16 ms "latency timer" by default, while the RTU frame gap is about 4 ms at 9600 baud. The monitor must be
honest about this.

| # | Requirement |
|---|-------------|
| TM-1 | Each frame carries the timestamp of its **first received chunk**, at the best resolution the platform gives (Stopwatch ticks), shown to 0.1 ms. |
| TM-2 | Timing derived from timestamps (gaps, turnaround, response time) is labelled **approximate** whenever the port is a USB adapter or the baud rate is above 9600. |
| TM-3 | **Latency hint:** when frames repeatedly arrive in chunks that match the latency timer, show a hint. On Windows the hint points to the port's Advanced settings in Device Manager. On Linux it is the `latency_timer` file under `/sys/bus/usb-serial/devices/<tty>/`, which Gekpull may set to 1 ms when it has permission, after asking. **Implemented** as a Bus Monitor hint: when ≥ 80 % of at least 30 gaps between received chunks (2-250 ms) are multiples of one grid of 8-32 ms, with at least three different multiples seen three times each (so a steady poll rhythm isn't mistaken for it), the hint names the timer and where to set it on Windows, Linux and macOS. Gekpull doesn't change the setting itself. |
| TM-4 | Wire-accurate timing (microseconds, for turnaround and driver-enable collisions) needs a hardware tap. The documentation shall say so rather than imply otherwise. |

## 4. Views

| # | View | Content |
|---|------|---------|
| V-1 | **Modbus** | The analyzer view of [05](05-traffic-analyzer.md), with direction, slave, function, decoded fields, check verdict and response time. |
| V-2 | **Hex dump** | Raw bytes with offsets, frame boundaries and gap markers. The ASCII column is shown beside the hex. |
| V-3 | **Terminal** | The stream as text, for ASCII mode and non-Modbus devices on the same line. |
| V-4 | **Control lines** (pass-through and two-port modes) | CTS, DSR, DCD, RI states from the port, as coloured indicators with a change log. RTS/DTR as set by the application, when CAP-3 can observe them. **Implemented** in the Bus Monitor (both modes): CTS, DSR, DCD per capture port as dots (on, off, unknown), read every 20 ms on the receive thread and never set; RI from the port's ring event, logged as "RI ring" (.NET may never raise it on macOS/Linux, so RI can stay unknown there). A change log (last 500, frame clock) is saved in captures (`controlLines`, omitted when empty) and in MCP `get_monitor`. Ports that can't report lines (e.g. a pty) leave them unknown and keep capturing. |
| V-5 | **Statistics** | Per slave: requests, responses, exceptions, CRC errors, timeouts (requests with no response), min/avg/max response time. Per bus: frames per second, utilisation (%), garbage bytes. |

Colours for date/time, header, fields, checksum and errors shall be distinct and follow the app theme.

## 5. Filters and search

| # | Requirement |
|---|-------------|
| FL-1 | Filter by direction (requests only, **responses only**, Tx only / Rx only in pass-through), slave address (list or range), function code, and "problems only" (bad checksum, exception, garbage, no response). |
| FL-2 | Filters hide rows; the highlight regex (existing) only marks them. Both can be used together. |
| FL-3 | Filter presets can be saved by name in the workspace. |
| FL-4 | Text search across hex and decoded columns, with next/previous. |
| FL-5 | The filter state shows in the view header, so a filtered log is never mistaken for the whole log. |

## 6. Sessions, logging and export

| # | Requirement |
|---|-------------|
| SE-1 | A monitor session can be saved to a file (`*.gekpull-capture`): settings plus every frame with timestamp, direction and raw bytes. A capture can be opened offline and decoded again (for example with RTU/ASCII switched). |
| SE-2 | **Continuous logging** to disk for unattended capture: append as frames arrive, with a size cap and rotation into numbered files. Flushed at least once a second. |
| SE-3 | Export the current (filtered) view to CSV, TXT and HTML. |
| SE-4 | Export to **PCAP** with the Modbus RTU link type (DLT_USER mapped to the RTU dissector, as Wireshark's serial guides describe), so captures open in Wireshark. |
| SE-5 | **Compare** two captures: align by request (slave + function + address) and highlight responses whose values, exceptions or timing differ. |
| SE-6 | **Replay** a capture's requests from a master connection, at the original pace or as fast as allowed. Replay sends to a device, so it is a **device write** ([11](11-safety-and-security.md)): it shows the request count and target first, and needs **Replay to device**. Replay to the simulator needs no confirmation. Replay is never available through MCP. |

## 7. Troubleshooting assistant

The monitor sees enough to suggest likely causes. Suggestions are hints with the evidence shown, never verdicts.

**Implemented** in the Bus Monitor's **Hints** panel (`Services/BusDiagnostics`, pure): it looks at the last 2000
frames, recomputed at most once a second while frames arrive and at once after Stop, Open capture and Decode again.
Each hint gives its title, the likely causes and the evidence as numbers (e.g. "8 of 120 frames had bad checksums
(6.7 %) (from slaves 1, 2)"). A hint needs enough evidence: thresholds are constants in `BusDiagnostics`, e.g. at
least 20 frames with ≥ 5 and ≥ 3 % bad for the all-slaves CRC hint; a hint for one slave replaces the all-slaves one.
Many more garbage pieces than frames gives an extra hint: wrong baud rate or parity. Limits: the monitor can't tell
polarity from termination or bias, nor echo from driver-enable timing, so those hints list every cause; a late
answer that still comes before the master's next request looks clean on the bus; the last request of a capture
isn't counted as a timeout.

| Pattern seen | Hint |
|--------------|------|
| Frequent CRC errors on all slaves | Physical layer: A/B polarity, missing 120 Ω termination at the trunk ends, missing bias resistors, long stubs, or a baud/parity mismatch (try MON-3 auto-detect) |
| CRC errors on one slave only | That device's wiring, settings or transceiver |
| Clean responses, but every other poll times out | Master timeout or poll delay too short: check §8 |
| Response arrives after the master's next request | Master timeout shorter than the device's turnaround |
| Garbage bytes right after a request | Echo from a 2-wire adapter without echo suppression, or driver-enable timing |
| Responses from two addresses to one request | Duplicate slave address on the bus |
| Exception 02 / 03 repeatedly from one slave | Master's register map or quantity doesn't match the device |

## 8. Master timing checks (related, for polling)

These apply to Gekpull's own master connections and use the same calculations.

| # | Requirement | Status |
|---|-------------|--------|
| MT-1 | **Minimum wire time** for the longest expected response is `bytes × bits per character × 1000 / baud` ms (11 bits per character for 8E1/8N2/7E2 etc., 10 for 8N1). The poll header warns when the response timeout is less than twice that plus 20 ms. Example: a 255-byte FC03 response at 9600 8N1 takes 266 ms on the wire. | Implemented (serial connections, per poll) |
| MT-2 | **Inter-frame delay** per connection (0–1000 ms, default 0): a minimum gap after a response or timeout before the next request, for slow devices and RS-485 turnaround. | Implemented ("Frame gap") |
| MT-3 | The silence used to end frames of unknown length shall be at least the RTU 3.5-character time, and should follow the adapter latency when known. | Partly implemented (fixed 50 ms on serial) |
| MT-4 | **RS-485 direction control** (RTS high while sending) as an option for adapters without automatic direction control. | Implemented (master and simulator, also inverted; see [02 §2.2a](02-transports-and-framing.md#22a-rs-485-direction-control-rts)) |
| MT-5 | Poll statistics: response time min/avg/max per poll, shown in the poll header. | Implemented |

## 9. Bus Monitor: what the first slice does and doesn't do

| Requirement | As implemented |
|-------------|----------------|
| MON-1 | Done. **Mode**: *Bus* (one port, both directions mixed, direction inferred) or *Two-port tap* (CAP-2): port A on the master's line (requests), port B on the slaves' line (responses), both receive-only with the same serial settings. Each port has its own splitter that tries only its direction's frame lengths; `BusTapMerger` merges both in time order (holding a frame back until neither port could still deliver an earlier one) and pairs each response with the open request (same slave and function, byte count for FC01-04), counting a request that meets another as no response. The two adapters' latency timers can deliver a response before its request, so frames are held 40 ms and a response pairs with a matching request delivered just after it (always when that request starts before the response ends). Auto-detect listens on port A only. Two-port captures keep each chunk's port, so they reopen with the same directions; one-port capture files are unchanged. MCP `monitor_start` takes `portB`. |
| MON-2 | Done: `SerialBusSource` has no write method; RTS and DTR stay off. |
| MON-3 | Settings per session (port, baud, data bits, parity, stop bits, RTU/ASCII), saved in the workspace. **Auto-detect** listens with 9600/19200/38400/115200/4800/57600 × 8N1/8E1/8N2 (RTU) and 9600/19200 7E1 (ASCII), 2 s each, and keeps the most valid frames (score: valid × 10 − bad × 3 − garbage bytes / 4); it stops early at 10 clean frames. Also MCP `monitor_auto_detect`. |
| MON-5 | Done: its own service and port, beside any master connections. |
| FR-1, FR-2 | Done. At the head of the buffer, both the request and the response length are tried; failing that, the splitter looks ahead for the next valid frame and cuts there. The bytes before it are a bad-checksum frame if their length fits the function, else one garbage entry. |
| FR-3 | Silence is 3.5 characters (1.75 ms above 19200 baud) but **at least 20 ms**, because serial reads can't be timed more finely. Frames that arrive back to back are split by length, so this only matters for functions whose length the bytes don't tell (vendor codes, broken frames). A frame whose length **is** known keeps waiting through a pause (USB adapters can hold bytes for tens of ms; ASCII allows 1 s between characters) and is given up after 1 s of silence. |
| FR-4 | Done. A frame that fits the response length and answers the last unanswered request (same slave, same function or its exception) is a response; otherwise a frame that fits a request is a request; else "?". A read response (FC01-04) must also carry the byte count its request asked for. A request followed by another request counts as **no response**. FC05/06/08 answers echo the request: the same bytes within 1 s are the answer, later they are the master retrying. |
| FR-5, FR-6 | Done. |
| FR-7 | Bad CRC/LRC and garbage are kept and counted. Parity errors are not reported: .NET's `SerialPort` doesn't flag them per byte. |
| TM-1 | Done: the Stopwatch timestamp of the chunk holding the frame's first byte, shown in seconds since start to 0.1 ms. Response time = start of the response minus the arrival of the request's last chunk. |
| TM-2 | The monitor always says its timing is approximate (every capture goes through OS buffering). |
| V-1 | Time, direction (REQ / RSP / ? / ERR), response time, hex and the analyzer's decoding with CRC/LRC verdict. Last 20 000 frames. |
| V-5 | Per slave: requests, responses, exceptions, bad frames, no response, response min/avg/max. Bus totals: frames, bad frames, no responses, garbage bytes. Utilisation and frames per second are planned. |
| FL-1, FL-5 | Direction (all / requests / responses), slaves ("1, 3-5"), problems only (bad checksums, exceptions, garbage). The filter is spelled out above the list with "showing N of M". Function-code filters and presets (FL-3) are planned. |
| SE-1 | Done. A `.gekpull-capture` file (JSON) holds the port settings, the start time and every **raw chunk** with its time in microseconds, not the decoded frames. Opening one splits and decodes it again, so it matches the live session exactly (response times included); **Decode again** re-splits it with the Framing now chosen, e.g. ASCII instead of RTU. The last 32 MB of raw bytes are kept for saving. |
| SE-3 | CSV of the frames shown (filters apply): wall-clock time, seconds since start, direction, slave, function, response ms, problem, hex, decoding; cells that a spreadsheet would run as formulas start with `'`. TXT and HTML are planned. |
| SE-4 | PCAP (classic, microsecond timestamps), link type DLT_USER0 (147), one record per frame shown; garbage is left out, bad-checksum frames are kept. In Wireshark, map it once: Preferences → Protocols → DLT_USER → User 0 (DLT=147) → payload protocol `mbrtu`. ASCII captures are written as their characters; Wireshark has no Modbus ASCII dissector. |

### 9.1 TCP Pass-through (CAP-4)

**Tools → TCP Pass-through**: Gekpull listens on a port (default 127.0.0.1:1503) and relays every byte unchanged to
the device or gateway; the application connects to Gekpull instead of the device. `Services/TcpPassThroughService`,
`ViewModels/PassThroughViewModel`.

| Requirement | As implemented |
|-------------|----------------|
| Framing | Modbus TCP (frames split by the MBAP length) or RTU over TCP (`BusFrameSplitter`). Bytes that don't fit the framing show as ERR, which usually means the wrong framing is chosen. |
| Direction | Known for certain: from the application = request, from the device = response. |
| Pairing | Modbus TCP by transaction ID, RTU over TCP in order, per application connection; the response time is device-side (from the end of the request to the start of the response, as Gekpull relays them). |
| Several applications | Each application connection gets its own device connection; lines are tagged `#1`, `#2`, … |
| MON-4 | Done. When an application disconnects, its device connection stays open and the next application connection uses it, once the device has been quiet for 300 ms: a late answer is logged against the application that asked and dropped, and a connection with bytes waiting is never handed on. When the device drops or can't be reached, the application stays connected, the request is lost (as on a dead link) and the device is dialled again on the next request. The document shows how many applications and device links are connected, and logs each change. |
| Limits | A target that leads back to the pass-through itself (any loopback name or this computer's address on the same port) is refused; at most 32 applications at once. |
| Safety | Gekpull only relays: it adds no bytes of its own, so it can't write to the device by itself. Bind to 127.0.0.1 unless other computers must reach it (MCP can only bind to loopback). |
| Workspace | The settings are saved; the relayed frames are not. |
| Captures | While relaying, the chunks are recorded (32 MB cap) with their connection, side and time. **Save capture…** writes a `.gekpull-tcpcapture` file (JSON, `kind: "tcp-pass-through"`, its own format; Bus Monitor captures are refused and still open in the Bus Monitor). **Open capture…** and **Decode again** (Modbus TCP or RTU over TCP) rebuild the lines per connection with the same pairing and response times. **Export ▾**: CSV (with a `Connection` column) and PCAP (DLT_USER0; map it to Wireshark's `mbtcp` or `mbrtu`). A damaged file is refused before anything changes. |
| MCP | `passthrough_start` (listen port, device host/port, framing; **loopback bind addresses only**: opening the relay to other computers would let them write to the device, so that stays a user setting in the document), `passthrough_stop`, `get_passthrough` (status, connection counts, per-unit statistics, connection log, recent frames with `count`/`since`/`problemsOnly`). No tool sends bytes. |

### 9.2 Serial Pass-through (CAP-3)

**Tools → Serial Pass-through**: Gekpull opens the device's real serial port and a virtual port for the application, and
relays every byte unchanged both ways. `Services/SerialPassThroughService`, `Services/VirtualSerialPair`,
`ViewModels/SerialPassThroughViewModel`.

| Requirement | As implemented |
|-------------|----------------|
| Virtual port | macOS/Linux: Gekpull creates a pseudo-terminal (raw mode) and shows its path (`/dev/ttysNNN`, `/dev/pts/N`) with a Copy button; the application opens that path instead of the device. Windows: the user installs com0com and enters Gekpull's end of the pair; such a pair can't tell whether the application has its end open. |
| Device port | Port, baud, data bits, parity, stop bits, RTU/ASCII framing (decoding only: bytes are relayed unchanged) and RS-485 RTS direction control ([02 §2.2a](02-transports-and-framing.md#22a-rs-485-direction-control-rts)). |
| Direction and pairing | Known for certain (application = requests, device = responses), paired by `BusTapMerger` with response times and no-response counts; per-slave statistics. |
| MON-4 | Done. The application closing its port leaves the device port open; a device port that fails or can't be opened leaves the application side open, retried every 2 s and at the next request; undeliverable requests or responses are logged as lost. |
| Captures | `.gekpull-serialcapture` (`kind: "serial-pass-through"`, chunks tagged A/B): save, open, decode again, CSV and PCAP export; other capture kinds are refused. |
| MCP | `serial_passthrough_start`, `serial_passthrough_stop`, `get_serial_passthrough`. MCP only uses a virtual port Gekpull creates itself (reachable only by programs on this computer); relaying from an existing named port (com0com, which could be a real line) is a user action in the document. No tool sends bytes. |
| Safety | Gekpull only forwards what the application sends; it adds no bytes of its own. |
| Limits | Timing is approximate (§3). Tested with ptys on macOS and Linux; the com0com path is untested. When the application opens the virtual port, Gekpull sets raw mode again (macOS resets it, which would echo device bytes back to the device) and drops device bytes queued while nobody had it open (Linux keeps them). An unplugged device adapter is noticed by its device file disappearing (checked once a second), untested with hardware. |
