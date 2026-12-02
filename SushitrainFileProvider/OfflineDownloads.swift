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
				do {
					try await manager.requestDownloadForItem(withIdentifier: NSFileProviderItemIdentifier(item: item))
				}
				catch {
					log.debug("Could not schedule offline download of \(item.id): \(error.localizedDescription)")
					continue
				}
				try Task.checkCancellation()
				try context.store.recordOfflineDownloadRequest(item, through: anchor)
			}
			after = last.path
		}
	}
}
