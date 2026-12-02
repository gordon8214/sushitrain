// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
#if os(macOS)
	@preconcurrency import FileProvider

	extension FileProviderExtension: NSFileProviderCustomAction {
		private static let actionPrefix = (Bundle.main.bundleIdentifier ?? "") + "."

		func performAction(
			identifier actionIdentifier: NSFileProviderExtensionActionIdentifier,
			onItemsWithIdentifiers itemIdentifiers: [NSFileProviderItemIdentifier],
			completionHandler: @escaping ((any Error)?) -> Void
		) -> Progress {
			guard let context, let remote else {
				completionHandler(NSFileProviderError(.serverUnreachable))
				return Progress()
			}
			let keep: Bool
			switch actionIdentifier.rawValue {
			case Self.actionPrefix + "keepDownloaded":
				keep = true
			case Self.actionPrefix + "stopKeepingDownloaded":
				keep = false
			default:
				completionHandler(CocoaError(.featureUnsupported))
				return Progress()
			}

			let completion = Completion(call: completionHandler)
			let progress = Progress(totalUnitCount: 1)
			let task = remote.call {
				do {
					try Task.checkCancellation()
					let itemIDs = try itemIdentifiers.map { identifier in
						guard let id = try identifier.itemID(in: context.store) else {
							throw NSError.fileProviderErrorForNonExistentItem(withIdentifier: identifier)
						}
						return id
					}
					try context.store.setOfflinePins(keep, itemIDs: itemIDs)
					remote.signalWorkingSet()
					progress.completedUnitCount = 1
					completion.call(nil)
				}
				catch is CancellationError {
					completion.call(CocoaError(.userCancelled))
				}
				catch {
					completion.call(Self.reportable(error))
				}
			}
			progress.cancellationHandler = { task.cancel() }
			return progress
		}
	}
#endif
