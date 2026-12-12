# 05 · Traffic and protocol analyzer

The Traffic document (Ctrl+3) shows every frame Gekpull sends or receives, from every master connection and from
the simulator, with its checksum verdict and decoded meaning.

## 1. Capture

| Source | Captured | Tag |
|--------|----------|-----|
| Master connections | Tx and Rx, after each transaction, as whole frames | none |
| Simulator | Rx (requests) and Tx (responses), per TCP client or serial frame | `SIM` for the first network, `SIM2`, `SIM3`, … for the others |
| MCP actions | one Info line per control action | `[MCP] …` |
| Errors and events | open, close, timeouts, masters connecting and disconnecting | Info / Error |

- Rx bytes arrive in several small reads. They are collected and logged as one frame when the transaction ends.
- The log keeps the newest **2000** lines and adds them in batches every 100 ms, so it keeps up at fast poll rates.

## 2. Line contents

| Column | Content |
|--------|---------|
| Time | local time, ms resolution |
| Direction | Tx / Rx / Info / Error, and the source |
| Hex | the frame's bytes (ASCII frames as their characters) |
| Check | `CRC OK` / `CRC BAD (expected XXXX)`, `LRC OK` / `BAD`, `MBAP OK` or the header problem |
| Decoded | slave, function name and fields (§3) |

View modes: Hex, Decoded or Both.

Tools:
- Pause, and auto-scroll.
- Counters for Tx, Rx and errors.
- Clear.
- A regex highlight, which marks matching lines and counts them; an invalid pattern shows an error.

## 3. Decoding

The decoder is pure: frame bytes in, text out. It never throws on malformed input; problems are shown in the line and
counted as errors.

| FC | Request shows | Response shows |
|----|---------------|----------------|
| 01/02 | address, quantity | bits, starting from the request's address |
| 03/04 | address, quantity | registers as decimal and hex, from the request's address |
| 05 | address, ON/OFF (bad values flagged) | echo |
| 06 | address, value | echo |
| 15/16 | address, quantity, byte count (mismatches flagged), values | address, quantity |
| 08 | sub-function number and name, data | echo, or the counter value for 0x0B–0x12 |
| 11 | — | status (busy flag) and event count |
| 17 | — | server ID, run indicator, additional data as text |
| 22 | address, AND mask, OR mask | echo |
| 23 | read address/quantity, write address/quantity, values (counts checked) | registers, from the read address |
| 43/14 | read code, first object | object names and values, "more follows" and the next object |
| 07 | — | status byte, in hex and bits |
| 20 | each sub-request: file, record, length | the records of each sub-response |
| 21 | each sub-request with its values | echo |
| 24 | FIFO pointer | count and queued values |
| exception | — | exception code and name |
| other | function name if known, byte count | byte count |

**Pairing.** A response is read against the last request **from the same source**, so that it can show addresses
and check the quantity. Master and simulator frames interleave when the master polls the simulator, which is why
pairing is per source. A response that doesn't fit its request (different function, wrong byte count) is flagged
as unexpected.

## 4. Planned

| Item | Phase |
|------|-------|
| **Passive serial monitoring** (bus tap, two-port tap, pass-through) with content-based framing, honest timing, extra views, filters, sessions, PCAP export and a troubleshooting assistant: specified in [14](14-serial-monitoring.md) | 5 |
| **Ethernet monitoring** by TCP pass-through ([14](14-serial-monitoring.md) CAP-4; pcap capture is open decision C, see [13](13-roadmap.md)) | 5 |
| Direction, slave, function and "problems only" filters that hide lines, as well as highlight ([14 §5](14-serial-monitoring.md#5-filters-and-search)) | 5 |
| Save, export (CSV/TXT/HTML/PCAP) and reopen the log; compare two logs ([14 §6](14-serial-monitoring.md#6-sessions-logging-and-export)) | 5 |
| Response time per transaction, with min/avg/max per slave | 5 |
