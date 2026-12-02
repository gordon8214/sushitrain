// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.
@preconcurrency import FileProvider
@preconcurrency import FileProviderUI
import SwiftUI
import SynctrainFileProviderKit
import os

let log = Logger(subsystem: "nl.t-shaped.Sushitrain.FileProvider", category: "Versions")

/// Runs actions from the Files context menu and explains authentication errors the File Provider reports.
final class ActionViewController: FPUIActionExtensionViewController {
	private var isPrepared = false

	#if os(macOS)
		// An NSViewController has no view of its own without a nib
		override func loadView() {
			view = NSView()
		}
	#endif

	override func prepare(forAction actionIdentifier: String, itemIdentifiers: [NSFileProviderItemIdentifier]) {
		let context = extensionContext
		guard !isPrepared else { return }
		isPrepared = true
		#if os(iOS)
			if actionIdentifier.hasSuffix(".keepDownloaded") || actionIdentifier.hasSuffix(".stopKeepingDownloaded") {
				setOfflinePins(actionIdentifier.hasSuffix(".keepDownloaded"), identifiers: itemIdentifiers)
				return
			}
		#endif
		guard actionIdentifier.hasSuffix(".versions") else {
			context.cancelRequest(withError: Self.error(.failed))
			return
		}
		Task {
			guard let identifier = itemIdentifiers.first, let domain = context.domainIdentifier,
				let itemID = await Self.itemID(of: identifier, in: domain)
			else {
				context.cancelRequest(withError: Self.error(.failed))
				return
			}
			host(GatewayHistoryView(itemID: itemID) { context.completeRequest() })
		}
	}

	#if os(iOS)
		private func setOfflinePins(_ enabled: Bool, identifiers: [NSFileProviderItemIdentifier]) {
			let context = extensionContext
			guard let domain = context.domainIdentifier else {
				context.cancelRequest(withError: Self.error(.failed))
				return
			}
			if enabled { host(ProgressView("Downloading…")) }
			Task {
				do {
					try await Self.setOfflinePins(enabled, identifiers: identifiers, in: domain)
					context.completeRequest()
				}
				catch {
					for child in children {
						child.willMove(toParent: nil)
						child.view.removeFromSuperview()
						child.removeFromParent()
					}
					host(
						ErrorView(message: error.localizedDescription) {
							context.cancelRequest(withError: Self.error(.failed))
						})
				}
			}
		}

		@concurrent private nonisolated static func setOfflinePins(
			_ enabled: Bool, identifiers: [NSFileProviderItemIdentifier], in domainIdentifier: NSFileProviderDomainIdentifier
		) async throws {
			guard let container = SharedContainer.appGroup(),
				let manager = try await manager(for: domainIdentifier)
			else {
				throw NSFileProviderError(.serverUnreachable)
			}
			let store = IndexStore(container: container)
			var itemIDs: [Int64] = []
			for identifier in identifiers {
				guard let itemID = try await resolve(identifier, store: store, manager: manager) else {
					throw NSError.fileProviderErrorForNonExistentItem(withIdentifier: identifier)
				}
				itemIDs.append(itemID)
			}
			try store.setOfflinePins(enabled, itemIDs: itemIDs)
			do {
				try await manager.signalEnumerator(for: .workingSet)
			}
			catch {
				// The pin is saved. The next provider refresh will publish it.
				log.warning("Could not notify File Provider about offline pins: \(error.localizedDescription)")
			}
			if enabled {
				let anchor = try store.currentAnchor()
				for id in itemIDs {
					try await OfflineReplica.materialize(root: id, store: store, manager: manager, through: anchor)
				}
			}
		}
	#endif

	override func prepare(forError error: any Error) {
		// The File Provider reports that a gateway no longer accepts this device (it is not paired anymore): its
		// message says what to do
		let context = extensionContext
		host(ErrorView(message: error.localizedDescription) { context.cancelRequest(withError: Self.error(.userCancelled)) })
	}

	@concurrent private nonisolated static func itemID(
		of identifier: NSFileProviderItemIdentifier, in domainIdentifier: NSFileProviderDomainIdentifier
	) async -> Int64? {
		guard let container = SharedContainer.appGroup() else { return nil }
		let store = IndexStore(container: container)
		if let itemID = try? store.fileProviderItemID(for: identifier.rawValue) {
			return itemID
		}
		do {
			guard let manager = try await manager(for: domainIdentifier) else { return nil }
			return try await resolve(identifier, store: store, manager: manager)
		}
		catch {
			log.warning(
				"Could not resolve \(identifier.rawValue, privacy: .public): \(error.localizedDescription, privacy: .public)")
			return nil
		}
	}

	private nonisolated static func manager(
		for identifier: NSFileProviderDomainIdentifier
	) async throws -> NSFileProviderManager? {
		let domain = try await NSFileProviderManager.domains().first { $0.identifier == identifier }
		return domain.flatMap { NSFileProviderManager(for: $0) }
	}

	private nonisolated static func resolve(
		_ identifier: NSFileProviderItemIdentifier, store: IndexStore, manager: NSFileProviderManager
	) async throws -> Int64? {
		if let itemID = try store.fileProviderItemID(for: identifier.rawValue) {
			return itemID
		}
		let url = try await manager.getUserVisibleURL(for: identifier)
		let (resolved, _) = try await NSFileProviderManager.identifierForUserVisibleFile(at: url)
		return try store.fileProviderItemID(for: resolved.rawValue)
	}

	private static func error(_ code: FPUIExtensionErrorCode) -> NSError {
		NSError(domain: FPUIErrorDomain, code: Int(code.rawValue))
	}

	private func host(_ content: some View) {
		guard children.isEmpty else {
			return
		}
		#if os(macOS)
			let host = NSHostingController(rootView: content)
			addChild(host)
			host.view.frame = view.bounds
			host.view.autoresizingMask = [.width, .height]
			view.addSubview(host.view)
			// Finder sizes its sheet to this
			preferredContentSize = CGSize(width: 480, height: 420)
		#else
			let host = UIHostingController(rootView: content)
			addChild(host)
			host.view.frame = view.bounds
			host.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
			view.addSubview(host.view)
			host.didMove(toParent: self)
		#endif
	}
}
