# Локализация: таблицы строк, язык игры и глифы шрифтов

## Overview
Мост не знает пакета Localization. Агент не видит таблиц строк, не находит пропущенные переводы и не может переключить язык игры. Он не видит и символов, которых нет в шрифте, например кириллицы. После плана агент читает и пишет таблицы строк, ищет пропуски и переключает язык в Play Mode. После переключения `validate_ui` проверяет экран на этом языке. Отдельный инструмент находит символы текстов, которых нет в шрифте TextMeshPro.

## Non-goals
- Таблицы ассетов, Smart Strings и множественные формы
- Свои форматы локализации игры (CSV, JSON)
- Машинный перевод
- Правка Font Asset: инструмент только сообщает о пропущенных символах

## Context
- Пакета `com.unity.localization` в проекте тестов нет, первое открытие требует сети. Пакет тянет Addressables, они сами создают `Assets/AddressableAssetsData` и меняют `ProjectSettings`.
- `LocalizationSettings` регистрируется в `ProjectSettings/EditorBuildSettings.asset`. Unity пишет этот файл только при закрытии, а `set_build_scenes` пишет его через `SettingsSections.Save`.
- Необязательная сборка прописывается руками в `ToolRegistry.IsBuiltIn`, `ToolTextTests.cs:23,37,44`, `Tests/Editor/Dispatching/BatchTests.cs:448-458` и `InternalsVisibleTo`
- Пространство имён `…Tools.Localization` закрыло бы `UnityEngine.Localization`: сборка называется `Playwarden.Tools.Locales`
- `Tools.UGui/UiValidator.cs:196` — `MissingLetters` уже проверяет символы шрифта для `MISSING_FONT`. Новый инструмент берёт ту же проверку.
- `UiValidator` работает с копией экрана и видит текст текущего языка
- `Tools/Common/RuntimeUi.cs` — образец регистрации необязательной сборки
- `TmpResources.Require()` нужен до первого обращения к `TMP_Settings`

## Approach

### Shape
Новая необязательная сборка для пакета Localization. Первый инструмент описывает локализацию: языки, коллекции таблиц и строки по языкам. Он может отобрать только строки с пропущенным переводом. Второй создаёт языки и коллекции таблиц. Третий пишет строки: ключ и тексты по языкам. Четвёртый переключает язык игры в Play Mode и ждёт, пока строки загрузятся.

Проверка глифов живёт в сборке uGUI: ей нужен TextMeshPro, а пакет Localization — нет. Она берёт шрифт и тексты. Если сборка Localization есть, она регистрирует источник текстов, и тогда вместо текстов можно дать коллекцию таблиц. Проверка смотрит сам шрифт и его запасные шрифты, а для динамического шрифта — и исходный файл.

### Contracts
- сборка `Playwarden.Tools.Locales`, `PWD_LOCALIZATION`, `com.unity.localization` 1.5.0+
- `get_localization(table?, key?, locale?, missingOnly?, search?, limit?, cursor?)` — `ReadOnly`; ответ `locales[]` (`code`, `name`), `tables[]` (`name`, `locales`), `entries[]` (`table`, `key`, `texts`: код → текст или null), `missing` (число по языкам), `total`, `nextCursor`
- тексты в `entries` обрезаются до 500 символов с `truncated: true`; с `key` — целиком
- язык без таблицы в коллекции: все ключи пропущены, `noTable: true`; `set_localized_strings` создаёт эту таблицу
- `create_localization(locales?, tables?, folder)` — `AssetWrite`, `Modes = Edit`; `locales` — коды вида `ru`, `en-US`; `tables` — имена коллекций строк; существующие пропускаются; ответ `created[]`
- `set_localized_strings(table, entries)` — `AssetWrite`, `Modes = Edit`; `entries`: ключ → `{код: текст | null}` или null; null у языка удаляет перевод, null у ключа удаляет ключ из всех таблиц; ответ `added`, `changed`, `removed` (ключи)
- лимиты: до 500 ключей за вызов; текст до 4000 символов
- `set_locale(code)` — `SceneWrite`, `Modes = Play`, `UsesUndo = false`, `AllowInBatch = false`; `CompleteWhen` до загрузки таблиц, срок 10 с; ответ `locale`, `previous`
- `check_font_glyphs(font, texts?, table?, locales?)` — `ReadOnly`, сборка `Playwarden.Tools.UGui`; ответ `missing[]` (`char`, `code` вида `U+0416`, `count`, `examples[]`: ключ или номер текста), `dynamic`, `checkedFallbacks`
- `table` без сборки Localization — `INVALID_ARGUMENTS` с подсказкой про пакет
- `FontGlyphs.Missing(TMP_FontAsset, string)` в `Tools.UGui`; `LocalizedTexts.Register(ILocalizedTextSource)` в `Tools/Common`
- ошибки: `INVALID_ARGUMENTS` — нет языка, таблицы или ключа; `OBJECT_NOT_FOUND` — нет `LocalizationSettings`, с подсказкой `create_localization`

### Decisions
- **Отдельная сборка** rather than отражение: пакет необязателен, а отражение ломается при обновлении пакета.
- **Язык меняется только в Play Mode** rather than и в редакторе: смена в Edit Mode пишет `LocalizationSettings` и мешает пользователю.
- **Глифы — в сборке uGUI с регистрацией источника** rather than в сборке Localization: проверка нужна и играм без пакета.
- **`examples` вместо полного списка ключей** rather than все ключи: тысяча строк с одной буквой иначе раздувает ответ.

## Risks and open questions
- Загрузка таблиц через Addressables в Play Mode может не завершиться в batchmode — `set_locale` отвечает `TOOL_FAILED` по сроку, тест проверяет это на настоящем пакете
- `Locale Selector` игры может запомнить язык в `PlayerPrefs` — описание `set_locale` это говорит, тест проверяет ключ после выхода из игры

## Success criteria
- Таблица на два языка создаётся, заполняется, и `get_localization` с `missingOnly` показывает пропущенный перевод
- Undo `create_localization` и `set_localized_strings` возвращает таблицы, `EditorBuildSettings.asset` и группы Addressables
- В Play Mode `set_locale("ru")` меняет текст `LocalizeStringEvent` на экране, и после этого `validate_ui` находит `TEXT_OVERFLOW` у длинного перевода
- `check_font_glyphs` находит кириллицу, которой нет в шрифте, и не находит её в шрифте с запасным
- `validate_ui` и `check_font_glyphs` на одном тексте называют одни и те же символы

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный в конце); линтер `dotnet format Playwarden.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace`: таблица и число строк в правке, смена языка и время загрузки, срыв по сроку с кодом языка

## Implementation Steps

### Task 1: Глифы шрифта

Не зависит от пакета Localization, поэтому идёт первой.

**Model:** sonnet/high — общая проверка для двух инструментов, запасные и динамические шрифты

**Files:**
- Create: `unity/com.nonichcreate.playwarden/Tools.UGui/FontGlyphs.cs`, `Tools.UGui/FontGlyphTools.cs`, `Tools/Common/LocalizedTexts.cs`, `Tests/Editor.UGui/FontGlyphToolsTests.cs`
- Modify: `Tools.UGui/UiValidator.cs`

- [x] перенести `UiValidator.MissingLetters` в `FontGlyphs.Missing`; `UiValidator` вызывает её
- [x] `check_font_glyphs` собирает символы из `texts` или из `LocalizedTexts`
- [x] динамический шрифт: `HasCharacters` с `tryAddCharacter: false`, исходный файл через `FontEngine`, затем прежний шрифт загружается обратно
- [x] write tests: латиница есть, кириллицы нет, кириллица в запасном, динамический шрифт не стал изменённым (`EditorUtility.IsDirty`), пустые `texts`, `table` без источника
- [x] прежние тесты `UiValidator` проходят без правок
- [x] run tests - must pass before task 2 (Unity запускать нельзя: проверено `check-unity-compile.ps1`, `dotnet test`, `dotnet format`; тесты Unity написаны, не прогнаны)

### Task 2: Сборка Localization и чтение таблиц

**Model:** opus/high — новая необязательная сборка с тяжёлым пакетом и его файлами в проекте тестов

**Files:**
- Create: `Tools.Locales/` (asmdef, `AssemblyInfo.cs`, `LocalizationTools.cs`), `Tests/Editor.Locales/` (asmdef, `LocalizationToolsTests.cs`)
- Modify: `Tools/AssemblyInfo.cs` (сборка и тесты), `Sdk/`, `Protocol/`, `Editor/`, `Tests/Editor/AssemblyInfo.cs` (тесты), `Editor/Registry/ToolRegistry.cs`, `Tests/Editor/ToolTextTests.cs`, `Tests/Editor/Dispatching/BatchTests.cs`, `unity/TestProject/Packages/manifest.json`, `unity/TestProject/Packages/packages-lock.json`

- [ ] добавить `com.unity.localization` в проект тестов, версию взять из `Client.Search`
- [ ] файлы, которые пакет и Addressables создают сами, оставить в репозитории и записать ловушкой в `CLAUDE.md`, как у URP
- [ ] сборка по образцу `Tools.Tilemap`; прописать её в реестре, `InternalsVisibleTo`, `ToolTextTests` с `known.Add` четырёх инструментов, `places` в `BatchTests`
- [ ] `get_localization` по Contracts; сборка регистрирует источник в `LocalizedTexts`
- [ ] write tests: проект без `LocalizationSettings`, два языка, пропуск, язык без таблицы, поиск, страницы, обрезка текста, `check_font_glyphs` по `table`
- [ ] run tests - must pass before task 3

### Task 3: Запись таблиц и язык игры

**Model:** opus/high — файлы пакета вне Assets, Undo через копии и ожидание загрузки в игре

**Files:**
- Modify: `Tools.Locales/LocalizationTools.cs`, `Tests/Editor.Locales/` (asmdef ссылается на `Playwarden.Tools.UGui`, `Playwarden.Tools.UGui.Tests`, TextMeshPro), `Tests/Editor/Dispatching/BatchTests.cs`

- [ ] `create_localization` пишет `EditorBuildSettings.asset` через `SettingsSections.Save`; файлы Addressables сообщает журналу заранее, как `PanelSettingsFactory`
- [ ] `set_localized_strings` проверяет всё до записи; `Files.Backup` для `SharedTableData`, каждого `StringTable` и групп Addressables
- [ ] `set_locale` ставит `SelectedLocale` и ждёт загрузки через `CompleteWhen`; `set_locale` в списке `BatchTests`, число `CompleteWhen` — 25
- [ ] write tests: повторный `create_localization`, Undo обоих инструментов, новый ключ, правка, удаление перевода и ключа, неизвестный язык
- [ ] write tests: `set_locale` меняет текст в Play Mode, затем `validate_ui` находит `TEXT_OVERFLOW`
- [ ] run tests - must pass before task 4

### Task 4: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] run full test suite: `dotnet test Playwarden.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2` без `-Quick`
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть изменения `unity/TestProject/ProjectSettings`, кроме тех, что пакет пишет сам, и удалить `Assets/Resources/PerformanceTestRun*`
- [ ] check every statement in `## Success criteria` holds

### Task 5: Update documentation

**Model:** sonnet/medium — новый раздел о локализации для агента и автора игры

- [ ] добавить инструменты в каталог `README.md`, в `CHANGELOG.md` и в `skills/playwarden/references/tools.md`
- [ ] описать локализацию и проверку языка новым файлом `docs/localization.md` со ссылкой из `README.md`
- [ ] добавить `Tools.Locales/` и `Tests/Editor.Locales` в таблицу границ сборок `CLAUDE.md` и в `docs/architecture.md`

## Состояние

Задача 1 (глифы шрифта) сделана без запуска Unity: сборки проверены `tools/check-unity-compile.ps1`, тесты Unity (`FontGlyphToolsTests`, прежние
`UiValidatorTests`) не запускались. Задачи 2–5 ждут сеанса Unity: пакет `com.unity.localization` может установить только редактор. Пока их нет,
`check_font_glyphs` работает по `texts`, а `table` отвечает `INVALID_ARGUMENTS`.

## Отклонения реализации

Задача 1:

- ответ `check_font_glyphs`, кроме `missing`, `dynamic` и `checkedFallbacks`, содержит `font`, `checked`, `total`, `nextCursor` и `note`; список листается (`limit`, `cursor`)
- `FontGlyphs.Missing` берёт коды символов, а не строку, и собирает шрифты, файл-источник которых не читается
- вместо `HasCharacters` — свой поиск по запасным шрифтам: тот останавливается на пустом месте списка и считает своими буквы, занесённые рисованием
- `validate_ui` изменился: читает файлы-источники динамических шрифтов, ищет эмодзи только в их блоках, не считает тегами скобки вроде `<Жук>`

## Post-Completion
Убрать `com.unity.localization` из копии проекта тестов и проверить: проект компилируется, инструментов сборки нет, `check_font_glyphs` работает по `texts`.
