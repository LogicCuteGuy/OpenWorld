//! openworld-link: the client side of OpenWorld IPC (Documentation~/IPC.md). Double-click it and leave it open
//! while you play: it follows the newest VRChat log, picks out the "[OWL1] …" lines worlds with OpenWorldLink
//! write, and posts them to that world's openworld-host every 2 s. Nothing else from the log is sent, except your
//! usr_ id from VRChat's own "User Authenticated" line. The first time a world names a new server it asks you.
//!
//!   openworld-link [--log-dir <VRChat log folder>] [--log <one file>] [--state link.json]
//!
//! link.json (next to the exe) remembers your answers and how far the log was sent, so nothing is lost or sent
//! twice across restarts (the server also drops repeats).

use std::collections::{BTreeMap, HashMap};
use std::fs::{self, File};
use std::io::{self, BufRead, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::thread;
use std::time::Duration;

use base64::Engine;
use serde_json::{json, Value};

const MARKER: &str = "[OWL1] ";
const MAX_QUEUE_BYTES: usize = 1 << 20;
const BATCH: usize = 500;

#[derive(Clone)]
struct Session {
    world: String,
    server: String,
}

fn main() {
    let exe_dir = std::env::current_exe().ok().and_then(|p| p.parent().map(Path::to_path_buf)).unwrap_or_default();
    let mut log_dir = default_log_dir();
    let mut log_file: Option<PathBuf> = None;
    let mut state_path = exe_dir.join("link.json");
    let mut args = std::env::args().skip(1);
    while let Some(a) = args.next() {
        let mut value = || PathBuf::from(args.next().unwrap_or_else(|| fail(&format!("{a} needs a value"))));
        match a.as_str() {
            "--log-dir" => log_dir = value(),
            "--log" => log_file = Some(value()),
            "--state" => state_path = value(),
            _ => fail(&format!("unknown argument {a}\nusage: openworld-link [--log-dir DIR] [--log FILE] [--state link.json]")),
        }
    }

    let mut st = State::load(&state_path);
    let mut queue: Vec<(String, String)> = Vec::new(); // (session, line), oldest first
    let mut read_to = st.offset;
    println!("openworld-link: watching {}", log_file.as_ref().unwrap_or(&log_dir).display());
    loop {
        if let Some(file) = log_file.clone().or_else(|| newest_log(&log_dir)) {
            if st.file != file {
                println!("following {}", file.display());
                st.file = file;
                st.offset = 0;
                st.sessions.clear();
                queue.clear();
                read_to = 0;
            }
            match read_lines(&st.file, read_to) {
                Ok((lines, end)) => {
                    read_to = end;
                    for line in lines {
                        take_line(&mut st, &mut queue, &line);
                    }
                }
                Err(e) => eprintln!("can't read {}: {e}", st.file.display()),
            }
        }
        flush(&st, &mut queue);
        if queue.is_empty() {
            st.offset = read_to; // only past lines that reached their server
        }
        st.save(&state_path);
        thread::sleep(Duration::from_secs(2));
    }
}

fn fail(msg: &str) -> ! {
    eprintln!("openworld-link: {msg}");
    std::process::exit(2);
}

fn default_log_dir() -> PathBuf {
    let home = std::env::var_os("USERPROFILE").map(PathBuf::from).unwrap_or_default();
    home.join("AppData").join("LocalLow").join("VRChat").join("VRChat")
}

fn newest_log(dir: &Path) -> Option<PathBuf> {
    fs::read_dir(dir)
        .ok()?
        .flatten()
        .filter(|e| {
            let n = e.file_name().to_string_lossy().to_string();
            n.starts_with("output_log_") && n.ends_with(".txt")
        })
        // Created, not modified: with two clients open both logs keep changing, and we'd flip between them.
        .max_by_key(|e| e.metadata().and_then(|m| m.created().or_else(|_| m.modified())).ok())
        .map(|e| e.path())
}

/// Complete lines from byte `from` to the last newline, and the offset after it. A shorter file starts over.
fn read_lines(path: &Path, from: u64) -> io::Result<(Vec<String>, u64)> {
    let mut f = File::open(path)?;
    let len = f.metadata()?.len();
    let from = if len < from { 0 } else { from };
    f.seek(SeekFrom::Start(from))?;
    let mut buf = Vec::new();
    f.take(len - from).read_to_end(&mut buf)?;
    let Some(last) = buf.iter().rposition(|&b| b == b'\n') else { return Ok((vec![], from)) };
    let lines = String::from_utf8_lossy(&buf[..last]).lines().map(|l| l.trim_end().to_string()).collect();
    Ok((lines, from + last as u64 + 1))
}

fn take_line(st: &mut State, queue: &mut Vec<(String, String)>, line: &str) {
    if let Some(user) = auth_user(line) {
        st.user = user;
        return;
    }
    let Some(i) = line.find(MARKER) else { return };
    let owl = &line[i..];
    let parts: Vec<&str> = owl[MARKER.len()..].split(' ').collect();
    if parts.len() != 5 {
        return;
    }
    let (session, kind) = (parts[0], parts[2]);
    if kind == "hello" {
        let Some(s) = hello(parts[3]) else { return eprintln!("ignored a bad hello") };
        if !st.allowed(&s) {
            return;
        }
        st.sessions.insert(session.to_string(), s);
    }
    match st.sessions.get(session) {
        Some(s) if st.allow.get(&s.server) == Some(&true) => queue.push((session.to_string(), owl.to_string())),
        _ => {} // a session we didn't see start, or a server you said no to
    }
    while queue.iter().map(|(_, l)| l.len()).sum::<usize>() > MAX_QUEUE_BYTES {
        queue.remove(0);
    }
}

/// "… User Authenticated: Name (usr_…)" → "usr_…"
fn auth_user(line: &str) -> Option<String> {
    let rest = &line[line.find("User Authenticated: ")?..];
    let start = rest.rfind("(usr_")? + 1;
    let id = &rest[start..start + rest[start..].find(')')?];
    id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-').then(|| id.to_string())
}

/// The hello payload: {"world","server","name"}. The server must be https (or http on this PC, for testing).
fn hello(payload: &str) -> Option<Session> {
    let bytes = base64::engine::general_purpose::URL_SAFE_NO_PAD.decode(payload).ok()?;
    let v: Value = serde_json::from_slice(&bytes).ok()?;
    let world = v["world"].as_str()?.to_string();
    let server = v["server"].as_str()?.to_string();
    let local = server.starts_with("http://127.0.0.1:") || server.starts_with("http://localhost:");
    let ok_world = !world.is_empty() && world.len() <= 64 && world.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_');
    ((server.starts_with("https://") || local) && server.ends_with('/') && ok_world).then_some(Session { world, server })
}

/// Posts queued lines, per server and world, in batches. Lines a server refused for good (4xx) are dropped;
/// on network errors, 429 or 5xx they stay queued for the next round.
fn flush(st: &State, queue: &mut Vec<(String, String)>) {
    let mut groups: BTreeMap<(String, String), Vec<usize>> = BTreeMap::new();
    for (i, (session, _)) in queue.iter().enumerate() {
        if let Some(s) = st.sessions.get(session) {
            groups.entry((s.server.clone(), s.world.clone())).or_default().push(i);
        }
    }
    let mut done = vec![false; queue.len()];
    for ((server, world), idx) in groups {
        for chunk in idx.chunks(BATCH) {
            let lines: Vec<&str> = chunk.iter().map(|&i| queue[i].1.as_str()).collect();
            let body = json!({"world": world, "user": st.user, "lines": lines}).to_string();
            let sent = match ureq::post(&format!("{server}ipc")).timeout(Duration::from_secs(10)).set("Content-Type", "application/json").send_string(&body) {
                Ok(r) => {
                    println!("{world}: sent {} line(s) to {server}: {}", lines.len(), r.into_string().unwrap_or_default());
                    true
                }
                Err(ureq::Error::Status(code, r)) if (400..500).contains(&code) && code != 429 => {
                    eprintln!("{world}: {server} refused {} line(s): {code} {}", lines.len(), r.into_string().unwrap_or_default());
                    true
                }
                Err(e) => {
                    eprintln!("{world}: {server} unreachable, will retry: {e}");
                    break;
                }
            };
            if sent {
                chunk.iter().for_each(|&i| done[i] = true);
            }
        }
    }
    let mut i = 0;
    queue.retain(|_| {
        i += 1;
        !done[i - 1]
    });
}

struct State {
    allow: HashMap<String, bool>,
    file: PathBuf,
    offset: u64,
    user: String,
    sessions: HashMap<String, Session>,
}

impl State {
    fn load(path: &Path) -> State {
        let v: Value = fs::read(path).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or(Value::Null);
        let str_of = |v: &Value| v.as_str().unwrap_or("").to_string();
        State {
            allow: v["allow"].as_object().map(|o| o.iter().map(|(k, v)| (k.clone(), v.as_bool() == Some(true))).collect()).unwrap_or_default(),
            file: PathBuf::from(str_of(&v["file"])),
            offset: v["offset"].as_u64().unwrap_or(0),
            user: str_of(&v["user"]),
            sessions: v["sessions"]
                .as_object()
                .map(|o| o.iter().map(|(k, s)| (k.clone(), Session { world: str_of(&s["world"]), server: str_of(&s["server"]) })).collect())
                .unwrap_or_default(),
        }
    }

    fn save(&self, path: &Path) {
        let sessions: serde_json::Map<String, Value> =
            self.sessions.iter().map(|(k, s)| (k.clone(), json!({"world": s.world, "server": s.server}))).collect();
        let v = json!({"allow": self.allow, "file": self.file, "offset": self.offset, "user": self.user, "sessions": sessions});
        let tmp = path.with_extension("json.part");
        if fs::write(&tmp, serde_json::to_vec_pretty(&v).unwrap()).and_then(|_| fs::rename(&tmp, path)).is_err() {
            eprintln!("can't save {}", path.display());
        }
    }

    /// Asks once per server; "y" and "n" are remembered, no answer (closed input) only counts for this run.
    fn allowed(&mut self, s: &Session) -> bool {
        if let Some(&a) = self.allow.get(&s.server) {
            return a;
        }
        print!("World \"{}\" wants to send its data to {}\nAllow? [y/N] ", s.world, s.server);
        let _ = io::stdout().flush();
        let mut answer = String::new();
        let read = io::stdin().lock().read_line(&mut answer).unwrap_or(0);
        let yes = answer.trim().eq_ignore_ascii_case("y");
        if read > 0 {
            self.allow.insert(s.server.clone(), yes);
        }
        yes
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn state() -> State {
        State { allow: HashMap::new(), file: PathBuf::new(), offset: 0, user: String::new(), sessions: HashMap::new() }
    }

    #[test]
    fn picks_owl_lines_only_after_an_allowed_hello() {
        let hello_payload = base64::engine::general_purpose::URL_SAFE_NO_PAD
            .encode(r#"{"world":"w1","server":"http://127.0.0.1:8791/","name":"Me"}"#);
        let mut st = state();
        st.allow.insert("http://127.0.0.1:8791/".into(), true);
        let mut q = vec![];
        take_line(&mut st, &mut q, "2026.10.28 01:00:00 Log        -  [Behaviour] User Authenticated: Me (usr_1a2b-3c)");
        take_line(&mut st, &mut q, "2026.10.28 01:00:01 Debug      -  [OWL1] AAAA 0 edit e30 0011223344556677"); // before hello
        take_line(&mut st, &mut q, &format!("2026.10.28 01:00:02 Debug      -  [OWL1] AAAA 0 hello {hello_payload} 0011223344556677"));
        take_line(&mut st, &mut q, "2026.10.28 01:00:03 Debug      -  [OWL1] AAAA 1 edit e30 0011223344556677");
        take_line(&mut st, &mut q, "2026.10.28 01:00:04 Debug      -  chat or anything else");
        assert_eq!(st.user, "usr_1a2b-3c");
        assert_eq!(q.len(), 2);
        assert!(q[1].1.starts_with("[OWL1] AAAA 1 edit"));

        st.allow.insert("http://127.0.0.1:8791/".into(), false); // said no
        take_line(&mut st, &mut q, "[OWL1] AAAA 2 edit e30 0011223344556677");
        assert_eq!(q.len(), 2);
    }

    #[test]
    fn hello_needs_https_or_this_pc() {
        let enc = |s: &str| base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(s);
        assert!(hello(&enc(r#"{"world":"w","server":"https://x.example/"}"#)).is_some());
        assert!(hello(&enc(r#"{"world":"w","server":"http://x.example/"}"#)).is_none());
        assert!(hello(&enc(r#"{"world":"../w","server":"https://x.example/"}"#)).is_none());
        assert!(hello(&enc(r#"{"world":"w","server":"https://x.example"}"#)).is_none(), "needs the trailing /");
    }

    #[test]
    fn reads_whole_lines_and_resumes() {
        let p = std::env::temp_dir().join(format!("openworld-link-test-{}.txt", std::process::id()));
        fs::write(&p, "a\r\nb\npart").unwrap();
        let (lines, end) = read_lines(&p, 0).unwrap();
        assert_eq!((lines, end), (vec!["a".to_string(), "b".to_string()], 5));
        fs::write(&p, "a\r\nb\npartial\n").unwrap();
        assert_eq!(read_lines(&p, end).unwrap(), (vec!["partial".to_string()], 13));
        fs::write(&p, "new\n").unwrap(); // VRChat restarted the file
        assert_eq!(read_lines(&p, 13).unwrap().0, vec!["new".to_string()]);
        fs::remove_file(&p).unwrap();
    }
}
