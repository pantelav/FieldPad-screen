# Публикация FieldPadRu (русский перевод SDS FieldPad) в Steam Workshop

Статус: папка готова, НЕ опубликована. Ручная установка (BepInEx\plugins\FieldPadRuTweaks + ru.txt в папке оригинала) пока работает — Workshop-копию рядом не включать.

## Что где лежит
- `src/` — исходники плагина: `Plugin.cs` (с загрузкой своего `Lang/ru.txt` через `PadLang.Load`), `FieldPadRuTweaks.csproj`, `rules.txt`.
- `stage/` — то, что уйдёт в Workshop: `FieldPadRuTweaks.dll`, `rules.txt`, `Lang/ru.txt`, `About/` (`About.xml`, `Preview.png`, `thumb.png`), `README.txt`.
- Зависимость от оригинала: `About.xml` содержит `<DependsOn WorkshopHandle="3820568523" />` + `<OrderAfter ModID="iwan.sdsfieldpad" />`. Без оригинала SLP перевод не загрузит. Steam сам подписку на зависимость не гарантирует — ссылка на оригинал есть в описании айтема.
- `About/Preview.png` и `thumb.png` пока взяты у оригинала (оба < 1 МБ). Заменить на свои перед публикацией (todo, не блокер).

## Перед первой публикацией (проверка без ручной ru.txt в оригинале)
1. Переименовать `G:\SteamLibrary\steamapps\workshop\content\544550\3820568523\Lang\ru.txt` -> `ru.txt.manual.bak`.
   (Оригинал читает Lang/*.txt только из своей папки; наш плагин инжектит свой словарь.)
2. Скопировать `stage\` -> `C:\Users\pante\Documents\My Games\Stationeers\mods\FieldPadRu\`.
3. В SLP включить локальный мод FieldPadRu (без префикса [Workshop]) и проверить в игре: язык Русский, планшет/HUD по-русски.
4. Ручную копию в `BepInEx\plugins\FieldPadRuTweaks\` на время проверки убрать/переименовать, иначе DLL загрузится дважды и проверка будет недостоверной. Вернуть после проверки.
5. Вернуть `ru.txt.bak` в папку оригинала только если проверка провалилась (откат к ручной установке).

## Публикация
1. Игра -> Workshop -> локальный мод FieldPadRu (без [Workshop]) -> Publish.
2. Steam создаст страницу и присвоит ID; SLP запишет его в `WorkshopHandle` КОПИИ в `mods\FieldPadRu\About\About.xml`.
   Критично: вписать тот же ID в `stage\About\About.xml` и держать его там, иначе следующий деплой затрёт ID нулём и создаст дубль айтема.
3. После публикации локальную копию в `mods\` отключить/убрать (иначе двойная загрузка: локально + Workshop).
4. Обновления: править `src\`, пересобирать, копировать свежие `dll/rules.txt/Lang/ru.txt` в `stage\` и в `mods\FieldPadRu\`, бампнуть `<Version>` в About.xml и версию в `[BepInPlugin]` в Plugin.cs синхронно, снова Publish из `mods\`.

## Известные ограничения (указаны в описании айтема)
- Перевод нейросетевой, не 100%, есть неточности и кривая вёрстка отдельных экранов.
- Проверено: оригинал 1.7.6, игра 0.2.6429.27798. При обновлении оригинала словарь может отстать.

