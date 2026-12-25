# Contributing

Thanks for helping make Kumquat better!

## Getting started

```bash
git clone https://github.com/iandifilippo/Kumquat.git
cd Kumquat
swift test                     # conversion tests (needs Xcode)
UNIVERSAL=0 scripts/build-app.sh && open build/Kumquat.app
```

## Where things live

- **New format or tool?** Add it to `OutputFormat` or `ToolID`, list it in `ActionCatalog`, implement it in `Engine`, and add a test in `Tests/KumquatCoreTests`. Give it a title, symbol and description in `Localization.swift`, plus its translations. Do the same in `windows/Kumquat.Core` (`Formats.cs` and `Engine.cs`), or say in the pull request that Windows is missing.
- **UI text?** Wrap it in `L("…")` and add a line to every table in `Sources/Kumquat/Localization/` (Spanish in `Translations.swift`, the others in `Translations+<code>.swift`). Run `scripts/check-translations.py`, which lists missing or repeated keys, and `scripts/export-translations.py`, which copies them to the Windows app. Text in the Windows app goes in the same tables.
- **Needs an external tool?** Add it to `Engines.swift` (detected, never downloaded), only offer the format when it's installed, and add a test to `EngineIntegrationTests` that skips when the tool is missing.
- **README images?** `.build/debug/Kumquat --render-screenshots docs/assets` redraws them from the real views. `--render-ui <dir> <image>` renders every window and `--render-rings <dir>` the ring in every language, to check layouts.
- **Windows app?** It's in `windows/`: open `windows/Kumquat.slnx`, or run `dotnet test windows\Kumquat.Tests`. `KumquatApp.exe --screenshots <folder>` draws every window.
- **`find`, `sizes` or `dupes`?** They're in `turbo/`: `cargo test` and `cargo clippy`. They must never change a file.
- **Website?** It's `docs/index.html`, served by GitHub Pages.

## Pull requests

- Keep each PR to one change and describe how you tested it.
- CI builds and tests the Mac app, the Windows app and the Rust tool. All of it must pass.
- Match the surrounding style: small types, plain names, short comments that explain *why*.
