// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
@preconcurrency import FileProvider
import SynctrainFileProviderKit
import UniformTypeIdentifiers

extension NSFileProviderItemIdentifier {
	init(item: IndexItem) {
		self.init(item.fileProviderIdentifier ?? ItemIdentifiers.string(for: item.id))
	}

	func itemID(in store: IndexStore) throws(IndexError) -> Int64? {
		try store.fileProviderItemID(for: rawValue)
	}
}

/// The root of the Synctrain location, containing one directory per folder
final class RootItem: NSObject, NSFileProviderItem {
	var itemIdentifier: NSFileProviderItemIdentifier { .rootContainer }
	var parentItemIdentifier: NSFileProviderItemIdentifier { .rootContainer }
	var filename: String { "Synctrain" }
	var contentType: UTType { .folder }
	var capabilities: NSFileProviderItemCapabilities { [.allowsReading, .allowsContentEnumerating] }
	var itemVersion: NSFileProviderItemVersion {
		NSFileProviderItemVersion(contentVersion: Data([0]), metadataVersion: Data([0]))
	}
}

/// An item from the shared index
final class FileProviderItem: NSObject, NSFileProviderItem, NSFileProviderItemDecorating {
	let item: IndexItem

	/// What only the system keeps about the item (the gateway does not know it), stored for it in the index
	let attributes: ItemAttributes
	let offlinePin: OfflinePin
	/// The binding of the item's folder
	let remote: RemoteFolderBinding
	/// The type of a directory in the reply to a change the system made, which keeps the system's type
	/// (`RemoteProvider.reply(_:to:)`)
	let directoryReplyType: UTType?
	/// Total bytes of the files inside a package, whose directory row itself has no size
	let packageSize: Int64?

	var lastUsedDate: Date? { attributes.lastUsedDate }
	var tagData: Data? { attributes.tagData }
	#if os(iOS)
		var favoriteRank: NSNumber? { attributes.favoriteRank.map { NSNumber(value: UInt64(bitPattern: $0)) } }
	#endif

	/// Items need a date: the system fails to create items in its replica without one
	static let referenceDate = Date(timeIntervalSince1970: 946_684_800)  // 2000-01-01

	convenience init(
		item: IndexItem, attributes: ItemAttributes = ItemAttributes(), remote: RemoteFolderBinding,
		packageSize: Int64? = nil, offlinePin: OfflinePin = .none
	) {
		self.init(
			item: item, attributes: attributes, remote: remote, directoryReplyType: nil,
			packageSize: packageSize, offlinePin: offlinePin)
	}

	private init(
		item: IndexItem, attributes: ItemAttributes, remote: RemoteFolderBinding,
		directoryReplyType: UTType?, packageSize: Int64?, offlinePin: OfflinePin
	) {
		self.item = item
		self.attributes = attributes
		self.offlinePin = offlinePin
		self.remote = remote
		self.directoryReplyType = directoryReplyType
		self.packageSize = packageSize
	}

	/// The same item, with the type a directory has in a reply
	func replying(withDirectoryType type: UTType) -> FileProviderItem {
		FileProviderItem(
			item: item, attributes: attributes, remote: remote, directoryReplyType: type,
			packageSize: packageSize, offlinePin: offlinePin)
	}

	var itemIdentifier: NSFileProviderItemIdentifier {
		NSFileProviderItemIdentifier(item: item)
	}

	var parentItemIdentifier: NSFileProviderItemIdentifier {
		item.parentFileProviderIdentifier.map { NSFileProviderItemIdentifier($0) }
			?? item.parentID.map { NSFileProviderItemIdentifier(ItemIdentifiers.string(for: $0)) } ?? .rootContainer
	}

	var filename: String {
		item.name
	}

	var contentType: UTType {
		switch item.kind {
		case .folderRoot:
			return .folder
		case .directory:
			return directoryReplyType ?? Self.directoryType(of: item)
		case .symlink:
			return .symbolicLink
		case .file:
			let ext = (item.name as NSString).pathExtension
			return ext.isEmpty ? .data : (UTType(filenameExtension: ext) ?? .data)
		}
	}

	/// Files on iOS shows a directory as one document when its type is a package, as iCloud Drive does with an Icon
	/// Composer icon or an Xcode project. iOS knows few of the packages a Mac makes, so it would show those as folders: a
	/// gateway on a Mac marks them, with the types of the apps installed there. iOS reads the type when it first learns of
	/// a directory and never changes it for an item it has (iOS 27.2); the Simulator decides from the host Mac's types
	/// instead. Finder on a Mac decides from the directory's name itself.
	static func directoryType(of item: IndexItem) -> UTType {
		#if os(iOS)
			PackageTypes.type(ofDirectoryNamed: item.name, markedByGateway: item.isPackage) ?? .folder
		#else
			.folder
		#endif
	}

	#if os(macOS)
		/// The system fetches and retains pinned files and their updates. Unconfirmed edits are also protected by
		/// File Provider until the gateway accepts them.
		var contentPolicy: NSFileProviderContentPolicy {
			offlinePin != .none ? .downloadEagerlyAndKeepDownloaded : .inherited
		}
	#endif

	var namespacePolicy: NSFileProviderNamespacePolicy {
		item.kind.isContainer && !contentType.conforms(to: .package) && offlinePin != .none
			? .materializeEagerly : .inherited
	}

	/// Items with a local change the gateway has not confirmed are not evicted (their contents are staged, but the system
	/// keeps its copy until the change is synchronized anyway). A Mac has `contentPolicy` instead.
	private var evicting: NSFileProviderItemCapabilities {
		#if os(macOS)
			[]
		#else
			item.pending == .none && offlinePin == .none ? .allowsEvicting : []
		#endif
	}

	/// What may be changed follows the folder's permissions on the gateway. This depends on the index only, because the
	/// system refreshes capabilities only when the item's version changes.
	var capabilities: NSFileProviderItemCapabilities {
		let isWritable = remote.permissions.write
		switch item.kind {
		case .folderRoot:
			return isWritable
				? [.allowsReading, .allowsContentEnumerating, .allowsAddingSubItems]
				: [.allowsReading, .allowsContentEnumerating]
		case .directory:
			var capabilities: NSFileProviderItemCapabilities = [.allowsReading, .allowsContentEnumerating]
			capabilities.formUnion(evicting)
			if isWritable {
				capabilities.formUnion([.allowsAddingSubItems, .allowsRenaming, .allowsReparenting, .allowsDeleting])
			}
			return capabilities
		case .file, .symlink:
			var capabilities: NSFileProviderItemCapabilities = evicting.union(.allowsReading)
			if isWritable {
				capabilities.formUnion([.allowsWriting, .allowsRenaming, .allowsReparenting, .allowsDeleting])
			}
			return capabilities
		}
	}

	var documentSize: NSNumber? {
		if item.kind == .file {
			return NSNumber(value: item.size)
		}
		return packageSize.map { NSNumber(value: $0) }
	}

	var contentModificationDate: Date? {
		item.modificationDate ?? Self.referenceDate
	}

	var creationDate: Date? {
		contentModificationDate
	}

	var itemVersion: NSFileProviderItemVersion {
		#if os(macOS)
			// Finder enumerates package directories, so only their members have File Provider content versions.
			let revision = item.kind.isContainer ? 1 : item.contentRevision
		#else
			let revision = item.contentRevision
		#endif
		return NSFileProviderItemVersion(
			contentVersion: Self.versionData(revision),
			metadataVersion: Self.versionData(item.metadataRevision))
	}

	/// Whether items can be changed is expressed through capabilities. The POSIX permissions stay writable: the system
	/// cannot finish creating an item in its replica after making it read-only.
	var fileSystemFlags: NSFileProviderFileSystemFlags {
		item.kind.isContainer ? [.userReadable, .userWritable, .userExecutable] : [.userReadable, .userWritable]
	}

	/// Read by the activation rules of custom actions. Keeping files on this device is up to this device alone.
	var userInfo: [AnyHashable: Any]? {
		let canKeep = remote.permissions.read && item.kind != .symlink && offlinePin == .none
		let canStopKeeping = offlinePin == .explicit
		#if os(macOS)
			return [
				"remoteFile": item.kind == .file,
				"canKeepDownloadedInFinder": canKeep,
				"canStopKeepingDownloadedInFinder": canStopKeeping,
			]
		#else
			return [
				"remoteFile": item.kind == .file,
				"canKeepDownloaded": canKeep,
				"canStopKeepingDownloaded": canStopKeeping,
			]
		#endif
	}

	/// Badges declared in the extension's Info.plist (NSFileProviderDecorations)
	var decorations: [NSFileProviderItemDecorationIdentifier]? {
		item.kind == .file && FileNames.isConflictCopy(item.name) ? [Self.decoration("conflict")] : []
	}

	private static func decoration(_ name: String) -> NSFileProviderItemDecorationIdentifier {
		NSFileProviderItemDecorationIdentifier(rawValue: (Bundle.main.bundleIdentifier ?? "") + "." + name)
	}

	static func versionData(_ revision: Int64) -> Data {
		withUnsafeBytes(of: revision.bigEndian) { Data($0) }
	}

	/// The revision a version's data stands for, or nil when it is not one of ours
	static func revision(from data: Data) -> Int64? {
		guard data.count == 8 else {
			return nil
		}
		return data.reduce(Int64(0)) { ($0 << 8) | Int64($1) }
	}
}
