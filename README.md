# LCMP - LAN Chat Messaging (.NET)

A custom application-layer chat protocol for a local network, with two
applications that implement it:

- **Initiator** - starts a conversation by broadcasting a discovery request.
- **Recipient** - listens for requests addressed to its nickname and connects back.

Discovery uses **UDP broadcast**; the conversation runs over **TCP** with a
stop-and-wait message exchange. The full wire protocol is specified in
[`PROTOCOL.md`](./PROTOCOL.md).

## Requirements

- **.NET SDK 8.0+** (the project targets `net8.0`). Uses only the base class
  library - **no NuGet packages** to restore.

```
Backend2/
├── PROTOCOL.md                 # Protocol specification (main design document)
├── README.md                   # This file
├── Lcmp.slnx                   # Solution
├── Dockerfile                  # Build + run in a Linux container
├── docker-compose.yml          # Automated two-container discovery demo
├── publish.ps1                 # Publish self-contained exes (Windows fallback)
├── src/
│   ├── Lcmp.Core/              # Class library - protocol + apps (the logic)
│   │   ├── Protocol.cs         #   wire format: types, encode/parse
│   │   ├── Frame.cs            #   Frame, LcmpException, FrameStream (reassembly)
│   │   ├── ChatSession.cs      #   stop-and-wait chat + ACK timeout
│   │   ├── TcpConnection.cs    #   thread-safe send + background read loop
│   │   ├── UserIo.cs           #   IUserIo abstraction + ConsoleUserIo
│   │   ├── CliArgs.cs          #   --key value argument parser
│   │   ├── InitiatorApp.cs     #   Initiator state machine
│   │   └── RecipientApp.cs     #   Recipient state machine
│   ├── Lcmp.Initiator/         # Console app -> initiator.exe
│   └── Lcmp.Recipient/         # Console app -> recipient.exe
└── test/
    ├── Lcmp.Tests/             # Self-contained test runner (no framework)
    └── real-procs.ps1          # Drives the two real executables (see note below)
```

The app logic lives in `Lcmp.Core` behind an `IUserIo` abstraction, so the two
console apps are thin entry points and the whole system is testable in-process.

## Build

```powershell
dotnet build Lcmp.slnx
```

## Run with Docker (recommended - bypasses Smart App Control, and is the most authentic demo)

Running in Linux containers avoids Windows Smart App Control entirely (it only
governs binaries on the Windows host). It is also the closest thing to the
assignment's real scenario: **two separate hosts** performing UDP-broadcast
discovery and TCP messaging.

Build the image once:
```powershell
docker build -t lcmp .
```

**Automated cross-container demo** (recipient auto-accepts; initiator discovers it
over UDP broadcast and completes the handshake):
```powershell
docker compose up --build
# watch for "Handshake ACCEPTED" in both logs, then Ctrl+C and:
docker compose down
```

**Interactive chat in two terminals** (a shared user-defined network is required
so the UDP broadcast reaches the other container):
```powershell
docker network create lcmpnet

# Terminal 1 - Recipient "bob"
docker run -it --rm --name bob   --network lcmpnet lcmp recipient.dll --nick bob

# Terminal 2 - Initiator "alice"
docker run -it --rm --name alice --network lcmpnet lcmp initiator.dll --target bob --nick alice --bcast 255.255.255.255
```
Accept the invitation in bob's terminal, then type messages in either; `/quit` ends it.
Clean up the network afterwards with `docker network rm lcmpnet`.

**Run the test suite in the container:**
```powershell
docker run --rm lcmp Lcmp.Tests.dll
```

## Quick start (two terminals on the same machine)

Because the Initiator also broadcasts to `127.0.0.1`, a single-machine demo needs
no special flags beyond pointing both at the same discovery port.

**Terminal 1 - Recipient "bob":**
```powershell
dotnet run --project src/Lcmp.Recipient -- --nick bob
```

**Terminal 2 - Initiator "alice" looking for "bob":**
```powershell
dotnet run --project src/Lcmp.Initiator -- --target bob --nick alice --timeout 30
```

Bob is prompted to accept. After acceptance, type a line and press Enter in
either window to chat. A sender must wait for the `delivered (ack #...)` confirmation
before sending its next line. Type `/quit` to end the conversation.

> Note: arguments after `--` are passed to the app (not to `dotnet`).

## Running across two machines (real LAN)

On host B (the recipient):
```powershell
dotnet run --project src/Lcmp.Recipient -- --nick bob
```

On host A (the initiator) - the default broadcast address `255.255.255.255`
reaches the LAN:
```powershell
dotnet run --project src/Lcmp.Initiator -- --target bob --nick alice
```

If your network uses a specific subnet broadcast address, pass it explicitly,
e.g. `--bcast 192.168.1.255`.

## Command-line options

**Initiator**

| Flag          | Default           | Description                                  |
| ------------- | ----------------- | -------------------------------------------- |
| `--target`    | *(required)*      | Nickname of the Recipient to reach.          |
| `--nick`      | `initiator`       | Your own display nickname.                   |
| `--timeout`   | `30`              | Seconds to wait for a handshake (deadline).  |
| `--tcp-port`  | `0` (OS-assigned) | TCP port to listen on for the chat.          |
| `--disc-port` | `41234`           | UDP discovery port (must match Recipient).   |
| `--bcast`     | `255.255.255.255` | UDP broadcast address to send DISCOVER to.   |

**Recipient**

| Flag          | Default      | Description                                     |
| ------------- | ------------ | ----------------------------------------------- |
| `--nick`      | *(required)* | The nickname this Recipient answers to.         |
| `--disc-port` | `41234`      | UDP discovery port (must match Initiator).      |
| `--auto`      | off          | Auto-accept invitations without prompting.      |

## Tests

A self-contained runner (no test framework / no NuGet) covers the wire framing,
the session stop-and-wait + ACK-timeout logic, and a **full in-process
end-to-end conversation over real loopback UDP + TCP sockets**:

```powershell
dotnet run --project test/Lcmp.Tests
```

Expected: `All tests passed.` (10 checks).

The end-to-end test instantiates the real `InitiatorApp` and `RecipientApp` with
a scripted `IUserIo`, so discovery, handshake, acknowledged messaging and the
graceful close are all exercised against the real network stack.

## Demonstrating error conditions

- **Deadline expiry** - start only the Initiator with a short timeout; it
  re-broadcasts, then gives up (process exit code `2`):
  ```powershell
  dotnet run --project src/Lcmp.Initiator -- --target ghost --timeout 3
  ```
- **Unknown nickname** - a Recipient whose `--nick` does not match the
  Initiator's `--target` silently ignores the broadcast.
- **Rejected handshake** - if the deadline passes before the Recipient's `HELLO`,
  the Initiator replies `REJECT {DEADLINE_EXPIRED}`.
- **Busy Initiator** - a second Recipient that connects after one is accepted
  receives `REJECT {SESSION_TAKEN}`.
- **Unanswered message** - if a peer stops acknowledging, the sender warns after
  30 s (`ACK_TIMEOUT`) instead of waiting forever, and may resend.
- **Version mismatch** - a frame whose `v` is unsupported is answered with
  `ERR {UNSUPPORTED_VERSION}`.

## Windows Application Control note (Smart App Control)

On Windows 11 machines with **Smart App Control** enabled (enforced), running the
freshly built DLL via `dotnet run` can be blocked at load time with
`System.IO.FileLoadException ... (0x800711C7)`. This is a machine security policy,
not a defect in this code.

**Recommended fix: run it in Docker** (see the "Run with Docker" section above).
Linux containers are not subject to Windows Smart App Control, so both apps run
reliably and even demonstrate the real two-host UDP-broadcast scenario.

A self-contained publish (`.\publish.ps1`, then run `.\publish\<app>\<app>.exe`)
can also work, but Smart App Control may allow a freshly published binary only
until its cloud reputation verdict resolves, then block it - so Docker is the
dependable option on a SAC-enforced machine.

You can verify the state of the policy with:
```powershell
(Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy').VerifiedAndReputablePolicyState
# 0 = Off, 1 = On (enforced), 2 = Evaluation
```

Either way, `dotnet run --project test/Lcmp.Tests` always works (the test host is
permitted) and exercises the full system over real loopback sockets.

## How it maps to the assignment

| Requirement                                   | Where                                                |
| --------------------------------------------- | ---------------------------------------------------- |
| UDP broadcast discovery (nickname, deadline, TCP port, UUID) | `DISCOVER` frame - `InitiatorApp.cs`, `PROTOCOL.md` Section 4.1 |
| Initiator listens on its TCP port             | `InitiatorApp.cs` (`TcpListener`)                    |
| Recipient connects using the broadcast's IP   | `RecipientApp.cs` (`RemoteEndPoint.Address`)         |
| Handshake with UUID + validation              | `HELLO`/`ACCEPT`/`REJECT` - UUID & deadline checks   |
| Type prefix on every message                  | Frame format `TYPE <SP> JSON` - `Protocol.cs`        |
| Response required before next message         | Stop-and-wait `MSG`/`ACK` - `ChatSession.cs`         |
| Connection-close request                      | `BYE`/`BYE-ACK` - `ChatSession.cs`                   |
| Error handling & edge cases                   | `REJECT`/`ERR` + `PROTOCOL.md` Section 7                     |
