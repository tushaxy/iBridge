import UIKit
import UniformTypeIdentifiers

public final class ShareViewController: UIViewController {
    private let appGroupId = "group.com.ibridge.companion"

    public override func viewDidAppear(_ animated: Bool) {
        super.viewDidAppear(animated)
        handleSharedItems()
    }

    private func handleSharedItems() {
        guard let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: appGroupId) else {
            extensionContext?.completeRequest(returningItems: nil)
            return
        }

        let intakeDir = container.appendingPathComponent("WhatsAppExports", isDirectory: true)
        try? FileManager.default.createDirectory(at: intakeDir, withIntermediateDirectories: true)

        let items = extensionContext?.inputItems as? [NSExtensionItem] ?? []
        let group = DispatchGroup()

        for item in items {
            for provider in item.attachments ?? [] {
                if provider.hasItemConformingToTypeIdentifier(UTType.item.identifier) {
                    group.enter()
                    provider.loadFileRepresentation(forTypeIdentifier: UTType.item.identifier) { url, _ in
                        defer { group.leave() }
                        guard let url else { return }
                        let safeName = url.lastPathComponent.replacingOccurrences(of: "/", with: "_")
                        let dest = intakeDir.appendingPathComponent(safeName)
                        try? FileManager.default.removeItem(at: dest)
                        try? FileManager.default.copyItem(at: url, to: dest)
                    }
                }
            }
        }

        group.notify(queue: .main) { [weak self] in
            self?.extensionContext?.completeRequest(returningItems: nil)
        }
    }
}
