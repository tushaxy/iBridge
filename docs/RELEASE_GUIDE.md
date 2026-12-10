# iBridge Release Packaging & Build Guide

## 1. Windows Release Build & Self-Contained Publish
Run from PowerShell:
```powershell
cd windows
.\scripts\build-release.ps1 -Runtime win-x64
```
This script:
1. Runs the full automated `iBridge.Tests` suite (`dotnet test -c Release`).
2. Publishes `iBridge.App` (`net10.0-windows10.0.19041.0`) as a self-contained `win-x64` release bundle under `windows/artifacts/win-x64/`.
3. Generates a `SHA256SUMS.txt` integrity manifest for release verification.

### Optional MSIX / Installer Packaging
- **MSIX**: Remove `<WindowsPackageType>None</WindowsPackageType>` in `iBridge.App.csproj` (or use a Packaging project) and sign with `signtool.exe` using your Authenticode certificate.
- **Inno Setup / WiX**: Point the installer script to `windows/artifacts/win-x64/` to produce a standard `iBridgeSetup-x64.exe` or `.msi`.

## 2. iOS Companion Build (macOS + Xcode)
1. Install [XcodeGen](https://github.com/yonaskolb/XcodeGen) on macOS (`brew install xcodegen`).
2. Generate the Xcode project:
   ```bash
   cd ios/iBridgeCompanion
   xcodegen generate
   ```
3. Open `iBridgeCompanion.xcodeproj` in Xcode 15+, configure your Apple Developer Team signing for both `iBridgeCompanion` and `iBridgeShareExtension` (preserving App Group `group.com.ibridge.companion`), and build/deploy to iPhone (iOS 16.0+).
4. To run the cross-platform Swift core protocol tests on macOS:
   ```bash
   cd ios/iBridgeCompanion
   swift test
   ```

## 3. Supported Data Categories & Known Limitations
| Category | Access Method | Notes |
| :--- | :--- | :--- |
| Photos, Videos, Screenshots, Screen Recordings | `PhotoKit` (`PHPhotoLibrary`) | Full read/stream access after user authorization. Original assets never modified or deleted. |
| Documents, PDFs, Downloads, Audio, App Files | `UIDocumentPicker` & App Sandbox `Documents/` | User-selected files/folders; arbitrary system paths remain sandboxed by iOS. |
| Contacts & Calendars | `CNContactStore` / `EKEventStore` | Exported on demand as `.vcf` and `.ics` with explicit TCC permission. |
| WhatsApp Chats & Media | WhatsApp Export Chat -> Share Extension / `.zip` Import, or Unencrypted Apple Backup | Direct live access to WhatsApp's private SQLite container is blocked by iOS sandboxing. |
| Apple Device Backups | `Apple MobileSync Backup` (`Info.plist`, `Manifest.db`) | Encrypted backups are detected and respected; iBridge never attempts to bypass backup encryption. |
