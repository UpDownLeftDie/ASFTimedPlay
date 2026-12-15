using System;
using System.Collections.Generic;
using JetBrains.Annotations;

namespace ASFTimedPlay;

[UsedImplicitly]
internal sealed class TimedPlayConfig {
	public Dictionary<string, TimedPlayEntry> TimedPlayGames { get; set; } = [];
}

internal sealed class TimedPlayEntry {
	public Dictionary<uint, uint> GameMinutes { get; set; } = [];
	public HashSet<uint> IdleGameIds { get; set; } = [];
	public DateTime LastUpdate { get; set; }
	public bool SequentialMode { get; set; }

	/// <summary>
	/// When set and still in the future, timed play is scheduled but has not started yet.
	/// Play time does not count until this instant.
	/// </summary>
	public DateTime? StartAtUtc { get; set; }

	internal bool IsWaitingToStart => StartAtUtc is DateTime startAt && startAt > DateTime.UtcNow;
}
