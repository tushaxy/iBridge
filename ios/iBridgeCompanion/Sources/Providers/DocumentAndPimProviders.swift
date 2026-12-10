import Foundation
import Contacts
import EventKit

public enum PimAndFilesProvider {
    public static let appGroupIdentifier = "group.com.ibridge.companion"

    public static func appDocumentsDirectory() -> URL {
        FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
    }

    public static func sharedWhatsAppIntakeDirectory() -> URL? {
        FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroupIdentifier)?
            .appendingPathComponent("WhatsAppExports", isDirectory: true)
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
