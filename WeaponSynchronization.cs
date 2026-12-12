using System.Collections.Concurrent;
using System.Globalization;
using CounterStrikeSharp.API.Modules.Utils;
using Dapper;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace WeaponPaints;

internal class WeaponSynchronization
{
    private readonly WeaponPaintsConfig _config;
    private readonly Database _database;

    internal WeaponSynchronization(Database database, WeaponPaintsConfig config)
    {
        _database = database;
        _config = config;
    }

    // SteamIDs whose last load did not get their weapon rows (connection or query failure). Their
    // cache is empty or partial, so a full-row write from it would wipe stickers / name tags /
    // StatTrak in the database: WeaponPaints skips those writes until a load succeeds.
    private static readonly ConcurrentDictionary<string, byte> FailedLoads = new();

    internal static bool LoadFailed(string? steamId) => steamId != null && FailedLoads.ContainsKey(steamId);

    internal static void ForgetFailedLoad(string steamId) => FailedLoads.TryRemove(steamId, out _);

    internal async Task GetPlayerData(PlayerInfo? player)
    {
        // Queued behind the player's writes, so it can start after they left: by then the slot may
        // hold someone else, and clearing or filling it would hit that player. Each loader checks
        // again after its query, right before it writes.
        if (player != null && !WeaponPaints.SlotOwnedBy(player))
            return;

        var skinsLoaded = false;
        try
        {
            // StatTrak kills not flushed yet live only in memory: keep the higher count per weapon
            // across the reload instead of falling back to the DB value.
            Dictionary<(CsTeam, int), int>? liveStatTrak = null;
            if (player != null && WeaponPaints.GPlayerWeaponsInfo.TryGetValue(player.Slot, out var liveWeapons))
            {
                liveStatTrak = new Dictionary<(CsTeam, int), int>();
                foreach (var (team, weapons) in liveWeapons)
                {
                    foreach (var (defIndex, info) in weapons)
                    {
                        if (info.StatTrakCount > 0)
                            liveStatTrak[(team, defIndex)] = info.StatTrakCount;
                    }
                }
            }

            // Clear existing cached data before loading fresh from database
            if (player != null)
            {
                WeaponPaints.GPlayersKnife.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersGlove.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersAgent.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersMusic.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersMusicOff.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayerWeaponsInfo.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersPin.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersPet.TryRemove(player.Slot, out _);
                WeaponPaints.GPlayersPaintMemory.TryRemove(player.Slot, out _);
            }

            await using var connection = await _database.GetConnectionAsync();

            if (_config.Additional.KnifeEnabled)
                await GetKnifeFromDatabaseAsync(player, connection);
            if (_config.Additional.GloveEnabled)
                await GetGloveFromDatabaseAsync(player, connection);
            if (_config.Additional.AgentEnabled)
                await GetAgentFromDatabaseAsync(player, connection);
            if (_config.Additional.MusicEnabled)
                await GetMusicFromDatabaseAsync(player, connection);
            skinsLoaded = !_config.Additional.SkinEnabled || await GetWeaponPaintsFromDatabaseAsync(player, connection);
            if (_config.Additional.PinsEnabled)
                await GetPinsFromDatabaseAsync(player, connection);
            if (_config.Additional.PetsEnabled)
                await GetPetFromDatabaseAsync(player, connection);
            if (_config.Additional.SkinEnabled && _config.Additional.PaintMemoryEnabled)
                await GetPaintMemoryFromDatabaseAsync(player, connection);

            if (player != null && liveStatTrak is { Count: > 0 } && WeaponPaints.SlotOwnedBy(player) && WeaponPaints.GPlayerWeaponsInfo.TryGetValue(player.Slot, out var reloaded))
            {
                foreach (var ((team, defIndex), count) in liveStatTrak)
                {
                    if (reloaded.TryGetValue(team, out var weapons) && weapons.TryGetValue(defIndex, out var info) && info.StatTrakCount < count)
                        info.StatTrakCount = count;
                }
            }
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetPlayerData failed: {Message}", ex.Message);
        }

        if (player?.SteamId != null)
        {
            if (skinsLoaded)
                FailedLoads.TryRemove(player.SteamId, out _);
            else
                FailedLoads[player.SteamId] = 0;
        }
    }

    internal record struct WebRefreshRow(string SteamId, DateTime Stamp);

    internal async Task<List<WebRefreshRow>> GetWebRefreshRows()
    {
        await using var connection = await _database.GetConnectionAsync();
        var rows = await connection.QueryAsync<(string SteamId, DateTime Stamp)>(
            "SELECT `steamid`, `stamp` FROM `wp_player_refresh`");
        return rows.Select(r => new WebRefreshRow(r.SteamId, r.Stamp)).ToList();
    }

    // stamp == null → unconditional delete (offline players). With stamp, the delete only
    // removes the exact row we processed — a newer web edit that bumped `stamp` mid-refresh
    // keeps its row and gets picked up on the next poll.
    internal async Task DeleteWebRefreshRow(string steamId, DateTime? stamp)
    {
        await using var connection = await _database.GetConnectionAsync();
        if (stamp is null)
            await connection.ExecuteAsync(
                "DELETE FROM `wp_player_refresh` WHERE `steamid` = @steamId",
                new { steamId });
        else
            await connection.ExecuteAsync(
                "DELETE FROM `wp_player_refresh` WHERE `steamid` = @steamId AND `stamp` = @stamp",
                new { steamId, stamp });
    }

    // Tells the website the player's web change was reloaded while they are on the server. The
    // database sets the time, so the site compares it with its own clock-free "how long ago".
    // Never throws: a failed note only costs the site's "updated in game" message.
    internal async Task MarkWebRefreshApplied(string steamId)
    {
        try
        {
            await using var connection = await _database.GetConnectionAsync();
            await connection.ExecuteAsync(
                "INSERT INTO `wp_player_refresh_applied` (`steamid`) VALUES (@steamId) ON DUPLICATE KEY UPDATE `stamp` = CURRENT_TIMESTAMP(3)",
                new { steamId });
        }
        catch (Exception ex)
        {
            if (!Database.IsReportedConnectFailure(ex))
                WeaponPaints.Instance.Logger.LogWarning("MarkWebRefreshApplied failed: {Message}", ex.Message);
        }
    }

    private async Task GetKnifeFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.KnifeEnabled || string.IsNullOrEmpty(player?.SteamId))
                return;

            const string query = "SELECT `knife`, `weapon_team` FROM `wp_player_knife` WHERE `steamid` = @steamid ORDER BY `weapon_team` ASC";
            var rows = await connection.QueryAsync<dynamic>(query, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return;


            var rowCount = 0;
            foreach (var row in rows)
            {
                rowCount++;

                if (string.IsNullOrEmpty(row.knife))
                    continue;

                CsTeam weaponTeam = (int)row.weapon_team switch
                {
                    2 => CsTeam.Terrorist,
                    3 => CsTeam.CounterTerrorist,
                    _ => CsTeam.None,
                };

                var playerKnives = WeaponPaints.GPlayersKnife.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, string>());

                if (weaponTeam == CsTeam.None)
                {
                    playerKnives[CsTeam.Terrorist] = row.knife;
                    playerKnives[CsTeam.CounterTerrorist] = row.knife;
                }
                else
                {
                    playerKnives[weaponTeam] = row.knife;
                }
            }
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetKnifeFromDatabase failed: {Message}", ex.Message);
        }
    }

    private async Task GetGloveFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.GloveEnabled || string.IsNullOrEmpty(player?.SteamId))
                return;

            const string query = "SELECT `weapon_defindex`, `weapon_team` FROM `wp_player_gloves` WHERE `steamid` = @steamid ORDER BY `weapon_team` ASC";
            var rows = await connection.QueryAsync<dynamic>(query, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return;


            var rowCount = 0;
            foreach (var row in rows)
            {
                rowCount++;
                if (row.weapon_defindex == null)
                    continue;

                var playerGloves = WeaponPaints.GPlayersGlove.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ushort>());
                CsTeam weaponTeam = (int)row.weapon_team switch
                {
                    2 => CsTeam.Terrorist,
                    3 => CsTeam.CounterTerrorist,
                    _ => CsTeam.None,
                };

                if (weaponTeam == CsTeam.None)
                {
                    playerGloves[CsTeam.Terrorist] = (ushort)row.weapon_defindex;
                    playerGloves[CsTeam.CounterTerrorist] = (ushort)row.weapon_defindex;
                }
                else
                {
                    playerGloves[weaponTeam] = (ushort)row.weapon_defindex;
                }
            }
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetGloveFromDatabase failed: {Message}", ex.Message);
        }
    }

    private async Task GetAgentFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.AgentEnabled || string.IsNullOrEmpty(player?.SteamId))
                return;

            const string query = "SELECT `agent_ct`, `agent_t` FROM `wp_player_agents` WHERE `steamid` = @steamid";
            var agentData = await connection.QueryFirstOrDefaultAsync<(string, string)>(query, new { steamid = player.SteamId });

            if (agentData == default)
            {
                return;
            }

            // Heal legacy/web rows that lost their path prefix by remapping to the catalog model.
            var agentCT = Utility.NormalizeAgentModel(agentData.Item1);
            var agentT = Utility.NormalizeAgentModel(agentData.Item2);

            // Persist the healed values back so each row is fixed once and reused.
            if (agentCT != agentData.Item1 || agentT != agentData.Item2)
            {
                const string update = "UPDATE `wp_player_agents` SET `agent_ct` = @agent_ct, `agent_t` = @agent_t WHERE `steamid` = @steamid";
                await connection.ExecuteAsync(update, new { agent_ct = agentCT, agent_t = agentT, steamid = player.SteamId });
            }

            if (WeaponPaints.SlotOwnedBy(player) && (!string.IsNullOrEmpty(agentCT) || !string.IsNullOrEmpty(agentT)))
            {
                WeaponPaints.GPlayersAgent[player.Slot] = (agentCT, agentT);
            }
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetAgentFromDatabase failed: {Message}", ex.Message);
        }
    }

    // False when the rows could not be read (see FailedLoads).
    private async Task<bool> GetWeaponPaintsFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.SkinEnabled || player == null || string.IsNullOrEmpty(player.SteamId))
                return true;

            const string query =
                @"
                SELECT `weapon_team`, `weapon_defindex`, `weapon_paint_id`, `weapon_wear`, `weapon_seed`,
                       `weapon_nametag`, `weapon_stattrak`, `weapon_stattrak_count`,
                       `weapon_sticker_0`, `weapon_sticker_1`, `weapon_sticker_2`,
                       `weapon_sticker_3`, `weapon_sticker_4`, `weapon_keychain`
                FROM `wp_player_skins`
                WHERE `steamid` = @steamid
                ORDER BY `weapon_team` ASC";
            var playerSkins = await connection.QueryAsync<dynamic>(query, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return true;

            var playerWeapons = WeaponPaints.GPlayerWeaponsInfo.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());

            var rowCount = 0;
            foreach (var row in playerSkins)
            {
                rowCount++;
                int weaponDefIndex = row.weapon_defindex ?? 0;
                int weaponPaintId = row.weapon_paint_id ?? 0;
                float weaponWear = row.weapon_wear ?? 0f;
                int weaponSeed = row.weapon_seed ?? 0;
                string weaponNameTag = row.weapon_nametag ?? "";
                if (weaponNameTag.Length > 128)
                    weaponNameTag = weaponNameTag[..128];
                bool weaponStatTrak = row.weapon_stattrak ?? false;
                int weaponStatTrakCount = row.weapon_stattrak_count ?? 0;

                CsTeam weaponTeam = row.weapon_team switch
                {
                    2 => CsTeam.Terrorist,
                    3 => CsTeam.CounterTerrorist,
                    _ => CsTeam.None,
                };

                KeyChainInfo keyChainInfo = ParseKeychain(row.weapon_keychain?.ToString());

                WeaponInfo weaponInfo = new WeaponInfo
                {
                    Paint = weaponPaintId,
                    Seed = weaponSeed,
                    Wear = weaponWear,
                    Nametag = weaponNameTag,
                    KeyChain = keyChainInfo,
                    StatTrak = weaponStatTrak,
                    StatTrakCount = weaponStatTrakCount,
                };

                // Retrieve and parse sticker data (up to 5 slots). The list MUST stay slot-indexed
                // (index i == column weapon_sticker_i) because SetStickers writes by absolute slot
                // index. Parse into a fixed 5-element array so an empty/invalid middle column does
                // not shift later stickers into earlier slots.
                var parsedStickers = new StickerInfo[5];
                bool anySticker = false;
                for (int i = 0; i <= 4; i++)
                {
                    var stickerData = ((IDictionary<string, object>)row!)[$"weapon_sticker_{i}"];
                    parsedStickers[i] = ParseSticker(stickerData?.ToString());
                    if (parsedStickers[i].Id != 0)
                        anySticker = true;
                }

                // Only populate the list when there is at least one real sticker, so weapons with
                // no stickers skip the per-slot attribute writes entirely.
                if (anySticker)
                    weaponInfo.Stickers.AddRange(parsedStickers);

                var teamWeapons = playerWeapons.GetOrAdd(weaponTeam, _ => new ConcurrentDictionary<int, WeaponInfo>());
                teamWeapons[weaponDefIndex] = weaponInfo;

                // Also add to both teams if None
                if (weaponTeam == CsTeam.None)
                {
                    var tWeapons = playerWeapons.GetOrAdd(CsTeam.Terrorist, _ => new ConcurrentDictionary<int, WeaponInfo>());
                    var ctWeapons = playerWeapons.GetOrAdd(CsTeam.CounterTerrorist, _ => new ConcurrentDictionary<int, WeaponInfo>());
                    tWeapons[weaponDefIndex] = weaponInfo;
                    ctWeapons[weaponDefIndex] = weaponInfo;
                }
            }
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetWeaponPaintsFromDatabase failed: {Message}", ex.Message);
            return false;
        }

        return true;
    }

    private async Task GetMusicFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.MusicEnabled || string.IsNullOrEmpty(player?.SteamId))
                return;

            const string query = "SELECT `music_id`, `weapon_team` FROM `wp_player_music` WHERE `steamid` = @steamid ORDER BY `weapon_team` ASC";
            var rows = await connection.QueryAsync<dynamic>(query, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return;


            var rowCount = 0;
            foreach (var row in rows)
            {
                rowCount++;
                if (row.music_id == null)
                    continue;

                var playerMusic = WeaponPaints.GPlayersMusic.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ushort>());
                CsTeam weaponTeam = (int)row.weapon_team switch
                {
                    2 => CsTeam.Terrorist,
                    3 => CsTeam.CounterTerrorist,
                    _ => CsTeam.None,
                };

                if (weaponTeam == CsTeam.None)
                {
                    playerMusic[CsTeam.Terrorist] = (ushort)row.music_id;
                    playerMusic[CsTeam.CounterTerrorist] = (ushort)row.music_id;
                }
                else
                {
                    playerMusic[weaponTeam] = (ushort)row.music_id;
                }
            }

            const string offQuery = "SELECT `music_off` FROM `wp_player_music_settings` WHERE `steamid` = @steamid";
            var musicOff = await connection.QueryFirstOrDefaultAsync<bool?>(offQuery, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return;

            if (musicOff == true)
                WeaponPaints.GPlayersMusicOff[player.Slot] = true;
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetMusicFromDatabase failed: {Message}", ex.Message);
        }
    }

    private async Task GetPinsFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.PinsEnabled || string.IsNullOrEmpty(player?.SteamId))
                return;

            const string query = "SELECT `id`, `weapon_team` FROM `wp_player_pins` WHERE `steamid` = @steamid ORDER BY `weapon_team` ASC";
            var rows = await connection.QueryAsync<dynamic>(query, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return;


            var rowCount = 0;
            foreach (var row in rows)
            {
                rowCount++;
                if (row.id == null)
                    continue;

                var playerPins = WeaponPaints.GPlayersPin.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ushort>());
                CsTeam weaponTeam = (int)row.weapon_team switch
                {
                    2 => CsTeam.Terrorist,
                    3 => CsTeam.CounterTerrorist,
                    _ => CsTeam.None,
                };

                if (weaponTeam == CsTeam.None)
                {
                    playerPins[CsTeam.Terrorist] = (ushort)row.id;
                    playerPins[CsTeam.CounterTerrorist] = (ushort)row.id;
                }
                else
                {
                    playerPins[weaponTeam] = (ushort)row.id;
                }
            }
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetPinsFromDatabase failed: {Message}", ex.Message);
        }
    }

    private async Task GetPetFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (!_config.Additional.PetsEnabled || player == null || string.IsNullOrEmpty(player.SteamId))
                return;

            // Every column, not a list: pet_hat is added to existing tables at load (Utility.AddMissingColumns),
            // and a table without it yet must still load the pet - a named missing column fails the query.
            const string query = "SELECT * FROM `wp_player_pets` WHERE `steamid` = @steamid";
            var row = await connection.QueryFirstOrDefaultAsync(query, new { steamid = player.SteamId }) as IDictionary<string, object>;
            if (!WeaponPaints.SlotOwnedBy(player))
                return;


            static object? Column(IDictionary<string, object> source, string name) =>
                source.TryGetValue(name, out var value) && value is not DBNull ? value : null;

            // No row = no pet (GetPlayerData already dropped the cached one, so a pet removed on the
            // website disappears on the next refresh). Convert.* rather than casts: MySqlConnector hands
            // back sbyte for TINYINT, uint for INT UNSIGNED and int for INT, and a website that created
            // the table itself may have picked other widths.
            if (row != null && Column(row, "pet_id") is { } petId)
            {
                WeaponPaints.GPlayersPet[player.Slot] = new PetInfo
                {
                    PetId = Convert.ToInt32(petId, CultureInfo.InvariantCulture),
                    Stage = Column(row, "pet_stage") is { } stage ? Convert.ToInt32(stage, CultureInfo.InvariantCulture) : WeaponPaints.PetStageHen,
                    Variant = Column(row, "pet_variant") is { } variant ? Convert.ToInt32(variant, CultureInfo.InvariantCulture) : null,
                    Seed = Column(row, "pet_seed") is { } seed ? Convert.ToUInt32(seed, CultureInfo.InvariantCulture) : 0u,
                    Name = Column(row, "pet_name") is { } name ? Convert.ToString(name, CultureInfo.InvariantCulture) : null,
                    Hat = Column(row, "pet_hat") is { } hat ? Convert.ToString(hat, CultureInfo.InvariantCulture)?.Trim() : null,
                };
            }

            // Spawned / replaced / removed by PetThink on the game thread; this runs on a worker.
            WeaponPaints.QueuePetSpawn(player.Slot);
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetPetFromDatabase failed: {Message}", ex.Message);
        }
    }

    // pet == null removes the row: pet_id is NOT NULL, so "no pet" is the absence of a row, the same
    // way a website writes it.
    internal async Task SyncPetToDatabase(PlayerInfo player, PetInfo? pet)
    {
        if (!_config.Additional.PetsEnabled || string.IsNullOrEmpty(player.SteamId))
            return;

        try
        {
            await using var connection = await _database.GetConnectionAsync();

            if (pet == null)
            {
                await connection.ExecuteAsync("DELETE FROM `wp_player_pets` WHERE `steamid` = @steamid", new { steamid = player.SteamId });
                return;
            }

            const string query =
                @"
                INSERT INTO `wp_player_pets` (`steamid`, `pet_id`, `pet_stage`, `pet_variant`, `pet_seed`, `pet_name`)
                VALUES (@steamid, @pet_id, @pet_stage, @pet_variant, @pet_seed, @pet_name)
                ON DUPLICATE KEY UPDATE
                    `pet_id` = @pet_id,
                    `pet_stage` = @pet_stage,
                    `pet_variant` = @pet_variant,
                    `pet_seed` = @pet_seed,
                    `pet_name` = @pet_name";

            // With the hat only once pet_hat is known to exist: an upsert naming a missing column fails whole.
            const string queryWithHat =
                @"
                INSERT INTO `wp_player_pets` (`steamid`, `pet_id`, `pet_stage`, `pet_variant`, `pet_seed`, `pet_name`, `pet_hat`)
                VALUES (@steamid, @pet_id, @pet_stage, @pet_variant, @pet_seed, @pet_name, @pet_hat)
                ON DUPLICATE KEY UPDATE
                    `pet_id` = @pet_id,
                    `pet_stage` = @pet_stage,
                    `pet_variant` = @pet_variant,
                    `pet_seed` = @pet_seed,
                    `pet_name` = @pet_name,
                    `pet_hat` = @pet_hat";

            await connection.ExecuteAsync(
                WeaponPaints.PetHatColumnReady ? queryWithHat : query,
                new
                {
                    steamid = player.SteamId,
                    pet_id = pet.PetId,
                    pet_stage = pet.Stage,
                    pet_variant = pet.Variant,
                    pet_seed = pet.Seed,
                    pet_name = string.IsNullOrEmpty(pet.Name) ? null : pet.Name,
                    pet_hat = string.IsNullOrWhiteSpace(pet.Hat) ? null : pet.Hat,
                }
            );
        }
        catch (Exception e)
        {
            WeaponPaints.Instance.Logger.LogWarning("SyncPetToDatabase failed: {Message}", e.Message);
        }
    }

    internal async Task SyncKnifeToDatabase(PlayerInfo player, string knife, CsTeam[] teams)
    {
        if (!_config.Additional.KnifeEnabled || string.IsNullOrEmpty(player.SteamId) || teams.Length == 0)
            return;

        const string query = "INSERT INTO `wp_player_knife` (`steamid`, `weapon_team`, `knife`) VALUES(@steamid, @team, @newKnife) ON DUPLICATE KEY UPDATE `knife` = @newKnife";

        try
        {
            await using var connection = await _database.GetConnectionAsync();

            foreach (var team in teams)
            {
                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team,
                        newKnife = knife,
                    }
                );
            }
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing knife to database: {e.Message}");
        }
    }

    internal async Task SyncGloveToDatabase(PlayerInfo player, ushort gloveDefIndex, CsTeam[] teams)
    {
        if (!_config.Additional.GloveEnabled || string.IsNullOrEmpty(player.SteamId) || teams.Length == 0)
            return;

        const string query =
            @"
        INSERT INTO `wp_player_gloves` (`steamid`, `weapon_team`, `weapon_defindex`) 
        VALUES(@steamid, @team, @gloveDefIndex) 
        ON DUPLICATE KEY UPDATE `weapon_defindex` = @gloveDefIndex";

        try
        {
            await using var connection = await _database.GetConnectionAsync();

            foreach (var team in teams)
            {
                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team = (int)team,
                        gloveDefIndex,
                    }
                );
            }
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing glove to database: {e.Message}");
        }
    }

    // (CT, T) snapshotted on the game thread when the write was queued.
    internal async Task SyncAgentToDatabase(PlayerInfo player, (string? CT, string? T) agents)
    {
        if (!_config.Additional.AgentEnabled || string.IsNullOrEmpty(player.SteamId))
            return;

        const string query = """
            					INSERT INTO `wp_player_agents` (`steamid`, `agent_ct`, `agent_t`)
            					VALUES(@steamid, @agent_ct, @agent_t)
            					ON DUPLICATE KEY UPDATE
            						`agent_ct` = @agent_ct,
            						`agent_t` = @agent_t
            """;
        try
        {
            await using var connection = await _database.GetConnectionAsync();

            await connection.ExecuteAsync(
                query,
                new
                {
                    steamid = player.SteamId,
                    agent_ct = agents.CT,
                    agent_t = agents.T,
                }
            );
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing agents to database: {e.Message}");
        }
    }

    internal readonly record struct PaintRow(CsTeam Team, int DefIndex, int Paint, float Wear, int Seed);

    // Rows are snapshotted on the game thread (WeaponPaints.SnapshotPaintRows) so this never reads
    // GPlayerWeaponsInfo off-thread, where a reconnect into the same slot could swap the data.
    internal async Task SyncWeaponPaintsToDatabase(PlayerInfo player, IReadOnlyList<PaintRow> rows)
    {
        if (string.IsNullOrEmpty(player.SteamId) || rows.Count == 0)
            return;

        // Flatten to a single batch — one round-trip instead of N inserts.
        var sb = new System.Text.StringBuilder("INSERT INTO `wp_player_skins` " + "(`steamid`, `weapon_defindex`, `weapon_team`, `weapon_paint_id`, `weapon_wear`, `weapon_seed`) VALUES ");
        var args = new DynamicParameters();
        args.Add("steamid", player.SteamId);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (i > 0)
                sb.Append(',');
            sb.Append($"(@steamid, @d{i}, @t{i}, @p{i}, @w{i}, @s{i})");
            args.Add($"d{i}", row.DefIndex);
            args.Add($"t{i}", (int)row.Team);
            args.Add($"p{i}", row.Paint);
            args.Add($"w{i}", row.Wear);
            args.Add($"s{i}", row.Seed);
        }

        sb.Append(" ON DUPLICATE KEY UPDATE " + "`weapon_paint_id` = VALUES(`weapon_paint_id`), " + "`weapon_wear` = VALUES(`weapon_wear`), " + "`weapon_seed` = VALUES(`weapon_seed`)");

        try
        {
            await using var connection = await _database.GetConnectionAsync();
            await connection.ExecuteAsync(sb.ToString(), args);
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing weapon paints to database: {e.Message}");
        }
    }

    internal readonly record struct WeaponRow(CsTeam Team, int DefIndex, WeaponInfo Info);

    // weapon_keychain column: "id;x;y;z;seed", optionally ";rotation" and ";sticker;highlight"
    // (5-8 fields). Anything unparsable is an empty charm (Id 0).
    internal static KeyChainInfo ParseKeychain(string? value)
    {
        var keyChainInfo = new KeyChainInfo();
        var parts = value?.Split(';');
        if (
            parts == null
            || parts.Length < 5
            || !uint.TryParse(parts[0], out uint keyChainId)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float keyChainOffsetX)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float keyChainOffsetY)
            || !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float keyChainOffsetZ)
            || !uint.TryParse(parts[4], out uint keyChainSeed)
        )
            return keyChainInfo;

        keyChainInfo.Id = keyChainId;
        keyChainInfo.OffsetX = keyChainOffsetX;
        keyChainInfo.OffsetY = keyChainOffsetY;
        keyChainInfo.OffsetZ = keyChainOffsetZ;
        keyChainInfo.Seed = keyChainSeed;
        // Optional 6th field: charm rotation in degrees (back-compat with 5-field rows).
        if (parts.Length >= 6
            && float.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out float keyChainRotation))
            keyChainInfo.Rotation = keyChainRotation;
        // Optional 7th/8th fields: sticker-slab sticker id and highlight id.
        if (parts.Length >= 7 && uint.TryParse(parts[6], out uint keyChainSticker))
            keyChainInfo.Sticker = keyChainSticker;
        if (parts.Length >= 8 && uint.TryParse(parts[7], out uint keyChainHighlight))
            keyChainInfo.Highlight = keyChainHighlight;
        return keyChainInfo;
    }

    // One weapon_sticker_N column: "id;schema;x;y;wear;scale;rotation". Empty or invalid is an empty
    // slot (Id 0) - never dropped, the caller keeps the list slot-indexed.
    internal static StickerInfo ParseSticker(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return new StickerInfo();

        var parts = value.Split(';');
        if (
            parts.Length != 7
            || !uint.TryParse(parts[0], out uint stickerId)
            || !uint.TryParse(parts[1], out uint stickerSchema)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float stickerOffsetX)
            || !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float stickerOffsetY)
            || !float.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float stickerWear)
            || !float.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out float stickerScale)
            || !float.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out float stickerRotation)
        )
            return new StickerInfo();

        return new StickerInfo
        {
            Id = stickerId,
            Schema = stickerSchema,
            OffsetX = stickerOffsetX,
            OffsetY = stickerOffsetY,
            Wear = stickerWear,
            Scale = stickerScale,
            Rotation = stickerRotation,
        };
    }

    internal static string FormatKeychain(KeyChainInfo? keyChain)
    {
        if (keyChain is not { Id: not 0 })
            return "0;0;0;0;0";

        // 6 fields for a plain charm (what the website writes too); the sticker/highlight fields are
        // only appended when set, so rows stay readable by older readers.
        var value = string.Format(
            CultureInfo.InvariantCulture,
            "{0};{1};{2};{3};{4};{5}",
            keyChain.Id, keyChain.OffsetX, keyChain.OffsetY, keyChain.OffsetZ, keyChain.Seed, keyChain.Rotation);
        if (keyChain.Sticker != 0 || keyChain.Highlight != 0)
            value += string.Format(CultureInfo.InvariantCulture, ";{0};{1}", keyChain.Sticker, keyChain.Highlight);
        return value;
    }

    // weapon_nametag is VARCHAR(128): a longer name (web / inspect link) fails the whole row in strict
    // mode, losing paint, wear and stickers with it. Cut on a character boundary; empty = NULL.
    internal const int NametagColumnLength = 128;

    internal static string? FitNametagColumn(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        if (name.Length <= NametagColumnLength)
            return name;
        var length = char.IsHighSurrogate(name[NametagColumnLength - 1]) ? NametagColumnLength - 1 : NametagColumnLength;
        return name[..length];
    }

    // Full-row upsert per weapon row: paint/wear/seed plus nametag, StatTrak, all five sticker
    // columns and the keychain. One statement per row instead of 8 narrower round-trips. Rows are
    // deep copies taken on the game thread (WeaponPaints.SnapshotWeaponRows).
    internal async Task SyncWeaponRowsToDatabase(PlayerInfo player, IReadOnlyList<WeaponRow> rows)
    {
        if (!_config.Additional.SkinEnabled || string.IsNullOrEmpty(player.SteamId) || rows.Count == 0)
            return;

        const string query = @"
            INSERT INTO `wp_player_skins`
                (`steamid`, `weapon_team`, `weapon_defindex`, `weapon_paint_id`, `weapon_wear`, `weapon_seed`,
                 `weapon_nametag`, `weapon_stattrak`, `weapon_stattrak_count`,
                 `weapon_sticker_0`, `weapon_sticker_1`, `weapon_sticker_2`, `weapon_sticker_3`, `weapon_sticker_4`,
                 `weapon_keychain`)
            VALUES (@steamid, @team, @defindex, @paint, @wear, @seed, @nametag, @stattrak, @stattrakCount,
                    @sticker0, @sticker1, @sticker2, @sticker3, @sticker4, @keychain)
            ON DUPLICATE KEY UPDATE
                `weapon_paint_id` = @paint, `weapon_wear` = @wear, `weapon_seed` = @seed,
                `weapon_nametag` = @nametag, `weapon_stattrak` = @stattrak, `weapon_stattrak_count` = @stattrakCount,
                `weapon_sticker_0` = @sticker0, `weapon_sticker_1` = @sticker1, `weapon_sticker_2` = @sticker2,
                `weapon_sticker_3` = @sticker3, `weapon_sticker_4` = @sticker4,
                `weapon_keychain` = @keychain";

        try
        {
            await using var connection = await _database.GetConnectionAsync();

            foreach (var (team, weaponDefIndex, weaponInfo) in rows)
            {
                var stickerValues = new string[5];
                for (var slot = 0; slot < 5; slot++)
                {
                    var sticker = slot < weaponInfo.Stickers.Count ? weaponInfo.Stickers[slot] : null;
                    stickerValues[slot] = sticker is { Id: not 0 }
                        ? string.Format(
                            CultureInfo.InvariantCulture,
                            "{0};{1};{2};{3};{4};{5};{6}",
                            sticker.Id, sticker.Schema, sticker.OffsetX, sticker.OffsetY,
                            sticker.Wear, sticker.Scale, sticker.Rotation)
                        : "0;0;0;0;0;0;0";
                }

                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team = (int)team,
                        defindex = weaponDefIndex,
                        paint = weaponInfo.Paint,
                        wear = weaponInfo.Wear,
                        seed = weaponInfo.Seed,
                        nametag = FitNametagColumn(weaponInfo.Nametag),
                        stattrak = weaponInfo.StatTrak,
                        stattrakCount = weaponInfo.StatTrakCount,
                        sticker0 = stickerValues[0],
                        sticker1 = stickerValues[1],
                        sticker2 = stickerValues[2],
                        sticker3 = stickerValues[3],
                        sticker4 = stickerValues[4],
                        keychain = FormatKeychain(weaponInfo.KeyChain),
                    }
                );
            }
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing weapon rows to database: {e.Message}");
        }
    }

    internal async Task SyncMusicToDatabase(PlayerInfo player, ushort music, CsTeam[] teams)
    {
        if (!_config.Additional.MusicEnabled || string.IsNullOrEmpty(player.SteamId))
            return;

        const string query = "INSERT INTO `wp_player_music` (`steamid`, `weapon_team`, `music_id`) VALUES(@steamid, @team, @newMusic) ON DUPLICATE KEY UPDATE `music_id` = @newMusic";

        try
        {
            await using var connection = await _database.GetConnectionAsync();

            foreach (var team in teams)
            {
                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team,
                        newMusic = music,
                    }
                );
            }
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing music kit to database: {e.Message}");
        }
    }

    internal async Task SyncMusicOffToDatabase(PlayerInfo player, bool musicOff)
    {
        if (!_config.Additional.MusicEnabled || string.IsNullOrEmpty(player.SteamId))
            return;

        const string query = "INSERT INTO `wp_player_music_settings` (`steamid`, `music_off`) VALUES(@steamid, @musicOff) ON DUPLICATE KEY UPDATE `music_off` = @musicOff";

        try
        {
            await using var connection = await _database.GetConnectionAsync();
            await connection.ExecuteAsync(query, new { steamid = player.SteamId, musicOff });
        }
        catch (Exception e)
        {
            WeaponPaints.Instance.Logger.LogWarning("SyncMusicOffToDatabase failed: {Message}", e.Message);
        }
    }

    internal async Task SyncPinToDatabase(PlayerInfo player, ushort pin, CsTeam[] teams)
    {
        if (!_config.Additional.PinsEnabled || string.IsNullOrEmpty(player.SteamId))
            return;

        const string query = "INSERT INTO `wp_player_pins` (`steamid`, `weapon_team`, `id`) VALUES(@steamid, @team, @newPin) ON DUPLICATE KEY UPDATE `id` = @newPin";

        try
        {
            await using var connection = await _database.GetConnectionAsync();

            foreach (var team in teams)
            {
                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team,
                        newPin = pin,
                    }
                );
            }
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing pin to database: {e.Message}");
        }
    }

    internal async Task SyncStickerToDatabase(PlayerInfo player, int weaponDefIndex, int slot, StickerInfo? sticker, CsTeam[] teams)
    {
        if (!_config.Additional.SkinEnabled || string.IsNullOrEmpty(player.SteamId) || teams.Length == 0)
            return;
        if (slot < 0 || slot > 4)
            return;

        var colName = $"weapon_sticker_{slot}";
        var value = sticker is null
            ? "0;0;0;0;0;0;0"
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0};{1};{2};{3};{4};{5};{6}",
                sticker.Id, sticker.Schema, sticker.OffsetX, sticker.OffsetY,
                sticker.Wear, sticker.Scale, sticker.Rotation
            );

        var query = $@"
            INSERT INTO `wp_player_skins`
                (`steamid`, `weapon_team`, `weapon_defindex`, `weapon_paint_id`, `{colName}`)
            VALUES (@steamid, @team, @defindex, 0, @stickerVal)
            ON DUPLICATE KEY UPDATE `{colName}` = @stickerVal";

        try
        {
            await using var connection = await _database.GetConnectionAsync();
            foreach (var team in teams)
            {
                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team = (int)team,
                        defindex = weaponDefIndex,
                        stickerVal = value,
                    }
                );
            }
        }
        catch (Exception e)
        {
            Utility.Log($"Error syncing sticker to database: {e.Message}");
        }
    }

    internal readonly record struct StatTrakRow(CsTeam Team, int DefIndex, bool StatTrak, int Count);

    // Only the rows that changed since the last flush (WeaponPaints.StatTrak.cs), snapshotted on the
    // game thread. One transaction, one UPDATE per changed row.
    internal async Task SyncStatTrakToDatabase(PlayerInfo player, IReadOnlyList<StatTrakRow> rows)
    {
        if (string.IsNullOrEmpty(player.SteamId) || rows.Count == 0)
            return;

        const string query =
            @"
            UPDATE `wp_player_skins`
            SET `weapon_stattrak` = @StatTrak,
                `weapon_stattrak_count` = @StatTrakCount
            WHERE `steamid` = @steamid
              AND `weapon_defindex` = @weaponDefIndex
              AND `weapon_team` = @weaponTeam";

        // The rows already left the dirty set, so give a transient DB error one retry before the
        // counts wait for the next kill to be written again.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                await using var connection = await _database.GetConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();

                foreach (var row in rows)
                {
                    await connection.ExecuteAsync(
                        query,
                        new
                        {
                            steamid = player.SteamId,
                            weaponDefIndex = row.DefIndex,
                            StatTrak = row.StatTrak,
                            StatTrakCount = row.Count,
                            weaponTeam = (int)row.Team,
                        },
                        transaction
                    );
                }

                await transaction.CommitAsync();
                return;
            }
            catch (Exception e)
            {
                if (attempt == 2)
                    WeaponPaints.Instance.Logger.LogWarning("Error syncing StatTrak to database: {Message}", e.Message);
                else
                    await Task.Delay(1000);
            }
        }
    }

    internal readonly record struct PaintMemoryRow(CsTeam Team, int DefIndex, int Paint, float Wear, int Seed);

    private async Task GetPaintMemoryFromDatabaseAsync(PlayerInfo? player, MySqlConnection connection)
    {
        try
        {
            if (player == null || string.IsNullOrEmpty(player.SteamId))
                return;

            const string query = "SELECT `weapon_team`, `weapon_defindex`, `weapon_paint_id`, `weapon_wear`, `weapon_seed` FROM `wp_player_paint_memory` WHERE `steamid` = @steamid";
            var rows = await connection.QueryAsync<dynamic>(query, new { steamid = player.SteamId });
            if (!WeaponPaints.SlotOwnedBy(player))
                return;


            var memory = new ConcurrentDictionary<(CsTeam Team, int DefIndex, int Paint), (float Wear, int Seed)>();
            foreach (var row in rows)
            {
                CsTeam team = (int)row.weapon_team switch
                {
                    2 => CsTeam.Terrorist,
                    3 => CsTeam.CounterTerrorist,
                    _ => CsTeam.None,
                };
                memory[(team, (int)row.weapon_defindex, (int)row.weapon_paint_id)] = ((float)row.weapon_wear, (int)row.weapon_seed);
            }

            if (!memory.IsEmpty)
                WeaponPaints.GPlayersPaintMemory[player.Slot] = memory;
        }
        catch (Exception ex)
        {
            WeaponPaints.Instance.Logger.LogWarning("GetPaintMemoryFromDatabase failed: {Message}", ex.Message);
        }
    }

    internal async Task SyncPaintMemoryToDatabase(PlayerInfo player, IReadOnlyList<PaintMemoryRow> rows)
    {
        if (string.IsNullOrEmpty(player.SteamId) || rows.Count == 0)
            return;

        const string query =
            @"
            INSERT INTO `wp_player_paint_memory` (`steamid`, `weapon_team`, `weapon_defindex`, `weapon_paint_id`, `weapon_wear`, `weapon_seed`)
            VALUES (@steamid, @team, @defindex, @paint, @wear, @seed)
            ON DUPLICATE KEY UPDATE `weapon_wear` = @wear, `weapon_seed` = @seed";

        try
        {
            await using var connection = await _database.GetConnectionAsync();
            foreach (var row in rows)
            {
                await connection.ExecuteAsync(
                    query,
                    new
                    {
                        steamid = player.SteamId,
                        team = (int)row.Team,
                        defindex = row.DefIndex,
                        paint = row.Paint,
                        wear = row.Wear,
                        seed = row.Seed,
                    }
                );
            }
        }
        catch (Exception e)
        {
            WeaponPaints.Instance.Logger.LogWarning("SyncPaintMemoryToDatabase failed: {Message}", e.Message);
        }
    }
}
