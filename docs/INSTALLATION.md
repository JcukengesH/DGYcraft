# Installation

Two pieces: the **server plugin** (goes onto the Minecraft server) and the
**client** (runs on your Windows PC).

## 1. Server plugin

### Requirements
- Paper 1.20.1 (build tested: #196). Spigot-compatible APIs are used, but
  only Paper is tested.
- Java 17+ on the server.
- The server may run in **offline-mode**; the plugin does not depend on Mojang
  authentication. It does **not** support servers with online-mode if the
  client you use cannot log in normally — the client itself is an
  offline-mode login client.

### Option A — build from source
```powershell
cd server\MinecraftTunnel
gradle build          # produces build\libs\MinecraftTunnel-1.0.0.jar
```

### Option B — prebuilt jar
Copy `MinecraftTunnel-1.0.0.jar` (from `server\MinecraftTunnel\build\libs\`)
into the server's `plugins\` folder and restart / `/reload`.

On first start the plugin:
1. creates `plugins/MinecraftTunnel/config.yml`,
2. creates `plugins/MinecraftTunnel/secret.key` with a random 32-byte base64
   secret (unless one is provided — see below),
3. registers the channel `minecrafttunnel:transport`.

### Setting the shared secret (PSK)
Priority, highest first:
1. Environment variable `MINECRAFTTUNNEL_SECRET` (base64, 16–64 bytes decoded),
2. existing file `plugins/MinecraftTunnel/secret.key` (one base64 line),
3. auto-generated on first start.

For a hosted server (e.g. falix.gg) where you cannot set environment
variables: put the base64 string into `plugins/MinecraftTunnel/secret.key`
via the file manager, then restart.

### config.yml (defaults shown)
```yaml
channel: "minecrafttunnel:transport"
max_message_size: 16384      # one MTN message, bytes
max_fragment_body: 8192      # logical payload per DATA frame
max_reassembled_size: 1048576
session_timeout_seconds: 60  # idle expiry
hello_timeout_seconds: 10
max_pending_fragments: 16
rate_limit:
  messages_per_second: 64
  burst: 128
echo_data: true              # loopback — used by the integration tests
forward_data: false          # relay between transport sessions
secret_env: "MINECRAFTTUNNEL_SECRET"
secret_file: "secret.key"
```

### Manual install on a remote host (example.falix.gg style panel)
1. Web panel → File manager → `plugins/` → upload `MinecraftTunnel-1.0.0.jar`.
2. `server.properties` → `online-mode=false` (panel setting) if your client is
   the offline one.
3. Create `plugins/MinecraftTunnel/secret.key` containing the base64 secret
   (generate one locally: PowerShell
   `[Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Max 256 }) -as [byte[]])`
   — prefer writing `[Security.Cryptography.RandomNumberGenerator]::GetBytes(32)`).
4. Restart the server. Console should show
   `[MinecraftTunnel] enabled (channel minecrafttunnel:transport)`.

## 2. Client

### Requirements
- Windows x64 (any recent build), and either the
  [.NET 8 runtime](https://dotnet.microsoft.com/download/dotnet/8.0) or the
  self-contained published binary.

### Build
```powershell
cd client
dotnet build MinecraftTunnel.sln -c Release
# binary: MinecraftTunnel.Client\bin\Release\net8.0\MinecraftTunnel.Client.exe
```

### Self-contained single file (no runtime needed on target PC)
```powershell
dotnet publish client\MinecraftTunnel.Client -c Release -r win-x64 `
    --self-contained -p:PublishSingleFile=true
```

### Configuration
Copy `client\client.json.example` next to the exe as `client.json`
(or to `%LOCALAPPDATA%\MinecraftTunnel\client.json`) and edit:

```json
{
  "host": "play.example.com",
  "port": 25565,
  "username": "TunnelClient",
  "pskBase64": "<same base64 as server secret.key>"
}
```

Precedence: built-in defaults < `client.json` < environment
(`MTN_HOST`, `MTN_PORT`, `MTN_USER`, `MTN_PSK`, `MTN_SECRET_FILE`) <
command line (`--host --port --user --channel --secret --secret-file
--config --debug`).

The secret is never stored inside the executable or the repository.

## 3. First run

```powershell
MinecraftTunnel.Client.exe --host 127.0.0.1 --secret-file ..\secret.key
```

Expected output:

```text
====================================
       MINECRAFT TUNNEL CLIENT
====================================
Server: 127.0.0.1:25565
...
[+] TCP connection established (127.0.0.1:25565)
[+] Minecraft handshake completed
[+] Login successful (uuid=...)
[+] Compression: zlib, threshold=256
[+] HELLO_ACK received — authenticated transport session
Status: CONNECTED
>
```

If instead you see
`[-] server requested encryption (online-mode is on)` — the target server
requires a legitimate Mojang login; use an offline-mode test server.

### Other failure modes (all observed locally)

| Client output | Meaning |
|---|---|
| `[-] login failed: unexpected packet 0xNN during login` | The server is not 1.20.1 / protocol 763, or the handshake state is wrong. Check `server.properties` and the Paper version. |
| `[-] HELLO_ACK timeout - server plugin not responding on channel` | `MinecraftTunnel` is not installed, `channel:` differs between plugin config and client config, or the secrets differ (older clients that skipped `minecraft:register` hit this too — Paper drops payloads on unregistered channels). |
| `[!] server transport error (pre-auth): AUTH_FAILED: unknown key id` | The client PSK is not the server secret. The server logs `HELLO with unknown keyId`. |
| `[-] file is N B, transport accepts at most M B per logical message` | The payload exceeds `max-reassembled-size`; raise it on both sides or split the data. |
