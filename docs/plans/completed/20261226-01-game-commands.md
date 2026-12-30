# Команды игры для агента

## Overview
Агент сейчас меняет игру только полями (`set_runtime_value`). Сценарий «выдать предмет, начать бой, загрузить сохранение» требует `execute_csharp`, который пользователь включает отдельно. После плана игра помечает свои методы атрибутом-командой. Агент видит список команд и вызывает их в Play Mode на обычном уровне доступа. Непомеченный метод вызвать нельзя.

## Non-goals
- Вызов методов без пометки: для этого остаётся `execute_csharp`
- Команды в Edit Mode: они могли бы менять ассеты без журнала
- Ожидание асинхронной команды
- Рантайм-сборка пакета с атрибутом

## Context
- Пакет весь редакторский. Игра не может сослаться на атрибут из `Sdk`, поэтому атрибут ищется по имени типа.
- Инструменты живут в `Editor/BuiltinTools`: им нужны внутренние `MemberAccessor` и `MemberJson`. `ToolLog`, `GameState`, `SceneAccess` и `Paging` из `Tools` оттуда не видны. Журнал пишет `BridgeLog.Trace`.
- `Editor/Objects/MemberAccessor.cs` — `FromJson` приватный метод экземпляра. Перевод нужно вынести, а не копировать: формы значений должны совпадать с `set_runtime_value`.
- `TypeCache` видит и редакторские сборки пакетов и проекта
- `Tests/Editor/Dispatching/BatchTests.cs` — `Tools_that_may_wait_are_declared` перечисляет все инструменты с `AllowInBatch = false`
- `ToolTextTests` отклоняет в текстах `snake_case`-слова, которые не имена инструментов. Примеры команд в описаниях пишутся в camelCase.

## Approach

### Shape
Поиск команд — один класс в `Editor`. Он находит все типы-атрибуты с именем `AgentCommandAttribute` через `TypeCache`, затем методы с ними. Берутся только методы из сборок игры. Имя команды — имя из атрибута или имя метода. Описание берётся из свойства `Description` атрибута, если оно есть.

Два инструмента. Первый перечисляет команды с параметрами. Второй вызывает одну команду: находит экземпляр компонента, переводит аргументы, вызывает метод и возвращает результат. Ошибка внутри метода игры приходит как `TOOL_FAILED` с текстом исключения, помеченным как данные игры.

### Flow
Агент вызывает `run_game_command("giveGold", {amount: 50})`. Мост находит метод. Для метода экземпляра он берёт `target` или единственный активный экземпляр типа. Аргументы переводятся по именам параметров. Метод выполняется в главном потоке, результат возвращается JSON.

### Contracts
- атрибут игры: класс с именем `AgentCommandAttribute` в любом пространстве имён; необязательные конструктор `(string name)` и свойство `string Description`
- источники команд: `CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies)` и `UnityAiBridge.TestComponents`; метод из редакторской сборки — в списке с `unsupported: "editor assembly"`
- `unsupported`: возвращает `Task` или `IEnumerator`, `async void` (`AsyncStateMachineAttribute`), параметр `ref`, `out` или указатель, обобщённый метод
- `list_game_commands()` — `ReadOnly`, `Modes = Any`, `UsesUndo = false`; `commands[]`: `name`, `type`, `method`, `isStatic`, `description?`, `parameters[]` (`name`, `type`, `optional`, `default?`), `instances?` (только в Play Mode), `conflict?`, `unsupported?`
- `run_game_command(name, args?, target?)` — `SceneWrite`, `Modes = Play`, `UsesUndo = false`, `AllowInBatch = false`; `args` — объект по именам параметров
- экземпляры ищет `Object.FindObjectsByType` без неактивных, вместе с DontDestroyOnLoad; объекты с `HideFlags.HideAndDontSave` исключены
- ответ `run_game_command`: `name`, `target?` (id объекта), `result` (JSON или null), `truncated?` (текст `MemberJson.Notes`), `frame`
- ошибки: `INVALID_ARGUMENTS` — нет команды, конфликт имён, `unsupported`, лишний или недостающий аргумент, значение не подходит; `AMBIGUOUS_OBJECT` — без `target` экземпляров больше одного; `OBJECT_NOT_FOUND` — ни одного; `WRONG_EDITOR_STATE` — Edit Mode; `TOOL_FAILED` — исключение игры
- `internal static object? MemberAccessor.Convert(JToken token, Type type, string place, IObjectResolver objects)`; `Write` вызывает его же; `place` для аргумента — `args.<name>`
- журнал: `BridgeLog.Trace` с именем команды, типом, id цели и `requestId`; значения аргументов не пишутся

### Decisions
- **Поиск атрибута по имени** rather than тип из пакета: игра собирается и без моста.
- **Только сборки игры** rather than все сборки: редакторский код с той же пометкой менял бы проект мимо журнала.
- **Единственный экземпляр подставляется сам** rather than обязательный `target`: у менеджеров игры обычно один экземпляр.
- **`SceneWrite`** rather than новый уровень: метод помечен самой игрой, это её согласие на вызов.
- **Асинхронные методы не вызываются** rather than запуск без ожидания: незаметно брошенная работа хуже явного отказа.

## Risks and open questions
- Команда игры меняет ассет в памяти редактора — описание предупреждает так же, как у `set_runtime_value`
- Команда игры зависает навсегда — главный поток заблокирован; защиты нет, как у `execute_csharp`; риск указан в описании

## Success criteria
- Команда, помеченная атрибутом из тестовой сборки, видна в `list_game_commands` с параметрами и описанием
- `run_game_command` вызывает метод экземпляра и статический метод и возвращает результат
- Непомеченный публичный метод и метод редакторской сборки вызвать нельзя
- Исключение игры приходит как `TOOL_FAILED`, а игра продолжает работать
- В Edit Mode `run_game_command` отвечает `WRONG_EDITOR_STATE`

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный в конце); линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** `BridgeLog.Trace` на каждый вызов команды и на исключение игры, с `requestId`; аргументы и результат в журнал не попадают

## Implementation Steps

### Task 1: Поиск команд

Каталог команд и `list_game_commands`. Вызов берёт метод из каталога, поэтому каталог идёт первым.

**Model:** sonnet/medium — поиск через `TypeCache` по готовому образцу

**Files:**
- Create: `unity/com.unityaibridge/Editor/Commands/GameCommands.cs`, `Editor/BuiltinTools/CommandTools.cs`, `Tests/Components/CommandProbe.cs`, `Tests/Editor/CommandToolsTests.cs`

- [x] `GameCommands` собирает методы типов `AgentCommandAttribute` из сборок игры, имя и описание читает отражением
- [x] `GameCommands` помечает `unsupported` и `conflict` по правилам из Contracts
- [x] `list_game_commands` выдаёт каталог, а в Play Mode — число экземпляров
- [x] `CommandProbe` объявляет свой `AgentCommandAttribute` и методы: экземпляр, статический, с умолчанием, `Task`, `async void`, `out`
- [x] write tests: имя из атрибута и без, описание, параметры с умолчанием, конфликт имён, все виды `unsupported`, непомеченный метод не виден, метод редакторской сборки помечен
- [x] run tests - must pass before task 2

### Task 2: Вызов команды

**Model:** opus/high — разбор аргументов, выбор экземпляра и границы ошибок игры

**Files:**
- Modify: `Editor/Objects/MemberAccessor.cs`, `Editor/BuiltinTools/CommandTools.cs`, `Tests/Editor/Dispatching/BatchTests.cs`
- Create: `Tests/Editor/CommandPlayModeTests.cs` по образцу `TilemapPlayModeTests`

- [x] вынести перевод значения в `MemberAccessor.Convert`, `Write` переводит через него
- [x] `run_game_command` проверяет режим, команду, аргументы и экземпляр до вызова
- [x] исключение из `TargetInvocationException` превращается в `TOOL_FAILED` через `MemberAccessor.Describe`
- [x] добавить `run_game_command` в список `Tools_that_may_wait_are_declared`
- [x] write tests: метод с `target`, единственный экземпляр, экземпляр в DontDestroyOnLoad, два экземпляра, статический, недостающий и лишний аргумент, enum и вектор, исключение игры, `unsupported` отклонён, Edit Mode, вызов в пакете отклонён
- [x] прежние тесты `set_runtime_value` проходят без правок
- [x] run tests - must pass before task 3

### Task 3: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2` без `-Quick`
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [x] check every statement in `## Success criteria` holds

### Task 4: Update documentation

**Model:** sonnet/medium — новое понятие для авторов игр: как пометить метод

- [x] добавить инструменты в каталог `README.md`, в `CHANGELOG.md` и в `skills/unity-ai-bridge/references/tools.md`
- [x] в `docs/playtest.md` описать `AgentCommandAttribute` с примером в три строки и правила `unsupported`
- [x] записать новые ловушки в `CLAUDE.md`, если они появились
