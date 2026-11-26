//! openworld-host: serves OpenWorld stream exports (the files of `Export~`) and takes new ones as the zip
//! Package for Host makes. VRChat fetches each file by its baked URL. One host holds many worlds, one folder each
//! (`site/<world>/…`, Base Url `https://host/<world>/`); files directly in `site/` work too (one world).
//!
//!   openworld-host --dir site --port 8080 --token-file token.txt [--keys keys --data data]
//!
//! GET/HEAD /[<world>/]<file>   a file (no deeper paths); the manifest is never cached
//! PUT /_deploy[/<world>]       body = Package for Host zip, header `Authorization: Bearer <token>`
//! POST /ipc          lines from the game via openworld-link, checked with keys/<world>.txt (see ipc.rs)
//!
//! Deploy writes every data file first and manifest.json last, so a player never gets a manifest whose files
//! aren't there yet, and it never deletes: a world uploaded with an older export may still request old files.
//! No TLS here: put it behind Caddy / nginx / a Cloudflare Tunnel for https.

use std::fs;
use std::io::{Cursor, Read};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::thread;
use std::time::{SystemTime, UNIX_EPOCH};

mod ipc;

use tiny_http::{Header, Method, Request, Response, Server};

const MANIFEST: &str = "manifest"; // exports before 2026-10-28 used "manifest.json": see is_manifest
const MAX_DEPLOY_BYTES: u64 = 512 << 20; // zip as uploaded
const MAX_UNPACKED_BYTES: u64 = 2 << 30; // all entries together (zip-bomb guard)

struct Config {
    dir: PathBuf,
    token: Option<String>,
    ipc: ipc::Ipc,
}

fn main() {
    let mut dir = PathBuf::from("site");
    let mut bind = String::from("0.0.0.0");
    let mut port: u16 = 8080;
    let mut token = std::env::var("OPENWORLD_TOKEN").ok();
    let mut keys = PathBuf::from("keys");
    let mut data = PathBuf::from("data");
    let mut args = std::env::args().skip(1);
    while let Some(a) = args.next() {
        let mut value = || args.next().unwrap_or_else(|| fail(&format!("{a} needs a value")));
        match a.as_str() {
            "--dir" => dir = PathBuf::from(value()),
            "--bind" => bind = value(),
            "--keys" => keys = PathBuf::from(value()),
            "--data" => data = PathBuf::from(value()),
            "--port" => port = value().parse().unwrap_or_else(|_| fail("--port must be a number")),
            "--token-file" => {
                let path = value();
                let t = fs::read_to_string(&path).unwrap_or_else(|e| fail(&format!("can't read {path}: {e}")));
                token = Some(t.trim().to_string());
            }
            _ => fail(&format!("unknown argument {a}\nusage: openworld-host [--dir site] [--bind 0.0.0.0] [--port 8080] [--token-file token.txt] [--keys keys] [--data data]")),
        }
    }
    if token.as_deref().map_or(false, |t| t.len() < 16) {
        fail("the deploy token must be at least 16 characters");
    }
    fs::create_dir_all(&dir).unwrap_or_else(|e| fail(&format!("can't create {}: {e}", dir.display())));

    let server = Server::http((bind.as_str(), port)).unwrap_or_else(|e| fail(&format!("can't listen on {bind}:{port}: {e}")));
    println!(
        "openworld-host serving {} on http://{bind}:{port}/ (deploy {}, ipc keys {}, data {})",
        dir.display(),
        if token.is_some() { "on" } else { "off: no token" },
        keys.display(),
        data.display()
    );
    let cfg = Arc::new(Config { dir, token, ipc: ipc::Ipc::new(keys, data) });
    for req in server.incoming_requests() {
        let cfg = Arc::clone(&cfg);
        thread::spawn(move || handle(&cfg, req));
    }
}

fn fail(msg: &str) -> ! {
    eprintln!("openworld-host: {msg}");
    std::process::exit(2);
}

fn handle(cfg: &Config, mut req: Request) {
    let method = req.method().clone();
    let path = req.url().split('?').next().unwrap_or("").to_string();
    let (status, body, headers): (u16, Vec<u8>, Vec<Header>) = if path == "/_deploy" || path.starts_with("/_deploy/") {
        let world = path["/_deploy".len()..].trim_start_matches('/').to_string();
        let (s, msg) = if method != Method::Put {
            (405, "use PUT".to_string())
        } else if !world.is_empty() && !world_name(&world) {
            (400, "bad world folder name".to_string())
        } else {
            deploy(cfg, &mut req, &world)
        };
        (s, msg.into_bytes(), vec![])
    } else if path == "/ipc" {
        let (s, msg) = if method != Method::Post { (405, "use POST".to_string()) } else { post_ipc(cfg, &mut req) };
        (s, msg.into_bytes(), vec![header("Content-Type", "application/json")])
    } else if method == Method::Get || method == Method::Head {
        serve(&cfg.dir, path.trim_start_matches('/'))
    } else {
        (405, b"method not allowed".to_vec(), vec![])
    };
    println!("{} {} {} {}", now(), method, path, status);
    let mut resp = Response::from_data(body).with_status_code(status);
    for h in headers {
        resp.add_header(h);
    }
    let _ = req.respond(resp);
}

fn serve(dir: &Path, rel: &str) -> (u16, Vec<u8>, Vec<Header>) {
    let (world, name) = rel.split_once('/').unwrap_or(("", rel));
    if !valid_name(name) || !(world.is_empty() || world_name(world)) {
        return (404, b"not found".to_vec(), vec![]);
    }
    match fs::read(dir.join(world).join(name)) {
        Ok(data) => {
            let cache = if is_manifest(name) { "no-cache" } else { "public, max-age=600" };
            (200, data, vec![header("Content-Type", content_type(name)), header("Cache-Control", cache)])
        }
        Err(_) => (404, b"not found".to_vec(), vec![]),
    }
}

fn deploy(cfg: &Config, req: &mut Request, world: &str) -> (u16, String) {
    let Some(token) = &cfg.token else { return (403, "deploy is off (start with --token-file)".into()) };
    let auth = req
        .headers()
        .iter()
        .find(|h| h.field.equiv("Authorization"))
        .map(|h| h.value.as_str().to_string())
        .unwrap_or_default();
    if !same(auth.as_bytes(), format!("Bearer {token}").as_bytes()) {
        return (401, "bad token".into());
    }
    let mut body = Vec::new();
    if let Err(e) = req.as_reader().take(MAX_DEPLOY_BYTES + 1).read_to_end(&mut body) {
        return (400, format!("read failed: {e}"));
    }
    if body.len() as u64 > MAX_DEPLOY_BYTES {
        return (413, "zip too large".into());
    }
    let target = cfg.dir.join(world);
    if let Err(e) = fs::create_dir_all(&target) {
        return (500, format!("can't create {world}: {e}"));
    }
    match deploy_zip(&target, &body) {
        Ok((written, skipped)) => (200, format!("deployed {written} file(s) to /{world}, skipped {skipped}\n")),
        Err(e) => (400, format!("deploy failed: {e}\n")),
    }
}

fn post_ipc(cfg: &Config, req: &mut Request) -> (u16, String) {
    if let Some(addr) = req.remote_addr() {
        if !cfg.ipc.allow(addr.ip(), now()) {
            return (429, "slow down".into());
        }
    }
    let mut body = Vec::new();
    if req.as_reader().take(ipc::MAX_BODY + 1).read_to_end(&mut body).is_err() || body.len() as u64 > ipc::MAX_BODY {
        return (413, "body too large".into());
    }
    cfg.ipc.handle(&body, now())
}

/// Unpacks a Package for Host zip into `dir`: flat, valid names only (others are skipped), data files first and
/// manifest.json last, each written to a temp file and renamed over the old one. Returns (written, skipped).
fn deploy_zip(dir: &Path, zip_bytes: &[u8]) -> Result<(usize, usize), String> {
    let mut archive = zip::ZipArchive::new(Cursor::new(zip_bytes)).map_err(|e| e.to_string())?;
    let mut files: Vec<(String, Vec<u8>)> = Vec::new();
    let mut skipped = 0;
    let mut total: u64 = 0;
    for i in 0..archive.len() {
        let mut entry = archive.by_index(i).map_err(|e| e.to_string())?;
        let name = entry.name().to_string();
        if entry.is_dir() || !valid_name(&name) {
            skipped += 1; // also .nojekyll (GitHub Pages only); _headers / files.txt land as harmless plain files
            continue;
        }
        let mut data = Vec::new();
        entry.by_ref().take(MAX_UNPACKED_BYTES - total + 1).read_to_end(&mut data).map_err(|e| e.to_string())?;
        total += data.len() as u64;
        if total > MAX_UNPACKED_BYTES {
            return Err("unpacked size too large".into());
        }
        files.push((name, data));
    }
    if !files.iter().any(|(n, _)| is_manifest(n)) {
        return Err(format!("no {MANIFEST} in the zip: is it a Package for Host zip?"));
    }
    files.sort_by_key(|(n, _)| is_manifest(n)); // manifest last
    for (name, data) in &files {
        let tmp = dir.join(format!(".{name}.part"));
        fs::write(&tmp, data).map_err(|e| format!("{name}: {e}"))?;
        fs::rename(&tmp, dir.join(name)).map_err(|e| format!("{name}: {e}"))?;
    }
    Ok((files.len(), skipped))
}

/// Names Export Stream writes: letters, digits, '-', '_', '.', not starting with '.', no "..", no path.
fn valid_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 200
        && !name.starts_with('.')
        && !name.contains("..")
        && name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_' || b == b'.')
}

fn is_manifest(name: &str) -> bool {
    name == MANIFEST || name == "manifest.json"
}

/// A world folder: a valid name without dots, and not one of the host's own routes.
fn world_name(name: &str) -> bool {
    valid_name(name) && !name.contains('.') && name != "_deploy" && name != "ipc"
}

fn content_type(name: &str) -> &'static str {
    match name.rsplit('.').next().unwrap_or("").to_ascii_lowercase().as_str() {
        "png" => "image/png",
        "jpg" | "jpeg" => "image/jpeg",
        "json" => "application/json",
        _ => "application/octet-stream",
    }
}

fn header(k: &str, v: &str) -> Header {
    Header::from_bytes(k.as_bytes(), v.as_bytes()).expect("static header")
}

/// Constant-time comparison, so the token can't be guessed byte by byte from response times.
fn same(a: &[u8], b: &[u8]) -> bool {
    a.len() == b.len() && a.iter().zip(b).fold(0u8, |acc, (x, y)| acc | (x ^ y)) == 0
}

fn now() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;
    use zip::write::SimpleFileOptions;

    fn zip_of(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut w = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (n, d) in entries {
            w.start_file(*n, SimpleFileOptions::default()).unwrap();
            w.write_all(d).unwrap();
        }
        w.finish().unwrap().into_inner()
    }

    #[test]
    fn names() {
        assert!(is_manifest("manifest.json") && valid_name("grid_0_0") && valid_name("grid_0_0.png") && valid_name("blocks.bin") && valid_name(MANIFEST));
        for bad in ["", "../x.png", "a/b.png", "a\\b", ".nojekyll", "_x/..", "a..b", "x y.png", "%2e%2e"] {
            assert!(!valid_name(bad), "{bad}");
        }
    }

    #[test]
    fn deploy_writes_valid_files_keeps_old_ones_and_needs_a_manifest() {
        let dir = std::env::temp_dir().join(format!("openworld-host-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        fs::write(dir.join("old.png"), b"old").unwrap();

        let ok = zip_of(&[(MANIFEST, b"{\"format\":1}"), ("a.png", b"A"), ("../evil.png", b"x"), (".nojekyll", b""), ("_headers", b"h")]);
        assert_eq!(deploy_zip(&dir, &ok).unwrap(), (3, 2));
        assert_eq!(fs::read(dir.join("a.png")).unwrap(), b"A");
        assert_eq!(fs::read(dir.join("old.png")).unwrap(), b"old", "never delete: an uploaded world may still ask");
        assert!(!dir.parent().unwrap().join("evil.png").exists());
        assert_eq!(serve(&dir, "a.png").0, 200);
        assert_eq!(serve(&dir, "../a.png").0, 404);

        fs::create_dir_all(dir.join("w2")).unwrap();
        assert_eq!(deploy_zip(&dir.join("w2"), &zip_of(&[(MANIFEST, b"{}"), ("c.png", b"C")])).unwrap(), (2, 0));
        assert_eq!(serve(&dir, "w2/c.png").1, b"C");
        assert_eq!(serve(&dir, "w2/../a.png").0, 404);
        assert_eq!(serve(&dir, "w2/x/c.png").0, 404, "one folder level only");
        assert_eq!(serve(&dir, "a.b/c.png").0, 404);
        assert!(world_name("w2") && !world_name("_deploy") && !world_name("a.b") && !world_name(".."));

        assert!(deploy_zip(&dir, &zip_of(&[("b.png", b"B")])).is_err(), "no manifest");
        assert!(!dir.join("b.png").exists());
        assert!(same(b"Bearer abc", b"Bearer abc") && !same(b"Bearer abc", b"Bearer abd") && !same(b"a", b"ab"));
        fs::remove_dir_all(&dir).unwrap();
    }
}
