//! `kumquat find`, `kumquat sizes` and `kumquat dupes`.
//!
//! Everything here only reads: nothing is ever changed, moved or deleted, and nothing uses the network.

use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::{self, BufWriter, Read, Write};
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc;

use ignore::{WalkBuilder, WalkState};
use rayon::prelude::*;
use serde_json::json;

const USAGE: &str = "Kumquat turbo: look through folders quickly. It only reads, never changes anything.

  kumquat find <words> [folder]    Names with all the words, in any order (* and ? work too)
  kumquat sizes [folder]           What takes up the space in a folder
  kumquat dupes [folder]           Files with exactly the same contents

  --limit <n>       How many results to show (find 1000, sizes 20, dupes 50; 0 shows all)
  --min <size>      dupes: skip files smaller than this, e.g. 1MB (default 1 byte)
  --all             Include hidden files and folders
  --json            One JSON object per line, for scripts
";

struct Entry {
    path: PathBuf,
    size: u64,
    is_dir: bool,
    /// Only a placeholder is on this computer; reading it would download the rest (OneDrive, iCloud).
    online: bool,
}

#[cfg(windows)]
fn is_online(m: &std::fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    // RECALL_ON_DATA_ACCESS, RECALL_ON_OPEN and OFFLINE.
    m.file_attributes() & (0x40_0000 | 0x4_0000 | 0x1000) != 0
}
#[cfg(target_os = "macos")]
fn is_online(m: &std::fs::Metadata) -> bool {
    use std::os::macos::fs::MetadataExt;
    // SF_DATALESS
    m.st_flags() & 0x4000_0000 != 0
}
#[cfg(not(any(windows, target_os = "macos")))]
fn is_online(_: &std::fs::Metadata) -> bool {
    false
}

struct Options {
    words: Vec<String>,
    limit: Option<usize>,
    min: u64,
    all: bool,
    json: bool,
}

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args_os().skip(1).map(|a| a.to_string_lossy().into_owned()).collect();
    match run(&args, &mut BufWriter::new(io::stdout().lock())) {
        Ok(unread) => {
            if unread > 0 {
                eprintln!("{unread} items couldn't be read.");
            }
            ExitCode::SUCCESS
        }
        // `kumquat find x | head` closes the pipe early; that's fine.
        Err(e) if e.kind() == io::ErrorKind::BrokenPipe => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("kumquat: {e}");
            ExitCode::FAILURE
        }
    }
}

fn bad(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidInput, message.into())
}

/// Runs a command and returns how many files or folders couldn't be read.
fn run(args: &[String], out: &mut impl Write) -> io::Result<usize> {
    let Some(command) = args.first() else {
        write!(out, "{USAGE}")?;
        return Ok(0);
    };
    let mut o = parse(&args[1..])?;
    let unread = match command.as_str() {
        "find" => {
            if o.words.is_empty() {
                return Err(bad("say what to look for, e.g. kumquat find invoice 2026"));
            }
            // The last word is the folder when it looks like a path and there is one there.
            let folder = match o.words.last() {
                Some(last) if o.words.len() > 1 && looks_like_path(last) && Path::new(last).is_dir() => PathBuf::from(o.words.pop().unwrap()),
                _ => PathBuf::from("."),
            };
            find(&folder, &o, out)?
        }
        "sizes" | "dupes" => {
            if o.words.len() > 1 {
                return Err(bad("name one folder"));
            }
            let folder = PathBuf::from(o.words.first().map_or(".", String::as_str));
            if !folder.is_dir() {
                return Err(bad(format!("{} isn't a folder", folder.display())));
            }
            if command == "sizes" { sizes(&folder, &o, out)? } else { dupes(&folder, &o, out)? }
        }
        "help" | "--help" | "-h" => {
            write!(out, "{USAGE}")?;
            0
        }
        other => return Err(bad(format!("unknown command {other}"))),
    };
    out.flush()?;
    Ok(unread)
}

fn looks_like_path(text: &str) -> bool {
    text == "." || text == ".." || text.contains(['/', '\\', ':'])
}

fn parse(args: &[String]) -> io::Result<Options> {
    let mut o = Options { words: vec![], limit: None, min: 1, all: false, json: false };
    let mut rest = args.iter();
    while let Some(arg) = rest.next() {
        match arg.as_str() {
            "--all" => o.all = true,
            "--json" => o.json = true,
            "--limit" => o.limit = Some(rest.next().and_then(|n| n.parse().ok()).ok_or_else(|| bad("--limit needs a number"))?),
            "--min" => o.min = rest.next().and_then(|n| parse_size(n)).ok_or_else(|| bad("--min needs a size like 1MB"))?.max(1),
            "--" => o.words.extend(rest.by_ref().cloned()),
            a if a.starts_with("--") => return Err(bad(format!("unknown option {a}"))),
            a => o.words.push(a.to_owned()),
        }
    }
    Ok(o)
}

fn parse_size(text: &str) -> Option<u64> {
    let text = text.trim().to_lowercase();
    let split = text.find(|c: char| !c.is_ascii_digit() && c != '.').unwrap_or(text.len());
    let unit = match text[split..].trim() {
        "" | "b" => 1.0,
        "k" | "kb" => 1e3,
        "m" | "mb" => 1e6,
        "g" | "gb" => 1e9,
        _ => return None,
    };
    Some((text[..split].parse::<f64>().ok()? * unit) as u64)
}

fn human(bytes: u64) -> String {
    let mut n = bytes as f64;
    for unit in ["B", "KB", "MB", "GB"] {
        if n < 999.95 {
            return if unit == "B" { format!("{bytes} B") } else { format!("{n:.1} {unit}") };
        }
        n /= 1000.0;
    }
    format!("{n:.1} TB")
}

/// Goes through a folder with every processor core. `keep` runs on those threads, so what it drops costs nothing more.
/// Links are never followed, so nothing is counted twice and loops can't happen.
fn walk<T: Send>(folder: &Path, all: bool, keep: impl Fn(Entry) -> Option<T> + Sync) -> (Vec<T>, usize) {
    let unread = AtomicUsize::new(0);
    let (sender, receiver) = mpsc::channel();
    let threads = std::thread::available_parallelism().map_or(4, |n| n.get());
    let walker = WalkBuilder::new(folder).standard_filters(false).hidden(!all).follow_links(false).threads(threads).build_parallel();
    let (keep, count) = (&keep, &unread);
    let results = std::thread::scope(|scope| {
        let collector = scope.spawn(move || receiver.into_iter().collect::<Vec<T>>());
        walker.run(|| {
            let sender = sender.clone();
            Box::new(move |entry| {
                let Ok(entry) = entry else {
                    count.fetch_add(1, Ordering::Relaxed);
                    return WalkState::Continue;
                };
                let kind = entry.file_type();
                if entry.depth() == 0 || kind.is_none_or(|k| k.is_symlink()) {
                    return WalkState::Continue;
                }
                let is_dir = kind.is_some_and(|k| k.is_dir());
                let (size, online) = if is_dir { (0, false) } else { entry.metadata().map_or((0, false), |m| (m.len(), is_online(&m))) };
                if let Some(item) = keep(Entry { path: entry.into_path(), size, is_dir, online }) {
                    // Only fails if the collector is gone, and it lives until every sender is dropped.
                    let _ = sender.send(item);
                }
                WalkState::Continue
            })
        });
        drop(sender);
        collector.join().expect("collecting results")
    });
    (results, unread.into_inner())
}

/// `*` is any text and `?` any one character; both sides are lowercase already.
fn wildcard(pattern: &[char], name: &[char]) -> bool {
    let (mut p, mut n, mut star, mut retry) = (0, 0, None, 0);
    while n < name.len() {
        if p < pattern.len() && pattern[p] == '*' {
            star = Some(p);
            p += 1;
            retry = n;
        } else if p < pattern.len() && (pattern[p] == '?' || pattern[p] == name[n]) {
            p += 1;
            n += 1;
        } else if let Some(s) = star {
            // The last * takes one more character.
            p = s + 1;
            retry += 1;
            n = retry;
        } else {
            return false;
        }
    }
    pattern[p..].iter().all(|c| *c == '*')
}

fn matches(words: &[String], name: &str) -> bool {
    let name = name.to_lowercase();
    words.iter().all(|word| {
        if word.contains(['*', '?']) {
            wildcard(&word.chars().collect::<Vec<_>>(), &name.chars().collect::<Vec<_>>())
        } else {
            name.contains(word.as_str())
        }
    })
}

fn find(folder: &Path, o: &Options, out: &mut impl Write) -> io::Result<usize> {
    let words: Vec<String> = o.words.iter().flat_map(|w| w.split_whitespace()).map(str::to_lowercase).collect();
    let (mut found, unread) = walk(folder, o.all, |e| matches(&words, &e.path.file_name()?.to_string_lossy()).then_some(e));
    // Shortest path first: usually the one people mean.
    found.par_sort_by(|a, b| (a.path.as_os_str().len(), &a.path).cmp(&(b.path.as_os_str().len(), &b.path)));
    let total = found.len();
    for e in found.iter().take(limit(o, 1000)) {
        if o.json {
            writeln!(out, "{}", json!({ "path": e.path.to_string_lossy(), "folder": e.is_dir, "bytes": e.size }))?;
        } else {
            writeln!(out, "{}", e.path.display())?;
        }
    }
    if !o.json {
        out.flush()?;
        eprintln!("{total} found{}", if total > limit(o, 1000) { format!(", showing {}. Use --limit 0 for all.", limit(o, 1000)) } else { String::new() });
    }
    Ok(unread)
}

fn limit(o: &Options, usual: usize) -> usize {
    match o.limit {
        Some(0) => usize::MAX,
        Some(n) => n,
        None => usual,
    }
}

fn sizes(folder: &Path, o: &Options, out: &mut impl Write) -> io::Result<usize> {
    // Hidden files take up space too, so they always count here.
    let (files, unread) = walk(folder, true, Some);
    let mut totals: HashMap<PathBuf, (u64, u64, bool)> = HashMap::new();
    for f in &files {
        let Some(first) = f.path.strip_prefix(folder).ok().and_then(|p| p.components().next()) else { continue };
        let top = folder.join(first);
        let is_dir = f.is_dir || f.path != top;
        let t = totals.entry(top).or_insert((0, 0, is_dir));
        t.0 += f.size;
        t.1 += u64::from(!f.is_dir);
        t.2 |= is_dir;
    }
    let all: u64 = files.iter().map(|f| f.size).sum();
    let mut list: Vec<_> = totals.into_iter().collect();
    list.sort_by(|a, b| b.1.0.cmp(&a.1.0).then_with(|| a.0.cmp(&b.0)));
    if !o.json {
        writeln!(out, "{}  {}", human(all), folder.display())?;
    }
    for (path, (bytes, count, is_dir)) in list.iter().take(limit(o, 20)) {
        if o.json {
            writeln!(out, "{}", json!({ "path": path.to_string_lossy(), "folder": is_dir, "bytes": bytes, "files": count }))?;
            continue;
        }
        let share = *bytes as f64 / all.max(1) as f64;
        let name = path.file_name().unwrap_or(path.as_os_str()).to_string_lossy();
        let more = if *is_dir { format!("/  ({count} files)") } else { String::new() };
        writeln!(out, "{:>10}  {:>4.0}%  {:<10}  {name}{more}", human(*bytes), share * 100.0, "█".repeat((share * 10.0).round() as usize))?;
    }
    Ok(unread)
}

/// Hashes the start of a file, or all of it.
fn hash(path: &Path, whole: bool) -> io::Result<blake3::Hash> {
    let mut hasher = blake3::Hasher::new();
    let file = File::open(path)?;
    if whole { io::copy(&mut file.take(u64::MAX), &mut hasher)? } else { io::copy(&mut file.take(16 * 1024), &mut hasher)? };
    Ok(hasher.finalize())
}

/// Two names for one file on disk (hard links) share an id: deleting one would free nothing.
#[cfg(unix)]
fn file_id(path: &Path) -> Option<(u64, u64)> {
    use std::os::unix::fs::MetadataExt;
    path.metadata().ok().map(|m| (m.dev(), m.ino()))
}
#[cfg(not(unix))]
fn file_id(_: &Path) -> Option<(u64, u64)> {
    None
}

/// Splits groups of files into smaller groups with the same `key`, dropping files that end up alone.
fn regroup(groups: Vec<(u64, Vec<PathBuf>)>, whole: bool, unread: &AtomicUsize) -> Vec<(u64, Vec<PathBuf>)> {
    groups
        .into_par_iter()
        .flat_map_iter(|(size, paths)| {
            let keyed: Vec<_> = paths
                .into_par_iter()
                .filter_map(|p| match hash(&p, whole) {
                    Ok(h) => Some((*h.as_bytes(), p)),
                    Err(_) => {
                        unread.fetch_add(1, Ordering::Relaxed);
                        None
                    }
                })
                .collect();
            let mut same: HashMap<[u8; 32], Vec<PathBuf>> = HashMap::new();
            for (key, path) in keyed {
                same.entry(key).or_default().push(path);
            }
            same.into_values().filter(|g| g.len() > 1).map(move |g| (size, g))
        })
        .collect()
}

fn duplicates(folder: &Path, o: &Options) -> (Vec<(u64, Vec<PathBuf>)>, usize) {
    let min = o.min;
    let online = AtomicUsize::new(0);
    let (files, unread) = walk(folder, o.all, |e| {
        if e.is_dir || e.size < min {
            return None;
        }
        if e.online {
            online.fetch_add(1, Ordering::Relaxed);
            return None;
        }
        Some((e.size, e.path))
    });
    let online = online.into_inner();
    if online > 0 {
        eprintln!("{online} files are only online and were skipped, so nothing is downloaded.");
    }
    let unread = AtomicUsize::new(unread);
    // Only files of the same size can be equal, so most are never opened.
    let mut by_size: HashMap<u64, Vec<PathBuf>> = HashMap::new();
    for (size, path) in files {
        by_size.entry(size).or_default().push(path);
    }
    let candidates = by_size
        .into_iter()
        .filter(|(_, paths)| paths.len() > 1)
        .map(|(size, mut paths)| {
            paths.sort();
            let mut seen = HashSet::new();
            paths.retain(|p| file_id(p).is_none_or(|id| seen.insert(id)));
            (size, paths)
        })
        .filter(|(_, paths)| paths.len() > 1)
        .collect();
    let mut groups = regroup(regroup(candidates, false, &unread), true, &unread);
    for (_, paths) in &mut groups {
        paths.sort();
    }
    // The most space to win first.
    groups.sort_by(|a, b| (b.0 * (b.1.len() as u64 - 1)).cmp(&(a.0 * (a.1.len() as u64 - 1))).then_with(|| a.1.cmp(&b.1)));
    (groups, unread.into_inner())
}

fn dupes(folder: &Path, o: &Options, out: &mut impl Write) -> io::Result<usize> {
    let (groups, unread) = duplicates(folder, o);
    for (size, paths) in groups.iter().take(limit(o, 50)) {
        if o.json {
            let paths: Vec<_> = paths.iter().map(|p| p.to_string_lossy()).collect();
            writeln!(out, "{}", json!({ "bytes": size, "files": paths }))?;
            continue;
        }
        writeln!(out, "{} × {}", paths.len(), human(*size))?;
        for p in paths {
            writeln!(out, "  {}", p.display())?;
        }
        writeln!(out)?;
    }
    if !o.json {
        let extra: u64 = groups.iter().map(|(size, paths)| size * (paths.len() as u64 - 1)).sum();
        writeln!(out, "{} groups of identical files; the extra copies take up {}. Nothing was deleted.", groups.len(), human(extra))?;
    }
    Ok(unread)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    struct Temp(PathBuf);
    impl Temp {
        fn new(name: &str) -> Self {
            let path = std::env::temp_dir().join(format!("kumquat-turbo-{name}-{}", std::process::id()));
            let _ = fs::remove_dir_all(&path);
            fs::create_dir_all(&path).unwrap();
            Temp(path)
        }
        fn file(&self, name: &str, contents: &[u8]) {
            let path = self.0.join(name);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, contents).unwrap();
        }
        fn run(&self, args: &[&str]) -> Vec<serde_json::Value> {
            let mut out = vec![];
            let mut all: Vec<String> = args.iter().map(|a| a.to_string()).collect();
            all.extend([self.0.to_string_lossy().into_owned(), "--json".into()]);
            run(&all, &mut out).unwrap();
            String::from_utf8(out).unwrap().lines().map(|l| serde_json::from_str(l).unwrap()).collect()
        }
    }
    impl Drop for Temp {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn finds_every_word_in_any_order_and_case() {
        let t = Temp::new("find");
        t.file("a/Invoice March 2026.pdf", b"x");
        t.file("b/2026 notes.txt", b"x");
        t.file(".hidden/invoice 2026.pdf", b"x");
        t.file("Ñandú.TXT", b"x");
        assert_eq!(t.run(&["find", "2026", "invoice"]).len(), 1);
        assert_eq!(t.run(&["find", "2026 INVOICE", "--all"]).len(), 2);
        assert_eq!(t.run(&["find", "ñandú"]).len(), 1);
        assert_eq!(t.run(&["find", "*.txt"]).len(), 2);
        assert_eq!(t.run(&["find", "2026", "--limit", "1"]).len(), 1);
        assert!(t.run(&["find", "nothing"]).is_empty());
    }

    #[test]
    fn wildcards() {
        let m = |p: &str, n: &str| matches(&[p.to_owned()], n);
        assert!(m("*.pdf", "a.b.PDF"));
        assert!(m("img_??.jpg", "IMG_12.jpg"));
        assert!(!m("img_??.jpg", "IMG_123.jpg"));
        assert!(m("a*b*c", "aXbXbc"));
        assert!(!m("*.pdf", "a.pdf.txt"));
    }

    #[test]
    fn adds_up_folders() {
        let t = Temp::new("sizes");
        t.file("big/one", &[0; 3000]);
        t.file("big/deep/two", &[0; 2000]);
        t.file("small", &[0; 100]);
        let list = t.run(&["sizes"]);
        assert_eq!(list.len(), 2);
        assert_eq!((list[0]["bytes"].as_u64(), list[0]["files"].as_u64(), list[0]["folder"].as_bool()), (Some(5000), Some(2), Some(true)));
        assert_eq!((list[1]["bytes"].as_u64(), list[1]["folder"].as_bool()), (Some(100), Some(false)));
    }

    #[test]
    fn duplicates_need_equal_contents() {
        let t = Temp::new("dupes");
        let mut long = vec![7; 50_000];
        t.file("a", &long);
        t.file("x/b", &long);
        // Same size and same start, different end.
        long[49_999] = 8;
        t.file("c", &long);
        t.file("empty1", b"");
        t.file("empty2", b"");
        t.file("s1", b"same");
        t.file("s2", b"same");
        t.file("s3", b"diff");
        let groups = t.run(&["dupes"]);
        assert_eq!(groups.len(), 2);
        assert_eq!((groups[0]["bytes"].as_u64(), groups[0]["files"].as_array().unwrap().len()), (Some(50_000), 2));
        assert_eq!(t.run(&["dupes", "--min", "1KB"]).len(), 1);
    }

    #[cfg(unix)]
    #[test]
    fn links_are_not_duplicates() {
        let t = Temp::new("links");
        t.file("a", b"hello");
        fs::hard_link(t.0.join("a"), t.0.join("b")).unwrap();
        std::os::unix::fs::symlink(t.0.join("a"), t.0.join("c")).unwrap();
        assert!(t.run(&["dupes"]).is_empty());
    }

    #[test]
    fn sizes_and_options() {
        assert_eq!(parse_size("1.5MB"), Some(1_500_000));
        assert_eq!(parse_size("12"), Some(12));
        assert_eq!(parse_size("5 potatoes"), None);
        assert_eq!(human(999), "999 B");
        assert_eq!(human(1_500_000), "1.5 MB");
        assert!(run(&["find".into(), "a".into(), "--nope".into()], &mut vec![]).is_err());
        assert!(run(&["sizes".into(), "/no/such/folder".into()], &mut vec![]).is_err());
    }
}
