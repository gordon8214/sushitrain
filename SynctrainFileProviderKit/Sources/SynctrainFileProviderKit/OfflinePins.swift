// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
import Foundation

public enum OfflinePin: Sendable {
	case none, inherited, explicit
}

extension IndexStore {
	static func createOfflineSchema(_ connection: SQLiteConnection) throws(IndexError) {
		try connection.execute(
			"""
			CREATE TABLE IF NOT EXISTS offline_pins (item_id INTEGER PRIMARY KEY);
			CREATE TABLE IF NOT EXISTS offline_downloads (item_id INTEGER PRIMARY KEY, requested_seq INTEGER NOT NULL);
			CREATE INDEX IF NOT EXISTS items_live_blocks ON items(blocks_hash) WHERE deleted = 0 AND blocks_hash IS NOT NULL;
			""")
	}

	public func setOfflinePins(_ enabled: Bool, itemIDs: [Int64]) throws(IndexError) {
		try write { writer throws(IndexError) in
			for itemID in itemIDs {
				try writer.setOfflinePin(enabled, itemID: itemID)
			}
		}
	}

	/// Publishes the offline action state to existing system replicas once per index.
	public func refreshOfflineActionMetadata() throws(IndexError) -> Bool {
		try write { writer throws(IndexError) in try writer.refreshOfflineActionMetadata() }
	}

	/// A previous version recorded File Provider's acknowledgment before caching the file's bytes. Queue those
	/// versions again when upgrading to verified offline downloads.
	public func retryUnverifiedOfflineDownloads() throws(IndexError) {
		try transaction { connection throws(IndexError) in
			let key = "verified_offline_downloads_v1"
			guard try Self.meta(connection, key) == nil else { return }
			try connection.run("DELETE FROM offline_downloads")
			try Self.setMeta(connection, key, "1")
		}
	}

	/// Pins follow item IDs across moves and changes of name. Children inherit the nearest pinned ancestor.
	public func offlinePins(of itemIDs: [Int64]) throws(IndexError) -> [Int64: OfflinePin] {
		guard !itemIDs.isEmpty else { return [:] }
		return try withConnection { connection throws(IndexError) in
			guard try Self.hasOfflinePins(connection) else { return [:] }
			let placeholders = Array(repeating: "?", count: itemIDs.count).joined(separator: ", ")
			let rows = try connection.query(
				"""
				WITH RECURSIVE ancestors(item_id, id, parent_id) AS (
					SELECT id, id, parent_id FROM items WHERE deleted = 0 AND id IN (\(placeholders))
					UNION ALL
					SELECT a.item_id, i.id, i.parent_id FROM items i JOIN ancestors a ON i.id = a.parent_id WHERE i.deleted = 0
				)
				SELECT a.item_id, MAX(a.item_id = a.id) FROM ancestors a JOIN offline_pins p ON p.item_id = a.id
				GROUP BY a.item_id
				""", itemIDs
			) { ($0.int64(0), $0.bool(1) ? OfflinePin.explicit : .inherited) }
			return Dictionary(uniqueKeysWithValues: rows)
		}
	}

	public func offlinePinRoots(after itemID: Int64, limit: Int) throws(IndexError) -> [Int64] {
		try withConnection { connection throws(IndexError) in
			return try connection.query(
				"""
				SELECT p.item_id FROM offline_pins p JOIN items i ON i.id = p.item_id
				WHERE p.item_id > ? AND i.deleted = 0 ORDER BY p.item_id LIMIT ?
				""", [itemID, limit]
			) { $0.int64(0) }
		}
	}

	/// Lists pinned revisions through the given anchor. The provider skips acknowledged requests. A client inspecting
	/// the replica can instead include every revision changed since its last inspection, including acknowledged ones.
	public func offlineDownloads(
		rootID: Int64, after path: String?, through anchor: SyncAnchor, limit: Int,
		includingRequestedSince sequence: Int64? = nil
	)
		throws(IndexError) -> [IndexItem]
	{
		try withConnection { connection throws(IndexError) in
			try connection.readTransaction { () throws(IndexError) in
				guard try Self.generation(connection) == anchor.generation else { return [] }
				guard
					let root = try connection.queryOne(
						"""
						SELECT folder_id, path, kind FROM items
						JOIN offline_pins p ON p.item_id = id
						JOIN remote_bindings b USING (folder_id)
						WHERE id = ? AND deleted = 0 AND b.can_read = 1
						""", [rootID], { (folder: $0.text(0), path: $0.text(1), kind: ItemKind(rawValue: Int($0.int64(2)))) })
				else { return [] }
				var condition = "path = ?"
				var values: [any SQLBindable] = [root.folder, ItemKind.symlink.rawValue, anchor.sequence, root.path]
				if root.kind?.isContainer == true {
					condition = "path >= ?"
					if !root.path.isEmpty {
						// Include the root and exclude siblings whose names share the same prefix.
						let (lower, upper) = IndexPaths.descendantRange(of: root.path)
						condition = "path >= ? AND path < ? AND (path = ? OR path >= ?)"
						values += [upper, root.path, lower]
					}
				}
				if let path {
					condition += " AND path > ?"
					values.append(path)
				}
				return try connection.query(
					"""
					SELECT \(Self.itemColumns) FROM items
					WHERE folder_id = ? AND deleted = 0 AND pending = 0 AND kind != ? AND changed_seq <= ?
					AND \(condition)
					AND changed_seq > COALESCE(?, (SELECT requested_seq FROM offline_downloads WHERE item_id = items.id), 0)
					ORDER BY path LIMIT ?
					""", values + [sequence, limit], Self.item)
			}
		}
	}

	/// Unpinning or moving out of a pinned directory advances the item's sequence, invalidating a loaded page.
	public func isCurrentOfflineDownload(_ item: IndexItem, through anchor: SyncAnchor) throws(IndexError) -> Bool {
		try withConnection { connection throws(IndexError) in
			try connection.queryOne(
				"SELECT 1 FROM items WHERE \(Self.currentOfflineDownload)", Self.offlineDownloadValues(item, anchor: anchor)
			) { _ in true } == true
		}
	}

	public func recordOfflineDownloadRequest(_ item: IndexItem, through anchor: SyncAnchor) throws(IndexError) {
		try withConnection { connection throws(IndexError) in
			try connection.run(
				"""
				INSERT INTO offline_downloads (item_id, requested_seq)
				SELECT id, changed_seq FROM items WHERE \(Self.currentOfflineDownload)
				ON CONFLICT(item_id) DO UPDATE SET requested_seq = MAX(offline_downloads.requested_seq, excluded.requested_seq)
				""", Self.offlineDownloadValues(item, anchor: anchor))
		}
	}

	private static let currentOfflineDownload = """
		id = ? AND changed_seq = ? AND changed_seq <= ? AND deleted = 0 AND pending = 0
		AND (SELECT value FROM meta WHERE key = 'generation') = ?
		AND EXISTS (SELECT 1 FROM remote_bindings b WHERE b.folder_id = items.folder_id AND b.can_read = 1)
		"""

	private static func offlineDownloadValues(_ item: IndexItem, anchor: SyncAnchor) -> [any SQLBindable] {
		[item.id, item.changedSequence, anchor.sequence, anchor.generation.uuidString]
	}

	/// Includes a pin on the given item itself.
	static func hasPinnedAncestor(_ connection: SQLiteConnection, of itemID: Int64?) throws(IndexError) -> Bool {
		guard let itemID, try hasOfflinePins(connection) else { return false }
		return try connection.queryOne(
			"""
			WITH RECURSIVE ancestors(id, parent_id) AS (
				SELECT id, parent_id FROM items WHERE id = ? AND deleted = 0
				UNION ALL
				SELECT i.id, i.parent_id FROM items i JOIN ancestors a ON i.id = a.parent_id WHERE i.deleted = 0
			)
			SELECT 1 FROM ancestors a JOIN offline_pins p ON p.item_id = a.id LIMIT 1
			""", [itemID]
		) { _ in true } == true
	}

	/// A cached object may serve several index items. Serialize its removal with pin changes across processes.
	func removeUnpinnedContent(at url: URL) throws(IndexError) -> Bool {
		try transaction { connection throws(IndexError) in
			if try Self.hasOfflinePins(connection), try Self.protectsContent(connection, hash: url.lastPathComponent) {
				return false
			}
			return (try? FileManager.default.removeItem(at: url)) != nil
		}
	}

	private static func protectsContent(_ connection: SQLiteConnection, hash: String) throws(IndexError) -> Bool {
		try connection.queryOne(
			"""
			WITH RECURSIVE ancestors(id, parent_id) AS (
				SELECT id, parent_id FROM items WHERE deleted = 0 AND blocks_hash = ?
				UNION
				SELECT i.id, i.parent_id FROM items i JOIN ancestors a ON i.id = a.parent_id WHERE i.deleted = 0
			)
			SELECT 1 FROM ancestors a JOIN offline_pins p ON p.item_id = a.id LIMIT 1
			""", [hash]
		) { _ in true } == true
	}

	private static func hasOfflinePins(_ connection: SQLiteConnection) throws(IndexError) -> Bool {
		try connection.queryOne("SELECT 1 FROM offline_pins LIMIT 1") { _ in true } == true
	}
}
