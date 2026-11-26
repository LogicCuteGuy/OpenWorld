# openworld-host (server side)

Serves an OpenWorld stream export and takes new ones from **Package for Host**. One small binary, no runtime.
The client-side app (reads the VRChat log, sends data to a server) is a separate program.

```
cargo build --release
openworld-host --dir site --port 8080 --token-file token.txt
```

- One host holds many worlds, a folder each: `GET /<world>/<file>` serves `site/<world>/<file>` (`GET /<file>` still works for a single world).
- `GET /<file>`: a file from `site/`. Flat names only, so there's no path traversal. `manifest.json` is sent with `no-cache`; other files with `max-age=600`.
- `PUT /_deploy/<world>` (or `/_deploy` for the root) with `Authorization: Bearer <token>` and the Package for Host zip as the body. It writes data files first and `manifest.json` last, and **never deletes**, because a world uploaded with an older export may still request old files. Without `--token-file` (or `OPENWORLD_TOKEN`), deploy is off. The token must be at least 16 characters.

```
curl -X PUT -H "Authorization: Bearer $(cat token.txt)" --data-binary @Stream_xxx.zip https://cdn.example.com/_deploy
```

## https and VRChat

- There's no TLS here. Put it behind Caddy (`cdn.example.com { reverse_proxy 127.0.0.1:8080 }`) or a Cloudflare Tunnel.
- **Your own domain isn't on VRChat's trusted URL list.** Players with "Allow Untrusted URLs" off can't load it. Use it as **Backup Base Url**, with GitHub Pages as primary, or as primary only if your players allow untrusted URLs.
- VRChat doesn't follow redirects, so the baked URLs must point straight at this server.
