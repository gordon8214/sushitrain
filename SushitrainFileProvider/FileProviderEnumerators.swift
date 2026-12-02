// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
@preconcurrency import FileProvider
import SynctrainFileProviderKit

/// Shared state of the extension: where the index and the contents of files are
struct ExtensionContext: Sendable {
	let container: SharedContainer
	let store: IndexStore
	/// Staged edits and verified cached copies
	let storage: RemoteStorage

	static let maximumPageSize = 500

	init?() {
		guard let container = SharedContainer.appGroup() else {
			return nil
		}
		self.container = container
		self.store = IndexStore(container: container)
		self.storage = RemoteStorage(container: container)
	}

	/// The binding of the folder; nil for a folder this device no longer has
	func remoteBinding(folderID: String) throws(IndexError) -> RemoteFolderBinding? {
		try store.remoteBinding(folderID: folderID)
	}

	/// The bindings of the folders, by folder ID
	private func remoteBindings() throws(IndexError) -> [String: RemoteFolderBinding] {
		var bindings: [String: RemoteFolderBinding] = [:]
		for binding in try store.remoteBindings() {
			bindings[binding.folderID] = binding
		}
		return bindings
	}

	func makeItems(_ items: [IndexItem]) throws(IndexError) -> [NSFileProviderItem] {
		let bindings = try remoteBindings()
		let known = items.filter { bindings[$0.folderID] != nil }
		let content = known.isEmpty ? [:] : try store.remoteLocalContent(of: known.map(\.id))
		// An item the system created is listed once the gateway committed it: until then the system shows its own pending
		// item, and listing ours too would look like a second item with the same name. What Synctrain made itself (the
		// conflict copy of an edit) is listed right away: the system has no item for it, and learns about it only from
		// enumerations.
		let shown = known.filter { !($0.pending == .create && content[$0.id]?.overlayOrigin == .system) }
		let attributes = try store.attributes(of: shown.map(\.id))
		let pins = try store.offlinePins(of: shown.map(\.id))
		var result: [NSFileProviderItem] = []
		for item in shown {
			if let binding = bindings[item.folderID] {
				result.append(
					try makeItem(
						item, attributes: attributes[item.id], remote: binding, offlinePin: pins[item.id] ?? .none))
			}
		}
		return result
	}

	func makeItem(_ item: IndexItem) throws(IndexError) -> NSFileProviderItem {
		guard let remote = try remoteBinding(folderID: item.folderID) else {
			throw .notFound
		}
		return try makeItem(
			item, attributes: try store.attributes(of: [item.id])[item.id], remote: remote,
			offlinePin: try store.offlinePins(of: [item.id])[item.id] ?? .none)
	}

	/// The item to return with its contents, which must not be missing (without its details if they cannot be read)
	func makeItemForContents(_ item: IndexItem, remote: RemoteFolderBinding) -> NSFileProviderItem {
		(try? makeItemForDownload(item, remote: remote)) ?? FileProviderItem(item: item, remote: remote)
	}

	/// Retry a download if the index cannot confirm its retention policy.
	func makeItemForDownload(_ item: IndexItem, remote: RemoteFolderBinding) throws(IndexError) -> NSFileProviderItem {
		if let refreshed = try? makeItem(item) { return refreshed }
		let pin = try store.offlinePins(of: [item.id])[item.id] ?? .none
		return FileProviderItem(item: item, remote: remote, offlinePin: pin)
	}

	private func makeItem(
		_ item: IndexItem, attributes: ItemAttributes?, remote: RemoteFolderBinding, offlinePin: OfflinePin
	) throws(IndexError) -> NSFileProviderItem {
		let packageSize =
			item.kind == .directory && FileProviderItem.directoryType(of: item).conforms(to: .package)
			? try store.directoryContentSize(of: item) : nil
		return FileProviderItem(
			item: item, attributes: attributes ?? ItemAttributes(), remote: remote, packageSize: packageSize,
			offlinePin: offlinePin)
	}

	static func pageSize(_ suggested: Int) -> Int {
		suggested > 0 ? min(suggested, maximumPageSize) : 200
	}
}

extension IndexError {
	/// The error to report to the File Provider framework
	var fileProviderError: Error {
		switch self {
		case .anchorExpired:
			return NSFileProviderError(.syncAnchorExpired)
		case .notFound:
			return NSFileProviderError(.noSuchItem)
		case .nameCollision:
			return NSFileProviderError(.filenameCollision)
		case .notAllowed(let reason):
			return NSError(
				domain: NSFileProviderErrorDomain, code: NSFileProviderError.cannotSynchronize.rawValue,
				userInfo: [NSLocalizedDescriptionKey: reason])
		case .sqlite:
			// Usually the app holding the index for a moment. Any error other than a few File Provider errors makes the
			// system try again; reporting the server as unreachable would pause the location until the app says so.
			return NSError(
				domain: NSCocoaErrorDomain, code: NSXPCConnectionReplyInvalid, userInfo: [NSUnderlyingErrorKey: self as NSError])
		case .unavailable, .unsupportedSchema:
			return NSFileProviderError(.serverUnreachable)
		}
	}
}

/// Lists the children of a container. The root container lists the folders.
final class ContainerEnumerator: NSObject, NSFileProviderEnumerator {
	private let context: ExtensionContext
	private let parentID: Int64?

	init(context: ExtensionContext, parentID: Int64?) {
		self.context = context
		self.parentID = parentID
	}

	func invalidate() {}

	func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
		let after = ItemIdentifiers.itemID(fromPage: page.rawValue) ?? 0
		let limit = ExtensionContext.pageSize(observer.suggestedPageSize ?? 0)
		do {
			let children = try context.store.children(of: parentID, after: after, limit: limit)
			observer.didEnumerate(try context.makeItems(children))
			trace("listed \(children.count) items in \(parentID.map(String.init) ?? "root") \(memoryFootprint())")
			if children.count == limit, let last = children.last {
				observer.finishEnumerating(upTo: NSFileProviderPage(ItemIdentifiers.page(after: last.id)))
			}
			else {
				observer.finishEnumerating(upTo: nil)
			}
		}
		catch {
			log.error("Could not enumerate container \(String(describing: self.parentID)): \(String(describing: error))")
			observer.finishEnumeratingWithError(error.fileProviderError)
		}
	}

	func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
		WorkingSetEnumerator.enumerateChanges(
			context: context, observer: observer, from: anchor, onlyChildrenOf: parentID ?? 0)
	}

	func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
		completionHandler((try? context.store.currentAnchor()).map { NSFileProviderSyncAnchor($0.data) })
	}
}

/// Enumerates all items, and all changes since an anchor. The system keeps its replica up to date through this.
final class WorkingSetEnumerator: NSObject, NSFileProviderEnumerator {
	private let context: ExtensionContext
	private let initialAnchor: SyncAnchor?
	private let afterEnumeration: (SyncAnchor) -> Void

	init(context: ExtensionContext, afterEnumeration: @escaping (SyncAnchor) -> Void) {
		self.context = context
		self.initialAnchor = try? context.store.currentAnchor()
		self.afterEnumeration = afterEnumeration
	}

	func invalidate() {}

	func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
		let after = ItemIdentifiers.itemID(fromPage: page.rawValue) ?? 0
		let limit = ExtensionContext.pageSize(observer.suggestedPageSize ?? 0)
		do {
			let items = try context.store.liveItems(after: after, limit: limit)
			observer.didEnumerate(try context.makeItems(items))
			trace("listed \(items.count) items of the working set \(memoryFootprint())")
			if items.count == limit, let last = items.last {
				observer.finishEnumerating(upTo: NSFileProviderPage(ItemIdentifiers.page(after: last.id)))
			}
			else {
				observer.finishEnumerating(upTo: nil)
				if let initialAnchor { afterEnumeration(initialAnchor) }
			}
		}
		catch {
			log.error("Could not enumerate the working set: \(String(describing: error))")
			observer.finishEnumeratingWithError(error.fileProviderError)
		}
	}

	func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
		Self.enumerateChanges(
			context: context, observer: observer, from: anchor, onlyChildrenOf: nil, afterEnumeration: afterEnumeration)
	}

	/// Reports changes since the anchor. With a container, only changes to its direct children are reported (a parent
	/// ID of 0 selects the folders, which are the children of the root container).
	static func enumerateChanges(
		context: ExtensionContext, observer: NSFileProviderChangeObserver, from anchorData: NSFileProviderSyncAnchor,
		onlyChildrenOf parentID: Int64?, afterEnumeration: (SyncAnchor) -> Void = { _ in }
	) {
		guard let anchor = SyncAnchor(data: anchorData.rawValue) else {
			observer.finishEnumeratingWithError(NSFileProviderError(.syncAnchorExpired))
			return
		}
		do {
			let limit = ExtensionContext.pageSize(observer.suggestedBatchSize ?? 0)
			let changes = try context.store.changes(since: anchor, limit: limit)
			var updated = changes.updated
			var deleted = changes.deleted
			if let parentID {
				let isChild: (IndexItem) -> Bool = { ($0.parentID ?? 0) == parentID }
				updated = updated.filter(isChild)
				deleted = deleted.filter(isChild)
			}
			if !updated.isEmpty {
				observer.didUpdate(try context.makeItems(updated))
			}
			if !deleted.isEmpty {
				observer.didDeleteItems(withIdentifiers: deleted.map { NSFileProviderItemIdentifier(item: $0) })
			}
			observer.finishEnumeratingChanges(
				upTo: NSFileProviderSyncAnchor(changes.anchor.data), moreComing: changes.hasMore)
			if !changes.hasMore {
				afterEnumeration(changes.anchor)
			}
		}
		catch {
			log.error("Could not enumerate changes: \(String(describing: error))")
			observer.finishEnumeratingWithError(error.fileProviderError)
		}
	}

	func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
		completionHandler((try? context.store.currentAnchor()).map { NSFileProviderSyncAnchor($0.data) })
	}
}
