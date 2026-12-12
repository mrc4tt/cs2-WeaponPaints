using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json.Linq;

namespace WeaponPaints;

public partial class WeaponPaints
{
    private static readonly Dictionary<string, string> WeaponList = new()
    {
        { "weapon_deagle", "Desert Eagle" },
        { "weapon_elite", "Dual Berettas" },
        { "weapon_fiveseven", "Five-SeveN" },
        { "weapon_glock", "Glock-18" },
        { "weapon_ak47", "AK-47" },
        { "weapon_aug", "AUG" },
        { "weapon_awp", "AWP" },
        { "weapon_famas", "FAMAS" },
        { "weapon_g3sg1", "G3SG1" },
        { "weapon_galilar", "Galil AR" },
        { "weapon_m249", "M249" },
        { "weapon_m4a1", "M4A4" },
        { "weapon_mac10", "MAC-10" },
        { "weapon_p90", "P90" },
        { "weapon_mp5sd", "MP5-SD" },
        { "weapon_ump45", "UMP-45" },
        { "weapon_xm1014", "XM1014" },
        { "weapon_bizon", "PP-Bizon" },
        { "weapon_mag7", "MAG-7" },
        { "weapon_negev", "Negev" },
        { "weapon_sawedoff", "Sawed-Off" },
        { "weapon_tec9", "Tec-9" },
        { "weapon_taser", "Zeus x27" },
        { "weapon_hkp2000", "P2000" },
        { "weapon_mp7", "MP7" },
        { "weapon_mp9", "MP9" },
        { "weapon_nova", "Nova" },
        { "weapon_p250", "P250" },
        { "weapon_scar20", "SCAR-20" },
        { "weapon_sg556", "SG 553" },
        { "weapon_ssg08", "SSG 08" },
        { "weapon_m4a1_silencer", "M4A1-S" },
        { "weapon_usp_silencer", "USP-S" },
        { "weapon_cz75a", "CZ75-Auto" },
        { "weapon_revolver", "R8 Revolver" },
        { "weapon_knife", "Default Knife" },
        { "weapon_knife_m9_bayonet", "M9 Bayonet" },
        { "weapon_knife_karambit", "Karambit" },
        { "weapon_bayonet", "Bayonet" },
        { "weapon_knife_survival_bowie", "Bowie Knife" },
        { "weapon_knife_butterfly", "Butterfly Knife" },
        { "weapon_knife_falchion", "Falchion Knife" },
        { "weapon_knife_flip", "Flip Knife" },
        { "weapon_knife_gut", "Gut Knife" },
        { "weapon_knife_tactical", "Huntsman Knife" },
        { "weapon_knife_push", "Shadow Daggers" },
        { "weapon_knife_gypsy_jackknife", "Navaja Knife" },
        { "weapon_knife_stiletto", "Stiletto Knife" },
        { "weapon_knife_widowmaker", "Talon Knife" },
        { "weapon_knife_ursus", "Ursus Knife" },
        { "weapon_knife_css", "Classic Knife" },
        { "weapon_knife_cord", "Paracord Knife" },
        { "weapon_knife_canis", "Survival Knife" },
        { "weapon_knife_outdoor", "Nomad Knife" },
        { "weapon_knife_skeleton", "Skeleton Knife" },
        { "weapon_knife_kukri", "Kukri Knife" },
    };

    // Maps a weapon classname to its display category for the organized skin menu
    // (top-level = category → weapon → skins). Knives are matched by classname prefix
    // in GetWeaponsInCategory instead of being listed here. Categories mirror the
    // in-game buy-menu groupings. Order shown to players is WeaponCategoryOrder.
    private static readonly Dictionary<string, string> WeaponCategory = new()
    {
        // Rifles
        { "weapon_ak47", "Rifles" }, { "weapon_aug", "Rifles" }, { "weapon_famas", "Rifles" },
        { "weapon_galilar", "Rifles" }, { "weapon_m4a1", "Rifles" }, { "weapon_sg556", "Rifles" },
        { "weapon_m4a1_silencer", "Rifles" },
        // Pistols
        { "weapon_deagle", "Pistols" }, { "weapon_elite", "Pistols" }, { "weapon_fiveseven", "Pistols" },
        { "weapon_glock", "Pistols" }, { "weapon_tec9", "Pistols" }, { "weapon_hkp2000", "Pistols" },
        { "weapon_p250", "Pistols" }, { "weapon_usp_silencer", "Pistols" }, { "weapon_cz75a", "Pistols" },
        { "weapon_revolver", "Pistols" },
        // SMGs
        { "weapon_mac10", "SMGs" }, { "weapon_p90", "SMGs" }, { "weapon_mp5sd", "SMGs" },
        { "weapon_ump45", "SMGs" }, { "weapon_bizon", "SMGs" }, { "weapon_mp7", "SMGs" }, { "weapon_mp9", "SMGs" },
        // Snipers
        { "weapon_awp", "Snipers" }, { "weapon_g3sg1", "Snipers" }, { "weapon_scar20", "Snipers" }, { "weapon_ssg08", "Snipers" },
        // Heavy
        { "weapon_m249", "Heavy" }, { "weapon_xm1014", "Heavy" }, { "weapon_nova", "Heavy" },
        { "weapon_mag7", "Heavy" }, { "weapon_negev", "Heavy" }, { "weapon_sawedoff", "Heavy" }, { "weapon_taser", "Heavy" },
    };

    // Display order of the top-level weapon categories in the organized skin menu.
    private static readonly string[] WeaponCategoryOrder = { "Rifles", "Pistols", "SMGs", "Snipers", "Heavy", "Knives" };

    public static IStringLocalizer? _localizer;
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, string>> GPlayersKnife = new();
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, ushort>> GPlayersGlove = new();
    // Snapshot of player's default (server-assigned) gloves per team, captured once before
    // any custom glove overwrites pawn.EconGloves. Used by RestorePlayerDefaultGloves when
    // the player picks "None" in the glove menu so we can revert without respawning.
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, NativeGloveSnapshot>> GPlayersNativeGlove = new();

    // Tracks which players are mid chat-input for !seed / !float (no-arg form). The next
    // non-command say message from these players is intercepted and parsed instead of
    // hitting normal chat. Cleared on disconnect, on successful apply, and on cancel.
    // Seed/Wear/Nametag act on the held weapon unless DefIndex is set (customize menu, which works
    // on a weapon the player isn't holding). StickerSearch: DefIndex + Slot (-1 = all five slots).
    internal enum PendingSeedWearKind { Seed, Wear, GloveSeed, GloveWear, Nametag, StickerSearch }
    internal readonly record struct PendingChatInput(PendingSeedWearKind Kind, int DefIndex = -1, int Slot = -1)
    {
        // A prompt the player forgot about must not swallow their chat forever (see PendingInputTimeoutMs).
        public long CreatedAt { get; init; } = Environment.TickCount64;
    }

    internal const long PendingInputTimeoutMs = 60_000;
    internal static readonly ConcurrentDictionary<int, PendingChatInput> GPlayersPendingSeedWearInput = new();

    // slot -> (team, defindex, paint) -> remembered (wear, seed). See PaintMemoryEnabled.
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<(CsTeam Team, int DefIndex, int Paint), (float Wear, int Seed)>> GPlayersPaintMemory = new();
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, ushort>> GPlayersMusic = new();
    // Snapshot of player's engine-assigned (Steam inventory) music kit, captured once before
    // any custom kit overwrites it. Restored when the player picks "None" in the music menu.
    internal static readonly ConcurrentDictionary<int, ushort> GPlayersNativeMusic = new();
    // Slots that toggled !musicoff: the MVP anthem is sent to them with nomusic. Other kit music
    // (round start, bomb, deathcam) is client-side and only snd_musicvolume can silence it.
    // Persisted in wp_player_music_settings.
    internal static readonly ConcurrentDictionary<int, bool> GPlayersMusicOff = new();
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, ushort>> GPlayersPin = new();
    // Snapshot of player's default (server-assigned) pin per team, captured once before
    // any custom pin overwrites InventoryServices.Rank[5]. Used by RestorePlayerDefaultPin
    // when the player picks "None" in the pin menu, so we can revert without respawning.
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, MedalRank_t>> GPlayersNativePin = new();
    internal static readonly ConcurrentDictionary<int, (string? CT, string? T)> GPlayersAgent = new();
    internal static readonly ConcurrentDictionary<int, ConcurrentDictionary<CsTeam, ConcurrentDictionary<int, WeaponInfo>>> GPlayerWeaponsInfo = new();
    internal static List<JObject> SkinsList = [];
    internal static List<JObject> PinsList = [];
    internal static List<JObject> GlovesList = [];
    internal static List<JObject> AgentsList = [];
    internal static List<JObject> MusicList = [];
    internal static List<JObject> StickersList = [];

    // O(1) lookup indexes rebuilt whenever the corresponding *List is reloaded.
    internal static Dictionary<string, List<JObject>> SkinsByWeaponName = new();
    internal static Dictionary<(int defindex, int paint), bool> SkinsLegacyModelIndex = new();
    internal static Dictionary<string, JObject> GlovesByPaintName = new();
    internal static Dictionary<(string name, int team), JObject> AgentsByNameAndTeam = new();
    internal static Dictionary<int, List<JObject>> AgentsByTeam = new();
    internal static HashSet<string> AgentsModelSet = new();
    // basename (filename after last '/') -> full catalog model. Heals legacy/web rows
    // that lost their path prefix (e.g. "st6/ctm_st6_variantn" -> "ctm_st6/ctm_st6_variantn").
    internal static Dictionary<string, string> AgentsModelByBasename = new();
    // Agent model -> item definition index, so the pawn can be told which character it wears and
    // not only which mesh to draw. Rebuilt with the other agent indexes (Utility.BuildAgents).
    internal static Dictionary<string, ushort> AgentDefIndexByModel = new();

    // "vo_prefix" from items_game.txt for every agent that ships its own voice bank. The other
    // agents have none and correctly keep the standard team lines. Keyed by def index.
    internal static readonly Dictionary<ushort, string> AgentVoicePrefixes = new()
    {
        { 4613, "professional_epic" },    // Bloody Darryl The Strapped
        { 4711, "swat_epic" },            // Cmdr. Mae 'Dead Cold' Jamison
        { 4712, "swat_fem" },             // 1st Lieutenant Farlow
        { 4726, "professional_epic" },    // Sir Bloody Miami Darryl
        { 4727, "professional_fem" },     // Safecracker Voltzmann
        { 4730, "professional_fem" },     // Getaway Sally
        { 4733, "professional_epic" },    // Sir Bloody Silent Darryl
        { 4734, "professional_epic" },    // Sir Bloody Skullhead Darryl
        { 4735, "professional_epic" },    // Sir Bloody Darryl Royale
        { 4736, "professional_epic" },    // Sir Bloody Loudmouth Darryl
        { 4749, "gendarmerie_male" },     // Sous-Lieutenant Medic
        { 4750, "gendarmerie_male" },     // Chem-Haz Capitaine
        { 4751, "gendarmerie_fem_epic" }, // Chef d'Escadron Rouchard
        { 4752, "gendarmerie_male" },     // Aspirant
        { 4753, "gendarmerie_male" },     // Officer Jacques Beltram
        { 4756, "swat_fem" },             // Lieutenant 'Tree Hugger' Farlow
        { 4757, "seal_fem" },             // Cmdr. Davida 'Goggles' Fernandez
        { 4771, "seal_diver_01" },        // Cmdr. Frank 'Wet Sox' Baroud
        { 4772, "seal_diver_02" },        // Lieutenant Rex Krikey
        { 4773, "jungle_male" },          // Elite Trapper Solman
        { 4774, "jungle_male_epic" },     // Crasswater The Forgotten
        { 4775, "jungle_male" },          // Arno The Overgrown
        { 4776, "jungle_male" },          // Col. Mangos Dabisi
        { 4777, "jungle_fem_epic" },      // Vypa Sista of the Revolution
        { 4778, "jungle_fem" },           // Trapper Aggressor
        { 4780, "jungle_male_epic" },     // 'Medium Rare' Crasswater
        { 4781, "jungle_fem" },           // Trapper
        { 5108, "leet_epic" },            // The Elite Mr. Muhlik
        { 5308, "fbihrt_epic" },          // Special Agent Ava
        { 5400, "ctm_gsg9" },             // 3rd Commando Company
        { 5404, "seal_epic" },            // Lt. Commander Ricksaw
        { 5504, "balkan_epic" },          // 'The Doctor' Romanov
    };
    internal static Dictionary<uint, JObject> StickersById = new();
    internal static List<JObject> KeychainsList = [];
    internal static Dictionary<uint, JObject> KeychainsById = new();
    // (defindex, paint) -> real float range, from the online catalog (min_float/max_float).
    internal static Dictionary<(int DefIndex, int Paint), (float Min, float Max)> SkinFloatRange = new();
    // Grouping for the sticker browser, rebuilt with the sticker catalog. See StickerBrowser.cs.
    internal static StickerBrowseIndex StickerBrowse = StickerBrowseIndex.Empty;
    internal static WeaponSynchronization? WeaponSync;
    private static bool _gBCommandsAllowed = true;
    private readonly Dictionary<int, string> _playerWeaponImage = new();

    private static readonly Dictionary<int, DateTime> CommandsCooldown = new();
    private static readonly Dictionary<int, DateTime> LastCommandTime = new(); // Prevents double-call from chat/console
    private static readonly Dictionary<int, DateTime> RefreshCommandCooldown = new(); // !wp only, game thread
    internal static Database? Database;

    // Keys resolved from gamedata. A key in gamedata/weaponpaints.json may be spelled with
    // "::" or "_" (CAttributeList::SetOrAddAttributeValueByName or
    // CAttributeList_SetOrAddAttributeValueByName) - ResolveGamedataKey accepts either and
    // GetSignature is then called with the spelling the file actually uses.
    internal const string SetOrAddAttributeValueByNameKey = "CAttributeList::SetOrAddAttributeValueByName";
    internal const string UpdateItemViewKey = "UpdateItemView";
    internal static readonly string[] RequiredGamedataKeys = [SetOrAddAttributeValueByNameKey, UpdateItemViewKey];

    // Keys this plugin needs from CounterStrikeSharp's OWN gamedata.json (not weaponpaints.json):
    // AcceptInput drives the knife subclass change and bodygroups, AddEntityIOEvent removes the
    // replaced weapons. With either one missing every skin/knife apply throws halfway through.
    internal static readonly string[] RequiredCoreGamedataKeys = ["CEntityInstance_AcceptInput", "CEntitySystem_AddEntityIOEvent"];

    // AppDomain data key: core signatures already found in this process (survives hot reloads).
    internal const string VerifiedCoreSignaturesKey = "WeaponPaints.VerifiedCoreSignatures";

    // Resolved in InitGamedataSignatures() (called from OnConfigParsed after weaponpaints.json
    // is validated there), not in field initializers: a GetSignature failure in the cctor
    // surfaces as a cryptic TypeInitializationException and preempts the friendly gamedata
    // error. Hot reload re-runs OnConfigParsed, so this stays correct across live reloads.
    private static MemoryFunctionVoid<nint, string, float>? _setAttributeValueByName;
    private static MemoryFunctionWithReturn<nint, nint, nint>? _updateItemView;

    private static MemoryFunctionVoid<nint, string, float> CAttributeListSetOrAddAttributeValueByName =>
        _setAttributeValueByName ?? throw new InvalidOperationException("Gamedata signatures not initialized — OnConfigParsed did not complete");

    // CEconItemView::Update — forces the engine to re-publish item attributes after we mutate
    // them. Cleaner than the lastinv + bodygroup toggle hacks for getting glove changes to
    // actually render. Signature lifted from M-archand/cs2-WeaponPaints@1cedb61.
    private static MemoryFunctionWithReturn<nint, nint, nint> UpdateItemView =>
        _updateItemView ?? throw new InvalidOperationException("Gamedata signatures not initialized — OnConfigParsed did not complete");

    // "A::B" and "A_B" name the same entry; compare in the "_" form.
    private static string GamedataKeyForm(string key) => key.Replace("::", "_");

    // The spelling of `key` present in the gamedata file (exact match first), or null.
    internal static string? ResolveGamedataKey(string key, IReadOnlyCollection<string> fileKeys)
        => fileKeys.FirstOrDefault(k => k == key)
           ?? fileKeys.FirstOrDefault(k => GamedataKeyForm(k) == GamedataKeyForm(key));

    internal static void InitGamedataSignatures(IReadOnlyDictionary<string, string> fileKeyFor)
    {
        _setAttributeValueByName = new(GameData.GetSignature(fileKeyFor[SetOrAddAttributeValueByNameKey]));
        _updateItemView = new(GameData.GetSignature(fileKeyFor[UpdateItemViewKey]));
    }

    //we dont need anymore because we use AcceptInput
    //private static readonly MemoryFunctionWithReturn<nint, string, int, int> SetBodygroupFunc = new(
    //	GameData.GetSignature("CBaseModelEntity_SetBodygroup"));

    //private static readonly Func<nint, string, int, int> SetBodygroup = SetBodygroupFunc.Invoke;

    internal static Dictionary<int, string> WeaponDefindex { get; } =
        new()
        {
            { 1, "weapon_deagle" },
            { 2, "weapon_elite" },
            { 3, "weapon_fiveseven" },
            { 4, "weapon_glock" },
            { 7, "weapon_ak47" },
            { 8, "weapon_aug" },
            { 9, "weapon_awp" },
            { 10, "weapon_famas" },
            { 11, "weapon_g3sg1" },
            { 13, "weapon_galilar" },
            { 14, "weapon_m249" },
            { 16, "weapon_m4a1" },
            { 17, "weapon_mac10" },
            { 19, "weapon_p90" },
            { 23, "weapon_mp5sd" },
            { 24, "weapon_ump45" },
            { 25, "weapon_xm1014" },
            { 26, "weapon_bizon" },
            { 27, "weapon_mag7" },
            { 28, "weapon_negev" },
            { 29, "weapon_sawedoff" },
            { 30, "weapon_tec9" },
            { 31, "weapon_taser" },
            { 32, "weapon_hkp2000" },
            { 33, "weapon_mp7" },
            { 34, "weapon_mp9" },
            { 35, "weapon_nova" },
            { 36, "weapon_p250" },
            { 38, "weapon_scar20" },
            { 39, "weapon_sg556" },
            { 40, "weapon_ssg08" },
            { 60, "weapon_m4a1_silencer" },
            { 61, "weapon_usp_silencer" },
            { 63, "weapon_cz75a" },
            { 64, "weapon_revolver" },
            { 500, "weapon_bayonet" },
            { 503, "weapon_knife_css" },
            { 505, "weapon_knife_flip" },
            { 506, "weapon_knife_gut" },
            { 507, "weapon_knife_karambit" },
            { 508, "weapon_knife_m9_bayonet" },
            { 509, "weapon_knife_tactical" },
            { 512, "weapon_knife_falchion" },
            { 514, "weapon_knife_survival_bowie" },
            { 515, "weapon_knife_butterfly" },
            { 516, "weapon_knife_push" },
            { 517, "weapon_knife_cord" },
            { 518, "weapon_knife_canis" },
            { 519, "weapon_knife_ursus" },
            { 520, "weapon_knife_gypsy_jackknife" },
            { 521, "weapon_knife_outdoor" },
            { 522, "weapon_knife_stiletto" },
            { 523, "weapon_knife_widowmaker" },
            { 525, "weapon_knife_skeleton" },
            { 526, "weapon_knife_kukri" },
        };

    private static readonly Dictionary<string, int> WeaponDefindexByName = WeaponDefindex.ToDictionary(kv => kv.Value, kv => kv.Key);

    // High 32 bits must be non-zero so the CS2 client treats the item as a real econ
    // item — otherwise the HUD weapon-slot label skips the paint-kit name lookup and
    // shows the base weapon name after a kill+regive cycle (!wp). 16384 is the
    // commonly-used "fake inventory bucket" high half across CS2 paint plugins.
    private const ulong CustomItemIdBucket = 16384UL << 32;

    // The low half is re-seeded from wall-clock time on every plugin load and map change.
    // It used to be a fixed constant, so a reload handed the client back the exact item IDs
    // it had already cached generated weapon materials for — with the previous sticker
    // layout baked in. Seeding from the clock guarantees fresh IDs across reloads while
    // keeping the 16384 bucket in the high half.
    private static ulong NewItemIdSeed() =>
        CustomItemIdBucket | ((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() & 0xFFFFFFFF);

    private ulong _nextItemId = NewItemIdSeed();
    private static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private readonly ConcurrentDictionary<int, ConcurrentDictionary<int, float>> _temporaryPlayerWeaponWear = new();

    // Sticker re-render depends on the weapon's wear changing, but CS2 also keys its cache of
    // generated weapon materials on (model, paint kit, wear). The old code oscillated wear by
    // ±0.0005 around the real value, which only ever produced two values — editing a sticker
    // flipped wear straight back onto a value the *previous* layout had already used, so the
    // client happily reused the stale composite and the change never showed. Instead every
    // distinct sticker layout is handed its own wear value, and a value is never reused across
    // two different layouts. See IncrementWearForWeaponWithStickers.
    //
    // The first layout of a weapon in a session gets the stored float itself (what the website
    // shows); each later change moves one step away. The step is small enough not to show in the
    // inspect float, and still five decimals, inside the six TryClaimStickerWear rounds to.
    private const float StickerWearStep = 0.00001f;

    // slot -> (weapon defindex, layout signature) -> wear value assigned to that layout
    private readonly ConcurrentDictionary<int, Dictionary<(int DefIndex, string Signature), float>> _stickerWearAssignments = new();

    // slot -> (weapon defindex, paint kit, wear bits) -> layout signature owning that wear value
    private readonly ConcurrentDictionary<int, Dictionary<(int DefIndex, int Paint, int WearBits), string>> _stickerWearOwners = new();

    // Knife pickups arrive in bursts (spawn, buy, every kill+regive cycle) and GiveOnItemPickup
    // walks the player's whole inventory — collapse a burst into a single run. Timers are
    // main-thread only, so a plain Dictionary is enough.
    private readonly Dictionary<int, CounterStrikeSharp.API.Modules.Timers.Timer> _pickupRefreshTimers = new();

    // Coalesce overlapping RefreshWeapons kill+regive cycles (connect-path GetPlayerData +
    // OnPlayerSpawn timer both fire on first spawn). Value = last cycle start time per slot.
    private readonly ConcurrentDictionary<int, DateTime> _lastWeaponRefresh = new();

    // Set true once GetPlayerData has landed for a slot. OnPlayerSpawn only refreshes weapons
    // once data is ready, so the first-spawn refresh doesn't run empty and get coalesced away.
    internal readonly ConcurrentDictionary<int, bool> _weaponDataReady = new();

    // Slot -> SteamID64 of the player connected in it. Managed data only, so the database tasks can
    // ask "is this still my slot?" off the game thread before they write slot-keyed state: a load
    // that finishes after its player left must not hand their cosmetics to the slot's next player.
    internal static readonly ConcurrentDictionary<int, string> SlotOwners = new();

    internal static bool SlotOwnedBy(PlayerInfo? info) =>
        info?.SteamId != null && SlotOwners.TryGetValue(info.Slot, out var owner) && owner == info.SteamId;

    // Game thread. PlayerInfo for a player who is connected right now, recording them as the slot's owner.
    internal static PlayerInfo ClaimSlot(CCSPlayerController player)
    {
        var info = PlayerInfo.From(player);
        if (!string.IsNullOrEmpty(info.SteamId))
            SlotOwners[info.Slot] = info.SteamId;
        return info;
    }

    // Any thread. Not marked when the slot changed hands or the load failed (the cache is then empty
    // or partial, and spawn must not treat it as the player's real loadout).
    private void MarkWeaponDataReady(PlayerInfo info)
    {
        if (SlotOwnedBy(info) && !WeaponSynchronization.LoadFailed(info.SteamId))
            _weaponDataReady[info.Slot] = true;
    }

    // !wp whose DB reload hasn't landed yet, per slot (value = SteamID, so a late finish can't
    // clear the next occupant's entry). Spam is dropped instead of stacking reloads + refreshes.
    private readonly ConcurrentDictionary<int, ulong> _refreshInFlight = new();

    // (defindex, paint) pairs already warned as missing from the skins catalog — warn once each.
    private static readonly ConcurrentDictionary<(int DefIndex, int Paint), byte> MissingSkinsWarned = new();

    private int _fadeSeed;

    internal List<CCSPlayerController> Players = [];

    // Performance: SteamID → Player cache to avoid linear scans in OnEntityCreated
    internal readonly ConcurrentDictionary<ulong, CCSPlayerController> PlayersBySteamId = new();

    // Per-slot cache of CS2's faction/map default pawn model, captured on spawn before any
    // custom agent overrides it. Used to restore immediately when player picks "Agent | Default".
    internal static readonly ConcurrentDictionary<int, string> OriginalPawnModel = new();

    // Same idea for the character fields an agent overrides (def indexes + voice bank), so
    // "Agent | Default" also gives the default voice back. Captured next to OriginalPawnModel.
    internal static readonly ConcurrentDictionary<int, AgentCharacter> OriginalPawnCharacter = new();

    // Model path the plugin itself last put on the slot's pawn. The pawn keeps
    // its model across respawns, so a spawn capture must skip exactly this one. A path check is not
    // enough: CS2 serves every agent, the stock defaults included, from "agents/models/...".
    internal static readonly ConcurrentDictionary<int, string> PluginAppliedAgent = new();

    internal static bool IsPluginAppliedAgent(int slot, string? modelPath) =>
        modelPath != null && PluginAppliedAgent.TryGetValue(slot, out var applied) &&
        string.Equals(applied, modelPath, StringComparison.OrdinalIgnoreCase);

    internal readonly record struct AgentCharacter(ushort CharacterDefIndex, ushort PawnCharacterDefIndex, string VoPrefix, bool FemaleVoice);

    // weapon_c4. CS2 1.41.8.2 made the bomb sticker/charm-capable (four sticker homes on its one hd
    // mesh). Deliberately NOT in WeaponDefindex / WeaponList: those drive the !skins menu, !g and
    // RefreshWeapons' kill+regive, and the C4 has no paint kit and must never be regiven. Every C4
    // row in wp_player_skins is weapon_paint_id = 0, which the "sticker without skin" path already
    // carries — see GivePlayerWeaponSkin.
    internal const int C4DefIndex = 49;

    // The row that decorated this round's bomb and whose account it went to, so the planted_c4
    // entity (a different entity with its own econ item) can be given the same stickers even
    // after the carrier dropped the bomb, died or left. Reset on round prestart and map start.
    private WeaponInfo? _c4StickerSource;
    private uint _c4StickerAccountId;

    // Chicken pets (CS2 1.41.8.2), see Pets.cs. One pet per player (the pet item is "noteam"),
    // keyed by slot like every other GPlayers* dictionary — cleared in OnPlayerDisconnect.
    internal static readonly ConcurrentDictionary<int, PetInfo> GPlayersPet = new();

    // Slots whose pet should be (re)spawned as soon as they are alive. Filled by the DB loader on a
    // worker thread, drained by PetThink on the game thread, so no worker ever touches an entity.
    internal static readonly ConcurrentDictionary<int, byte> PetSpawnQueue = new();

    // slot -> the chicken this plugin spawned for that player (by raw entity handle).
    private readonly ConcurrentDictionary<int, ActivePet> _activePets = new();

    // Server tick of each owner's latest player_spawn / player_death. A pet created before the latest
    // spawn belongs to an earlier life and is replaced at the new pawn; a death newer than the latest
    // spawn with the owner alive again is a respawn some other plugin did without the event.
    private readonly ConcurrentDictionary<int, int> _petOwnerSpawnTicks = new();
    private readonly ConcurrentDictionary<int, int> _petOwnerDeathTicks = new();

    // Every chicken and hat entity (raw handle) created this map, tracked or not. With the targetnames
    // PetEntityName / PetHatEntityName it tells this plugin's entities from map chickens and game pets.
    private readonly ConcurrentDictionary<uint, byte> _spawnedPetEntities = new();

    // slot -> the hat prop on that player's pet, and the hat creates tried on the current pet.
    private readonly ConcurrentDictionary<int, ActivePetHat> _petHats = new();
    private readonly ConcurrentDictionary<int, (uint PetHandle, string HatId, int Attempts)> _petHatAttempts = new();

    // Set once wp_player_pets.pet_hat is known to exist (Utility.AddMissingColumns).
    internal static volatile bool PetHatColumnReady;

    // Set once Utility.CheckDatabaseTables has created/checked every table. While false, the check is
    // retried each time the database connection comes back (Database.ConnectionRestored), so a server
    // that boots with the DB down still gets its tables and added columns. 1 = a check is running.
    internal static volatile bool DatabaseTablesReady;
    internal static int DatabaseTableCheckRunning;

    // slot -> the emote being written into that player's pet until it starts, and the !petemote cooldown.
    private readonly ConcurrentDictionary<int, PendingPetEmote> _petEmotes = new();
    private readonly ConcurrentDictionary<int, DateTime> _petEmoteCooldowns = new();
}
