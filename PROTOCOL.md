# LCMP - LAN Chat Messaging Protocol

**Protocol Specification, Version 1** · *.NET reference implementation*

A custom application-layer protocol for one-to-one chat between two hosts on a
local network. Peer discovery uses UDP broadcast; the conversation runs over a
reliable TCP connection.

---

## 1. Overview and Design Goals

LCMP connects two roles:

| Role          | Responsibility                                                            |
| ------------- | ------------------------------------------------------------------------ |
| **Initiator** | Starts the conversation. Broadcasts a discovery request and listens (TCP).|
| **Recipient** | Listens for discovery requests addressed to its nickname and connects back.|

### Design goals

1. **Zero configuration.** A peer is found by *nickname* on the local network
   using a UDP broadcast - no central server, no pre-shared IP addresses.
2. **Reliability where it matters.** Discovery is best-effort (UDP, periodically
   re-broadcast); the conversation is carried over TCP so messages are ordered
   and not lost.
3. **Human-readable wire format.** Like HTTP and SMTP, every message is text and
   begins with a type token, which makes the protocol easy to debug and extend.
4. **Strict, simple exchange.** Messaging is *stop-and-wait*: a sender must
   receive a response to its message before sending the next one.
5. **Bounded and safe.** Every frame has a maximum size; malformed input is
   rejected rather than trusted.

### Design influences

| Protocol  | Idea borrowed by LCMP                                                  |
| --------- | --------------------------------------------------------------------- |
| **SMTP**  | Text, line-oriented messages with a short verb prefix; explicit replies.|
| **HTTP**  | A request/response discipline and a versioned message format.         |
| **DHCP**  | UDP broadcast to discover a party whose address is not yet known.     |
| **TCP**   | Stop-and-wait acknowledgement and an explicit connection-teardown handshake.|

---

## 2. Transport and Encoding Rules

### 2.1 Transports

| Phase        | Transport | Port                                                       |
| ------------ | --------- | ---------------------------------------------------------- |
| Discovery    | UDP       | Well-known discovery port, default **41234** (configurable)|
| Conversation | TCP       | Chosen by the Initiator, advertised inside the DISCOVER msg|

### 2.2 Frame format

Every LCMP message - on UDP and on TCP - is a single **frame**:

```
<TYPE> <SP> <JSON-BODY> <LF>
```

| Element       | Description                                                                  |
| ------------- | ---------------------------------------------------------------------------- |
| `<TYPE>`      | ASCII upper-case token naming the message purpose (the required type prefix). |
| `<SP>`        | One space character, `0x20`.                                                 |
| `<JSON-BODY>` | A UTF-8 JSON **object** carrying the message fields.                          |
| `<LF>`        | One line-feed, `0x0A`, terminating the frame.                                |

Example frame (bytes shown literally):

```
MSG {"v":1,"ts":"2026-06-14T13:21:00.000Z","seq":4,"text":"hello"}\n
```

### 2.3 Encoding rules

1. **Character set:** UTF-8 throughout.
2. **One frame per line.** The JSON serializer escapes any newline inside a
   string as `\n`, so a frame body can never contain a literal `0x0A`. The
   receiver therefore splits the TCP byte stream on `0x0A` to recover frames.
3. **Framing on TCP:** read bytes, buffer them, and emit a frame each time a
   `0x0A` is found. Partial frames are kept until completed
   (see `FrameStream`).
4. **Framing on UDP:** one DISCOVER frame per datagram.
5. **Size limit:** a frame must not exceed **65 536 bytes** (`MaxFrameBytes`).
   The text of a `MSG` must not exceed **4 096 characters** (`MaxTextChars`).
6. **Common fields.** Every frame body - on UDP and TCP - automatically carries:
   - `v` (integer): the protocol version. A receiver that reads an unsupported
     `v` answers with `ERR{UNSUPPORTED_VERSION}` (and ignores it on UDP).
   - `ts` (string): the sender's send time as an ISO-8601 UTC timestamp.

   The per-type field tables in Section 4 list only the *type-specific* fields; `v` and
   `ts` are implied on every message.
7. **Unknown fields** in a body are ignored, allowing forward-compatible
   extension.

---

## 3. Message Types

LCMP defines nine message types. The four categories required by the assignment
map onto them as shown.

| Type       | Category (assignment)        | Transport | Direction              | Purpose                                   |
| ---------- | ---------------------------- | --------- | ---------------------- | ----------------------------------------- |
| `DISCOVER` | (discovery)                  | UDP       | Initiator -> broadcast  | Advertise a chat request to a nickname.   |
| `HELLO`    | **Handshaking message**      | TCP       | Recipient -> Initiator  | Present the request UUID to connect.      |
| `ACCEPT`   | **Handshaking response**     | TCP       | Initiator -> Recipient  | Handshake succeeded.                      |
| `REJECT`   | **Handshaking response**     | TCP       | Initiator -> Recipient  | Handshake refused (with a reason).        |
| `MSG`      | **Text message**             | TCP       | Either direction       | A line of chat text with a sequence no.   |
| `ACK`      | Text-message response        | TCP       | Either direction       | Acknowledge a received `MSG`.             |
| `BYE`      | **Connection close request** | TCP       | Either direction       | Ask to end the conversation.              |
| `BYE-ACK`  | Close response               | TCP       | Either direction       | Confirm the close.                        |
| `ERR`      | Error notification           | TCP       | Either direction       | Report a protocol violation.              |

---

## 4. Message Format Definitions

All fields live in the JSON body. **R** = required, **O** = optional. In addition
to the fields below, **every** message carries the common fields `v` (protocol
version) and `ts` (ISO-8601 UTC send time), as described in Section 2.3.

### 4.1 `DISCOVER` (UDP broadcast)

| Field      | Type    | R/O | Description                                                  |
| ---------- | ------- | --- | ------------------------------------------------------------ |
| `uuid`     | string  | R   | Randomly generated UUID identifying this request.            |
| `from`     | string  | R   | The Initiator's own nickname.                                |
| `target`   | string  | R   | The **Recipient's nickname** being sought.                   |
| `tcpPort`  | integer | R   | TCP port on which the Initiator is listening.                |
| `deadline` | string  | R   | Absolute **deadline** (ISO-8601 UTC) to receive a handshake. |

> The Initiator's **IP address is not carried in the body**; the Recipient reads
> it from the *source address* of the received UDP datagram
> (`UdpReceiveResult.RemoteEndPoint`).

Example:

```
DISCOVER {"v":1,"ts":"2026-06-14T13:21:00.000Z","uuid":"ab01ca31-...","from":"alice","target":"bob","tcpPort":49227,"deadline":"2026-06-14T13:21:15.000Z"}
```

### 4.2 `HELLO` (handshaking message, Recipient -> Initiator)

| Field  | Type   | R/O | Description                                       |
| ------ | ------ | --- | ------------------------------------------------- |
| `uuid` | string | R   | The UUID copied from the DISCOVER being answered. |
| `nick` | string | O   | The Recipient's nickname (for display).           |

### 4.3 `ACCEPT` (handshaking response - success)

| Field           | Type   | R/O | Description                          |
| --------------- | ------ | --- | ------------------------------------ |
| `uuid`          | string | R   | Echo of the accepted request's UUID. |
| `initiatorNick` | string | O   | The Initiator's nickname.            |

### 4.4 `REJECT` (handshaking response - failure)

| Field    | Type   | R/O | Description                   |
| -------- | ------ | --- | ----------------------------- |
| `reason` | string | R   | One of the reason codes below.|

| `reason`            | Meaning                                              |
| ------------------- | ---------------------------------------------------- |
| `UNKNOWN_UUID`      | The UUID does not match a live request.              |
| `DEADLINE_EXPIRED`  | The request's deadline had passed when HELLO arrived.|
| `SESSION_TAKEN`     | The Initiator already accepted another Recipient.    |

### 4.5 `MSG` (text message)

| Field  | Type    | R/O | Description                                          |
| ------ | ------- | --- | ---------------------------------------------------- |
| `seq`  | integer | R   | Per-sender sequence number, starting at 1, +1 each.  |
| `text` | string  | R   | The chat text (≤ `MaxTextChars` characters).         |

### 4.6 `ACK` (text-message response)

| Field | Type    | R/O | Description                                |
| ----- | ------- | --- | ------------------------------------------ |
| `ack` | integer | R   | The `seq` of the `MSG` being acknowledged. |

### 4.7 `BYE` / `BYE-ACK` (connection close)

Both have an empty body (apart from the common fields). `BYE` requests teardown;
`BYE-ACK` confirms it.

### 4.8 `ERR` (error notification)

| Field    | Type   | R/O | Description                |
| -------- | ------ | --- | -------------------------- |
| `code`   | string | R   | One of the error codes below.|
| `detail` | string | O   | Human-readable detail.     |

| `code`                | Meaning                                         |
| --------------------- | ----------------------------------------------- |
| `MALFORMED_FRAME`     | Body was not valid JSON, or frame too large.    |
| `UNKNOWN_TYPE`        | Type token not recognised.                      |
| `UNEXPECTED_STATE`    | Valid type, but not allowed in the current state.|
| `TEXT_TOO_LONG`       | `MSG` text exceeded `MaxTextChars`.             |
| `UNSUPPORTED_VERSION` | The frame's `v` is not a supported version.     |

---

## 5. Communication Workflow

### 5.1 Sequence (normal, successful conversation)

```
   Initiator (alice)                                   Recipient (bob)
        |                                                    |
        |  bind TCP :P, start listening                      |  listening on UDP :41234
        |                                                    |
        | === UDP broadcast ===============================> |
        |   DISCOVER {uuid, from:alice, target:bob,          |  target == "bob"?  yes
        |             tcpPort:P, deadline:D}                 |  user accepts?     yes
        |                                                    |
        | <----------------- TCP connect -------------------|   (to alice_IP : P)
        |                                                    |
        | <===== HELLO {uuid, nick:bob} ====================|   (handshaking message)
        |                                                    |
        |  uuid valid?  deadline ok?  -> yes                 |
        | ====== ACCEPT {uuid, initiatorNick:alice} =======> |   (handshaking response)
        |                                                    |
        |  ----------- conversation established ------------ |
        |                                                    |
        | ====== MSG {seq:1, text:"hi"} ===================> |
        | <===== ACK {ack:1} ==============================  |   response before next send
        |                                                    |
        | <===== MSG {seq:1, text:"hello"} ================  |
        | ====== ACK {ack:1} ==============================> |
        |                                                    |
        | ====== BYE {} ==================================> |   (close request)
        | <===== BYE-ACK {} ==============================  |
        |                                                    |
        |  close TCP                                   close TCP
```

### 5.2 Re-broadcast and deadline

The Initiator re-sends the `DISCOVER` frame every **2 seconds** until a valid
handshake completes or the **deadline** is reached. UDP datagrams may be lost, so
periodic re-broadcast improves the chance of delivery; the Recipient
**de-duplicates** by `uuid` so repeats are harmless. If the deadline passes with
no accepted handshake, the Initiator stops and exits (process exit code `2`).

### 5.3 Stop-and-wait messaging ("simplex" mode)

After `ACCEPT`, each side may have **at most one unacknowledged `MSG`
outstanding**. A sender that has sent `MSG(seq)` must wait for `ACK(seq)` before
it is permitted to send its next `MSG`. A received `MSG` is answered with an
`ACK` immediately, then displayed. This realises the requirement that *each
message requires a response before the next message is sent*.

A sender does not wait indefinitely: if the `ACK` for an outstanding `MSG` does
not arrive within **`ACK_TIMEOUT` (30 s)**, the sender abandons the wait, warns
the user that the message may not have been delivered, and is free to send again.

---

## 6. State Machines

### 6.1 Initiator

```
                 +-----------+
                 |   START   |
                 +-----------+
                       | bind TCP, send DISCOVER
                       v
                 +-----------+   deadline elapsed, no handshake
                 |DISCOVERING|------------------------------> [ TIMED_OUT ] -> END
                 | & LISTEN  |
                 +-----------+
                       | TCP connection + HELLO received
                       v
                 +-----------+   uuid mismatch  -> send REJECT(UNKNOWN_UUID) ----+
                 | VALIDATING|   deadline past  -> send REJECT(DEADLINE_EXPIRED)-+--> drop conn,
                 +-----------+                                                   |    keep LISTENING
                       | valid: send ACCEPT                                      |
                       v                                                         |
                 +-----------+ <-------------------------------------------------+
                 | CONNECTED |
                 +-----------+
                       | BYE sent/received, ACKed
                       v
                     [ END ]
```

### 6.2 Recipient

```
        +-----------+
        |   IDLE    |  listening on UDP
        +-----------+
              | DISCOVER for me + user accepts
              v
        +-----------+
        | CONNECTING|  TCP connect to initiator_IP:tcpPort, send HELLO
        +-----------+
              | response
        +-----+-----+----------------------+
        |                                  |
  ACCEPT|                            REJECT|/ERR
        v                                  v
  +-----------+                      +-----------+
  | CONNECTED |                      | REFUSED   | -> back to IDLE
  +-----------+                      +-----------+
        | BYE sent/received, ACKed
        v
      [ END ]
```

---

## 7. Error Handling

| Situation                                   | Detection                          | Action                                                        |
| ------------------------------------------- | ---------------------------------- | ------------------------------------------------------------- |
| DISCOVER for a different nickname           | `target != myNick`                 | Recipient ignores silently.                                   |
| Duplicate DISCOVER (re-broadcast)           | `uuid` already seen                | Recipient ignores.                                            |
| DISCOVER already expired                    | `now > deadline`                   | Recipient ignores (logs a note).                              |
| HELLO with wrong UUID                       | `uuid != request.uuid`             | Initiator sends `REJECT{UNKNOWN_UUID}`, closes that socket.   |
| HELLO after deadline                        | `now > deadline`                   | Initiator sends `REJECT{DEADLINE_EXPIRED}`, closes socket.    |
| Second Recipient connects after ACCEPT      | already `CONNECTED`                | Initiator sends `REJECT{SESSION_TAKEN}`, closes socket.       |
| Malformed frame / oversized frame           | JSON parse fails / size > max      | Receiver sends `ERR{MALFORMED_FRAME}`.                        |
| Unsupported protocol version                | `body.v != Version`                | Receiver sends `ERR{UNSUPPORTED_VERSION}` (ignored on UDP).   |
| Unexpected type for the current state       | e.g. `MSG` before `ACCEPT`         | Receiver sends `ERR{UNEXPECTED_STATE}`.                       |
| Over-long chat text                         | `len(text) > MaxTextChars`         | Sender refuses to send it locally; not transmitted.           |
| Second `MSG` before previous `ACK`          | `AwaitingAck != null`              | Sender refuses locally and prompts the user to wait.          |
| No `ACK` for a sent `MSG`                    | 30 s `ACK_TIMEOUT` timer           | Sender warns the user and releases the wait (may resend).     |
| Peer disconnects unexpectedly               | TCP read returns 0 / throws        | Session is torn down and the app exits cleanly.               |
| Deadline reached with no handshake          | timer                              | Initiator stops broadcasting and exits with code `2`.         |
| No `BYE-ACK` after `BYE`                     | 2 s timer                          | Initiator/Recipient closes anyway.                            |

---

## 8. Assumptions and Limitations

1. **Single LAN, IPv4, no NAT.** Discovery relies on UDP broadcast reaching the
   Recipient, and on the UDP source IP being directly reachable over TCP.
2. **Nicknames are unique** on the segment and are not authenticated. Anyone who
   knows a nickname can answer a discovery. LCMP has **no encryption or
   authentication** - it is a teaching protocol, not a secure messenger.
3. **One conversation at a time.** Each Initiator seeks exactly one Recipient and
   accepts the first valid handshake; others receive `SESSION_TAKEN`.
4. **The UUID is the only request credential.** It is a random 122-bit GUID, so
   guessing a live request within its (short) deadline is impractical, but it is
   not a cryptographic secret.
5. **Clock skew.** The `deadline` is an absolute UTC timestamp; large clock
   differences between the two hosts could cause premature or late expiry. On a
   LAN this is normally negligible.
6. **Same-machine demos.** The Initiator also sends the broadcast to `127.0.0.1`
   so both apps can be demonstrated on one computer without extra configuration;
   duplicates are de-duplicated by `uuid`.
7. **Message size** is capped (4 096 chars of text, 64 KiB per frame). Larger
   payloads or file transfer are out of scope for version 1.

---

## 9. Constants Summary

| Name                  | Value                | Meaning                              |
| --------------------- | -------------------- | ------------------------------------ |
| `Version`             | `1`                  | Protocol version (the `v` field).    |
| `DefaultDiscoveryPort`| `41234`              | Default UDP discovery port.          |
| `MaxFrameBytes`       | `65536`              | Largest allowed frame.               |
| `MaxTextChars`        | `4096`               | Largest `MSG` text.                  |
| `DefaultAckTimeoutMs` | `30000`              | Max wait for a `MSG`'s `ACK`.        |
| Re-broadcast interval | `2000 ms`            | DISCOVER repeat period.              |
| `FrameDelimiter`      | `0x0A` (`\n`)        | Terminates every frame.              |
