using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ArchiSteamFarm.Steam;

namespace ASFTimedPlay.Commands;

internal static class IdleCommand {
	public static async Task<string?> Response(Bot bot, string[] args) {
		string[] parameters = [.. args.Skip(1)];

		if (parameters.Length == 0) {
			return bot.Commands.FormatBotResponse(UsageText());
		}

		if (parameters[0].Equals("stop", StringComparison.OrdinalIgnoreCase)) {
			return await HandleStopAsync(bot, parameters).ConfigureAwait(false);
		}

		(HashSet<Bot>? bots, string[] remaining, string? error) = ResolveTargetBots(bot, parameters);
		if (error != null) {
			return bot.Commands.FormatBotResponse(error);
		}

		(List<uint>? gameIds, string? parseError) = ParseGameIds(remaining);
		if (parseError != null) {
			return bot.Commands.FormatBotResponse(parseError);
		}

		string? applyError = await ApplyIdleGamesAsync(bots!, gameIds!).ConfigureAwait(false);
		if (applyError != null) {
			return bot.Commands.FormatBotResponse(applyError);
		}

		return bot.Commands.FormatBotResponse(FormatIdleSuccessMessage(bots!, gameIds!));
	}

	private static string UsageText() =>
		"Usage: !idle [Bots] <AppID1,AppID2,...>\n" +
		"[Bots]: bot name, comma-separated names, or ASF for all bots\n" +
		"Use: \"!idle stop\" or \"!idle stop [Bots]\" to stop idling\n" +
		"Aliases: !i (same as !idle)";

	private static async Task<string?> HandleStopAsync(Bot bot, string[] parameters) {
		HashSet<Bot>? stopBots = parameters.Length >= 2 ? Bot.GetBots(parameters[1]) : [bot];
		if (stopBots == null || stopBots.Count == 0) {
			return bot.Commands.FormatBotResponse("No valid bots found!");
		}

		List<string?> results = [];
		foreach (Bot b in stopBots) {
			results.Add(await CommandHelpers.HandleStopCommand(b, stopIdleGame: true, stopTimedPlayGames: false).ConfigureAwait(false));
		}
		return string.Join(Environment.NewLine, results.Where(static r => !string.IsNullOrEmpty(r)));
	}

	private static (HashSet<Bot>? Bots, string[] Remaining, string? Error) ResolveTargetBots(Bot bot, string[] parameters) {
		if (parameters[0].Contains(',', StringComparison.Ordinal) || uint.TryParse(parameters[0], out _)) {
			// First parameter is game IDs — use current bot
			return ([bot], parameters, null);
		}

		HashSet<Bot>? bots = Bot.GetBots(parameters[0]);
		if (bots == null || bots.Count == 0) {
			return (null, parameters, "No valid bots found!");
		}

		return (bots, [.. parameters.Skip(1)], null);
	}

	private static (List<uint>? GameIds, string? Error) ParseGameIds(string[] parameters) {
		if (parameters.Length == 0) {
			return (null, "Please provide at least one game ID!");
		}

		string[] gameStrings = parameters[0].Split(',');
		if (gameStrings.Length > 32) {
			return (null, "Too many games specified! Maximum is 32 games.");
		}

		List<uint> gameIds = [];
		foreach (string game in gameStrings) {
			if (!uint.TryParse(game, out uint gameId)) {
				return (null, $"Invalid game ID: {game}");
			}
			gameIds.Add(gameId);
		}

		return (gameIds, null);
	}

	private static async Task<string?> ApplyIdleGamesAsync(HashSet<Bot> bots, List<uint> gameIds) {
		foreach (Bot targetBot in bots) {
			if (!targetBot.IsConnectedAndLoggedOn) {
				return $"{targetBot.BotName} is not connected and logged on.";
			}

			EnsureIdleConfigEntry(targetBot, gameIds);
			EnsureIdleModule(targetBot).SetIdleGames(gameIds);
		}

		await ASFTimedPlay.SaveConfig().ConfigureAwait(false);
		return null;
	}

	private static void EnsureIdleConfigEntry(Bot targetBot, List<uint> gameIds) {
		if (ASFTimedPlay.Config == null) {
			return;
		}

		if (!ASFTimedPlay.Config.TimedPlayGames.TryGetValue(targetBot.BotName, out TimedPlayEntry? entry)) {
			entry = new TimedPlayEntry();
			ASFTimedPlay.Config.TimedPlayGames[targetBot.BotName] = entry;
		}
		entry.IdleGameIds = [.. gameIds];
		entry.LastUpdate = DateTime.UtcNow;
	}

	private static IdleModule EnsureIdleModule(Bot targetBot) {
		if (!ASFTimedPlay.BotIdleModules.TryGetValue(targetBot, out IdleModule? module)) {
			module = new IdleModule(targetBot);
			ASFTimedPlay.BotIdleModules[targetBot] = module;
		}
		return module;
	}

	private static string FormatIdleSuccessMessage(HashSet<Bot> bots, List<uint> gameIds) {
		string botsText = string.Join(",", bots.Select(static b => b.BotName));
		string gamesText = string.Join(",", gameIds);
		string msg = $"Now idling {gamesText} on {botsText} during downtime.";
		if (bots.Any(static b => b.CardsFarmer.CurrentGamesFarmingReadOnly.Count > 0 || b.GamesToRedeemInBackgroundCount > 0)) {
			msg += " (Some bots are busy; idling will resume when free.)";
		}
		return msg;
	}
}
