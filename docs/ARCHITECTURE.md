# Architecture

Two independent implementations of one spec ([protocol/PROTOCOL.md](../protocol/PROTOCOL.md)),
joined by a shared, machine-generated contract file
([protocol/test-vectors.json](../protocol/test-vectors.json)).

## 1. Component overview

```
MinecraftTunnel.Client (.NET 8)                    MinecraftTunnel (Paper plugin, Java 17)
┌───────────────────────────────┐                 ┌───────────────────────────────────────┐
│ Program (console REPL)        │                 │ MinecraftTunnelPlugin (lifecycle)     │
│ TunnelApp (orchestration)     │                 ├───────────────────────────────────────┤
├───────────────────────────────┤                 │ TransportListener (main thread)       │
│ Transport                     │                 │  └─ copies bytes, hands to executor   │
│  TransportClient (state mac… │                 ├───────────────────────────────────────┤
│  AuthCrypto (HMAC/HKDF)      │                 │ TransportHandler (worker thread)      │
│  TransportCodec / StreamParser│                 │  HELLO/ACK, tags, seq, fragments      │
│  Fragmentation                │                 │  PING/PONG, DATA echo/forward         │
├───────────────────────────────┤                 ├───────────────────────────────────────┤
│ Network                       │   TCP 25565     │ session/                              │
│  MinecraftConnection          │ <=============> │  TransportSession (per player)        │
│  FrameCodec (VarInt + zlib)   │  Minecraft 763  │  SessionRegistry + housekeeping       │
├───────────────────────────────┤  Custom Payload │ transport/                            │
│ Protocol                      │  channel:       │  TransportCodec, StreamParser,        │
│  VarInt / PacketBuffer        │  minecrafttunnel│  Fragmenter, FragmentReassembler,     │
│  PacketIds                    │  :transport     │  MessageType, ErrorCode               │
├───────────────────────────────┤                 ├───────────────────────────────────────┤
│ Configuration / Logging       │                 │ crypto/TransportCrypto, TokenBucket   │
└───────────────────────────────┘                 │ config/PluginConfig                   │
                                                  └───────────────────────────────────────┘
```

## 2. Why these boundaries

**Spec first.** PROTOCOL.md freezes the wire format before code: MTN header,
message types, HMAC formulas (HKDF-extract/expand built on HMAC-SHA256),
fragmentation envelope, error codes. Both implementations were written against
it; deviations surface as failing contract tests, not as "works on my machine".

**Shared vectors prove interop.** `VectorGenerator` (Java, `gradle
generateTestVectors`) deterministically derives key ids, direction keys and
10 wire messages (HELLO … pre-auth ERROR) and writes hex vectors to
`protocol/test-vectors.json`. `CryptoVectorsTest` (Java) and
`TestVectorInteropTests` (C#) both assert against the *same file*. If either
side changes its crypto/codec, at least one suite breaks.

**Threading (server).** Bukkit's `PlayerReceivePluginMessageEvent` fires on the
main thread; the plugin does only a defensive array copy there and hands bytes
to a single-threaded daemon executor (`MinecraftTunnel-Transport`). Parsing,
HMAC verification, sequence checks and reassembly never touch the main thread.
Outbound payloads are marshalled back to the main thread because
`player.sendPluginMessage` is not thread-safe. A periodic async task evicts
expired sessions and partially-reassembled messages.

**Connection model (client).** `MinecraftConnection` is a genuine minimal
1.20.1 client: Handshake (NextState 2) → Login Start (offline) →
Set Compression / Login Success (build-196 order: compression *first*, but
both are handled) → Play. In Play it first announces the transport channel via
`minecraft:register` (Paper silently drops server→client payloads on channels
the client never registered), then answers Keep Alive (0x23→0x12, i64) and
teleports (0x3C→0x00) so Paper never drops it, and routes every Custom Payload
to `TransportClient`. Everything else is parsed at the frame level and ignored
— the client never needs chunk or entity codecs.

## 3. MTN session lifecycle

```
client                                 server
  │  TCP + handshake + login (offline)    │   state: NOT CONNECTED
  ├──────────────────────────────────────►│
  │  HELLO  keyId|cNonce + HMAC(psk)      │   state: AWAIT_HELLO
  ├──────────────────────────────────────►│   verify keyId, tag, seq
  │  HELLO_ACK sNonce|cNonce + HMAC(psk)  │   derive k_s2c/k_c2s
  │◄──────────────────────────────────────┤   state: ESTABLISHED
  │  PING/PONG, DATA (fragmented)         │   per-message HMAC(k_dir)
  ├──────────────────────────────────────►│   + strict seq + token bucket
  │◄──────────────────────────────────────┤
  │  DISCONNECT (or TCP close/quit)       │
  ├──────────────────────────────────────►│   session removed
```

States on the client mirror this: `NotConnected → AwaitingAck → Established
→ Closed`. A failed tag, sequence regression or fatal parse error closes the
transport session immediately; the game connection may stay up so `reconnect`
can renegotiate HELLO from scratch.

## 4. Framing and fragmentation

- One MTN message ≤ 16 KiB (header 14 + payload, where payload = body + 32-byte
  tag). Minecraft's plugin-channel limit (32 767 B per payload) leaves room for
  batching several MTN messages in one Custom Payload.
- Logical messages larger than one MTN frame are split by `Fragmenter` into a
  12-byte envelope (`id|index|count`) + body; `FragmentReassembler` accepts
  out-of-order/duplicate fragments, enforces total size, pending count and a
  30 s deadline on both sides.
- Both `StreamParser`s (Java/C#) are byte-oriented: a message may be cut across
  two Custom Payloads, several may arrive in one; garbage before a valid magic
  is fatal (stream desynchronisation cannot be recovered safely).

## 5. Crypto design (PROTOCOL.md B.6)

- `keyId = HMAC(PSK, "MTN/KeyId")[0:16]` — lets the server select the right PSK
  without putting anything secret in the clear.
- HELLO tag = `HMAC(PSK, header ‖ keyId ‖ cNonce)`; HELLO_ACK tag =
  `HMAC(PSK, header ‖ sNonce ‖ cNonce)`. Echoing `cNonce` binds the ACK to this
  exact handshake (no reflection/replay of old ACKs).
- Direction keys: `PRK = HMAC(cNonce ‖ sNonce, PSK)` (HKDF-Extract),
  `k_c2s = HMAC(PRK, "MTN/v1/c2s" ‖ 0x01)`, `k_s2c` likewise. Post-handshake
  tag = `HMAC(k_dir, header ‖ body)` — keys are one-way and asymmetric per
  direction; PSK never appears in a computed-on-the-wire form.
- All verification uses constant-time comparison
  (`MessageDigest.isEqual` / `CryptographicOperations.FixedTimeEquals`).
- Pre-auth ERROR/DISCONNECT are intentionally untagged (no key material exists
  yet to authenticate them with; they are diagnostics, not commands).

## 6. Extensibility / forward paths

- **Forwarding**: `forward-data: true` turns the plugin into a peer-to-peer
  relay between every two established transport sessions — the groundwork for
  real tunnel semantics (currently `echo-data` loopback for testing).
- **Virtual connections**: a message-id-namespaced DATA stream layer above MTN
  could multiplex several logical TCP-like streams per player session.
- **Compression**: zlib already exists in the Minecraft frame layer; MTN stays
  uncompressed to keep the header/tag math simple (and the transport honest
  about what's on the wire).
- **Encryption**: MTN is auth+integrity only. If confidentiality is added,
  B.6's key schedule is the place (replace HMAC tags with an AEAD under the
  same direction keys, bump version byte).

## 7. Failure handling matrix

| Fault | Where detected | Reaction |
|---|---|---|
| Bad magic / truncated header | StreamParser (both sides) | fatal → close transport session |
| Unsupported MTN version | codec | ERROR `PROTOCOL_VERSION`, close |
| Unknown message type | codec | drop (client) / ERROR `UNKNOWN_TYPE` (server) |
| HELLO tag/keyId mismatch | handler | ERROR `AUTH_FAILED` (untagged), stay in AWAIT_HELLO |
| Seq regression | handler/session | client: close; server: ERROR `BAD_SEQUENCE` (keeps session) |
| Tag failure post-handshake | handler | drop session (possible tampering) |
| Oversize declared length | codec | ERROR `PAYLOAD_TOO_LARGE`, stream stays healthy |
| Fragment inconsistencies | reassembler | ERROR `FRAGMENT_ERROR`, pending dropped |
| Rate limit exceeded | TokenBucket | ERROR `RATE_LIMITED`, session kept |
| Idle timeout / quit / kick | housekeeping/listener | session removed server-side; client `reconnect` |
| TCP drop mid-login | MinecraftConnection | `ConnectionClosed` → REPL prompt, no crash |
