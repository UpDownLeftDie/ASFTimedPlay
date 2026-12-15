using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ArchiSteamFarm.Steam;
using static ASFTimedPlay.Utils;

namespace ASFTimedPlay.Commands;

public static class TimedPlayCommand {
	public static async Task<string?> Response(Bot bot, string[] args) {
		ArgumentNullException.ThrowIfNull(bot);
		try {
			LogGenericDebug($"TimedPlay command started with args: {string.Join(" ", args)}");

			string[] parameters = [.. args.Skip(1)];
			if (parameters.Length == 0) {
				return bot.Commands.FormatBotResponse(UsageText());
			}

			string? leadingSubcommand = await TryHandleLeadingSubcommandAsync(bot, parameters).ConfigureAwait(false);
			if (leadingSubcommand != null) {
				return leadingSubcommand;
			}

			(HashSet<Bot>? bots, string[] remaining, string? botError) = ResolveTargetBots(bot, parameters);
			if (botError != null) {
				return bot.Commands.FormatBotResponse(botError);
			}

			string? trailingSubcommand = await TryHandleTrailingSubcommandAsync(bot, bots!, remaining).ConfigureAwait(false);
			if (trailingSubcommand != null) {
				return trailingSubcommand;
			}

			return await StartTimedPlayAsync(bot, bots!, remaining).ConfigureAwait(false);
		} catch (Exception ex) {
			LogGenericError($"TimedPlay command failed: {ex}");
			return bot.Commands.FormatBotResponse($"Command failed: {ex.Message}");
		}
	}

	private static string UsageText() =>
		"Usage: !timedplay [Bots] <AppID1,AppID2,...> <Duration1,Duration2,...> [delay <Duration>] [sequential|seq]\n" +
		"[Bots]: bot name, comma-separated names, or ASF for all bots\n" +
		"Durations: MM (minutes), HH:MM, DD:HH:MM, or 10h45m / 1d 2h\n" +
		"Examples:\n" +
		"  !timedplay 440 2000 → 440 for 2000 min (or use 33:20 or 1:9:20)\n" +
		"  !timedplay 440,100 8:30,70 → 440 for 8h30m, 100 for 70 min\n" +
		"  !timedplay 440,570 2h,45,* → Play 440/570 for time, then idle both\n" +
		"  !timedplay 440 2h delay 30m → Wait 30m, then play 440 for 2h\n" +
		"Use: \"!timedplay stop [Bots]\" / \"!timedplay status [Bots]\" / \"!timedplay debug\"\n" +
		"Add \"delay <Duration>\" to wait before starting. Add \"sequential\" or \"seq\" to play one game at a time. Max 32 games.\n" +
		"Aliases: !tp";

	private static async Task<string?> TryHandleLeadingSubcommandAsync(Bot bot, string[] parameters) {
		if (parameters[0].Equals("stop", StringComparison.OrdinalIgnoreCase)) {
			HashSet<Bot>? stopBots = parameters.Length >= 2 ? Bot.GetBots(parameters[1]) : [bot];
			return await RunStopForBotsAsync(bot, stopBots).ConfigureAwait(false);
		}

		if (parameters[0].Equals("status", StringComparison.OrdinalIgnoreCase)) {
			HashSet<Bot>? statusBots = parameters.Length >= 2 ? Bot.GetBots(parameters[1]) : [bot];
			return await RunStatusForBotsAsync(bot, statusBots).ConfigureAwait(false);
		}

		if (parameters[0].Equals("debug", StringComparison.OrdinalIgnoreCase)) {
			// Debug shows global plugin state; optional bot name is ignored
			return await CommandHelpers.HandleDebugCommand(bot).ConfigureAwait(false);
		}

		return null;
	}

	private static (HashSet<Bot>? Bots, string[] Remaining, string? Error) ResolveTargetBots(Bot bot, string[] parameters) {
		if (parameters[0].Contains(',', StringComparison.Ordinal) || uint.TryParse(parameters[0], out _)) {
			LogGenericDebug("Using current bot");
			return ([bot], parameters, null);
		}

		HashSet<Bot>? bots = Bot.GetBots(parameters[0]);
		LogGenericDebug($"Got bots: {string.Join(",", bots?.Select(static b => b.BotName) ?? [])}");
		if (bots == null || bots.Count == 0) {
			return (null, parameters, "No valid bots found!");
		}

		return (bots, [.. parameters.Skip(1)], null);
	}

	private static async Task<string?> TryHandleTrailingSubcommandAsync(Bot bot, HashSet<Bot> bots, string[] parameters) {
		if (parameters.Length != 1) {
			return null;
		}

		if (parameters[0].Equals("debug", StringComparison.OrdinalIgnoreCase)) {
			return await CommandHelpers.HandleDebugCommand(bot).ConfigureAwait(false);
		}

		if (parameters[0].Equals("status", StringComparison.OrdinalIgnoreCase)) {
			return await RunStatusForBotsAsync(bot, bots).ConfigureAwait(false);
		}

		if (parameters[0].Equals("stop", StringComparison.OrdinalIgnoreCase)) {
			return await RunStopForBotsAsync(bot, bots).ConfigureAwait(false);
		}

		return null;
	}

	private static async Task<string?> RunStopForBotsAsync(Bot bot, HashSet<Bot>? bots) {
		if (bots == null || bots.Count == 0) {
			return bot.Commands.FormatBotResponse("No valid bots found!");
		}

		List<string?> results = [];
		foreach (Bot b in bots) {
			results.Add(await CommandHelpers.HandleStopCommand(b, stopIdleGame: false, stopTimedPlayGames: true).ConfigureAwait(false));
		}
		return string.Join(Environment.NewLine, results.Where(static r => !string.IsNullOrEmpty(r)));
	}

	private static async Task<string?> RunStatusForBotsAsync(Bot bot, HashSet<Bot>? bots) {
		if (bots == null || bots.Count == 0) {
			return bot.Commands.FormatBotResponse("No valid bots found!");
		}

		List<string?> results = [];
		foreach (Bot b in bots) {
			results.Add(await CommandHelpers.HandleStatusCommand(b).ConfigureAwait(false));
		}
		return string.Join(Environment.NewLine, results.Where(static r => !string.IsNullOrEmpty(r)));
	}

	private static async Task<string?> StartTimedPlayAsync(Bot bot, HashSet<Bot> bots, string[] parameters) {
		LogGenericDebug($"TimedPlay: Command received by bot {bot.BotName}, target bots ({bots.Count}): [{string.Join(", ", bots.Select(static b => b.BotName))}]");
		LogGenericDebug($"Processing parameters: {string.Join(" ", parameters)}");

		(bool sequentialMode, uint? delayMinutes, string[] remaining, string? optionsError) = ParseTrailingOptions(parameters);
		if (optionsError != null) {
			return bot.Commands.FormatBotResponse(optionsError);
		}

		if (remaining.Length < 2) {
			return bot.Commands.FormatBotResponse("Please provide both game IDs and minutes!");
		}

		(List<uint>? gameIds, List<uint>? idleGames, string[]? timedMinuteStrings, string? gamesError) =
			ParseGamesAndIdleMarkers(remaining[0], remaining[1]);
		if (gamesError != null || gameIds == null || idleGames == null || timedMinuteStrings == null) {
			return bot.Commands.FormatBotResponse(gamesError ?? "Failed to parse games.");
		}

		(List<uint>? minutes, string? minutesError) = ParseDurations(timedMinuteStrings, gameIds.Count);
		if (minutesError != null || minutes == null) {
			return bot.Commands.FormatBotResponse(minutesError ?? "Failed to parse durations.");
		}

		string? scheduleError = await ScheduleTimedPlayForBotsAsync(bots, gameIds, minutes, idleGames, sequentialMode, delayMinutes).ConfigureAwait(false);
		if (scheduleError != null) {
			return bot.Commands.FormatBotResponse(scheduleError);
		}

		string responseMessage = FormatSuccessMessage(gameIds, minutes, idleGames, sequentialMode, delayMinutes);
		LogGenericDebug($"Sending response: {responseMessage}");

		// Match ASF built-in commands: one line per target bot with that bot's name in angle brackets
		return string.Join(
			Environment.NewLine,
			bots.Select(b => b.Commands.FormatBotResponse(responseMessage))
		);
	}

	/// <summary>
	/// Strips trailing <c>delay &lt;Duration&gt;</c> and <c>sequential</c>/<c>seq</c> in either order.
	/// </summary>
	internal static (bool SequentialMode, uint? DelayMinutes, string[] Remaining, string? Error) ParseTrailingOptions(string[] parameters) {
		List<string> list = [.. parameters];
		bool sequentialMode = false;
		uint? delayMinutes = null;

		while (list.Count > 0) {
			string last = list[^1];
			if (last.Equals("sequential", StringComparison.OrdinalIgnoreCase) || last.Equals("seq", StringComparison.OrdinalIgnoreCase)) {
				sequentialMode = true;
				list.RemoveAt(list.Count - 1);
				continue;
			}

			if (last.Equals("delay", StringComparison.OrdinalIgnoreCase)) {
				return (false, null, parameters, "delay requires a duration (e.g. delay 30m)");
			}

			if (list.Count >= 2 && list[^2].Equals("delay", StringComparison.OrdinalIgnoreCase)) {
				if (delayMinutes != null) {
					return (false, null, parameters, "delay specified more than once");
				}

				string delayStr = last;
				if (!DurationParser.TryParse(delayStr, out uint mins) || mins == 0) {
					return (false, null, parameters, $"Invalid delay duration: {delayStr} (use MM, HH:MM, DD:HH:MM, or 10h45m)");
				}

				delayMinutes = mins;
				list.RemoveAt(list.Count - 1);
				list.RemoveAt(list.Count - 1);
				continue;
			}

			break;
		}

		return (sequentialMode, delayMinutes, [.. list], null);
	}

	private static (List<uint>? GameIds, List<uint>? IdleGames, string[]? TimedMinuteStrings, string? Error) ParseGamesAndIdleMarkers(string gamesArg, string minutesArg) {
		string[] gameStrings = gamesArg.Split(',');
		string[] minuteStrings = minutesArg.Split(',');

		if (gameStrings.Length > 32) {
			return (null, null, null, "Too many games specified! Maximum is 32 games.");
		}

		(gameStrings, minuteStrings, List<uint> idleGames) = ExtractIdleMarkers(gameStrings, minuteStrings);

		List<uint> gameIds = [];
		foreach (string game in gameStrings) {
			if (!uint.TryParse(game, out uint gameId)) {
				return (null, null, null, $"Invalid game ID: {game}");
			}
			gameIds.Add(gameId);
		}

		return (gameIds, idleGames, minuteStrings, null);
	}

	private static (string[] GameStrings, string[] MinuteStrings, List<uint> IdleGames) ExtractIdleMarkers(string[] gameStrings, string[] minuteStrings) {
		List<uint> idleGames = [];

		if (minuteStrings.Length == 1 && minuteStrings[0] == "*") {
			// All games after the first are idle games
			for (int i = 1; i < gameStrings.Length; i++) {
				idleGames.Add(uint.Parse(gameStrings[i], CultureInfo.InvariantCulture));
			}
			return ([gameStrings[0]], minuteStrings, idleGames);
		}

		if (minuteStrings.Length != gameStrings.Length) {
			return (gameStrings, minuteStrings, idleGames);
		}

		int starIndex = Array.IndexOf(minuteStrings, "*");
		if (starIndex < 0) {
			return (gameStrings, minuteStrings, idleGames);
		}

		// All games from the star onward are idle games
		for (int i = starIndex; i < gameStrings.Length; i++) {
			idleGames.Add(uint.Parse(gameStrings[i], CultureInfo.InvariantCulture));
		}
		return ([.. gameStrings.Take(starIndex)], [.. minuteStrings.Take(starIndex)], idleGames);
	}

	private static (List<uint>? Minutes, string? Error) ParseDurations(string[] minuteStrings, int gameCount) {
		if (minuteStrings.Length == 1 && gameCount > 0) {
			if (!DurationParser.TryParse(minuteStrings[0], out uint minuteValue) || minuteValue == 0) {
				return (null, $"Invalid duration: {minuteStrings[0]} (use MM, HH:MM, DD:HH:MM, or 10h45m)");
			}
			return ([.. Enumerable.Repeat(minuteValue, gameCount)], null);
		}

		if (minuteStrings.Length == 0) {
			return (null, "Please provide at least one duration value.");
		}

		List<uint> minutes = [];
		foreach (string min in minuteStrings) {
			if (!DurationParser.TryParse(min, out uint minuteValue) || minuteValue == 0) {
				return (null, $"Invalid duration: {min} (use MM, HH:MM, DD:HH:MM, or 10h45m)");
			}
			minutes.Add(minuteValue);
		}

		while (minutes.Count < gameCount) {
			minutes.Add(minutes[^1]);
		}

		if (minutes.Count > gameCount) {
			minutes = minutes.Take(gameCount).ToList();
		}

		return (minutes, null);
	}

	private static async Task<string?> ScheduleTimedPlayForBotsAsync(
		HashSet<Bot> bots,
		List<uint> gameIds,
		List<uint> minutes,
		List<uint> idleGames,
		bool sequentialMode,
		uint? delayMinutes
	) {
		int botIndex = 0;
		foreach (Bot targetBot in bots) {
			// When scheduling for multiple bots, delay so ASF can process each Play() independently.
			if (bots.Count > 1 && botIndex > 0) {
				const int DelayBetweenBotsMs = 2000;
				LogGenericDebug($"TimedPlay: Waiting {DelayBetweenBotsMs}ms before scheduling bot {targetBot.BotName} ({botIndex + 1}/{bots.Count}) so each bot is treated independently.");
				await Task.Delay(DelayBetweenBotsMs).ConfigureAwait(false);
			}
			botIndex++;

			if (ASFTimedPlay.Config == null) {
				return "Internal error: Config is null";
			}

			DateTime now = DateTime.UtcNow;
			DateTime? startAtUtc = delayMinutes is uint d ? now.AddMinutes(d) : null;

			TimedPlayEntry entry = new() {
				GameMinutes = gameIds.ToDictionary(
					gameId => gameId,
					gameId => minutes[gameIds.IndexOf(gameId)]
				),
				IdleGameIds = [.. idleGames],
				// When delaying, LastUpdate matches StartAtUtc so a later restart only charges time after the scheduled start
				LastUpdate = startAtUtc ?? now,
				SequentialMode = sequentialMode,
				StartAtUtc = startAtUtc
			};

			bool lockTaken = false;
			try {
				await ASFTimedPlay.ConfigLock.WaitAsync().ConfigureAwait(false);
				lockTaken = true;

				ASFTimedPlay.Config.TimedPlayGames[targetBot.BotName] = entry;
				await ASFTimedPlay.SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
				await ASFTimedPlay.ScheduleGames(targetBot, entry).ConfigureAwait(false);
			} finally {
				if (lockTaken) {
					_ = ASFTimedPlay.ConfigLock.Release();
				}
			}
		}

		return null;
	}

	private static string FormatSuccessMessage(List<uint> gameIds, List<uint> minutes, List<uint> idleGames, bool sequentialMode, uint? delayMinutes) {
		string gamesInfo = string.Join(", ", gameIds.Select((id, index) => $"{id} for {minutes[index]} minutes"));
		if (idleGames.Count > 0) {
			gamesInfo += $", {string.Join(",", idleGames)} will be idled after completion";
		}
		if (sequentialMode) {
			gamesInfo += " (sequential)";
		}

		if (delayMinutes is uint delay) {
			return $"Scheduled: {gamesInfo}, starts in {delay} minutes";
		}

		return $"Now playing: {gamesInfo}";
	}
}
