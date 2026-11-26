//! POST /ipc: lines OpenWorldLink logged in VRChat, forwarded by openworld-link (Documentation~/IPC.md).
//!
//! Body: {"world":"name","user":"usr_…","lines":["[OWL1] session seq type payload mac", …]}
//! Each line's mac must be HMAC-SHA256(keys/<world>.txt, "session seq type payload") (first 8 bytes, hex) and its
//! seq higher than the last one seen for that session. Good lines are appended to data/<world>/<yyyy-mm-dd>.jsonl
//! as {"t","user","session","seq","type","payload"}. Reply: {"ok":N,"bad":M}.

use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::net::IpAddr;
use std::path::PathBuf;
use std::sync::Mutex;

use base64::Engine;
use hmac::{Hmac, Mac};
use serde_json::{json, Value};
use sha2::Sha256;

pub const MAX_BODY: u64 = 256 << 10;
const MAX_LINES: usize = 500;
const MAX_LINE: usize = 2048;
const REQUESTS_PER_SECOND: u32 = 10;

pub struct Ipc {
    pub keys: PathBuf,
    pub data: PathBuf,
    // ponytail: in memory, so a server restart forgets seen seqs and accepts a replay of old lines once;
    // persist it (or dedupe the .jsonl) if that matters.
    last_seq: Mutex<HashMap<(String, String), u64>>, // (world, session) -> lowest seq still accepted
    rate: Mutex<HashMap<IpAddr, (u64, u32)>>,
}

impl Ipc {
    pub fn new(keys: PathBuf, data: PathBuf) -> Self {
        Ipc { keys, data, last_seq: Mutex::new(HashMap::new()), rate: Mutex::new(HashMap::new()) }
    }

    /// False when this IP already made REQUESTS_PER_SECOND requests this second.
    pub fn allow(&self, ip: IpAddr, now: u64) -> bool {
        let mut rate = self.rate.lock().unwrap();
        if rate.len() > 10_000 {
            rate.retain(|_, (t, _)| *t == now);
        }
        let e = rate.entry(ip).or_insert((now, 0));
        if e.0 != now {
            *e = (now, 0);
        }
        e.1 += 1;
        e.1 <= REQUESTS_PER_SECOND
    }

    pub fn handle(&self, body: &[u8], now: u64) -> (u16, String) {
        let Ok(req) = serde_json::from_slice::<Value>(body) else { return (400, "body must be JSON".into()) };
        let world = req["world"].as_str().unwrap_or("");
        let user = req["user"].as_str().unwrap_or("");
        let Some(lines) = req["lines"].as_array() else { return (400, "no lines".into()) };
        if !crate::valid_name(world) || world.contains('.') {
            return (400, "bad world name".into());
        }
        if user.len() > 64 || !user.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-') {
            return (400, "bad user".into());
        }
        if lines.len() > MAX_LINES {
            return (413, "too many lines".into());
        }
        let Ok(key) = fs::read_to_string(self.keys.join(format!("{world}.txt"))) else {
            return (404, "unknown world".into());
        };
        let key = key.trim();

        let mut out = String::new();
        let mut bad = 0;
        {
            let mut seen = self.last_seq.lock().unwrap();
            for line in lines {
                match line.as_str().and_then(|l| check(key, l)) {
                    Some((session, seq, kind, payload)) => {
                        let next = seen.entry((world.to_string(), session.to_string())).or_insert(0);
                        if seq < *next {
                            bad += 1; // replay
                            continue;
                        }
                        *next = seq + 1;
                        let row = json!({"t": now, "user": user, "session": session, "seq": seq, "type": kind, "payload": payload});
                        out.push_str(&row.to_string());
                        out.push('\n');
                    }
                    None => bad += 1,
                }
            }
        }
        let ok = out.lines().count();
        if ok > 0 {
            let dir = self.data.join(world);
            let written = fs::create_dir_all(&dir).and_then(|_| {
                OpenOptions::new().create(true).append(true).open(dir.join(format!("{}.jsonl", date(now))))?.write_all(out.as_bytes())
            });
            if let Err(e) = written {
                return (500, format!("can't store: {e}"));
            }
        }
        (200, json!({"ok": ok, "bad": bad}).to_string())
    }
}

/// Parses and verifies one line; returns (session, seq, type, payload JSON).
pub fn check<'a>(key: &str, line: &'a str) -> Option<(&'a str, u64, &'a str, Value)> {
    if line.len() > MAX_LINE {
        return None;
    }
    let rest = line.strip_prefix("[OWL1] ")?;
    let parts: Vec<&str> = rest.split(' ').collect();
    let [session, seq, kind, payload, mac] = parts[..] else { return None };
    let word = |s: &str| !s.is_empty() && s.len() <= 32 && s.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-');
    if !word(session) || !word(kind) {
        return None;
    }
    let seq: u64 = seq.parse().ok()?;
    let msg = &rest[..rest.len() - mac.len() - 1];
    if !crate::same(mac_of(key, msg).as_bytes(), mac.as_bytes()) {
        return None;
    }
    let bytes = base64::engine::general_purpose::URL_SAFE_NO_PAD.decode(payload).ok()?;
    Some((session, seq, kind, serde_json::from_slice(&bytes).ok()?))
}

/// First 8 bytes of HMAC-SHA256(key, msg) as hex: what OpenWorldLink._Mac writes.
pub fn mac_of(key: &str, msg: &str) -> String {
    let mut m = Hmac::<Sha256>::new_from_slice(key.as_bytes()).expect("any key length");
    m.update(msg.as_bytes());
    m.finalize().into_bytes()[..8].iter().map(|b| format!("{b:02x}")).collect()
}

/// UTC yyyy-mm-dd of a unix time (Howard Hinnant's civil_from_days).
fn date(secs: u64) -> String {
    let z = (secs / 86400) as i64 + 719468;
    let era = z.div_euclid(146097);
    let doe = z - era * 146097;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    format!("{:04}-{m:02}-{d:02}", yoe + era * 400 + (m <= 2) as i64)
}

#[cfg(test)]
mod tests {
    use super::*;

    const KEY: &str = "test-key-0123456789";
    // Same line and mac as LinkTests in Unity, so world and server agree.
    const LINE: &str = "[OWL1] k3F9xQ2a 1 edit eyJ4Ijo0LCJuYW1lIjoiw5xuw68ifQ e4017a464dde155a";

    #[test]
    fn mac_matches_the_world_and_rfc4231() {
        assert_eq!(mac_of("Jefe", "what do ya want for nothing?"), "5bdcc146bf60754e");
        let (session, seq, kind, payload) = check(KEY, LINE).unwrap();
        assert_eq!((session, seq, kind), ("k3F9xQ2a", 1, "edit"));
        assert_eq!(payload, json!({"x": 4, "name": "Ünï"}));
        assert!(check("other-key-0123456", LINE).is_none());
        assert!(check(KEY, &LINE.replace(" 1 edit", " 2 edit")).is_none(), "seq is signed");
        assert!(check(KEY, &LINE[7..]).is_none(), "needs the marker");
        assert_eq!(date(1793127802), "2026-10-27");
        assert_eq!(date(951782400), "2000-02-29");
    }

    #[test]
    fn handle_stores_good_lines_and_rejects_replays_and_unknown_worlds() {
        let root = std::env::temp_dir().join(format!("openworld-ipc-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(root.join("keys")).unwrap();
        fs::write(root.join("keys/w1.txt"), format!("{KEY}\n")).unwrap();
        let ipc = Ipc::new(root.join("keys"), root.join("data"));
        let body = |lines: &[&str]| json!({"world": "w1", "user": "usr_abc", "lines": lines}).to_string().into_bytes();

        assert_eq!(ipc.handle(&body(&[LINE, "[OWL1] junk"]), 1793127802), (200, r#"{"bad":1,"ok":1}"#.into()));
        assert_eq!(ipc.handle(&body(&[LINE]), 1793127802), (200, r#"{"bad":1,"ok":0}"#.into()), "replay");
        let next = format!("[OWL1] k3F9xQ2a 2 edit e30 {}", mac_of(KEY, "k3F9xQ2a 2 edit e30")); // {}
        assert_eq!(ipc.handle(&body(&[&next]), 1793127802), (200, r#"{"bad":0,"ok":1}"#.into()), "next seq");
        let stored = fs::read_to_string(root.join("data/w1/2026-10-27.jsonl")).unwrap();
        let row: Value = serde_json::from_str(stored.lines().next().unwrap()).unwrap();
        assert_eq!((row["user"].as_str(), row["seq"].as_u64(), row["payload"]["x"].as_i64()), (Some("usr_abc"), Some(1), Some(4)));

        let other = json!({"world": "nope", "user": "", "lines": [LINE]}).to_string();
        assert_eq!(ipc.handle(other.as_bytes(), 0).0, 404);
        let evil = json!({"world": "../keys/w1", "user": "", "lines": [LINE]}).to_string();
        assert_eq!(ipc.handle(evil.as_bytes(), 0).0, 400);

        let ip: IpAddr = "1.2.3.4".parse().unwrap();
        assert!((0..10).all(|_| ipc.allow(ip, 5)) && !ipc.allow(ip, 5) && ipc.allow(ip, 6));
        fs::remove_dir_all(&root).unwrap();
    }
}
