import Foundation
import Contacts
import EventKit
import UniformTypeIdentifiers

public struct LocalFileCatalogItem: Identifiable, Sendable {
    public let id: String
    public let category: String
    public let fileName: String
    public let relativePath: String
    public let sourceApp: String
    public let mimeType: String
    public let sizeBytes: Int64
    public let createdUtc: Date
    public let modifiedUtc: Date
    public let fileURL: URL
}

public enum PimAndFilesProvider {
    public static let appGroupIdentifier = "group.com.ibridge.companion"

    public static func appDocumentsDirectory() -> URL {
        let dir = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    public static func sharedWhatsAppIntakeDirectory() -> URL? {
        FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroupIdentifier)?
            .appendingPathComponent("WhatsAppExports", isDirectory: true)
    }

    public static func importSecurityScopedFile(from sourceURL: URL) throws -> URL {
        let accessed = sourceURL.startAccessingSecurityScopedResource()
        defer {
            if accessed { sourceURL.stopAccessingSecurityScopedResource() }
        }
        let destDir = appDocumentsDirectory().appendingPathComponent("PickedFiles", isDirectory: true)
        try FileManager.default.createDirectory(at: destDir, withIntermediateDirectories: true)
        let safeName = sourceURL.lastPathComponent.replacingOccurrences(of: "/", with: "_")
        let destURL = destDir.appendingPathComponent(safeName)
        if FileManager.default.fileExists(atPath: destURL.path) {
            try FileManager.default.removeItem(at: destURL)
        }
        try FileManager.default.copyItem(at: sourceURL, to: destURL)
        return destURL
    }

    public static func saveExportedFile(data: Data, fileName: String, subfolder: String) throws -> URL {
        let dir = appDocumentsDirectory().appendingPathComponent(subfolder, isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let dest = dir.appendingPathComponent(fileName)
        try data.write(to: dest, options: .atomic)
        return dest
    }

    public static func enumerateAccessibleFiles() -> [LocalFileCatalogItem] {
        let docs = appDocumentsDirectory()
        var results: [LocalFileCatalogItem] = []
        let keys: [URLResourceKey] = [.isRegularFileKey, .fileSizeKey, .creationDateKey, .contentModificationDateKey]
        guard let enumerator = FileManager.default.enumerator(at: docs, includingPropertiesForKeys: keys, options: [.skipsHiddenFiles]) else {
            return []
        }

        for case let fileURL as URL in enumerator {
            guard let vals = try? fileURL.resourceValues(forKeys: Set(keys)),
                  vals.isRegularFile == true else { continue }
            let ext = fileURL.pathExtension.lowercased()
            let relPath = fileURL.path.replacingOccurrences(of: docs.path + "/", with: "")
            let cat: String
            let sourceApp: String
            if ext == "vcf" {
                cat = "contacts"
                sourceApp = "Contacts"
            } else if ext == "ics" {
                cat = "calendars"
                sourceApp = "Calendar"
            } else if ext == "pdf" {
                cat = "pdfs"
                sourceApp = "Files"
            } else if ["mp3", "m4a", "wav", "aac", "flac", "ogg"].contains(ext) {
                cat = "audio"
                sourceApp = "Audio"
            } else if relPath.localizedCaseInsensitiveContains("whatsapp") || fileURL.lastPathComponent.localizedCaseInsensitiveContains("whatsapp") {
                cat = "whats_app_media"
                sourceApp = "WhatsApp"
            } else {
                cat = "documents"
                sourceApp = "Files"
            }

            let mime = UTType(filenameExtension: ext)?.preferredMIMEType ?? "application/octet-stream"
            results.append(LocalFileCatalogItem(
                id: "file:" + relPath,
                category: cat,
                fileName: fileURL.lastPathComponent,
                relativePath: relPath,
                sourceApp: sourceApp,
                mimeType: mime,
                sizeBytes: Int64(vals.fileSize ?? 0),
                createdUtc: vals.creationDate ?? Date(),
                modifiedUtc: vals.contentModificationDate ?? Date(),
                fileURL: fileURL
            ))
        }
        return results
    }

    public static func exportContactsAsVCard() async throws -> Data {
        let store = CNContactStore()
        let granted = try await store.requestAccess(for: .contacts)
        guard granted else {
            throw NSError(domain: "iBridge.Contacts", code: 403, userInfo: [NSLocalizedDescriptionKey: "Contacts access denied"])
        }

        let keys = [CNContactVCardSerialization.descriptorForRequiredKeys()]
        let request = CNContactFetchRequest(keysToFetch: keys)
        var contacts: [CNContact] = []
        try store.enumerateContacts(with: request) { contact, _ in
            contacts.append(contact)
        }
        return try CNContactVCardSerialization.data(with: contacts)
    }

    public static func exportCalendarsAsICalendar() async throws -> Data {
        let store = EKEventStore()
        let granted: Bool
        if #available(iOS 17.0, *) {
            granted = try await store.requestFullAccessToEvents()
        } else {
            granted = try await withCheckedThrowingContinuation { cont in
                store.requestAccess(to: .event) { ok, err in
                    if let err { cont.resume(throwing: err) } else { cont.resume(returning: ok) }
                }
            }
        }
        guard granted else {
            throw NSError(domain: "iBridge.Calendar", code: 403, userInfo: [NSLocalizedDescriptionKey: "Calendar access denied"])
        }

        let start = Calendar.current.date(byAdding: .year, value: -2, to: Date()) ?? Date()
        let end = Calendar.current.date(byAdding: .year, value: 2, to: Date()) ?? Date()
        let predicate = store.predicateForEvents(withStart: start, end: end, calendars: nil)
        let events = store.events(matching: predicate)

        var lines = ["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//iBridge//Companion//EN"]
        let fmt = DateFormatter()
        fmt.locale = Locale(identifier: "en_US_POSIX")
        fmt.timeZone = TimeZone(secondsFromGMT: 0)
        fmt.dateFormat = "yyyyMMdd'T'HHmmss'Z'"

        for ev in events {
            lines.append("BEGIN:VEVENT")
            lines.append("UID:\(ev.eventIdentifier ?? UUID().uuidString)")
            lines.append("SUMMARY:\(ev.title ?? "Untitled")")
            lines.append("DTSTART:\(fmt.string(from: ev.startDate))")
            lines.append("DTEND:\(fmt.string(from: ev.endDate))")
            if let notes = ev.notes, !notes.isEmpty {
                lines.append("DESCRIPTION:\(notes.replacingOccurrences(of: "\n", with: "\\n"))")
            }
            lines.append("END:VEVENT")
        }
        lines.append("END:VCALENDAR")
        return Data(lines.joined(separator: "\r\n").utf8)
    }
}
