using System;
using System.Collections.Concurrent;
using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using CS2MenuManager.API.Class;
using CS2MenuManager.API.Menu;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace WeaponPaints;

public partial class WeaponPaints
{
    private void OnCommandRefresh(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.CommandWpEnabled || !Config.Additional.SkinEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player))
            return;

        if (player == null || !player.IsValid || player.UserId == null || player.IsBot)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        // Its own cooldown, not CommandsCooldown: the menus set that one on every pick, which would
        // refuse a !wp typed right after choosing a skin. Without any, each !wp is a full database
        // reload plus a kill+regive of every weapon, for as fast as the player can type it.
        if (RefreshCommandCooldown.TryGetValue(player.Slot, out var refreshAllowedAt) && DateTime.UtcNow < refreshAllowedAt)
        {
            if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
                player.Print(Localizer["wp_command_cooldown"]);
            return;
        }

        PlayerInfo playerInfo = ClaimSlot(player);

        // A previous !wp is still loading from the database: drop the spam instead of stacking
        // reloads and refreshes behind it.
        if (WeaponSync != null && !_refreshInFlight.TryAdd(player.Slot, player.SteamID))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
                player.Print(Localizer["wp_command_cooldown"]);
            return;
        }

        // Set cooldown immediately
        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
        RefreshCommandCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);

        if (WeaponSync != null)
        {
            var inFlightKey = new KeyValuePair<int, ulong>(player.Slot, player.SteamID);

            // Ensure database data is loaded before refreshing weapons to avoid race conditions
            _ = Task.Run(async () =>
            {
                try
                {
                    await QueueGetPlayerData(playerInfo);
                    MarkWeaponDataReady(playerInfo);
                    // After DB sync, refresh player cosmetics and weapons
                    Server.NextFrame(() =>
                    {
                        if (player == null || !player.IsValid) return;

                        ApplyRefreshedCosmetics(player);
                    });
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("!wp reload failed for {SteamId}: {Message}", playerInfo.SteamId, ex.Message);
                    // Fallback: even if DB fetch fails, still attempt a refresh (without skipping knife)
                    Server.NextFrame(() =>
                    {
                        if (player == null || !player.IsValid) return;

                        ApplyRefreshedCosmetics(player);
                    });
                }
                finally
                {
                    _refreshInFlight.TryRemove(inFlightKey);
                }
            });
        }

        if (!string.IsNullOrEmpty(Localizer["wp_command_refresh_done"]))
        {
            player.Print(Localizer["wp_command_refresh_done"]);
        }
    }

    // css_wp_refresh <all|steamid64|#userid|name>: reload the targets' rows (queued behind their
    // pending writes) and re-apply on the game thread. Server console is always allowed.
    private void OnCommandRefreshAdmin(CCSPlayerController? caller, CommandInfo command)
    {
        if (caller != null && !AdminManager.PlayerHasPermissions(caller, Config.Additional.RefreshAdminPermission))
        {
            command.ReplyToCommand("[WeaponPaints] No permission.");
            return;
        }
        if (WeaponSync == null)
            return;

        var arg = command.ArgCount >= 2 ? command.ArgString.Trim().Trim('"') : "";
        if (arg.Length == 0)
        {
            command.ReplyToCommand($"[WeaponPaints] Usage: {command.GetArg(0)} <all|steamid64|#userid|name>");
            return;
        }

        var humans = Utilities.GetPlayers()
            .Where(p => p is { IsValid: true, IsBot: false, IsHLTV: false, Connected: PlayerConnectedState.Connected })
            .ToList();

        List<CCSPlayerController> targets;
        if (arg.Equals("all", StringComparison.OrdinalIgnoreCase) || arg == "@all")
            targets = humans;
        else if (ulong.TryParse(arg, out var steamId64) && arg.Length >= 15)
            targets = humans.Where(p => p.SteamID == steamId64).ToList();
        else if (arg.StartsWith('#') && int.TryParse(arg[1..], out var userId))
            targets = humans.Where(p => p.UserId == userId).ToList();
        else
        {
            var exact = humans.Where(p => string.Equals(p.PlayerName, arg, StringComparison.OrdinalIgnoreCase)).ToList();
            targets = exact.Count > 0 ? exact : humans.Where(p => p.PlayerName.Contains(arg, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Count > 1)
            {
                command.ReplyToCommand($"[WeaponPaints] '{arg}' matches {targets.Count} players ({string.Join(", ", targets.Select(t => t.PlayerName))}) - use #userid or the SteamID64.");
                return;
            }
        }

        if (targets.Count == 0)
        {
            command.ReplyToCommand($"[WeaponPaints] No connected player matches '{arg}'.");
            return;
        }

        foreach (var target in targets)
        {
            // Unsaved StatTrak kills first, so the reload can't read an older count.
            FlushStatTrak(target.Slot);

            var playerInfo = ClaimSlot(target);
            var slot = target.Slot;
            var steamId = target.SteamID;
            _ = Task.Run(async () =>
            {
                await QueueGetPlayerData(playerInfo);
                MarkWeaponDataReady(playerInfo);
                Server.NextFrame(() =>
                {
                    var current = Utilities.GetPlayerFromSlot(slot);
                    if (current is { IsValid: true } && current.SteamID == steamId)
                        ApplyRefreshedCosmetics(current);
                });
            });
        }

        command.ReplyToCommand($"[WeaponPaints] Refreshing {targets.Count} player(s): {string.Join(", ", targets.Select(t => t.PlayerName))}");
    }

    // Main-thread only. Shared by !wp and the web-refresh poller — call after GetPlayerData
    // has repopulated the caches.
    internal void ApplyRefreshedCosmetics(CCSPlayerController player)
    {
        GivePlayerGloves(player);
        // Single coordinated refresh (incl. knife). Splitting into RefreshKnife +
        // RefreshWeapons(excludeKnife:true) ran two regive cycles that raced and
        // dropped stickers (e.g. sticker slot 0 vanished after !wp while !sticker,
        // which uses this same full call, kept it).
        RefreshWeapons(player);
        // RefreshWeapons only regives rifle/pistol gear slots; the carried C4 is re-applied in place.
        RefreshC4InPlace(player);
        GivePlayerAgent(player);
        GivePlayerMusicKit(player);
        AddTimer(0.15f, () => GivePlayerPin(player), CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void OnCommandWS(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.SkinEnabled)
            return;
        if (!Utility.IsPlayerValid(player))
            return;

        if (!string.IsNullOrEmpty(Localizer["wp_info_website"]))
        {
            player!.Print(Localizer["wp_info_website", Config.Website]);
        }
        if (!string.IsNullOrEmpty(Localizer["wp_info_refresh"]))
        {
            player!.Print(Localizer["wp_info_refresh"]);
        }

        if (Config.Additional.GloveEnabled)
        {
            if (!string.IsNullOrEmpty(Localizer["wp_info_glove"]))
            {
                player!.Print(Localizer["wp_info_glove"]);
            }

            if (_gBCommandsAllowed && !string.IsNullOrEmpty(Localizer["wp_info_glove_floatseed"]))
            {
                player!.Print(Localizer["wp_info_glove_floatseed"]);
            }
        }

        if (Config.Additional.AgentEnabled)
            if (!string.IsNullOrEmpty(Localizer["wp_info_agent"]))
            {
                player!.Print(Localizer["wp_info_agent"]);
            }

        if (Config.Additional.MusicEnabled)
            if (!string.IsNullOrEmpty(Localizer["wp_info_music"]))
            {
                player!.Print(Localizer["wp_info_music"]);
            }

        if (Config.Additional.PinsEnabled)
            if (!string.IsNullOrEmpty(Localizer["wp_info_pin"]))
            {
                player!.Print(Localizer["wp_info_pin"]);
            }

        if (Config.Additional.PetsEnabled)
            if (!string.IsNullOrEmpty(Localizer["wp_info_pet"]))
            {
                player!.Print(Localizer["wp_info_pet"]);
            }

        PrintLocalized(player!, "wp_info_nametag");
        if (Config.Additional.CopySkinEnabled)
            PrintLocalized(player!, "wp_info_copy");

        if (!Config.Additional.KnifeEnabled)
            return;
        if (!string.IsNullOrEmpty(Localizer["wp_info_knife"]))
        {
            player!.Print(Localizer["wp_info_knife"]);
        }
    }

    private void OnCommandFloat(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.SkinEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player) || player == null)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        if (command.ArgCount < 2)
        {
            // No arg form: stash pending-Wear state, prompt player, and intercept their
            // next say message via OnPlayerChatSeedWearInput.
            BeginSeedWearChatPrompt(player, PendingSeedWearKind.Wear);
            return;
        }

        // IsFinite: TryParse accepts "NaN" / "Infinity", and Math.Clamp lets NaN through to the stored row.
        if (!float.TryParse(command.GetArg(1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var floatValue) || !float.IsFinite(floatValue))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_float_invalid"]))
            {
                player.Print(Localizer["wp_float_invalid"]);
            }
            return;
        }

        ApplyHeldWeaponWear(player, floatValue);
    }

    private void OnCommandSeed(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.SkinEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player) || player == null)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        if (command.ArgCount < 2)
        {
            // No arg form: stash pending-Seed state, prompt player, and intercept their
            // next say message via OnPlayerChatSeedWearInput.
            BeginSeedWearChatPrompt(player, PendingSeedWearKind.Seed);
            return;
        }

        if (!int.TryParse(command.GetArg(1), out var seedValue))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_seed_invalid"]))
            {
                player.Print(Localizer["wp_seed_invalid"]);
            }
            return;
        }

        ApplyHeldWeaponSeed(player, seedValue);
    }

    // Shared apply path for !float/wear and the chat-input no-arg flow: resolve the held weapon,
    // then the same path the customize menu uses (ApplyWeaponWear / ApplyWeaponSeed).
    private void ApplyHeldWeaponWear(CCSPlayerController player, float floatValue)
    {
        var weaponDefIndex = HeldWeaponDefIndex(player);
        if (weaponDefIndex < 0)
        {
            PrintLocalized(player, "wp_float_no_weapon");
            return;
        }
        ApplyWeaponWear(player, weaponDefIndex, floatValue);
    }

    private void ApplyHeldWeaponSeed(CCSPlayerController player, int seedValue)
    {
        var weaponDefIndex = HeldWeaponDefIndex(player);
        if (weaponDefIndex < 0)
        {
            PrintLocalized(player, "wp_seed_no_weapon");
            return;
        }
        ApplyWeaponSeed(player, weaponDefIndex, seedValue);
    }

    private void OnCommandGloveFloat(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.GloveEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player) || player == null)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        if (command.ArgCount < 2)
        {
            BeginGloveSeedWearChatPrompt(player, PendingSeedWearKind.GloveWear);
            return;
        }

        // IsFinite: TryParse accepts "NaN" / "Infinity", and Math.Clamp lets NaN through to the stored row.
        if (!float.TryParse(command.GetArg(1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var floatValue) || !float.IsFinite(floatValue))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_float_invalid"]))
                player.Print(Localizer["wp_float_invalid"]);
            return;
        }

        ApplyGloveWear(player, floatValue);
    }

    private void OnCommandGloveSeed(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.GloveEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player) || player == null)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        if (command.ArgCount < 2)
        {
            BeginGloveSeedWearChatPrompt(player, PendingSeedWearKind.GloveSeed);
            return;
        }

        if (!int.TryParse(command.GetArg(1), out var seedValue))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_seed_invalid"]))
                player.Print(Localizer["wp_seed_invalid"]);
            return;
        }

        ApplyGloveSeed(player, seedValue);
    }

    // Resolve the glove def index the player currently wears. Prefers the active team's
    // glove; falls back to any non-zero team entry (e.g. player still in warmup/spectator
    // when they picked). Returns false when the player has no custom glove applied.
    private bool TryGetCurrentGloveDefIndex(CCSPlayerController player, out int gloveDefIndex)
    {
        gloveDefIndex = 0;
        if (!GPlayersGlove.TryGetValue(player.Slot, out var gloves))
            return false;

        if (player.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist
            && gloves.TryGetValue(player.Team, out var teamGlove) && teamGlove != 0)
        {
            gloveDefIndex = teamGlove;
            return true;
        }

        foreach (var kv in gloves)
        {
            if (kv.Value != 0)
            {
                gloveDefIndex = kv.Value;
                return true;
            }
        }
        return false;
    }

    // Shared apply path for glove !glovefloat and its chat-input no-arg flow. Gloves are
    // never the "held" active weapon, so unlike ApplyHeldWeaponWear the target def index
    // comes from GPlayersGlove, and the refresh goes through GivePlayerGloves.
    private void ApplyGloveWear(CCSPlayerController player, float floatValue)
    {
        floatValue = Math.Clamp(floatValue, 0.00f, 1.00f);

        if (!TryGetCurrentGloveDefIndex(player, out var gloveDefIndex))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_glove_no_glove"]))
                player.Print(Localizer["wp_glove_no_glove"]);
            return;
        }

        if (!HasChangedPaint(player, gloveDefIndex, out _))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_glove_no_skin"]))
                player.Print(Localizer["wp_glove_no_skin"]);
            return;
        }

        var playerSkins = GPlayerWeaponsInfo.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
        var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

        foreach (var team in teamsToCheck)
        {
            var teamWeapons = playerSkins.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>());
            if (teamWeapons.TryGetValue(gloveDefIndex, out var weaponInfo))
                weaponInfo.Wear = floatValue;
        }

        var playerInfo = PlayerInfo.From(player);

        if (_gBCommandsAllowed && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
            GivePlayerGloves(player);

        QueueWeaponRowWrite(player, gloveDefIndex, teamsToCheck);

        if (!string.IsNullOrEmpty(Localizer["wp_float_set"]))
            player.Print(Localizer["wp_float_set", floatValue.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)]);
    }

    private void ApplyGloveSeed(CCSPlayerController player, int seedValue)
    {
        seedValue = Math.Clamp(seedValue, 0, 1000);

        if (!TryGetCurrentGloveDefIndex(player, out var gloveDefIndex))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_glove_no_glove"]))
                player.Print(Localizer["wp_glove_no_glove"]);
            return;
        }

        if (!HasChangedPaint(player, gloveDefIndex, out _))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_glove_no_skin"]))
                player.Print(Localizer["wp_glove_no_skin"]);
            return;
        }

        var playerSkins = GPlayerWeaponsInfo.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
        var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

        foreach (var team in teamsToCheck)
        {
            var teamWeapons = playerSkins.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>());
            if (teamWeapons.TryGetValue(gloveDefIndex, out var weaponInfo))
                weaponInfo.Seed = seedValue;
        }

        var playerInfo = PlayerInfo.From(player);

        if (_gBCommandsAllowed && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
            GivePlayerGloves(player);

        QueueWeaponRowWrite(player, gloveDefIndex, teamsToCheck);

        if (!string.IsNullOrEmpty(Localizer["wp_seed_set"]))
            player.Print(Localizer["wp_seed_set", seedValue]);
    }

    private void BeginGloveSeedWearChatPrompt(CCSPlayerController player, PendingSeedWearKind kind)
    {
        if (!TryGetCurrentGloveDefIndex(player, out var gloveDefIndex))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_glove_no_glove"]))
                player.Print(Localizer["wp_glove_no_glove"]);
            return;
        }

        if (!HasChangedPaint(player, gloveDefIndex, out _))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_glove_no_skin"]))
                player.Print(Localizer["wp_glove_no_skin"]);
            return;
        }

        GPlayersPendingSeedWearInput[player.Slot] = new PendingChatInput(kind);

        var promptKey = kind == PendingSeedWearKind.GloveSeed ? "wp_seed_prompt" : "wp_float_prompt";
        if (!string.IsNullOrEmpty(Localizer[promptKey]))
            player.Print(Localizer[promptKey]);
    }

    private void BeginSeedWearChatPrompt(CCSPlayerController player, PendingSeedWearKind kind)
    {
        var weapon = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (weapon == null || !weapon.IsValid)
        {
            var noWeaponKey = kind == PendingSeedWearKind.Seed ? "wp_seed_no_weapon" : "wp_float_no_weapon";
            if (!string.IsNullOrEmpty(Localizer[noWeaponKey]))
                player.Print(Localizer[noWeaponKey]);
            return;
        }

        if (!HasChangedPaint(player, weapon.AttributeManager.Item.ItemDefinitionIndex, out _))
        {
            var noSkinKey = kind == PendingSeedWearKind.Seed ? "wp_seed_no_skin" : "wp_float_no_skin";
            if (!string.IsNullOrEmpty(Localizer[noSkinKey]))
                player.Print(Localizer[noSkinKey]);
            return;
        }

        GPlayersPendingSeedWearInput[player.Slot] = new PendingChatInput(kind);

        var promptKey = kind == PendingSeedWearKind.Seed ? "wp_seed_prompt" : "wp_float_prompt";
        if (!string.IsNullOrEmpty(Localizer[promptKey]))
            player.Print(Localizer[promptKey]);
    }

    // HookMode.Pre listener on say/say_team. Returns Continue normally so chat flows;
    // returns Handled when we consumed the message (pending input present and parsed)
    // so the value isn't echoed in public chat.
    private HookResult OnPlayerChatSeedWearInput(CCSPlayerController? player, CommandInfo info)
    {
        if (!Utility.IsPlayerValid(player) || player is null)
            return HookResult.Continue;
        if (!GPlayersPendingSeedWearInput.TryGetValue(player.Slot, out var pending))
            return HookResult.Continue;
        if (Environment.TickCount64 - pending.CreatedAt > PendingInputTimeoutMs)
        {
            GPlayersPendingSeedWearInput.TryRemove(player.Slot, out _);
            return HookResult.Continue;
        }

        var input = info.GetArg(1)?.Trim().Trim('"');
        if (string.IsNullOrEmpty(input))
            return HookResult.Continue;

        // Let the player escape the prompt via another command; don't consume slashes.
        if (input.StartsWith('!') || input.StartsWith('/'))
        {
            GPlayersPendingSeedWearInput.TryRemove(player.Slot, out _);
            return HookResult.Continue;
        }

        var kind = pending.Kind;
        var targeted = pending.DefIndex >= 0;

        switch (kind)
        {
            case PendingSeedWearKind.Seed or PendingSeedWearKind.GloveSeed:
            {
                if (!int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seedValue))
                {
                    // Prompt ends here: left pending, it ate every chat line of the player (who may
                    // just be talking, not answering) for the rest of the 60s window.
                    GPlayersPendingSeedWearInput.TryRemove(player.Slot, out _);
                    PrintLocalized(player, "wp_seed_invalid");
                    return HookResult.Handled;
                }
                if (kind == PendingSeedWearKind.GloveSeed)
                    ApplyGloveSeed(player, seedValue);
                else if (targeted)
                    ApplyWeaponSeed(player, pending.DefIndex, seedValue);
                else
                    ApplyHeldWeaponSeed(player, seedValue);
                break;
            }
            case PendingSeedWearKind.Wear or PendingSeedWearKind.GloveWear:
            {
                if ((!float.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out var floatValue)
                    && !float.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out floatValue))
                    || !float.IsFinite(floatValue))
                {
                    GPlayersPendingSeedWearInput.TryRemove(player.Slot, out _);
                    PrintLocalized(player, "wp_float_invalid");
                    return HookResult.Handled;
                }
                if (kind == PendingSeedWearKind.GloveWear)
                    ApplyGloveWear(player, floatValue);
                else if (targeted)
                    ApplyWeaponWear(player, pending.DefIndex, floatValue);
                else
                    ApplyHeldWeaponWear(player, floatValue);
                break;
            }
            case PendingSeedWearKind.Nametag:
            {
                var defIndex = targeted ? pending.DefIndex : HeldWeaponDefIndex(player);
                if (defIndex >= 0)
                    ApplyWeaponNametag(player, defIndex, input == "-" ? null : input);
                break;
            }
            case PendingSeedWearKind.StickerSearch:
            {
                GPlayersPendingSeedWearInput.TryRemove(player.Slot, out _);
                OpenStickerSearchResults(player, pending.DefIndex, pending.Slot, input);
                return HookResult.Handled;
            }
        }

        GPlayersPendingSeedWearInput.TryRemove(player.Slot, out _);

        // Typed from the customize menu: bring it back with the new value.
        if (targeted && Config.Additional.CustomizeMenuEnabled && kind is PendingSeedWearKind.Seed or PendingSeedWearKind.Wear or PendingSeedWearKind.Nametag)
            OpenWeaponCustomizeMenu(player, pending.DefIndex, null);

        return HookResult.Handled;
    }

    private void OnCommandDirectSkinSelection(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.SkinEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player) || player == null)
            return;

        // Check cooldown
        // if (CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) && DateTime.UtcNow < cooldownEndTime)
        // {
        // 	if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
        // 	{
        // 		player.Print(Localizer["wp_command_cooldown"]);
        // 	}
        // 	return;
        // }

        // If no argument, open the normal weapon selection menu
        if (command.ArgCount < 2)
        {
            CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
            OpenWeaponSelectionMenu(player);
            return;
        }

        var weaponArg = command.GetArg(1).ToLower();

        // Try to find the weapon by name or class name
        string? selectedWeaponClassname = null;
        string? selectedWeaponName = null;

        // Pass 1: exact match first so "bayonet" picks weapon_bayonet, not weapon_knife_m9_bayonet.
        foreach (var kvp in WeaponList)
        {
            var classNameStripped = kvp.Key.ToLower().Replace("weapon_", "");
            var displayName = kvp.Value.ToLower();
            var displayNameCompact = displayName.Replace("-", "").Replace(" ", "");

            if (classNameStripped == weaponArg || displayName == weaponArg || displayNameCompact == weaponArg)
            {
                selectedWeaponClassname = kvp.Key;
                selectedWeaponName = kvp.Value;
                break;
            }
        }

        // Pass 2: fall back to substring match (e.g., "ak" → "AK-47", "m9" → "M9 Bayonet").
        if (selectedWeaponClassname == null)
        {
            foreach (var kvp in WeaponList)
            {
                var className = kvp.Key.ToLower();
                var displayName = kvp.Value.ToLower();

                if (
                    className.Contains(weaponArg)
                    || className.Replace("weapon_", "").Contains(weaponArg)
                    || displayName.Contains(weaponArg)
                    || displayName.Replace("-", "").Replace(" ", "").Contains(weaponArg)
                )
                {
                    selectedWeaponClassname = kvp.Key;
                    selectedWeaponName = kvp.Value;
                    break;
                }
            }
        }

        // More than a weapon name ("ak redline"), or no weapon by that name ("asiimov"): search the
        // skin names of every weapon instead.
        var fullArg = command.ArgString.Trim().Trim('"');
        var fullArgIsWeapon = false;
        if (command.ArgCount > 2)
        {
            // "desert eagle", "m9 bayonet": a weapon name of several words is still that weapon's list.
            foreach (var kvp in WeaponList)
            {
                if (!string.Equals(kvp.Value, fullArg, StringComparison.OrdinalIgnoreCase))
                    continue;
                selectedWeaponClassname = kvp.Key;
                selectedWeaponName = kvp.Value;
                fullArgIsWeapon = true;
                break;
            }
        }

        if (selectedWeaponClassname == null || (command.ArgCount > 2 && !fullArgIsWeapon))
        {
            var query = fullArg;
            var matches = SearchSkins(query, SkinSearchLimit, out var total);
            if (matches.Count > 0)
            {
                if (total > matches.Count)
                    PrintLocalized(player, "wp_sticker_search_more", matches.Count, total);
                CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
                OpenSkinSearchResults(player, query, matches);
                return;
            }

            if (selectedWeaponClassname == null)
            {
                if (!string.IsNullOrEmpty(Localizer["wp_skin_weapon_not_found"]))
                    player.Print(Localizer["wp_skin_weapon_not_found", weaponArg]);
                return;
            }

            if (!string.IsNullOrEmpty(Localizer["wp_skin_no_skins_found"]))
                player.Print(Localizer["wp_skin_no_skins_found", query]);
        }

        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
        OpenSkinSelectionMenuForWeapon(player, selectedWeaponClassname, selectedWeaponName!);
    }

    private const int SkinSearchLimit = 100;

    // Skins of any weapon whose name ("AK-47 | Redline") contains every word of the query, in
    // catalog order. `total` counts all matches, `limit` caps the returned list (menu size).
    internal static List<(string WeaponClassname, int Paint, string Name)> SearchSkins(string query, int limit, out int total)
        => SearchSkins(SkinsByWeaponName, query, limit, out total);

    internal static List<(string WeaponClassname, int Paint, string Name)> SearchSkins(
        IReadOnlyDictionary<string, List<JObject>> skinsByWeapon, string query, int limit, out int total)
    {
        total = 0;
        var results = new List<(string, int, string)>();
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return results;

        foreach (var (weaponClassname, skins) in skinsByWeapon)
        {
            foreach (var skin in skins)
            {
                var name = skin["paint_name"]?.ToString();
                if (string.IsNullOrEmpty(name) || !int.TryParse(skin["paint"]?.ToString(), out var paint) || paint == 0)
                    continue;

                // "ak47" should find "AK-47": compare against the name with and without its dashes.
                var compact = name.Replace("-", "");
                var matched = true;
                foreach (var word in words)
                {
                    if (!name.Contains(word, StringComparison.OrdinalIgnoreCase) && !compact.Contains(word, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = false;
                        break;
                    }
                }
                if (!matched)
                    continue;

                total++;
                if (results.Count < limit)
                    results.Add((weaponClassname, paint, name));
            }
        }

        return results;
    }

    private void OpenSkinSearchResults(CCSPlayerController player, string query, List<(string WeaponClassname, int Paint, string Name)> matches)
    {
        var menu = Utility.CreateMenu(Localizer["wp_skin_menu_skin_title", $"\"{query}\""]);
        foreach (var (weaponClassname, paint, name) in matches)
        {
            menu.AddItem($"{name} ({paint})", (p, _) =>
            {
                if (Utility.IsPlayerValid(p))
                    ApplySkinPick(p, weaponClassname, paint, $"{name} ({paint})", menu);
            });
        }

        menu.Display(player, 0);
    }

    // Weapons that belong to a category. Knives are matched by classname prefix so all
    // knife/bayonet variants land under the "Knives" category regardless of WeaponCategory.
    private static List<KeyValuePair<string, string>> GetWeaponsInCategory(string category)
    {
        return WeaponList.Where(kvp =>
        {
            if (category == "Knives")
                return kvp.Key.StartsWith("weapon_knife") || kvp.Key.StartsWith("weapon_bayonet");
            return WeaponCategory.TryGetValue(kvp.Key, out var c) && c == category;
        }).ToList();
    }

    // Top level of the organized skin menu: pick a category (Rifles/Pistols/...).
    private void OpenWeaponSelectionMenu(CCSPlayerController player)
    {
        var categoryMenu = Utility.CreateMenu(Localizer["wp_skin_menu_category_title"]);
        if (categoryMenu == null)
            return;

        foreach (var category in WeaponCategoryOrder)
        {
            var weaponsInCategory = GetWeaponsInCategory(category);
            if (weaponsInCategory.Count == 0)
                continue;

            var cat = category;
            categoryMenu.AddItem(Localizer["wp_cat_" + cat.ToLower()], (p, option) =>
            {
                if (!Utility.IsPlayerValid(p) || p == null)
                    return;

                OpenWeaponCategoryMenu(p, cat, weaponsInCategory, categoryMenu);
            });
        }

        categoryMenu.Display(player, 0);
    }

    // Second level: weapons within a chosen category → skin submenu.
    private void OpenWeaponCategoryMenu(CCSPlayerController player, string category, List<KeyValuePair<string, string>> weapons, CS2MenuManager.API.Interface.IMenu? back = null)
    {
        var weaponMenu = Utility.CreateMenu(Localizer["wp_cat_" + category.ToLower()]);
        if (weaponMenu == null)
            return;
        weaponMenu.PrevMenu = back;

        foreach (var kvp in weapons)
        {
            var weaponClassname = kvp.Key;
            var weaponName = kvp.Value;
            weaponMenu.AddItem(weaponName, (p, option) =>
            {
                if (!Utility.IsPlayerValid(p) || p == null)
                    return;

                OpenSkinSelectionMenuForWeapon(p, weaponClassname, weaponName, weaponMenu);
            });
        }

        weaponMenu.Display(player, 0);
    }

    // `back` = the weapon list this was opened from, so the skin list has a way back to it.
    private void OpenSkinSelectionMenuForWeapon(CCSPlayerController player, string weaponClassname, string weaponDisplayName, CS2MenuManager.API.Interface.IMenu? back = null)
    {
        // Index lookup instead of a scan of the whole ~2k-entry skin list per menu open.
        if (!SkinsByWeaponName.TryGetValue(weaponClassname, out var skinsForSelectedWeapon) || skinsForSelectedWeapon.Count == 0)
        {
            if (!string.IsNullOrEmpty(Localizer["wp_skin_no_skins_found"]))
            {
                player.Print(Localizer["wp_skin_no_skins_found", weaponDisplayName]);
            }
            return;
        }

        var skinSubMenu = Utility.CreateMenu(Localizer["wp_skin_menu_skin_title", weaponDisplayName]);
        skinSubMenu.PrevMenu = back;
        if (skinSubMenu == null)
            return;

        var handleSkinSelection = (CCSPlayerController p, ItemOption opt) =>
        {
            if (!Utility.IsPlayerValid(p))
                return;

            var selectedSkin = opt.Text;
            var selectedPaintId = selectedSkin[(selectedSkin.LastIndexOf('(') + 1)..].Trim(')');
            if (int.TryParse(selectedPaintId, out var paintId))
                ApplySkinPick(p, weaponClassname, paintId, selectedSkin, skinSubMenu);
        };

        foreach (var skin in skinsForSelectedWeapon)
        {
            if (!skin.TryGetValue("paint_name", out var paintNameObj) || !skin.TryGetValue("paint", out var paintObj))
                continue;
            var paintName = paintNameObj?.ToString();
            var paint = paintObj?.ToString();

            if (!string.IsNullOrEmpty(paintName) && !string.IsNullOrEmpty(paint))
            {
                skinSubMenu.AddItem($"{paintName} ({paint})", handleSkinSelection);
            }
        }

        skinSubMenu.Display(player, 0);
    }

    // A skin picked from a menu (the weapon's skin list or a search result): stores it for the
    // player's team(s), queues the write and the refresh, then offers the customize menu.
    private void ApplySkinPick(CCSPlayerController p, string weaponClassname, int paintId, string selectedSkin, CS2MenuManager.API.Interface.IMenu menu)
    {
        {
            SkinsByWeaponName.TryGetValue(weaponClassname, out var weaponSkins);
            var firstSkin = weaponSkins?.FirstOrDefault();

            if (
                firstSkin == null
                || !firstSkin.TryGetValue("weapon_defindex", out var weaponDefIndexObj)
                || !int.TryParse(weaponDefIndexObj.ToString(), out var weaponDefIndex)
            )
                return;

            if (Config.Additional.ShowSkinImage)
            {
                JObject? foundSkin = null;
                if (weaponSkins != null)
                {
                    foreach (var s in weaponSkins)
                    {
                        if (((int?)s["paint"] ?? 0) == paintId && s["image"] != null)
                        {
                            foundSkin = s;
                            break;
                        }
                    }
                }
                var image = foundSkin?["image"]?.ToString() ?? "";
                _playerWeaponImage[p.Slot] = image;
                AddTimer(2.0f, () => _playerWeaponImage.Remove(p.Slot), TimerFlags.STOP_ON_MAPCHANGE);
            }

            p.Print(Localizer["wp_skin_menu_select", selectedSkin]);

            // Remember the outgoing paint's wear/seed before it is replaced.
            var teamsToCheck = TeamsFor(p);
            RememberPaint(p, weaponDefIndex, teamsToCheck);

            var playerSkins = GPlayerWeaponsInfo.GetOrAdd(p.Slot, _ => new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
            foreach (var team in teamsToCheck)
            {
                var teamWeapons = playerSkins.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>());
                var value = teamWeapons.GetOrAdd(weaponDefIndex, _ => new WeaponInfo());
                value.Paint = paintId;
                if (Config.Additional.PaintMemoryEnabled && TryRecallPaint(p.Slot, team, weaponDefIndex, paintId, out var remembered))
                {
                    value.Wear = remembered.Wear;
                    value.Seed = remembered.Seed;
                }
                else
                {
                    value.Wear = ClampWearForPaint(weaponDefIndex, paintId, 0.01f);
                    value.Seed = 0;
                }
            }

            if (_temporaryPlayerWeaponWear.TryGetValue(p.Slot, out var tempWear))
                tempWear.TryRemove(weaponDefIndex, out _);

            // Persist whether or not the player is alive (dead players used to lose the pick).
            QueueWeaponRowWrite(p, weaponDefIndex, teamsToCheck);
            ScheduleWeaponRefresh(p, weaponDefIndex);

            if (Config.Additional.CustomizeMenuEnabled && paintId != 0)
                OpenWeaponCustomizeMenu(p, weaponDefIndex, menu);
        }
    }

    private void OnCommandMenu(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !Utility.IsPlayerValid(player))
            return;

        // CS2MenuManager builds the menu-type chooser; selecting an item persists via SetPlayerMenuType.
        var chooser = MenuTypeManager.MenuTypeMenuByType(typeof(PlayerMenu), player, this, null!);
        chooser.Display(player, 0);
    }

    private void RegisterCommands()
    {
        Config.Additional.CommandStattrak.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Stattrak toggle",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;

                    OnCommandStattrak(player, info);
                }
            );
        });

        Config.Additional.CommandMenu.ForEach(c =>
        {
            AddGatedCommand($"css_{c}", "Pick your preferred menu style", (player, info) => OnCommandMenu(player, info));
        });

        Config.Additional.CommandSkin.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Skins info",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandWS(player, info);
                }
            );
        });

        Config.Additional.CommandRefresh.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Skins refresh",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandRefresh(player, info);
                }
            );
        });

        // Register float command
        Config.Additional.CommandFloat.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Set weapon float/wear value",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandFloat(player, info);
                }
            );
        });

        // Register seed command
        Config.Additional.CommandSeed.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Set weapon pattern seed",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandSeed(player, info);
                }
            );
        });

        // Register glove float command
        Config.Additional.CommandGloveFloat.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Set glove float/wear value",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandGloveFloat(player, info);
                }
            );
        });

        // Register glove seed command
        Config.Additional.CommandGloveSeed.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Set glove pattern seed",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandGloveSeed(player, info);
                }
            );
        });

        // Register sticker command
        Config.Additional.CommandSticker.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Apply sticker to held weapon",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandSticker(player, info);
                }
            );
        });

        // Register gen command (apply an item from an inspect link / gen code)
        if (Config.Additional.CommandGenEnabled)
        {
            Config.Additional.CommandGen.ForEach(c =>
            {
                AddGatedCommand(
                    $"css_{c}",
                    "Apply a skin from an inspect link or gen code",
                    (player, info) =>
                    {
                        if (!Utility.IsPlayerValid(player))
                            return;
                        OnCommandGen(player, info);
                    }
                );
            });
        }

        Config.Additional.CommandNametag.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Set the name tag of the held weapon",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;
                    OnCommandNametag(player, info);
                }
            );
        });

        if (Config.Additional.CopySkinEnabled)
        {
            Config.Additional.CommandCopySkin.ForEach(c =>
            {
                AddGatedCommand(
                    $"css_{c}",
                    "Copy the skin of the weapon held by the player you spectate",
                    (player, info) =>
                    {
                        if (!Utility.IsPlayerValid(player))
                            return;
                        OnCommandCopySkin(player, info);
                    }
                );
            });
        }

        RegisterCatalogCommands();

        // Admin refresh: plain AddCommand (not the VIP gate) — it checks its own permission and
        // must work from the server console.
        Config.Additional.CommandRefreshAdmin.ForEach(c =>
        {
            AddCommand($"css_{c}", "Reload and re-apply a player's skins (admin)", OnCommandRefreshAdmin);
        });

        // Chat-input interceptor for !seed / !float no-arg flow. Pre-hook so we can swallow
        // the value message (HookResult.Handled) without it appearing in public chat.
        AddCommandListener("say", OnPlayerChatSeedWearInput, HookMode.Pre);
        AddCommandListener("say_team", OnPlayerChatSeedWearInput, HookMode.Pre);

        if (Config.Additional.CommandKillEnabled)
        {
            Config.Additional.CommandKill.ForEach(c =>
            {
                AddGatedCommand(
                    $"css_{c}",
                    "kill yourself",
                    (player, _) =>
                    {
                        if (player == null || !Utility.IsPlayerValid(player) || player.PlayerPawn.Value == null || !player.PlayerPawn.IsValid)
                            return;

                        player.PlayerPawn.Value.CommitSuicide(true, false);
                    }
                );
            });
        }
    }

    private void OnCommandStattrak(CCSPlayerController? player, CommandInfo commandInfo)
    {
        if (player == null || !player.IsValid)
            return;

        if (!_gBCommandsAllowed)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        var weaponDefIndex = HeldWeaponDefIndex(player);
        if (weaponDefIndex < 0 || !HasChangedPaint(player, weaponDefIndex, out _))
            return;

        ToggleWeaponStatTrak(player, weaponDefIndex);
    }

    private void SetupKnifeMenu()
    {
        if (!Config.Additional.KnifeEnabled || !_gBCommandsAllowed)
            return;

        var knivesOnly = WeaponList.Where(pair => pair.Key.StartsWith("weapon_knife") || pair.Key.StartsWith("weapon_bayonet")).ToDictionary(pair => pair.Key, pair => pair.Value);

        var giveItemMenu = Utility.CreateMenu(Localizer["wp_knife_menu_title"]);

        var handleGive = (CCSPlayerController player, ItemOption option) =>
        {
            if (!Utility.IsPlayerValid(player))
                return;

            var playerKnives = GPlayersKnife.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, string>());
            var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

            var knifeName = option.Text;
            var knifeKey = knivesOnly.FirstOrDefault(x => x.Value == knifeName).Key;
            if (string.IsNullOrEmpty(knifeKey))
                return;
            if (!string.IsNullOrEmpty(Localizer["wp_knife_menu_select"]))
            {
                player.Print(Localizer["wp_knife_menu_select", knifeName]);
            }

            if (!string.IsNullOrEmpty(Localizer["wp_knife_menu_kill"]) && Config.Additional.CommandKillEnabled)
            {
                player.Print(Localizer["wp_knife_menu_kill"]);
            }

            PlayerInfo playerInfo = PlayerInfo.From(player);

            foreach (var team in teamsToCheck)
            {
                // Attempt to get the existing knives
                playerKnives[team] = knifeKey;
            }

            if (_gBCommandsAllowed && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
                RefreshWeapons(player);

            QueueDb(playerInfo, "knife", sync => sync.SyncKnifeToDatabase(playerInfo, knifeKey, teamsToCheck));
        };
        foreach (var knifePair in knivesOnly)
        {
            giveItemMenu?.AddItem(knifePair.Value, handleGive);
        }
        Config.Additional.CommandKnife.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Knife Menu",
                (player, _) =>
                {
                    if (giveItemMenu == null)
                        return;
                    if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed)
                        return;

                    if (player == null || player.UserId == null)
                        return;

                    if (
                        !CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime)
                        || DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow)
                    )
                    {
                        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);

                        giveItemMenu.Display(player, 0);

                        return;
                    }
                    // if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
                    // {
                    // 	player.Print(Localizer["wp_command_cooldown"]);
                    // }
                }
            );
        });
    }

    private void SetupSkinsMenu()
    {
        // Register the direct skin selection command with argument support
        Config.Additional.CommandSkinSelection.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Skins selection menu (optionally specify weapon: !skins ak47)",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player))
                        return;

                    if (player == null || player.UserId == null)
                        return;

                    OnCommandDirectSkinSelection(player, info);
                }
            );
        });
    }

    private void SetupGlovesMenu()
    {
        var glovesSelectionMenu = Utility.CreateMenu(Localizer["wp_glove_menu_title"]);
        if (glovesSelectionMenu == null)
            return;

        var handleGloveSelection = (CCSPlayerController player, ItemOption option) =>
        {
            if (!Utility.IsPlayerValid(player) || player is null)
                return;

            var selectedPaintName = option.Text;

            var playerGloves = GPlayersGlove.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
            var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

            GlovesByPaintName.TryGetValue(selectedPaintName, out var selectedGlove);
            var image = selectedGlove?["image"]?.ToString() ?? "";
            if (selectedGlove == null || !int.TryParse(selectedGlove["weapon_defindex"]?.ToString(), out var weaponDefindex) || !int.TryParse(selectedGlove["paint"]?.ToString(), out var paint))
                return;
            if (Config.Additional.ShowSkinImage)
            {
                _playerWeaponImage[player.Slot] = image;
                AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
            }

            PlayerInfo playerInfo = PlayerInfo.From(player);

            if (paint != 0)
            {
                // Snapshot the player's default gloves *before* the first custom override,
                // so a later "None" pick can revert without respawn.
                var pawn = player.PlayerPawn.Value;
                if (pawn != null && pawn.IsValid)
                {
                    CacheCurrentNativeGloveSnapshot(player, pawn);
                }

                var playerWeapons = GPlayerWeaponsInfo.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
                foreach (var team in teamsToCheck)
                {
                    playerGloves[team] = (ushort)weaponDefindex;
                    var weaponInfo = playerWeapons.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>()).GetOrAdd(weaponDefindex, _ => new WeaponInfo());
                    weaponInfo.Paint = paint;
                    weaponInfo.Wear = 0.00f;
                    weaponInfo.Seed = 0;
                }
            }
            else
            {
                foreach (var team in teamsToCheck)
                {
                    playerGloves.TryRemove(team, out _);
                }
                if (playerGloves.IsEmpty)
                {
                    GPlayersGlove.TryRemove(player.Slot, out _);
                }
            }

            QueueDb(playerInfo, "glove", sync => sync.SyncGloveToDatabase(playerInfo, (ushort)weaponDefindex, teamsToCheck));
            if (paint != 0)
                QueueWeaponRowWrite(player, weaponDefindex, teamsToCheck);

            if (paint == 0)
            {
                AddTimer(0.05f, () => RestorePlayerDefaultGloves(player), TimerFlags.STOP_ON_MAPCHANGE);
            }
            else
            {
                AddTimer(0.1f, () => GivePlayerGloves(player), CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
            }

			//force gloves model refresh to prevent model overlap
			player.ExecuteClientCommand("lastinv");
			AddTimer(0.15f, () =>
			{
				if (player.IsValid && player.PawnIsAlive)
					player.ExecuteClientCommand("lastinv");
			}, TimerFlags.STOP_ON_MAPCHANGE);
        };

        // Add weapon options to the weapon selection menu
        foreach (var paintName in GlovesList.Select(gloveObject => gloveObject["paint_name"]?.ToString() ?? "").Where(paintName => paintName.Length > 0))
        {
            glovesSelectionMenu.AddItem(paintName, handleGloveSelection);
        }

        // Command to open the weapon selection menu for players
        Config.Additional.CommandGlove.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Gloves selection menu",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed)
                        return;

                    if (player == null || player.UserId == null)
                        return;

                    if (
                        !CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime)
                        || DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow)
                    )
                    {
                        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
                        glovesSelectionMenu?.Display(player, 0);
                        return;
                    }
                    // if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
                    // {
                    // 	player.Print(Localizer["wp_command_cooldown"]);
                    // }
                }
            );
        });
    }

    private void SetupAgentsMenu()
    {
        var ctAgentMenu = Utility.CreateMenu(Localizer["wp_agent_menu_title"]);
        var tAgentMenu = Utility.CreateMenu(Localizer["wp_agent_menu_title"]);
        if (ctAgentMenu == null || tAgentMenu == null)
            return;

        var handleAgentSelection = (CCSPlayerController player, ItemOption option) =>
        {
            if (!Utility.IsPlayerValid(player) || player is null)
                return;

            var selectedAgentName = option.Text;
            var playerTeam = player.TeamNum.ToString();

            AgentsByNameAndTeam.TryGetValue((selectedAgentName, player.TeamNum), out var selectedAgent);
            var image = selectedAgent?["image"]?.ToString() ?? "";
            if (selectedAgent == null || !selectedAgent.ContainsKey("model") || !selectedAgent.ContainsKey("team"))
                return;

            if (Config.Additional.ShowSkinImage)
            {
                _playerWeaponImage[player.Slot] = image;
                AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), TimerFlags.STOP_ON_MAPCHANGE);
            }

            var model = selectedAgent["model"]?.ToString();
            var team = selectedAgent["team"]?.ToString();

            if (string.IsNullOrEmpty(model) || string.IsNullOrEmpty(team))
                return;

            PlayerInfo playerInfo = PlayerInfo.From(player);

            var currentAgents = GPlayersAgent.GetOrAdd(player.Slot, (null, null));
            var isDefault = model == "null";
            string? storedModel = isDefault ? null : model;

            if (team == "3")
            {
                GPlayersAgent[player.Slot] = (storedModel, currentAgents.T);
            }
            else if (team == "2")
            {
                GPlayersAgent[player.Slot] = (currentAgents.CT, storedModel);
            }

            if (!string.IsNullOrEmpty(Localizer["wp_agent_menu_select"]))
            {
                player.Print(Localizer["wp_agent_menu_select", selectedAgentName]);
            }

            // GivePlayerAgent handles both a custom agent and "Agent | Default" (puts the original
            // model back, or leaves it for the next spawn when the player is dead). The repeats cover
            // the menu close / weapon refresh that can land in the same frames.
            GivePlayerAgent(player);
            AddTimer(0.1f, () => { if (Utility.IsPlayerValid(player)) GivePlayerAgent(player); }, CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
            AddTimer(0.25f, () => { if (Utility.IsPlayerValid(player)) GivePlayerAgent(player); }, CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);

            if (GPlayersAgent.TryGetValue(player.Slot, out var agentsSnapshot))
                QueueDb(playerInfo, "agent", sync => sync.SyncAgentToDatabase(playerInfo, agentsSnapshot));
        };

        foreach (var agent in AgentsList)
        {
            var agentName = agent["agent_name"]?.ToString() ?? "";
            var agentTeam = agent["team"]?.ToString();
            if (agentName.Length == 0)
                continue;

            if (agentTeam == "3")
                ctAgentMenu.AddItem(agentName, handleAgentSelection);
            else if (agentTeam == "2")
                tAgentMenu.AddItem(agentName, handleAgentSelection);
        }

        // Command to open the agent selection menu for players
        Config.Additional.CommandAgent.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Agents selection menu",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed)
                        return;

                    if (player == null || player.UserId == null)
                        return;

                    if (
                        !CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime)
                        || DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow)
                    )
                    {
                        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);

                        if (player.TeamNum == 3)
                            ctAgentMenu?.Display(player, 0);
                        else if (player.TeamNum == 2)
                            tAgentMenu?.Display(player, 0);
                        return;
                    }
                }
            );
        });
    }

    private void SetupMusicMenu()
    {
        var musicSelectionMenu = Utility.CreateMenu(Localizer["wp_music_menu_title"]);
        if (musicSelectionMenu == null)
            return;

        var handleMusicSelection = (CCSPlayerController player, ItemOption option) =>
        {
            if (!Utility.IsPlayerValid(player) || player is null)
                return;

            var selectedPaintName = option.Text;

            var playerMusic = GPlayersMusic.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
            var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team]; // Corrected array initializer

            var selectedMusic = MusicList.FirstOrDefault(g => g.ContainsKey("name") && g["name"]?.ToString() == selectedPaintName);
            if (selectedMusic != null)
            {
                if (!selectedMusic.ContainsKey("id") || !selectedMusic.ContainsKey("name") || !int.TryParse(selectedMusic["id"]?.ToString(), out var paint))
                    return;
                var image = selectedMusic["image"]?.ToString() ?? "";
                if (Config.Additional.ShowSkinImage)
                {
                    _playerWeaponImage[player.Slot] = image;
                    AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), TimerFlags.STOP_ON_MAPCHANGE);
                }

                PlayerInfo playerInfo = PlayerInfo.From(player);

                if (paint != 0)
                {
                    foreach (var team in teamsToCheck)
                    {
                        playerMusic[team] = (ushort)paint;
                    }
                }
                else
                {
                    foreach (var team in teamsToCheck)
                    {
                        playerMusic[team] = 0;
                    }
                }

                GivePlayerMusicKit(player);

                if (!string.IsNullOrEmpty(Localizer["wp_music_menu_select"]))
                {
                    player.Print(Localizer["wp_music_menu_select", selectedPaintName]);
                }

                QueueDb(playerInfo, "music", sync => sync.SyncMusicToDatabase(playerInfo, (ushort)paint, teamsToCheck));
            }
            else
            {
                PlayerInfo playerInfo = PlayerInfo.From(player);

                foreach (var team in teamsToCheck)
                {
                    playerMusic[team] = 0;
                }

                GivePlayerMusicKit(player);

                if (!string.IsNullOrEmpty(Localizer["wp_music_menu_select"]))
                {
                    player.Print(Localizer["wp_music_menu_select", Localizer["None"]]);
                }

                QueueDb(playerInfo, "music", sync => sync.SyncMusicToDatabase(playerInfo, 0, teamsToCheck));
            }
        };

        musicSelectionMenu.AddItem(Localizer["None"], handleMusicSelection);
        // Add weapon options to the weapon selection menu
        foreach (var paintName in MusicList.Select(musicObject => musicObject["name"]?.ToString() ?? "").Where(paintName => paintName.Length > 0))
        {
            musicSelectionMenu.AddItem(paintName, handleMusicSelection);
        }

        // Command to open the weapon selection menu for players
        Config.Additional.CommandMusic.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Music selection menu",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed)
                        return;

                    if (player == null || player.UserId == null)
                        return;

                    if (
                        !CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime)
                        || DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow)
                    )
                    {
                        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
                        musicSelectionMenu.Display(player, 0);
                        return;
                    }
                    // if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
                    // {
                    // 	player.Print(Localizer["wp_command_cooldown"]);
                    // }
                }
            );
        });

        Config.Additional.CommandMusicOff.ForEach(c =>
        {
            AddGatedCommand($"css_{c}", "Turn MVP music off for yourself", (player, _) => OnCommandMusicOff(player, true));
        });
        Config.Additional.CommandMusicOn.ForEach(c =>
        {
            AddGatedCommand($"css_{c}", "Turn MVP music back on for yourself", (player, _) => OnCommandMusicOff(player, false));
        });
    }

    // !musicoff always turns it off and !musicon always on, so neither depends on what it was.
    private void OnCommandMusicOff(CCSPlayerController? player, bool musicOff)
    {
        if (!Utility.IsPlayerValid(player) || player is null)
            return;

        if (musicOff)
            GPlayersMusicOff[player.Slot] = true;
        else
            GPlayersMusicOff.TryRemove(player.Slot, out _);

        var message = Localizer[musicOff ? "wp_music_off" : "wp_music_on"];
        if (!string.IsNullOrEmpty(message))
            player.Print(message);

        var playerInfo = PlayerInfo.From(player);
        QueueDb(playerInfo, "musicoff", sync => sync.SyncMusicOffToDatabase(playerInfo, musicOff));
    }

    private void SetupPinsMenu()
    {
        var pinsSelectionMenu = Utility.CreateMenu(Localizer["wp_pins_menu_title"]);
        if (pinsSelectionMenu == null)
            return;

        var handlePinsSelection = (CCSPlayerController player, ItemOption option) =>
        {
            if (!Utility.IsPlayerValid(player) || player is null)
                return;

            var selectedPaintName = option.Text;

            var playerPins = GPlayersPin.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
            var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

            var selectedPin = PinsList.FirstOrDefault(g => g.ContainsKey("name") && g["name"]?.ToString() == selectedPaintName);
            if (selectedPin != null)
            {
                if (!selectedPin.ContainsKey("id") || !selectedPin.ContainsKey("name") || !int.TryParse(selectedPin["id"]?.ToString(), out var paint))
                    return;
                var image = selectedPin["image"]?.ToString() ?? "";
                if (Config.Additional.ShowSkinImage)
                {
                    _playerWeaponImage[player.Slot] = image;
                    AddTimer(2.0f, () => _playerWeaponImage.Remove(player.Slot), TimerFlags.STOP_ON_MAPCHANGE);
                }

                PlayerInfo playerInfo = PlayerInfo.From(player);

                if (paint != 0)
                {
                    foreach (var team in teamsToCheck)
                    {
                        playerPins[team] = (ushort)paint; // Set pin for each team
                    }
                }
                else
                {
                    foreach (var team in teamsToCheck)
                    {
                        playerPins.TryRemove(team, out _);
                    }
                    if (playerPins.IsEmpty)
                    {
                        GPlayersPin.TryRemove(player.Slot, out _);
                    }
                }

                if (!string.IsNullOrEmpty(Localizer["wp_pins_menu_select"]))
                {
                    player.Print(Localizer["wp_pins_menu_select", selectedPaintName]);
                }

                if (paint != 0)
                    GivePlayerPin(player);
                else
                    RestorePlayerDefaultPin(player);

                QueueDb(playerInfo, "pin", sync => sync.SyncPinToDatabase(playerInfo, (ushort)paint, teamsToCheck));
            }
            else
            {
                PlayerInfo playerInfo = PlayerInfo.From(player);

                foreach (var team in teamsToCheck)
                {
                    playerPins.TryRemove(team, out _);
                }

                if (playerPins.IsEmpty)
                {
                    GPlayersPin.TryRemove(player.Slot, out _);
                }

                if (!string.IsNullOrEmpty(Localizer["wp_pins_menu_select"]))
                {
                    player.Print(Localizer["wp_pins_menu_select", Localizer["None"]]);
                }

                RestorePlayerDefaultPin(player);

                QueueDb(playerInfo, "pin", sync => sync.SyncPinToDatabase(playerInfo, 0, teamsToCheck));
            }
        };

        pinsSelectionMenu.AddItem(Localizer["None"], handlePinsSelection);
        // Add weapon options to the weapon selection menu
        foreach (var paintName in PinsList.Select(musicObject => musicObject["name"]?.ToString() ?? "").Where(paintName => paintName.Length > 0))
        {
            pinsSelectionMenu.AddItem(paintName, handlePinsSelection);
        }

        // Command to open the weapon selection menu for players
        Config.Additional.CommandPin.ForEach(c =>
        {
            AddGatedCommand(
                $"css_{c}",
                "Pin selection menu",
                (player, info) =>
                {
                    if (!Utility.IsPlayerValid(player) || !_gBCommandsAllowed)
                        return;

                    if (player == null || player.UserId == null)
                        return;

                    if (
                        !CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime)
                        || DateTime.UtcNow >= (CommandsCooldown.TryGetValue(player.Slot, out cooldownEndTime) ? cooldownEndTime : DateTime.UtcNow)
                    )
                    {
                        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);
                        pinsSelectionMenu.Display(player, 0);
                        return;
                    }

                    // if (!string.IsNullOrEmpty(Localizer["wp_command_cooldown"]))
                    // {
                    // 	player.Print(Localizer["wp_command_cooldown"]);
                    // }
                }
            );
        });
    }

    private void OnCommandGen(CCSPlayerController? player, CommandInfo command)
    {
        if (!Config.Additional.SkinEnabled || !Config.Additional.CommandGenEnabled || !_gBCommandsAllowed)
            return;
        if (!Utility.IsPlayerValid(player) || player == null)
            return;

        // Prevent double-call from chat/console trigger
        if (LastCommandTime.TryGetValue(player.Slot, out var lastTime) && (DateTime.UtcNow - lastTime).TotalMilliseconds < 100)
            return;
        LastCommandTime[player.Slot] = DateTime.UtcNow;

        var permission = Config.Additional.CommandGenPermission;
        if (!string.IsNullOrEmpty(permission) && !AdminManager.PlayerHasPermissions(player, permission))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_gen_no_permission"]))
                player.Print(Localizer["wp_gen_no_permission"]);
            return;
        }

        if (command.ArgCount < 2)
        {
            if (!string.IsNullOrEmpty(Localizer["wp_gen_usage"]))
                player.Print(Localizer["wp_gen_usage"]);
            return;
        }

        // Gen triggers a kill+regive refresh, so it shares the loadout-command cooldown.
        if (CommandsCooldown.TryGetValue(player.Slot, out var cooldownEndTime) && DateTime.UtcNow < cooldownEndTime)
            return;
        CommandsCooldown[player.Slot] = DateTime.UtcNow.AddSeconds(Config.CmdRefreshCooldownSeconds);

        var result = InspectItemPreview.TryParse(command.ArgString, out var item);
        if (result == InspectParseResult.OwnedItemLink)
        {
            if (!string.IsNullOrEmpty(Localizer["wp_gen_owned_link"]))
                player.Print(Localizer["wp_gen_owned_link"]);
            return;
        }

        if (result != InspectParseResult.Ok)
        {
            // Not a hex payload. Try the classic space-separated numeric gen code next
            // ("<defindex> <paint> <seed> <wear> [stickerId wear]..."), then a cs2inspects
            // share code — a single large numeric id resolved through their public API.
            if (GenCodeResolver.TryParseNumeric(command.ArgString, IsGenDefIndexKnown, out var numericItem))
            {
                ApplyGenItem(player, numericItem);
                return;
            }

            if (GenCodeResolver.TryExtractShareCode(command.ArgString, out var shareCode))
            {
                ResolveAndApplyShareCode(player, shareCode);
                return;
            }

            // Chat messages get truncated around 255 chars, so a long sticker-heavy code pasted
            // in chat arrives cut off and can't parse. Point the player at the console command.
            var key = command.CallingContext == CommandCallingContext.Chat && command.ArgString.Length >= 120
                ? "wp_gen_too_long"
                : "wp_gen_invalid";
            if (!string.IsNullOrEmpty(Localizer[key]))
                player.Print(Localizer[key]);
            return;
        }

        ApplyGenItem(player, item);
    }

    // Routes a decoded gen item to the knife / glove / weapon apply path.
    private void ApplyGenItem(CCSPlayerController player, InspectItemPreview item)
    {
        if (WeaponDefindex.TryGetValue(item.DefIndex, out var className))
        {
            if (className.StartsWith("weapon_knife") || className.StartsWith("weapon_bayonet"))
                ApplyGenKnife(player, item, className);
            else
                ApplyGenWeapon(player, item, className);
        }
        else if (TryFindGloveByDefIndex(item.DefIndex))
        {
            ApplyGenGloves(player, item);
        }
        else if (!string.IsNullOrEmpty(Localizer["wp_gen_unknown_item"]))
        {
            player.Print(Localizer["wp_gen_unknown_item"]);
        }
    }

    private static bool IsGenDefIndexKnown(int defIndex)
    {
        return WeaponDefindex.ContainsKey(defIndex) || TryFindGloveByDefIndex(defIndex);
    }

    // Share codes need an HTTP round-trip, so the lookup runs off-thread and marshals back via
    // Server.NextFrame before touching the player (threading rule: no entity access from tasks).
    // The slot+steamid pair revalidates the player after the await — the slot may have been
    // reused by someone else if the requester disconnected mid-lookup.
    private void ResolveAndApplyShareCode(CCSPlayerController player, string shareCode)
    {
        if (!string.IsNullOrEmpty(Localizer["wp_gen_resolving"]))
            player.Print(Localizer["wp_gen_resolving"]);

        var playerSlot = player.Slot;
        var steamId = player.SteamID;

        _ = Task.Run(async () =>
        {
            var linkText = await GenCodeResolver.ResolveShareCodeAsync(shareCode);

            Server.NextFrame(() =>
            {
                var p = Utilities.GetPlayerFromSlot(playerSlot);
                if (p == null || !Utility.IsPlayerValid(p) || p.SteamID != steamId)
                    return;

                if (linkText == null || InspectItemPreview.TryParse(linkText, out var resolved) != InspectParseResult.Ok)
                {
                    if (!string.IsNullOrEmpty(Localizer["wp_gen_api_failed"]))
                        p.Print(Localizer["wp_gen_api_failed"]);
                    return;
                }

                ApplyGenItem(p, resolved);
            });
        });
    }

    private static bool TryFindGloveByDefIndex(int defIndex)
    {
        return GlovesList.Any(g => int.TryParse(g["weapon_defindex"]?.ToString(), out var d) && d == defIndex);
    }

    // Builds the WeaponInfo a gen result maps onto. The sticker list is created slot-aligned
    // (5 entries, index i == sticker slot i) per the SetStickers contract; an inspect sticker
    // lands at its own Slot, and the proto's 3D model-space offsets are dropped — SetStickers
    // renders at the weapon's native per-slot anchors.
    private static WeaponInfo BuildGenWeaponInfo(InspectItemPreview item, bool allowStickers)
    {
        var nametag = item.CustomName ?? "";
        if (nametag.Length > 128)
            nametag = nametag[..128];

        var info = new WeaponInfo
        {
            // Inspect payloads are untrusted: varints cast to int can be negative or huge, floats can be
            // NaN / Infinity, and all of it would reach the native attribute setters and the database.
            Paint = Math.Max(item.PaintIndex, 0),
            Wear = GenFloat(item.PaintWear, 0.000001f, 1f, 0.000001f),
            Seed = Math.Clamp(item.PaintSeed, 0, 1000),
            Nametag = nametag,
            StatTrak = item.KillEaterValue >= 0,
            StatTrakCount = Math.Max(item.KillEaterValue, 0),
        };

        for (var i = 0; i < 5; i++)
            info.Stickers.Add(new StickerInfo());

        if (!allowStickers)
            return info;

        foreach (var sticker in item.Stickers)
        {
            if (sticker.Id == 0 || sticker.Slot is < 0 or > 4 || info.Stickers[sticker.Slot].Id != 0)
                continue;

            info.Stickers[sticker.Slot] = new StickerInfo
            {
                Id = sticker.Id,
                Schema = 0,
                OffsetX = 0,
                OffsetY = 0,
                Wear = GenFloat(sticker.Wear, 0f, 1f, 0f),
                Scale = sticker.Scale > 0f ? GenFloat(sticker.Scale, 0.1f, 10f, 1f) : 1f,
                Rotation = GenFloat(sticker.Rotation, -360f, 360f, 0f),
            };
        }

        var keychain = item.Keychains.FirstOrDefault(k => k.Id != 0);
        if (keychain != null)
        {
            info.KeyChain = new KeyChainInfo
            {
                Id = keychain.Id,
                OffsetX = GenFloat(keychain.OffsetX, -100f, 100f, 0f),
                OffsetY = GenFloat(keychain.OffsetY, -100f, 100f, 0f),
                OffsetZ = GenFloat(keychain.OffsetZ, -100f, 100f, 0f),
                Seed = keychain.Pattern,
                Rotation = GenFloat(keychain.Rotation, -360f, 360f, 0f),
                Sticker = keychain.StickerId,
                Highlight = keychain.Highlight,
            };
        }

        return info;
    }

    internal static float GenFloat(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private string GenDisplayName(InspectItemPreview item, string? className)
    {
        if (className != null && SkinsByWeaponName.TryGetValue(className, out var skins))
        {
            foreach (var skin in skins)
            {
                if (((int?)skin["paint"] ?? -1) == item.PaintIndex)
                    return skin["paint_name"]?.ToString() ?? className;
            }
        }

        var glove = GlovesList.FirstOrDefault(g =>
            int.TryParse(g["weapon_defindex"]?.ToString(), out var d) && d == item.DefIndex
            && int.TryParse(g["paint"]?.ToString(), out var p) && p == item.PaintIndex);
        if (glove?["paint_name"]?.ToString() is { Length: > 0 } gloveName)
            return gloveName;

        if (className != null && WeaponList.TryGetValue(className, out var displayName))
            return displayName;

        return $"item #{item.DefIndex}";
    }

    private void ApplyGenKnife(CCSPlayerController player, InspectItemPreview item, string className)
    {
        if (!Config.Additional.KnifeEnabled)
            return;

        var info = BuildGenWeaponInfo(item, allowStickers: false);

        var playerKnives = GPlayersKnife.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, string>());
        var playerWeapons = GPlayerWeaponsInfo.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
        var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

        foreach (var team in teamsToCheck)
        {
            playerKnives[team] = className;
            playerWeapons.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>())[item.DefIndex] = info;
        }

        var playerInfo = PlayerInfo.From(player);

        if (_gBCommandsAllowed && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
            RefreshWeapons(player);

        QueueDb(playerInfo, "knife", sync => sync.SyncKnifeToDatabase(playerInfo, className, teamsToCheck));
        QueueWeaponRowWrite(player, item.DefIndex, teamsToCheck);

        if (!string.IsNullOrEmpty(Localizer["wp_gen_applied"]))
            player.Print(Localizer["wp_gen_applied", GenDisplayName(item, className)]);
    }

    private void ApplyGenGloves(CCSPlayerController player, InspectItemPreview item)
    {
        if (!Config.Additional.GloveEnabled)
            return;

        if (item.PaintIndex == 0)
        {
            if (!string.IsNullOrEmpty(Localizer["wp_gen_invalid"]))
                player.Print(Localizer["wp_gen_invalid"]);
            return;
        }

        // Snapshot the player's default gloves before the first custom override, so a later
        // "None" pick in the glove menu can revert without respawn (same as the menu path).
        var pawn = player.PlayerPawn.Value;
        if (pawn != null && pawn.IsValid)
            CacheCurrentNativeGloveSnapshot(player, pawn);

        var info = BuildGenWeaponInfo(item, allowStickers: false);
        info.Nametag = "";
        info.StatTrak = false;
        info.StatTrakCount = 0;

        var playerGloves = GPlayersGlove.GetOrAdd(player.Slot, new ConcurrentDictionary<CsTeam, ushort>());
        var playerWeapons = GPlayerWeaponsInfo.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
        var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

        foreach (var team in teamsToCheck)
        {
            playerGloves[team] = (ushort)item.DefIndex;
            playerWeapons.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>())[item.DefIndex] = info;
        }

        var playerInfo = PlayerInfo.From(player);

        QueueDb(playerInfo, "glove", sync => sync.SyncGloveToDatabase(playerInfo, (ushort)item.DefIndex, teamsToCheck));
        QueueWeaponRowWrite(player, item.DefIndex, teamsToCheck);

        if (_gBCommandsAllowed && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
        {
            AddTimer(0.1f, () => GivePlayerGloves(player), TimerFlags.STOP_ON_MAPCHANGE);

            // Force gloves model refresh to prevent model overlap (same as the glove menu path).
            player.ExecuteClientCommand("lastinv");
            AddTimer(0.15f, () =>
            {
                if (player.IsValid && player.PawnIsAlive)
                    player.ExecuteClientCommand("lastinv");
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        if (!string.IsNullOrEmpty(Localizer["wp_gen_applied"]))
            player.Print(Localizer["wp_gen_applied", GenDisplayName(item, null)]);
    }

    private void ApplyGenWeapon(CCSPlayerController player, InspectItemPreview item, string className)
    {
        var info = BuildGenWeaponInfo(item, allowStickers: true);

        // A payload with nothing to apply (vanilla item) is treated as invalid input.
        var hasAnySticker = info.Stickers.Any(s => s.Id != 0);
        if (info.Paint == 0 && !hasAnySticker && info.KeyChain is not { Id: not 0 } && !info.StatTrak && string.IsNullOrEmpty(info.Nametag))
        {
            if (!string.IsNullOrEmpty(Localizer["wp_gen_invalid"]))
                player.Print(Localizer["wp_gen_invalid"]);
            return;
        }

        var playerWeapons = GPlayerWeaponsInfo.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>());
        var teamsToCheck = player.TeamNum < 2 ? new[] { CsTeam.Terrorist, CsTeam.CounterTerrorist } : [player.Team];

        foreach (var team in teamsToCheck)
            playerWeapons.GetOrAdd(team, _ => new ConcurrentDictionary<int, WeaponInfo>())[item.DefIndex] = info;

        // Clear any temporary wear override so the refresh uses the gen wear.
        if (_temporaryPlayerWeaponWear.TryGetValue(player.Slot, out var tempWear))
            tempWear.TryRemove(item.DefIndex, out _);

        var playerInfo = PlayerInfo.From(player);

        if (_gBCommandsAllowed && (LifeState_t)player.LifeState == LifeState_t.LIFE_ALIVE)
            RefreshSingleWeapon(player, item.DefIndex);

        QueueWeaponRowWrite(player, item.DefIndex, teamsToCheck);
        RememberPaint(player, item.DefIndex, teamsToCheck);

        if (!string.IsNullOrEmpty(Localizer["wp_gen_applied"]))
            player.Print(Localizer["wp_gen_applied", GenDisplayName(item, className)]);
    }
}
