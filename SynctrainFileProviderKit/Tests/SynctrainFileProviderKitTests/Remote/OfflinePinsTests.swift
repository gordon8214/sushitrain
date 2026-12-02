// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
import Foundation
import Testing

@testable import SynctrainFileProviderKit

@Suite struct OfflinePinsTests {
	@Test func upgradePublishesOfflineActionMetadataForExistingItemsOnce() throws {
		let store = try makeRemoteStore()
		try store.snapshot([remoteRoot, remoteDirectory("itm_notes", "Notes"), remoteFile("itm_file", "Other.txt")])
		let folder = try #require(try store.item(folderID: "docs", path: "Notes"))
		let existingAnchor = try store.currentAnchor()

		#expect(try store.refreshOfflineActionMetadata())
		let changes = try store.changes(since: existingAnchor, limit: 10)
		#expect(Set(changes.updated.map(\.path)) == ["", "Notes", "Other.txt"])
		#expect(changes.deleted.isEmpty)
		let refreshed = try #require(changes.updated.first { $0.id == folder.id })
		#expect(refreshed.fileProviderIdentifier == folder.fileProviderIdentifier)
		#expect(refreshed.contentRevision == folder.contentRevision)
		#expect(refreshed.metadataRevision == folder.metadataRevision + 1)
		#expect(try !store.refreshOfflineActionMetadata())
		#expect(try store.currentAnchor() == changes.anchor)
	}

	@Test func folderPinsPublishDescendantsAndQueueNewVersions() throws {
		let store = try makeRemoteStore()
		try store.snapshot([
			remoteRoot, remoteDirectory("itm_parent", "Notes"),
			remoteDirectory("itm_nested", "Notes/2026", parent: "itm_parent"),
			remoteFile("itm_file", "Notes/2026/today.txt", parent: "itm_nested"),
			remoteFile("itm_other", "Notes-other.txt"),
		])
		let folder = try #require(try store.item(folderID: "docs", path: "Notes"))
		let file = try #require(try store.item(folderID: "docs", path: "Notes/2026/today.txt"))
		let other = try #require(try store.item(folderID: "docs", path: "Notes-other.txt"))
		let anchor = try store.currentAnchor()
		try store.setOfflinePins(true, itemIDs: [folder.id])
		let paths = ["Notes", "Notes/2026", "Notes/2026/today.txt"]
		#expect(try store.offlinePins(of: [folder.id, file.id, other.id]) == [folder.id: .explicit, file.id: .inherited])
		#expect(try Set(store.changes(since: anchor, limit: 10).updated.map(\.path)) == Set(paths))
		#expect(try store.offlinePinRoots(after: 0, limit: 10) == [folder.id])

		let published = try store.currentAnchor()
		let firstPage = try store.offlineDownloads(rootID: folder.id, after: nil, through: published, limit: 2)
		let rest = try store.offlineDownloads(rootID: folder.id, after: firstPage.last?.path, through: published, limit: 2)
		#expect((firstPage + rest).map(\.path) == paths)
		for item in firstPage + rest {
			try store.recordOfflineDownloadRequest(item, through: published)
		}
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: published, limit: 10).isEmpty)

		let replica = try store.offlineDownloads(
			rootID: folder.id, after: nil, through: published, limit: 10, includingRequestedSince: 0)
		#expect(replica.map(\.path) == paths)

		try store.changes([
			remoteFile("itm_file", "Notes/2026/today.txt", parent: "itm_nested", rev: "new", content: "xyz"),
			remoteFile("itm_new", "Notes/2026/tomorrow.txt", parent: "itm_nested"),
		])
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: published, limit: 10).isEmpty)
		let updated = try store.currentAnchor()
		let newDownloads = try store.offlineDownloads(rootID: folder.id, after: nil, through: updated, limit: 10)
		#expect(newDownloads.map(\.path) == ["Notes/2026/today.txt", "Notes/2026/tomorrow.txt"])
		let changedReplica = try store.offlineDownloads(
			rootID: folder.id, after: nil, through: updated, limit: 10, includingRequestedSince: published.sequence)
		#expect(changedReplica == newDownloads)
		try store.recordOfflineDownloadRequest(file, through: published)
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: updated, limit: 10) == newDownloads)
		try store.reset()
		for item in newDownloads {
			try store.recordOfflineDownloadRequest(item, through: updated)
		}
		let rebuilt = try store.currentAnchor()
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: rebuilt, limit: 10).count == 4)
	}

	@Test func upgradeRequeuesAcknowledgedDownloadsOnceWithoutRemovingPins() throws {
		let store = try makeRemoteStore()
		try store.snapshot([
			remoteRoot, remoteDirectory("itm_notes", "Notes"),
			remoteFile("itm_file", "Notes/One.txt", parent: "itm_notes"),
		])
		let folder = try #require(try store.item(folderID: "docs", path: "Notes"))
		try store.setOfflinePins(true, itemIDs: [folder.id])
		let anchor = try store.currentAnchor()
		let requests = try store.offlineDownloads(rootID: folder.id, after: nil, through: anchor, limit: 10)
		#expect(requests.count == 2)
		for item in requests { try store.recordOfflineDownloadRequest(item, through: anchor) }
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: anchor, limit: 10).isEmpty)

		try store.retryUnverifiedOfflineDownloads()
		#expect(try store.offlinePins(of: [folder.id]) == [folder.id: .explicit])
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: anchor, limit: 10) == requests)
		for item in requests { try store.recordOfflineDownloadRequest(item, through: anchor) }
		try store.retryUnverifiedOfflineDownloads()
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: anchor, limit: 10).isEmpty)
	}

	@Test func pinsFollowMovesAndKeepSharedCachedContentUntilReleased() throws {
		let store = try makeRemoteStore()
		try store.snapshot([
			remoteRoot, remoteDirectory("itm_folder", "Notes"), remoteFile("itm_outside", "Copy.txt"),
			remoteFile("itm_inside", "Notes/Original.txt", parent: "itm_folder"),
		])
		let folder = try #require(try store.item(folderID: "docs", path: "Notes"))
		let outside = try #require(try store.item(folderID: "docs", path: "Copy.txt"))
		let inside = try #require(try store.item(folderID: "docs", path: "Notes/Original.txt"))
		let contentID = try #require(inside.blocksHash)
		let storage = RemoteStorage(baseURL: try makeTemporaryDirectory())
		try storage.createDirectories()
		let url = try #require(storage.cachedContentURL(ContentIdentity(contentID)))
		try Data("abc".utf8).write(to: url)

		try store.setOfflinePins(true, itemIDs: [inside.id, folder.id])
		try store.changes([remoteFile("itm_inside", "Moved.txt")])
		#expect(try store.offlinePins(of: [inside.id, outside.id]) == [inside.id: .explicit])
		#expect(try !store.removeUnpinnedContent(at: url))
		try store.setOfflinePins(false, itemIDs: [inside.id])
		try store.changes([remoteFile("itm_inside", "Notes/Back.txt", parent: "itm_folder")])
		storage.trimContent(toBytes: 0, protectingPinsIn: store)
		#expect(FileManager.default.fileExists(atPath: url.path))
		#expect(try store.offlinePins(of: [inside.id]) == [inside.id: .inherited])

		try store.setOfflinePins(false, itemIDs: [folder.id])
		let released = try store.currentAnchor()
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: released, limit: 10).isEmpty)
		storage.trimContent(toBytes: 0, protectingPinsIn: store)
		#expect(!FileManager.default.fileExists(atPath: url.path))
	}

	@Test func movingDirectoryAcrossPinBoundaryPublishesDescendants() throws {
		let store = try makeRemoteStore()
		try store.snapshot([
			remoteRoot, remoteDirectory("itm_notes", "Notes"),
			remoteDirectory("itm_sub", "Notes/Sub", parent: "itm_notes"),
			remoteFile("itm_file", "Notes/Sub/File.txt", parent: "itm_sub"),
		])
		let folder = try #require(try store.item(folderID: "docs", path: "Notes"))
		let sub = try #require(try store.item(folderID: "docs", path: "Notes/Sub"))
		let file = try #require(try store.item(folderID: "docs", path: "Notes/Sub/File.txt"))
		try store.setOfflinePins(true, itemIDs: [folder.id])
		let pinned = try store.currentAnchor()
		let downloads = try store.offlineDownloads(rootID: folder.id, after: nil, through: pinned, limit: 10)
		let requestedFile = try #require(downloads.first { $0.id == file.id })
		for item in downloads { try store.recordOfflineDownloadRequest(item, through: pinned) }

		try store.changes([remoteDirectory("itm_sub", "Sub")])
		#expect(try store.offlinePins(of: [file.id]).isEmpty)
		#expect(try !store.isCurrentOfflineDownload(requestedFile, through: pinned))
		#expect(try store.changes(since: pinned, limit: 10).updated.contains { $0.path == "Sub/File.txt" })

		let movedOut = try store.currentAnchor()
		_ = try store.recordRemoteMove(itemID: sub.id, toParentItemID: folder.id, name: "Sub")
		let movedIn = try store.currentAnchor()
		#expect(try store.offlinePins(of: [file.id]) == [file.id: .inherited])
		#expect(try store.changes(since: movedOut, limit: 10).updated.contains { $0.path == "Notes/Sub/File.txt" })
		#expect(try store.offlineDownloads(rootID: folder.id, after: nil, through: movedIn, limit: 10).map(\.id) == [file.id])
	}

	@Test func unreadableFolderCannotBePinnedAndCanBeReleased() throws {
		let store = try makeRemoteStore()
		try store.snapshot([remoteRoot, remoteFile("itm_file", "File.txt")])
		let file = try #require(try store.item(folderID: "docs", path: "File.txt"))
		try store.setOfflinePins(true, itemIDs: [file.id])
		let published = try store.currentAnchor()
		let request = try #require(
			try store.offlineDownloads(rootID: file.id, after: nil, through: published, limit: 1).first)
		try store.updateRemotePermissions(RemotePermissions(read: false, write: false), folderID: "docs")
		#expect(throws: IndexError.notAllowed("The gateway folder is unavailable.")) {
			try store.setOfflinePins(true, itemIDs: [file.id])
		}
		#expect(try !store.isCurrentOfflineDownload(request, through: published))
		try store.setOfflinePins(false, itemIDs: [file.id])
		#expect(try store.offlinePins(of: [file.id]).isEmpty)
	}
}
