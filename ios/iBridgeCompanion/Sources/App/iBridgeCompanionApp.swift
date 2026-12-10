import SwiftUI
import Photos
import CryptoKit
import UIKit
import UniformTypeIdentifiers

final class IOSDeviceCatalogDataSource: IBPCatalogDataSource, @unchecked Sendable {
    private let photos: PhotoLibraryProvider

    init(photos: PhotoLibraryProvider) {
        self.photos = photos
    }

    func deviceInfo(deviceId: String) -> [String: AnyCodableValue] {
        [
            "device_id": .string(deviceId),
            "device_name": .string(UIDevice.current.name),
            "model_name": .string(UIDevice.current.model),
            "os_version": .string(UIDevice.current.systemVersion),
            "capabilities": .object([
                "supports_wifi_transfer": .bool(true),
                "photos_authorized": .bool(photos.authorizationStatus == .authorized || photos.authorizationStatus == .limited),
                "documents_picker_available": .bool(true)
            ])
        ]
    }

    func categories() -> [[String: AnyCodableValue]] {
        let all = photos.fetchItems()
        let photoItems = all.filter { $0.category == "Photos" }
        let videoItems = all.filter { $0.category == "Videos" }
        let screenshotItems = all.filter { $0.category == "Screenshots" }
        let recordingItems = all.filter { $0.category == "ScreenRecordings" }
        let localFiles = PimAndFilesProvider.enumerateAccessibleFiles()

        var list: [[String: AnyCodableValue]] = [
            [
                "category": .string("photos"),
                "display_name": .string("Photos"),
                "item_count": .int(Int64(photoItems.count)),
                "total_size_bytes": .int(photoItems.reduce(0) { $0 + $1.sizeBytes }),
                "estimated_transfer_bytes": .int(photoItems.reduce(0) { $0 + $1.sizeBytes }),
                "supported_transfer_method": .string("PhotoKit over TLS 1.3"),
                "support_level": .string("supported")
            ],
            [
                "category": .string("videos"),
                "display_name": .string("Videos"),
                "item_count": .int(Int64(videoItems.count)),
                "total_size_bytes": .int(videoItems.reduce(0) { $0 + $1.sizeBytes }),
                "estimated_transfer_bytes": .int(videoItems.reduce(0) { $0 + $1.sizeBytes }),
                "supported_transfer_method": .string("PhotoKit over TLS 1.3"),
                "support_level": .string("supported")
            ],
            [
                "category": .string("screenshots"),
                "display_name": .string("Screenshots"),
                "item_count": .int(Int64(screenshotItems.count)),
                "total_size_bytes": .int(screenshotItems.reduce(0) { $0 + $1.sizeBytes }),
                "estimated_transfer_bytes": .int(screenshotItems.reduce(0) { $0 + $1.sizeBytes }),
                "supported_transfer_method": .string("PhotoKit over TLS 1.3"),
                "support_level": .string("supported")
            ],
            [
                "category": .string("screen_recordings"),
                "display_name": .string("Screen Recordings"),
                "item_count": .int(Int64(recordingItems.count)),
                "total_size_bytes": .int(recordingItems.reduce(0) { $0 + $1.sizeBytes }),
                "estimated_transfer_bytes": .int(recordingItems.reduce(0) { $0 + $1.sizeBytes }),
                "supported_transfer_method": .string("PhotoKit over TLS 1.3"),
                "support_level": .string("supported")
            ]
        ]

        let docDefs: [(String, String)] = [
            ("documents", "Documents"),
            ("pdfs", "PDFs"),
            ("audio", "Audio"),
            ("whats_app_media", "WhatsApp Exports"),
            ("contacts", "Contacts"),
            ("calendars", "Calendars")
        ]
        for (catKey, title) in docDefs {
            let group = localFiles.filter { $0.category == catKey }
            if !group.isEmpty {
                list.append([
                    "category": .string(catKey),
                    "display_name": .string(title),
                    "item_count": .int(Int64(group.count)),
                    "total_size_bytes": .int(group.reduce(0) { $0 + $1.sizeBytes }),
                    "estimated_transfer_bytes": .int(group.reduce(0) { $0 + $1.sizeBytes }),
                    "supported_transfer_method": .string("Files & PIM over TLS 1.3"),
                    "support_level": .string("supported")
                ])
            }
        }
        return list
    }

    func listItems(category: String, offset: Int, limit: Int) -> (total: Int, items: [RemoteFileItemDTO]) {
        let fmt = ISO8601DateFormatter()
        let lowerCat = category.lowercased()
        let devId = UIDevice.current.identifierForVendor?.uuidString ?? "ios"

        if ["documents", "pdfs", "audio", "whats_app_media", "contacts", "calendars"].contains(lowerCat) {
            let filtered = PimAndFilesProvider.enumerateAccessibleFiles().filter { $0.category == lowerCat }
            let dtos = filtered.dropFirst(offset).prefix(limit).map { f in
                RemoteFileItemDTO(
                    item_id: f.id,
                    device_id: devId,
                    category: lowerCat,
                    file_name: f.fileName,
                    relative_path: f.relativePath,
                    source_app: f.sourceApp,
                    mime_type: f.mimeType,
                    size_bytes: f.sizeBytes,
                    created_utc: fmt.string(from: f.createdUtc),
                    modified_utc: fmt.string(from: f.modifiedUtc),
                    sha256: nil,
                    width: nil,
                    height: nil,
                    duration_seconds: nil
                )
            }
            return (filtered.count, Array(dtos))
        }

        let target: String
        switch lowerCat {
        case "videos": target = "Videos"
        case "screenshots": target = "Screenshots"
        case "screen_recordings": target = "ScreenRecordings"
        default: target = "Photos"
        }
        let filtered = photos.fetchItems().filter { $0.category == target }
        let dtos = filtered.dropFirst(offset).prefix(limit).map { item in
            RemoteFileItemDTO(
                item_id: item.id,
                device_id: devId,
                category: category,
                file_name: item.fileName,
                relative_path: item.fileName,
                source_app: "Photos",
                mime_type: item.mimeType,
                size_bytes: item.sizeBytes,
                created_utc: fmt.string(from: item.createdUtc),
                modified_utc: fmt.string(from: item.modifiedUtc),
                sha256: nil,
                width: item.width,
                height: item.height,
                duration_seconds: item.durationSeconds
            )
        }
        return (filtered.count, Array(dtos))
    }

    func streamItemChunks(itemId: String, chunkSize: Int, onChunk: @escaping (Data) async throws -> Void) async throws {
        if itemId.hasPrefix("file:") {
            let rel = String(itemId.dropFirst(5))
            let url = PimAndFilesProvider.appDocumentsDirectory().appendingPathComponent(rel)
            let handle = try FileHandle(forReadingFrom: url)
            defer { try? handle.close() }
            while true {
                let data = try handle.read(upToCount: chunkSize) ?? Data()
                if data.isEmpty { break }
                try await onChunk(data)
            }
            return
        }
        try await photos.streamOriginalAsset(localIdentifier: itemId, chunkSize: chunkSize, onChunk: onChunk)
    }

    func computeItemSha256(itemId: String) async throws -> String {
        var hasher = SHA256()
        try await streamItemChunks(itemId: itemId, chunkSize: 1024 * 1024) { data in
            hasher.update(data: data)
        }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }
}

@main
struct iBridgeCompanionApp: App {
    @StateObject private var photos = PhotoLibraryProvider()
    @StateObject private var advertiser = BonjourServiceAdvertiser()

    var body: some Scene {
        WindowGroup {
            CompanionDashboardView(photos: photos, advertiser: advertiser)
        }
    }
}

final class ThreadSafePinStore: @unchecked Sendable {
    private let lock = NSLock()
    private var pin: String

    init(initialPin: String) {
        self.pin = initialPin
    }

    func getPin() -> String {
        lock.lock()
        defer { lock.unlock() }
        return pin
    }

    func setPin(_ newPin: String) {
        lock.lock()
        defer { lock.unlock() }
        pin = newPin
    }
}

struct CompanionDashboardView: View {
    @ObservedObject var photos: PhotoLibraryProvider
    @ObservedObject var advertiser: BonjourServiceAdvertiser
    @State private var activePin: String = PairingCryptoSwift.generateSixDigitPin()
    @State private var pinStore: ThreadSafePinStore?
    @State private var photoCount: Int = 0
    @State private var stagedFilesCount: Int = 0
    @State private var showFileImporter: Bool = false
    @State private var sourceStatusText: String = ""
    @State private var server: IBPServer?

    var body: some View {
        NavigationStack {
            List {
                Section("Local Pairing") {
                    HStack {
                        Label("Wi-Fi Discovery", systemImage: advertiser.isAdvertising ? "wifi" : "wifi.slash")
                        Spacer()
                        Text(advertiser.isAdvertising ? "Listening on \(advertiser.listeningPort)" : "Starting...")
                            .foregroundStyle(.secondary)
                    }

                    VStack(alignment: .leading, spacing: 6) {
                        Text("One-Time Pairing PIN")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        HStack {
                            Text(activePin)
                                .font(.system(size: 32, weight: .bold, design: .monospaced))
                            Spacer()
                            Button("Rotate") {
                                let nextPin = PairingCryptoSwift.generateSixDigitPin()
                                activePin = nextPin
                                pinStore?.setPin(nextPin)
                            }
                            .buttonStyle(.bordered)
                        }
                    }
                    .padding(.vertical, 4)
                }

                Section("Authorized Data Sources") {
                    HStack {
                        Label("Photos & Videos", systemImage: "photo.on.rectangle.angled")
                        Spacer()
                        if photos.authorizationStatus == .authorized || photos.authorizationStatus == .limited {
                            Text("\(photoCount) items")
                                .foregroundStyle(.secondary)
                        } else {
                            Button("Authorize") {
                                Task {
                                    let status = await photos.requestAccess()
                                    if status == .authorized || status == .limited {
                                        let count = await Task.detached(priority: .userInitiated) {
                                            photos.fetchItems().count
                                        }.value
                                        photoCount = count
                                    }
                                }
                            }
                            .buttonStyle(.borderedProminent)
                        }
                    }

                    HStack {
                        Label("Files & WhatsApp ZIPs", systemImage: "folder")
                        Spacer()
                        if stagedFilesCount > 0 {
                            Text("\(stagedFilesCount) ready")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        Button("Pick Files") {
                            showFileImporter = true
                        }
                        .buttonStyle(.bordered)
                    }

                    HStack {
                        Label("Contacts (.vcf)", systemImage: "person.crop.circle")
                        Spacer()
                        Button("Export") {
                            Task {
                                do {
                                    let vcf = try await PimAndFilesProvider.exportContactsAsVCard()
                                    _ = try PimAndFilesProvider.saveExportedFile(data: vcf, fileName: "Contacts.vcf", subfolder: "Exports")
                                    stagedFilesCount = PimAndFilesProvider.enumerateAccessibleFiles().count
                                    sourceStatusText = "Exported Contacts.vcf — click Scan / Connect in Windows."
                                } catch {
                                    sourceStatusText = error.localizedDescription
                                }
                            }
                        }
                        .buttonStyle(.bordered)
                    }

                    HStack {
                        Label("Calendars (.ics)", systemImage: "calendar")
                        Spacer()
                        Button("Export") {
                            Task {
                                do {
                                    let ics = try await PimAndFilesProvider.exportCalendarsAsICalendar()
                                    _ = try PimAndFilesProvider.saveExportedFile(data: ics, fileName: "Calendars.ics", subfolder: "Exports")
                                    stagedFilesCount = PimAndFilesProvider.enumerateAccessibleFiles().count
                                    sourceStatusText = "Exported Calendars.ics — click Scan / Connect in Windows."
                                } catch {
                                    sourceStatusText = error.localizedDescription
                                }
                            }
                        }
                        .buttonStyle(.bordered)
                    }

                    if !sourceStatusText.isEmpty {
                        Text(sourceStatusText)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }

                Section("iOS Sandbox Notice") {
                    Text("iBridge only accesses photos, files, contacts, calendars, and WhatsApp exports that you explicitly authorize. Private WhatsApp and iMessage databases remain protected by iOS.")
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                }
            }
            .navigationTitle("iBridge Companion")
            .fileImporter(isPresented: $showFileImporter, allowedContentTypes: [.item], allowsMultipleSelection: true) { result in
                if case let .success(urls) = result {
                    var added = 0
                    for url in urls {
                        if (try? PimAndFilesProvider.importSecurityScopedFile(from: url)) != nil {
                            added += 1
                        }
                    }
                    stagedFilesCount = PimAndFilesProvider.enumerateAccessibleFiles().count
                    sourceStatusText = "Added \(added) file(s) — click Connect / Scan in Windows to transfer."
                }
            }
            .onAppear {
                UIApplication.shared.isIdleTimerDisabled = true
                stagedFilesCount = PimAndFilesProvider.enumerateAccessibleFiles().count
                if photos.authorizationStatus == .authorized || photos.authorizationStatus == .limited {
                    Task {
                        let count = await Task.detached(priority: .userInitiated) {
                            photos.fetchItems().count
                        }.value
                        photoCount = count
                    }
                }
                startServerIfNeeded()
            }
            .onDisappear {
                UIApplication.shared.isIdleTimerDisabled = false
            }
        }
    }

    private func startServerIfNeeded() {
        guard server == nil else { return }
        let store = pinStore ?? ThreadSafePinStore(initialPin: activePin)
        self.pinStore = store
        let ds = IOSDeviceCatalogDataSource(photos: photos)
        let srv = IBPServer(dataSource: ds) { store.getPin() }
        self.server = srv
        try? advertiser.start(
            deviceId: srv.currentDeviceId,
            certFingerprintPrefix: srv.fingerprintPrefix,
            tlsParameters: srv.makeTlsParameters()
        ) { conn in
            srv.handleConnection(conn)
        }
    }
}
