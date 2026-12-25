# Changes

## 0.2.1 (2026-12-25)

- Fixed Windows OCR fallback when the saved OCR language is uninstalled, stuck Space pan after focus loss, duplicate Vulkan fallback notices, oversized images falling back to CPU, and preserving fullwidth spaces in custom dictionaries.
- Fixed hotkey settings changing saved uploaders when opened, and saved hotkey cleanup on the UI thread before backup export.
- Fixed ShareX import size and record limit messages, kept secondary uploaders during unrelated warnings, and removed the duplicate confirmation prompt.
- Fixed captures finishing during a backup being dropped from history, refreshed main window toolbar buttons after tasks finish, and respected DisableUpload in the auto upload label.
- Moved custom OCR model folder scanning off the UI thread, updated remaining setup and Store manifests to SunShot.exe, tightened release path checks, and removed unused code.

## 0.2.0 (2026-11-28)

- Built in offline OCR powered by PaddleOCR (PP OCRv6 small). It reads small text, code, French accents and symbols accurately without Windows language packs. Existing profiles switch to PaddleOCR automatically.
- Redesigned OCR window with an interactive image preview. Click any detected text box to copy that line, hold Ctrl and click to select multiple lines, scroll to zoom and drag to pan.
- Paragraphs are now separated by a blank line by default. Single line and Paragraphs can be toggled right in the OCR window without running OCR again.
- Added Open and Paste buttons directly in the OCR window, plus keyboard shortcuts and saved window layout.
- Windows OCR stays available in OCR settings for languages like Russian, Arabic, Hebrew and Korean.
- Added optional Vulkan GPU mode (off by default) and custom model folder support in **Task settings > Capture > OCR**.
- Updated the OCR and service link window titles to SunShot and removed broken help links.

## 0.1.3 (2026-11-19)

- When a hotkey uses Print Screen alone, SunShot now gets the key even if Windows has it set to open the Snipping Tool. No Windows setting is changed. You can turn this off in **Application settings > General**.
- A new installed profile starts with Windows by default. The option is now at the top of **Application settings > General**.
- Portable copies use their own startup entry, so they never replace the installed one. Older portable entries move over automatically.
- Start with Windows clears a leftover disabled entry when you turn it back on.
- Fixed a capture error when the active window closes right before a screenshot.
- Uninstalling also removes the startup entry and the SunShot state saved in the registry.

## 0.1.2 (2026-11-09)

- Install and run on Windows 10 version 2004 or newer, not just Windows 11.
- Skip the Windows 11 rounded-corner setting on Windows 10.
- Import report now explains how to keep using an existing ffmpeg.exe. ShareX 21 recording devices carry over.
- Shorter, clearer import dialog, messages and docs.

## 0.1.1 (2026-11-08)

### Added

- Import settings from ShareX 22.0 to 22.4, with a compatibility report before anything changes.
- Import capture history and optionally keep saving to the ShareX screenshot folder. Duplicates are skipped.
- New README layout with a screenshot.

### Fixed

- Crash when the main window closes during startup.
- History and Image history uploads now ask for the same confirmation as the main window.
- Watched files that stay locked or keep the same size for more than five seconds are now processed when they finish copying.
- Watched files no longer tie up background threads while waiting.
- An inaccessible watched file or folder no longer closes the app.
- Remaining "ShareX" titles and tooltips renamed to SunShot.
- Editor developer tools setup in Debug builds.
- Exported backups are named after SunShot.
- Imported workflows with an unsupported upload destination stay blocked, including inherited ones.
- Imported preset labels and FFmpeg paths inside the ShareX profile.
- Release packages no longer contain local build paths.

## 0.1.0

First SunShot release, based on ShareX 21.0.0.

### Changed

- SunShot branding, sun logo, separate settings and SunShot-only updates.
- Compact toolbar for capture, recording, copying, saving, editing and uploading.
- AI analysis and unrelated tools hidden from the main menus.
- New profiles start in English with update checks off.
- ShareX 21.0 settings import with backups.
- Moved to .NET 10 and updated SSH.NET and SQLite.

### Fixed

- Watched files that take more than five seconds to finish.
- Watch-folder callbacks after the watcher is turned off.
- Editor commands after right-clicking another annotation.
- Uploading selected files from the main window now asks first.
