# iBridge Development Status

**Last Updated**: 2026-12-09  
**Current Phase**: Phase 8 — Packaging & Release Complete (Windows Build, Tests, and Publish Verified)

---

## Completed Features
- [x] **Phase 1 — Project Foundation**:
  - Multi-project .NET 10 solution (`windows/iBridge.slnx`) with `iBridge.Core`, `iBridge.Data`, `iBridge.Protocol`, `iBridge.Discovery`, `iBridge.AppleDevice`, `iBridge.Compression`, `iBridge.Transfer`, `iBridge.App`, and `iBridge.Tests`.
  - SQLite schema & idempotent migration runner (`001_InitialSchema`) covering `Devices`, `PairedDevices`, `Files`, `TransferSessions`, `TransferItems`, `TransferChunks`, `CompressionJobs`, `BackupSessions`, `TransferHistory`, and `ApplicationSettings`.
  - Cross-platform `IBP/1` binary + JSON protocol specification (`docs/PROTOCOL.md`, `protocol/schema/messages.schema.json`).
  - iOS Companion project (`ios/iBridgeCompanion`) with SwiftPM (`Package.swift`), XcodeGen (`project.yml`), `Info.plist`, entitlements, and Share Extension config.
- [x] **Phase 2 — Discovery, Pairing & Resumable Transfer**:
  - Pure-managed UDP multicast mDNS (`_ibridge._tcp.local`) browser and packet codec.
  - TLS 1.3 transport with mutual X.509 `SPKI` SHA-256 fingerprint pinning, DPAPI secret storage, 6-digit PIN `HKDF-SHA256` + `HMAC-SHA256` pairing handshake, and 5-attempt lockout protection.
  - USB `Apple Mobile Device Service` (`usbmuxd` `127.0.0.1:27015`) detector and plist parser.
  - Direct USB Windows Portable Devices (`WPD` COM) iPhone Camera Roll discovery, enumeration, and streaming transfer — works without installing any app or PIN on the iPhone.
  - Chunked resumable transfer engine with `.ibridge.part` atomic staging, SQLite chunk checkpoints, `.ibridge.manifest.json` sidecars, and mandatory full-file SHA-256 verification.
- [x] **Phase 3 — File Management & Organization**:
  - Destination organizer supporting `ByCategory`, `ByDate`, `ByOriginalFolder`, `BySourceApp`, and `KeepOriginalStructure`.
  - Duplicate handling (`Skip`, `KeepBoth`, `ReplaceAfterConfirmation`, `RenameAutomatically`) and strict path traversal protection (`SafePathValidator`).
- [x] **Phase 4 — Intelligent Compression Engine**:
  - Mode 1 (`Original`: bit-exact SHA-256), Mode 2 (`Lossless`: Zstandard with bit-identical round-trip verification and honest no-gain fallback), Mode 3 (`Smart`: 80%–100% quality slider for JPEG/PNG/WebP, transparency & EXIF preservation, FFmpeg H.264/HEVC video adapter when available, and sample-measured pre-transfer estimation).
- [x] **Phase 5 — WhatsApp & Backup Management**:
  - `WhatsAppExportProcessor` importing exported `.zip` bundles with Zip-Slip & Zip-Bomb guards, chat transcript parsing, and automatic `WhatsApp/{Images,Videos,Documents,Audio,Chat Exports}` organization.
  - `BackupManager` creating SHA-256-manifested `IBridgeFileBackup` archives, integrity verification, tamper detection, and file restore, plus `AppleBackupInspector` for standard `MobileSync/Backup` inspection respecting encrypted backups.
- [x] **Phase 6 — WinUI 3 Fluent UI**:
  - 9-view Fluent NavigationView desktop application (`Dashboard`, `My Devices`, `Photos & Videos`, `Files`, `WhatsApp`, `Smart Compression`, `Transfers`, `Backups`, `Settings`) with Light/Dark/System theme switching and MVVM (`MainViewModel`).
- [x] **Phase 7 — Automated Testing & Acceptance Verification**:
  - 26 passing xUnit tests covering DB migrations, `IBP/1` framing, pairing crypto & lockout, mDNS, TLS transfer, interrupted chunk resume, SHA-256 corruption rejection, compression modes & transparency protection, WhatsApp Zip-Slip defense, backup integrity, Apple backup encryption detection, and full 100-photo end-to-end acceptance workflow.
- [x] **Phase 8 — Release Packaging & Documentation**:
  - Self-contained `win-x64` release publish script (`windows/scripts/build-release.ps1`) with `SHA256SUMS.txt` generation.
  - Documentation in [README.md](README.md), [ARCHITECTURE.md](ARCHITECTURE.md), [docs/PROTOCOL.md](docs/PROTOCOL.md), [docs/SECURITY.md](docs/SECURITY.md), [docs/PAIRING_GUIDE.md](docs/PAIRING_GUIDE.md), and [docs/RELEASE_GUIDE.md](docs/RELEASE_GUIDE.md).

## Pending / External Environment Actions
- Compile & code-sign `ios/iBridgeCompanion` in Xcode on macOS (cannot execute `xcodebuild` / `swift test` on a Windows host).
- Optional: Run `iBridge.App.exe` interactively against a physical iPhone running the compiled iOS Companion app on the same Wi-Fi/USB connection.

## Known Limitations
- **iOS Sandbox Restrictions**: Third-party iOS apps cannot read private WhatsApp (`ChatStorage.sqlite`) or iMessage databases directly. Legitimate WhatsApp chat/media exports and unencrypted Apple backups are supported instead.
- **Video Smart Transcoding**: Smart H.264/HEVC video re-encoding invokes `ffmpeg.exe` when present on `PATH` or alongside the executable; otherwise, original video files are safely preserved unmodified.
- **macOS Toolchain**: iOS Swift compilation and XCTest execution require macOS + Xcode.

## Build Status
- Windows Solution (`windows/iBridge.slnx` + `iBridge.App` x64 Release): **Succeeded (0 errors)**
- Windows Self-Contained Publish (`windows/artifacts/win-x64/iBridge.App.exe`): **Succeeded**
- iOS Project (`ios/iBridgeCompanion`): **Source Complete; requires macOS Xcode for binary build**

## Test Status
- `dotnet test tests\iBridge.Tests\iBridge.Tests.csproj -c Release`: **27 Passed, 0 Failed, 0 Skipped** (including live WPD USB enumeration)
