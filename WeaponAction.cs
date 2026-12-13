using System.Collections.Concurrent;
using System.Text;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace WeaponPaints
{
    public partial class WeaponPaints
    {
        private void GivePlayerWeaponSkin(CCSPlayerController player, CBasePlayerWeapon weapon)
        {
            if (!Config.Additional.SkinEnabled)
                return;
            // Guard: validate weapon is still valid before any work
            if (weapon == null || !weapon.IsValid)
                return;
            if (!GPlayerWeaponsInfo.TryGetValue(player.Slot, out _))
                return;
            // Ensure player is on a valid team before accessing player.Team
            if (player.Team is CsTeam.None or CsTeam.Spectator)
                return;
            // Null safety check for weapon AttributeManager
            if (weapon.AttributeManager?.Item == null)
                return;
            // Schema accessors can be null after a CS2/CSSharp update — guard before any
            // RemoveAll()/Invoke that dereferences them, otherwise we throw an opaque NRE.
            if (weapon.AttributeManager.Item.AttributeList == null || weapon.AttributeManager.Item.NetworkedDynamicAttributes == null)
                return;

            bool isKnife = weapon.DesignerName.Contains("knife") || weapon.DesignerName.Contains("bayonet");

            int weaponDefIndex = weapon.AttributeManager.Item.ItemDefinitionIndex;

            // The C4 has no paint kits: every C4 row is paint 0 and only ever carries stickers and/or a
            // charm, which the "sticker without skin" route below already applies. It is kept out of the
            // random-skin branch (a random "skin" for it is paint 0 plus texture attributes that describe
            // nothing, and would wipe the attributes of a player's real bomb) and pinned to its one hd mesh.
            bool isC4 = weaponDefIndex == C4DefIndex;

            // Check FIRST if player has custom skin - if not, preserve Steam inventory skin
            if (!isKnife)
            {
                bool hasCustomSkin = HasChangedPaint(player, weaponDefIndex, out _);
                bool giveRandomSkin = Config.Additional.GiveRandomSkin && !isC4;

                // No custom skin and no random skin: preserve the player's inventory/default
                // weapon — UNLESS they set stickers/keychain on it. In that case fall through to
                // the full apply below, which runs with paintkit 0 (vanilla skin) + the stickers.
                // Routing "sticker without skin" through the SAME path as a skinned weapon is what
                // makes the decals composite reliably; a lighter in-place apply did not.
                if (!hasCustomSkin && !giveRandomSkin && !HasStickersOrKeychain(player, weaponDefIndex))
                    return;
            }

            // Capture knife value once to avoid race condition with background GetPlayerData task
            // which can TryRemove the key between HasChangedKnife check and direct indexer access
            bool playerHasChangedKnife = HasChangedKnife(player, out var playerKnifeValue);

            switch (isKnife)
            {
                case true when !playerHasChangedKnife:
                    return;

                case true:
                {
                    if (playerKnifeValue == null || !WeaponDefindexByName.TryGetValue(playerKnifeValue, out var newDefIndex))
                        return;

                    // Only call SubclassChange if the knife type actually needs to change.
                    // Both OnGiveNamedItemPost and OnEntityCreated fire for the same knife
                    // entity, causing GivePlayerWeaponSkin to be called twice. Each call to
                    // SubclassChange queues an async engine operation that wipes paint attributes
                    // when processed. By skipping SubclassChange when the defindex already
                    // matches, the second call (from OnEntityCreated's NextWorldUpdate) applies
                    // paint without a pending SubclassChange to wipe it.
                    if (weapon.AttributeManager.Item.ItemDefinitionIndex != (ushort)newDefIndex)
                    {
                        SubclassChange(weapon, (ushort)newDefIndex);
                        weapon.AttributeManager.Item.ItemDefinitionIndex = (ushort)newDefIndex;
                    }

                    weapon.AttributeManager.Item.EntityQuality = 3;

                    weapon.AttributeManager.Item.AttributeList.Attributes.RemoveAll();
                    weapon.AttributeManager.Item.NetworkedDynamicAttributes.Attributes.RemoveAll();
                    // Don't return; continue to apply knife skins if available
                    break;
                }
                default:
                    weapon.AttributeManager.Item.EntityQuality = 0;
                    break;
            }

            UpdatePlayerEconItemId(weapon.AttributeManager.Item);

            // Update weaponDefIndex in case it changed (for knives)
            weaponDefIndex = weapon.AttributeManager.Item.ItemDefinitionIndex;
            int fallbackPaintKit;

            weapon.AttributeManager.Item.AccountID = (uint)player.SteamID;

            bool isLegacyModel;

            // A weapon the player put stickers or a charm on (without a skin) is theirs to keep as is:
            // it takes the normal path below, which applies those; the random branch never did.
            if (Config.Additional.GiveRandomSkin && !isC4 && !HasChangedPaint(player, weaponDefIndex, out _) && !HasStickersOrKeychain(player, weaponDefIndex))
            {
                // Random skins. One roll for all three writes — rolling per write could put three
                // different paint kits on the fallback field and the two attribute lists.
                var randomPaint = GetRandomPaint(weaponDefIndex);
                // Nothing in the catalog for this weapon: leave it (and its Steam skin) untouched
                // instead of clearing its attributes and then bailing out.
                if (randomPaint == 0)
                    return;
                var randomWear = RenderWear(weaponDefIndex, randomPaint, 0.01f);
                weapon.FallbackPaintKit = randomPaint;
                weapon.FallbackSeed = 0;
                weapon.FallbackWear = randomWear;

                weapon.AttributeManager.Item.NetworkedDynamicAttributes.Attributes.RemoveAll();
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "set item texture prefab", randomPaint);
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "set item texture seed", 0);
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "set item texture wear", randomWear);

                weapon.AttributeManager.Item.AttributeList.Attributes.RemoveAll();
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "set item texture prefab", randomPaint);
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "set item texture seed", 0);
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "set item texture wear", randomWear);

                fallbackPaintKit = weapon.FallbackPaintKit;

                if (fallbackPaintKit == 0)
                    return;

                weapon.AttributeManager.Item.Initialized = true;
                weapon.OriginalOwnerXuidLow = (uint)(player.SteamID & 0xFFFFFFFF);
                weapon.OriginalOwnerXuidHigh = (uint)(player.SteamID >> 32);
                try
                {
                    UpdateItemView.Invoke(weapon.AttributeManager.Item.Handle, nint.Zero);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("UpdateItemView (random skin) failed (def {DefinitionIndex}): {Message}", weaponDefIndex, ex.Message);
                }
                Utilities.SetStateChanged(weapon, "CEconEntity", "m_OriginalOwnerXuidLow");
                Utilities.SetStateChanged(weapon, "CEconEntity", "m_OriginalOwnerXuidHigh");
                Utilities.SetStateChanged(weapon, "CEconEntity", "m_nFallbackPaintKit");
                // NOTE: do NOT SetStateChanged("m_AttributeManager"). m_AttributeManager is the
                // container base (offset 3128 on CWeaponM4A1), not a networked field, so the engine
                // logs "Couldn't resolve offset 3128 ... 3128 not resolved" every apply. It's
                // redundant: UpdateItemView + the FallbackPaintKit/Xuid marks + the native attribute
                // writes on NetworkedDynamicAttributes already network the visible change.

                isLegacyModel = IsLegacyModelSkin(weaponDefIndex, fallbackPaintKit);
                UpdatePlayerWeaponMeshGroupMask(player, weapon, isLegacyModel);
                return;
            }

            // TryGetWeaponInfo (not HasChangedPaint) so a paint-0 weapon that only has stickers/
            // keychain still gets applied. The early no-skin guard above already returned for
            // weapons with no cosmetics at all, so reaching here means skin OR stickers/keychain.
            if (!TryGetWeaponInfo(player, weaponDefIndex, out var weaponInfo) || weaponInfo == null)
            {
                return;
            }
            //Log($"Apply on {weapon.DesignerName}({weapon.AttributeManager.Item.ItemDefinitionIndex}) paint {gPlayerWeaponPaints[steamId.SteamId64][weapon.AttributeManager.Item.ItemDefinitionIndex]} seed {gPlayerWeaponSeed[steamId.SteamId64][weapon.AttributeManager.Item.ItemDefinitionIndex]} wear {gPlayerWeaponWear[steamId.SteamId64][weapon.AttributeManager.Item.ItemDefinitionIndex]}");

            weapon.AttributeManager.Item.AttributeList.Attributes.RemoveAll();
            weapon.AttributeManager.Item.NetworkedDynamicAttributes.Attributes.RemoveAll();

            UpdatePlayerEconItemId(weapon.AttributeManager.Item);

            // CSSharp >=1.0.369 SetStringBytes no longer null-tolerant: Encoding.UTF8.GetBytes(null)
            // throws and aborts the whole apply (no paint/knife). Only set when we have a nametag.
            if (!string.IsNullOrEmpty(weaponInfo.Nametag))
                weapon.AttributeManager.Item.CustomName = FitItemName(weaponInfo.Nametag);
            weapon.FallbackPaintKit = weaponInfo.Paint;

            weapon.FallbackSeed = weaponInfo is { Paint: 38, Seed: 0 } ? _fadeSeed++ : weaponInfo.Seed;

            weapon.FallbackWear = PlainWear(weaponDefIndex, weaponInfo.Paint, weaponInfo.Wear);

            // The sticker layout's own wear has to be in place BEFORE the wear attributes below are
            // written. It used to be set only on FallbackWear, a frame after this apply (and
            // SetStickers restored the previous layout's value), so "set item texture wear" - the
            // value the client renders from - never moved: a cleared weapon kept the composite with
            // the old decals baked in, on a fresh entity and after !wp alike.
            if (weaponInfo.Stickers.Count > 0)
                IncrementWearForWeaponWithStickers(player, weapon);

            // After RemoveAll(), the attribute list has no paint-kit entry so the HUD
            // weapon-slot label can't resolve "Weapon | SkinName" and falls back to the
            // bare weapon name. Re-add the same attributes the engine expects on a real
            // econ item — also write to AttributeList so the client-side econ lookup hits
            // a populated list (Steam-inventory weapons have both).
            CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "set item texture prefab", weapon.FallbackPaintKit);
            CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "set item texture seed", weapon.FallbackSeed);
            CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "set item texture wear", weapon.FallbackWear);

            CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "set item texture prefab", weapon.FallbackPaintKit);
            CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "set item texture seed", weapon.FallbackSeed);
            CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "set item texture wear", weapon.FallbackWear);
            if (isKnife) { }
            else
            {
                var logName = WeaponDefindex.TryGetValue(weaponDefIndex, out var mappedName) ? mappedName : weapon.DesignerName;
            }

            if (weaponInfo.StatTrak)
            {
                weapon.AttributeManager.Item.EntityQuality = 9;

                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "kill eater", ViewAsFloat((uint)weaponInfo.StatTrakCount));
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle, "kill eater score type", 0);

                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "kill eater", ViewAsFloat((uint)weaponInfo.StatTrakCount));
                CAttributeListSetOrAddAttributeValueByName.Invoke(weapon.AttributeManager.Item.AttributeList.Handle, "kill eater score type", 0);
            }

            fallbackPaintKit = weapon.FallbackPaintKit;

            // Paint 0 = vanilla skin. Bail only if there are also no stickers/keychain to apply;
            // otherwise continue so "sticker without skin" weapons get the full composite below.
            bool hasExtras = weaponInfo.Stickers.Any(s => s.Id != 0) || (weaponInfo.KeyChain != null && weaponInfo.KeyChain.Id != 0);
            if (fallbackPaintKit == 0 && !hasExtras)
                return;

            // Resolved BEFORE the stickers are applied: the mesh variant is an input to sticker
            // placement. Each variant binds its own material and its own StickerMarkup, so the fifth
            // slot's borrowed home differs between hd and legacy (see StickerAnchors). Paint 0 / unknown
            // paint miss the index and resolve legacy, matching the mesh the engine renders.
            // weapon_c4.vmdl has no mesh groups and no legacy mesh: the bomb is always its one hd mesh,
            // which is also the variant StickerAnchors must resolve for its fifth slot.
            isLegacyModel = !isC4 && IsLegacyModelSkin(weaponDefIndex, fallbackPaintKit);

            if (weaponInfo.KeyChain != null)
                SetKeychain(player, weapon);
            if (weaponInfo.Stickers.Count > 0)
                SetStickers(player, weapon, isLegacyModel);

            // Remember the row that decorated this round's bomb for the planted_c4 copy (OnBombPlanted).
            if (isC4)
            {
                _c4StickerSource = weaponInfo;
                _c4StickerAccountId = (uint)player.SteamID;
            }

            // Mark item as a real econ item and force CEconItemView::Update so the client
            // refreshes its cached attribute view. Without this, the texture renders from
            // FallbackPaintKit but the HUD weapon-slot label falls back to the base weapon
            // name ("M4A4" instead of "M4A4 | Mainframe") after a kill+regive cycle (!wp).
            weapon.AttributeManager.Item.Initialized = true;
            // After kill+regive, GiveNamedItem leaves OriginalOwnerXuid* at 0 so the client
            // treats the weapon as a non-econ pickup and skips the paint-kit name lookup.
            // Set both halves and network the change so the HUD label resolves "Glock-18 |
            // Fade" instead of bare "Glock-18".
            weapon.OriginalOwnerXuidLow = (uint)(player.SteamID & 0xFFFFFFFF);
            weapon.OriginalOwnerXuidHigh = (uint)(player.SteamID >> 32);
            try
            {
                UpdateItemView.Invoke(weapon.AttributeManager.Item.Handle, nint.Zero);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("UpdateItemView (weapon) failed (def {DefinitionIndex}): {Message}", weaponDefIndex, ex.Message);
            }
            Utilities.SetStateChanged(weapon, "CEconEntity", "m_OriginalOwnerXuidLow");
            Utilities.SetStateChanged(weapon, "CEconEntity", "m_OriginalOwnerXuidHigh");
            Utilities.SetStateChanged(weapon, "CEconEntity", "m_nFallbackPaintKit");
            // NOTE: m_AttributeManager mark removed — container base (offset 3128), not a networked
            // field, caused "Couldn't resolve offset 3128 ... 3128 not resolved" spam. Redundant with
            // UpdateItemView + FallbackPaintKit/Xuid marks + native NetworkedDynamicAttributes writes.

            UpdatePlayerWeaponMeshGroupMask(player, weapon, isLegacyModel);
        }

        // Gives the weapon a wear value that is unique to its current sticker layout, so the
        // client cannot reuse a material it generated for a different layout. See the comment
        // on StickerWearStep in Variables.cs for why the old ±jitter approach was not enough.
        private void IncrementWearForWeaponWithStickers(CCSPlayerController player, CBasePlayerWeapon weapon)
        {
            int weaponDefIndex = weapon.AttributeManager.Item.ItemDefinitionIndex;
            // Run whenever the list has slots (Count > 0), even if every slot is empty (Id 0):
            // clearing stickers needs the wear nudge to force the client to re-bake the decals
            // off, otherwise the old baked decals linger on a reused weapon entity. An all-empty
            // list is its own layout signature, so it gets its own wear value too.
            if (!TryGetWeaponInfo(player, weaponDefIndex, out var weaponInfo) || weaponInfo == null || weaponInfo.Stickers.Count == 0)
                return;

            float assignedWear = ResolveStickerWear(player.Slot, weaponDefIndex, weaponInfo);

            // SetStickers re-reads this cache to keep the wear it just wrote, and the !float
            // command clears it to force a fresh allocation — keep both maps in sync.
            _temporaryPlayerWeaponWear.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<int, float>())[weaponDefIndex] = assignedWear;

            weapon.FallbackWear = assignedWear;
        }

        private float ResolveStickerWear(int playerSlot, int weaponDefIndex, WeaponInfo weaponInfo)
        {
            if (!weaponInfo.Stickers.Any(sticker => sticker.Id != 0))
                return PlainWear(weaponDefIndex, weaponInfo.Paint, weaponInfo.Wear);

            string signature = BuildStickerLayoutSignature(weaponInfo);
            var assignments = _stickerWearAssignments.GetOrAdd(playerSlot, _ => new Dictionary<(int, string), float>());
            var owners = _stickerWearOwners.GetOrAdd(playerSlot, _ => new Dictionary<(int, int, int), string>());

            // Both maps are per-player and always taken together, so one lock is enough.
            lock (assignments)
            {
                if (assignments.TryGetValue((weaponDefIndex, signature), out float existing))
                    return existing;

                // A weapon without stickers always renders at its own wear, and a layout with stickers
                // never does: the client keeps its generated materials for the whole game session,
                // longer than this plugin's bookkeeping (reload, reconnect), so the plain wear must
                // never have had decals baked in. For the same reason the first step tried comes from
                // the layout itself, not from the order of changes in this session: the same layout
                // lands on the same wear every time, and two layouts rarely share one. Candidates stay
                // inside the skin's float range, the same range RenderWear holds the plain apply to.
                float baseWear = PlainWear(weaponDefIndex, weaponInfo.Paint, weaponInfo.Wear);
                var (minWear, maxWear) = RenderWearBounds(weaponDefIndex, weaponInfo.Paint);
                int first = StickerWearFirstStep(signature);
                for (int tried = 0; tried < StickerWearMaxSteps; tried++)
                {
                    int step = 1 + (first - 1 + tried) % StickerWearMaxSteps;
                    float delta = step * StickerWearStep;
                    if (
                        TryClaimStickerWear(owners, weaponDefIndex, weaponInfo.Paint, baseWear + delta, minWear, maxWear, signature, out float claimed)
                        || TryClaimStickerWear(owners, weaponDefIndex, weaponInfo.Paint, baseWear - delta, minWear, maxWear, signature, out claimed)
                    )
                    {
                        assignments[(weaponDefIndex, signature)] = claimed;
                        return claimed;
                    }
                }
            }

            Logger.LogWarning(
                "No distinct sticker wear left for slot {Slot} weapon {DefinitionIndex} (paint {Paint}); sticker changes may stay cached client-side.",
                playerSlot,
                weaponDefIndex,
                weaponInfo.Paint
            );
            return PlainWear(weaponDefIndex, weaponInfo.Paint, weaponInfo.Wear);
        }

        // Wear 0 (factory new stored as 0) can leave the paint unrendered on some weapons
        // since CS2 1.41.8.x; the random-skin path already uses 0.01f. Wear <= 0 gets that
        // floor, wear > 1 is capped at 1. Upstream: Nereziel/cs2-WeaponPaints#532.
        private static float ClampWear(float wear)
	{
		if (wear <= 0f) return 0.001f;
		return wear > 1f ? 1f : wear;
	}

        // [min, max] a weapon's wear is drawn within: the skin's real float range from the online
        // catalog when ClampWearToSkinRange is on and the range is known, otherwise ClampWear's.
        internal static (float Min, float Max) RenderWearBounds(int weaponDefIndex, int paint)
        {
            if (Instance.Config.Additional.ClampWearToSkinRange
                && SkinFloatRange.TryGetValue((weaponDefIndex, paint), out var range) && range.Max > range.Min)
                return (Math.Max(range.Min, 0.001f), Math.Min(range.Max, 1f));
            return (0.001f, 1f);
        }

        // The wear actually sent to the client. Applied at render time, so a value stored outside
        // the skin's range (website, old rows, gen codes) is drawn as the nearest real float; the
        // stored value itself is left alone.
        internal static float RenderWear(int weaponDefIndex, int paint, float wear)
        {
            var (min, max) = RenderWearBounds(weaponDefIndex, paint);
            if (!float.IsFinite(wear) || wear <= 0f)
                wear = 0.001f;
            return Math.Clamp(wear, min, max);
        }

        // The wear a weapon WITHOUT stickers is drawn at: the rendered wear moved by a fixed amount
        // that no earlier build ever sent. Builds up to 4.1.8 could leave the client holding a
        // material with decals baked in for the rendered wear itself (and for 0.001 steps around
        // it), and the client keeps those until the game is closed; drawing the clean weapon at
        // exactly that wear showed the old stickers again. 0.0005 apart is known to give the client
        // a new material (the old two-value wear toggle), and .000037 keeps it off every grid the
        // sticker steps have used. Sticker layouts step away from this value, not from the raw one.
        private const float PlainWearShift = 0.000537f;

        internal static float PlainWear(int weaponDefIndex, int paint, float wear)
        {
            float rendered = RenderWear(weaponDefIndex, paint, wear);
            var (min, max) = RenderWearBounds(weaponDefIndex, paint);
            if (rendered + PlainWearShift <= max)
                return rendered + PlainWearShift;
            return rendered - PlainWearShift >= min ? rendered - PlainWearShift : rendered;
        }

        private static bool TryClaimStickerWear(
            Dictionary<(int DefIndex, int Paint, int WearBits), string> owners,
            int weaponDefIndex,
            int paint,
            float candidate,
            float minWear,
            float maxWear,
            string signature,
            out float claimed
        )
        {
            claimed = 0f;
            if (!float.IsFinite(candidate) || candidate < minWear || candidate > maxWear)
                return false;

            // Round before hashing the bits — the caller reaches the same value from either
            // direction and float error would otherwise make two "equal" wears distinct keys.
            candidate = MathF.Round(candidate, 6, MidpointRounding.AwayFromZero);

            var key = (weaponDefIndex, paint, BitConverter.SingleToInt32Bits(candidate));
            if (owners.TryGetValue(key, out var owner) && !string.Equals(owner, signature, StringComparison.Ordinal))
                return false;

            owners[key] = signature;
            claimed = candidate;
            return true;
        }

        // Everything the client bakes into a weapon's composite material. Two weapons that share
        // this string can safely share a wear value; anything else must get its own.
        private const int StickerWearMaxSteps = 999;
        private const int StickerWearBuckets = 64;

        // 1..StickerWearBuckets, the same for a given layout in every process (FNV-1a; string
        // hash codes are randomised per run).
        internal static int StickerWearFirstStep(string signature)
        {
            uint hash = 2166136261;
            foreach (char c in signature)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return 1 + (int)(hash % StickerWearBuckets);
        }

        private static string BuildStickerLayoutSignature(WeaponInfo weaponInfo)
        {
            var signature = new StringBuilder();
            signature
                .Append(weaponInfo.Paint)
                .Append('|')
                .Append(weaponInfo.Seed)
                .Append('|')
                .Append(BitConverter.SingleToInt32Bits(weaponInfo.Wear));

            for (int stickerSlot = 0; stickerSlot < weaponInfo.Stickers.Count; stickerSlot++)
            {
                var sticker = weaponInfo.Stickers[stickerSlot];
                signature
                    .Append('|')
                    .Append(stickerSlot)
                    .Append(':')
                    .Append(sticker.Id)
                    .Append(':')
                    .Append(sticker.Schema)
                    .Append(':')
                    .Append(BitConverter.SingleToInt32Bits(sticker.OffsetX))
                    .Append(':')
                    .Append(BitConverter.SingleToInt32Bits(sticker.OffsetY))
                    .Append(':')
                    .Append(BitConverter.SingleToInt32Bits(sticker.Rotation))
                    .Append(':')
                    .Append(BitConverter.SingleToInt32Bits(sticker.Wear))
                    .Append(':')
                    .Append(BitConverter.SingleToInt32Bits(sticker.Scale));
            }

            return signature.ToString();
        }

        private void SetStickers(CCSPlayerController? player, CBasePlayerWeapon weapon, bool isLegacyModel)
        {
            if (player == null || !player.IsValid)
                return;

            int weaponDefIndex = weapon.AttributeManager.Item.ItemDefinitionIndex;

            if (!TryGetWeaponInfo(player, weaponDefIndex, out var weaponInfo) || weaponInfo == null)
                return;

            WriteStickerAttributes(weapon.AttributeManager.Item, weaponDefIndex, weaponInfo, isLegacyModel);

            if (_temporaryPlayerWeaponWear.TryGetValue(player.Slot, out var playerWear) && playerWear.TryGetValue(weaponDefIndex, out float storedWear))
            {
                weapon.FallbackWear = storedWear;
            }
        }

        // The sticker attributes of one row, written onto any econ item: a held weapon's, or the
        // planted bomb's (planted_c4 is not a weapon — see OnBombPlanted). Split out of SetStickers for
        // that reason only; the body is unchanged.
        // Attribute names per sticker slot, built once: this runs for every stickered weapon on every
        // apply (several per spawn), and interpolating them allocated up to 16 strings per slot each time.
        private const int StickerNameSlots = 5;
        private static readonly string[] StickerIdNames = StickerAttributeNames("id");
        private static readonly string[] StickerSchemaNames = StickerAttributeNames("schema");
        private static readonly string[] StickerOffsetXNames = StickerAttributeNames("offset x");
        private static readonly string[] StickerOffsetYNames = StickerAttributeNames("offset y");
        private static readonly string[] StickerWearNames = StickerAttributeNames("wear");
        private static readonly string[] StickerScaleNames = StickerAttributeNames("scale");
        private static readonly string[] StickerRotationNames = StickerAttributeNames("rotation");

        private static string[] StickerAttributeNames(string suffix)
        {
            var names = new string[StickerNameSlots];
            for (var slot = 0; slot < StickerNameSlots; slot++)
                names[slot] = $"sticker slot {slot} {suffix}";
            return names;
        }

        private static void WriteStickerAttributes(CEconItemView item, int weaponDefIndex, WeaponInfo weaponInfo, bool isLegacyModel)
        {
            // Dual-write to BOTH attribute lists. Stickers written only to NetworkedDynamicAttributes
            // get dropped when UpdateItemView (CEconItemView::Update) rebuilds the client econ view
            // from AttributeList — the same reason the paint kit is written to both lists above. Without
            // this, stickers don't render on the live !sticker apply (kill+regive runs UpdateItemView).
            var networked = item.NetworkedDynamicAttributes.Handle;
            var attributeList = item.AttributeList.Handle;

            // When at least one real sticker is present we SKIP empty slots (do not write id 0):
            // writing id 0 to unused slots disrupts the compositor and drops an animated foil/holo
            // sticker in another slot. But when the list is ALL empty (a full clear) we DO write
            // id 0 to every slot — that's what invalidates the client's cached paint composite so
            // the old baked decals actually disappear (the paintkit is unchanged, so without this
            // the client reuses the stale composite that still has the stickers baked in).
            bool anyReal = weaponInfo.Stickers.Any(s => s.Id != 0);

            for (int stickerSlot = 0; stickerSlot < weaponInfo.Stickers.Count && stickerSlot < StickerNameSlots; stickerSlot++)
            {
                var sticker = weaponInfo.Stickers[stickerSlot];

                if (sticker.Id == 0)
                {
                    if (!anyReal)
                    {
                        CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerIdNames[stickerSlot], ViewAsFloat(0));
                        CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerIdNames[stickerSlot], ViewAsFloat(0));
                    }
                    continue;
                }

                // Write the id by absolute slot index (0-4). The list is slot-indexed.
                CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerIdNames[stickerSlot], ViewAsFloat(sticker.Id));
                CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerIdNames[stickerSlot], ViewAsFloat(sticker.Id));

                // Custom placement (offset x/y + schema). Only written when the row names a home
                // (schema != 0) or carries an offset — a sticker with neither is left at the model's
                // native per-slot anchor (writing 0/0 for every sticker used to bunch them onto one
                // spot). A named home with offset 0/0 puts the sticker exactly on that home: the
                // website's "next place" button. schema must be non-zero for the engine to honour
                // the offset; default to 1 when the DB value is 0 but an offset is present.
                //
                // Fifth-slot exception: 29 of the 69 weapon+mesh variants author only four sticker
                // homes, so slot 4 left on its own anchor points at a home that does not exist and the
                // engine skips it (zero baked scale). StickerAnchors is the measured table of which
                // authored home slot 4 borrows on those variants, and by how far to shift from it. A row
                // that already names its own anchor (schema != 0) wins outright — a site doing the shift
                // itself writes pre-shifted offsets, and adding the delta again would double-shift. The
                // table is only consulted when the column says nothing, and returns null for every other
                // slot / weapon / variant, so nothing else moves.
                float stickerOffsetX = sticker.OffsetX;
                float stickerOffsetY = sticker.OffsetY;
                uint schema = sticker.Schema;
                bool anchored = false;

                if (schema == 0 && StickerAnchors.For(weaponDefIndex, isLegacyModel, stickerSlot) is { } borrowed)
                {
                    schema = borrowed.Anchor;
                    stickerOffsetX += borrowed.Dx;
                    stickerOffsetY += borrowed.Dy;
                    anchored = true; // has no native home to be left alone at — write even at 0,0
                }

                if (anchored || schema != 0 || stickerOffsetX != 0f || stickerOffsetY != 0f)
                {
                    if (schema == 0) schema = 1u;
                    CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerSchemaNames[stickerSlot], ViewAsFloat(schema));
                    CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerOffsetXNames[stickerSlot], stickerOffsetX);
                    CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerOffsetYNames[stickerSlot], stickerOffsetY);
                    CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerSchemaNames[stickerSlot], ViewAsFloat(schema));
                    CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerOffsetXNames[stickerSlot], stickerOffsetX);
                    CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerOffsetYNames[stickerSlot], stickerOffsetY);
                }
                float scale = sticker.Scale <= 0f ? 1f : sticker.Scale;
                CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerWearNames[stickerSlot], sticker.Wear);
                CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerScaleNames[stickerSlot], scale);
                CAttributeListSetOrAddAttributeValueByName.Invoke(networked, StickerRotationNames[stickerSlot], sticker.Rotation);
                CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerWearNames[stickerSlot], sticker.Wear);
                CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerScaleNames[stickerSlot], scale);
                CAttributeListSetOrAddAttributeValueByName.Invoke(attributeList, StickerRotationNames[stickerSlot], sticker.Rotation);
            }
        }

        private void SetKeychain(CCSPlayerController? player, CBasePlayerWeapon weapon)
        {
            if (player == null || !player.IsValid)
                return;

            int weaponDefIndex = weapon.AttributeManager.Item.ItemDefinitionIndex;

            if (!TryGetWeaponInfo(player, weaponDefIndex, out var value) || value?.KeyChain == null || value.KeyChain.Id == 0)
                return;

            var keyChain = value.KeyChain;

            // Dual-write to both attribute lists so UpdateItemView doesn't drop the keychain
            // (see SetStickers for the rationale).
            var networked = weapon.AttributeManager.Item.NetworkedDynamicAttributes.Handle;
            var attributeList = weapon.AttributeManager.Item.AttributeList.Handle;
            foreach (var handle in new[] { networked, attributeList })
            {
                CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 id", ViewAsFloat(keyChain.Id));
                // The offset is a model-space point, not a displacement from the charm attachment.
                // 0;0;0 means "never placed" (in-game picks, column default): inspect links omit the
                // fields and the engine hangs the charm on the weapon's keychain attachment. Writing
                // the zeros instead hangs it off the model origin (by the grip on the AK).
                if (keyChain.OffsetX != 0f || keyChain.OffsetY != 0f || keyChain.OffsetZ != 0f)
                {
                    CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 offset x", keyChain.OffsetX);
                    CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 offset y", keyChain.OffsetY);
                    CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 offset z", keyChain.OffsetZ);
                }
                CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 seed", ViewAsFloat(keyChain.Seed));
                // Charm rotation (degrees): initial orientation of the hook; Source 2 physics
                // then swings the pendant freely.
                CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 rotation", keyChain.Rotation);
                // Sticker-slab charms draw this sticker on the slab; highlight charms play this reel.
                if (keyChain.Sticker != 0)
                    CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 sticker", ViewAsFloat(keyChain.Sticker));
                if (keyChain.Highlight != 0)
                    CAttributeListSetOrAddAttributeValueByName.Invoke(handle, "keychain slot 0 highlight", ViewAsFloat(keyChain.Highlight));
            }
        }

        // Returns a "slotN" command that switches the player back to whatever they had drawn,
        // or null when no active weapon can be determined. Used after refresh paths that
        // forcibly re-equip the knife (slot3) so the player doesn't lose their drawn weapon.
        private static string? GetActiveWeaponSlotCommand(CCSPlayerController player)
        {
            var pawn = player.PlayerPawn.Value;
            var active = pawn?.WeaponServices?.ActiveWeapon.Value;
            if (active == null || !active.IsValid)
                return null;

            var name = active.DesignerName;
            if (string.IsNullOrEmpty(name))
                return null;

            // Slots: 1=primary, 2=secondary, 3=knife, 4=grenades, 5=c4. Taser shares the
            // pistol slot (slot2) — the engine maps "use weapon_taser" to slot2 internally.
            return name switch
            {
                "weapon_c4" => "slot5",
                "weapon_hegrenade" or "weapon_flashbang" or "weapon_smokegrenade" or "weapon_decoy" or "weapon_molotov" or "weapon_incgrenade" => "slot4",
                "weapon_taser" => "slot2",
                "weapon_deagle"
                or "weapon_elite"
                or "weapon_fiveseven"
                or "weapon_glock"
                or "weapon_hkp2000"
                or "weapon_p250"
                or "weapon_usp_silencer"
                or "weapon_cz75a"
                or "weapon_revolver"
                or "weapon_tec9" => "slot2",
                var n when n.StartsWith("weapon_knife", StringComparison.Ordinal) || n == "weapon_bayonet" => "slot3",
                _ => "slot1",
            };
        }

        private void RestoreActiveWeaponSlot(CCSPlayerController player, string? activeSlotCommand)
        {
            if (string.IsNullOrEmpty(activeSlotCommand))
                return;

            AddTimer(
                0.05f,
                () =>
                {
                    try
                    {
                        if (Utility.IsPlayerValid(player) && player.PawnIsAlive)
                            player.ExecuteClientCommand(activeSlotCommand);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning("RestoreActiveWeaponSlot failed: {Message}", ex.Message);
                    }
                },
                TimerFlags.STOP_ON_MAPCHANGE
            );
        }

        // Forces CS2 to re-publish item attributes after we mutate them. Wrapped in try/catch
        // because the gamedata signature can drift on CS2 updates — if the function pointer is
        // null or the signature mismatches, we still want the surrounding glove logic to run.
        private void UpdateGloveItemView(CEconItemView item, int slot)
        {
            try
            {
                UpdateItemView.Invoke(item.Handle, nint.Zero);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    "UpdateItemView failed (slot {Slot}, def {DefinitionIndex}): {Message}",
                    slot, item.ItemDefinitionIndex, ex.Message
                );
            }
        }

        // Detaches all wearable entities from the pawn. CS2 doesn't auto-detach the previous
        // glove wearable when ItemDefinitionIndex changes — without this, switching glove
        // types mid-life leaves a "ghost glove" rendered alongside the new one.
        private static void RemovePlayerWearables(CCSPlayerPawn pawn)
        {
            foreach (var wearableHandle in pawn.MyWearables)
            {
                if (!wearableHandle.IsValid || wearableHandle.Value == null || !wearableHandle.Value.IsValid)
                    continue;
                wearableHandle.Value.Remove();
            }
        }

        private static void GiveKnifeToPlayer(CCSPlayerController? player)
        {
            if (!Instance.Config.Additional.KnifeEnabled || player == null || !player.IsValid)
                return;

            if (PlayerHasKnife(player))
                return;

            // Don't substitute weapon_knife_t for T players — CS2 doesn't accept it as a
            // GiveNamedItem classname here, and downstream code (OnGiveNamedItemPost,
            // WeaponDefindexByName lookups, SubclassChange dual-event flow) is keyed on
            // "weapon_knife". CS2's spawn pipeline applies the team-correct model itself.
            player.GiveNamedItem(CsItem.Knife);
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInventoryServices");
        }

        private static bool PlayerHasKnife(CCSPlayerController? player)
        {
            if (!Instance.Config.Additional.KnifeEnabled)
                return false;

            if (player == null || !player.IsValid || !player.PlayerPawn.IsValid)
            {
                return false;
            }

            if (player.PlayerPawn.Value == null || player.PlayerPawn.Value.WeaponServices == null || player.PlayerPawn.Value.ItemServices == null)
                return false;

            var weapons = player.PlayerPawn.Value.WeaponServices?.MyWeapons;
            if (weapons == null)
                return false;
            foreach (var weapon in weapons)
            {
                if (!weapon.IsValid || weapon.Value == null || !weapon.Value.IsValid)
                    continue;
                if (weapon.Value.DesignerName.Contains("knife") || weapon.Value.DesignerName.Contains("bayonet"))
                {
                    return true;
                }
            }
            return false;
        }

        private void RefreshWeapons(CCSPlayerController? player)
        {
            RefreshWeapons(player, excludeKnife: false);
        }

        private void RefreshSingleWeapon(CCSPlayerController? player, int targetWeaponDefIndex)
        {
            if (!_gBCommandsAllowed)
            {
                return;
            }
            if (player == null || !player.IsValid || player.PlayerPawn.Value == null || (LifeState_t)player.LifeState != LifeState_t.LIFE_ALIVE)
            {
                return;
            }
            if (player.PlayerPawn.Value.WeaponServices == null || player.PlayerPawn.Value.ItemServices == null)
            {
                return;
            }

            var weapons = player.PlayerPawn.Value.WeaponServices.MyWeapons;
            if (weapons.Count == 0)
            {
                return;
            }
            if (player.Team is CsTeam.None or CsTeam.Spectator)
            {
                return;
            }

            string? weaponDesignerName = null;
            int clip1 = 0;
            int reservedAmmo = 0;
            CBasePlayerWeapon? targetWeapon = null;

            foreach (var weapon in weapons)
            {
                if (!weapon.IsValid || weapon.Value == null || !weapon.Value.IsValid || !weapon.Value.DesignerName.Contains("weapon_"))
                    continue;

                // Match by ItemDefinitionIndex
                if (weapon.Value.AttributeManager.Item.ItemDefinitionIndex != targetWeaponDefIndex)
                    continue;

                // If this is a knife, do not kill/regive here. Knife changes are applied in-place.
                if (weapon.Value.DesignerName.Contains("knife") || weapon.Value.DesignerName.Contains("bayonet"))
                {
                    return;
                }

                // Use the correct weapon class name from the defindex mapping instead of the weapon's DesignerName
                // This ensures we give back the correct weapon (e.g., USP-S instead of P2000)
                if (WeaponDefindex.TryGetValue(targetWeaponDefIndex, out var correctWeaponName))
                {
                    weaponDesignerName = correctWeaponName;
                }
                else
                {
                    weaponDesignerName = weapon.Value.DesignerName;
                }
                clip1 = weapon.Value.Clip1;
                reservedAmmo = weapon.Value.ReserveAmmo[0];
                targetWeapon = weapon.Value;
                break;
            }

            if (weaponDesignerName == null || targetWeapon == null)
            {
                return;
            }

            // Kill the weapon
            targetWeapon.AddEntityIOEvent("Kill", targetWeapon, null, "", 0.1f);

            AddTimer(
                0.25f,
                () =>
                {
                    if (!_gBCommandsAllowed)
                        return;
                    if (player == null || !player.IsValid || player.PlayerPawn.Value == null)
                        return;

                    try
                    {
                        var newWeapon = new CBasePlayerWeapon(player.GiveNamedItem(weaponDesignerName));
                        Server.NextFrame(() =>
                        {
                            try
                            {
                                if (newWeapon != null && newWeapon.IsValid)
                                {
                                    newWeapon.Clip1 = clip1;
                                    newWeapon.ReserveAmmo[0] = reservedAmmo;
                                    IncrementWearForWeaponWithStickers(player, newWeapon);
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.LogWarning("Error setting ammo on refreshed weapon: " + ex.Message);
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning("Error refreshing single weapon: " + ex.Message);
                    }
                },
                TimerFlags.STOP_ON_MAPCHANGE
            );
        }

        // Apply gun skins/stickers/keychains to the weapons the player ALREADY holds, in place —
        // no kill+regive, so no visible weapon flicker. On spawn the engine's give-loop already
        // handed the player their weapons (and the OnGiveNamedItemPost/OnEntityCreated dual-event
        // skinned them if data was ready); re-giving every gun via RefreshWeapons just to skin them
        // made them drop+reappear a second time. This re-applies over the existing entities instead,
        // which also covers servers where the give-events didn't land (GivePlayerWeaponSkin is the
        // same call OnEntityCreated makes). Knives still need RefreshKnife because swapping the knife
        // model is a subclass/model change, not a plain attribute write.
        private void ApplyGunSkinsInPlace(CCSPlayerController? player)
        {
            if (!_gBCommandsAllowed)
                return;
            if (player == null || !player.IsValid || player.PlayerPawn.Value == null || (LifeState_t)player.LifeState != LifeState_t.LIFE_ALIVE)
                return;
            if (player.PlayerPawn.Value.WeaponServices == null)
                return;
            if (player.Team is CsTeam.None or CsTeam.Spectator)
                return;

            // Same graveyard guard as RefreshWeapons: don't touch weapon entities while the pawn is
            // still at the pre-spawn origin, or the engine snapshots them at an invalid cell.
            var origin = player.PlayerPawn.Value.AbsOrigin;
            if (origin == null || origin.Z < -16000f)
                return;

            foreach (var weapon in player.PlayerPawn.Value.WeaponServices.MyWeapons)
            {
                if (!weapon.IsValid || weapon.Value == null || !weapon.Value.IsValid)
                    continue;
                var designerName = weapon.Value.DesignerName;
                if (!designerName.Contains("weapon_"))
                    continue;
                if (designerName.Contains("knife") || designerName.Contains("bayonet"))
                    continue;

                GivePlayerWeaponSkin(player, weapon.Value);
            }
        }

        // Re-applies the player's C4 row onto the bomb they carry, in place. The C4 must never go
        // through RefreshWeapons' kill+regive (it only regives rifle/pistol gear slots anyway, and
        // killing the bomb would take it out of the round), so a live sticker/charm change reaches the
        // bomb this way. The wear bump first: SetStickers re-reads the value it caches, and the new
        // layout gets its own wear so the client re-bakes the decals (see StickerWearStep).
        private void RefreshC4InPlace(CCSPlayerController? player)
        {
            if (!_gBCommandsAllowed)
                return;
            if (player == null || !player.IsValid || player.PlayerPawn.Value?.WeaponServices == null || !player.PawnIsAlive)
                return;

            foreach (var handle in player.PlayerPawn.Value.WeaponServices.MyWeapons)
            {
                var weapon = handle.Value;
                if (weapon == null || !weapon.IsValid || weapon.AttributeManager?.Item == null)
                    continue;
                if (weapon.AttributeManager.Item.ItemDefinitionIndex != C4DefIndex)
                    continue;

                try
                {
                    IncrementWearForWeaponWithStickers(player, weapon);
                    GivePlayerWeaponSkin(player, weapon);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("RefreshC4InPlace failed: {Message}", ex.Message);
                }
            }
        }

        private const ushort TaserDefindex = 31;

        private void RefreshWeapons(CCSPlayerController? player, bool excludeKnife)
        {
            if (!_gBCommandsAllowed)
                return;
            if (player == null || !player.IsValid || player.PlayerPawn.Value == null || (LifeState_t)player.LifeState != LifeState_t.LIFE_ALIVE)
                return;
            if (player.PlayerPawn.Value.WeaponServices == null || player.PlayerPawn.Value.ItemServices == null)
                return;

            // Skip while the pawn is still at the engine graveyard origin (pre-spawn teleport
            // window). Killing/regiving weapons now forces a network snapshot of the pawn at an
            // invalid cell -> "m_vecOrigin ... cell 0 is outside of cell bounds" spam. The 0.15s
            // OnPlayerSpawn timer re-runs this once the pawn has been placed at its spawn point.
            var origin = player.PlayerPawn.Value.AbsOrigin;
            if (origin == null || origin.Z < -16000f)
                return;

            // Coalesce: a second full kill+regive cycle inside the ~0.23s window of the first one
            // races it (duplicated weapons, doubled origin spam). Drop the overlapping caller.
            int slot = player.Slot;
            var now = DateTime.UtcNow;
            if (_lastWeaponRefresh.TryGetValue(slot, out var last) && (now - last).TotalSeconds < 0.5)
                return;
            _lastWeaponRefresh[slot] = now;

            var weapons = player.PlayerPawn.Value.WeaponServices.MyWeapons;

            if (weapons.Count == 0)
                return;
            if (player.Team is CsTeam.None or CsTeam.Spectator)
                return;

            // Capture before the kill+regive cycle so we can restore the player's drawn weapon
            // after refresh — without this they end up holding the knife (slot3) every time.
            var activeSlotCommand = GetActiveWeaponSlotCommand(player);

            var hasKnife = false;

            Dictionary<string, List<(int, int)>> weaponsWithAmmo = [];

            foreach (var weapon in weapons)
            {
                if (!weapon.IsValid || weapon.Value == null || !weapon.Value.IsValid || !weapon.Value.DesignerName.Contains("weapon_"))
                    continue;

                CCSWeaponBaseGun gun = weapon.Value.As<CCSWeaponBaseGun>();

                if (weapon.Value.Entity == null)
                    continue;
                if (!weapon.Value.OwnerEntity.IsValid)
                    continue;
                if (gun.Entity == null)
                    continue;
                if (!gun.IsValid)
                    continue;

                try
                {
                    CCSWeaponBaseVData? weaponData = weapon.Value.As<CCSWeaponBase>().VData;

                    if (weaponData == null)
                        continue;

                    // The Zeus sits in the knife gear slot, but it has to be given back like a gun.
                    // Handled as a knife it was only killed (or, with excludeKnife, never got its
                    // new skin), so picking a Zeus skin removed the Zeus.
                    var isTaser = weapon.Value.AttributeManager.Item.ItemDefinitionIndex == TaserDefindex;

                    if (isTaser || weaponData.GearSlot is gear_slot_t.GEAR_SLOT_RIFLE or gear_slot_t.GEAR_SLOT_PISTOL)
                    {
                        if (!WeaponDefindex.TryGetValue(weapon.Value.AttributeManager.Item.ItemDefinitionIndex, out var weaponByDefindex))
                            continue;

                        // Before the ammo is recorded: a `return` here used to skip the regive
                        // timer below, losing every gun already queued for Kill.
                        if (gun.VData == null)
                            continue;

                        int clip1 = weapon.Value.Clip1;
                        int reservedAmmo = weapon.Value.ReserveAmmo[0];

                        if (!weaponsWithAmmo.TryGetValue(weaponByDefindex, out var value))
                        {
                            value = [];
                            weaponsWithAmmo.Add(weaponByDefindex, value);
                        }

                        value.Add((clip1, reservedAmmo));

                        weapon.Value?.AddEntityIOEvent("Kill", weapon.Value, null, "", 0.1f);
                    }

                    if (!isTaser && weaponData.GearSlot == gear_slot_t.GEAR_SLOT_KNIFE)
                    {
                        // Skip knife refresh if excludeKnife is true
                        if (!excludeKnife)
                        {
                            weapon.Value?.AddEntityIOEvent("Kill", weapon.Value, null, "", 0.1f);
                            hasKnife = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex.Message);
                }
            }

            AddTimer(
                0.23f,
                () =>
                {
                    if (!_gBCommandsAllowed)
                        return;

                    if (player == null || !player.IsValid || !player.PawnIsAlive || player.PlayerPawn.Value == null)
                        return;

                    if (!PlayerHasKnife(player) && hasKnife)
                    {
                        player.GiveNamedItem(CsItem.Knife);
                        player.ExecuteClientCommand("slot3");
                    }

                    foreach (var entry in weaponsWithAmmo)
                    {
                        foreach (var ammo in entry.Value)
                        {
                            var newWeapon = new CBasePlayerWeapon(player.GiveNamedItem(entry.Key));
                            Server.NextFrame(() =>
                            {
                                try
                                {
                                    // Invalid-entity reads/writes crash natively, past the catch.
                                    if (!newWeapon.IsValid || !player.IsValid)
                                        return;

                                    newWeapon.Clip1 = ammo.Item1;
                                    newWeapon.ReserveAmmo[0] = ammo.Item2;

                                    IncrementWearForWeaponWithStickers(player, newWeapon);
                                }
                                catch (Exception ex)
                                {
                                    Logger.LogWarning("Error setting weapon properties: " + ex.Message);
                                }
                            });
                        }
                    }

                    RestoreActiveWeaponSlot(player, activeSlotCommand);
                },
                TimerFlags.STOP_ON_MAPCHANGE
            );
        }

        private void GivePlayerGloves(CCSPlayerController player)
        {
            if (!Utility.IsPlayerValid(player) || (LifeState_t)player.LifeState != LifeState_t.LIFE_ALIVE)
                return;

            CCSPlayerPawn? pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid)
                return;

            // Ensure player is on a valid team before glove logic
            if (player.Team is CsTeam.None or CsTeam.Spectator)
                return;

            // Capture the active draw before the bodygroup toggle / glove apply so we can
            // restore the player's drawn weapon at the end of the inner timer instead of
            // letting the model refresh leave them on a different slot.
            var activeSlotCommand = GetActiveWeaponSlotCommand(player);

            try
            {
                // Do NOT capture pawn.EconGloves here — CEconItemView is a direct reference
                // into native CS2 memory. If the pawn is re-initialized or the model is reset
                // between now and when the timer fires, the pointer becomes stale and reading
                // its Handle throws AccessViolationException (a Corrupted State Exception that
                // cannot be caught by try/catch). Re-fetch it inside the callback instead.
                // Resolve the plugin glove before touching the econ item: wiping first destroyed the
                // networked attributes of a player's own inventory gloves when they had no plugin
                // glove — the owner still saw them client side, everyone else saw default hands.
                if (!TryResolvePluginGlove(player, out _, out _))
                {
                    // No plugin glove ("Gloves | Default"). The pawn survives the respawn with the
                    // agent's own hands still hidden from an earlier custom glove, which leaves empty
                    // sleeves. Show them again, but only when the pawn has no econ glove at all, so
                    // inventory gloves keep the hands hidden.
                    var ownItem = pawn.EconGloves;
                    if (ownItem == null || ownItem.Handle == IntPtr.Zero)
                        return;

                    // The pawn also keeps a glove the plugin wrote earlier. With the selection gone
                    // (removed on the website, then a reload or respawn) it has to be taken off
                    // here. Only once the player's data has loaded: before that an empty selection
                    // just means "not known yet".
                    if (IsPluginGlove(ownItem.ItemDefinitionIndex, ownItem.AccountID))
                    {
                        if (IsPlayerDataReady(player.Slot))
                            RestorePlayerDefaultGloves(player);
                        return;
                    }

                    if (ownItem.ItemDefinitionIndex == 0)
                        ShowAgentDefaultHands(pawn);
                    return;
                }

                {
                    CEconItemView earlyItem = pawn.EconGloves;
                    if (earlyItem == null || earlyItem.Handle == IntPtr.Zero)
                        return;
                    earlyItem.NetworkedDynamicAttributes.Attributes.RemoveAll();
                    earlyItem.AttributeList.Attributes.RemoveAll();
                }

                // No "lastinv" trigger here — it created a transient weapon-switch on every
                // glove apply, accumulating entities on long-running workshop maps and slowing
                // Q-Q switching. UpdateItemView (called inside the inner timer) re-publishes
                // the item view authoritatively, so the workaround is no longer needed.
                Instance.AddTimer(
                    0.08f,
                    () =>
                    {
                        try
                        {
                            if (!player.IsValid)
                                return;

                            if (!player.PawnIsAlive)
                                return;

                            // Ensure player is on a valid team
                            if (player.Team is CsTeam.None or CsTeam.Spectator)
                                return;

                            if (!TryResolvePluginGlove(player, out var gloveId, out var weaponInfo))
                                return;

                            // Re-fetch the pawn and EconGloves fresh — do not use any pointer
                            // captured from the outer scope, as it may have been freed by now.
                            CCSPlayerPawn? timerPawn = player.PlayerPawn.Value;
                            if (timerPawn == null || !timerPawn.IsValid)
                                return;

                            CEconItemView item = timerPawn.EconGloves;
                            if (item == null || item.Handle == IntPtr.Zero)
                                return;

                            // Switching to a different glove type? Detach the previous wearable
                            // first so the engine doesn't render both side-by-side ("ghost gloves").
                            // Skip when ItemDefinitionIndex is 0 (no current gloves) or already
                            // matches (just a paint update on the same glove type).
                            if (item.ItemDefinitionIndex != 0 && item.ItemDefinitionIndex != gloveId)
                            {
                                RemovePlayerWearables(timerPawn);
                            }

                            item.ItemDefinitionIndex = gloveId;

                            UpdatePlayerEconItemId(item);

                            item.NetworkedDynamicAttributes.Attributes.RemoveAll();
                            CAttributeListSetOrAddAttributeValueByName.Invoke(item.NetworkedDynamicAttributes.Handle, "set item texture prefab", weaponInfo.Paint);
                            CAttributeListSetOrAddAttributeValueByName.Invoke(item.NetworkedDynamicAttributes.Handle, "set item texture seed", weaponInfo.Seed);
                            CAttributeListSetOrAddAttributeValueByName.Invoke(item.NetworkedDynamicAttributes.Handle, "set item texture wear", RenderWear(gloveId, weaponInfo.Paint, weaponInfo.Wear));

                            item.AttributeList.Attributes.RemoveAll();
                            CAttributeListSetOrAddAttributeValueByName.Invoke(item.AttributeList.Handle, "set item texture prefab", weaponInfo.Paint);
                            CAttributeListSetOrAddAttributeValueByName.Invoke(item.AttributeList.Handle, "set item texture seed", weaponInfo.Seed);
                            CAttributeListSetOrAddAttributeValueByName.Invoke(item.AttributeList.Handle, "set item texture wear", RenderWear(gloveId, weaponInfo.Paint, weaponInfo.Wear));

                            item.Initialized = true;

                            // Authoritative re-publish via the engine's CEconItemView::Update.
                            // No "lastinv" toggle — it caused entity accumulation on workshop
                            // maps. The bodygroup flip is kept as a lightweight model nudge
                            // (just sets a network var, no entity churn) for the rare glove+
                            // agent combinations where UpdateItemView alone doesn't redraw.
                            UpdateGloveItemView(item, player.Slot);
                            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInventoryServices");

                            SetBodygroup(timerPawn, GloveBodygroup, 0);
                            AddTimer(0.2f, () =>
                            {
                                HideDefaultHandsIfGloved(timerPawn);
                            }, TimerFlags.STOP_ON_MAPCHANGE);

                            RestoreActiveWeaponSlot(player, activeSlotCommand);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogWarning("GivePlayerGloves bodygroup refresh failed: {Message}", ex.Message);
                        }
                    },
                    TimerFlags.STOP_ON_MAPCHANGE
                );
            }
            catch (Exception ex)
            {
                Logger.LogWarning("GivePlayerGloves failed: {Message}", ex.Message);
            }
        }

        // The plugin glove (def index + painted WeaponInfo) for the player's current team, or false
        // when the plugin has nothing to apply and the pawn's own gloves must be left alone.
        private static bool TryResolvePluginGlove(CCSPlayerController player, out ushort gloveId, out WeaponInfo weaponInfo)
        {
            gloveId = 0;
            weaponInfo = null!;

            if (!GPlayersGlove.TryGetValue(player.Slot, out var gloveInfo) || !gloveInfo.TryGetValue(player.Team, out gloveId) || gloveId == 0)
                return false;
            if (!HasChangedPaint(player, gloveId, out var info) || info == null)
                return false;

            weaponInfo = info;
            return true;
        }

        // First-write-wins snapshot of the player's server-assigned gloves for the current
        // team. Safe to call repeatedly — the per-team key is only populated once. Must be
        // called before any custom glove override mutates pawn.EconGloves.
        private static void CacheCurrentNativeGloveSnapshot(CCSPlayerController player, CCSPlayerPawn pawn)
        {
            if (player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                return;

            var snapshotsByTeam = GPlayersNativeGlove.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, NativeGloveSnapshot>());
            if (snapshotsByTeam.ContainsKey(player.Team))
                return;

            var item = pawn.EconGloves;
            if (item == null || item.Handle == IntPtr.Zero)
                return;

            // The pawn can already wear a plugin glove here (applied at spawn from the DB, kept
            // across respawns). That is not the native glove; don't lock it in as one.
            if (IsPluginGlove(item.ItemDefinitionIndex, item.AccountID))
                return;

            snapshotsByTeam[player.Team] = new NativeGloveSnapshot
            {
                ItemDefinitionIndex = item.ItemDefinitionIndex,
                EntityQuality = item.EntityQuality,
                EntityLevel = item.EntityLevel,
                ItemID = item.ItemID,
                ItemIDHigh = item.ItemIDHigh,
                ItemIDLow = item.ItemIDLow,
                AccountID = item.AccountID,
                InventoryPosition = item.InventoryPosition,
                Initialized = item.Initialized,
                CustomName = item.CustomName ?? string.Empty,
                CustomNameOverride = item.CustomNameOverride ?? string.Empty,
            };
        }

        // Inventory gloves carry the owner's AccountID; gloves the plugin writes never set it.
        // A glove item with a def index but no account is therefore one the plugin applied.
        private static bool IsPluginGlove(ushort itemDefinitionIndex, uint accountId) =>
            itemDefinitionIndex != 0 && accountId == 0;

        private void RestorePlayerDefaultGloves(CCSPlayerController player)
        {
            if (!Utility.IsPlayerValid(player) || player.PlayerPawn.Value == null)
                return;

            var pawn = player.PlayerPawn.Value;
            CEconItemView item = pawn.EconGloves;
            if (item == null || item.Handle == IntPtr.Zero)
                return;

            item.NetworkedDynamicAttributes.Attributes.RemoveAll();
            item.AttributeList.Attributes.RemoveAll();

            // A snapshot of a plugin glove (taken before the guard in CacheCurrentNativeGloveSnapshot
            // existed) would restore a paintless glove: invisible hands. Treat it as no snapshot.
            if (GPlayersNativeGlove.TryGetValue(player.Slot, out var snapshotsByTeam) &&
                snapshotsByTeam.TryGetValue(player.Team, out var snapshot) &&
                !IsPluginGlove(snapshot.ItemDefinitionIndex, snapshot.AccountID))
            {
                item.ItemDefinitionIndex = snapshot.ItemDefinitionIndex;
                item.EntityQuality = snapshot.EntityQuality;
                item.EntityLevel = snapshot.EntityLevel;
                item.ItemID = snapshot.ItemID;
                item.ItemIDHigh = snapshot.ItemIDHigh;
                item.ItemIDLow = snapshot.ItemIDLow;
                item.AccountID = snapshot.AccountID;
                item.InventoryPosition = snapshot.InventoryPosition;
                item.CustomName = snapshot.CustomName;
                item.CustomNameOverride = snapshot.CustomNameOverride;
                item.Initialized = snapshot.Initialized || snapshot.ItemDefinitionIndex != 0 || snapshot.ItemID != 0;
            }
            else
            {
                // No snapshot captured (player never had custom gloves applied this session,
                // or joined as spectator) — fall back to zeroing the slot so the engine drops
                // to whatever the map/agent default would assign next render.
                item.ItemDefinitionIndex = 0;
                item.ItemID = 0;
                item.ItemIDHigh = 0;
                item.ItemIDLow = 0;
                item.Initialized = false;
            }

            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInventoryServices");
            TouchGloveState(pawn);

            // Only when no econ glove remains: an inventory glove restored from the snapshot keeps
            // the hands hidden.
            if (item.ItemDefinitionIndex == 0)
                ShowAgentDefaultHands(pawn);
        }

        // Bodygroup on agent models that switches the built-in hands on and off. Choices:
        // 0 thirdperson_default, 1 thirdperson_hide_default_gloves, 2 firstperson_default,
        // 3 firstperson_hide_default_gloves. CT models list "defusekit" before it, so the mesh group
        // mask bits differ per model: always go through the "SetBodygroup" input, never the raw mask.
        private const string GloveBodygroup = "first_or_third_person";

        // The built-in hands stay hidden after a plugin glove is removed mid-life or the pawn
        // respawns without one (empty sleeves), so show them again.
        private void ShowAgentDefaultHands(CCSPlayerPawn pawn)
        {
            ApplyDefaultHands(pawn);
            // The model refresh from TouchGloveState hides the hands again 0.2s later; apply once more.
            AddTimer(0.3f, () => ApplyDefaultHands(pawn), TimerFlags.STOP_ON_MAPCHANGE);
        }

        private static void ApplyDefaultHands(CCSPlayerPawn pawn)
        {
            if (!pawn.IsValid || pawn.EconGloves.ItemDefinitionIndex != 0)
                return;

            SetBodygroup(pawn, GloveBodygroup, 0);
        }

        // SetModel resets the bodygroups of the pawn: the built-in hands come back and cover the
        // glove. Put the glove state back once the new model is in place. A plugin glove gets the
        // full apply, an inventory glove only needs the hands hidden again.
        private void RestoreGlovesAfterModelChange(CCSPlayerController player)
        {
            if (!Config.Additional.GloveEnabled)
                return;

            AddTimer(0.1f, () =>
            {
                try
                {
                    if (!Utility.IsPlayerValid(player) || !player.PawnIsAlive)
                        return;

                    if (TryResolvePluginGlove(player, out _, out _))
                    {
                        GivePlayerGloves(player);
                        return;
                    }

                    var pawn = player.PlayerPawn.Value;
                    if (pawn == null || !pawn.IsValid)
                        return;

                    var item = pawn.EconGloves;
                    if (item != null && item.Handle != IntPtr.Zero && item.ItemDefinitionIndex != 0)
                        SetBodygroup(pawn, GloveBodygroup, 1);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("RestoreGlovesAfterModelChange failed: {Message}", ex.Message);
                }
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        // Nudges the engine to re-render gloves without a full respawn: bumps
        // m_nEconGlovesChanged so CCSPlayerPawn re-publishes the slot, then flips the
        // first/third-person bodygroup (same trick GivePlayerGloves uses for paint redraws).
        private void TouchGloveState(CCSPlayerPawn pawn)
        {
            unchecked
            {
                pawn.EconGlovesChanged++;
            }
            Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_nEconGlovesChanged");
            SetBodygroup(pawn, GloveBodygroup, 0);
            AddTimer(0.2f, () =>
            {
                HideDefaultHandsIfGloved(pawn);
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        // Second half of the bodygroup nudge. The glove can be gone again by the time it runs
        // ("Gloves | Default" picked in between); hiding the hands then leaves empty sleeves.
        private static void HideDefaultHandsIfGloved(CCSPlayerPawn pawn)
        {
            if (!pawn.IsValid)
                return;

            var item = pawn.EconGloves;
            if (item == null || item.Handle == IntPtr.Zero || item.ItemDefinitionIndex == 0)
                return;

            SetBodygroup(pawn, GloveBodygroup, 1);
        }

        private bool IsPlayerDataReady(int slot) =>
            _weaponDataReady.TryGetValue(slot, out var ready) && ready;

        private static int GetRandomPaint(int defindex)
        {
            if (SkinsList.Count == 0)
                return 0;

            Random rnd = new Random();

            // Filter weapons by the provided defindex
            var filteredWeapons = SkinsList.Where(w => w["weapon_defindex"]?.ToString() == defindex.ToString()).ToList();

            if (filteredWeapons.Count == 0)
                return 0;

            var randomWeapon = filteredWeapons[rnd.Next(filteredWeapons.Count)];

            return int.TryParse(randomWeapon["paint"]?.ToString(), out var paintValue) ? paintValue : 0;
        }

        //xstage idea on css discord
        public static void SubclassChange(CBasePlayerWeapon weapon, ushort itemD)
        {
            weapon.AcceptInput("ChangeSubclass", value: itemD.ToString());
        }

        public static void SetBodygroup(CCSPlayerPawn pawn, string group, int value)
        {
            // IsValid check before AcceptInput — native call, AccessViolationException
            // cannot be caught by try/catch.
            if (pawn == null || !pawn.IsValid)
                return;
            pawn.AcceptInput("SetBodygroup", value: $"{group},{value}");
        }

        private void UpdateWeaponMeshGroupMask(CBaseEntity weapon, bool isLegacy = false)
        {
            // IsValid must be checked before CBodyComponent access AND before AcceptInput.
            // SceneNode != null only verifies the managed wrapper — it does not guarantee
            // the underlying native pointer is still live. AcceptInput is a native call
            // and AccessViolationException on a freed weapon cannot be caught by try/catch.
            if (weapon == null || !weapon.IsValid)
                return;
            if (weapon.CBodyComponent?.SceneNode == null)
                return;
            if (!weapon.IsValid)
                return;

            weapon.AcceptInput("SetBodygroup", value: $"body,{(isLegacy ? 1 : 0)}");
        }

        private void UpdatePlayerWeaponMeshGroupMask(CCSPlayerController player, CBasePlayerWeapon weapon, bool isLegacy)
        {
            // weapon_c4.vmdl has no mesh groups (no "body" group to set, no legacy mesh to pick), so
            // the bomb always keeps its one hd mesh.
            if (weapon.AttributeManager.Item.ItemDefinitionIndex == C4DefIndex)
                return;

            UpdateWeaponMeshGroupMask(weapon, isLegacy);
        }

        private static void GivePlayerAgent(CCSPlayerController player)
        {
            // Spectators and unassigned players have no agent; the T model must not land on them.
            if (player.TeamNum is not (2 or 3))
                return;

            // No entry counts as "Agent | Default" once the player's data has loaded: a reload drops
            // the entry of a player who removed the agent while the pawn still wears it. Before the
            // first load (connect, hot reload) a missing entry only means "not known yet".
            var hasEntry = GPlayersAgent.TryGetValue(player.Slot, out var value);

            var model = player.TeamNum == 3 ? value.CT : value.T;
            if (string.IsNullOrEmpty(model) || model == "null")
            {
                if (hasEntry || Instance.IsPlayerDataReady(player.Slot))
                    RestoreDefaultAgent(player);
                return;
            }

            // Only load models that came from the agents catalog — untrusted paths could cause issues.
            if (!AgentsModelSet.Contains(model))
            {
                Instance.Logger.LogWarning("Rejected agent model not in catalog: {Model}", model);
                return;
            }

            if (player.PlayerPawn.Value == null)
                return;

            try
            {
                Server.NextFrame(() =>
                {
                    // The pawn can be gone a frame later (disconnect, death, team switch). A dead
                    // player gets the agent on the next spawn instead of on the corpse.
                    if (!player.IsValid || !player.PawnIsAlive)
                        return;

                    var pawn = player.PlayerPawn.Value;
                    if (pawn == null || !pawn.IsValid)
                        return;

                    // Last chance to learn the map default: the pawn still wears a non-plugin model
                    // right before the first override (covers players whose spawn capture missed it).
                    var currentModel = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState.ModelName.ToString();
                    if (!string.IsNullOrEmpty(currentModel) && currentModel.Contains('/') && currentModel.EndsWith(".vmdl") &&
                        !IsPluginAppliedAgent(player.Slot, currentModel))
                    {
                        OriginalPawnModel[player.Slot] = currentModel;
                        OriginalPawnCharacter[player.Slot] = new AgentCharacter(
                            pawn.CharacterDefIndex, player.PawnCharacterDefIndex, pawn.StrVOPrefix ?? "", pawn.HasFemaleVoice);
                    }

                    var appliedModel = $"agents/models/{model}.vmdl";
                    // The pawn keeps its model across respawns and this runs on every spawn, refresh
                    // and menu pick. Setting the same model again only resets the bodygroups (hands
                    // over the glove), so skip it.
                    if (!string.Equals(currentModel, appliedModel, StringComparison.OrdinalIgnoreCase))
                    {
                        pawn.SetModel(appliedModel);
                        Instance.RestoreGlovesAfterModelChange(player);
                    }
                    ApplyAgentCharacter(player, pawn, model);
                    PluginAppliedAgent[player.Slot] = appliedModel;
                });
            }
            catch (Exception ex)
            {
                Instance.Logger.LogWarning("GivePlayerAgent failed: {Message}", ex.Message);
            }
        }

        // "Agent | Default": the pawn keeps the plugin's agent across respawns, so put back the model
        // (and voice) it wore before the first override. Runs from the menu pick, every spawn and
        // every refresh, so a Default picked while dead or loaded from the database lands too.
        // Only the exact model the plugin set is replaced; no hardcoded fallback, default agents
        // differ per map and a model the map did not load renders as an error model.
        private static void RestoreDefaultAgent(CCSPlayerController player)
        {
            if (!PluginAppliedAgent.ContainsKey(player.Slot) || player.PlayerPawn.Value == null)
                return;

            Server.NextFrame(() =>
            {
                try
                {
                    if (!player.IsValid || !player.PawnIsAlive)
                        return;

                    var pawn = player.PlayerPawn.Value;
                    if (pawn == null || !pawn.IsValid)
                        return;

                    // A custom agent picked in the meantime wins.
                    if (GPlayersAgent.TryGetValue(player.Slot, out var agents))
                    {
                        var selected = player.TeamNum == 3 ? agents.CT : agents.T;
                        if (!string.IsNullOrEmpty(selected) && selected != "null")
                            return;
                    }

                    var currentModel = pawn.CBodyComponent?.SceneNode?.GetSkeletonInstance()?.ModelState.ModelName.ToString();
                    if (!IsPluginAppliedAgent(player.Slot, currentModel) ||
                        !OriginalPawnModel.TryGetValue(player.Slot, out var defaultModel))
                        return;

                    pawn.SetModel(defaultModel);
                    PluginAppliedAgent.TryRemove(player.Slot, out _);
                    Instance.RestoreGlovesAfterModelChange(player);
                    if (OriginalPawnCharacter.TryGetValue(player.Slot, out var defaultCharacter))
                        SetPawnCharacter(player, pawn, defaultCharacter);
                }
                catch (Exception ex)
                {
                    Instance.Logger.LogWarning("Default agent restore failed: {Message}", ex.Message);
                }
            });
        }

        // SetModel only swaps the mesh: the game still thinks the player wears the team's default
        // character and plays the generic voice. The character def indexes name the agent, and
        // m_strVOPrefix names its voice bank. Agents without a voice bank keep the team lines.
        private static void ApplyAgentCharacter(CCSPlayerController player, CCSPlayerPawn pawn, string model)
        {
            if (!AgentDefIndexByModel.TryGetValue(model, out var defIndex) || defIndex == 0)
                return;

            AgentCharacter character;
            if (AgentVoicePrefixes.TryGetValue(defIndex, out var voPrefix))
                character = new AgentCharacter(defIndex, defIndex, voPrefix, voPrefix.Contains("fem", StringComparison.OrdinalIgnoreCase));
            else if (OriginalPawnCharacter.TryGetValue(player.Slot, out var original))
                // No voice bank of its own: keep the team's default voice (undoes a voiced agent picked earlier).
                character = original with { CharacterDefIndex = defIndex, PawnCharacterDefIndex = defIndex };
            else
                character = new AgentCharacter(defIndex, defIndex, pawn.StrVOPrefix ?? "", pawn.HasFemaleVoice);

            SetPawnCharacter(player, pawn, character);
        }

        internal static void SetPawnCharacter(CCSPlayerController player, CCSPlayerPawn pawn, AgentCharacter character)
        {
            try
            {
                pawn.CharacterDefIndex = character.CharacterDefIndex;
                Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_nCharacterDefIndex");
                player.PawnCharacterDefIndex = character.PawnCharacterDefIndex;
                Utilities.SetStateChanged(player, "CCSPlayerController", "m_nPawnCharacterDefIndex");

                // items_game.txt encodes the gender in the prefix ("_fem"), so the flag follows it.
                pawn.StrVOPrefix = character.VoPrefix;
                Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_strVOPrefix");
                pawn.HasFemaleVoice = character.FemaleVoice;
                Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_bHasFemaleVoice");
            }
            catch (Exception ex)
            {
                Instance.Logger.LogWarning("Setting agent character {DefIndex} failed: {Message}", character.CharacterDefIndex, ex.Message);
            }
        }

        // "Valve, Counter-Strike 2" — the stock kit a player hears with nothing equipped.
        private const ushort DefaultMusicKitId = 1;

        // "None" (0): the client ignores a switch to kit 0 and keeps playing the last kit,
        // so restore the player's own kit, or the stock Valve CS2 kit when they have none.
        internal static ushort ResolveMusicKitId(int slot, ushort musicId)
        {
            if (musicId != 0)
                return musicId;
            return GPlayersNativeMusic.TryGetValue(slot, out var nativeMusic) && nativeMusic != 0
                ? nativeMusic
                : DefaultMusicKitId;
        }

        private static void GivePlayerMusicKit(CCSPlayerController player)
        {
            if (player.IsBot)
                return;
            // No entry = player never picked a kit: leave whatever the engine assigned.
            // An explicit 0 ("None") still has to run so a previously applied kit is cleared.
            if (!GPlayersMusic.TryGetValue(player.Slot, out var musicInfo) || !musicInfo.TryGetValue(player.Team, out var musicId))
                return;

            if (player.InventoryServices == null)
                return;

            // Snapshot the engine-assigned kit once, before our first override.
            GPlayersNativeMusic.GetOrAdd(player.Slot, _ => (ushort)player.MusicKitID);

            musicId = ResolveMusicKitId(player.Slot, musicId);

            player.MusicKitID = musicId;
            // player.MvpNoMusic = false;
            player.InventoryServices.MusicID = musicId;
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_iMusicKitID");
            // Utilities.SetStateChanged(player, "CCSPlayerController", "m_bMvpNoMusic");
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInventoryServices");
            // player.MusicKitMVPs = musicId;
            // Utilities.SetStateChanged(player, "CCSPlayerController", "m_iMusicKitMVPs");
        }

        private static void GivePlayerPin(CCSPlayerController player)
        {
            if (!GPlayersPin.TryGetValue(player.Slot, out var pinInfo) || !pinInfo.TryGetValue(player.Team, out var pinId) || pinId == 0)
                return;
            if (player.InventoryServices == null)
                return;

            CacheCurrentNativePin(player);
            player.InventoryServices.Rank[5] = (MedalRank_t)pinId;
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInventoryServices");
        }

        // Snapshot the player's server-assigned pin rank exactly once per (slot, team) so we
        // can restore it when the player picks "None" in the pin menu. GetOrAdd ensures the
        // first-seen value wins and is never overwritten by our own custom assignments.
        private static void CacheCurrentNativePin(CCSPlayerController player)
        {
            if (player.InventoryServices == null)
                return;
            var nativePinsByTeam = GPlayersNativePin.GetOrAdd(player.Slot, _ => new ConcurrentDictionary<CsTeam, MedalRank_t>());
            nativePinsByTeam.GetOrAdd(player.Team, _ => player.InventoryServices.Rank[5]);
        }

        private static void RestorePlayerDefaultPin(CCSPlayerController player)
        {
            if (player.InventoryServices == null)
                return;
            if (!GPlayersNativePin.TryGetValue(player.Slot, out var nativePinsByTeam) || !nativePinsByTeam.TryGetValue(player.Team, out var nativePin))
                return;

            player.InventoryServices.Rank[5] = nativePin;
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_pInventoryServices");
        }

        private void GiveOnItemPickup(CCSPlayerController player)
        {
            var pawn = player.PlayerPawn.Value;
            if (pawn == null)
                return;

            var myWeapons = pawn.WeaponServices?.MyWeapons;
            if (myWeapons == null)
                return;

            // Snapshot: the GiveNamedItem calls below grow MyWeapons, which must not happen while
            // enumerating it (the loop would also visit the throwaway USP and the new knife).
            var handles = myWeapons.ToArray();
            var swapped = false;

            foreach (var handle in handles)
            {
                var weapon = handle.Value;

                if (weapon == null || !weapon.IsValid)
                    continue;
                // Null safety check for weapon AttributeManager
                if (weapon.AttributeManager?.Item == null)
                    continue;

                if (!swapped && handles.Length == 1)
                {
                    swapped = true;
                    var newWeapon = new CBasePlayerWeapon(player.GiveNamedItem(CsItem.USP));
                    weapon.AddEntityIOEvent("Kill", weapon, null, "", 0.01f);
                    player.GiveNamedItem(CsItem.Knife);
                    player.ExecuteClientCommand("slot3");
                    if (newWeapon.IsValid)
                        newWeapon.AddEntityIOEvent("Kill", newWeapon, null, "", 0.01f);
                    // The old weapon is being killed — painting it is wasted work.
                    continue;
                }

                GivePlayerWeaponSkin(player, weapon);
            }
        }

        // Mesh variant comes from the catalog's legacy_model. A skin missing from the catalog falls
        // back to legacy, and a new-model skin drawn on the legacy mesh renders scrambled — happens
        // when a collection drops and data/ (or the online catalog) is behind. Warn once per skin.
        private bool IsLegacyModelSkin(int weaponDefIndex, int paintKit)
        {
            if (SkinsLegacyModelIndex.TryGetValue((weaponDefIndex, paintKit), out var legacy))
                return legacy;

            if (paintKit > 0 && MissingSkinsWarned.TryAdd((weaponDefIndex, paintKit), 0))
                Logger.LogWarning(
                    "Skin {Paint} (weapon {DefIndex}) is missing from the skins catalog ({Language}), falling back to the legacy model. Update data/ or enable the online catalog, or it may render with scrambled textures.",
                    paintKit, weaponDefIndex, Config.SkinsLanguage);

            return true;
        }

        private void UpdatePlayerEconItemId(CEconItemView econItemView)
        {
            var itemId = (ulong)System.Threading.Interlocked.Increment(ref _nextItemId);

            econItemView.ItemID = itemId;
            econItemView.ItemIDLow = (uint)(itemId & 0xFFFFFFFF);
            econItemView.ItemIDHigh = (uint)(itemId >> 32);
        }

        private static CCSPlayerController? GetPlayerFromItemServices(CCSPlayer_ItemServices itemServices)
        {
            var pawn = itemServices?.Pawn?.Value;
            if (pawn == null || !pawn.IsValid || !pawn.Controller.IsValid || pawn.Controller.Value == null)
                return null;
            var player = new CCSPlayerController(pawn.Controller.Value.Handle);
            return !Utility.IsPlayerValid(player) ? null : player;
        }

        private static bool HasChangedKnife(CCSPlayerController player, out string? knifeValue)
        {
            knifeValue = null;

            // Check if player has knife info for their slot and team
            if (!GPlayersKnife.TryGetValue(player.Slot, out var knife) || !knife.TryGetValue(player.Team, out var value) || value == "weapon_knife")
                return false;
            knifeValue = value; // Assign the knife value to the out parameter
            return true;
        }

        private static bool HasChangedPaint(CCSPlayerController player, int weaponDefIndex, out WeaponInfo? weaponInfo)
        {
            weaponInfo = null;

            // Check if player has weapons info for their slot and team
            if (!GPlayerWeaponsInfo.TryGetValue(player.Slot, out var teamInfo) || !teamInfo.TryGetValue(player.Team, out var teamWeapons))
            {
                return false;
            }

            // Check if the specified weapon has a paint/skin change
            if (!teamWeapons.TryGetValue(weaponDefIndex, out var value) || value.Paint <= 0)
                return false;

            weaponInfo = value; // Assign the out variable when it exists
            return true;
        }

        // Paint-independent lookup: returns the player's WeaponInfo for this weapon even when
        // the weapon has no custom paint (Paint <= 0). HasChangedPaint deliberately rejects
        // paint-0 entries, but stickers/keychains can exist without a skin ("sticker without
        // skin"), so the sticker/keychain paths must use this instead.
        private static bool TryGetWeaponInfo(CCSPlayerController player, int weaponDefIndex, out WeaponInfo? weaponInfo)
        {
            weaponInfo = null;

            if (!GPlayerWeaponsInfo.TryGetValue(player.Slot, out var teamInfo) || !teamInfo.TryGetValue(player.Team, out var teamWeapons))
                return false;

            if (!teamWeapons.TryGetValue(weaponDefIndex, out var value))
                return false;

            weaponInfo = value;
            return true;
        }

        // True when the player has at least one real sticker or a keychain on this weapon,
        // regardless of whether a custom paint is set. Drives the "apply stickers without a
        // skin" path.
        private static bool HasStickersOrKeychain(CCSPlayerController player, int weaponDefIndex)
        {
            if (!TryGetWeaponInfo(player, weaponDefIndex, out var info) || info == null)
                return false;
            return (info.KeyChain != null && info.KeyChain.Id != 0) || info.Stickers.Any(s => s.Id != 0);
        }

        private static float ViewAsFloat(uint value)
        {
            return BitConverter.Int32BitsToSingle((int)value);
        }
    }
}
