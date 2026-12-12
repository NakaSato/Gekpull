# 02 · Transports and framing

## 1. Overview

| Transport | Framing | Checksum | Master | Simulator | Default port |
|-----------|---------|----------|--------|-----------|--------------|
| Modbus RTU (serial) | address + PDU + CRC | CRC16 (poly 0xA001, init 0xFFFF, low byte first) | Implemented | Implemented | — |
| Modbus ASCII (serial) | `:` + hex(address + PDU + LRC) + CR LF | LRC (two's complement of the byte sum) | Implemented | Implemented | — |
| Modbus TCP | MBAP (7 bytes) + PDU | none (TCP) | Implemented | Implemented | 502 (simulator 1502) |
| Modbus UDP | MBAP + PDU, one per datagram | none | Implemented | Implemented | 502 |
| RTU over TCP | RTU frame in a raw TCP stream | CRC16 | Implemented | Implemented | 502 |
| RTU over UDP | RTU frame per datagram | CRC16 | Implemented | Implemented | 502 |
| Modbus/TCP Security | MBAP + PDU inside TLS | TLS record MAC | Planned (phase 6) | Planned (phase 6) | 802 |

Every master transport is wrapped by one traffic-capture layer, so the Traffic analyzer sees the bytes on the wire
for each of them. For TLS it sees them after decryption.

## 2. Serial line (RTU and ASCII)

### 2.1 Port settings

| Setting | Values | Default |
|---------|--------|---------|
| Port | any OS serial port; on macOS `/dev/cu.*` (not `/dev/tty.*`) | — |
| Baud rate | 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200 (higher rates planned with free entry) | 9600 |
| Data bits | 7, 8 | 8 |
| Parity | None, Even, Odd, Mark, Space | None |
| Stop bits | 1, 1.5, 2 | 1 |

The serial specification asks for 8E1 by default for RTU, and for 2 stop bits when there is no parity. Gekpull
defaults to 8N1 because most field devices ship with it. The user can choose either.

### 2.2 RTU frame boundaries

- **Master:**
  - After sending, the master reads until the response is complete. The length comes from the function code:
    fixed lengths for 05/06/15/16/22, the byte count for 01–04/17/23, and walking the objects for 43/14.
  - For a frame of unknown length, the master stops on silence: 50 ms after the last byte on serial, 150 ms on networks.
  - Stray bytes are thrown away before each request.
- **Simulator:**
  - A request ends when its function code says it is complete (`ExpectedRequestLength`), or on silence.
  - The silence is 3.5 character times, at least 20 ms, because the OS can't time serial reads more finely.
  - Several requests arriving back to back are split by length.
  - A frame with a bad CRC counts as a bus communication error and gets no answer.
- **USB adapters:** USB-serial drivers deliver bytes in chunks (FTDI's default latency timer is 16 ms), which can
  be longer than the RTU frame gap (about 4 ms at 9600 baud). That is why both master and simulator end frames by
  length first, and use silence only for frames of unknown length.
- **Above 19200 baud:** the serial specification fixes t3.5 at 1.75 ms and t1.5 at 0.75 ms. Gekpull's 20 ms minimum
  is longer than either, so it is always on the safe side; it only matters for back-to-back frames of unknown length.
- **Not enforced:**
  - The 1.5-character limit between bytes of one frame (t1.5). Operating systems and USB adapters buffer
    bytes, so it can't be measured reliably.
  - Passive monitoring (phase 5) splits frames by content and marks timing as approximate; see
    [14 §2–3](14-serial-monitoring.md#2-framing-on-a-monitored-line).

### 2.2a RS-485 direction control (RTS)

Most USB-RS-485 adapters switch between transmit and receive on their own. For those that don't, the serial
connection (Connection dialog) and the serial simulator have an **RS-485 RTS** setting (MT-4):

| Setting | RTS while sending | RTS while receiving |
|---------|-------------------|---------------------|
| Off (default) | left alone | left alone |
| High while sending | high | low |
| Low while sending | low | high (inverted adapters) |

- RTS is set to "receive" as soon as the port opens, to "transmit" just before each frame is written (master requests,
  Send Packet, simulator answers), and back to "receive" once the frame has left the line.
- The OS gives no "last bit sent" event, so the release waits until the driver's buffer is empty **and** the frame's
  wire time plus one character has passed since the write began (`RtsDirection`). The last few milliseconds are
  spun rather than slept, because `Thread.Sleep` can overshoot by 15 ms on Windows.
- Limits: the timing is the OS's and the adapter's. A device that answers within a millisecond or two of the request
  may still lose its first byte; use an adapter with automatic direction control for those. Adapters that echo the
  transmitted frame back to the receiver are not handled (no echo suppression).
- A port with no RTS line (virtual, Bluetooth, pseudo-terminal) refuses the setting: connecting or starting fails
  with "*port* can't drive RTS … Set RS-485 RTS to Off for this port."
- The description reads e.g. `RTU COM3 9600 8N1 · RTS` (`· RTS inverted` for the low mode). Saved in the workspace
  per connection and simulator network; MCP `start_polling` and `sim_start` take `rts` (off, high, low).

### 2.3 ASCII

- Frames start with `:` and end with CR LF. The address, PDU and LRC are sent as uppercase hex pairs.
- The LRC is checked on every response. A bad LRC, or a bad character, is a framing error.
- The end delimiter is fixed at LF. FC08 sub 0x03 (change delimiter) is not supported.

## 3. Modbus TCP

| Field | Size | Rule |
|-------|------|------|
| Transaction ID | 2 | The master increments it for each request; the response must match it |
| Protocol ID | 2 | 0. The simulator closes the connection on anything else |
| Length | 2 | the number of bytes that follow (unit ID + PDU), 2–254 |
| Unit ID | 1 | 0–255. Gateways use it to reach serial slaves; a direct device usually ignores it or wants 1 or 255 |

- **Master:** one TCP connection per Gekpull connection, with one request outstanding at a time (no pipelining).
  If the connection drops, it reconnects at the next poll.
- **Simulator:**
  - Accepts several masters at once. Each one gets its own task.
  - A response carries the request's transaction ID.
  - The simulator logs masters connecting and disconnecting in Traffic.
- **Not implemented:** pipelining several outstanding transactions on one connection. It's allowed by the TCP guide
  but rarely used by masters. The simulator does handle pipelined requests, because it serves them in order.

## 4. Modbus UDP

- One MBAP frame per datagram, in both directions. There is no connection: "open" binds a local port and sets the target.
- The datagrams received are read in order as one byte stream, so the same MBAP checks apply as for TCP,
  including the transaction ID.
- Planned: drop late datagrams from an earlier transaction explicitly, and count them in Traffic.

## 5. RTU over TCP / UDP

For serial-to-Ethernet gateways that pass bytes through unchanged (transparent mode). The RTU rules of §2.2 apply,
with the CRC. The master uses the 150 ms network silence rule for frames of unknown length.
Serial-only functions (FC08, FC11, FC17) are allowed here: they reach the serial device.

## 6. Modbus/TCP Security (planned, phase 6)

Requirements, from the Modbus/TCP Security Protocol Specification:

| # | Requirement |
|---|-------------|
| SEC-1 | The master shall offer a "Modbus/TCP Security" connection type: TCP, default port 802, with TLS 1.2 or later. TLS 1.3 shall be used when both ends support it. |
| SEC-2 | Mutual authentication: the master shall present a client certificate (X.509v3, PKCS#12 / PFX or PEM + key) and validate the server certificate against user-chosen CA certificates. |
| SEC-3 | Validation modes: *Strict* (chain + host name), *Chain only* (no host name, for devices addressed by IP), *Pin* (accept one certificate by SHA-256 fingerprint). There shall be no "accept anything" mode without a visible warning in the connection's status. |
| SEC-4 | The simulator shall offer a TLS listener with a server certificate, a trusted CA list for client certificates, and "require client certificate" (on by default). |
| SEC-5 | Role-based authorization: the simulator shall read the role from the client certificate extension (OID 1.3.6.1.4.1.50316.802.1, UTF8String) and apply per-role rules (read-only / read-write per table). A denied request gets exception 01. |
| SEC-6 | Private keys shall never be saved in the workspace. The workspace stores certificate file paths or OS certificate-store references only; passwords are asked for at connect time or come from the OS keychain. |
| SEC-7 | Traffic shall show the TLS handshake result (version, cipher suite, peer subject, role) as an Info line, and the decrypted MBAP frames as usual. |
| SEC-8 | A "generate test certificates" tool should create a CA, a server certificate and a client certificate with a role, for lab use. |

## 7. Connection lifecycle (master)

1. **Connect:** open the transport. If the first open fails (missing port, port in use, host unreachable), the
   connection stops and shows the error. If the connection is lost later, the next poll or queued request reopens it.
2. **Polling:** the loop runs the most overdue poll; writes, raw packets, probes and device functions are queued and run
   between polls.
3. **Disconnect:** cancel the loop. A pending NModbus read can't be cancelled, so stopping can take up to one
   response timeout.
4. Connection settings can only be changed while disconnected.
