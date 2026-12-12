# 11 · Safety and security

Gekpull talks to industrial equipment. A wrong write can move a machine, so its first rule is that **only a person,
with the request in front of them, writes to a device.**

## 1. Device-write policy

| # | Rule | Status |
|---|------|--------|
| W-1 | A device write is: FC05, FC06, FC15, FC16, FC21, FC22, FC23; FC08 sub-functions 0x01, 0x03, 0x04, 0x0A, 0x14; any raw frame sent with Send Packet; and (planned) replaying a capture to a device. | Implemented (replay planned) |
| W-2 | Writes from the UI show the target (connection, slave), the exact request and the expected result before sending, and run only on an explicit **Write to device** button. | Implemented |
| W-3 | FC08 sub-functions that change the device also need a confirmation box. The box resets after each send. | Implemented |
| W-4 | Scripts write only while **Allow device writes** is ticked. It is never saved, and starts unticked each session. | Implemented |
| W-5 | **No MCP tool writes to a device**, or runs a script, or sends a raw frame. | Implemented, permanent |
| W-6 | Input registers and discrete inputs can't be written from the UI (the Write dialog refuses). | Implemented |
| W-7 | Loading a workspace never connects and never writes. Connections start disconnected; the simulator may restart, but it only serves. | Implemented |
| W-8 | A per-connection **read-only mode** blocks every write path for that connection (Write dialog, Device Functions, scripts, Send Packet) before anything is queued. For commissioning on live plants. Saved in the workspace; can be switched on while connected. | Implemented |
| W-9 | **Write audit log** (Tools > Log Device Writes to File…): while on, every device write (W-1), from any path, is appended to a CSV file with time, connection, endpoint, origin (Write Value dialog, Device Functions, `Script '<name>'`, Send Packet), slave, function, request and result. Writes refused before sending (read-only connection, not connected) are logged too. Each line is written before the write's caller continues. It's an app setting (it stays on across workspaces and restarts until turned off); the status bar shows it. See [10 §4](10-files-workspace-and-csv.md). | Implemented |
| W-10 | Monitor ports are receive-only: Gekpull never transmits on a port opened for monitoring ([14](14-serial-monitoring.md) MON-2). | Planned (phase 5) |

## 2. MCP server exposure

| # | Rule |
|---|------|
| M-1 | Listens on the loopback interface (127.0.0.1) only. |
| M-2 | Rejects requests with a non-loopback `Origin` header (403), against DNS rebinding from a browser. |
| M-3 | Can be turned off under **Tools > MCP Server**; the status bar shows its state. |
| M-4 | File tools (workspace, CSV) take absolute paths and only touch the local file system. |
| M-5 | Every control action is visible: in the UI (same view models) and in Traffic (`[MCP] …`). |
| M-6 | Planned (phase 6): optional bearer-token authentication, the token shown once in the app and stored in the OS keychain. |

## 3. Scripts

- Scripts run in a Jint sandbox: no file system, network or process access. The only way out is the API in
  [08](08-scripting.md).
- They are limited by recursion depth and stopped by cancellation; an endless loop is stopped with **Stop**.
- A workspace from someone else may contain scripts. They never run on load, only when the user presses **Run**.

## 4. Modbus/TCP Security (TLS)

Modbus has no authentication or encryption of its own. The Modbus/TCP Security specification adds TLS. Gekpull's
planned support (phase 6) is specified as requirements SEC-1 to SEC-8 in
[02 §6](02-transports-and-framing.md#6-modbustcp-security-planned-phase-6). Its key points:
- TLS 1.2 or later on port 802, with mutual X.509v3 authentication.
- Validation modes Strict, Chain only and Pin. There is no silent "accept anything".
- The simulator authorizes by role, read from the client certificate's role extension (OID 1.3.6.1.4.1.50316.802.1).
- Private keys and passwords are never stored in the workspace.
- A test-certificate generator for lab setups.

Until then, a network connection is plain text. Users should keep Modbus TCP on isolated networks or tunnel it
(VPN, SSH).

## 5. Updates and supply chain

- Updates come from the project's GitHub Releases (Velopack), are downloaded in the background, and apply only
  after **Restart to update** or at the next start.
- Release builds are produced by CI from a tagged commit.
- Planned: code signing for Windows installers, and notarization for macOS packages (phase 6).

## 6. Privacy

- Gekpull sends no telemetry. The only outbound connection it makes on its own is the update check to GitHub.
- Workspaces and CSV files stay where the user saves them.
