// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
#if os(iOS)
	@preconcurrency import FileProvider

	/// Reads pinned placeholders through the Files replica. Only clients of the replicated provider
	/// can access these URLs. The provider extension itself serves the verified bytes for each read.
	public enum OfflineReplica {
		public static func materialize(
			root: Int64, store: IndexStore, manager: NSFileProviderManager,
			through anchor: SyncAnchor, since sequence: Int64 = 0
		) async throws {
			var after: String?
			var packageParents: [Int64: Bool] = [:]
			var firstFailure: (any Error)?
			while true {
				let items = try store.offlineDownloads(
					rootID: root, after: after, through: anchor, limit: 32, includingRequestedSince: sequence)
				guard let last = items.last else { break }
				for item in items {
					try Task.checkCancellation()
					// Files fetches a package as one document. Its members have no separate replica URLs.
					if let parent = item.parentID {
						if packageParents[parent] == nil {
							packageParents[parent] = try store.withConnection { connection throws(IndexError) in
								try !IndexStore.enclosingPackages(connection, parents: [parent]).isEmpty
							}
						}
						if packageParents[parent] == true { continue }
					}
					guard try store.isCurrentOfflineDownload(item, through: anchor) else { continue }
					do {
						let identifier = NSFileProviderItemIdentifier(item.fileProviderIdentifier ?? ItemIdentifiers.string(for: item.id))
						let url = try await manager.getUserVisibleURL(for: identifier)
						try materialize(url, isDirectory: item.kind.isContainer)
					}
					catch { if firstFailure == nil { firstFailure = error } }
				}
				after = last.path
			}
			if let firstFailure { throw firstFailure }
		}

		private static func materialize(_ url: URL, isDirectory: Bool) throws {
			guard url.startAccessingSecurityScopedResource() else { throw CocoaError(.fileReadNoPermission) }
			defer { url.stopAccessingSecurityScopedResource() }
			guard try isDataless(url) else { return }

			var coordinationError: NSError?
			var readError: (any Error)?
			NSFileCoordinator().coordinate(readingItemAt: url, options: [], error: &coordinationError) { location in
				do {
					if isDirectory {
						guard let directory = opendir(location.path(percentEncoded: false)) else { throw posixError() }
						defer { closedir(directory) }
						errno = 0
						if readdir(directory) == nil && errno != 0 { throw posixError() }
					}
					else {
						let handle = try FileHandle(forReadingFrom: location)
						defer { try? handle.close() }
						_ = try handle.read(upToCount: 1)
					}
					if try isDataless(location) { throw CocoaError(.fileReadUnknown) }
				}
				catch { readError = error }
			}
			if let error = coordinationError ?? readError { throw error }
		}

		private static func isDataless(_ url: URL) throws -> Bool {
			var info = stat()
			guard lstat(url.path(percentEncoded: false), &info) == 0 else {
				throw posixError()
			}
			return info.st_flags & UInt32(SF_DATALESS) != 0
		}
		private static func posixError() -> POSIXError {
			POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
		}
	}
#endif
