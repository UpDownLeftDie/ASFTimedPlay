using System;
using ASFTimedPlay.Commands;
using Xunit;

namespace ASFTimedPlay.Tests.Commands;

/// <summary>
/// Bot is sealed in ASF v7, so Moq cannot substitute it. Command integration tests that need a live
/// Bot belong in a future harness; trailing-option and duration parsing are covered here.
/// </summary>
public class TimedPlayCommandTests {
	[Fact]
	public void DurationParserIsAvailableToCommands() {
		Assert.True(DurationParser.TryParse("1h", out uint minutes));
		Assert.Equal(60u, minutes);
	}

	public static TheoryData<string[], bool, uint?, string[]> ValidTrailingOptions() => new() {
		{ ["440", "30"], false, null, ["440", "30"] },
		{ ["440", "30", "seq"], true, null, ["440", "30"] },
		{ ["440", "30", "sequential"], true, null, ["440", "30"] },
		{ ["440", "2h", "delay", "30m"], false, 30u, ["440", "2h"] },
		{ ["440", "2h", "delay", "30m", "seq"], true, 30u, ["440", "2h"] },
		{ ["440", "2h", "sequential", "delay", "1h"], true, 60u, ["440", "2h"] },
		{ ["440", "570", "30", "45", "delay", "8:30", "seq"], true, 510u, ["440", "570", "30", "45"] },
	};

	[Theory]
	[MemberData(nameof(ValidTrailingOptions))]
	public void ParseTrailingOptionsValid(
		string[] input,
		bool expectedSequential,
		uint? expectedDelay,
		string[] expectedRemaining
	) {
		(bool sequential, uint? delay, string[] remaining, string? error) = TimedPlayCommand.ParseTrailingOptions(input);

		Assert.Null(error);
		Assert.Equal(expectedSequential, sequential);
		Assert.Equal(expectedDelay, delay);
		Assert.Equal(expectedRemaining, remaining);
	}

	public static TheoryData<string[]> InvalidDelayOptions() => new() {
		{ ["440", "30", "delay"] },
		{ ["440", "30", "delay", "0"] },
		{ ["440", "30", "delay", "invalid"] },
		{ ["440", "30", "delay", "10m", "delay", "20m"] },
	};

	[Theory]
	[MemberData(nameof(InvalidDelayOptions))]
	public void ParseTrailingOptionsInvalidDelay(string[] input) {
		(_, _, _, string? error) = TimedPlayCommand.ParseTrailingOptions(input);
		Assert.NotNull(error);
		Assert.Contains("delay", error, StringComparison.OrdinalIgnoreCase);
	}
}
