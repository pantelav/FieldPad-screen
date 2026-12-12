# Публикация FieldPadRu (русский перевод SDS FieldPad) в Steam Workshop

Статус на 12.12 ночь: **опубликовано 1.1.6**, Workshop ID `3854490095`,
видимость **приватная** (включается/выключается в браузере, Publish всегда создаёт Public).
Workshop-копия уже совпадает со stage (DLL `ce3a7840…`, словарь 1.1.6).
В SLP сейчас локальная копия включена, workshop выключена — после проверки включить
workshop и выключить локальную; обе включённые = двойная загрузка DLL.

## Что где лежит

- `src/` — исходники: `Plugin.cs` (патчи Harmony + своя загрузка словаря через `PadLang.Load`),
  `FieldPadRuTweaks.csproj`, `rules.txt`.
- `stage/` — эталон пакета: `FieldPadRuTweaks.dll`, `rules.txt`, `Lang/ru.txt`,
  `About/` (`About.xml`, `Preview.png`, `thumb.png` — свои, 600×600), `README.txt`.
- `mods\FieldPadRu\` — рабочая копия для теста и для Publish; её SLP перезаписывает при публикации.
- `media-repo/` — git-копия `mod\stage\**` для `github.com/pantelav/FieldPad-screen`.
- `desc/` — `ru-title.txt`, `ru-description.bbcode`, `en-description.bbcode` для страницы
  локализации Workshop (не в git).
- `gallery/` — кадры 01–04 для карусели Steam.

Зависимость от оригинала прописана в `About.xml`:
`<DependsOn WorkshopHandle="3820568523" ModID="iwan.sdsfieldpad" />`,
`<OrderAfter ModID="iwan.sdsfieldpad" />`. Для SLP это предупреждение/пауза, не отказ загрузки.

## Обновление версии

1. Правки в `src\` (и/или в словаре `stage\Lang\ru.txt`).
2. `dotnet build -c Release` в `src\` — 0 ошибок (2 варнинга CS0169 — норма).
3. Разложить DLL: `stage\`, `mods\FieldPadRu\`, `media-repo\mod\stage\`; сверить `md5`.
4. Поднять версию **синхронно в трёх местах**: `[BepInPlugin(...)]` в `Plugin.cs`,
   `<Version>` в `csproj`, `<Version>` + запись в `<ChangeLog>` в `stage\About\About.xml`.
   **В `<ChangeLog>` оставлять только блок новой версии (RU+EN); старые блоки версий
   удалять целиком.** Steam на странице версий (`3854490095`) печатает полный текст
   `<ChangeLog>` под каждым `Update:` — накопленные блоки дублируются в каждой
   публикации (видно на changelog-странице: v1.1.4/v1.1.3/v1.1.1/v1.1.0 повторяются).
5. `git add -A && git commit && git push` в `media-repo\`.
6. Включить локальную копию в SLP, запустить игру, Workshop → **Publish** на `FieldPadRu`
   (без префикса `[Workshop]`). `WorkshopHandle` уже `3854490095` → Steam **обновит** айтем,
   второй не создастся.
7. Выключить локальную копию и проверить, что игра грузит мод из Workshop-папки
   (лог: `own ru.txt loaded from …\544550\3854490095\Lang\ru.txt`).

Копировать файлы в `mods\` и в Workshop-папку можно **только при закрытой игре** —
иначе `Permission denied`, в игре остаётся старая DLL.

После Publish SLP переписывает `mods\FieldPadRu\About\About.xml` своим сериализатором
(добавляет `IsBetaProgramMod`, `InGameDescription`, переформатирует теги, пишет
`OrderAfter … WorkshopHandle="0"`). Расхождение со `stage\` — норма, эталон всегда `stage\`.

## Ограничения загрузчика

Name ≤ 128, Description ≤ 8000, ChangeLog ≤ 8000, `thumb.png` ≤ 1 МБ.
Описание — BBCode: `[h1]`, `[h2]`, `[b]`, `[i]`, `[u]`, `[url]`, `[list]`, `[hr][/hr]`.
Два языковых блока в одном описании: `[h1]Русский[/h1] … [hr][/hr] … [h1]English[/h1] …`.

Если в редакторе выбран язык страницы «Русский», а русские поля пустые, Steam показывает
предупреждение «Вы не предоставили название или описание». Мод при этом работает:
либо вернуть список языка на English, либо заполнить русское название/описание из `desc\`.

## Откат

- Вернуть прежнюю версию мода: в `About.xml` откатить `<Version>` и DLL из git-истории
  `media-repo`, пересобрать/скопировать, снова Publish.
- Отключить мод у себя: снять галку в SLP (локальная копия) или отписаться в Workshop.
- Ручная установка (плагин в `BepInEx\plugins\FieldPadRuTweaks` + `ru.txt` в папке оригинала)
  больше не используется: DLL лежит как `.dll.off`, оригинальный словарь — как `ru.txt.manual.bak`.
  Возвращать её не нужно, кроме аварийного случая, когда Workshop-версия сломана.

## Известные ограничения (указаны в описании айтема)

- Перевод нейросетевой, переведено не 100%, местами кривая вёрстка.
- Проверено на оригинале 1.7.6; при обновлении оригинала имена методов патчей могут измениться —
  смотреть лог на `not found` / `failed`.
