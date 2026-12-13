//! The shell's own log: one JSON object per line in `<data>\logs\shell.jsonl`, started afresh above 2 MB.
//! Never a token, a cookie, a message, a file name a user gave or a full address: origins and kinds only. A test run
//! (`--test-*`) adds what its scenarios check (addresses, chosen download paths), into its own scratch folder.

use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::Path;
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{json, Value};

const MAX_BYTES: u64 = 2 * 1024 * 1024;

pub struct Log {
    file: Mutex<Option<File>>,
    pub verbose: bool,
}

pub fn now_ms() -> f64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs_f64() * 1000.0).unwrap_or(0.0)
}

/// One line of the log: `fields` with the time (`t`) and the event's name (`kind`) added. Both are the log's own keys
/// and replace a field of the same name, so no event names a field `t` or `kind`.
pub fn line(kind: &str, mut fields: Value) -> String {
    if let Value::Object(map) = &mut fields {
        map.insert("t".into(), json!(now_ms()));
        map.insert("kind".into(), json!(kind));
    }
    fields.to_string()
}

impl Log {
    pub fn open(dir: &Path, verbose: bool) -> Log {
        let _ = std::fs::create_dir_all(dir);
        let path = dir.join("shell.jsonl");
        if std::fs::metadata(&path).is_ok_and(|m| m.len() > MAX_BYTES) {
            let _ = std::fs::rename(&path, dir.join("shell.1.jsonl"));
        }
        let file = OpenOptions::new().create(true).append(true).open(path).ok();
        Log { file: Mutex::new(file), verbose }
    }

    /// The line and its newline go out in one write: two processes of the same data folder (a hand-over and the running
    /// shell, a `--quit` and a first start) append to the same file, and the file is opened for appending only, so one
    /// write lands whole at the end (`writeln!` would make two writes, and another process's line could fall between).
    pub fn event(&self, kind: &str, fields: Value) {
        let mut line = line(kind, fields);
        line.push('\n');
        if let Ok(mut guard) = self.file.lock() {
            if let Some(file) = guard.as_mut() {
                let _ = file.write_all(line.as_bytes());
                let _ = file.flush();
            }
        }
    }

    /// Adds `extra` only in a test run (addresses, paths).
    pub fn event_with(&self, kind: &str, fields: Value, extra: impl FnOnce() -> Value) {
        let mut fields = fields;
        if self.verbose {
            if let (Value::Object(map), Value::Object(more)) = (&mut fields, extra()) {
                map.extend(more);
            }
        }
        self.event(kind, fields);
    }
}
