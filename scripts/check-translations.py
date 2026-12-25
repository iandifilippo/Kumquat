#!/usr/bin/env python3
"""Fails if any L("…") string (Mac or Windows app) lacks a translation, a table repeats a key
(a repeated key in a Swift dictionary literal crashes the app at launch), or a translation
has different %@ / %d placeholders than the English text (that crashes when it is shown)."""
import collections, pathlib, re, sys

root = pathlib.Path(__file__).resolve().parent.parent
loc = root / "Sources/Kumquat/Localization"
keys = set()
for f in (root / "Sources/Kumquat").rglob("*.swift"):
    keys |= set(re.findall(r'\bL\("((?:[^"\\]|\\.)*)"', f.read_text()))
for f in (root / "windows").rglob("*.cs"):
    if not {"obj", "bin"} & set(f.parts):
        keys |= set(re.findall(r'\bL\("((?:[^"\\]|\\.)*)"', f.read_text(encoding="utf-8")))
# File-name suffixes are looked up too.
core = (root / "Sources/KumquatCore/Options.swift").read_text()
suffixes = set(re.findall(r'return "([^"]+)"', core.split("static let englishSuffix")[1].split("}\n    }")[0]))
keys |= suffixes

tables, pairs = {}, {}
for f in sorted(loc.glob("Translations*.swift")):
    for name, body in re.findall(r'static let (\w+): \[String: String\] = \[(.*?)\n    \]', f.read_text(), re.S):
        tables[name] = re.findall(r'^\s*"((?:[^"\\]|\\.)*)":', body, re.M)
        pairs[name] = re.findall(r'^\s*"((?:[^"\\]|\\.)*)":\s*"((?:[^"\\]|\\.)*)"', body, re.M)

failed = False
for name, entries in sorted(tables.items()):
    dupes = [k for k, c in collections.Counter(entries).items() if c > 1]
    missing = sorted(keys - set(entries))
    marks = lambda s: re.findall(r"%[@d%]", s)
    wrong = [k for k, v in pairs[name] if marks(k) != marks(v)]
    if wrong or len(pairs[name]) != len(entries):
        failed = True
        print(f"[{name}] placeholders differ or a value is missing: {wrong}")
    if dupes:
        failed = True
        print(f"[{name}] repeated keys: {dupes}")
    if missing:
        failed = True
        print(f"[{name}] {len(missing)} missing:")
        for k in missing:
            print("  -", k)
if failed:
    sys.exit(1)
print(f"All {len(keys)} strings are translated in {len(tables)} languages: {', '.join(sorted(tables))}.")
