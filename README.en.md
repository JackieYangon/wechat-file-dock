<p align="center">
  <img src="docs/assets/header-en.svg" width="100%" alt="WeChat File Dock: keep received files close. Original interaction concept, not a running screenshot." />
</p>

<p align="center"><a href="README.md">简体中文</a> · <b>English</b></p>

<p align="center"><b>Keep received files close.</b><br />When a file reaches your computer, the dock keeps a copy. Find it, then drag it into your chat.</p>

<p align="center">
  <a href="https://github.com/JackieYangon/wechat-file-dock/releases/tag/v0.1.4"><img src="https://img.shields.io/badge/Version-v0.1.4_Prerelease-555555?style=flat-square" alt="v0.1.4 prerelease" /></a>
  <img src="https://img.shields.io/badge/Target-Windows_11_x64-555555?style=flat-square" alt="Windows 11 x64 target" />
  <img src="https://img.shields.io/badge/.NET-10_LTS-555555?style=flat-square" alt=".NET 10 LTS" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-555555?style=flat-square" alt="MIT License" /></a>
</p>

<p align="center">
  <a href="#keep-files-on-your-computer-and-within-reach">Use cases</a> ·
  <a href="#four-steps-to-get-started">How it works</a> ·
  <a href="#get-and-run-the-app">Get and run</a> ·
  <a href="https://github.com/JackieYangon/wechat-file-dock/issues">Feedback</a>
</p>

> The header is an original interaction concept, not an app screenshot. **v0.1.4 has passed isolated automated checks in an ordinary user's interactive desktop session**, covering startup, view creation, archiving while the dock is hidden, restoring a minimized window, and activating the existing instance on a second launch. Visual material checks, actual dragging into WeChat and Explorer, and running on a clean machine without a development SDK remain unverified. See the [validation record](docs/TESTING.md).

## Keep files on your computer, and within reach

After local WeChat files have been cleared, you need the same document again and have to forward it from your phone.

WeChat File Dock does one simple thing: **after an attachment downloads to your computer, it copies the file into an independent archive.** Clearing WeChat records or quitting WeChat does not delete copies that were successfully archived.

| What you need | How the dock helps |
| --- | --- |
| Reopen a proposal days later | Keep a copy that no longer depends on WeChat's source folder |
| Find a recently received document, image, or video | Search names and filter by type, source, and archive date |
| Hand the file to a colleague again | Drag a real file from the dock, or copy the file and paste |
| Stay focused on your work | Hide the dock while archiving continues; new files do not steal focus |

The app works locally. It does not read chat databases, upload files, or send messages automatically. It only handles files already on this computer that your Windows account can access.

## Four steps to get started

1. **Discover.** On first launch, look for common WeChat data folders and show candidate paths with their detection basis.
2. **Confirm.** Select which folders to watch, including separate account folders. Add a custom location manually, or rediscover and remove sources later.
3. **Choose.** Select an independent archive folder and file types, and decide whether to import existing files. Source and archive paths cannot be equal or nested.
4. **Start.** Once a file is stable, copy, verify, and index it. Search the dock, double-click to open, or drag a file into another app.

**Files are copied to an independent archive. Clearing WeChat records or quitting WeChat does not remove archived copies.** Files deleted before archiving completes cannot be recovered.

## Find a file, then use it

### A small file shelf on your desktop

The floating dock uses black, white, and gray controls with a Windows Desktop Acrylic background. Search, switch categories, pin, move, and resize it. Background transparency changes the material only; text and thumbnails stay clear. A readable background takes over when transparency is disabled, high contrast is active, or the material is unavailable.

> Material appearance, theme changes, multiple displays, DPI, and cross-app dragging still require the [desktop acceptance checks](docs/TESTING.md). A concept illustration does not demonstrate a working Acrylic effect.

### Double-click to open, drag to reuse

| Action | Result |
| --- | --- |
| Double-click a file | Open its archived copy with the default application |
| Select several files and drag | Give the target real files with a copy operation; retain archived copies |
| `Ctrl+C` / Copy files | Put real files on the clipboard, then paste into an app that accepts files |
| Copy paths | Copy archive path text separately from copying files |
| Open file location | Locate the copy in Explorer |
| Delete archived copies | Delete selected physical copies and ignore every record sharing those copies; sources stay untouched |

After dragging into WeChat's input area, **you confirm sending in WeChat**. The dock does not choose contacts or press Send. If a particular WeChat version rejects dragging, use Copy files and paste, or choose the copy from Explorer.

### Close the window, keep archiving

Right-click the tray icon to show or hide the dock, open file management or the archive folder, pause or resume archiving, rescan, open settings, or exit.

- **Hide the dock:** background work continues.
- **Pause archiving:** existing copies remain available.
- **Exit:** choose Exit from the tray to stop background tasks.

## Get and run the app

Download the [v0.1.4 portable ZIP](https://github.com/JackieYangon/wechat-file-dock/releases/download/v0.1.4/WeChatFileDock-v0.1.4-win-x64.zip), or visit the [Release page](https://github.com/JackieYangon/wechat-file-dock/releases/tag/v0.1.4) for notes and the [SHA256 checksum list](https://github.com/JackieYangon/wechat-file-dock/releases/download/v0.1.4/SHA256SUMS.txt). This is a prerelease; try it with an independent test folder first.

**Extract the entire ZIP and run `WeChatFileDock.exe` inside it.** No installer is required. Do not move the EXE away from its dependencies. After exiting the app, you can move or delete the extracted program folder; default app data and archived files are stored separately and are retained.

Developers can build from source on Windows:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
powershell -ExecutionPolicy Bypass -File scripts/test.ps1
powershell -ExecutionPolicy Bypass -File scripts/package.ps1
```

Packaging creates `artifacts/WeChatFileDock-win-x64-*.zip` and a SHA256 file. **Extract the entire ZIP, then run `WeChatFileDock.exe`.** Keep its dependency files together. Publishing includes both .NET and Windows App SDK runtime dependencies; startup on a clean machine without a development SDK still needs validation. Running on a development machine does not replace that check.

The main target is **Windows 11 x64**, with Windows 11 build 22000 declared as the minimum. Windows 10, ARM64, and other systems are outside current acceptance coverage. Building requires a .NET SDK and Windows build tooling; see [Build instructions](docs/BUILD.md).

## Where files are stored

The default application data directory is `%LOCALAPPDATA%\WeChatFileDock`; choose the archive location in Settings. Configuration, the index, logs, and archived content serve separate purposes. Exact file names are documented in [Architecture](docs/ARCHITECTURE.md).

| Data | Purpose |
| --- | --- |
| Settings | Source folders, archive location, appearance, and startup options |
| SQLite index | Original names, source and archive paths, hashes, categories, and state |
| Archive directory | Actual file copies, usable without the app |
| Rolling logs | Diagnose permission, storage, and watcher errors; no document or image contents |

Files are organized by source, category, and year/month. Different content with the same name is preserved separately. Deleting a source does not delete its copy, and archives are not cleaned automatically. Changing the archive location affects future files and does not move existing copies. Back up the copies, settings, and index together.

Times shown are archive times or file modification times, **not WeChat message timestamps**. A detected folder is a candidate source, not proof of a currently signed-in account.

## Scope and limitations

- This prerelease still has known limitations when a source root is recreated or an excluded same-size/same-time replacement is later selected by expanding categories. See the [test record](docs/TESTING.md) for details and progress.

- Discovery uses Windows user folders and common old and new directory layouts without scanning entire drives. Candidates explain the rule used. Custom locations and version differences may require manual selection; actual WeChat version compatibility is still unverified.
- Classification combines extensions with necessary header recognition. Ordinary documents, common images, audio/video, and archives can be categorized; see [Media recognition](docs/ARCHITECTURE.md#媒体识别) for the precise list. Classification is not proof that every format has been decoded and tested.
- A `.dat` file or unknown content is not turned into an image by renaming it. Unrecognized or encrypted content is marked unknown or unsupported and may not preview. Known caches and thumbnails are not treated as original images.
- Windows loads thumbnails asynchronously, with a file-icon fallback. Videos do not autoplay.
- Chat recovery, phone sync, OCR, full-text search, decryption, and cloud backup are outside this version's scope.

## Frequently asked questions

**Why don't files on my phone appear automatically?** Only files already downloaded to this computer and within selected source folders can be archived. Phone-only files and deleted historical attachments cannot be restored by the dock.

**Do copies survive quitting WeChat?** Successfully copied and verified files remain in the independent archive. If a source disappears before copying completes, the app shows a failure or waiting state.

**How is the archive different from the source?** WeChat manages the source. Your chosen archive holds the copy. Opening, previewing, copying, and dragging all use the copy. The app does not move, modify, or delete WeChat sources.

**Why do some WeChat images not preview?** Some caches contain encrypted data or thumbnails instead of readable original images. The app does not disguise them as originals by changing the extension to `.jpg`.

**How do I change watched folders?** Rediscover, add, or remove sources in Settings and confirm the monitoring scope. Existing copies remain browsable when a source goes missing.

**Can I undo deleting an archived copy?** Deletion in the app records an ignore marker to prevent immediate reimport. Use “重新导入已忽略文件” (Reimport ignored files) in Settings to allow importing again, provided the source still exists. Deleting a copy directly in Explorer does not set an ignore marker, so a later scan may copy it again.

**How do I quit completely?** Right-click the tray icon and choose Exit. The window's close button only hides it.

**What if WeChat rejects dragging?** Run both apps as an ordinary user, then try Copy files and paste into WeChat, or select the copy from Explorer. Each WeChat version's actual receiving behavior needs separate testing.

## Development and feedback

[Build and packaging](docs/BUILD.md) · [Architecture and data locations](docs/ARCHITECTURE.md) · [Tests and desktop acceptance](docs/TESTING.md) · [Changelog](docs/CHANGELOG.md)

When reporting an issue, include Windows and WeChat versions, reproduction steps, and an error summary from the logs. There is no need to upload private chat attachments. Suggestions are welcome in [Issues](https://github.com/JackieYangon/wechat-file-dock/issues).

Licensed under the [MIT License](LICENSE). Not affiliated with WeChat.
