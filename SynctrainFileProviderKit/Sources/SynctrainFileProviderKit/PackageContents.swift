// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.

extension IndexStore {
	/// Refreshes packages materialized before their revisions tracked contents. Keep their identifiers and the location.
	@discardableResult
	public func refreshPackageMetadata() throws(IndexError) -> Int {
		try transaction { connection throws(IndexError) in
			let key = "package_contents_metadata_v2"
			guard try Self.meta(connection, key) == nil else { return 0 }
			var sequence = Int64(try Self.meta(connection, "next_seq") ?? "1") ?? 1
			var after: Int64 = 0
			var changed = 0
			while true {
				let items = try connection.query(
					"""
					SELECT \(Self.itemColumns) FROM items
					WHERE kind = ? AND deleted = 0 AND id > ? AND instr(name, '.') > 0 ORDER BY id LIMIT 200
					""", [ItemKind.directory.rawValue, after], Self.item)
				for item in items where PackageTypes.type(ofDirectoryNamed: item.name, markedByGateway: item.isPackage) != nil {
					try Self.advancePackageRevision(connection, itemID: item.id, sequence: sequence)
					sequence += 1
					changed += 1
				}
				guard items.count == 200, let last = items.last else { break }
				after = last.id
			}
			try Self.setMeta(connection, "next_seq", String(sequence))
			try Self.setMeta(connection, key, "1")
			return changed
		}
	}

	/// Only ancestors can be affected by an item's contents or its entry in the directory.
	static func enclosingPackages(_ connection: SQLiteConnection, parents: [Int64]) throws(IndexError) -> [Int64] {
		guard !parents.isEmpty else { return [] }
		let placeholders = Array(repeating: "?", count: parents.count).joined(separator: ", ")
		let directories = try connection.query(
			"""
			WITH RECURSIVE ancestors(id, parent_id) AS (
				SELECT id, parent_id FROM items WHERE id IN (\(placeholders))
				UNION
				SELECT i.id, i.parent_id FROM items i JOIN ancestors a ON i.id = a.parent_id
			)
			SELECT i.id, i.name, COALESCE((SELECT package FROM remote_items WHERE item_id = i.id), 0)
			FROM ancestors a JOIN items i ON i.id = a.id
			WHERE i.deleted = 0 AND i.kind = ? AND instr(i.name, '.') > 0
			""", parents + [Int64(ItemKind.directory.rawValue)]
		) { (id: $0.int64(0), name: $0.text(1), markedByGateway: $0.bool(2)) }
		return directories.compactMap { directory in
			PackageTypes.type(ofDirectoryNamed: directory.name, markedByGateway: directory.markedByGateway) != nil
				? directory.id : nil
		}
	}

	static func advancePackageRevision(_ connection: SQLiteConnection, itemID: Int64, sequence: Int64) throws(IndexError) {
		try connection.run(
			"UPDATE items SET content_rev = content_rev + 1, meta_rev = meta_rev + 1, changed_seq = ? WHERE id = ?",
			[sequence, itemID])
	}

	/// Detects an edit, addition, removal, or move while a package is being assembled, without loading its tree.
	public func directoryContentStamp(of item: IndexItem) throws(IndexError) -> String {
		let (condition, values) = IndexPaths.subtree(below: item.path)
		return try withConnection { connection throws(IndexError) in
			try connection.queryOne(
				"""
				SELECT COUNT(*), COALESCE(MAX(changed_seq), 0) FROM items
				WHERE folder_id = ? AND deleted = 0 AND \(condition)
				""", [item.folderID] + values, { "\($0.int64(0)).\($0.int64(1))" }) ?? "0.0"
		}
	}

	/// The bytes of regular files inside a directory, including nested packages. Sum in SQLite so that a large
	/// package's listing does not load its entire tree into the File Provider extension's memory.
	public func directoryContentSize(of item: IndexItem) throws(IndexError) -> Int64 {
		let (condition, values) = IndexPaths.subtree(below: item.path)
		return try withConnection { connection throws(IndexError) in
			try connection.queryOne(
				"""
				SELECT COALESCE(SUM(size), 0) FROM items
				WHERE folder_id = ? AND deleted = 0 AND kind = ? AND \(condition)
				""", [item.folderID, ItemKind.file.rawValue] + values, { $0.int64(0) }) ?? 0
		}
	}
}
