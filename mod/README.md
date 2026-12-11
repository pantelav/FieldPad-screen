# The "Mighty" SDS FieldPad Tablet — Russian localization

A standalone code mod for **Stationeers** (BepInEx + StationeersLaunchPad) that adds a Russian
dictionary to *The "Mighty" SDS FieldPad Tablet* by **Iwan**
([Workshop 3820568523](https://steamcommunity.com/sharedfiles/filedetails/?id=3820568523)).

The original mod only loads language files from its own folder, so this mod loads its own
`Lang/ru.txt` at runtime through the original's `PadLang.Load("ru", text)` and patches the
text/measure functions. Nothing is written into the original mod's folder — unsubscribing
this mod leaves the original untouched.

## Requirements

- Stationeers with BepInEx and StationeersLaunchPad
- The original tablet mod (hard dependency, `DependsOn WorkshopHandle="3820568523"`)

## Repository layout

| path | what |
| --- | --- |
| `src/` | mod source: `Plugin.cs`, `FieldPadRuTweaks.csproj`, `rules.txt` |
| `stage/` | ready-to-ship mod folder: DLL, `Lang/ru.txt`, `About/` |
| `stage/Lang/ru.txt` | the dictionary, 9998 lines, UTF-8, LF |
| `gallery/` | screenshots used on the Workshop page |
| `PUBLISH.md` | publishing notes (Steam Workshop upload, description, gallery) |

## Build

```sh
cd src
dotnet build -c Release
```

The DLL lands in `src/bin/Release/net472/` (or wherever the project targets) and is copied
manually into `stage/`.

## Honest notes

- The translation is **machine-assisted and not 100% complete**; some strings are still English
  and some layout is rough.
- Device names inside `KIT (...)` follow the game's own official Russian localization
  (`StreamingAssets/Language/russian.xml`), so the tablet shows the same wording as the
  inventory — including a few oddities that exist in the game itself.
- The Atmos Analyzer legend is drawn in a single clipped line (~65 characters at 6 px/char),
  which is why it is deliberately terse.

## Русский

Отдельный код-мод: русский словарь для планшета SDS FieldPad. Оригинальный мод обязателен,
свой `ru.txt` он не читает, поэтому словарь грузится из этого мода. Перевод нейросетевой,
переведено не 100%, местами кривая вёрстка. Названия устройств взяты из официальной
русской локализации игры.

Если это как-то мешает планам Iwan — напишите, всё уберу.
