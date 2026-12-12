# 03 · Master

The master side of Gekpull reads and writes real devices. Its rule: **one polling loop per connection, and only
that loop touches the connection.**

## 1. Connections

| Property | Description |
|----------|-------------|
| Name | Unique, user-editable (e.g. "Meter bus") |
| Transport | RTU, ASCII, TCP, UDP, RTU over TCP, RTU over UDP (see [02](02-transports-and-framing.md)) |
| Serial settings | port, baud, data bits, parity, stop bits |
| Network settings | host, port |
| Response timeout | 50–30000 ms |
| Polls | one or more (§2) |

- Connections appear in the **Connections** tree, with their polls under each.
- A connection is edited in the Connection dialog, which is locked while connected.
- Connect / Disconnect: F5 / Shift+F5 for the selected connection.
- Status shows "Connected · <description>", "Error: <last poll error>", "Scanning the bus (polls paused)",
  "Failed: <reason>" (the connection stopped) or "Disconnected".

## 2. Polls

A poll is one read request repeated at an interval.

| Property | Range |
|----------|-------|
| Name | unique within the connection |
| Slave ID | 0–255 |
| Function | FC01, FC02, FC03, FC04 |
| Start address | 0–65535 (typed in the current address mode, see [06](06-data-formats-and-addressing.md)) |
| Count | 1–125 registers, 1–2000 bits; start + count must not pass 65536 |
| Interval | 50–60000 ms |
| Active | inactive polls are not sent |

### 2.1 Scheduling

- The loop always runs the **most overdue** active poll. A new or changed poll is due at once.
- If a poll falls behind, missed slots are **skipped** rather than piled up. The next slot is one interval
  after the last, or "now" if that is already past.
- Queued work runs between polls in arrival order: writes, Send Packet frames, scanner probes, device functions,
  script reads.
- After any successful write, every poll is read again at once.

### 2.2 Results

Each poll has:
- an OK count and an error count;
- the last error, as one line (timeout, CRC, slave exception with its name, connection lost);
  exception 06 (server device busy) is reported like any other exception, not retried: the next poll is the retry;
- the time of the last response.

Results reach the poll's table on the UI thread. Rows keep their settings when the range changes. See
[07](07-user-interface.md) for the table.

## 3. Writes (Write Value dialog)

The dialog opens on a double-click on a poll row.

| Table | Single | Multiple |
|-------|--------|----------|
| Coils | FC05 | FC15 |
| Holding registers | FC06 | FC16 (always for multi-register formats) |
| Discrete inputs, input registers | read-only: the dialog refuses | |

1. The user types the value in **the row's own units**. Gekpull undoes the offset and scale, then encodes the value in
   the row's format and byte order.
2. For 8-bit formats, the other byte of the register is kept from the last read value.
3. Before sending, the dialog shows the target (connection, slave), the exact request, the words to be written and
   what the device will read back after rounding. Nothing is sent until **Write to device** is pressed.
4. The result is a one-line success or error message. Polls are re-read.

## 4. Device Functions document

The document is opened with Ctrl+8 or the toolbar's **Device** button. It sends one request at a time to a chosen
connection and slave.

| Card | Function | Kind |
|------|----------|------|
| Read Device Identification | FC43/14, codes 1–4, pages followed | read |
| Report Server ID | FC17: server ID, run indicator, additional data as text and hex | read |
| Get Comm Event Counter | FC11: status (busy/ready), event count | read |
| Diagnostics | FC08, any sub-function from [01 §3.1](01-standards-and-conformance.md#31-fc08-diagnostics-sub-functions), data word in hex | read; **device write** for 01/03/04/0A/14 |
| Mask Write Register | FC22: address, AND mask, OR mask, with a preview of which bits are kept, set and cleared | **device write** |
| Read/Write Multiple Registers | FC23: write address + values, read address + count | **device write** |
| Read Exception Status | FC07: the status byte and which bits are on | read |
| Read FIFO Queue | FC24: pointer address; the queued values | read |
| File Records | FC20 read (file, first record, count) / FC21 write (file, first record, values) | read / **device write** |

- Device writes use their own **Write to device** buttons.
- State-changing FC08 sub-functions also need the confirm box ticked. The box resets after each send and when the
  sub-function changes.
- 08/04 (Force Listen Only) expects no response. Silence means success.
- On Modbus TCP/UDP connections, a note warns that FC07/08/11/17 are serial-line functions. Direct TCP devices
  usually answer exception 01; gateways pass them on.
- A history of the last 100 results is shown at the bottom.

### 4.1 How the requests are sent

NModbus only implements FC01–06/15/16, so the other codes go as raw PDUs through the connection loop. The PDU is
framed in the connection's framing and sent, and the response is checked:
- CRC, LRC or MBAP;
- slave address;
- transaction ID (TCP);
- function code;
- exception bit.

The parsers reject responses whose length doesn't match the request.

## 5. Bus scanner

Probes a range of slave IDs with a one-value read.

| Setting | Range / default |
|---------|-----------------|
| IDs | 1–247 (up to 255 on TCP/UDP) |
| Function, address | FC01–04, address 0 by default |
| Timeout per ID | 20–5000 ms, default 150 |

- Outcome per ID: **Response** or **Exception** (both mean a device is there), **Garbled** (bad frame), **Timeout**.
- Polls are paused while scanning, and resume afterwards.
- **Identify devices found** (on by default): each device that answers is asked for FC43/14 basic identification,
  or else FC17. The answer is shown in an Identity column and returned by MCP `scan_bus`.

## 6. Error handling

| Condition | Behaviour |
|-----------|-----------|
| Timeout | the poll records the error; the next poll proceeds; stray bytes are thrown away |
| CRC / LRC / MBAP error | recorded as a framing error; the frame is marked in Traffic |
| Slave exception | "Slave exception 2: Illegal data address" |
| TCP connection lost | the next request reconnects |
| Serial port lost (unplugged) | each request fails with the I/O error until the port comes back or the user disconnects |

## 7. Timing, read-only mode and broadcast

- **Frame gap** (Connection dialog, 0–1000 ms, default 0): after each transaction (poll, write, probe, device function,
  Send Packet), the loop waits at least this long before the next request. For slow devices and RS-485 turnaround
  (MT-2).
- **Timeout warning:** on serial connections, a poll whose response takes longer on the wire than the timeout allows
  shows a warning in its header with the minimum to use: `2 × wire time + 20 ms` (MT-1).
- **Response times:** each poll header shows the last response time, with min/avg/max since connecting (MT-5).
- **Read-only** (Connection dialog, can be changed while connected): blocks every write path on the connection,
  before anything is queued:
  - the Write dialog;
  - Device Functions writes;
  - scripts;
  - Send Packet.

  Reads and polls go on. The connection's description shows "· read-only". The setting is saved in the workspace.
- **Broadcast:** see [01 §6](01-standards-and-conformance.md#6-broadcast).

## 8. CSV logging

Per poll; see [10](10-files-workspace-and-csv.md).

## 9. Send Packet

A tool window to send any frame:
- **Build mode:** pick a function and fill in the fields. The hex preview is checksummed automatically (CRC, LRC, MBAP)
  and the decoded preview is shown.
- **Manual mode:** edit every byte and send it as typed, including a wrong checksum (error injection).
- The response is shown raw and decoded. Tx and Rx also appear in Traffic.
- Field builders cover FC01–08, 11, 15–17, 20–24 and 43/14. The Address, Quantity and Values fields are relabelled
  for each function (for example, Sub-function for FC08; Read address, Read count and "write address, then values"
  for FC23).
