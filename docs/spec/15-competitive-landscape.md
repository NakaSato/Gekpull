# 15 · Competitive landscape

How Gekpull compares with the tools Modbus engineers use, and what that means for the roadmap. Competitor
information comes from public product pages and third-party reviews, summarised in a market report the project
received in December 2026. Prices and editions change; they are deliberately left out here. Check vendors' pages
before quoting them.

## 1. Tool categories

| Category | Examples | Strength | Gap Gekpull fills |
|----------|----------|----------|-------------------|
| Kernel-hook serial sniffers (Windows) | Electronic Team Serial Port Monitor, HHD Serial Port Monitor | Attach to a COM port another program holds open; decoded Modbus RTU/ASCII views; session compare and playback | Windows-only and serial-only (no Modbus TCP); can't see device-to-device RS-485 traffic without a tap; attaching needs higher editions and drivers |
| Packet analyzers | Wireshark (+ serial extcap adapters) | Free, many protocols, Modbus TCP decoding | Serial capture needs third-party extensions and manual link-type setup; no master or slave |
| Scripted serial testers | Docklight / Docklight Scripting | Scripting, checksum macros, hardware taps | Less turnkey Modbus decoding; no register tables |
| Master/slave simulators | Modbus Poll / Modbus Slave, Simply Modbus | Register tables, formats, scaling, RTU/ASCII/TCP | Not passive monitors; separate products for master and slave; Windows-focused |
| Hardware taps | Stratus EZ-Tap / Versa-Tap and similar | Microsecond timestamps, device-to-device capture | Hardware cost, inline wiring; need separate software |

## 2. Gekpull position

Gekpull combines a master, a slave simulator and a protocol analyzer in **one cross-platform app** (Windows, macOS,
Linux). It also has scripting and an MCP server for AI-assisted testing.

| Capability | Gekpull today | Planned |
|------------|---------------|---------|
| Master polling tables, 27 formats × 4 byte orders (incl. Mod10, 48-bit, IP/MAC), scaling, alarms | ✔ | — |
| Slave simulation with generators, identity, FC08 counters | ✔ | more transports, Excel, fault injection (phase 4) |
| Decoded traffic of its own connections and simulator (RTU, ASCII, TCP, UDP) | ✔ | |
| Passive serial monitoring (bus tap, two-port, pass-through) | — | phase 5 ([14](14-serial-monitoring.md)) |
| Modbus TCP monitoring by proxy | — | phase 5 |
| Attach to a port held by another app with no restart (kernel hook) | — | **not planned** (see [14 §1](14-serial-monitoring.md#1-capture-methods), CAP-5) |
| Session save, compare, replay, PCAP export | — | phase 5 |
| Wire-accurate (µs) timing | — | hardware taps only; Gekpull labels software timing as approximate |
| Modbus/TCP Security (TLS) | — | phase 6 |
| AI control (MCP), with device writes kept to the user | ✔ | |

## 3. Lessons taken into the spec

| Observation from the market | Requirement |
|------------------------------|-------------|
| The most-valued sniffer feature is seeing what a SCADA/HMI sends without changing its setup | CAP-3 pass-through on every OS; CAP-1 bus tap for device-to-device traffic |
| Users struggle to filter a log to one direction (e.g. "transmitted data only") | FL-1 direction filters, FL-5 visible filter state |
| Software timestamps are distorted by USB latency timers (16 ms FTDI default) | TM-2 "approximate" labels, TM-3 latency hint, FR-1 content-based framing |
| Alternating timeouts usually mean master timing, CRC errors usually mean wiring | §7 troubleshooting assistant, MT-1 minimum wire-time warning, MT-2 inter-frame delay |
| Unattended capture of intermittent faults | SE-2 continuous logging with rotation |
| Comparing runs before and after a change | SE-5 compare, SE-6 replay (as a guarded device write) |
| Sharing captures with other tools | SE-4 PCAP export for Wireshark |
| Driver-based sniffers can destabilise hosts and need admin rights | No kernel drivers in Gekpull (CAP-5 not planned) |
| Cross-platform demand (no Linux/macOS builds from the sniffer vendors) | Keep every feature available on all three OSes |
