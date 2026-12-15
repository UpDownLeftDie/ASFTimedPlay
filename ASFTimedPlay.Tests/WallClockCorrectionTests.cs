using System;
using System.Collections.Generic;
using Xunit;

namespace ASFTimedPlay.Tests;

public class WallClockCorrectionTests {
	[Fact]
	public void ApplyWallClockCorrectionSkipsWhileWaitingToStart() {
		TimedPlayEntry entry = new() {
			GameMinutes = new Dictionary<uint, uint> { [440] = 120 },
			LastUpdate = DateTime.UtcNow.AddHours(-1),
			StartAtUtc = DateTime.UtcNow.AddMinutes(30)
		};

		ASFTimedPlay.ApplyWallClockCorrectionToEntry(entry);

		Assert.Equal(120u, entry.GameMinutes[440]);
		Assert.NotNull(entry.StartAtUtc);
		Assert.True(entry.IsWaitingToStart);
	}

	[Fact]
	public void ApplyWallClockCorrectionClearsPastStartAtAndChargesFromLastUpdate() {
		DateTime startAt = DateTime.UtcNow.AddMinutes(-45);
		TimedPlayEntry entry = new() {
			GameMinutes = new Dictionary<uint, uint> { [440] = 120 },
			LastUpdate = startAt,
			StartAtUtc = startAt
		};

		ASFTimedPlay.ApplyWallClockCorrectionToEntry(entry);

		Assert.Null(entry.StartAtUtc);
		Assert.True(entry.GameMinutes.TryGetValue(440, out uint remaining));
		Assert.InRange(remaining, 70u, 80u); // ~75 minutes left after ~45 elapsed
	}
}
