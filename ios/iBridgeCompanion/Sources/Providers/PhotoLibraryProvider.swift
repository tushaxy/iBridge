import Foundation
import Photos
import UIKit

public struct PhotoCatalogItem: Identifiable, Sendable {
    public let id: String
    public let category: String
    public let fileName: String
    public let mimeType: String
    public let sizeBytes: Int64
    public let createdUtc: Date
    public let modifiedUtc: Date
    public let width: Int
    public let height: Int
    public let durationSeconds: Double?
}

public final class PhotoLibraryProvider: ObservableObject {
    @Published public private(set) var authorizationStatus: PHAuthorizationStatus = PHPhotoLibrary.authorizationStatus(for: .readWrite)

    public init() {}

    public func requestAccess() async -> PHAuthorizationStatus {
        let status = await PHPhotoLibrary.requestAuthorization(for: .readWrite)
        await MainActor.run { self.authorizationStatus = status }
        return status
    }

    public func fetchItems(limit: Int = 500) -> [PhotoCatalogItem] {
        guard authorizationStatus == .authorized || authorizationStatus == .limited else {
            return []
        }

        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        options.fetchLimit = limit

        let assets = PHAsset.fetchAssets(with: options)
        var items: [PhotoCatalogItem] = []
        items.reserveCapacity(assets.count)

        assets.enumerateObjects { asset, _, _ in
            let resources = PHAssetResource.assetResources(for: asset)
            guard let primary = resources.first else { return }

            let size = (primary.value(forKey: "fileSize") as? NSNumber)?.int64Value ?? 0
            let category: String
            if asset.mediaType == .video {
                category = asset.mediaSubtypes.contains(.videoScreenRecording) ? "ScreenRecordings" : "Videos"
            } else {
                category = asset.mediaSubtypes.contains(.photoScreenshot) ? "Screenshots" : "Photos"
            }

            items.append(PhotoCatalogItem(
                id: asset.localIdentifier,
                category: category,
                fileName: primary.originalFilename,
                mimeType: primary.uniformTypeIdentifier,
                sizeBytes: size,
                createdUtc: asset.creationDate ?? Date(),
                modifiedUtc: asset.modificationDate ?? asset.creationDate ?? Date(),
                width: asset.pixelWidth,
                height: asset.pixelHeight,
                durationSeconds: asset.mediaType == .video ? asset.duration : nil
            ))
        }

        return items
    }

    /// Streams unmodified original bytes of a PHAsset without altering the source asset on iPhone.
    public func streamOriginalAsset(
        localIdentifier: String,
        chunkSize: Int = 1024 * 1024,
        onChunk: @escaping (Data) async throws -> Void
    ) async throws {
        let fetched = PHAsset.fetchAssets(withLocalIdentifiers: [localIdentifier], options: nil)
        guard let asset = fetched.firstObject,
              let resource = PHAssetResource.assetResources(for: asset).first else {
            throw NSError(domain: "iBridge.PhotoKit", code: 404, userInfo: [NSLocalizedDescriptionKey: "Asset not found"])
        }

        let reqOptions = PHAssetResourceRequestOptions()
        reqOptions.isNetworkAccessAllowed = true

        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            var pendingBuffer = Data()
            PHAssetResourceManager.default().requestData(for: resource, options: reqOptions, dataReceivedHandler: { chunk in
                pendingBuffer.append(chunk)
                while pendingBuffer.count >= chunkSize {
                    let slice = pendingBuffer.prefix(chunkSize)
                    pendingBuffer.removeFirst(chunkSize)
                    let sem = DispatchSemaphore(value: 0)
                    Task {
                        try? await onChunk(Data(slice))
                        sem.signal()
                    }
                    sem.wait()
                }
            }, completionHandler: { error in
                if let error {
                    cont.resume(throwing: error)
                    return
                }
                if !pendingBuffer.isEmpty {
                    let tail = pendingBuffer
                    Task {
                        do {
                            try await onChunk(tail)
                            cont.resume()
                        } catch {
                            cont.resume(throwing: error)
                        }
                    }
                } else {
                    cont.resume()
                }
            })
        }
    }
}
