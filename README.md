# iBridge — Universal iOS-to-Windows Transfer, Compression & Backup Platform

**iBridge** is a local-first, TLS-encrypted iOS-to-Windows data transfer, intelligent media compression, WhatsApp export organizer, and backup management platform.

## Key Capabilities
- **Wireless & Wired Connectivity**: Local Wi-Fi discovery via Bonjour/mDNS (`_ibridge._tcp.local`) with 6-digit PIN TLS 1.3 mutual-pinned pairing, plus USB detection & companion tunneling via Apple Mobile Device Service (`usbmuxd`).
- **Legitimate iOS Data Access**: Respects iOS application sandboxing via `PhotoKit`, `UIDocumentPickerViewController`, `Contacts`, `EventKit`, Share Extension, and unencrypted Apple Backup inspection.
- **Resumable Chunked Transfer Engine**: Multiplexed `IBP/1` framing, `.part` atomic writes, SQLite chunk checkpoints, SHA-256 verification, and measured real-time throughput/ETA.
- **Intelligent Compression**: Original (bit-exact), Lossless (Zstandard/ZIP), and Smart Compression (80%–100% quality slider for JPEG/PNG/WebP/HEIC & H.264/HEVC) with real sample-based pre-transfer estimates. Always retains untouched originals on iPhone.
- **Organized Windows Destination**: Customizable `Documents/iBridge/` hierarchy with duplicate detection (`Skip`, `Keep Both`, `Rename`, `Replace`).

## Prerequisites
- **Windows**: Windows 10 (19041+) or Windows 11, [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Optional: Apple Devices / iTunes (for USB `Apple Mobile Device Service`) and FFmpeg on `PATH` (for hardware/software H.264/HEVC video smart compression; Windows Media Foundation fallback included).
- **iOS**: Xcode 15+ on macOS targeting iOS 16.0+.

## Building & Testing (Windows)
```powershell
cd windows
dotnet restore iBridge.slnx
dotnet build iBridge.slnx -c Release
dotnet test iBridge.slnx -c Release
```

## Documentation
- [System Architecture](ARCHITECTURE.md)
- [Development Status](DEVELOPMENT_STATUS.md)
- [IBP/1 Transfer Protocol](docs/PROTOCOL.md)
- [Security & Privacy Model](docs/SECURITY.md)
- [Device Pairing & Connectivity Guide](docs/PAIRING_GUIDE.md)
- [Release Packaging & Build Guide](docs/RELEASE_GUIDE.md)
