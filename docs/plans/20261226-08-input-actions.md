# Карты действий Input System: чтение и правка .inputactions

## Overview
Мост умеет нажимать клавиши в игре, но не видит и не меняет файл `.inputactions`. Агент не может добавить действие, привязать его к клавиатуре и геймпаду или завести схему управления. После плана агент читает такой файл в виде описания и меняет его одним вызовом. Опечатку в пути клавиши он видит сразу в ответе, а не по молчащей кнопке в игре.

## Non-goals
- Отдельный инструмент для `PlayerInput`: компонент добавляет `add_component`, поля пишет `set_component_property`
- Обработчики `UnityEvent` в `PlayerInput`: их список заполняет только его инспектор
- Назначение файла общим для проекта (`InputSystem.actions`). Чтение лишь сообщает, назначен ли он.
- Включение класса-обёртки C#: это настройка импорта, её пишет `set_import_settings`
- Старый Input Manager и перепривязка клавиш в игре

## Context
- `ToolRegistry.IsBuiltIn` и `ToolTextTests` не знают сборку `Playwarden.Tools.InputSystem`: инструментов в ней ещё не было. `BatchTests` её папку уже читает.
- Импортёр даёт новые `id` частям файла без `id`, но в файл их не пишет. По `id` действия живут ссылки `InputActionReference`, по `id` привязки — сохранённые игроком перепривязки.
- `InputActionAsset.FromJson` молча теряет `actions` на верхнем уровне файла.
- Импорт кладёт в ассет по две `InputActionReference` на действие с одним именем. Вторая скрыта (`HideInHierarchy`).
- Окно Input Actions держит правки в своей копии и потом пишет её поверх файла. Project Settings правит сам импортированный ассет. `SavePending` не видит ни того, ни другого.
- Обёртку `.cs` пишет постпроцессор после импорта. Его ошибки идут только в консоль, `CheckImport` их не видит.
- `InputControlPath.TryGetControlLayout` не знает псевдонимов (`<Gamepad>/a`) и бросает исключение на `*/…`.

## Approach

### Shape
Два инструмента живут в существующей сборке для Input System: один читает файл, другой создаёт или меняет. Оба говорят на одном описании: карты, действия, привязки, схемы. Образец — пара инструментов для контроллера Animator.

Правка берёт файл с диска, приводит его к нынешнему формату средствами пакета и накладывает описание. Совпавшие части сохраняют `id`. Итог пакет разбирает ещё раз до записи, затем файл импортируется. Отдельный класс проверяет пути и имена по раскладкам, известным редактору. Его замечания попадают в ответ обоих инструментов. Ещё один класс, общий для всего моста, узнаёт о несохранённых правках пользователя; его спрашивают правка, отмена, удаление и закрытие редактора.

### Contracts
- `get_input_actions(asset, map?)` — `ReadOnly`, `Modes = Any`, категория `Asset`
- ответ `get_input_actions`: `asset`, `spec`, `references` (`"Карта/Действие"` → id видимой `InputActionReference`), `projectWide` (bool), `wrapper?` (путь `.cs`), `unsupported[]`, `warnings[]`, `warningsTotal?`, `note?`
- `get_input_actions`: неизвестная карта — `OBJECT_NOT_FOUND`, файл не разбирается — `INVALID_ARGUMENTS`
- `apply_input_actions(path, spec, removeMissing = false)` — `AssetWrite`, `Modes = Edit`, `UsesUndo = false`, категория `Asset`
- ответ `apply_input_actions`: `asset`, `created`, `added[]`, `changed[]`, `removed[]`, `unmatched[]` (до 50), `unmatchedTotal?`, `warnings[]`, `warningsTotal?`, `note?`; элементы — `map Player`, `action Player/Jump`, `scheme Gamepad`
- смена привязок — `changed`: `action Player/Jump`
- `unmatched[]` — части файла, которых нет в данных списках, при `removeMissing = false`
- `spec`: `maps[]`, `schemes[]`
- карта: `name`, `newName?`, `actions[]?`
- действие: `name`, `newName?`, `type?` (`button` | `value` | `passThrough`), `controlType?`, `initialStateCheck?`, `interactions?`, `processors?`, `bindings[]?`
- привязка: `path` либо `composite` с `parts[]`; `name?` (только у composite), `groups[]?`, `interactions?`, `processors?`
- часть composite: `part`, `path`, `groups[]?`, `interactions?`, `processors?`
- схема: `name`, `newName?`, `bindingGroup?` (по умолчанию имя схемы), `devices[]?` (`path`, `optional?` — bool, `or?` — bool, `isOR` пакета)
- `composite`, `interactions`, `processors` — строки Unity: `2DVector(mode=1)`, `hold(duration=0.5)`
- новое действие без `type` — `button`; `button` без `controlType` — `Button`
- карты, действия и схемы ищутся по имени без учёта регистра; их пропущенное поле не меняется, пустая строка очищает
- пропущенное поле привязки, части и устройства — пустое; прежнее значение не сохраняется
- привязка принадлежит действию по имени без учёта регистра, `id` или `{id}`, как в `InputActionMap.FindActionIndex`
- `bindings[]`, если дан, — весь список привязок действия; `devices[]` — весь список устройств схемы
- `id` привязки остаётся у равной по содержанию, затем у следующей с тем же `path`; остальные получают новый
- composite сопоставляется по имени без параметров, его части — по `part` и порядку; совпавшие сохраняют `id`
- недостающие и повторяющиеся `id` берутся из импортированного ассета; новые — только если их нет и там
- пустые `added`, `changed`, `removed` — файл не пишется, даже без `id` или в старом формате
- `name` в JSON — имя файла без расширения
- `removeMissing` удаляет карты, действия и схемы, которых нет в данных списках; пропущенный список ничего не удаляет
- `newName`: `name` не найдено, а `newName` есть — переименование уже сделано
- удаление или переименование действия меняет и его привязки; переименование `bindingGroup` меняет `groups` привязок
- `unsupported[]` — строки `Карта: путь` для привязок без действия; правка их не трогает
- `INVALID_ARGUMENTS` до записи: повтор имени, пустое имя, `/` в имени, `path` вместе с `composite`, composite без `parts`, строка, которую не разбирает `NameAndParameters`, расширение не `.inputactions`, файл не разбирается, непустой `actions` на верхнем уровне файла (в чтении — `warnings[]`)
- `OpenInputActions.RequireSaved(paths, reason, outcome)` и `RequireNoneUnsaved(reason)` в `Sdk/`; `OpenInputActions.Source` подменяют тесты
- `SCENE_DIRTY`: несохранённые правки в окне Input Actions, в импортированном ассете (`EditorUtility.IsDirty`) либо состояние открытого окна не читается
- `TOOL_FAILED`: новая ошибка импорта, файл возвращается
- `warnings[]` (до 50, сначала о добавленном и изменённом): неизвестная раскладка, контрол, composite, часть, interaction, processor; группа без схемы; действие без привязок
- включённая обёртка: `Demand(ScriptWrite)`, копия `.cs` (`Backup` или `RegisterCreated`), `note` советует `recompile`
- путь обёртки — по правилам `InputActionImporter.GenerateWrapperCode`; без расширения получает `.cs`
- `.cs` без метки `auto-generated by com.unity.inputsystem` или только для чтения — `INVALID_ARGUMENTS` до записи
- журнал: `ToolLog.Trace` — путь, создан или изменён, число добавленных, изменённых, удалённых, предупреждений

### Decisions
- **Одно описание на весь файл** rather than отдельный инструмент на карту, действие и привязку: один вызов заменяет десятки и не оставляет файл наполовину собранным.
- **Полный список привязок** rather than слияние: у привязки нет имени, а одинаковые пути бывают в разных схемах.
- **Неизвестный путь — предупреждение** rather than отказ: игра может регистрировать свои раскладки только в Play Mode.
- **Правка JSON с разбором пакетом** rather than методы `AddAction` и `AddBinding`: методы не дают задать `id` и порядок привязок.

## Risks and open questions
- Окно Input Actions читается через отражение. Если имена в пакете сменятся, открытое окно придётся закрыть.
- Обёртка включена, а её `.cs` не было — после отмены Unity создаст его снова по прежнему содержимому.
- Правка форматирует файл заново, как это делает и само окно Unity: первый diff старого файла может быть большим.
- Проверка контролов идёт по раскладкам, а не по устройству — путь с `*`, `{usage}` или `#(текст)` не проверяется.

## Success criteria
- Один вызов создаёт файл с картой `Player`, действиями `Move` (WASD и стик) и `Jump` (пробел и кнопка геймпада) и двумя схемами
- `PlayerInput` с этим файлом получает `Jump` в Play Mode от `simulate_input`
- Описание из `get_input_actions`, переданное обратно, ничего не меняет
- После переименования действия ссылка `InputActionReference` на него работает
- `<Keyboard>/spacebar` даёт предупреждение, `<Keyboard>/space` и `<Gamepad>/a` — нет
- `undo_operation` возвращает прежний файл побайтово
- Без сохранения окна Input Actions или без `ScriptWrite` для обёртки правка отклоняется, файлы не меняются

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу; полный в конце с `-TimeoutMinutes 60`); линтер `dotnet format Playwarden.sln --verify-no-changes`. Пока Unity запускать нельзя, ворота задач 1–5 — `powershell -NoProfile -ExecutionPolicy Bypass -File tools/check-unity-compile.ps1`, `dotnet test` и линтер с пометкой «тесты Unity не запускались». Задача 6 ждёт прогона Unity
- **Logging:** `ToolLog.Trace` на каждую правку, поля — в `### Contracts`

## Implementation Steps

### Task 1: Чтение файла действий

Даёт описание, которым пользуется и правка. Заодно мост признаёт сборку ввода своей.

**Model:** sonnet/high — старые форматы файла и привязки composite должны читаться без потерь

**Files:**
- Create: `unity/com.nonichcreate.playwarden/Tools.InputSystem/InputActionTools.cs`, `Tools.InputSystem/InputActionSpec.cs`, `Tests/Editor/InputActionToolsTests.cs`
- Modify: `Editor/Registry/ToolRegistry.cs`, `Tests/Editor/ToolTextTests.cs`

- [ ] добавить сборку в `ToolRegistry.IsBuiltIn`
- [ ] добавить сборку и папку `Tools.InputSystem` в списки `ToolTextTests`
- [ ] `InputActionSpec` описывает карты, действия, привязки и схемы по контракту
- [ ] `get_input_actions` читает файл с диска через `InputActionAsset.FromJson` и строит `spec`; временный ассет уничтожается
- [ ] `references` берутся из видимых `InputActionReference` импортированного ассета
- [ ] write tests: composite с частями, схемы с `or` и `optional`, файл `{}`, привязки внутри действия, `actions` на верхнем уровне
- [ ] write tests: привязка без действия, привязка по `{id}`, параметр `map`, неизвестная карта, сломанный JSON, файл из пакета
- [ ] run tests - must pass before task 2

### Task 2: Проверка путей и имён

Предупреждения нужны обоим инструментам, поэтому класс готов до правки.

**Model:** opus/high — обход раскладок с псевдонимами и вложенными контролами легко даёт ложные предупреждения

**Files:**
- Create: `Tools.InputSystem/InputActionChecks.cs`, `Tests/Editor/InputActionChecksTests.cs`
- Modify: `Tools.InputSystem/InputActionTools.cs`

- [ ] проверка пути обходит `InputSystem.LoadLayout` по именам и псевдонимам контролов, вложенные раскладки тоже
- [ ] предупреждение о контроле называет ближайшее имя через `ClipBuilder.Closest`
- [ ] composite, interactions и processors ищутся через `TryGetBindingComposite`, `TryGetInteraction`, `TryGetProcessor`; части — по полям с `InputControlAttribute`
- [ ] `get_input_actions` отдаёт `warnings[]`
- [ ] write tests: `<Keyboard>/space`, `<Keyboard>/spacebar`, `<Gamepad>/a`, `<Gamepad>/leftStick/up`, `<XRController>{LeftHand}/trigger`, `*/{Submit}`, `<Keyboard>/#(w)`, неизвестная раскладка, неизвестная часть `2DVector`, группа без схемы, действие без привязок
- [ ] write tests: шаблон `ProjectWideActionsTemplate.json` из пакета не даёт предупреждений
- [ ] run tests - must pass before task 3

### Task 3: Наложение описания

Чистое преобразование JSON без файлов: его удобно проверить отдельно.

**Model:** opus/high — сохранение `id` при правке, переименовании и удалении; ошибка молча рвёт ссылки

**Files:**
- Create: `Tools.InputSystem/InputActionMerge.cs`, `Tests/Editor/InputActionMergeTests.cs`

- [ ] `InputActionMerge` проверяет описание целиком до первого изменения
- [ ] накладывает его на `JObject` из `InputActionAsset.ToJson`; каждая часть итога имеет `id` по правилам контракта
- [ ] собирает `added`, `changed`, `removed`, `unmatched`
- [ ] write tests для `id`: смена `type`, `groups`, `newName`, параметра composite и `path` части; файл без `id`; два действия с одним `id`
- [ ] write tests: повтор без изменений, повтор и занятое `newName`, `bindings: []`, `removeMissing` с пропущенным списком, привязка без `groups` теряет их
- [ ] write tests: переименование и удаление действия, на которое привязки ссылаются по `id` и в другом регистре
- [ ] write tests: каждый отказ `INVALID_ARGUMENTS` из контракта, привязка без действия остаётся
- [ ] run tests - must pass before task 4

### Task 4: Несохранённые правки пользователя

Защищает работу в окне Input Actions и в Project Settings до того, как мост начнёт писать такие файлы.

**Model:** opus/high — внутренние классы пакета и пять мест вызова; ошибка теряет работу пользователя или вешает редактор вопросом

**Files:**
- Create: `Sdk/OpenInputActions.cs`, `Tests/Editor/OpenInputActionsTests.cs`
- Modify: `Sdk/AssemblyInfo.cs`, `Editor/Journal/OperationUndo.cs`, `Editor/History/CheckpointService.cs`, `Tools/AssetEditTools.cs`, `Tools/EditorLifecycleTools.cs`

- [ ] `OpenInputActions` устроен по образцу `Sdk/OpenUiDocuments.cs`: читает `assetGUID` и `isDirty` окна через отражение
- [ ] `Sdk/AssemblyInfo.cs` открывает внутренние классы сборке `Playwarden.Tools.InputSystem`
- [ ] `RequireSaved` вызывают `undo_operation`, `restore_checkpoint`, `delete_assets` и `copy_asset` рядом с `OpenUiDocuments`
- [ ] `quit_editor` вызывает `RequireNoneUnsaved`
- [ ] write tests через `Source`: отказ каждого из пяти инструментов, папка с файлом, другой файл, нечитаемое состояние; настоящее окно с правками не открывать
- [ ] write tests: импортированный ассет изменён через `SerializedObject` — отказ
- [ ] run tests - must pass before task 5

### Task 5: Запись файла

Соединяет наложение с файлом, импортом и отменой.

**Model:** opus/high — порождённый `.cs`, порядок проверок и отмена

**Files:**
- Create: `Tools/Assets/InputActionWrapper.cs`
- Modify: `Tools.InputSystem/InputActionTools.cs`, `Tools/AssetEditTools.cs`, `Tests/Editor/InputActionToolsTests.cs`, `Tests/Editor/InputToolsTests.cs`

- [ ] `InputActionWrapper` считает путь `.cs` по `SerializedObject` импортёра, проверяет его и требует `ScriptWrite`
- [ ] `set_import_settings` для `.inputactions` с включённой или включаемой обёрткой вызывает его до импорта
- [ ] `apply_input_actions` проверяет `RequireInProject`, `RequireWritable`, `OpenInputActions` и обёртку, затем делает `SavePending` и копию
- [ ] пишет UTF-8 без BOM, импортирует, вызывает `AssetEditTools.CheckImport` (станет `internal`), пишет в журнал
- [ ] write tests: создание, правка, отмена побайтово, `InputActionReference` после переименования, повтор для файла без `id`, файл из пакета, только для чтения
- [ ] write tests обёртки в папке `Gen~`: отмена, путь без расширения, чужой `.cs`, отказ `ScriptWrite`, карта с именем класса даёт `TOOL_FAILED`
- [ ] write tests в `InputToolsTests`: `PlayerInput` настроен инструментами до `EnterPlayMode(false)`, `simulate_input` вызывает `Jump`
- [ ] run tests - must pass before task 6

### Task 6: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] run full test suite: `dotnet test Playwarden.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -TimeoutMinutes 60` без `-Quick`
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [ ] check every statement in `## Success criteria` holds

### Task 7: Update documentation

**Model:** sonnet/medium — новый раздел объясняет описание файла тому, кто не видел кода

- [ ] создать `docs/input-actions.md`: описание, пример на два устройства, связь с `PlayerInput`, предупреждения, обёртка, ограничения
- [ ] добавить инструменты в `README.md`, `CHANGELOG.md`, `skills/playwarden/SKILL.md` и `skills/playwarden/references/tools.md`
- [ ] добавить план в `ROADMAP.md`
- [ ] в `docs/pitfalls/input-and-play.md` записать ловушки: `id` без записи в файл, скрытые ссылки, `OpenInputActions`, псевдонимы контролов, ошибки обёртки
- [ ] в `CLAUDE.md` дополнить строку сборки `Tools.InputSystem` и строку области ввода

## Post-Completion
Проверить на копии настоящей игры: открыть изменённый файл в окне Input Actions, сыграть с настоящим геймпадом. Проверить старый файл игры, созданный пакетом до 1.11. Проверить, что назначенный общим для проекта файл после правки работает без перезапуска редактора.
