using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using System.Reflection;
using CounterStrikeSharp.API;
using Nexd.MySQL;
using CounterStrikeSharp.API.Modules.Admin;
using System.Text.RegularExpressions;
using Advertisements.Hud;

namespace Advertisements;

public partial class AdvertisementsCore
{
	private void FetchAdvertisements()
	{
		// Reset the advertisements lists
		g_AdvertisementsList.Clear();
		g_HudAdvertisementsList.Clear();

		// Stop the timers if they're running
		timer?.Kill();
		hudTimer?.Kill();

		int serverId = CurrentServerId();

		if (g_Db == null)
		{
			Log("Database connection is not initialized.");
			return;
		}

		int nodeId = serverId > 0 ? GetServerNode(serverId) : 0;
		Log($"Fetching advertisements for serverId: {serverId}" + (nodeId != 0 ? $", nodeId: {nodeId}" : ""));

		// No id yet (or none at all): only the ads for every server
		List<int> serverGroups = serverId > 0 ? GetServerGroups(serverId) : [];
		g_ServerGroups = serverGroups;

		// Global: both servers and groups are unset → show everywhere
		string globalCondition = "(`servers` IS NULL OR `servers` = '') AND (`groups` IS NULL OR `groups` = '')";
		// Direct server match
		string serverMatch = serverId > 0 ? $"FIND_IN_SET({serverId}, `servers`)" : "FALSE";
		// Group match (only possible if this server belongs to any groups)
		string? groupMatch = serverGroups.Count > 0
			? string.Join(" OR ", serverGroups.Select(g => $"FIND_IN_SET({g}, `groups`)"))
			: null;

		string targeting = groupMatch != null
			? $"(({globalCondition}) OR {serverMatch} OR {groupMatch})"
			: $"(({globalCondition}) OR {serverMatch})";

		// Node targeting: ads with no nodes set are shown everywhere; node-targeted ads
		// only show on servers whose `sa_servers.node_id` is one of the listed ids
		string nodeCondition = nodeId != 0
			? $"(`nodes` IS NULL OR `nodes` = '' OR FIND_IN_SET({nodeId}, `nodes`))"
			: "(`nodes` IS NULL OR `nodes` = '')";

		var results = g_Db.ExecuteQuery($"SELECT * FROM `{Constants.TABLE_NAME}` WHERE `enabled` = 1 AND {targeting} AND {nodeCondition}");

		if (results == null)
		{
			Log("Query returned no results.");
			return;
		}

		foreach (KeyValuePair<int, MySqlFieldValue> pair in results)
		{
			if (pair.Value == null)
			{
				Log("Encountered a null value in the results.");
				continue;
			}

			string enabled = pair.Value["enabled"]?.ToString() ?? "";
			if (enabled == "0") continue;

			string id = pair.Value["id"]?.ToString() ?? "";
			string text = pair.Value["text"]?.ToString() ?? "";
			string location = pair.Value["location"]?.ToString() ?? "";
			string flags = pair.Value["flags"]?.ToString() ?? "";
			int multiply = int.TryParse(pair.Value["multiply"]?.ToString(), out int parsedChance) ? parsedChance : 1;

			// The HUD strip's look, a JSON column added by the website's ads-hud.sql. Only "hud" ads read it, and a
			// database without the column yet gives every HUD ad the default look.
			AdHudStyle? hud = null;
			if (location == "hud")
			{
				pair.Value.TryGetValue("hud", out string? hudJson);
				hud = AdHudStyle.Parse(hudJson, out string? hudError);
				if (hudError != null)
					Log($"Advertisement {id}: unreadable hud settings ({hudError}), using the defaults");
			}

			// HUD ads have a rotation and a timer of their own (Advertisements.Hud.cs). Without the strip they
			// print in chat, so they stay in the chat rotation instead of adding a second stream of chat lines.
			ICollection<Advertisement> list = location == "hud" && HudOn ? g_HudAdvertisementsList : g_AdvertisementsList;

			// For each multiply, add the advertisement to the list
			for (int i = 0; i < multiply; i++)
				list.Add(new Advertisement(id, text, location, flags) { Hud = hud });
		}

		// filter the not enabled advertisements
		Log($"Loaded {g_AdvertisementsList.Count()} advertisements and {g_HudAdvertisementsList.Count} HUD advertisements (ad * multiply).");

		timer = AddTimer(Config.Timer, Timer_Advertisements, TimerFlags.REPEAT);
		StartHudTimer();
	}

	Advertisement? selectedAd = null;

	private void Timer_Advertisements()
	{

		if (g_AdvertisementsList == null || g_AdvertisementsList.Count < 1)
		{
			// HUD-only servers are not "no ads": the HUD timer shows them
			if (g_HudAdvertisementsList.Count == 0)
				Log("No advertisements to display.");
			return;
		}

		Random random = new();
		selectedAd = g_AdvertisementsList.ElementAt(random.Next(0, g_AdvertisementsList.Count));

		BroadcastAdvertisement(selectedAd);
	}

	/// <summary>Shows an ad to every player its flags allow.</summary>
	private void BroadcastAdvertisement(Advertisement advertisement)
	{
		foreach (CCSPlayerController player in Utilities.GetPlayers())
		{
			if (!ValidClient(player)) continue;

			if (!string.IsNullOrEmpty(advertisement.Flag) && !AdminManager.PlayerHasPermissions(player, advertisement.Flag.Split(','))) continue;

			DisplayAdvertisement(player, advertisement);
		}
	}

	private void DisplayAdvertisement(CCSPlayerController player, Advertisement advertisement)
	{
		// Ensure both player and advertisement are valid
		if (player == null || advertisement == null)
		{
			Log("Invalid player or advertisement.");
			return;
		}

		// Display the advertisement based on its specified location
		switch (advertisement.Location)
		{
			case "chat":
				// Display the advertisement in chat
				player.PrintToChat($" {ModifyColorValue(Config.ChatPrefix!)} {ReplaceMessageTags(advertisement.Text, player)}");
				break;

			case "center":
				// Display the advertisement in the center of the screen
				player.PrintToCenter($" {ModifyColorValue(Config.ChatPrefix!)} {ReplaceMessageTags(advertisement.Text, player)}");
				break;

			case "hud":
				// The strip over the chat or under the score (Advertisements.Hud.cs); chat when it can't show
				DisplayHudAdvertisement(player, advertisement);
				break;

			default:
				// Handle unknown locations, perhaps log an error or ignore
				Log($"Unknown advertisement location: {advertisement.Location}");
				break;
		}
	}

	// Essential method for replacing chat colors from the config file, the method can be used for other things as well.
	public static string ModifyColorValue(string msg)
	{
		if (!msg.Contains('{'))
		{
			return string.IsNullOrEmpty(msg) ? "" : msg;
		}

		string modifiedValue = msg;

		foreach (FieldInfo field in typeof(ChatColors).GetFields())
		{
			string pattern = $"{{{field.Name}}}";
			if (msg.Contains(pattern, StringComparison.OrdinalIgnoreCase))
			{
				modifiedValue = modifiedValue.Replace(pattern, field.GetValue(null)!.ToString(), StringComparison.OrdinalIgnoreCase);
			}
		}
		return modifiedValue;
	}

	public class Advertisement(string id, string message, string location, string flag)
	{
		public string Id { get; set; } = id;
		public string Text { get; set; } = message;
		public string Location { get; set; } = location;
		public string Flag { get; set; } = flag;
		// Location "hud" only: the strip's look from the `hud` column
		public AdHudStyle? Hud { get; init; }
	}

	private static bool ValidClient(CCSPlayerController player)
	{
		if (player == null || !player.IsValid || player.Connected != PlayerConnectedState.Connected || player.IsHLTV || !player.PlayerPawn.IsValid || player.UserId == -1 || player.IsBot || player.Slot == 65535) return false;
		return true;
	}

	private static string ReplaceMessageTags(string message, CCSPlayerController player)
	{
		// Replace various tags with corresponding values
		message = message
			.Replace("{CURRENTMAP}", Server.MapName)
			// The name the website's ads page offers
			.Replace("{MAPNAME}", Server.MapName)
			.Replace("{TIME}", DateTime.Now.ToString("HH:mm:ss"))
			.Replace("{DATE}", DateTime.Now.ToString("dd.MM.yyyy"))
			.Replace("{SERVERNAME}", ConVar.Find("hostname")!.StringValue)
			.Replace("{NAME}", player.PlayerName)
			.Replace("{STEAMID}", player.SteamID.ToString())
			.Replace("{PLAYERCOUNT}", Utilities.GetPlayers().FindAll(x => ValidClient(x)).Count.ToString())
			.Replace("{MAXPLAYERS}", Server.MaxPlayers.ToString())
			.Replace("{IP}", ConVar.Find("ip")!.StringValue)
			.Replace("{PORT}", ConVar.Find("hostport")!.GetPrimitiveValue<int>().ToString())
			.Replace("\\n", "\u2029")
			.Replace("\n", "\u2029");

		return ModifyColorValue(message);
	}

	/// <summary>
	/// The node the server is on - `sa_servers.node_id`, set in the platform's server settings (the same
	/// ids the ads' node picker lists). 0 when it has none.
	/// </summary>
	private int GetServerNode(int serverId)
	{
		var results = g_Db?.ExecuteQuery($"SELECT `node_id` FROM `sa_servers` WHERE `id` = {serverId} LIMIT 1");
		if (results == null)
			return 0;

		foreach (KeyValuePair<int, MySqlFieldValue> pair in results)
		{
			if (pair.Value != null && int.TryParse(pair.Value["node_id"]?.ToString(), out int nodeId))
				return nodeId;
		}

		return 0;
	}

	private List<int> GetServerGroups(int serverId)
	{
		if (g_Db == null)
		{
			Log("Database connection is not initialized.");
			return [];
		}

		var results = g_Db.ExecuteQuery($"SELECT `id` FROM `sa_servers_groups` WHERE FIND_IN_SET({serverId}, `servers`)");

		if (results == null)
			return [];

		List<int> groupIds = [];
		foreach (KeyValuePair<int, MySqlFieldValue> pair in results)
		{
			if (pair.Value == null) continue;
			if (int.TryParse(pair.Value["id"]?.ToString(), out int groupId))
				groupIds.Add(groupId);
		}

		return groupIds;
	}

	public static void Log(string message)
	{
		Console.WriteLine($"[CSS Advertisements] {message}");
	}

	public static List<CCSPlayerController> GetValidPlayers()
	{
		return Utilities.GetPlayers().FindAll(p => p is
		{ IsValid: true, IsBot: false, Connected: PlayerConnectedState.Connected });
	}

	public static bool IsValidSteamId64(string input)
	{
		const string pattern = @"^\d{17}$";
		return Regex.IsMatch(input, pattern);
	}
}
