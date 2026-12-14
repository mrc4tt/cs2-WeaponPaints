# Live-test checklist

Features that build and pass unit tests but have not been confirmed on a real CS2 server. Tick them off
on a test server (2+ clients: one to act, one to watch what *others* see), then delete the line.

Setup: fresh `WeaponPaints.zip` → server, `gamedata/weaponpaints.json` in
`addons/counterstrikesharp/gamedata/`, MenuManagerCore installed. Keep the server console open — every
item below should run without a `WeaponPaints` warning/exception.

## Config / startup
- [ ] Old `WeaponPaints.json` (v23/v24, still has `MenuType`) migrates to v26: `MenuType` gone, `DatabaseSslMode: "Preferred"` added, every other
      value kept, DB creds kept, no `.bak` written, log line `Migrated ... from config version 2x to 26`.
- [ ] Creds only in `WeaponPaints.json` (`DatabaseHost`/...) → log `Using SQL config: WeaponPaints.json`.
- [ ] `css_plugins reload WeaponPaints` with players connected: no `UNEXPECTED LONG FRAME DETECTED`,
      skins stay applied, a change made just before the reload is in the DB afterwards.

## WeaponSkins port (2026-10-11)
- [ ] Customize menu after picking a skin (wear / seed / StatTrak / name tag / charm).
- [ ] `!nametag`.
- [ ] `!sticker` browser: tournament → kind → effect, capsules, chat search, "all slots".
- [ ] Charm menu.
- [ ] `!cp` while dead.
- [ ] StatTrak: grenade kill counts to the grenade's weapon, not the held one; count survives a reload.
- [ ] `css_wp_reloadcatalog`.

## Gen command (`!g`)
- [ ] AK-47 slot-4 sticker lands at the right spot (`StickerAnchors.cs`); spot-check 2–3 other weapons —
      if one is off, that row of the table is wrong.

## Fork ports (2026-10-24)
- [ ] Charm placement on AK.
- [ ] Gloves as seen by the *other* client.
- [x] MVP music kit plays (2026-12-13, alone with a bot).
- [ ] `!musicoff` stops the MVP anthem; a second player hears the MVP's kit.
- [ ] Agent voice changes on team switch.
- [ ] Pet hats: attached and scaled right (`Pet hat check` log line).
- [ ] Pet emotes (`!petemote`).

## Sticker Slab in the game menu (2026-12-14)
- [ ] Customize menu → Charm → "Sticker Slab" opens the sticker browser; a pick hangs the slab on
      the weapon with that sticker on it (live, no `!wp`).
- [ ] The charm line of the customize menu reads "Sticker Slab | <sticker>" afterwards, and the row
      keeps it after a reconnect (`weapon_keychain` = `37;…;<sticker>;0`).
- [ ] Chat search inside the slab's browser puts the result on the slab, not on a sticker slot.
- [ ] Picking another sticker for a slab moved from the website keeps its place.
