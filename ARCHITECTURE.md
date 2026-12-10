# iBridge System Architecture

## 1. Product & Engineering Principles

**iBridge** is a commercial-grade, cross-platform iOS-to-Windows data transfer, intelligent compression, backup, and file management platform.

Core engineering tenets:
1. **Strict iOS Sandbox Compliance**: Never bypass iOS sandboxing, defeat encrypted backups, or claim access to private third-party application databases (e.g., WhatsApp's private SQLite store or iMessage databases). Every data source uses Apple-sanctioned frameworks (`PhotoKit`, `UIDocumentPickerViewController`, `Contacts`, `EventKit`, Share Extension, File Provider / App Documents) or supported Windows Apple Mobile Device services (`MobileDevice.dll` / `usbmuxd`).
2. **Zero Fabrication**: No simulated devices, fake transfer progress, or estimated savings presented as actual savings. Every byte counter, transfer speed, ETA, and compression delta is measured directly from real I/O and codecs.
3. **Source Preservation & Atomic Integrity**: Source data on iPhone is never modified or deleted. All transfers stream into temporary `.part` files, verify SHA-256 checksums, and atomically move into organized destinations only after verification succeeds.
4. **Local-First Security & Privacy**: Transfers occur strictly over the local network (TLS 1.3 with mutual certificate pinning and explicit user-authorized pairing) or local USB (`usbmuxd`). No cloud relay, no telemetry, no plaintext credentials.

---

## 2. High-Level System Topology

```
+-------------------------------------------------------------------+
|                        iOS Companion App                          |
|                    (Swift / SwiftUI / iOS 16+)                    |
|                                                                   |
|  - Discovery: NWListener + Bonjour (_ibridge._tcp.local)          |
|  - Auth & Crypto: CryptoKit (X25519 + HKDF + Ed25519 / TLS 1.3)   |
|  - Data Providers:                                                |
|      * PhotoKit (Photos, Videos, Screenshots, Screen Recordings)  |
|      * UIDocumentPicker / Files / App Sandbox (Docs, PDFs, Zips)  |
|      * Contacts (CNContactStore) & Calendar (EKEventStore)        |
|      * Share Extension (WhatsApp Exported Chats & Media Bundles)  |
|  - Streaming Server: Chunked TLS Binary + HTTP Range Streaming    |
|  - Credentials: iOS Keychain (kSecAttrAccessibleAfterFirstUnlock) |
+---------------------------------+---------------------------------+
                                  |
            Local Wi-Fi (TLS 1.3 + Mutual Cert Pinning)
                  or USB via usbmuxd / Apple Mobile Device
                                  |
+---------------------------------v---------------------------------+
|                     iBridge Windows Application                   |
|                 (C# / .NET 10 / WinUI 3 / MVVM)                   |
|                                                                   |
|  +-----------------------+   +---------------------------------+  |
|  | iBridge.App (WinUI 3) |   | iBridge.Core (Domain & MVVM)    |  |
|  +-----------+-----------+   +----------------+----------------+  |
|              |                                |                   |
|  +-----------v--------------------------------v----------------+  |
|  |                    Service & Engine Layer                   |  |
|  |                                                             |  |
|  |  [iBridge.Discovery]      mDNS/Bonjour + Pairing Manager    |  |
|  |  [iBridge.Protocol]       Wire Framing, TLS, Auth, Manifest |  |
|  |  [iBridge.Transfer]       Chunk Queue, Resume, SHA-256      |  |
|  |  [iBridge.Compression]    Original / Lossless / Smart       |  |
|  |  [iBridge.AppleDevice]    AMDS / USB Detection / Backup     |  |
|  |  [iBridge.Data]           SQLite + Migrations + Repositories|  |
|  +-------------------------------------------------------------+  |
+-------------------------------------------------------------------+
```

---

## 3. Connectivity & Discovery Architecture

### 3.1 Wireless Mode (Local Wi-Fi)
- **Service Advertisement & Discovery**:
  - iOS advertises `_ibridge._tcp` via `NWListener.Service` (Bonjour) on an ephemeral TLS port, publishing TXT records containing `proto=1`, `device_id` (pseudonymous UUID), `model`, `ios_ver`, and `cert_fp_prefix` (first 8 bytes of SHA-256 SPKI fingerprint). Never exposes personal file names or private data in TXT records.
  - Windows discovers peers via native Windows DNS-SD (`dns-sd` / `mDNSResponder` when Bonjour is installed) with a pure-managed UDP multicast (`224.0.0.251:5353`) mDNS browser fallback so discovery works even without Bonjour Print Services.
- **Secure Pairing Protocol**:
  1. Both endpoints generate a long-term P-256 / Ed25519 device identity certificate (stored in Windows DPAPI/Certificate Store and iOS Keychain).
  2. During initial pairing, iOS displays a 6-digit one-time pairing code (valid 120s, rate-limited to 5 attempts).
  3. Windows connects over TLS 1.3 (verifying server cert fingerprint via SPAKE2/HMAC challenge bound to the 6-digit PIN and TLS channel binding `tls-server-end-point`), exchanges signed identity descriptors, and persists the peer's SPKI SHA-256 fingerprint.
  4. Subsequent sessions require **mutual TLS (mTLS) fingerprint pinning** plus a short-lived HMAC-signed session token (`exp` = 30 min idle / 12h max). Unpaired or mismatched-fingerprint peers are rejected before any catalog/file command is processed.

### 3.2 Wired Mode (USB via Apple Mobile Device Service)
- On Windows, Apple's `Apple Mobile Device Service` (`usbmuxd` on `127.0.0.1:27015` / `MobileDevice.dll`) manages USB multiplexing with trusted iPhones.
- **Capabilities over USB**:
  1. **Direct USB Tunnel to Companion App**: Using `usbmuxd` `Connect` packet targeting the companion app's listening port, providing full-speed USB 2/3 transfers without Wi-Fi (still TLS-authenticated!).
  2. **Apple Device Services (`lockdownd`, `com.apple.mobilebackup2`)**: Read device identity, battery/storage info (where authorized after user taps "Trust This Computer"), and trigger/inspect standard Apple device backups—explicitly honoring iTunes backup encryption (never attempting to bypass or crack encrypted backups).
- If Apple Mobile Device Service / Apple Devices driver is not installed or the device is untrusted, iBridge surfaces a clear diagnostic explaining driver installation and the iOS "Trust This Computer" prompt. No USB behavior is ever simulated.

---

## 4. Apple Platform Restrictions & Legitimate Alternatives

| Data Category | iOS Platform Reality | iBridge Legitimate Implementation | Status |
| :--- | :--- | :--- | :--- |
| **Photos, Videos, Screenshots, Screen Recordings** | Requires explicit `PHPhotoLibrary` authorization (`PHAuthorizationStatus.authorized` or `.limited`). | `PhotoKit` asset enumeration (`PHAsset.fetchAssets`), metadata & original resource streaming (`PHAssetResourceManager`), preserving original HEIC/MOV/JPEG bytes and EXIF. | **Fully Supported** |
| **Documents, PDFs, Downloads, Audio, App Files** | Apps are sandboxed; cannot browse arbitrary filesystem paths outside the app container. | `UIDocumentPickerViewController` (multi-file & folder security-scoped access), iBridge Files app folder (`UIFileSharingEnabled`), and iOS Share Extension intake. | **Fully Supported (User-Selected)** |
| **WhatsApp Chats & Media** | WhatsApp's `ChatStorage.sqlite` and media container are strictly isolated in WhatsApp's App Group sandbox. | (1) Guided WhatsApp "Export Chat (Attach Media)" -> Share to iBridge or Save to Files; (2) WhatsApp media saved to Camera Roll; (3) Windows-side extraction of **unencrypted** Apple backups (`Manifest.db`) if user explicitly creates an unencrypted local backup. | **Partially Supported (Export & Unencrypted Backup)** |
| **Contacts & Calendars** | Protected by TCC privacy permissions. | `CNContactStore` (vCard `.vcf` export) and `EKEventStore` (`.ics` iCalendar export) after explicit user consent. | **Fully Supported (Authorized)** |
| **iMessage / Private App Databases** | Strictly inaccessible to third-party iOS apps; encrypted inside Apple backups unless unencrypted backup is used. | Clearly marked unavailable for direct live access; accessible only via user-initiated unencrypted Apple backup inspection where Apple includes them. | **Restricted by iOS** |
| **Full iOS System Restore** | Only Apple `mobilebackup2` / Finder / Apple Devices can perform full system restores. | Differentiated clearly: **iBridge File Backup** (restores accessible photos/docs/contacts) vs **Apple Device Backup** (delegated to Apple backup protocol). | **Clearly Differentiated** |

---

## 5. Transfer Protocol (`IBP/1`)

A framed binary + JSON control protocol carried inside TLS 1.3:
- **Frame Format**:
  - `Magic` (4 bytes): `0x49 0x42 0x52 0x31` (`IBR1`)
  - `Version` (1 byte): `0x01`
  - `FrameType` (1 byte): `ControlRequest (0x01)`, `ControlResponse (0x02)`, `ChunkHeader (0x03)`, `ChunkPayload (0x04)`, `ChunkAck (0x05)`, `Heartbeat (0x06)`, `Error (0x7F)`
  - `Flags` (2 bytes): e.g. `ZstdCompressedPayload`
  - `StreamId` (4 bytes): multiplexed transfer stream ID
  - `PayloadLength` (4 bytes, big-endian uint32, capped at 16 MiB for DoS safety)
  - `Payload` (`N` bytes)
- **Resumable Chunked Transfer**:
  - Default chunk size: 1 MiB (configurable 256 KiB – 4 MiB).
  - Each chunk carries `offset`, `length`, and `chunk_sha256`.
  - Windows writes chunks to `<dest>.ibridge.part` and records verified chunk bitmaps in SQLite (`TransferChunks`) and the `.ibridge.manifest.json` sidecar.
  - On reconnect, Windows sends `RESUME_REQUEST(transfer_id, verified_offset, bitmap)` so iOS resumes only unverified chunks.
  - Finalization verifies full-file `SHA-256` against the iOS-computed source hash before atomic `File.Move(partPath, finalPath)`.

---

## 6. Compression Pipeline Architecture

Executed strictly on **copies** on Windows (or optionally pre-flight on iOS when user selects wire-bandwidth optimization, while always keeping the original untouched on iPhone):
1. **Mode 1: Original Quality** — Zero re-encoding. Bit-exact copy verified with SHA-256. Stored under `Original/`.
2. **Mode 2: Lossless Compression** —
   - Documents, logs, JSON, CSV, TXT, `.vcf`, `.ics`, uncompressed TIFF/BMP/WAV: Zstandard (`Zstd`) or ZIP container compression, SHA-256 verified against restored original bytes.
   - Already-compressed media (HEIC, JPEG, MP4, AAC): Kept byte-identical unless user enables lossless metadata stripping or container wrapping; never falsely reports savings if output >= input.
3. **Mode 3: Smart Compression** —
   - Configurable quality target slider: `100%` (Original), `95%`, `90%`, `85%`, `80%`.
   - **Images**: Windows WIC / `SkiaSharp` / `ImageSharp` / `libjpeg-turbo` / WebP pipeline preserving EXIF orientation, capture timestamps, ICC profile (configurable), and alpha transparency (PNG/WebP). Never downgrades if compressed size >= original size.
   - **Videos**: Windows Media Foundation (`H.264` / `HEVC` hardware-accelerated `TranscodeProfile` / `MediaTranscoder`) or bundled FFmpeg CLI adapter preserving aspect ratio, audio stream, and frame rate unless user requests downscale.
   - **Pre-Transfer Estimation**: Performs a fast representative sample encode on selected media (or statistical codec analysis of headers/bitrates) to produce honest pre-transfer estimates, then replaces with exact measured bytes after completion.
   - Outputs written to `Optimized/` alongside optional preservation of `Original/`.

---

## 7. Project Folder Structure

```
TJ transfers/
|-- ARCHITECTURE.md
|-- DEVELOPMENT_STATUS.md
|-- README.md
|-- docs/
|   |-- PROTOCOL.md
|   |-- SECURITY.md
|   |-- PAIRING_GUIDE.md
|   `-- RELEASE_GUIDE.md
|-- protocol/
|   `-- schema/
|       `-- messages.schema.json
|-- windows/
|   |-- iBridge.sln
|   |-- Directory.Build.props
|   |-- Directory.Packages.props
|   |-- src/
|   |   |-- iBridge.Core/            # Domain models, interfaces, settings, errors, MVVM VMs
|   |   |-- iBridge.Data/            # SQLite connection, migrations, repositories
|   |   |-- iBridge.Protocol/        # IBP/1 binary framing, TLS, pairing crypto, manifests
|   |   |-- iBridge.Discovery/       # mDNS/Bonjour discovery & pairing state machine
|   |   |-- iBridge.AppleDevice/     # AMDS / usbmuxd USB & Apple Backup integration
|   |   |-- iBridge.Compression/     # Original, Lossless (Zstd/Zip), Smart Image & Video
|   |   |-- iBridge.Transfer/        # Resumable queue, chunking, SHA-256, destination organizer
|   |   `-- iBridge.App/             # WinUI 3 + Windows App SDK desktop application
|   `-- tests/
|       `-- iBridge.Tests/           # xUnit unit, protocol, compression, DB, security tests
`-- ios/
    `-- iBridgeCompanion/
        |-- project.yml              # XcodeGen spec for reproducible Xcode project generation
        |-- Package.swift            # SwiftPM library target for core protocol/crypto unit tests
        |-- Sources/
        |   |-- App/                 # SwiftUI entry point & navigation
        |   |-- Core/                # Keychain, Crypto, Pairing, IBP/1 protocol & TLS server
        |   |-- Discovery/           # NWListener Bonjour advertiser
        |   |-- Providers/           # PhotoKit, DocumentPicker, Contacts, Calendar, WhatsApp intake
        |   `-- ShareExtension/      # iOS Share Extension for WhatsApp & Files exports
        |-- Resources/
        |   |-- Info.plist
        |   `-- iBridgeCompanion.entitlements
        `-- Tests/
            `-- iBridgeCoreTests/
```
