using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ArchiSteamFarm.Helpers.Json;
using ArchiSteamFarm.Steam;
using static ASFTimedPlay.ASFTimedPlay;
using static ASFTimedPlay.Utils;
using Timer = System.Threading.Timer;

namespace ASFTimedPlay.Commands;

internal static class CommandHelpers {
	public static async Task<string?> HandleStopCommand(Bot bot, bool stopIdleGame = true, bool stopTimedPlayGames = true) {
		if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? entry) != true || entry == null) {
			return bot.Commands.FormatBotResponse("No active games found");
		}

		HashSet<uint> idleGamesToResume = [];
		if (!stopIdleGame && stopTimedPlayGames && entry.IdleGameIds.Count > 0) {
			idleGamesToResume = [.. entry.IdleGameIds];
		}

		bool stoppedIdle = StopIdleGamesIfRequested(bot, entry, stopIdleGame);
		bool stoppedTimedPlay = await ClearTimedPlayIfRequestedAsync(bot, entry, stopTimedPlayGames).ConfigureAwait(false);

		if (stoppedIdle || stoppedTimedPlay) {
			await ApplyStopAftermathAsync(bot, entry, idleGamesToResume).ConfigureAwait(false);
		}

		return bot.Commands.FormatBotResponse(FormatStopMessage(stopIdleGame, stopTimedPlayGames, idleGamesToResume.Count > 0));
	}

	private static bool StopIdleGamesIfRequested(Bot bot, TimedPlayEntry entry, bool stopIdleGame) {
		if (!stopIdleGame || entry.IdleGameIds.Count == 0) {
			return false;
		}

		if (BotIdleModules.TryGetValue(bot, out IdleModule? module)) {
			module.StopIdling();
			module.Dispose();
			_ = BotIdleModules.Remove(bot);
			LogGenericDebug("Stopped and removed idle module");
		}
		entry.IdleGameIds.Clear();
		return true;
	}

	private static async Task<bool> ClearTimedPlayIfRequestedAsync(Bot bot, TimedPlayEntry entry, bool stopTimedPlayGames) {
		if (!stopTimedPlayGames || (entry.GameMinutes.Count == 0 && entry.StartAtUtc == null)) {
			return false;
		}

		entry.GameMinutes.Clear();
		entry.StartAtUtc = null;
		await ClearTimedPlayTimerStateAsync(bot).ConfigureAwait(false);
		return true;
	}

	private static async Task ClearTimedPlayTimerStateAsync(Bot bot) {
		if (Instance == null) {
			return;
		}

		if (Instance.ActiveTimers.TryGetValue(bot, out Timer? timer)) {
			await timer.DisposeAsync().ConfigureAwait(false);
			_ = Instance.ActiveTimers.Remove(bot);
			LogGenericDebug($"Cleared timer for bot {bot.BotName}");
		}

		_ = Instance.GameStartTimes.Remove(bot);
		_ = Instance.GameDurationMinutes.Remove(bot);
		_ = Instance.TimerPausedAt.Remove(bot);
		_ = Instance.TotalPausedDuration.Remove(bot);
		_ = Instance.ResumePlayIssued.Remove(bot);
		LogGenericDebug($"Cleared timer state for bot {bot.BotName}");
	}

	private static async Task ApplyStopAftermathAsync(Bot bot, TimedPlayEntry entry, HashSet<uint> idleGamesToResume) {
		entry.LastUpdate = DateTime.UtcNow;
		await SaveConfig().ConfigureAwait(false);

		if (entry.GameMinutes.Count > 0) {
			// Idle-only stop while timed play remains — reclaim the timed-play session
			await ScheduleGames(bot, entry).ConfigureAwait(false);
			return;
		}

		// Same path as natural completion: idle if configured, otherwise Actions.Resume()
		await ReturnToNormalOrIdleAsync(
			bot,
			idleGamesToResume.Count > 0 ? idleGamesToResume : null
		).ConfigureAwait(false);
	}

	private static string FormatStopMessage(bool stopIdleGame, bool stopTimedPlayGames, bool resumedIdling) =>
		(stopIdleGame, stopTimedPlayGames) switch {
			(true, true) => "Stopped all games and idling",
			(true, false) => "Stopped idling games",
			(false, true) when resumedIdling => "Stopped timed play and resumed idling",
			(false, true) => "Stopped timed play",
			_ => "No changes made"
		};

	public static Task<string?> HandleStatusCommand(Bot bot) {
		if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? entry) != true || entry == null) {
			return Task.FromResult<string?>(bot.Commands.FormatBotResponse("No active timed play or idle games"));
		}

		List<string> statusParts = [];
		AppendTimedPlayStatus(bot, entry, statusParts);
		AppendIdleStatus(bot, entry, statusParts);

		if (statusParts.Count == 0) {
			return Task.FromResult<string?>(bot.Commands.FormatBotResponse("No active timed play or idle games"));
		}

		return Task.FromResult<string?>(bot.Commands.FormatBotResponse(string.Join(" | ", statusParts)));
	}

	private static void AppendTimedPlayStatus(Bot bot, TimedPlayEntry entry, List<string> statusParts) {
		if (entry.GameMinutes.Count == 0) {
			return;
		}

		if (entry.IsWaitingToStart && entry.StartAtUtc is DateTime startAt) {
			int startsInMinutes = Math.Max(0, (int) Math.Ceiling((startAt - DateTime.UtcNow).TotalMinutes));
			string games = string.Join(", ", entry.GameMinutes.Select(kvp => $"{kvp.Key} ({kvp.Value} min)"));
			statusParts.Add($"Scheduled: {games}");
			statusParts.Add($"Starts in {startsInMinutes} min");
			statusParts.Add(entry.SequentialMode ? "Mode: sequential" : "Mode: concurrent");
			return;
		}

		(bool hasTimer, bool inPausedState) = EvaluateStatusPlayState(bot, entry);
		statusParts.Add($"Playing: {FormatGamesRemainingStatus(entry, inPausedState)}");
		statusParts.Add(FormatTimerStatus(hasTimer, inPausedState));
		statusParts.Add(entry.SequentialMode ? "Mode: sequential" : "Mode: concurrent");
	}

	/// <summary>
	/// Same rules as the timer: never ACTIVE when offline / playing not possible, or while waiting to reclaim after pause.
	/// CurrentGamesFarmingReadOnly is only set by ASF automatic farming, not by our Play().
	/// </summary>
	private static (bool HasTimer, bool InPausedState) EvaluateStatusPlayState(Bot bot, TimedPlayEntry entry) {
		var currentFarming = bot.CardsFarmer.CurrentGamesFarmingReadOnly;
		bool allOurGamesInFarming = entry.GameMinutes.Keys.All(g => currentFarming.Any(c => c.AppID == g));
		bool canPlay = bot.IsConnectedAndLoggedOn && bot.IsPlayingPossible;
		bool farmingConflict = currentFarming.Count > 0 && !allOurGamesInFarming;
		bool isPaused = Instance?.TimerPausedAt.ContainsKey(bot) == true;
		bool resumeIssued = Instance?.ResumePlayIssued.Contains(bot) == true;
		bool actuallyPlayingRightNow = canPlay && !farmingConflict && (!isPaused || resumeIssued);
		bool hasTimer = Instance?.ActiveTimers.ContainsKey(bot) == true;
		bool inPausedState = isPaused || (hasTimer && !actuallyPlayingRightNow);
		return (hasTimer, inPausedState);
	}

	private static string FormatGamesRemainingStatus(TimedPlayEntry entry, bool inPausedState) {
		// When paused, show raw remaining (time does not count). When playing, apply wall-clock correction.
		if (inPausedState) {
			return string.Join(", ", entry.GameMinutes.Select(kvp => $"{kvp.Key} ({kvp.Value} min remaining, paused)"));
		}

		double elapsedSinceUpdate = (DateTime.UtcNow - entry.LastUpdate).TotalMinutes;
		return string.Join(", ", entry.GameMinutes.Select(kvp => {
			uint effectiveRemaining = (uint) Math.Max(0, (int) kvp.Value - (int) Math.Floor(elapsedSinceUpdate));
			return $"{kvp.Key} ({effectiveRemaining} minutes remaining)";
		}));
	}

	private static string FormatTimerStatus(bool hasTimer, bool inPausedState) {
		if (!hasTimer) {
			return "Timer: INACTIVE";
		}

		return inPausedState ? "Timer: PAUSED (time not counting)" : "Timer: ACTIVE";
	}

	private static void AppendIdleStatus(Bot bot, TimedPlayEntry entry, List<string> statusParts) {
		if (entry.IdleGameIds.Count == 0) {
			return;
		}

		bool isIdling = BotIdleModules.TryGetValue(bot, out IdleModule? module) && module != null;
		statusParts.Add($"Idle games: {string.Join(",", entry.IdleGameIds)} ({(isIdling ? "ACTIVE" : "INACTIVE")})");
	}

	public static async Task<string?> HandleDebugCommand(Bot bot) {
		Version? version = typeof(CommandHelpers).Assembly.GetName().Version;
		string versionStr = version?.ToString(3) ?? "?.?.?";
		string configPath = ConfigPath;
		bool configExists = File.Exists(configPath);

		string configJson;
		await ConfigLock.WaitAsync().ConfigureAwait(false);
		try {
			configJson = Config != null ? Config.ToJsonText(true) : "null";
		} finally {
			_ = ConfigLock.Release();
		}

		int activeTimerCount = Instance?.ActiveTimers.Count ?? 0;
		int botsWithEntries = Config?.TimedPlayGames.Count ?? 0;
		string botNames = Config?.TimedPlayGames.Count > 0
			? string.Join(", ", Config.TimedPlayGames.Keys)
			: "(none)";

		string debug = string.Join(
			"\n",
			"[ASFTimedPlay Debug]",
			$"Version: {versionStr}",
			$"Config path: {configPath}",
			$"Config file exists: {configExists}",
			$"Active timers: {activeTimerCount} | Bots with entries: {botsWithEntries} ({botNames})",
			"--- Config JSON ---",
			configJson
		);

		return bot.Commands.FormatBotResponse(debug);
	}
}
