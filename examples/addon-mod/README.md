# An addon in your own mod

A mod can ship quests for itself in its own assets. You don't need to send them to Questline.
They load only when Questline is installed. Without Questline the game skips the folder, so
your mod doesn't depend on it.

This example is a complete content mod. Its one chapter file:

- **adds to a base chapter**: `"extends": "questline:clay-and-fire"` puts its quests on that
  chapter's canvas
- **replaces a base quest**: a quest with the id `questline:fire-pot` takes the place of
  Questline's own. Its page text comes from the block keyed `fire-pot-examplemod`
- **adds a quest**: `cast-pot`, which requires the replaced quest

```
modinfo.json
assets/examplemod/questline/chapters/examplemod-clay-and-fire.json
assets/examplemod/lang/en.json
```

## Domains

Ids without a domain are read as your mod's own. In this mod, `cast-pot` is
`examplemod:cast-pot`, and its title is the lang key `examplemod:cast-pot-title`. Anything of
Questline's has to say so with `questline:`:

- the chapter you `extends`
- the id of a quest you replace
- a quest of Questline's in your `requires`

If you write `"extends": "clay-and-fire"`, the loader looks for `examplemod:clay-and-fire`. It
finds nothing and drops the whole file.

A replaced quest keeps Questline's title. It also keeps none of Questline's later changes to
that quest, because your copy always wins. Replace a quest only when your mod changes the
mechanic that quest teaches.

Chapters are laid out on columns 2 apart and rows 1.5 apart. Open the chapter in the book's
editor (`questline.edit`) to find free space for your quests.

## Checking it

`tools/packcheck` runs every check the server runs. Give it Questline's mod as well as yours
(either may be a folder or a zip), or every `extends` fails. Use `--strict`: without it, a
dropped chapter still exits 0.

```bash
# in a game with your mod and Questline: /questline snapshot
dotnet build tools/packcheck -c Release
dotnet tools/packcheck/bin/Release/net10.0/questline-packcheck.dll \
  --snapshot questline-snapshot.json --game "$VINTAGE_STORY" --strict \
  questline_X.Y.Z.zip yourmod/
```

This example checks clean against Questline 0.14.0:

```
323 quests in 25 chapters: 0 problems, 0 quests disabled
```
