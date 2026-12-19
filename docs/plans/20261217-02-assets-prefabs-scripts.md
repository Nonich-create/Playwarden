# Сцены, ассеты, префабы и скрипты

## Overview
Claude правит файлы проекта в обход Unity и может потерять GUID, сломать ссылки или не заметить ошибку импорта. План даёт ему работу с проектом через редактор: сцены, ассеты, настройки импорта, префабы и скрипты. После него Claude собирает игровой контент так же, как разработчик в окне Project.

## Non-goals
- Создание текстур, моделей и звуков
- Addressables и Asset Bundles
- Рефакторинг C# с переименованием по всему проекту
- Asset Store

## Context
- Инструмент — статический метод с `[BridgeTool]` из `UnityAiBridge.Sdk`, образец в `unity/com.unityaibridge/Tools/SceneTools.cs`. MCP-сервер при этом не меняется. Тесты лежат в `Tests/Editor` и `Tests/PlayMode` пакета.
- Группу Undo открывает и закрывает диспетчер. Внутри инструмента `Undo.IncrementCurrentGroup` вызывать нельзя.
- `AssetDatabase` не участвует в Undo. Перед изменением файла нужен `ctx.Files.Backup`, тогда его вернёт `undo_operation`.
- `MoveAsset`, `RenameAsset` и `ValidateMoveAsset` сообщают об ошибке непустой строкой, а не исключением.
- `SaveCurrentModifiedScenesIfUserWantsTo` и `SaveScene` без пути открывают модальное окно и вешают мост.
- Объекты из `LoadPrefabContents` исчезают после выгрузки, и их `EntityId` больше не действует.
- Перечень пунктов меню отдаёт только внутренний `Menu.GetMenuItems`.
- `MonoScript.GetClass()` возвращает `null` до компиляции и при несовпадении имени файла и класса.

## Approach

### Shape
Инструменты делятся на пять групп: сцены, поиск и чтение ассетов, изменение ассетов, префабы, скрипты. Свойства ассетов, импортёров и `ScriptableObject` читает и пишет тот же механизм, что и свойства компонентов.

Ссылка на объект получает форму «префаб и путь внутри него», и инструменты объектов и компонентов начинают работать внутри префаба. Скрипты изменяются на диске, затем одна команда импортирует их и ждёт компиляции.

### Contracts
- Сцены: `list_scenes`, `open_scene(path, additive, unsaved)`, `create_scene(path, template)`, `close_scene(scene, unsaved)`, `set_active_scene(scene)`
- `unsaved`: `fail` (по умолчанию), `save`, `discard`; `template`: `empty`, `default`
- Объекты: `duplicate_game_objects(targets[])`, `update_game_objects(targets[], changes)`, `set_selection(targets[])`
- `changes`: `name, parent, active, tag, layer, position, rotation, scale`
- Чтение ассетов: `find_assets(query, type, folder, limit, cursor)`, `get_asset(asset)`, `get_asset_dependencies(asset, recursive)`, `get_asset_references(asset)`, `find_unused_assets(folder)`
- Изменение: `create_folder(path)`, `import_asset(sourcePath, destination)`, `create_asset(type, path, values)`, `copy_asset(asset, destination)`, `move_asset(asset, destination)`, `delete_assets(assets[], force)`, `set_asset_properties(asset, values)`, `set_import_settings(asset, values)`
- Префабы: `create_prefab(source, path)`, `create_prefab_variant(base, path)`, `instantiate_prefab(prefab, parent, position)`, `get_prefab_overrides(instance)`, `apply_prefab_overrides(instance, overrideIds[], targetAsset)`, `revert_prefab_overrides(instance, overrideIds[])`, `unpack_prefab(instance, completely)`
- `overrideId`: `<вид>:<GlobalObjectId>:<propertyPath>`; пустой список — все
- Ссылка внутрь префаба: `Assets/Enemy.prefab#/Root/Weapon`; инструменты возвращают `id` в этой же форме
- Скрипты: `create_script(path, content)`, `edit_script(path, edits[]{old, new})`, `find_types(query, baseType)`, `get_type_info(type)`, `attach_script(target, scriptPath)`
- Меню: `execute_menu_item(path)` уровня `Administrative`, `list_menu_items(prefix)`
- Уровни: чтение — `ReadOnly`; сцены, объекты, экземпляры префабов — `SceneWrite`; ассеты и файлы префабов — `AssetWrite`; скрипты — `ScriptWrite`
- `Destructive`: `delete_assets`, `open_scene`, `close_scene`, `execute_menu_item`
- Ошибки: `SCENE_DIRTY`, `ASSET_IN_USE`, `ASSET_EXISTS`, `PREFAB_IMMUTABLE`

### Decisions
- **Удаление проверяет обратные ссылки и отказывает с `ASSET_IN_USE`**, если нет `force`. Потерянная ссылка в Unity видна только во время игры.
- **Префаб правится через `LoadPrefabContents`** вместо Prefab Mode. Открытые сцены и окна пользователя не меняются.
- **Скрипты правятся точной заменой строки** вместо разбора синтаксиса. Claude Code уже работает так, а ошибки покажет компилятор.
- **Обратные ссылки ищутся обходом зависимостей с кэшем на время сессии** вместо постоянного индекса. Кэш сбрасывает импорт ассетов.

## Risks and open questions
- Неиспользуемые ассеты определяются приблизительно: загрузка по строке через `Resources` не видна. Ответ предупреждает об этом.
- Первый поиск обратных ссылок в большом проекте долгий. Он идёт с прогрессом и отменой.
- `execute_menu_item` может открыть модальное окно. Поэтому уровень `Administrative` выключен по умолчанию.

## Success criteria
- Перемещённый ассет сохраняет GUID, и ссылки на него в сценах целы
- Удаление используемого материала отклоняется со списком мест использования
- Правка свойства внутри префаба видна во всех экземплярах без изменения открытой сцены
- Claude создаёт скрипт, дожидается компиляции и вешает его на объект тремя вызовами
- Открытие сцены при несохранённых изменениях не показывает модальных окон
- `undo_operation` возвращает удалённый ассет вместе с его GUID

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -File tools/test-unity.ps1 -Platform EditMode`; линтер: `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** журнал команд фиксирует каждый вызов; пути изменённых файлов, причины отказа `AssetDatabase`, длительность обхода зависимостей

## Implementation Steps

### Task 1: Сцены и массовая работа с объектами

Управляет набором открытых сцен без модальных окон.

**Model:** sonnet/medium — повторяет образец `SceneTools`

**Files:**
- Create: `unity/com.unityaibridge/Tools/SceneManagementTools.cs`
- Modify: `unity/com.unityaibridge/Tools/GameObjectTools.cs`

- [x] добавить инструменты сцен на `EditorSceneManager`; `discard` закрывает без сохранения
- [x] сцена без пути при `save` возвращает `SCENE_DIRTY` с подсказкой вызвать `save_scene`
- [x] закрытие последней сцены и смену сцен в Play Mode отклонять с понятной ошибкой
- [x] добавить `duplicate_game_objects`, `update_game_objects`, `set_selection` с одной группой отмены
- [x] write tests: три режима `unsaved`, они же для сцены без пути, две сцены, последняя сцена, копия с потомками, одна несуществующая цель в списке
- [x] run tests - must pass before task 2

### Task 2: Поиск и чтение ассетов

Даёт агенту картину проекта без чтения YAML.

**Model:** sonnet/high — обратные ссылки требуют кэша и отмены

**Files:**
- Create: `unity/com.unityaibridge/Tools/Assets/ReferenceIndex.cs`
- Create: `unity/com.unityaibridge/Tools/AssetQueryTools.cs`

- [x] `find_assets` принимает синтаксис фильтра `AssetDatabase.FindAssets` и отдаёт путь, GUID, тип, размер
- [x] `get_asset` показывает свойства, вложенные ассеты и настройки импорта
- [x] `ReferenceIndex` строит обратные ссылки порциями с прогрессом и сбрасывается через `AssetPostprocessor`
- [x] учитывать ссылки открытых несохранённых сцен и `ProjectSettings/*.asset`
- [x] `find_unused_assets` отдаёт ассеты вне зависимостей сцен сборки, `Resources`, `StreamingAssets` и `ProjectSettings`; скрипты не выводит
- [x] write tests: поиск по типу, вложенный спрайт, циклическая зависимость, отмена обхода, сброс кэша, материал сцены сборки не считается лишним
- [x] run tests - must pass before task 3

### Task 3: Изменение ассетов

Создаёт, перемещает и удаляет ассеты с возможностью возврата.

**Model:** opus/high — действия вне Undo, ошибка теряет данные пользователя

**Files:**
- Create: `unity/com.unityaibridge/Tools/AssetEditTools.cs`
- Modify: `unity/com.unityaibridge/Editor/Journal/FileBackupService.cs` — папки

- [x] перед изменением вызвать `ctx.Files.Backup`, для папки — на всё содержимое; новые пути передать в `RegisterCreated`
- [x] для `.cs`, `.dll`, `.asmdef`, `.asmref`, `.rsp` требовать уровень `ScriptWrite`
- [x] `delete_assets` проверяет обратные ссылки всего списка до удаления первого ассета
- [x] `import_asset` копирует внешний файл только внутрь `Assets`, при совпадении имени возвращает `ASSET_EXISTS`
- [x] `set_import_settings` пишет свойства импортёра и вызывает `SaveAndReimport` один раз
- [x] после импорта читать `AssetImporter.GetImportLog` и возвращать ошибки как `TOOL_FAILED`
- [x] `create_asset` создаёт `ScriptableObject`, `Material`, `PhysicsMaterial`, остальные типы отклоняет; копирование, перемещение и папки добавить там же
- [x] write tests: GUID после перемещения и отмены, папка, занятый путь, `ASSET_IN_USE` из несохранённой сцены, импорт `.cs` без `ScriptWrite`, повреждённый файл
- [x] run tests - must pass before task 4

### Task 4: Префабы

Даёт полный цикл работы с префабами, вариантами и переопределениями.

**Model:** opus/high — вложенные префабы и выбор цели применения переопределений

**Files:**
- Create: `unity/com.unityaibridge/Tools/PrefabTools.cs`
- Create: `unity/com.unityaibridge/Editor/Objects/PrefabScope.cs`
- Modify: `unity/com.unityaibridge/Editor/Objects/ObjectResolver.cs`

- [x] `PrefabScope` загружает содержимое, проверяет `success` у `SaveAsPrefabAsset` и всегда выгружает
- [x] перед записью `PrefabScope` требует `AssetWrite`, делает `Backup` и отказывает в Play Mode или при несохранённых правках в Prefab Mode
- [x] добавить создание префаба и варианта, создание экземпляра, распаковку
- [x] `ObjectResolver` разбирает ссылку с `#`, и существующие инструменты объектов и компонентов работают внутри префаба
- [x] `get_prefab_overrides` перечисляет свойства, добавленные и удалённые компоненты и объекты с `overrideId`
- [x] применение при вложенности без `targetAsset` отклонять с `INVALID_ARGUMENTS`; модельный и неизменяемый префаб отклоняется с `PREFAB_IMMUTABLE`
- [x] write tests: вариант, вложенный префаб, одно переопределение из трёх, исключение посреди правки, компонент по возвращённому `id`, `AssetWrite` выключен, потерянный скрипт, отмена
- [x] run tests - must pass before task 5

### Task 5: Скрипты, типы и меню

Связывает правку кода с компиляцией и сценой.

**Model:** sonnet/high — прикрепление скрипта проходит через перезагрузку домена

**Files:**
- Create: `unity/com.unityaibridge/Tools/ScriptTools.cs`, `TypeTools.cs`, `MenuTools.cs`

- [x] `create_script` и `edit_script` пишут файл внутри `Assets` или локального пакета; ответ напоминает вызвать `recompile`
- [x] перед записью делать `Backup`; занятый путь у `create_script` — `ASSET_EXISTS`, ненайденная или неоднозначная замена — `INVALID_ARGUMENTS`
- [x] `attach_script` компилирует при необходимости и вешает компонент после перезагрузки через `CompleteWhen`
- [x] `find_types` и `get_type_info` отдают публичные члены, сериализуемые поля и путь к исходнику
- [x] `execute_menu_item` запрещает `File/Exit` и `File/New Project`; `list_menu_items` без внутреннего метода возвращает `TOOL_FAILED`
- [x] write tests: две замены в файле, неоднозначная замена, скрипт с ошибкой, имя класса не совпадает с файлом, отмена `attach_script` после перезагрузки
- [x] run tests - must pass before task 6

### Task 6: Verify success criteria

Прогоняет всё целиком и чинит найденное.

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1` для EditMode (156/156, EditMode 791/791)
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] check every statement in `## Success criteria` holds (тесты: `AssetEditToolsTests.Moved_asset_keeps_its_guid_and_the_references_and_goes_back`; `AssetEditToolsTests.Asset_used_by_an_unsaved_scene_is_not_deleted` и `SuccessCriteriaTests.Undone_delete_of_a_material_brings_back_the_guid_and_the_references_of_a_saved_scene`; `SuccessCriteriaTests.Property_changed_inside_a_prefab_is_seen_by_all_instances_and_no_scene_becomes_dirty`; `ScriptCompilationTests.Script_is_attached_after_the_reload_that_follows_its_compilation_and_undo_removes_it` (create_script + attach_script, два вызова вместо трёх); `SuccessCriteriaTests.Open_scene_with_unsaved_changes_ends_in_each_mode_without_waiting_for_anybody`)

### Task 7: Update documentation

Синхронизирует документы со сделанным.

**Model:** sonnet/low — описывает уже сделанное изменение

**Files:**
- Modify: `README.md`, `CHANGELOG.md`, `ROADMAP.md`, `docs/custom-tools.md`

- [x] добавить новые инструменты в каталог `README.md` с уровнем доступа и примером
- [x] добавить ссылку на содержимое префаба в `docs/custom-tools.md`
