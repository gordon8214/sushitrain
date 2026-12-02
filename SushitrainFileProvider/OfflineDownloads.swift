// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
@preconcurrency import FileProvider
import OSLog
import SynctrainFileProviderKit

extension RemoteProvider {
	func requestOfflineDownloads(through anchor: SyncAnchor, using manager: NSFileProviderManager) async {
		trace("offline: scanning pins through sequence \(anchor.sequence)")
		do {
			var after: Int64 = 0
			while !Task.isCancelled {
				let roots = try context.store.offlinePinRoots(after: after, limit: 100)
				guard let last = roots.last else { return }
				for root in roots {
					try await requestOfflineDownloads(in: root, through: anchor, using: manager)
				}
				after = last
			}
		}
		catch is CancellationError {}
		catch {
			log.error("Could not read offline downloads: \(error.localizedDescription)")
		}
	}

	private func requestOfflineDownloads(in root: Int64, through anchor: SyncAnchor, using manager: NSFileProviderManager)
		async throws
	{
		var after: String?
		while !Task.isCancelled {
			let items = try context.store.offlineDownloads(rootID: root, after: after, through: anchor, limit: 100)
			guard let last = items.last else { return }
			for item in items {
				try Task.checkCancellation()
				guard try context.store.isCurrentOfflineDownload(item, through: anchor) else { continue }
				#if os(iOS)
					guard try await cacheOfflineContents(of: item) else { continue }
					guard try context.store.isCurrentOfflineDownload(item, through: anchor) else { continue }
					try requestIOSMaterialization(of: item, through: anchor, using: manager)
				#else
					do {
						try await manager.requestDownloadForItem(withIdentifier: NSFileProviderItemIdentifier(item: item))
					}
					catch {
						log.debug("Could not schedule offline download of \(item.id): \(error.localizedDescription)")
						continue
					}
					try Task.checkCancellation()
					try context.store.recordOfflineDownloadRequest(item, through: anchor)
				#endif
			}
			after = last.path
		}
	}

	#if os(iOS)
		private func requestIOSMaterialization(
			of item: IndexItem, through anchor: SyncAnchor, using manager: NSFileProviderManager
		) throws(IndexError) {
			let store = context.store
			// Files can defer acknowledgment. A verified file is available offline already, so do not hold up its siblings.
			manager.requestDownloadForItem(withIdentifier: NSFileProviderItemIdentifier(item: item)) { error in
				if let error {
					trace("offline: request for \(item.id) failed: \(error)")
				}
				else if item.kind.isContainer {
					// A directory still needs the system to materialize its namespace.
					do { try store.recordOfflineDownloadRequest(item, through: anchor) }
					catch { log.warning("Could not record offline directory \(item.id): \(error.localizedDescription)") }
				}
			}
			if item.kind == .file {
				try store.recordOfflineDownloadRequest(item, through: anchor)
			}
		}

		/// File Provider can acknowledge a request without starting it. Keep a verified copy independently so a user
		/// can still open the file offline, and then request materialization so Files shows its local state.
		private func cacheOfflineContents(of item: IndexItem) async throws -> Bool {
			guard item.kind == .file, item.size > 0 else { return true }
			guard let binding = try context.remoteBinding(folderID: item.folderID), binding.permissions.read,
				let file = try context.store.remoteItem(itemID: item.id), file.kind == .file, !file.isDeleted,
				file.contentID?.rawValue == item.blocksHash
			else { return false }
			if try cachedCopy(file.contentID) != nil { return true }
			if failedRecently(serviceID: binding.serviceID) { return false }
			do {
				_ = try await download(file, binding: binding, progress: Progress(totalUnitCount: item.size))
				return true
			}
			catch {
				noteFailure(error, serviceID: binding.serviceID)
				log.info("Could not cache pinned item \(item.id): \(error.summary)")
				trace("offline: cache of \(item.id) failed: \(error.summary)")
				return false
			}
		}
	#endif
}
