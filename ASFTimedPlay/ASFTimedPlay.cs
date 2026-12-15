using System;
using System.Collections.Generic;
using System.Composition;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Helpers.Json;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Storage;
using ArchiSteamFarm.Web.GitHub.Data;
using JetBrains.Annotations;
using SteamKit2;
using static ASFTimedPlay.Utils;

namespace ASFTimedPlay;

#pragma warning disable CA1812 // ASF uses this class during runtime
#pragma warning disable S101 // Types should be named in PascalCase — ASF is the product acronym; name matches plugin/repo
[Export(typeof(IPlugin))]
[UsedImplicitly]
[SuppressMessage("Major Code Smell", "S101:Types should be named in PascalCase", Justification = "ASF is the ArchiSteamFarm product acronym; class name matches the plugin/repo.")]
// ReSharper disable once InconsistentNaming
internal sealed class ASFTimedPlay
	: IGitHubPluginUpdates,
		IAsyncDisposable,
		IBotCommand,
		IBot,
		IBotConnection {
	private const int MinimumSupportedAsfMajor = 7;

	public string Name => nameof(ASFTimedPlay);
	public string RepositoryName => "UpDownLeftDie/ASFTimedPlay";
	public Version Version =>
		typeof(ASFTimedPlay).Assembly.GetName().Version
		?? throw new InvalidOperationException(nameof(Version));

	internal static ASFTimedPlay? Instance { get; set; }
	internal readonly Dictionary<Bot, Timer> ActiveTimers = [];
	internal static readonly Dictionary<Bot, IdleModule> BotIdleModules = [];
	public static TimedPlayConfig? Config { get; private set; }

	// Wall-clock timing: per-game start/duration for concurrent play; total paused time (so long runs are exact)
	internal readonly Dictionary<Bot, Dictionary<uint, DateTime>> GameStartTimes = [];
	internal readonly Dictionary<Bot, Dictionary<uint, uint>> GameDurationMinutes = [];
	internal readonly Dictionary<Bot, TimeSpan> TotalPausedDuration = [];

	private const string ConfigFile = "ASFTimedPlay.json";
	internal static readonly string ConfigPath = Path.Combine(
		Path.GetDirectoryName(typeof(ASFTimedPlay).Assembly.Location) ?? "",
		ConfigFile
	);
	internal static readonly SemaphoreSlim ConfigLock = new(1, 1);

	internal readonly Dictionary<Bot, DateTime> TimerPausedAt = [];
	// After an interruption, empty CurrentGamesFarmingReadOnly is not proof we are playing — only a
	// reclaim Play() while the account is free again. Tracks that we already issued that reclaim.
	internal readonly HashSet<Bot> ResumePlayIssued = [];

	private const int IdleResumeIntervalMinutes = 2;
	private Timer? IdleResumeTimer;

	public ASFTimedPlay() => Instance = this;

	private static async Task LoadConfig() {
		LogGenericDebug("Starting LoadConfig");

		if (!File.Exists(ConfigPath)) {
			LogGenericDebug($"Config file not found at path: {ConfigPath}");
			LogGenericDebug("Creating new TimedPlayConfig object");

			Config = new TimedPlayConfig { TimedPlayGames = [] };

			LogGenericDebug("About to save new config file");
			// Don't need lock for initial file creation
			string json = Config.ToJsonText(true);
			await File.WriteAllTextAsync(ConfigPath, json).ConfigureAwait(false);
			LogGenericDebug($"Config properties - TimedPlayGames count: {Config.TimedPlayGames?.Count}");
			return;
		}

		await ConfigLock.WaitAsync().ConfigureAwait(false);
		try {
			LogGenericDebug("Reading existing config file");
			string json = await File.ReadAllTextAsync(ConfigPath).ConfigureAwait(false);
			Config = json.ToJsonObject<TimedPlayConfig>();

			if (Config == null) {
				throw new InvalidOperationException("Failed to deserialize config");
			}

			// Ensure required collections exist (handles empty {} or old config format)
			Config.TimedPlayGames ??= [];
			foreach (TimedPlayEntry entry in Config.TimedPlayGames.Values) {
				entry.GameMinutes ??= [];
				entry.IdleGameIds ??= [];
			}

			LogGenericDebug("Config loaded successfully");
		} catch (Exception ex) {
			LogGenericError($"Error loading config: {ex}");
			throw;
		} finally {
			_ = ConfigLock.Release();
			LogGenericDebug("LoadConfig completed");
		}
	}

	internal static async Task SaveConfig(bool lockAlreadyHeld = false) {
		LogGenericDebug("Entering SaveConfig");
		if (Config == null) {
			LogGenericError("Cannot save: Config is null");
			return;
		}

		// Compare with existing file content
		string newJson = Config.ToJsonText(true);
		if (File.Exists(ConfigPath) && await File.ReadAllTextAsync(ConfigPath).ConfigureAwait(false) == newJson) {
			LogGenericDebug("Skipping save: No changes detected");
			return;
		}

		bool lockTaken = false;
		try {
			if (!lockAlreadyHeld) {
				LogGenericDebug("Waiting for ConfigLock");
				using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
				await ConfigLock.WaitAsync(cts.Token).ConfigureAwait(false);
				lockTaken = true;
				LogGenericDebug("Acquired ConfigLock");
			}

			// Remove any empty entries
			foreach (string? botName in Config.TimedPlayGames.Keys.ToList()) {
				TimedPlayEntry entry = Config.TimedPlayGames[botName];
				if (entry.GameMinutes.Count == 0 && entry.IdleGameIds.Count == 0) {
					_ = Config.TimedPlayGames.Remove(botName);
				}
			}

			string json = Config.ToJsonText(true);
			LogGenericDebug($"Saving config: {json}");
			await File.WriteAllTextAsync(ConfigPath, json).ConfigureAwait(false);
			LogGenericDebug("File write completed successfully");
		} catch (OperationCanceledException) {
			LogGenericError("Timeout waiting for ConfigLock");
			throw new TimeoutException("Failed to acquire ConfigLock within 5 seconds");
		} catch (Exception ex) {
			LogGenericError($"Error in SaveConfig: {ex.Message}\nStack trace: {ex.StackTrace}");
			throw;
		} finally {
			if (lockTaken) {
				_ = ConfigLock.Release();
				LogGenericDebug("Released ConfigLock");
			}
		}
	}

	internal static async Task ScheduleGames(Bot bot, TimedPlayEntry entry) =>
		await ScheduleGamesImpl(bot, entry).ConfigureAwait(false);

	private const int MaxConcurrentGames = 32;

	private static async Task ScheduleGamesImpl(Bot bot, TimedPlayEntry entry) {
		try {
			LogGenericDebug($"ScheduleGamesImpl started for bot {bot.BotName} (IsConnectedAndLoggedOn={bot.IsConnectedAndLoggedOn})");

			// Dispose any existing timer for this bot (play timer or delay-start wait)
			if (Instance != null && Instance.ActiveTimers.TryGetValue(bot, out Timer? existingTimer)) {
				await existingTimer.DisposeAsync().ConfigureAwait(false);
				_ = Instance.ActiveTimers.Remove(bot);
			}

			if (entry.IsWaitingToStart) {
				await ArmDelayStartTimerAsync(bot, entry).ConfigureAwait(false);
				return;
			}

			// Past-due or cleared StartAtUtc — ensure it is cleared before play starts
			if (entry.StartAtUtc != null) {
				entry.StartAtUtc = null;
			}

			// Stop any currently running games (only affects this bot)
			(bool stopSuccess, string stopMessage) = await bot.Actions.Play([]).ConfigureAwait(false);
			LogGenericDebug($"ScheduleGames {bot.BotName}: Stop result: {stopSuccess}. {stopMessage}");

			// Build set of games to play (concurrent up to 32, or single game when SequentialMode)
			int take = entry.SequentialMode ? 1 : MaxConcurrentGames;
			List<uint> gamesToPlay = entry.GameMinutes
				.Where(x => x.Value > 0)
				.Take(take)
				.Select(x => x.Key)
				.ToList();

			if (gamesToPlay.Count == 0) {
				await ReturnToNormalOrIdleAsync(bot, entry.IdleGameIds).ConfigureAwait(false);
				return;
			}

			// Initialize per-game wall-clock state (fresh window from remaining minutes)
			DateTime now = DateTime.UtcNow;
			if (Instance != null) {
				Instance.GameStartTimes[bot] = gamesToPlay.ToDictionary(id => id, _ => now);
				Instance.GameDurationMinutes[bot] = gamesToPlay.ToDictionary(id => id, id => entry.GameMinutes[id]);
				Instance.TotalPausedDuration[bot] = TimeSpan.Zero;
				_ = Instance.TimerPausedAt.Remove(bot);
				_ = Instance.ResumePlayIssued.Remove(bot);
			}

			// Single timer for all games: first tick in 1 minute, then every minute
			TimeSpan dueTime = TimeSpan.FromMinutes(1);
			Timer? playTimer = null;
			try {
				playTimer = new Timer(
					async _ => await TimerCallback(bot).ConfigureAwait(false),
					null,
					dueTime,
					TimeSpan.FromMinutes(1)
				);
				if (Instance != null) {
					Instance.ActiveTimers[bot] = playTimer;
					playTimer = null; // ownership transferred
				}
			} finally {
				if (playTimer != null) {
					await playTimer.DisposeAsync().ConfigureAwait(false);
				}
			}

			// Start playing game(s) for this bot only (each bot is independent)
			HashSet<uint> set = [.. gamesToPlay];
			LogGenericDebug(entry.SequentialMode
				? $"ScheduleGames {bot.BotName}: Starting 1 game (sequential): {string.Join(",", set)}"
				: $"ScheduleGames {bot.BotName}: Starting {set.Count} game(s) concurrently: {string.Join(",", set)}");
			(bool success, string message) = await bot.Actions.Play(set).ConfigureAwait(false);
			string currentFarming = string.Join(",", bot.CardsFarmer.CurrentGamesFarmingReadOnly.Select(c => c.AppID));
			LogGenericDebug($"ScheduleGames {bot.BotName}: Play result: {success}. {message}. CurrentGamesFarmingReadOnly after Play: [{currentFarming}]");

			if (!success) {
				if (Instance != null) {
						_ = Instance.GameStartTimes.Remove(bot);
						_ = Instance.GameDurationMinutes.Remove(bot);
						_ = Instance.TotalPausedDuration.Remove(bot);
						if (Instance.ActiveTimers.TryGetValue(bot, out Timer? t)) {
						await t.DisposeAsync().ConfigureAwait(false);
						_ = Instance.ActiveTimers.Remove(bot);
					}
				}
				throw new InvalidOperationException($"Failed to start games: {message}");
			}
		} catch (Exception ex) {
			LogGenericError($"Error in ScheduleGamesImpl: {ex}");
			throw;
		}
	}

	/// <summary>
	/// Registers a one-shot wait on <see cref="ActiveTimers"/> so <c>!timedplay stop</c> cancels it.
	/// Does not call <c>Play()</c> or start the play clock.
	/// </summary>
	private static async Task ArmDelayStartTimerAsync(Bot bot, TimedPlayEntry entry) {
		if (entry.StartAtUtc is not DateTime startAt) {
			return;
		}

		TimeSpan wait = startAt - DateTime.UtcNow;
		if (wait <= TimeSpan.Zero) {
			entry.StartAtUtc = null;
			entry.LastUpdate = DateTime.UtcNow;
			await ScheduleGamesImpl(bot, entry).ConfigureAwait(false);
			return;
		}

		LogGenericInfo(
			$"Delaying start for {bot.BotName} until {startAt:u} ({wait.TotalMinutes:F1} min remaining); play time not counting yet"
		);

		Timer? delayTimer = null;
		try {
			delayTimer = new Timer(
				async _ => await OnDelayStartElapsedAsync(bot).ConfigureAwait(false),
				null,
				wait,
				Timeout.InfiniteTimeSpan
			);
			if (Instance != null) {
				Instance.ActiveTimers[bot] = delayTimer;
				delayTimer = null;
			}
		} finally {
			if (delayTimer != null) {
				await delayTimer.DisposeAsync().ConfigureAwait(false);
			}
		}
	}

	private static async Task OnDelayStartElapsedAsync(Bot bot) {
		try {
			if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? entry) != true || entry == null) {
				return;
			}

			await ConfigLock.WaitAsync().ConfigureAwait(false);
			try {
				if (!Config.TimedPlayGames.TryGetValue(bot.BotName, out entry) || entry == null) {
					return;
				}

				entry.StartAtUtc = null;
				entry.LastUpdate = DateTime.UtcNow;
				await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
			} finally {
				_ = ConfigLock.Release();
			}

			LogGenericInfo($"Delay elapsed for {bot.BotName}; starting timed play");
			await ScheduleGamesImpl(bot, entry).ConfigureAwait(false);
		} catch (Exception ex) {
			LogGenericError($"Error after delay start for {bot.BotName}: {ex}");
		}
	}

	private readonly record struct PlayState(bool CanPlay, bool FarmingConflict, bool IsPaused, bool ResumeIssued, bool IsPlayingOurSet);

	private static async Task TimerCallback(Bot bot) {
		if (Instance == null) {
			return;
		}

		// If config no longer has this bot (e.g. finished or stop command), stop timer and clear state so we don't keep playing
		if (Config?.TimedPlayGames?.ContainsKey(bot.BotName) != true && Instance.GameStartTimes.ContainsKey(bot)) {
			await CleanupTimerAndState(bot).ConfigureAwait(false);
			return;
		}

		if (!Instance.GameStartTimes.TryGetValue(bot, out Dictionary<uint, DateTime>? startTimes) ||
		    !Instance.GameDurationMinutes.TryGetValue(bot, out Dictionary<uint, uint>? durations)) {
			return;
		}

		HashSet<uint> currentSet = [.. startTimes.Keys];
		PlayState playState = EvaluatePlayState(bot, currentSet);
		if (!playState.IsPlayingOurSet) {
			await HandleNotPlayingOurSetAsync(bot, currentSet, playState).ConfigureAwait(false);
			return;
		}

		ClearPauseStateOnResume(bot);

		double pausedMinutes = Instance.TotalPausedDuration.TryGetValue(bot, out TimeSpan paused) ? paused.TotalMinutes : 0;
		(List<uint> completed, Dictionary<uint, uint> remainingByGame) = ComputeRemaining(currentSet, startTimes, durations, pausedMinutes);

		if (completed.Count == 0) {
			await PersistRemainingAsync(bot, remainingByGame).ConfigureAwait(false);
			return;
		}

		await HandleGameCompletionsAsync(bot, completed, remainingByGame).ConfigureAwait(false);
	}

	/// <summary>
	/// Per ASF: when an account is in use elsewhere, ASF shows it as offline (IsConnectedAndLoggedOn = false)
	/// and/or IsPlayingPossible = false. Never count down in those states.
	/// CurrentGamesFarmingReadOnly is only set by ASF automatic farming, not by our Play().
	/// While paused, empty farming alone is not enough — require a reclaim Play() (ResumePlayIssued).
	/// </summary>
	private static PlayState EvaluatePlayState(Bot bot, HashSet<uint> currentSet) {
		ASFTimedPlay instance = Instance ?? throw new InvalidOperationException(nameof(Instance));
		bool canPlay = bot.IsConnectedAndLoggedOn && bot.IsPlayingPossible;
		var currentFarming = bot.CardsFarmer.CurrentGamesFarmingReadOnly;
		bool allOurGamesInFarming = currentSet.All(g => currentFarming.Any(c => c.AppID == g));
		bool farmingConflict = currentFarming.Count > 0 && !allOurGamesInFarming;
		bool isPaused = instance.TimerPausedAt.ContainsKey(bot);
		bool resumeIssued = instance.ResumePlayIssued.Contains(bot);
		bool isPlayingOurSet = canPlay && !farmingConflict && (!isPaused || resumeIssued);
		return new PlayState(canPlay, farmingConflict, isPaused, resumeIssued, isPlayingOurSet);
	}

	private static async Task HandleNotPlayingOurSetAsync(Bot bot, HashSet<uint> currentSet, PlayState playState) {
		ASFTimedPlay instance = Instance ?? throw new InvalidOperationException(nameof(Instance));
		var currentFarming = bot.CardsFarmer.CurrentGamesFarmingReadOnly;
		LogGenericDebug(
			$"TimerCallback {bot.BotName}: isPlayingOurSet=false. IsConnectedAndLoggedOn={bot.IsConnectedAndLoggedOn}, IsPlayingPossible={bot.IsPlayingPossible}, farmingConflict={playState.FarmingConflict}, resumeIssued={playState.ResumeIssued}, expected games=[{string.Join(",", currentSet)}], CurrentGamesFarmingReadOnly=[{string.Join(",", currentFarming.Select(c => c.AppID))}]");

		if (instance.TimerPausedAt.ContainsKey(bot)) {
			await ContinuePausedTickAsync(bot).ConfigureAwait(false);
		} else {
			await EnterPausedStateAsync(bot, currentSet).ConfigureAwait(false);
		}

		if (!playState.CanPlay) {
			// Account offline or playing blocked (user on another machine) — wait quietly.
			_ = instance.ResumePlayIssued.Remove(bot);
			return;
		}

		if (playState.ResumeIssued) {
			return;
		}

		// Account is free again (or ASF farming conflicted). Reclaim once; do not clear
		// TimerPausedAt until the next tick observes canPlay without farming conflict.
		(bool resumeSuccess, string resumeMsg) = await bot.Actions.Play(currentSet).ConfigureAwait(false);
		LogGenericDebug($"TimerCallback {bot.BotName}: reclaim Play result: {resumeSuccess}. {resumeMsg}");
		if (resumeSuccess) {
			_ = instance.ResumePlayIssued.Add(bot);
		}
	}

	private static async Task ContinuePausedTickAsync(Bot bot) {
		ASFTimedPlay instance = Instance ?? throw new InvalidOperationException(nameof(Instance));
		if (!instance.TimerPausedAt.TryGetValue(bot, out DateTime pausedAt)) {
			return;
		}

		instance.TotalPausedDuration[bot] += DateTime.UtcNow - pausedAt;
		instance.TimerPausedAt[bot] = DateTime.UtcNow;
		// Do not call Play() every paused tick — that restarts Steam sessions and can flicker
		// IsPlayingPossible, re-triggering first-pause +1 min compensation.
		// Keep LastUpdate fresh while paused so a later wall-clock correction (process
		// restart) does not treat offline/blocked time as played time.
		await ConfigLock.WaitAsync().ConfigureAwait(false);
		try {
			if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? pausedEntry) == true) {
				pausedEntry.LastUpdate = DateTime.UtcNow;
				await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
			}
		} finally {
			_ = ConfigLock.Release();
		}
	}

	private static async Task EnterPausedStateAsync(Bot bot, HashSet<uint> currentSet) {
		ASFTimedPlay instance = Instance ?? throw new InvalidOperationException(nameof(Instance));
		// First time pausing: we may have counted up to 1 minute while they were already on another machine. Add 1 min back to err on the side of caution.
		instance.TimerPausedAt[bot] = DateTime.UtcNow;
		_ = instance.ResumePlayIssued.Remove(bot);
		LogGenericDebug($"Timer paused for bot {bot.BotName} at {DateTime.UtcNow}");

		await ConfigLock.WaitAsync().ConfigureAwait(false);
		try {
			if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? currentEntry) != true || currentEntry == null) {
				return;
			}

			foreach (uint gameId in currentSet) {
				if (currentEntry.GameMinutes.TryGetValue(gameId, out uint remaining)) {
					currentEntry.GameMinutes[gameId] = remaining + 1;
				}
				// Keep in-memory duration in sync so wall-clock remaining is correct when we resume
				if (instance.GameDurationMinutes.TryGetValue(bot, out Dictionary<uint, uint>? durs) && durs.TryGetValue(gameId, out uint dur)) {
					durs[gameId] = dur + 1;
				}
			}
			currentEntry.LastUpdate = DateTime.UtcNow;
			await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
			LogGenericDebug($"Added 1 minute to remaining for {bot.BotName} (pause compensation)");
		} finally {
			_ = ConfigLock.Release();
		}
	}

	private static void ClearPauseStateOnResume(Bot bot) {
		ASFTimedPlay instance = Instance ?? throw new InvalidOperationException(nameof(Instance));
		if (!instance.TimerPausedAt.TryGetValue(bot, out DateTime resumedPausedAt)) {
			return;
		}

		instance.TotalPausedDuration[bot] = instance.TotalPausedDuration.TryGetValue(bot, out TimeSpan soFar)
			? soFar + (DateTime.UtcNow - resumedPausedAt)
			: DateTime.UtcNow - resumedPausedAt;
		_ = instance.TimerPausedAt.Remove(bot);
		_ = instance.ResumePlayIssued.Remove(bot);
		LogGenericDebug($"Timer resumed for bot {bot.BotName}");
	}

	private static (List<uint> Completed, Dictionary<uint, uint> RemainingByGame) ComputeRemaining(
		HashSet<uint> currentSet,
		Dictionary<uint, DateTime> startTimes,
		Dictionary<uint, uint> durations,
		double pausedMinutes
	) {
		List<uint> completed = [];
		Dictionary<uint, uint> remainingByGame = [];

		foreach (uint gameId in currentSet) {
			if (!startTimes.TryGetValue(gameId, out DateTime startTime) || !durations.TryGetValue(gameId, out uint durationMinutes)) {
				continue;
			}
			double elapsedMinutes = (DateTime.UtcNow - startTime).TotalMinutes;
			double effectiveElapsed = Math.Max(0, elapsedMinutes - pausedMinutes);
			uint remaining = (uint) Math.Max(0, (int) durationMinutes - (int) Math.Floor(effectiveElapsed));
			remainingByGame[gameId] = remaining;
			if (remaining == 0) {
				completed.Add(gameId);
			}
		}

		return (completed, remainingByGame);
	}

	private static async Task PersistRemainingAsync(Bot bot, Dictionary<uint, uint> remainingByGame) {
		await ConfigLock.WaitAsync().ConfigureAwait(false);
		try {
			if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? currentEntry) != true || currentEntry == null) {
				return;
			}

			foreach (KeyValuePair<uint, uint> kv in remainingByGame) {
				currentEntry.GameMinutes[kv.Key] = kv.Value;
			}
			currentEntry.LastUpdate = DateTime.UtcNow;
			await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
			LogGenericDebug($"Updated remaining for {bot.BotName}: {string.Join(", ", remainingByGame.Select(k => $"{k.Key}={k.Value}m"))}");
		} finally {
			_ = ConfigLock.Release();
		}
	}

	private static async Task HandleGameCompletionsAsync(
		Bot bot,
		List<uint> completed,
		Dictionary<uint, uint> remainingByGame
	) {
		await ConfigLock.WaitAsync().ConfigureAwait(false);
		try {
			if (Instance == null || Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? currentEntry) != true || currentEntry == null) {
				await CleanupTimerAndState(bot).ConfigureAwait(false);
				return;
			}

			ASFTimedPlay instance = Instance;
			_ = instance.TotalPausedDuration.Remove(bot);
			_ = instance.TimerPausedAt.Remove(bot);
			_ = instance.ResumePlayIssued.Remove(bot);

			foreach (uint gameId in completed) {
				if (instance.GameStartTimes.TryGetValue(bot, out Dictionary<uint, DateTime>? starts)) {
					_ = starts.Remove(gameId);
				}
				if (instance.GameDurationMinutes.TryGetValue(bot, out Dictionary<uint, uint>? durs)) {
					_ = durs.Remove(gameId);
				}
				currentEntry.GameMinutes.Remove(gameId);
				await HandleGameCompletion(bot, gameId, lockAlreadyHeld: true).ConfigureAwait(false);
				LogGenericDebug($"Game {gameId} completed for {bot.BotName}");
			}

			foreach (KeyValuePair<uint, uint> kv in remainingByGame) {
				if (completed.Contains(kv.Key)) {
					continue;
				}
				currentEntry.GameMinutes[kv.Key] = kv.Value;
			}
			currentEntry.LastUpdate = DateTime.UtcNow;
			await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);

			HashSet<uint> newSet = instance.GameStartTimes.TryGetValue(bot, out Dictionary<uint, DateTime>? remainingStarts) && remainingStarts.Count > 0
				? [.. remainingStarts.Keys]
				: [];

			if (newSet.Count > 0) {
				(bool success, string message) = await bot.Actions.Play(newSet).ConfigureAwait(false);
				LogGenericDebug($"After completion, now playing {string.Join(",", newSet)}: {success}. {message}");
				return;
			}

			await FinishTimedPlaySessionAsync(bot, instance, currentEntry).ConfigureAwait(false);
		} finally {
			_ = ConfigLock.Release();
		}
	}

	private static async Task FinishTimedPlaySessionAsync(Bot bot, ASFTimedPlay instance, TimedPlayEntry currentEntry) {
		try {
			if (instance.ActiveTimers.TryGetValue(bot, out Timer? oldTimer)) {
				await oldTimer.DisposeAsync().ConfigureAwait(false);
				_ = instance.ActiveTimers.Remove(bot);
			}
			_ = instance.GameStartTimes.Remove(bot);
			_ = instance.GameDurationMinutes.Remove(bot);
		} finally {
			_ = instance.TotalPausedDuration.Remove(bot);
			_ = instance.TimerPausedAt.Remove(bot);
			_ = instance.ResumePlayIssued.Remove(bot);
		}

		if (currentEntry.SequentialMode && currentEntry.GameMinutes.Count > 0) {
			await ScheduleGamesImpl(bot, currentEntry).ConfigureAwait(false);
			return;
		}

		await ReturnToNormalOrIdleAsync(bot, currentEntry.IdleGameIds).ConfigureAwait(false);
	}

	/// <summary>
	/// Shared exit from plugin-controlled Play(): stop the current session, then either resume
	/// configured idle games or call Actions.Resume() so CardsFarmer leaves the paused state
	/// that Actions.Play() always sets. Used by timer completion, cleanup, and stop commands.
	/// </summary>
	internal static async Task ReturnToNormalOrIdleAsync(Bot bot, IReadOnlyCollection<uint>? idleGameIds = null) {
		ArgumentNullException.ThrowIfNull(bot);

		(bool stopSuccess, string stopMsg) = await bot.Actions.Play([]).ConfigureAwait(false);
		LogGenericDebug($"Stopped playing for {bot.BotName}: {stopSuccess}. {stopMsg}");

		HashSet<uint> idleIds;
		if (idleGameIds != null) {
			idleIds = [.. idleGameIds];
		} else if (Config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? entry) == true) {
			idleIds = [.. entry.IdleGameIds];
		} else {
			idleIds = [];
		}

		if (idleIds.Count > 0 && bot.IsConnectedAndLoggedOn) {
			if (!BotIdleModules.TryGetValue(bot, out IdleModule? module)) {
				module = new IdleModule(bot);
				BotIdleModules[bot] = module;
			}
			module.SetIdleGames(idleIds);
			LogGenericInfo($"No more timed play for {bot.BotName}, starting to idle {string.Join(",", idleIds)}");
			return;
		}

		(bool resumeSuccess, string resumeMsg) = bot.Actions.Resume();
		LogGenericInfo($"Timed play finished for {bot.BotName}: {resumeSuccess}. {resumeMsg}");
	}

	private static async Task CleanupTimerAndState(Bot bot) {
		if (Instance == null) {
			return;
		}
		ASFTimedPlay instance = Instance;
		if (instance.ActiveTimers.TryGetValue(bot, out Timer? timer)) {
			await timer.DisposeAsync().ConfigureAwait(false);
			_ = instance.ActiveTimers.Remove(bot);
			LogGenericDebug($"Cleaned up timer for {bot.BotName} (no config entry or early return)");
		}
		_ = instance.GameStartTimes.Remove(bot);
		_ = instance.GameDurationMinutes.Remove(bot);
		_ = instance.TotalPausedDuration.Remove(bot);
		_ = instance.TimerPausedAt.Remove(bot);
		_ = instance.ResumePlayIssued.Remove(bot);
		await ReturnToNormalOrIdleAsync(bot).ConfigureAwait(false);
	}

	/// <summary>
	/// Cold-start only: subtract wall-clock minutes since <see cref="TimedPlayEntry.LastUpdate"/>.
	/// Must not run across a live pause/disconnect — offline time is not playtime.
	/// Skips entries still waiting on a delayed start so the wait is not charged as play time.
	/// </summary>
	internal static void ApplyWallClockCorrectionToEntry(TimedPlayEntry entry) {
		if (entry.IsWaitingToStart) {
			return;
		}

		if (entry.StartAtUtc != null) {
			// Start time is past; treat as a normal session from LastUpdate (set to StartAtUtc when scheduled)
			entry.StartAtUtc = null;
		}

		if (entry.GameMinutes.Count == 0) {
			return;
		}

		double elapsedMinutes = (DateTime.UtcNow - entry.LastUpdate).TotalMinutes;
		if (elapsedMinutes <= 0) {
			return;
		}

		List<uint> toRemove = [];
		foreach (KeyValuePair<uint, uint> kvp in entry.GameMinutes) {
			uint remaining = (uint)Math.Max(0, (int)kvp.Value - (int)Math.Floor(elapsedMinutes));
			if (remaining == 0) {
				toRemove.Add(kvp.Key);
			} else {
				entry.GameMinutes[kvp.Key] = remaining;
			}
		}

		foreach (uint gameId in toRemove) {
			entry.GameMinutes.Remove(gameId);
		}

		entry.LastUpdate = DateTime.UtcNow;
		if (toRemove.Count > 0) {
			LogGenericDebug($"Wall-clock correction: removed {toRemove.Count} completed game(s), elapsed {elapsedMinutes:F0} min");
		}
	}

	private static async Task HandleGameCompletion(
		Bot bot,
		uint gameId,
		bool lockAlreadyHeld = false
	) {
		if (!lockAlreadyHeld) {
			await ConfigLock.WaitAsync().ConfigureAwait(false);
		}

		try {
			LogGenericDebug($"Handling completion for game {gameId} on bot {bot.BotName}");

			TimedPlayConfig? config = Config;
			if (config?.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? entry) == true
			    && entry != null
			    && entry.GameMinutes.Remove(gameId)) {
				LogGenericDebug($"Removed game {gameId} from remaining minutes");

				// Update LastUpdate time
				entry.LastUpdate = DateTime.UtcNow;

				// Config only here — ReturnToNormalOrIdleAsync (timer completion / stop) owns Play/Resume
				if (entry.GameMinutes.Count == 0 && entry.IdleGameIds.Count == 0) {
					LogGenericDebug(
						$"No remaining games and no idle games, removing from TimedPlayGames"
					);
					_ = config.TimedPlayGames.Remove(bot.BotName);
				}

				// Always save config when we modify it
				await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
			}
		} finally {
			if (!lockAlreadyHeld) {
				_ = ConfigLock.Release();
			}
		}
	}

	/// <summary>
	/// Refuse auto-update on unsupported ASF majors (this build targets ASF 7+).
	/// Returning null cancels the update for that ASF version; see
	/// https://github.com/JustArchiNET/ArchiSteamFarm/wiki/Plugins-development#igithubpluginupdates
	/// </summary>
	public Task<ReleaseAsset?> GetTargetReleaseAsset(
		Version asfVersion,
		string asfVariant,
		Version newPluginVersion,
		IReadOnlyCollection<ReleaseAsset> releaseAssets,
		CancellationToken cancellationToken = default
	) {
		ArgumentNullException.ThrowIfNull(asfVersion);
		ArgumentException.ThrowIfNullOrEmpty(asfVariant);
		ArgumentNullException.ThrowIfNull(newPluginVersion);

		if ((releaseAssets == null) || (releaseAssets.Count == 0)) {
			throw new ArgumentNullException(nameof(releaseAssets));
		}

		if (asfVersion.Major < MinimumSupportedAsfMajor) {
			LogGenericInfo(
				$"Skipping plugin update to {newPluginVersion}: ASF {asfVersion} is below minimum supported major {MinimumSupportedAsfMajor}"
			);

			return Task.FromResult<ReleaseAsset?>(null);
		}

		// Same preference order as ASF's default IGitHubPluginUpdates matcher for {Name}-V{Major}*.zip
		string[] candidates = [
			$"{Name}-V{asfVersion.Major}-{asfVersion.Minor}-{asfVersion.Build}-{asfVersion.Revision}.zip",
			$"{Name}-V{asfVersion.Major}-{asfVersion.Minor}-{asfVersion.Build}.zip",
			$"{Name}-V{asfVersion.Major}-{asfVersion.Minor}.zip",
			$"{Name}-V{asfVersion.Major}.zip",
			$"{Name}.zip",
		];

		foreach (string candidate in candidates) {
			ReleaseAsset? match = releaseAssets.FirstOrDefault(asset => asset.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase));
			if (match != null) {
				return Task.FromResult<ReleaseAsset?>(match);
			}
		}

		ReleaseAsset[] zips = [.. releaseAssets.Where(static asset => asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))];
		return Task.FromResult<ReleaseAsset?>(zips.Length == 1 ? zips[0] : null);
	}

	public async Task OnLoaded(CancellationToken cancellationToken = default) {
		LogGenericInfo($"{Name} has been loaded!");
		try {
			// Initialize config here instead of constructor
			Config ??= new TimedPlayConfig { TimedPlayGames = [] };

			await LoadConfig().ConfigureAwait(false);
			StartIdleResumeTimer();

			LogGenericDebug("Plugin initialization completed");
		} catch (Exception ex) {
			LogGenericError($"Error in OnLoaded: {ex}");
			throw;
		}
	}

	/// <summary>
	/// Every 2 min try to resume idling (reclaim after farming or use elsewhere).
	/// IdleModule skips Play when account is in use elsewhere (IsPlayingPossible).
	/// </summary>
	private void StartIdleResumeTimer() {
		IdleResumeTimer = new Timer(
			_ => OnIdleResumeTimerTick(),
			null,
			TimeSpan.FromMinutes(IdleResumeIntervalMinutes),
			TimeSpan.FromMinutes(IdleResumeIntervalMinutes)
		);
	}

	private static void OnIdleResumeTimerTick() {
		try {
			if (Instance == null || Config?.TimedPlayGames == null) {
				return;
			}

			foreach (KeyValuePair<string, TimedPlayEntry> kvp in Config.TimedPlayGames) {
				TryResumeIdleForEntry(kvp.Key, kvp.Value);
			}
		} catch (Exception ex) {
			LogGenericError($"Idle resume timer error: {ex}");
		}
	}

	private static void TryResumeIdleForEntry(string botName, TimedPlayEntry entry) {
		if (entry.IdleGameIds.Count == 0 || entry.GameMinutes.Count > 0) {
			return;
		}

		Bot? targetBot = Bot.GetBot(botName);
		if (targetBot == null || !targetBot.IsConnectedAndLoggedOn || !targetBot.IsPlayingPossible) {
			return;
		}

		// Timed-play timer owns the session until it finishes
		if (Instance?.ActiveTimers.ContainsKey(targetBot) == true) {
			return;
		}

		if (!BotIdleModules.TryGetValue(targetBot, out IdleModule? module)) {
			module = new IdleModule(targetBot);
			BotIdleModules[targetBot] = module;
		}
		module.SetIdleGames(entry.IdleGameIds);
	}

	public async Task OnBotLoggedOn(Bot bot, CancellationToken cancellationToken = default) {
		try {
			if (Config == null || !bot.IsConnectedAndLoggedOn) {
				return;
			}

			if (!Config.TimedPlayGames.TryGetValue(bot.BotName, out TimedPlayEntry? entry)) {
				return;
			}

			await RestoreSessionOnLoggedOnAsync(bot, entry, cancellationToken).ConfigureAwait(false);
		} catch (Exception ex) {
			LogGenericError($"Error in OnBotLoggedOn for {bot.BotName}: {ex}");
		}
	}

	private static async Task RestoreSessionOnLoggedOnAsync(Bot bot, TimedPlayEntry entry, CancellationToken cancellationToken) {
		LogGenericInfo(
			$"Restoring session for {bot.BotName}: {entry.GameMinutes.Count} games, IdleGameIds: {string.Join(",", entry.IdleGameIds)}"
		);

		if (entry.GameMinutes.Count > 0) {
			await RestoreTimedPlayOnLoggedOnAsync(bot, entry, cancellationToken).ConfigureAwait(false);
			return;
		}

		if (entry.IdleGameIds.Count > 0) {
			StartIdleGames(bot, entry.IdleGameIds);
		}
	}

	private static async Task RestoreTimedPlayOnLoggedOnAsync(Bot bot, TimedPlayEntry entry, CancellationToken cancellationToken) {
		// Live timer/pause state means the process stayed up across disconnect (e.g. Steam Deck).
		// Pause tracking already preserved remaining minutes — do NOT apply wall-clock
		// correction (that would charge offline time as played) or reschedule (that would
		// reset start/pause accounting). TimerCallback will reclaim Play when possible.
		if (await ApplyLoggedOnTimeCorrectionAsync(bot, entry, cancellationToken).ConfigureAwait(false)) {
			return;
		}

		// If all games were exhausted by the correction, may have nothing left to play
		if (entry.GameMinutes.Count == 0) {
			if (entry.IdleGameIds.Count > 0) {
				StartIdleGames(bot, entry.IdleGameIds);
			}
			return;
		}

		LogGenericInfo(
			$"Resuming games with remaining minutes: {string.Join(",", entry.GameMinutes.Keys)}"
		);
		await ScheduleGames(bot, entry).ConfigureAwait(false);
	}

	/// <returns>True when a live in-memory session still owns timing (caller should not reschedule).</returns>
	private static async Task<bool> ApplyLoggedOnTimeCorrectionAsync(Bot bot, TimedPlayEntry entry, CancellationToken cancellationToken) {
		bool hasLiveSession = HasLiveTimedPlaySession(bot);

		await ConfigLock.WaitAsync(cancellationToken).ConfigureAwait(false);
		try {
			if (hasLiveSession) {
				// Do not move LastUpdate while still waiting on a delayed start (it equals StartAtUtc)
				if (!entry.IsWaitingToStart) {
					entry.LastUpdate = DateTime.UtcNow;
					await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
				}
				LogGenericInfo(
					entry.IsWaitingToStart
						? $"Live delayed-start wait for {bot.BotName} survived disconnect; keeping StartAtUtc={entry.StartAtUtc:u}"
						: $"Live timed-play session for {bot.BotName} survived disconnect; skipping wall-clock correction ({string.Join(",", entry.GameMinutes.Select(kv => $"{kv.Key}:{kv.Value}m"))})"
				);
				return true;
			}

			// Cold start / process restart: subtract wall-clock since last save (skipped while delaying)
			ApplyWallClockCorrectionToEntry(entry);
			await SaveConfig(lockAlreadyHeld: true).ConfigureAwait(false);
			return false;
		} finally {
			_ = ConfigLock.Release();
		}
	}

	private static bool HasLiveTimedPlaySession(Bot bot) =>
		Instance != null && (
			Instance.ActiveTimers.ContainsKey(bot)
			|| Instance.GameStartTimes.ContainsKey(bot)
			|| Instance.TimerPausedAt.ContainsKey(bot)
		);

	private static void StartIdleGames(Bot bot, IReadOnlyCollection<uint> idleGameIds) {
		LogGenericInfo($"Starting idle games {string.Join(",", idleGameIds)}");
		if (!BotIdleModules.TryGetValue(bot, out IdleModule? module)) {
			module = new IdleModule(bot);
			BotIdleModules[bot] = module;
		}
		module.SetIdleGames(idleGameIds);
	}

	public Task OnBotDestroy(Bot bot, CancellationToken cancellationToken = default) {
		if (BotIdleModules.TryGetValue(bot, out IdleModule? module)) {
			module.StopIdling();
			module.Dispose();
			_ = BotIdleModules.Remove(bot);
		}

		if (Instance != null) {
			_ = Instance.ResumePlayIssued.Remove(bot);
			_ = Instance.TimerPausedAt.Remove(bot);
		}

		return Task.CompletedTask;
	}

	public async ValueTask DisposeAsync() {
		await SaveConfig().ConfigureAwait(false);

		if (IdleResumeTimer != null) {
			await IdleResumeTimer.DisposeAsync().ConfigureAwait(false);
			IdleResumeTimer = null;
		}

		foreach (Timer timer in ActiveTimers.Values) {
			await timer.DisposeAsync().ConfigureAwait(false);
		}

		ActiveTimers.Clear();
		GameStartTimes.Clear();
		GameDurationMinutes.Clear();
		TotalPausedDuration.Clear();
		TimerPausedAt.Clear();
		ResumePlayIssued.Clear();

		foreach (IdleModule module in BotIdleModules.Values) {
			module.StopIdling();
			module.Dispose();
		}
		BotIdleModules.Clear();

		Instance = null;
	}

	public async Task<string?> OnBotCommand(
		Bot bot,
		EBotUserAccess access,
		string message,
		string[] args,
		ulong steamID = 0,
		CancellationToken cancellationToken = default
	) {
		if (args.Length == 0) {
			return null;
		}

		string command = args[0].ToUpperInvariant();
		LogGenericDebug($"OnBotCommand received: {command} with {args.Length} args");

		return command switch {
			"TIMEDPLAY" => await Commands.TimedPlayCommand.Response(bot, args).ConfigureAwait(false),
			"IDLE" => await Commands.IdleCommand.Response(bot, args).ConfigureAwait(false),
			// Aliases
			"TP" => await Commands.TimedPlayCommand.Response(bot, args).ConfigureAwait(false),
			"I" => await Commands.IdleCommand.Response(bot, args).ConfigureAwait(false),
			_ => null,
		};
	}

	public Task OnBotInit(Bot bot, CancellationToken cancellationToken = default) => Task.CompletedTask;

	public Task OnBotDisconnected(Bot bot, EResult reason, CancellationToken cancellationToken = default) {
		// Mark paused immediately so wall-clock does not keep counting while Steam is in use elsewhere
		// (ASF often reports offline / reconnects). TimerCallback also handles this; this closes the gap
		// until the next 60s tick.
		if (Instance != null && Instance.ActiveTimers.ContainsKey(bot) && !Instance.TimerPausedAt.ContainsKey(bot)) {
			Instance.TimerPausedAt[bot] = DateTime.UtcNow;
			_ = Instance.ResumePlayIssued.Remove(bot);
			LogGenericDebug($"Timer paused on disconnect for bot {bot.BotName} (reason: {reason})");
		}

		return Task.CompletedTask;
	}
}
#pragma warning restore S101
#pragma warning restore CA1812 // ASF uses this class during runtime
