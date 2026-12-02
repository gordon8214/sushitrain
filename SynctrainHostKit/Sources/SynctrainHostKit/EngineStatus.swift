// Copyright (C) 2026 Gordon
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this file,
// You can obtain one at https://mozilla.org/MPL/2.0/.

/// What the engine is doing as a whole, which the Mac's menu bar icon and the first line of its menu show
public enum EngineStatus: Equatable, Sendable {
	public enum Indicator: Equatable, Sendable {
		case starting
		case error
		case paused
		case offline
		case syncing
		case upToDate
	}

	/// Not running yet, or restarting
	case starting
	case failed(message: String)
	/// The names of the folders that stopped on an error, such as their path being gone
	case folderErrors(folders: [String])
	/// The names of the folders that run, but could not scan or synchronize some of their items
	case failedItems(folders: [String])
	case devicesPaused
	case foldersPaused
	case offline
	case syncing
	case upToDate

	/// The first that applies wins: what needs the user comes before what explains why nothing is moving, and a pause
	/// comes before being offline, as it is the reason for that.
	public init(
		isRunning: Bool, failure: String?, foldersWithErrors: [String], foldersWithFailedItems: [String],
		allDevicesPaused: Bool, allFoldersPaused: Bool, connectedPeerCount: Int, isTransferring: Bool
	) {
		if let failure {
			self = .failed(message: Self.singleLine(failure))
		}
		else if !isRunning {
			self = .starting
		}
		else if !foldersWithErrors.isEmpty {
			self = .folderErrors(folders: foldersWithErrors)
		}
		else if !foldersWithFailedItems.isEmpty {
			self = .failedItems(folders: foldersWithFailedItems)
		}
		else if allDevicesPaused {
			self = .devicesPaused
		}
		else if allFoldersPaused {
			self = .foldersPaused
		}
		else if connectedPeerCount == 0 {
			self = .offline
		}
		else if isTransferring {
			self = .syncing
		}
		else {
			self = .upToDate
		}
	}

	/// The menu bar groups errors and pauses by shape, with more detail in the menu text.
	public var indicator: Indicator {
		switch self {
		case .starting: return .starting
		case .failed, .folderErrors, .failedItems: return .error
		case .devicesPaused, .foldersPaused: return .paused
		case .offline: return .offline
		case .syncing: return .syncing
		case .upToDate: return .upToDate
		}
	}

	/// The first line of a message, short enough for a menu, which grows to fit its longest item
	private static func singleLine(_ message: String) -> String {
		let maxLength = 80
		let line = message.split(whereSeparator: \.isNewline).first.map(String.init) ?? ""
		return line.count > maxLength ? line.prefix(maxLength - 1) + "…" : line
	}
}
