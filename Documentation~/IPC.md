# OpenWorld IPC: game → client app → server

Built: `Runtime/Udon/OpenWorldLink.cs` (world), `Link~/` openworld-link (client), `POST /ipc` in `Server~/` openworld-host (server).

## Setup

1. Server: put a long random secret in `keys/<world>.txt` next to openworld-host and run it (`--keys keys --data data`; https via Caddy / a Cloudflare Tunnel).
2. World: add **OpenWorldLink** to any GameObject; set **Server Url** (`https://…/`), **World Name** (= the key file's name, no dots) and **Key** (same secret).
   Other U# scripts send with `link._Send("score", json)` (json from `VRCJson.TrySerializeToJson`, or a hand-built string).
3. Players (PC): run `openworld-link.exe` while playing and answer `y` once when it asks about your server.

```
VRChat (Udon)  --Debug.Log-->  output_log_*.txt  --tail-->  openworld-link (client, Rust)  --HTTPS POST-->  openworld-host /ipc (server, Rust)
      ^                                                                                                              |
      +---------------------------- VRCStringDownloader, baked URL (optional return path) ---------------------------+
```

**First check whether you need it.** Per-player saves up to 100 KB per world already work with VRChat Persistence
(PlayerData / PlayerObject), with no app at all. This pipe is for data that must **leave VRChat**: cross-instance or
cross-world leaderboards, a web map of player builds, sharing chunk edits between instances, analytics, or more
than 100 KB.

## 1. What the game logs

One line per message, written by a small U# `OpenWorldLink` behaviour:

```
[OWL1] <session> <seq> <type> <payload> <mac>
```

| field | example | notes |
|---|---|---|
| `[OWL1]` | | Marker and format version. The app ignores every other line. |
| `session` | `k3F9xQ2a` | 8 random base62 characters, made once when the world loads. Lets the server spot replays and restarts. |
| `seq` | `17` | Starts at 0 and goes up by one per line in this session. |
| `type` | `edit` | A short word: `hello`, `edit`, `score`, … |
| `payload` | `eyJ4Ijo0LC…` | Base64url of a small JSON object. Keep the whole line under about 1 KB, and batch inside the world if needed. |
| `mac` | `9f2c41d0a7b3e865` | The first 16 hex characters of HMAC-SHA256(key, `session seq type payload`). |

The first line of each session is `hello`. Its payload is `{"world":"<id>","server":"https://…/","name":"<displayName>"}`.
That line is how the app learns where to send, so the app needs **no configuration**.

**About the hash, honestly:**
- Udon has no crypto API (checked: there is no SHA, MD5 or HMAC node), so SHA-256 and HMAC have to be written in pure U#. That's about 150 lines, and a line of this size costs a few milliseconds.
- The key lives inside the world, and anyone can decompile a world. So the MAC stops casual log edits and copy-paste. It does **not** stop a determined cheater.
- Treat the data as "probably honest": validate ranges on the server and never trust a score blindly.

## 2. The client: openworld-link (tiny, Windows)

- One `.exe` (about 1.8 MB, https included) with no installer. Double-click it and it runs in a small console window. It does nothing until VRChat writes a log.
- It follows the newest `%USERPROFILE%\AppData\LocalLow\VRChat\VRChat\output_log_*.txt`, and switches to a new file when VRChat restarts. `--log FILE` follows one file instead (testing).
- It only reads `[OWL1]` lines, plus VRChat's own `User Authenticated: <name> (usr_…)` line to learn the player's `usr_` id. Udon can't see that id.
- **Consent:** when a `hello` names a server it hasn't seen before, it asks once in its console: `World "w" wants to send its data to https://…/ Allow? [y/N]`. The answer is saved in `link.json` next to the exe. Servers must be https, except `http://127.0.0.1:`/`localhost:` for testing. This stops any random world from using the app to send data anywhere.
- Every 2 s it sends the pending lines for each server and world in one `POST` (up to 500 lines). If the server is offline it keeps them queued (capped at 1 MB) and retries. `link.json` saves how far the log was sent only once the queue is empty, so after a restart it re-reads the unsent part; the server drops lines it already has.
- It never sends anything except `[OWL1]` lines and the `usr_` id: no chat, no other log content.

**Platforms:**
- **Windows: yes.**
- **Quest/Android and iOS: no.** Other apps can't read VRChat's log there; Android scoped storage and the iOS sandbox block it. There's no workaround without root or ADB, so the client is PC-only.
- Quest players can still receive data through the return path (§4), just not send it.

## 3. The server: `POST /ipc` on openworld-host

It's the same binary as the stream host, with a new route. Request:

```json
{ "world": "w1", "user": "usr_…", "lines": ["[OWL1] k3F9xQ2a 0 hello … 9f2c…", "…"] }
```

For each line the server:
1. checks the MAC with the world's key (`keys/<world>.txt`);
2. checks that `seq` is greater than the last `seq` it saw for that session. This is kept in memory, so a server restart accepts one replay of old lines;
3. caps the line size (2 KB), the lines per request (500) and the body size (256 KB).

It appends the good lines to `data/<world>/<yyyy-mm-dd>.jsonl` as `{"t":…,"user":…,"session":…,"seq":…,"type":…,"payload":…}` (the date is UTC). The reply is `{"ok":N,"bad":M}`. Each IP may make 10 requests per second (429 after that). An unknown world gets 404.

Your own code reads those `.jsonl` files to build leaderboards, maps and so on. That code stays separate from the host.

## 4. Return path (optional, phase 2)

The world can only fetch **baked** URLs, for example `https://host/ipc/me`. The server answers that request by matching the requesting IP to the IP that the player's openworld-link last posted from. On a PC, the game and the app share the same IP. Two drawbacks:
- players behind the same home NAT can be confused, so the reply carries `usr_`/`name` and the world checks it against the local player;
- it only works while the app is running.

Shared data, such as a leaderboard or the edits from all instances, needs no matching: it's just another baked file the server rewrites.

## Status

- Done and tested:
  - OpenWorldLink: `LinkTests` checks SHA-256, RFC 4231 HMAC, a key longer than a block, and one line shared with the Rust tests.
  - `/ipc`: 2 cargo tests.
  - openworld-link: 3 cargo tests.
- ClientSim end to end: OpenWorldLink logged to `Editor.log`; openworld-link (`--log Editor.log`) posted the hello and 2 edits (one with Thai and accented text). The host verified the macs computed in the Udon VM and stored all 3. A replayed line and one with an edited seq got `bad`. Two sends cost about 3.7 ms in Udon.
- Real VRChat client (Build & Test of the test scene, with another VRChat already running): openworld-link switched to the new client's log and posted the hello; the host verified and stored it with the real `usr_` id and display name. Real line: `2026.10.28 12:40:12 Debug      -  [OWL1] …`; VRChat writes `User Authenticated: <name> (usr_…)` with no `[Behaviour]` prefix. The newest log is picked by creation time, because with two clients open both files keep changing.
- Not yet: Quest (it can't run the client, but OpenWorldLink logging there is harmless), a non-hello message from a real client, and the return path (§4), which waits until a feature needs it.
- From the Udon graph or SendCustomEvent, `_Send` is exported as `__0__Send`, with its parameters in `__0_type__param` / `__0_json__param`. U# callers just call `_Send`.
