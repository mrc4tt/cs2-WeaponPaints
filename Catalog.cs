using System.Net;
using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WeaponPaints;

// Online item catalog (ByMykel/CSGO-API, Config.SkinApiURL), followed by the server's own game
// files (GameCatalog.cs, Config.CatalogGameFilesEnabled), which fill what the API did not give.
//
// The bundled data/*.json files stay the source of truth and the offline fallback. In the
// background the API's files for Config.SkinsLanguage are downloaded and merged in ADDITIVELY:
// entries the bundled files don't have yet are appended (new skins, stickers, charms, agents, music
// kits, pins), and every skin gets its float range, every sticker its tournament / kind / effect /
// capsule for the sticker browser. Nothing is removed or renamed. The merged result is written to
// data/cache/, which Load prefers over a bundled file that is older than it, so new items survive a
// restart even with the API down.
//
// Threading: download + parse + merge + index build + cache write all run on the thread pool; the
// game thread only swaps references (Install*). Gloves / agents / music / pins menus are built once
// at load, so their new entries show up in the menus from the next plugin load (their lookups are
// swapped immediately).
public partial class WeaponPaints
{
    private static readonly HttpClient CatalogHttp = CreateCatalogHttp();

    private static HttpClient CreateCatalogHttp()
    {
        var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WeaponPaints");
        return http;
    }

    private int _catalogRefreshBusy;

    // Completes once the bundled skins/stickers/charms are parsed (they load off-thread in Load).
    private Task _localCatalogTask = Task.CompletedTask;

    // The catalog file to read for `name`: the merged cache when it is at least as new as the
    // bundled file (a plugin update ships newer bundled files, which then win until the next merge).
    // Every file WriteCache produces.
    private static readonly string[] CatalogNames = ["skins", "gloves", "stickers", "keychains", "agents", "music", "collectibles"];

    internal string CatalogPath(string name)
    {
        var bundled = Path.Combine(ModuleDirectory, "data", $"{name}_{Config.SkinsLanguage}.json");
        var cached = Path.Combine(ModuleDirectory, "data", "cache", $"{name}_{Config.SkinsLanguage}.json");
        try
        {
            if (File.Exists(cached) && (!File.Exists(bundled) || File.GetLastWriteTimeUtc(cached) >= File.GetLastWriteTimeUtc(bundled)))
                return cached;
        }
        catch (Exception ex)
        {
            Logger.LogWarning("Could not check the catalog cache for {Name}: {Message}", name, ex.Message);
        }
        return bundled;
    }

    private void RegisterCatalogCommands()
    {
        AddCommand("css_wp_reloadcatalog", "Re-download / reload the item catalog", (player, command) =>
        {
            if (player != null && !AdminManager.PlayerHasPermissions(player, Config.CatalogReloadPermission))
            {
                command.ReplyToCommand("[WeaponPaints] No permission.");
                return;
            }
            StartCatalogRefresh(command);
        });

        if (Config.CatalogApiEnabled && Config.CatalogApiRefreshHours > 0)
            AddTimer(Config.CatalogApiRefreshHours * 3600f, () => StartCatalogRefresh(null), TimerFlags.REPEAT);
    }

    // Game thread. `command` (optional) gets the result reply.
    private void StartCatalogRefresh(CommandInfo? command)
    {
        var apiUrl = Config.SkinApiURL ?? "";
        var online = Config.CatalogApiEnabled && !string.IsNullOrWhiteSpace(apiUrl);
        var baseUrl = apiUrl.TrimEnd('/');
        var language = string.IsNullOrWhiteSpace(Config.SkinsLanguage) ? "en" : Config.SkinsLanguage;
        var timeout = TimeSpan.FromSeconds(Math.Max(10, Config.CatalogApiTimeoutSeconds));
        var cacheDir = Path.Combine(ModuleDirectory, "data", "cache");
        var cacheActive = CatalogNames.All(n => CatalogPath(n).StartsWith(cacheDir, StringComparison.Ordinal));
        var localTask = _localCatalogTask;
        var knownWeapons = new HashSet<int>(WeaponDefindex.Keys);
        // Game files: the pak path is read here (Server.GameDirectory is a native call), the pak itself
        // on the worker. A manual reload always reads it; otherwise only when it changed since the
        // cached merge, because parsing items_game.txt allocates tens of MB.
        var pakPath = Config.CatalogGameFilesEnabled ? Path.Combine(Server.GameDirectory, "csgo", "pak01_dir.vpk") : null;
        var gameStampPath = Path.Combine(cacheDir, $"gamefiles_{language}.txt");
        var forceGameFiles = command != null;
        var weaponClasses = new Dictionary<int, string>(WeaponDefindex);
        var weaponNames = new Dictionary<string, string>(WeaponList);
        var installedFloatRange = SkinFloatRange;
        var replyTo = command?.CallingPlayer is { IsValid: true } p ? p.Slot : -1;
        var replySteam = command?.CallingPlayer?.SteamID ?? 0;
        var fromConsole = command != null && command.CallingPlayer == null;

        void Reply(string message)
        {
            Server.NextFrame(() =>
            {
                if (fromConsole)
                    Server.PrintToConsole("[WeaponPaints] " + message);
                else if (replyTo >= 0 && Utilities.GetPlayerFromSlot(replyTo) is { IsValid: true } target && target.SteamID == replySteam)
                    target.PrintToConsole("[WeaponPaints] " + message);
            });
        }

        if (Interlocked.CompareExchange(ref _catalogRefreshBusy, 1, 0) != 0)
        {
            command?.ReplyToCommand("[WeaponPaints] A catalog reload is already running.");
            return;
        }

        if (command != null)
            command.ReplyToCommand(online ? "[WeaponPaints] Downloading the item catalog..." : "[WeaponPaints] Reloading the bundled item catalog...");

        _ = Task.Run(async () =>
        {
            try
            {
                await localTask.ConfigureAwait(false);

                // Game-file step, shared by both paths below. Returns null when it is off, the pak is
                // unchanged since the cached merge, or it had nothing to add.
                string? gameStamp = null;
                GameCatalog.Outcome? MergeGameFiles(CatalogMerge.Lists lists, IReadOnlyDictionary<(int, int), (float Min, float Max)> floatRange)
                {
                    if (pakPath == null)
                        return null;
                    try
                    {
                        gameStamp = GameCatalog.PakStamp(pakPath);
                        if (gameStamp == null)
                        {
                            Logger.LogWarning("Item catalog: game files not found at {Path}", pakPath);
                            return null;
                        }
                        if (!forceGameFiles && cacheActive && File.Exists(gameStampPath) && File.ReadAllText(gameStampPath).Trim() == gameStamp)
                            return null;

                        var outcome = GameCatalog.ReadAndMerge(pakPath, language, weaponClasses, weaponNames, lists, floatRange);
                        return outcome.Changed ? outcome : null;
                    }
                    catch (Exception ex)
                    {
                        // The other sources still stand; a pak that cannot be read is retried next time.
                        gameStamp = null;
                        Logger.LogWarning("Item catalog: could not read the game files ({Path}): {Message}", pakPath, ex.Message);
                        return null;
                    }
                }

                // After the cache files, so the stamp never describes a cache that failed to write.
                void WriteGameStamp()
                {
                    if (gameStamp == null)
                        return;
                    try
                    {
                        Directory.CreateDirectory(cacheDir);
                        File.WriteAllText(gameStampPath, gameStamp);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning("Could not write {Path}: {Message}", gameStampPath, ex.Message);
                    }
                }

                static string GameSummary(GameCatalog.Outcome game) =>
                    $"from the game files: +{game.Added.Skins} skins, +{game.Added.Gloves} gloves, +{game.Added.Stickers} stickers, +{game.Added.Keychains} charms, +{game.Added.Agents} agents, +{game.Added.Music} music kits, {game.FloatRangesAdded} float ranges";

                if (!online)
                {
                    // The command re-reads the files (its purpose with the API off); the automatic run
                    // at load has just parsed them, so it starts from the installed lists.
                    var reread = forceGameFiles;
                    var offline = new CatalogMerge.Lists(
                        reread ? Utility.ReadCatalogFile(CatalogPath("skins")) : SkinsList, GlovesList,
                        reread ? Utility.ReadCatalogFile(CatalogPath("stickers")) : StickersList,
                        reread ? Utility.ReadCatalogFile(CatalogPath("keychains")) : KeychainsList,
                        AgentsList, MusicList, PinsList);
                    var game = MergeGameFiles(offline, installedFloatRange);
                    if (game == null && !reread)
                    {
                        WriteGameStamp();
                        return;
                    }
                    var lists = game?.Lists ?? offline;

                    var skins = Utility.BuildSkins(lists.Skins);
                    var stickers = Utility.BuildStickers(lists.Stickers);
                    var charms = Utility.BuildKeychains(lists.Keychains);
                    var gloves = game != null ? Utility.BuildGloves(lists.Gloves) : null;
                    var agents = game != null ? Utility.BuildAgents(lists.Agents) : null;
                    Server.NextFrame(() =>
                    {
                        Utility.InstallSkins(skins);
                        Utility.InstallStickers(stickers);
                        Utility.InstallKeychains(charms);
                        if (game == null)
                            return;
                        SkinFloatRange = game.FloatRange;
                        Utility.InstallGloves(gloves!);
                        Utility.InstallAgents(agents!);
                        MusicList = lists.Music;
                    });

                    if (game != null)
                    {
                        try
                        {
                            CatalogMerge.WriteCache(cacheDir, language, lists);
                        }
                        catch (Exception ex)
                        {
                            gameStamp = null;
                            Logger.LogWarning("Could not write the catalog cache to {Dir}: {Message}", cacheDir, ex.Message);
                        }
                    }
                    WriteGameStamp();

                    var offlineSummary = $"Catalog reloaded from files: {skins.List.Count} skins, {stickers.List.Count} stickers, {charms.List.Count} charms"
                                         + (game != null ? "; " + GameSummary(game) + "." : ".");
                    if (game != null)
                        Logger.LogInformation(offlineSummary);
                    Reply(offlineSummary);
                    return;
                }

                // Snapshot the installed lists (reference reads; installed lists are never mutated).
                var current = new CatalogMerge.Lists(SkinsList, GlovesList, StickersList, KeychainsList, AgentsList, MusicList, PinsList);
                // Conditional requests only when every installed list came from the cache those
                // validators describe; a newer bundled file (plugin update) must be merged again.
                var validators = cacheActive ? CatalogMerge.ReadValidators(cacheDir, language) : null;
                CatalogMerge.Result? merged = null;
                string? apiError = null;
                try
                {
                    merged = await CatalogMerge.FetchAndMergeAsync(CatalogHttp, baseUrl, language, timeout, current, knownWeapons, validators).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // The game files do not need the API: carry on with them.
                    apiError = ex.Message;
                    Logger.LogWarning("Online item catalog failed, keeping the installed data: {Message}", ex.Message);
                }

                // The API first, so its names and images win; the game files fill what is still missing.
                var gameMerge = MergeGameFiles(merged?.Lists ?? current, merged?.FloatRange ?? installedFloatRange);
                if (merged == null && gameMerge == null)
                {
                    WriteGameStamp();
                    var unchanged = apiError != null
                        ? "Catalog reload failed: " + apiError
                        : "Item catalog: online API unchanged since the cached merge, nothing to do.";
                    if (apiError == null)
                        Logger.LogInformation(unchanged);
                    Reply(unchanged);
                    return;
                }

                var finalLists = gameMerge?.Lists ?? merged!.Lists;
                var floatRange = gameMerge?.FloatRange ?? merged!.FloatRange;
                var skinsCatalog = Utility.BuildSkins(finalLists.Skins);
                var stickersCatalog = Utility.BuildStickers(finalLists.Stickers);
                var charmsCatalog = Utility.BuildKeychains(finalLists.Keychains);
                var glovesCatalog = Utility.BuildGloves(finalLists.Gloves);
                var agentsCatalog = Utility.BuildAgents(finalLists.Agents);

                Server.NextFrame(() =>
                {
                    Utility.InstallSkins(skinsCatalog);
                    SkinFloatRange = floatRange;
                    Utility.InstallStickers(stickersCatalog);
                    Utility.InstallKeychains(charmsCatalog);
                    Utility.InstallGloves(glovesCatalog);
                    Utility.InstallAgents(agentsCatalog);
                    MusicList = finalLists.Music;
                    PinsList = finalLists.Pins;
                });

                try
                {
                    CatalogMerge.WriteCache(cacheDir, language, finalLists);
                    if (merged != null)
                        CatalogMerge.WriteValidators(cacheDir, language, merged.Validators);
                }
                catch (Exception ex)
                {
                    // Installed in memory already; only the restart cache is missing.
                    gameStamp = null;
                    Logger.LogWarning("Could not write the catalog cache to {Dir}: {Message}", cacheDir, ex.Message);
                }
                WriteGameStamp();

                var parts = new List<string>();
                if (merged != null)
                    parts.Add($"from the online API: +{merged.Added.Skins} skins, +{merged.Added.Gloves} gloves, +{merged.Added.Stickers} stickers, +{merged.Added.Keychains} charms, +{merged.Added.Agents} agents, +{merged.Added.Music} music kits, +{merged.Added.Pins} pins");
                else if (apiError != null)
                    parts.Add("online API failed (" + apiError + ")");
                if (gameMerge != null)
                    parts.Add(GameSummary(gameMerge));
                var summary = "Item catalog merged " + string.Join("; ", parts) + ".";
                Logger.LogInformation(summary);
                Reply(summary);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("Online item catalog failed, keeping the bundled data: {Message}", ex.Message);
                Reply("Catalog reload failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _catalogRefreshBusy, 0);
            }
        });
    }
}

internal static class CatalogMerge
{
    internal sealed record Lists(
        List<JObject> Skins,
        List<JObject> Gloves,
        List<JObject> Stickers,
        List<JObject> Keychains,
        List<JObject> Agents,
        List<JObject> Music,
        List<JObject> Pins);

    internal sealed record Counts(int Skins, int Gloves, int Stickers, int Keychains, int Agents, int Music, int Pins);

    internal sealed record Result(Lists Lists, Counts Added, Dictionary<(int, int), (float Min, float Max)> FloatRange,
        Dictionary<string, string> Validators);

    // Collectible types the bundled pins file leaves out (they aren't pins/coins you equip).
    private static readonly HashSet<string> SkippedCollectibleTypes = new(StringComparer.OrdinalIgnoreCase) { "Stars for Operation" };

    private static readonly string[] ApiFiles = ["skins", "stickers", "keychains", "agents", "music_kits", "collectibles"];

    // Downloads the six API files and merges them into `current`. With `validators` (the ETag /
    // Last-Modified of the files the active cache was merged from) every request is conditional:
    // when all six answer 304 Not Modified, nothing is downloaded, parsed or merged and null is
    // returned. Parsing + merging allocates tens of MB, and the GC pauses that causes stop the game
    // thread too, so skipping it on an unchanged API is what keeps a reload free of long frames.
    internal static async Task<Result?> FetchAndMergeAsync(HttpClient http, string baseUrl, string language, TimeSpan timeout,
        Lists current, HashSet<int> knownWeapons, Dictionary<string, string>? validators)
    {
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        var urls = ApiFiles.Select(f => $"{baseUrl}/{language}/{f}.json").ToArray();
        var newValidators = new Dictionary<string, string>();

        if (validators != null && urls.All(validators.ContainsKey))
        {
            var checks = await Task.WhenAll(urls.Select(u => IsUnchangedAsync(http, u, validators[u], token))).ConfigureAwait(false);
            if (checks.All(c => c))
                return null;
        }

        var tasks = urls.Select(u => FetchAsync(http, u, newValidators, token)).ToArray();
        var (skinsTask, stickersTask, keychainsTask, agentsTask, musicTask, pinsTask) = (tasks[0], tasks[1], tasks[2], tasks[3], tasks[4], tasks[5]);
        Task<JsonDocument>[] all = tasks;

        try
        {
            await Task.WhenAll(all).ConfigureAwait(false);

            var floatRange = new Dictionary<(int, int), (float, float)>();
            var (skins, gloves, addedSkins, addedGloves) = MergeSkins(skinsTask.Result, current.Skins, current.Gloves, knownWeapons, floatRange);
            var (stickers, addedStickers) = MergeStickers(stickersTask.Result, current.Stickers);
            var (keychains, addedKeychains) = MergeById(keychainsTask.Result, current.Keychains, _ => true);
            var (agents, addedAgents) = MergeAgents(agentsTask.Result, current.Agents);
            var (music, addedMusic) = MergeById(musicTask.Result, current.Music,
                e => !(ReadString(e, "name")?.StartsWith("StatTrak", StringComparison.OrdinalIgnoreCase) ?? false));
            var (pins, addedPins) = MergeById(pinsTask.Result, current.Pins,
                e => ReadString(e, "type") is { Length: > 0 } type && !SkippedCollectibleTypes.Contains(type));

            return new Result(
                new Lists(skins, gloves, stickers, keychains, agents, music, pins),
                new Counts(addedSkins, addedGloves, addedStickers, addedKeychains, addedAgents, addedMusic, addedPins),
                floatRange,
                newValidators);
        }
        finally
        {
            foreach (var task in all)
            {
                if (task.Status == TaskStatus.RanToCompletion)
                    task.Result.Dispose();
            }
        }
    }

    // Validator string: "etag:<ETag>" or "lm:<Last-Modified>", whichever the server sent.
    private static string? ValidatorOf(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { } etag)
            return "etag:" + etag;
        if (response.Content.Headers.LastModified is { } modified)
            return "lm:" + modified.ToString("R");
        return null;
    }

    private static async Task<bool> IsUnchangedAsync(HttpClient http, string url, string validator, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (validator.StartsWith("etag:", StringComparison.Ordinal) && System.Net.Http.Headers.EntityTagHeaderValue.TryParse(validator[5..], out var etag))
            request.Headers.IfNoneMatch.Add(etag);
        else if (validator.StartsWith("lm:", StringComparison.Ordinal) && DateTimeOffset.TryParse(validator[3..], out var modified))
            request.Headers.IfModifiedSince = modified;
        else
            return false;

        // Headers only: a 200 body is never read (FetchAsync downloads the files again in that case).
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.NotModified;
    }

    private static async Task<JsonDocument> FetchAsync(HttpClient http, string url, Dictionary<string, string> validators, CancellationToken token)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (ValidatorOf(response) is { } validator)
        {
            lock (validators)
                validators[url] = validator;
        }
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            document.Dispose();
            throw new InvalidDataException($"{url} is not a JSON array");
        }
        return document;
    }

    private static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? ReadNestedString(JsonElement element, string property, string nested)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object ? ReadString(value, nested) : null;

    // def_index is a string in the API today; accept a number too so a format change can't
    // silently merge zero items.
    private static string? ReadId(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int ReadIntLoose(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(value.GetString(), out var n) => n,
            _ => 0,
        };
    }

    private static (List<JObject> Skins, List<JObject> Gloves, int AddedSkins, int AddedGloves) MergeSkins(
        JsonDocument doc, List<JObject> currentSkins, List<JObject> currentGloves, HashSet<int> knownWeapons,
        Dictionary<(int, int), (float, float)> floatRange)
    {
        var skinKeys = new HashSet<(int, int)>();
        foreach (var skin in currentSkins)
            skinKeys.Add(((int?)skin["weapon_defindex"] ?? 0, (int?)skin["paint"] ?? 0));
        var gloveKeys = new HashSet<(int, int)>();
        foreach (var glove in currentGloves)
            gloveKeys.Add(((int?)glove["weapon_defindex"] ?? 0, (int?)glove["paint"] ?? 0));

        var newSkins = new List<JObject>();
        var newGloves = new List<JObject>();

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("weapon", out var weapon) || weapon.ValueKind != JsonValueKind.Object)
                continue;
            var defIndex = ReadIntLoose(weapon, "weapon_id");
            var paint = ReadIntLoose(item, "paint_index");
            if (defIndex <= 0 || paint <= 0)
                continue;

            if (item.TryGetProperty("min_float", out var min) && min.ValueKind == JsonValueKind.Number
                && item.TryGetProperty("max_float", out var max) && max.ValueKind == JsonValueKind.Number)
                floatRange[(defIndex, paint)] = (min.GetSingle(), max.GetSingle());

            var name = ReadString(item, "name") ?? "";
            var image = ReadString(item, "image") ?? "";
            if (name.Length == 0)
                continue;

            if (ReadNestedString(item, "category", "name") == "Gloves")
            {
                if (gloveKeys.Add((defIndex, paint)))
                {
                    newGloves.Add(new JObject
                    {
                        ["weapon_defindex"] = defIndex,
                        ["paint"] = paint.ToString(),
                        ["image"] = image,
                        ["paint_name"] = name,
                    });
                }
                continue;
            }

            // A weapon the plugin can't give/apply (not in WeaponDefindex) would only be menu noise.
            var className = ReadString(weapon, "id");
            if (!knownWeapons.Contains(defIndex) || string.IsNullOrEmpty(className) || !skinKeys.Add((defIndex, paint)))
                continue;

            newSkins.Add(new JObject
            {
                ["weapon_defindex"] = defIndex,
                ["weapon_name"] = className,
                ["paint"] = paint.ToString(),
                ["image"] = image,
                ["paint_name"] = name,
                ["legacy_model"] = item.TryGetProperty("legacy_model", out var legacy) && legacy.ValueKind == JsonValueKind.True,
            });
        }

        // Copies, so the installed objects are never mutated while the game thread reads them.
        var skins = new List<JObject>(currentSkins.Count + newSkins.Count);
        foreach (var skin in currentSkins)
        {
            var copy = (JObject)skin.DeepClone();
            var key = ((int?)skin["weapon_defindex"] ?? 0, (int?)skin["paint"] ?? 0);
            if (floatRange.TryGetValue(key, out var range))
            {
                copy["min_float"] = range.Item1;
                copy["max_float"] = range.Item2;
            }
            skins.Add(copy);
        }
        foreach (var skin in newSkins)
        {
            var key = ((int?)skin["weapon_defindex"] ?? 0, (int?)skin["paint"] ?? 0);
            if (floatRange.TryGetValue(key, out var range))
            {
                skin["min_float"] = range.Item1;
                skin["max_float"] = range.Item2;
            }
            skins.Add(skin);
        }

        var gloves = new List<JObject>(currentGloves.Count + newGloves.Count);
        gloves.AddRange(currentGloves);
        gloves.AddRange(newGloves);

        return (skins, gloves, newSkins.Count, newGloves.Count);
    }

    private static (List<JObject> List, int Added) MergeStickers(JsonDocument doc, List<JObject> current)
    {
        var meta = new Dictionary<string, (string? Event, string? Kind, string? Effect, string? Capsule)>();
        var fresh = new List<(string Id, string Name, string Image)>();
        var known = new HashSet<string>(current.Select(s => s["id"]?.ToString() ?? ""));

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var id = ReadId(item, "def_index");
            var name = ReadString(item, "name");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name))
                continue;

            string? capsule = null;
            if (item.TryGetProperty("crates", out var crates) && crates.ValueKind == JsonValueKind.Array)
            {
                foreach (var crate in crates.EnumerateArray())
                {
                    capsule = ReadString(crate, "name");
                    if (!string.IsNullOrEmpty(capsule))
                        break;
                }
            }

            meta[id] = (ReadNestedString(item, "tournament", "name"), ReadString(item, "type"), ReadString(item, "effect"), capsule);
            if (known.Add(id))
                fresh.Add((id, name, ReadString(item, "image") ?? ""));
        }

        var list = new List<JObject>(current.Count + fresh.Count);
        foreach (var sticker in current)
            list.Add(WithStickerMeta((JObject)sticker.DeepClone(), meta));
        foreach (var (id, name, image) in fresh)
            list.Add(WithStickerMeta(new JObject { ["id"] = id, ["name"] = name, ["image"] = image }, meta));

        return (list, fresh.Count);
    }

    private static JObject WithStickerMeta(JObject sticker, Dictionary<string, (string? Event, string? Kind, string? Effect, string? Capsule)> meta)
    {
        if (!meta.TryGetValue(sticker["id"]?.ToString() ?? "", out var m))
            return sticker;

        // "meta" tells StickerBrowseIndex not to guess the tournament from the name.
        sticker["meta"] = 1;
        if (!string.IsNullOrEmpty(m.Event))
            sticker["event"] = m.Event;
        if (!string.IsNullOrEmpty(m.Kind))
            sticker["kind"] = m.Kind;
        if (!string.IsNullOrEmpty(m.Effect))
            sticker["effect"] = m.Effect == "Other" ? "Paper" : m.Effect;
        if (!string.IsNullOrEmpty(m.Capsule))
            sticker["capsule"] = m.Capsule;
        return sticker;
    }

    // Music / pins / charms: {id, name, image}, keyed by def_index.
    private static (List<JObject> List, int Added) MergeById(JsonDocument doc, List<JObject> current, Func<JsonElement, bool> include)
    {
        var known = new HashSet<string>(current.Select(e => e["id"]?.ToString() ?? ""));
        var list = new List<JObject>(current);
        var added = 0;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var id = ReadId(item, "def_index");
            var name = ReadString(item, "name");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || !include(item) || !known.Add(id))
                continue;
            list.Add(new JObject { ["id"] = id, ["name"] = name, ["image"] = ReadString(item, "image") ?? "" });
            added++;
        }

        return (list, added);
    }

    private static (List<JObject> List, int Added) MergeAgents(JsonDocument doc, List<JObject> current)
    {
        var known = new HashSet<string>(current.Select(a => a["model"]?.ToString() ?? ""));
        var list = new List<JObject>(current);
        var added = 0;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            // "agents/models/tm_professional/tm_professional_varf5.vmdl" -> "tm_professional/tm_professional_varf5"
            var modelPath = ReadString(item, "model_player");
            var name = ReadString(item, "name");
            if (string.IsNullOrEmpty(modelPath) || string.IsNullOrEmpty(name))
                continue;
            const string prefix = "agents/models/";
            var model = modelPath.StartsWith(prefix, StringComparison.Ordinal) ? modelPath[prefix.Length..] : modelPath;
            if (model.EndsWith(".vmdl", StringComparison.Ordinal))
                model = model[..^5];

            var team = ReadNestedString(item, "team", "id") switch
            {
                "terrorists" => 2,
                "counter-terrorists" => 3,
                _ => 0,
            };
            if (team == 0 || !known.Add(model))
                continue;

            list.Add(new JObject { ["team"] = team, ["image"] = ReadString(item, "image") ?? "", ["model"] = model, ["agent_name"] = name, ["def_index"] = ReadString(item, "def_index") ?? "" });
            added++;
        }

        return (list, added);
    }

    // Atomic per file (temp + move): a crash mid-write never leaves a truncated catalog behind.
    private static string ValidatorsPath(string cacheDir, string language) => Path.Combine(cacheDir, $"validators_{language}.json");

    internal static Dictionary<string, string>? ReadValidators(string cacheDir, string language)
    {
        try
        {
            var path = ValidatorsPath(cacheDir, language);
            return File.Exists(path) ? JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(path)) : null;
        }
        catch (Exception)
        {
            // Unreadable = no validators: the next refresh downloads everything and rewrites it.
            return null;
        }
    }

    // Written only after the cache files themselves, so the validators never describe a cache
    // that failed to write.
    internal static void WriteValidators(string cacheDir, string language, Dictionary<string, string> validators)
    {
        var path = ValidatorsPath(cacheDir, language);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(validators));
        File.Move(temp, path, overwrite: true);
    }

    internal static void WriteCache(string cacheDir, string language, Lists lists)
    {
        Directory.CreateDirectory(cacheDir);
        Write("skins", lists.Skins);
        Write("gloves", lists.Gloves);
        Write("stickers", lists.Stickers);
        Write("keychains", lists.Keychains);
        Write("agents", lists.Agents);
        Write("music", lists.Music);
        Write("collectibles", lists.Pins);

        void Write(string name, List<JObject> list)
        {
            var path = Path.Combine(cacheDir, $"{name}_{language}.json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(list, Formatting.None));
            File.Move(temp, path, overwrite: true);
        }
    }
}
