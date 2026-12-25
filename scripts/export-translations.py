#!/usr/bin/env python3
"""Writes the translations in the Mac app's Swift tables to the JSON files the Windows app embeds.
With --check it only reports whether they are up to date (CI does this)."""
import json, pathlib, re, sys

root = pathlib.Path(__file__).resolve().parent.parent
out = root / "windows/Kumquat.Core/i18n"
codes = {"zhHans": "zh-Hans", "zhHant": "zh-Hant"}
unescape = lambda s: json.loads('"' + s.replace("\\'", "'") + '"')
old = []
for f in sorted((root / "Sources/Kumquat/Localization").glob("Translations*.swift")):
    for name, body in re.findall(r"static let (\w+): \[String: String\] = \[(.*?)\n    \]", f.read_text(encoding="utf-8"), re.S):
        table = {unescape(k): unescape(v) for k, v in re.findall(r'^\s*"((?:[^"\\]|\\.)*)":\s*"((?:[^"\\]|\\.)*)"', body, re.M)}
        target = out / f"{codes.get(name, name)}.json"
        text = json.dumps(table, ensure_ascii=False, indent=1, sort_keys=True) + "\n"
        if not target.exists() or target.read_text(encoding="utf-8") != text:
            old.append(target.name)
            if "--check" not in sys.argv:
                out.mkdir(parents=True, exist_ok=True)
                target.write_text(text, encoding="utf-8", newline="\n")
if "--check" in sys.argv and old:
    sys.exit("Run scripts/export-translations.py; out of date: " + ", ".join(old))
print("Up to date." if not old else "Wrote " + ", ".join(old))
