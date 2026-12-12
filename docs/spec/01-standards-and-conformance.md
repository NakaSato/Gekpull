# 01 · Standards and conformance

## 1. Reference specifications

| Specification | Version | Role in Gekpull | Status |
|---------------|---------|-----------------|--------|
| Modbus Application Protocol Specification | V1.1b3 | PDU structure, function codes, exception codes, data model. Applies to every transport. | Implemented (see §3 for codes) |
| Modbus over Serial Line Specification and Implementation Guide | V1.02 | RTU and ASCII framing, CRC16, LRC, silent intervals, broadcast, serial diagnostics (FC08, FC11, FC17) | Implemented: master RTU and ASCII, simulator RTU. Simulator ASCII is planned (phase 4) |
| Modbus Messaging on TCP/IP Implementation Guide | V1.0b | MBAP header, transaction IDs, port 502, several concurrent clients | Implemented (master and simulator) |
| Modbus/TCP Security Protocol Specification | 2018 | TLS on port 802, mutual X.509v3 authentication, roles in certificates | Planned (phase 6), see [11-safety-and-security.md](11-safety-and-security.md) |
| IEC 61158 (fieldbus), IEC 61784-1/-2 (CPF 15) | — | Procurement and conformance references for Modbus | Reference only: Gekpull does not claim formal conformance |

Gekpull **shall not** claim conformance to a specification unless a conformance test proves it. The tables
below state what is implemented, and how.

## 2. Data model

| Table | Object | Access | Read FC | Write FC | Gekpull PLC prefix |
|-------|--------|--------|---------|----------|--------------------|
| Coils | 1 bit | read/write | 01 | 05, 15 | 0 (000001) |
| Discrete inputs | 1 bit | read-only | 02 | — | 1 (100001) |
| Input registers | 16 bits | read-only | 04 | — | 3 (300001) |
| Holding registers | 16 bits | read/write | 03, 23 | 06, 16, 22, 23 | 4 (400001) |

- Register values are big-endian on the wire: high byte first. How multi-register values are put together is covered in
  [06-data-formats-and-addressing.md](06-data-formats-and-addressing.md).
- Addresses on the wire are 0–65535 (protocol addresses). The PLC form is display only.

## 3. Function codes

Columns: **M** = the master can send it; **S** = the simulator serves it; **D** = the Traffic analyzer decodes
the request and the response.

| FC | Name | M | S | D | Notes |
|----|------|---|---|---|-------|
| 01 | Read Coils | ✔ poll | ✔ | ✔ | quantity 1–2000 |
| 02 | Read Discrete Inputs | ✔ poll | ✔ | ✔ | quantity 1–2000 |
| 03 | Read Holding Registers | ✔ poll | ✔ | ✔ | quantity 1–125 |
| 04 | Read Input Registers | ✔ poll | ✔ | ✔ | quantity 1–125 |
| 05 | Write Single Coil | ✔ write | ✔ | ✔ | value 0xFF00 or 0x0000; anything else → exception 03 |
| 06 | Write Single Register | ✔ write | ✔ | ✔ | |
| 07 | Read Exception Status | ✔ Device Functions | ✔ | ✔ | serial-line function; the simulator's byte is set under **Identity…** |
| 08 | Diagnostics | ✔ Device Functions | ✔ | ✔ | Sub-functions in §3.1 |
| 11 | Get Comm Event Counter | ✔ Device Functions | ✔ | ✔ | serial-line function |
| 12 | Get Comm Event Log | Send Packet | ✘ | raw | Not planned (rarely implemented) |
| 15 | Write Multiple Coils | ✔ write | ✔ | ✔ | quantity 1–1968; byte count checked |
| 16 | Write Multiple Registers | ✔ write | ✔ | ✔ | quantity 1–123 |
| 17 | Report Server ID | ✔ Device Functions | ✔ | ✔ | serial-line function |
| 20 | Read File Record | ✔ Device Functions | ✔ | ✔ | reference type 6; files 1–65535, records 0–9999; the master sends one sub-request of up to 124 records, the simulator serves several |
| 21 | Write File Record | ✔ Device Functions | ✔ | ✔ | up to 122 records per request; the simulator checks every sub-request before writing any |
| 22 | Mask Write Register | ✔ Device Functions | ✔ | ✔ | result = (current AND and) OR (or AND NOT and) |
| 23 | Read/Write Multiple Registers | ✔ Device Functions | ✔ | ✔ | read 1–125, write 1–121; the write happens before the read |
| 24 | Read FIFO Queue | ✔ Device Functions | ✔ | ✔ | the register at the pointer holds the count (0–31), the queued values follow; more than 31 → exception 03 |
| 43/13 | CANopen General Reference | Send Packet | ✘ | raw | Not planned |
| 43/14 | Read Device Identification | ✔ Device Functions | ✔ | ✔ | codes 1–4, see §3.2 |
| any other | user-defined (65–72, 100–110) or reserved | Send Packet | exception 01 | raw | |

"Send Packet" means the user can build and send the frame by hand (see [03-master.md](03-master.md) §9); Gekpull
then shows the raw response. "raw" means the analyzer shows the function name and the byte count but does not
decode the fields.

### 3.1 FC08 Diagnostics sub-functions

| Sub | Name | Master | Simulator behaviour | Changes the device |
|-----|------|--------|---------------------|--------------------|
| 0x00 | Return Query Data | ✔ | echoes the request data | no |
| 0x01 | Restart Communications Option | ✔ | leaves listen-only mode, clears the counters, echoes | **yes** |
| 0x02 | Return Diagnostic Register | ✔ | exception 01 | no |
| 0x03 | Change ASCII Input Delimiter | ✔ | exception 01 | **yes** |
| 0x04 | Force Listen Only Mode | ✔ (no response expected) | enters listen-only mode, no response | **yes** |
| 0x0A | Clear Counters and Diagnostic Register | ✔ | clears the counters, echoes | **yes** |
| 0x0B | Return Bus Message Count | ✔ | counter | no |
| 0x0C | Return Bus Communication Error Count | ✔ | counter (bad CRC frames) | no |
| 0x0D | Return Bus Exception Error Count | ✔ | counter | no |
| 0x0E | Return Server Message Count | ✔ | counter | no |
| 0x0F | Return Server No Response Count | ✔ | counter | no |
| 0x10 | Return Server NAK Count | ✔ | 0 | no |
| 0x11 | Return Server Busy Count | ✔ | 0 | no |
| 0x12 | Return Bus Character Overrun Count | ✔ | 0 | no |
| 0x14 | Clear Overrun Counter and Flag | ✔ | echoes | **yes** |

Sub-functions that change the device are treated as device writes (see [11-safety-and-security.md](11-safety-and-security.md)).
In listen-only mode the simulator ignores every request except 08/01.

### 3.2 FC43/14 Read Device Identification

| Read code | Meaning | Simulator |
|-----------|---------|-----------|
| 1 | Basic: objects 0x00–0x02 (VendorName, ProductCode, MajorMinorRevision) | ✔ |
| 2 | Regular: objects 0x00–0x06 (adds VendorUrl, ProductName, ModelName, UserApplicationName) | ✔ |
| 3 | Extended: regular plus private objects 0x80–0xFF | ✔ (no private objects yet) |
| 4 | One specific object | ✔; an unknown object gives exception 02 |

- The simulator reports conformity level 0x82: regular identification, with both stream and individual access.
- A response that doesn't fit in one PDU (253 bytes) sets "more follows" = 0xFF and the next object ID.
- The master follows "more follows" for up to 16 pages.
- The simulator leaves out empty optional objects (3–6). A request that starts at an unknown object restarts from object 0, as the specification requires.

## 4. Exception codes

| Code | Name | Simulator sends it when |
|------|------|-------------------------|
| 01 | Illegal Function | function or sub-function not supported |
| 02 | Illegal Data Address | address + quantity outside the table; unknown device ID object |
| 03 | Illegal Data Value | quantity out of range, byte count mismatch, bad FC05 value, bad MEI or read code |
| 04 | Server Device Failure | — (not generated) |
| 05 | Acknowledge | — |
| 06 | Server Device Busy | — |
| 08 | Memory Parity Error | — |
| 0A | Gateway Path Unavailable | — |
| 0B | Gateway Target Device Failed to Respond | — |

The master and the analyzer name all nine codes; any other code shows as "Unknown". Fault injection (making the
simulator answer 04/06/0A/0B, or delay its responses) is planned (phase 4).

## 5. Limits

| Limit | Value | Source |
|-------|-------|--------|
| Maximum PDU | 253 bytes | Application Protocol §4.1 |
| RTU ADU | 256 bytes | Serial Line §2.5.1 |
| TCP ADU | 260 bytes (MBAP length 2–254) | TCP/IP Guide §3.1.3 |
| Slave address (serial) | 1–247 unicast, 0 broadcast | Serial Line §2.2 |
| Unit ID (TCP/UDP) | 0–255 (Gekpull's scanner allows 255) | TCP/IP Guide §4.4.1.3 |
| Poll interval | 50–60000 ms | Gekpull |
| Response timeout | 50–30000 ms | Gekpull |

## 6. Broadcast

- **Simulator:** unit 0 is a broadcast. Every simulated slave runs the request, and none answers.
- **Master, serial framing** (RTU, ASCII, RTU over TCP/UDP):
  - Writes to slave 0 (FC05/06/15/16, FC21/22/23, FC08 sub-functions that change the device) are sent without waiting
    for a response.
  - The master then waits the turnaround: 100 ms, or the connection's frame gap if that is longer.
  - If any device answers during the turnaround, that is reported as an error, because some device misread the broadcast.
  - Reads to slave 0 are refused before sending. A poll with slave 0 isn't sent, and its status says why.
- **Master, Modbus TCP/UDP:** unit 0 is an ordinary address that many devices answer, so it is treated like any other.
