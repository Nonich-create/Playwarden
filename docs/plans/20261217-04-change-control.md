# Контроль изменений, пакетные операции и окно плагина

## Overview
Claude может менять проект, но человеку трудно увидеть, что именно он сделал, и вернуть всё к нужному моменту. План добавляет историю с описанием изменений, контрольные точки, пробный прогон и пакетное выполнение. Окно в редакторе показывает работу агента и позволяет остановить её одной кнопкой. Для случаев без готового инструмента появляется выполнение C#-кода под отдельным уровнем доступа.

## Non-goals
- Полная атомарность: Unity её не даёт
- Коммиты и ветки git от имени плагина, это Claude делает сам
- Песочница для C#-кода: код работает с правами редактора
- Пробный прогон для инструментов, которые его не объявили
- Подтверждения в окне Unity: их показывает клиент

## Context
- Инструмент — статический метод с `[BridgeTool]` из `UnityAiBridge.Sdk`, образец в `unity/com.unityaibridge/Tools/SceneTools.cs`. Сервер меняют только `dryRun` и `execute_csharp`.
- Группу Undo открывает и закрывает диспетчер. Внутри инструмента `Undo.IncrementCurrentGroup` вызывать нельзя.
- `Undo` не покрывает файлы. Их копии лежат в `Library/UnityAiBridge/backups/<requestId>/`.
- `ObjectChangeEvents.changesPublished` приходит раз в кадр, уже после возврата из инструмента, и смешивает соседние команды.
- `SaveScene` без пути открывает модальное окно для новой сцены и вешает мост.
- `Assembly.Load` в редакторе не выгружает сборки до перезагрузки домена.
- `StartPlan.txt`, раздел 13, перечисляет обязательные поля и кнопки окна.

## Approach

### Shape
История строится поверх существующего журнала команд: к записи добавляются список затронутых объектов и файлов. Контрольная точка — это копия сцен и изменённых файлов с отметкой места в журнале. Пакетный вызов выполняет несколько инструментов одной командой и одной группой отмены.

Код C# проходит через сервер: он превращает текст в сборку, а редактор проверяет уровень доступа и запускает её. Окно плагина на UI Toolkit подписано на журнал, диспетчер и соединения и само ничего не выполняет.

### Contracts
- `get_operation_history(limit, cursor, tool, onlyChanges)`: `requestId, tool, client, time, state, summary, changedObjects[], changedFiles[]`; `mayHaveChangedMore` — у команд, действие которых видно не полностью (код, `Administrative`, прерванные), `onlyChanges` их показывает
- `create_checkpoint(name)`, `list_checkpoints()`, `restore_checkpoint(id)`, `delete_checkpoint(id)`
- Ответ `restore_checkpoint`: `automaticCheckpoint` — последнее целое состояние (после оборванных восстановлений — до первого из них), `halfRestoredCheckpoint` — что осталось от оборванного
- Точка: `Library/UnityAiBridge/checkpoints/<id>.json` с полным списком `files[]{path, hash}`; хранится 20, среди них всегда первая точка нынешнего запуска редактора; удалённые перечислены в `removed`
- Содержимое: `Library/UnityAiBridge/checkpoints/blobs/<hash>`; удаляется, когда на него не ссылается ни одна точка
- `execute_batch(steps[]{tool, args}, stopOnError = true, dryRun = false)`, максимум 50 шагов; ссылка на результат шага — `$steps[0].id`
- Ответ пакета: `steps[]{ok, data, error}`, `rolledBack`, `remainingFiles[]`; при `stopOnError = false` отката нет
- `[BridgeTool]`: новое свойство `SupportsDryRun`; `ToolContext.IsDryRun`, `ToolContext.ReportChange(string target, string before, string after)`
- `call`: новое поле `dryRun`; `protocolVersion` становится 2; сервер добавляет аргумент `dryRun` в схему инструментов с `SupportsDryRun`
- `execute_csharp(code, timeoutMs)`: уровень `CodeExecution`; код — тело метода с `ctx` и `return`, до 50 000 символов (проверяют сервер и редактор)
- `execute_csharp` — инструмент сервера; в редакторе ему отвечают `get_compile_references` и `run_compiled_code(assemblyBase64, source)`, скрытые из `toolList`
- `COMPILATION_FAILED`: `diagnostics[]{line, column, message}`
- `get_changes_since(revision?)`: `revision, created[], changed[], deleted[]`, элемент — `{target, source: agent|user}`
- `revision`: `<GUID домена>:<номер>`; без аргумента возвращается текущая, для старой — `fullRefreshRequired: true`
- Меню окна: `Window/Unity AI Bridge`
- Состояние редактора `Stopped` пишется в файл экземпляра; каждый `call` получает `AGENT_STOPPED`
- Кнопки: Connect открывает порт, Disconnect закрывает сессии и порт и отбрасывает ещё не начатые команды, Reconnect закрывает и открывает порт (очередь остаётся), Start ещё и снимает остановку
- Вкладка Checkpoints: список, Create Checkpoint, Restore после вопроса. Кнопки окна не зависят от уровней и остановки: уровни ограничивают агентов

### Decisions
- **Контрольная точка копирует файлы** вместо git-коммита. Она работает в проектах без репозитория и не трогает историю пользователя.
- **Пробный прогон пакета выполняет шаги и откатывает группу Undo** вместо имитации. Иначе `$steps[0].id` указывал бы на несуществующий объект.
- **В пакет нельзя вложить `Destructive`-инструмент.** Иначе одно разрешение на пакет обходило бы подтверждения клиента.
- **C# компилирует сервер** вместо редактора. Не нужны сторонние библиотеки в Unity и перезагрузка домена.
- **Пакет останавливается на первой ошибке и откатывает группу Undo.** Файловые изменения остаются, и ответ перечисляет их отдельно.
- **Аварийная остановка сохраняется до нажатия Start**, даже после перезагрузки домена. Иначе агент продолжил бы сам.
- **Первая точка запуска редактора не вытесняется.** Иначе агент, который делает много точек, молча удалил бы состояние до своей работы.
- **Восстановление не меняет версию моста.** Её записи в `manifest.json` и `packages-lock.json` остаются нынешними, иначе код заменил бы сам себя.

## Risks and open questions
- Восстановление точки теряет правки человека, сделанные после неё. Перед восстановлением создаётся автоматическая точка.
- Бесконечный цикл в `execute_csharp` вешает редактор. Прервать его нельзя, сервер сообщает о зависании главного потока.
- Восстановление может оборваться при падении редактора. После запуска `list_checkpoints` показывает незаконченное и предлагает автоматическую точку.
- Копии занимают место. Размер точки показывается в ответе, старые удаляются.

## Success criteria
- По истории видно, какие объекты и файлы изменил каждый вызов
- После восстановления точки сцена и файлы совпадают с состоянием на момент её создания
- Пакет из 10 объектов создаётся одним вызовом и отменяется одним `undo_operation`
- Пробный прогон показывает изменения и ничего не меняет
- `execute_csharp` отказывает, пока уровень выключен, и возвращает значение, когда включён
- `get_changes_since` возвращает только изменения после ревизии и различает правки агента и человека
- Emergency Stop прекращает выполнение команд до нажатия Start

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -File tools/test-unity.ps1 -Platform EditMode`; линтер: `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** журнал команд; контрольные точки с id и размером, аварийная остановка с причиной, текст и итог каждого `execute_csharp`

## Implementation Steps

### Task 1: История с описанием изменений

Отвечает на вопрос «что сделал агент» и нужна окну и точкам.

**Model:** sonnet/high — нужно собрать изменения из Undo, файлов и явных отметок без дублей

**Files:**
- Create: `unity/com.unityaibridge/Editor/History/ChangeRecorder.cs`
- Create: `unity/com.unityaibridge/Editor/BuiltinTools/HistoryTools.cs`
- Modify: `unity/com.unityaibridge/Editor/Journal/CommandJournal.cs`

- [x] `ChangeRecorder` собирает изменения команды из `Undo.postprocessModifications`, `ObjectChangeEvents`, копий файлов и `ReportChange`
- [x] закрывать запись после ближайшего `changesPublished`; следующую изменяющую команду до этого не начинать
- [x] записать `summary`, `changedObjects` и `changedFiles` в журнал; старые записи без полей читаются как пустые
- [x] добавить `get_operation_history` с фильтрами и пагинацией
- [x] write tests: создание, изменение поля, удаление, изменение файла, команда без изменений, две команды подряд, запись старого формата
- [x] run tests - must pass before task 2

### Task 2: Контрольные точки

Даёт возврат к известному состоянию там, где Undo бессилен.

**Model:** opus/high — восстановление перезаписывает файлы пользователя

**Files:**
- Create: `unity/com.unityaibridge/Editor/History/CheckpointService.cs`
- Create: `unity/com.unityaibridge/Editor/BuiltinTools/CheckpointTools.cs`

- [x] `create_checkpoint` вызывает `SaveAssets`, сохраняет открытые сцены и складывает `Assets`, `Packages`, `ProjectSettings` в хранилище по хешу
- [x] сцену без пути отклонять с `SCENE_DIRTY`, вызов в Play Mode — с `WRONG_EDITOR_STATE`
- [x] `restore_checkpoint` создаёт автоматическую точку и открывает пустую сцену, чтобы Unity не спросила о перезагрузке
- [x] затем возвращает файлы, удаляет появившиеся после точки, импортирует и открывает прежние сцены
- [x] ход писать в `restore.json`, завершать через `CompleteWhen` после компиляции; более ранние операции пометить неотменяемыми
- [x] объявить `restore_checkpoint` уровня `Administrative` и `Destructive`, запретить в Play Mode
- [x] write tests: изменённый файл, новый файл, удалённый файл, сцена без пути, изменённый скрипт, сбой посреди восстановления, восстановление самой старой из 20 точек
- [x] run tests - must pass before task 3

### Task 3: Пакеты и пробный прогон

Сокращает число вызовов и показывает последствия заранее.

**Model:** opus/high — подстановка результатов, частичные ошибки и откат

**Files:**
- Create: `unity/com.unityaibridge/Editor/BuiltinTools/BatchTools.cs`
- Modify: `unity/com.unityaibridge/Sdk/*.cs`, `Editor/Registry/ToolInvoker.cs`, `Protocol/*.cs`
- Modify: `src/UnityAiBridge.Server/Mcp/UnityTool.cs`, `ToolCatalog.cs`
- Modify: `unity/com.unityaibridge/Tools/GameObjectTools.cs`, `ComponentTools.cs`

- [x] `execute_batch` выполняет шаги в одной группе Undo и подставляет `$steps[n].поле`
- [x] до начала проверить у каждого шага доступ, включённость и `Modes`; `Destructive`, `CompleteWhen` и вложенные пакеты отклонить
- [x] сервер переходит на протокол 2 и передаёт `dryRun` в `call`
- [x] пробный прогон отклоняется с перечнем инструментов без `SupportsDryRun`
- [x] включить пробный прогон для создания, удаления, трансформа и свойств компонентов
- [x] write tests: ссылка на прошлый шаг, ошибка посередине, запрещённый шаг, 51 шаг, пробный прогон без следов, ссылка на созданный объект в пробном прогоне
- [x] run tests - must pass before task 4

### Task 4: Выполнение C#

Закрывает операции, для которых нет инструмента.

**Model:** opus/high — чувствительно к безопасности, работа разделена между двумя процессами

**Files:**
- Create: `src/UnityAiBridge.Server/CodeExecution/ScriptCompiler.cs`
- Create: `unity/com.unityaibridge/Editor/BuiltinTools/CodeTools.cs`
- Modify: `src/UnityAiBridge.Server/UnityAiBridge.Server.csproj` — пакет `Microsoft.CodeAnalysis.CSharp`

- [x] редактор отдаёт пути загруженных сборок, кроме динамических и загруженных из памяти; сервер компилирует код с ними и возвращает ошибки с номерами строк пользователя
- [x] редактор проверяет `CodeExecution` до компиляции и повторно перед запуском
- [x] выполнить код в главном потоке внутри группы Undo и сериализовать результат с ограничением размера
- [x] write tests: возврат значения, ошибка компиляции, исключение, выключенный уровень, два вызова подряд, изменение сцены и его отмена
- [x] run tests - must pass before task 5

### Task 5: Изменения с прошлой проверки

Позволяет агенту не перечитывать всю сцену.

**Model:** sonnet/high — события приходят пачками и теряются при перезагрузке

**Files:**
- Create: `unity/com.unityaibridge/Editor/History/ChangeFeed.cs`
- Modify: `unity/com.unityaibridge/Editor/BuiltinTools/HistoryTools.cs`

- [x] `ChangeFeed` накапливает события `ObjectChangeEvents.changesPublished` и импорта ассетов с растущей ревизией, максимум 5000
- [x] смена сцены, перезагрузка домена и переполнение делают старые ревизии недействительными
- [x] добавить `get_changes_since`, где правки человека отмечены отдельно от правок агента
- [x] write tests: правка агента, правка человека, переполнение, ревизия до перезагрузки
- [x] run tests - must pass before task 6

### Task 6: Окно плагина

Показывает человеку, что делает агент, и даёт остановить его.

**Model:** sonnet/high — много состояний интерфейса, подписки переживают перезагрузку домена

**Files:**
- Create: `unity/com.unityaibridge/Editor/UI/BridgeWindow.cs`, `BridgeWindow.uxml`, `BridgeWindow.uss`
- Modify: `unity/com.unityaibridge/Editor/BridgeBootstrap.cs`, `Editor/Security/AccessPolicy.cs`

- [x] вкладка состояния: подключение, адрес, экземпляр, агенты, текущая операция, очередь, ошибки
- [x] вкладка истории: операции с изменениями и кнопкой отмены
- [x] вкладка инструментов: поиск, включение инструментов, категорий и уровней доступа
- [x] кнопки Start, Connect, Disconnect, Reconnect, Cancel Current, Cancel All, Emergency Stop, Clear Logs, Refresh Tools
- [x] Emergency Stop отменяет текущую, ожидающие и стоящие в очереди команды и ставит сохраняемый флаг; соединения остаются, чтобы отвечать `AGENT_STOPPED`
- [x] write tests: флаг остановки после перезагрузки, отказ `AGENT_STOPPED`, окно без агентов, переключение уровня
- [x] run tests - must pass before task 7

### Task 7: Verify success criteria

Прогоняет всё целиком и чинит найденное.

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1` для EditMode
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] check every statement in `## Success criteria` holds

### Task 8: Update documentation

Описывает новые возможности и их границы.

**Model:** sonnet/medium — объясняет пределы отмены и точек

**Files:**
- Modify: `README.md`, `CLAUDE.md`, `CHANGELOG.md`, `ROADMAP.md`, `docs/architecture.md`, `docs/protocol.md`
- Create: `docs/undo-and-checkpoints.md`

- [x] `docs/undo-and-checkpoints.md`: что возвращает Undo, что копии файлов, что точка
- [x] обновить описание протокола версии 2 и уровень `CodeExecution`
- [x] отметить план в `ROADMAP.md` и `CHANGELOG.md`
