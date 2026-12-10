import Foundation
import Combine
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

    public func fetchItems(limit: Int = 0) -> [PhotoCatalogItem] {
        guard authorizationStatus == .authorized || authorizationStatus == .limited else {
            return []
        }

        let options = PHFetchOptions()
        options.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: false)]
        if limit > 0 {
            options.fetchLimit = limit
        }

        let assets = PHAsset.fetchAssets(with: options)
        var items: [PhotoCatalogItem] = []
        items.reserveCapacity(assets.count)

        assets.enumerateObjects { asset, _, _ in
            let resources = PHAssetResource.assetResources(for: asset)
            guard let primary = resources.first else { return }

            let size: Int64
            if primary.responds(to: NSSelectorFromString("fileSize")),
               let num = primary.value(forKey: "fileSize") as? NSNumber {
                size = num.int64Value
            } else {
                size = 0
            }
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
            final class ChunkAccumulator: @unchecked Sendable {
                private let lock = NSLock()
                private var data = Data()

                func appendAndTakeChunks(_ chunk: Data, chunkSize: Int) -> [Data] {
                    lock.lock()
                    defer { lock.unlock() }
                    data.append(chunk)
                    var out: [Data] = []
                    while data.count >= chunkSize {
                        let slice = Data(data.prefix(chunkSize))
                        data.removeFirst(chunkSize)
                        out.append(slice)
                    }
                    return out
                }

                func drainRemainder() -> Data {
                    lock.lock()
                    defer { lock.unlock() }
                    let tail = data
                    data.removeAll(keepingCapacity: false)
                    return tail
                }
            }

            let accumulator = ChunkAccumulator()
            PHAssetResourceManager.default().requestData(for: resource, options: reqOptions, dataReceivedHandler: { chunk in
                let slices = accumulator.appendAndTakeChunks(chunk, chunkSize: chunkSize)
                for slice in slices {
                    let sem = DispatchSemaphore(value: 0)
                    Task {
                        try? await onChunk(slice)
                        sem.signal()
                    }
                    sem.wait()
                }
            }, completionHandler: { error in
                if let error {
                    cont.resume(throwing: error)
                    return
                }
                let tail = accumulator.drainRemainder()
                if !tail.isEmpty {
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
