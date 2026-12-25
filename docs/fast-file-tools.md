# Fast file tools

A hand-picked list of open-source projects that make working with files faster, on Windows above all. Most are written in Rust. Kumquat isn't connected to any of them; the descriptions summarize what each project says it does, and we haven't measured their speed. Checked in December 2026.

Know one that belongs here? [Open an issue](https://github.com/iandifilippo/Kumquat/issues) or a pull request.

- [Make File Explorer itself faster](#make-file-explorer-itself-faster)
- [File explorers](#file-explorers)
- [Instant search](#instant-search)
- [Previews and thumbnails in File Explorer](#previews-and-thumbnails-in-file-explorer)
- [Convert and compress](#convert-and-compress)
- [Space and duplicates](#space-and-duplicates)
- [In the terminal](#in-the-terminal)

## Make File Explorer itself faster

Before installing anything:

1. **Stop it guessing what's in each folder.** File Explorer looks through a folder's files to decide between the Music, Pictures, Videos or Documents layout, which makes big folders slow to open. In Kumquat for Windows it's **Settings → General → Open large folders faster**. By hand, in PowerShell:

   ```powershell
   $key = "HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell"; New-Item $key -Force | Out-Null; Set-ItemProperty $key FolderType NotSpecified
   ```

   To undo it, delete the `FolderType` value from that key. You may need to restart File Explorer.
2. **Open it on This PC** instead of Home: File Explorer → **⋯ → Options → Open File Explorer to**.
3. **Turn off thumbnails for slow network folders**: **Options → View → Always show icons, never thumbnails**.

## File explorers

| Project | License | Runs on | What it is |
|---|---|---|---|
| [Files](https://github.com/files-community/Files) | MIT | Windows | Modern file manager with tabs, tags and panes (C#) |
| [Spacedrive](https://github.com/spacedriveapp/spacedrive) | Apache-2.0 | Windows, Mac, Linux | One explorer for the files on all your devices |
| [Arke](https://github.com/Koimsurai/Arke) | AGPL-3.0 | Windows, Linux beta | Explorer drawn on the graphics card with GPUI |
| [RustyFiles](https://github.com/gelenmedya/rustyfiles) | MIT | Windows, Mac | Tabs, two panes, archives as folders and quick previews |
| [Glint](https://github.com/shadijhade/glint) | MIT | Windows | Native explorer that shows the size of every folder |
| [FileExplorer](https://github.com/conaticus/FileExplorer) | GPL-3.0 | Windows, Mac, Linux | Explorer made with Tauri; no changes since September 2025 |
| [Mosaic](https://github.com/FrCynda/Mosaic) | MIT | Windows | New project: tabs, split panes and search inside files |

### Kumquat in Arke's menu

Arke 0.15 and later can run your own commands on the selected files. In Arke, go to **Settings → Context menu → Custom commands** and add one with this command line; it opens Kumquat's ring for everything you selected:

```text
"%LOCALAPPDATA%\Programs\Kumquat\KumquatApp.exe" --open {sources}
```

Or skip the ring and always convert to the same format:

```text
"%LOCALAPPDATA%\Programs\Kumquat\kumquat.exe" convert {sources} --to jpg
```

## Instant search

| Project | License | Runs on | What it is |
|---|---|---|---|
| [goz](https://github.com/mustafaahci/goz) | MIT | Windows | Search engine that reads the NTFS index directly |
| [Anything](https://github.com/PierrunoYT/Anything) | GPL-3.0 | Windows, Mac, Linux | Search as you type, in the style of Everything |
| [accio](https://github.com/kuguma/accio) | MIT | Windows | Follows the disk's change journal to stay up to date |
| [fd](https://github.com/sharkdp/fd) | MIT or Apache-2.0 | All | A friendlier `find` |
| [ripgrep](https://github.com/BurntSushi/ripgrep) | MIT or Unlicense | All | Searches inside files |
| [`kumquat find`](../README.md#find-things-fast) | MIT | Windows, Mac | Names with all your words, without an index |

## Previews and thumbnails in File Explorer

| Project | License | Adds |
|---|---|---|
| [PowerToys](https://github.com/microsoft/PowerToys) | MIT | Peek, Image Resizer, File Locksmith, SVG and Markdown previews and much more (C# and C++) |
| [win-svg-thumbs-rust](https://github.com/ThioJoe/win-svg-thumbs-rust) | MIT | SVG thumbnails |
| [jxl-winthumb](https://github.com/saschanaz/jxl-winthumb) | ISC | JPEG XL thumbnails |
| [ArcThumb](https://github.com/citrussoda-com/ArcThumb) | Apache-2.0 | Covers for archives and e-books |
| [Space Thumbnails](https://github.com/EYHN/space-thumbnails) | Apache-2.0 | 3D models; no changes since 2022 |
| [Windhawk](https://github.com/ramensoftware/windhawk) | GPL-3.0 | Community tweaks for File Explorer, the taskbar and Start |

## Convert and compress

| Project | License | Runs on | What it is |
|---|---|---|---|
| **[Kumquat](../README.md)** | MIT | Windows, Mac | Drag a file, tap Shift, drop it on a format |
| [Filee](https://github.com/KnifeLemon/Filee) | MIT | Windows, Linux, Mac preview | Drag-and-drop converter with 300+ formats (C#) |
| [File Converter](https://github.com/Tichau/FileConverter) | GPL-3.0 | Windows | Converts from the right-click menu (C#) |
| [convt](https://github.com/opencoredev/convt) | AGPL-3.0 | Windows, Mac, Linux | Converts with a right-click |
| [ZeroConverter](https://github.com/zerofoundry/ZeroConverter) | MIT | Windows | Rename a file and it converts |
| [Seraphin](https://github.com/kjsvbshk/Seraphin) | GPL-3.0 | Windows | PDF workshop: edit, sign, OCR, and PDF to Word, Excel and PowerPoint |
| [Caesium](https://github.com/Lymphatus/caesium-image-compressor) | GPL-3.0 | Windows, Mac, Linux | Image compressor (C++) |
| [ouch](https://github.com/ouch-org/ouch) | MIT | All | Compress and extract in the terminal |

## Space and duplicates

| Project | License | What it is |
|---|---|---|
| [Czkawka](https://github.com/qarmin/czkawka) | MIT, except some of its apps | Duplicates, similar pictures, empty folders and more |
| [dust](https://github.com/bootandy/dust) | Apache-2.0 | What takes up space, as a tree |
| [dua](https://github.com/Byron/dua-cli) | MIT | The same, interactive, and can delete |
| [`kumquat sizes` and `dupes`](../README.md#find-things-fast) | MIT | Big folders and identical files; only reads |

## In the terminal

| Project | License | What it is |
|---|---|---|
| [Yazi](https://github.com/sxyazi/yazi) | MIT | File manager with image previews |
| [xplr](https://github.com/sayanarijit/xplr) | MIT | File explorer you can program |
| [broot](https://github.com/Canop/broot) | MIT | Move through big folder trees |
| [termscp](https://github.com/veeso/termscp) | MIT | Files over SFTP, FTP, S3, SMB and WebDAV |
| [hexyl](https://github.com/sharkdp/hexyl) | MIT or Apache-2.0 | Hex viewer |
