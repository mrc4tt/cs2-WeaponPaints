using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace WeaponPaints;

public partial class WeaponPaints : BasePlugin, IPluginConfig<WeaponPaintsConfig>
{
    internal static WeaponPaints Instance { get; private set; } = new();

    public WeaponPaintsConfig Config { get; set; } = new();
    internal static WeaponPaintsSqlConfig SqlConfig { get; set; } = new();
    public override string ModuleAuthor => "Nereziel & daffyy (Forked by Miksen)";
    public override string ModuleDescription => "Skin, gloves, agents, knife and pet selector, standalone and web-based";
    public override string ModuleName => "WeaponPaints";
    public override string ModuleVersion => _moduleVersion;

    // Embedded by MSBuild from the repo-root VERSION file via <AssemblyMetadata>.
    private static readonly string _moduleVersion = typeof(WeaponPaints).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "ModuleVersion")?.Value ?? "unknown";

    public override void Load(bool hotReload)
    {
        Instance = this;

        // Before anything can queue a read: picks up writes the previous instance left running.
        _dbQueue ??= CreateDbQueue();

        if (hotReload)
        {
            OnMapStart(string.Empty);

            GPlayerWeaponsInfo.Clear();
            GPlayersKnife.Clear();
            GPlayersGlove.Clear();
            GPlayersNativeGlove.Clear();
            GPlayersAgent.Clear();
            GPlayersPin.Clear();
            GPlayersNativePin.Clear();
            GPlayersMusic.Clear();
            GPlayersNativeMusic.Clear();
            GPlayersMusicOff.Clear();
            GPlayersPet.Clear();
            PetSpawnQueue.Clear();
            GPlayersPendingSeedWearInput.Clear();
            GPlayersPaintMemory.Clear();
            OriginalPawnModel.Clear();
            OriginalPawnCharacter.Clear();
            _temporaryPlayerWeaponWear.Clear();
            _stickerWearAssignments.Clear();
            _stickerWearOwners.Clear();
            _stickerCommandFilters.Clear();
            _playerWeaponImage.Clear();
            CommandsCooldown.Clear();
            LastCommandTime.Clear();
            RefreshCommandCooldown.Clear();
            PlayersBySteamId.Clear();
            SlotOwners.Clear();
            _weaponDataReady.Clear();
            _lastWeaponRefresh.Clear();

            // Defer player enumeration — entity system may not be initialized yet during Load()
            Server.NextWorldUpdate(() =>
            {
                try
                {
                    foreach (
                        var player in Enumerable
                            .OfType<CCSPlayerController>(Utilities.GetPlayers().TakeWhile(_ => WeaponSync != null))
                            .Where(player => player.IsValid && player is { IsBot: false, Connected: PlayerConnectedState.Connected })
                    )
                    {
                        var playerInfo = ClaimSlot(player);

                        _ = Task.Run(async () =>
                        {
                            if (WeaponSync != null)
                                await QueueGetPlayerData(playerInfo);
                            MarkWeaponDataReady(playerInfo);
                        });

                        PlayersBySteamId[player.SteamID] = player;
                    }

                    RestoreAgentDefaultsAfterHotReload();
                }
                catch (Exception ex)
                {
                    Logger.LogError($"[HotReload] Error enumerating players: {ex.Message}");
                }
            });
        }

        // Small catalogs that the menu builder (OnAllPluginsLoaded, which runs immediately after
        // Load) iterates at build time — parse these synchronously so the menus are populated.
        // CatalogPath prefers data/cache (the online-merged catalog, see Catalog.cs) when it is newer.
        Utility.LoadGlovesFromFile(CatalogPath("gloves"), Logger);
        Utility.LoadAgentsFromFile(CatalogPath("agents"), Logger);
        Utility.LoadMusicFromFile(CatalogPath("music"), Logger);
        Utility.LoadPinsFromFile(CatalogPath("collectibles"), Logger);

        // Big catalogs (skins ~0.6MB, stickers ~2.1MB = ~93% of catalog bytes) are only read
        // on demand — gun-skin apply, the !skins menu (built lazily per-invoke), and !sticker —
        // never during menu build. Parsing them on the main thread freezes the current sim tick
        // (~200ms "UNEXPECTED LONG FRAME") on a live `css_plugins reload`. Parse off-thread; the
        // readers all tolerate the brief empty window (guns apply on next spawn once ready).
        var skinsPath = CatalogPath("skins");
        var stickersPath = CatalogPath("stickers");
        var keychainsPath = CatalogPath("keychains");
        _localCatalogTask = Task.Run(() =>
        {
            Utility.LoadSkinsFromFile(skinsPath, Logger);
            Utility.LoadStickersFromFile(stickersPath, Logger);
            Utility.LoadKeychainsFromFile(keychainsPath, Logger);
        });

        // Network fetch + merge run on the thread pool after the bundled files are in.
        if (Config.CatalogApiEnabled || Config.CatalogGameFilesEnabled)
            StartCatalogRefresh(null);

        RegisterListeners();
        StartStatTrakFlushTimer();
        StartMusicPinDriftTimer();

        if (Config.WebRefreshEnabled)
        {
            var interval = Math.Max(1f, Config.WebRefreshIntervalSeconds);
            AddTimer(interval, PollWebRefresh, CounterStrikeSharp.API.Modules.Timers.TimerFlags.REPEAT);
        }
    }

    // Guards against overlapping polls when a DB hiccup makes one run longer than the interval.
    private int _webRefreshPollBusy;

    // Polls wp_player_refresh (written by the website on loadout changes). For online players:
    // reload their wp_player_* rows into the cache and re-apply, then delete the processed row
    // stamp-matched, and note the reload in wp_player_refresh_applied (the website's "updated in
    // game"). Offline players' rows are deleted outright — the connect flow reads fresh from the
    // database anyway.
    private void PollWebRefresh()
    {
        if (WeaponSync == null || Database == null)
            return;
        if (Interlocked.CompareExchange(ref _webRefreshPollBusy, 1, 0) != 0)
            return;

        // Snapshot online players here on the main thread — PlayerInfo.From must not run off it.
        var online = new Dictionary<string, PlayerInfo>();
        foreach (var player in Utilities.GetPlayers())
        {
            if (player is { IsValid: true, IsBot: false, IsHLTV: false, Connected: PlayerConnectedState.Connected })
                online[player.SteamID.ToString()] = ClaimSlot(player);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var rows = await WeaponSync.GetWebRefreshRows();
                foreach (var row in rows)
                {
                    if (online.TryGetValue(row.SteamId, out var playerInfo))
                    {
                        await QueueGetPlayerData(playerInfo);
                        MarkWeaponDataReady(playerInfo);
                        await WeaponSync.DeleteWebRefreshRow(row.SteamId, row.Stamp);

                        // Only a reload that reached this player's cache counts: not one that failed,
                        // and not one for a player who left while it ran.
                        if (SlotOwnedBy(playerInfo) && !WeaponSynchronization.LoadFailed(playerInfo.SteamId))
                            await WeaponSync.MarkWebRefreshApplied(row.SteamId);

                        Server.NextFrame(() =>
                        {
                            if (!ulong.TryParse(row.SteamId, out var steamId64))
                                return;
                            if (!PlayersBySteamId.TryGetValue(steamId64, out var player) || !player.IsValid)
                                return;

                            ApplyRefreshedCosmetics(player);
                        });
                    }
                    else
                    {
                        await WeaponSync.DeleteWebRefreshRow(row.SteamId, null);
                    }
                }
            }
            catch (Exception ex)
            {
                // Connect failures are already reported (throttled) by Database.GetConnectionAsync.
                if (!Database.IsReportedConnectFailure(ex))
                    Logger.LogWarning("Web refresh poll failed: {Message}", ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _webRefreshPollBusy, 0);
            }
        });
    }

    public void OnConfigParsed(WeaponPaintsConfig config)
    {
        MigrateConfigFile(config);
        Config = config;

        // Preferred source of truth: DB credentials on the main WeaponPaints.json
        // (Config.Database*). Fall back to the legacy split-file layout
        // (weaponpaintssql.json / WeaponPaintsSQL.json) only if the main config
        // has empty DB fields, so older deployments keep working.
        if (config.DatabaseHost.Length > 0 && config.DatabaseName.Length > 0 && config.DatabaseUser.Length > 0)
        {
            SqlConfig = new WeaponPaintsSqlConfig
            {
                DatabaseHost = config.DatabaseHost,
                DatabasePort = config.DatabasePort,
                DatabaseUser = config.DatabaseUser,
                DatabasePassword = config.DatabasePassword,
                DatabaseName = config.DatabaseName,
            };
            Logger.LogInformation("Using SQL config: WeaponPaints.json");
        }
        else
        {
            var cssharpDir = Path.GetDirectoryName(Path.GetDirectoryName(ModuleDirectory))!;
            var sqlConfigDir = Path.Combine(cssharpDir, "configs", "plugins", "WeaponPaints");

            var candidateNames = new[] { "weaponpaintssql.json", "WeaponPaintsSQL.json" };
            var existingCandidates = new List<(string Path, WeaponPaintsSqlConfig? Cfg, bool Filled)>();

            foreach (var name in candidateNames)
            {
                var path = Path.Combine(sqlConfigDir, name);
                if (!File.Exists(path))
                    continue;

                WeaponPaintsSqlConfig? parsed = null;
                try
                {
                    // Hand-edited file: tolerate comments and trailing commas, the most common typos.
                    parsed = JsonSerializer.Deserialize<WeaponPaintsSqlConfig>(File.ReadAllText(path),
                        new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                }
                catch (Exception ex)
                {
                    // Without this an unparsable file is indistinguishable from an empty one and the
                    // plugin unloads with only the generic "setup Database credentials" error.
                    Logger.LogWarning("Could not parse SQL config {Path}, ignoring it: {Message}", path, ex.Message);
                }

                var filled = parsed is not null && parsed.DatabaseHost.Length > 0 && parsed.DatabaseName.Length > 0 && parsed.DatabaseUser.Length > 0;

                existingCandidates.Add((path, parsed, filled));
            }

            var chosen = existingCandidates.FirstOrDefault(c => c.Filled);

            if (chosen.Path is not null)
            {
                SqlConfig = chosen.Cfg!;
                Logger.LogInformation($"Using SQL config: {Path.GetFileName(chosen.Path)}");
            }
            else
            {
                Logger.LogError("You need to setup Database credentials (DatabaseHost/Port/User/Password/Name) in WeaponPaints.json!");
                Unload(false);
                return;
            }
        }

        var gamedataPath = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ModuleDirectory))!, "gamedata", "weaponpaints.json");
        try
        {
            if (Utility.RemoveStalePluginFolderGamedata(ModuleDirectory, gamedataPath) is { } stale)
                Logger.LogInformation("Removed the stale gamedata copy {Stale}; {GamedataPath} is the one in use", stale, gamedataPath);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Could not remove the stale gamedata copy in the plugin folder: {Error}", ex.Message);
        }
        if (!File.Exists(gamedataPath))
        {
            Logger.LogError("You need to upload \"weaponpaints.json\" to the gamedata directory: {GamedataPath}", gamedataPath);
            Unload(false);
            return;
        }

        try
        {
            using var gamedata = JsonDocument.Parse(File.ReadAllText(gamedataPath));
            var fileKeys = gamedata.RootElement.EnumerateObject().Select(p => p.Name).ToList();
            var fileKeyFor = new Dictionary<string, string>();
            var missingKeys = new List<string>();
            foreach (var key in RequiredGamedataKeys)
            {
                if (ResolveGamedataKey(key, fileKeys) is { } fileKey)
                    fileKeyFor[key] = fileKey;
                else
                    missingKeys.Add(key);
            }

            if (missingKeys.Count > 0)
            {
                Logger.LogError(
                    "gamedata/weaponpaints.json is outdated — missing key(s): {MissingKeys}. Re-upload the weaponpaints.json bundled with this release to {GamedataPath}",
                    string.Join(", ", missingKeys), gamedataPath);
                Unload(false);
                return;
            }

            InitGamedataSignatures(fileKeyFor);

            // CounterStrikeSharp's own gamedata must resolve too. A missing or stale entry used to
            // surface only mid-game as "Failed to find signature for 'CEntityInstance_AcceptInput'"
            // from every skin apply - knives and skins silently not changing. Say it once, here.
            // Each FindSignature is a full linear scan of libserver (tens of ms on the game thread), so
            // a signature that matched once is remembered for the life of the process: a hot reload
            // (same binary) then skips the scans. A changed gamedata signature is a new key, scanned again.
            var verified = AppDomain.CurrentDomain.GetData(VerifiedCoreSignaturesKey) as HashSet<string> ?? [];
            var brokenCoreKeys = new List<string>();
            foreach (var key in RequiredCoreGamedataKeys)
            {
                try
                {
                    var signature = GameData.GetSignature(key);
                    if (verified.Contains(signature))
                        continue;
                    if (NativeAPI.FindSignature(Addresses.ServerPath, signature) == IntPtr.Zero)
                        brokenCoreKeys.Add($"{key} (signature does not match this CS2 build)");
                    else
                        verified.Add(signature);
                }
                catch (Exception)
                {
                    brokenCoreKeys.Add($"{key} (missing)");
                }
            }

            AppDomain.CurrentDomain.SetData(VerifiedCoreSignaturesKey, verified);

            if (brokenCoreKeys.Count > 0)
            {
                Logger.LogError(
                    "CounterStrikeSharp's gamedata.json (addons/counterstrikesharp/gamedata/gamedata.json) is outdated or incomplete: {Keys}. WeaponPaints needs these for knives, skins and gloves - update CounterStrikeSharp, or its gamedata.json, for this CS2 build.",
                    string.Join(", ", brokenCoreKeys));
                Unload(false);
                return;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to load gamedata signatures from {GamedataPath}", gamedataPath);
            Unload(false);
            return;
        }

        if (config.Additional.VipCommands.Count > 0 && string.IsNullOrWhiteSpace(config.Additional.VipPermission))
            Logger.LogWarning("VipCommands is set but VipPermission is empty - the listed commands are open to everyone");

        var sslMode = Utility.ParseSslMode(config.DatabaseSslMode, out var sslModeValid);
        if (!sslModeValid)
            Logger.LogWarning("Unknown DatabaseSslMode \"{Value}\" (None/Preferred/Required/VerifyCA/VerifyFull) - using Preferred", config.DatabaseSslMode);

        var builder = new MySqlConnectionStringBuilder
        {
            Server = SqlConfig.DatabaseHost,
            UserID = SqlConfig.DatabaseUser,
            Password = SqlConfig.DatabasePassword,
            Database = SqlConfig.DatabaseName,
            Port = (uint)SqlConfig.DatabasePort,
            Pooling = true,
            MaximumPoolSize = (uint)Math.Max(4, config.DatabaseMaxPoolSize),
            SslMode = sslMode,
            // Only where the connection may be unencrypted (None, or Preferred against a server without
            // TLS), which is where caching_sha2_password needs the server's RSA key. With Required and
            // up the password travels inside TLS, and fetching a key would only give a man in the
            // middle something to substitute.
            AllowPublicKeyRetrieval = sslMode < MySqlSslMode.Required,
        };

        Database = new Database(builder.ConnectionString);
        WeaponSync = new WeaponSynchronization(Database, Config);

        // Off-thread, never throws. A DB that is down at boot gets its tables when it comes back.
        Database.ConnectionRestored += () => _ = Utility.CheckDatabaseTables();
        _ = Utility.CheckDatabaseTables();
        _localizer = Localizer;

        Utility.Config = config;
    }

    // CSSharp's ConfigManager never rewrites an existing config file: new fields only exist in
    // memory (at their defaults) and never reach the operator's WeaponPaints.json. When the file's
    // ConfigVersion is behind the class, add the missing keys (class defaults, recursing into
    // objects present on both sides) and bump ConfigVersion. Existing values, arrays and unknown
    // keys are never touched (except WeaponPaintsConfig.ObsoleteKeys, removed features), so nothing
    // an operator set (DB credentials included) changes.
    // No backup copy is kept (the file holds DB credentials); temp file + move, so any failure
    // leaves the original untouched.
    // Older builds wrote a "// Migrated by WeaponPaints ..." line on top of the config. Drop those
    // lines once; the file is left alone when there are none.
    private void StripMigrationComments(string path)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            var kept = lines.Where(l => !l.TrimStart().StartsWith("// Migrated by WeaponPaints", StringComparison.Ordinal)).ToArray();
            if (kept.Length == lines.Length)
                return;

            var temp = path + ".tmp";
            File.WriteAllLines(temp, kept);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Could not remove migration comments from {Path}: {Message}", path, ex.Message);
        }
    }

    private void MigrateConfigFile(WeaponPaintsConfig config)
    {
        var currentVersion = new WeaponPaintsConfig().Version;
        var cssharpDir = Path.GetDirectoryName(Path.GetDirectoryName(ModuleDirectory))!;
        var path = Path.Combine(cssharpDir, "configs", "plugins", "WeaponPaints", "WeaponPaints.json");
        if (!File.Exists(path))
            return;

        if (config.Version >= currentVersion)
        {
            StripMigrationComments(path);
            return;
        }

        try
        {
            var text = File.ReadAllText(path);
            var header = text.Split('\n').TakeWhile(l => l.TrimStart().StartsWith("//")).Select(l => l.TrimEnd('\r'))
                .Where(l => !l.TrimStart().StartsWith("// Migrated by WeaponPaints", StringComparison.Ordinal)).ToList();

            if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonObject file)
                return;
            if (JsonSerializer.SerializeToNode(new WeaponPaintsConfig()) is not JsonObject defaults)
                return;

            AddMissingConfigKeys(file, defaults);
            foreach (var key in WeaponPaintsConfig.ObsoleteKeys)
            {
                file.Remove(key);
                (file["Additional"] as JsonObject)?.Remove(key);
            }
            file["ConfigVersion"] = currentVersion;

            var json = file.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

            var temp = path + ".tmp";
            File.WriteAllText(temp, header.Count > 0 ? string.Join("\n", header) + "\n" + json : json);
            File.Move(temp, path, overwrite: true);

            Logger.LogInformation("Migrated {Path} from config version {Old} to {New} (new options added with their defaults)", path, config.Version, currentVersion);
            config.Version = currentVersion;
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Could not migrate {Path}, leaving it unchanged: {Message}", path, ex.Message);
        }
    }

    internal static void AddMissingConfigKeys(JsonObject target, JsonObject defaults)
    {
        foreach (var (key, value) in defaults)
        {
            if (!target.TryGetPropertyValue(key, out var existing))
                target[key] = value?.DeepClone();
            else if (existing is JsonObject existingObject && value is JsonObject defaultObject)
                AddMissingConfigKeys(existingObject, defaultObject);
        }
    }

    // Unhook native function hooks before plugin unloads / hot-reloads. CSSharp tracks
    // RegisterListener / RegisterEventHandler subscriptions and removes them automatically on
    // unload, but VirtualFunctions.*.Hook(...) is registered against a process-wide static
    // function pointer — without an explicit Unhook, every hot-reload stacks another hook
    // and OnGiveNamedItemPost fires N times per weapon-give, leaking closures.
    // The default (map/team) agent model + character captured at spawn cannot be re-read after a
    // hot reload: the pawn may already wear a plugin agent. Hand them to the next instance through
    // AppDomain data, keyed by SteamID and built from BCL types only (plugin types belong to the
    // old load context and would not cast in the new one).
    private const string AgentDefaultsKey = "WeaponPaints.AgentDefaults";
    private const string PluginAppliedAgentKey = "WeaponPaints.PluginAppliedAgent";

    private void HandOffAgentDefaultsForHotReload()
    {
        try
        {
            var handoff = new Dictionary<ulong, (string Model, ushort CharDef, ushort CtrlCharDef, string VoPrefix, bool Female, bool HasCharacter)>();
            foreach (var player in Utilities.GetPlayers())
            {
                if (!player.IsValid || player.IsBot || !OriginalPawnModel.TryGetValue(player.Slot, out var model))
                    continue;
                var hasCharacter = OriginalPawnCharacter.TryGetValue(player.Slot, out var character);
                handoff[player.SteamID] = (model, character.CharacterDefIndex, character.PawnCharacterDefIndex,
                    character.VoPrefix ?? "", character.FemaleVoice, hasCharacter);
            }
            AppDomain.CurrentDomain.SetData(AgentDefaultsKey, handoff);

            // Which agent the plugin put on each pawn: the pawn keeps it after the reload, and the
            // next spawn capture must not mistake it for the default.
            var applied = new Dictionary<ulong, string>();
            foreach (var player in Utilities.GetPlayers())
            {
                if (player.IsValid && !player.IsBot && PluginAppliedAgent.TryGetValue(player.Slot, out var entry))
                    applied[player.SteamID] = entry;
            }
            AppDomain.CurrentDomain.SetData(PluginAppliedAgentKey, applied);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Agent default hand-off failed: {Message}", ex.Message);
        }
    }

    private void RestoreAgentDefaultsAfterHotReload()
    {
        if (AppDomain.CurrentDomain.GetData(PluginAppliedAgentKey) is Dictionary<ulong, string> applied)
        {
            foreach (var player in Utilities.GetPlayers())
            {
                if (player.IsValid && !player.IsBot && applied.TryGetValue(player.SteamID, out var model))
                    PluginAppliedAgent[player.Slot] = model;
            }
        }
        AppDomain.CurrentDomain.SetData(PluginAppliedAgentKey, null);

        var handoff = AppDomain.CurrentDomain.GetData(AgentDefaultsKey)
            as Dictionary<ulong, (string Model, ushort CharDef, ushort CtrlCharDef, string VoPrefix, bool Female, bool HasCharacter)>;
        AppDomain.CurrentDomain.SetData(AgentDefaultsKey, null);
        if (handoff == null)
            return;

        foreach (var player in Utilities.GetPlayers())
        {
            if (!player.IsValid || player.IsBot || !handoff.TryGetValue(player.SteamID, out var entry))
                continue;
            OriginalPawnModel[player.Slot] = entry.Model;
            if (entry.HasCharacter)
                OriginalPawnCharacter[player.Slot] = new AgentCharacter(entry.CharDef, entry.CtrlCharDef, entry.VoPrefix, entry.Female);
        }
    }

    public override void Unload(bool hotReload)
    {
        ClearPickupRefreshTimers();
        ClearWeaponRefreshTimers();

        // StatTrak deltas + queued writes: handed to the next instance on a hot reload, waited for
        // (bounded) on unload/shutdown.
        FlushWritesOnUnload(hotReload);

        if (hotReload)
            HandOffAgentDefaultsForHotReload();

        // The chickens are world entities this plugin spawned: remove them so a reload does not leave
        // orphaned, ownerless pets behind. On a server shutdown the map ends first and OnMapEndPets
        // has already emptied the list, so this touches nothing.
        RemoveAllPets();

        try
        {
            VirtualFunctions.GiveNamedItemFunc.Unhook(OnGiveNamedItemPost, HookMode.Post);
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Unhook GiveNamedItemFunc failed: {Message}", ex.Message);
        }

        base.Unload(hotReload);
    }

    public override void OnAllPluginsLoaded(bool hotReload)
    {
        try
        {
            if (Config.Additional.KnifeEnabled)
                SetupKnifeMenu();
            if (Config.Additional.SkinEnabled)
                SetupSkinsMenu();
            if (Config.Additional.GloveEnabled)
                SetupGlovesMenu();
            if (Config.Additional.AgentEnabled)
                SetupAgentsMenu();
            if (Config.Additional.MusicEnabled)
                SetupMusicMenu();
            if (Config.Additional.PinsEnabled)
                SetupPinsMenu();
            if (Config.Additional.PetsEnabled)
                SetupPetsMenu();

            RegisterCommands();
        }
        catch (Exception)
        {
            Logger.LogError("Error while loading required plugins");
            throw;
        }
    }
}
