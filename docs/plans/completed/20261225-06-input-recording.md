# Запись и повтор ввода игры

## Overview
Ошибку, которую человек поймал руками, агент повторить не может: он не знает, что нажимали. Сценарии агента тоже пропадают после вызова. После плана мост записывает ввод, пока вы играете, и сохраняет сценарии агента в тот же каталог записей. Агент проигрывает любую запись с исходными паузами, следит за значениями и делает снимки, как в `simulate_input`.

## Non-goals
- Старый Input Manager (`UnityEngine.Input`): его ввод не подделать, как и в `simulate_input`
- Детерминизм игры: физику и случайные числа повтор не фиксирует
- Сенсорный ввод и перо при записи: только клавиатура, мышь, геймпад
- Запись звука или видео

## Context
- `Tools.InputSystem/` — сборка только при Input System (`UAB_INPUT_SYSTEM`); `InputTakeover` отрезает настоящие клавиатуру и мышь на время сценария
- `Tools/Common/InputScenario.cs` ведёт сценарий по кадрам через `FrameWatcher`, с `WatchedSource` и снимками; его данные статические и пропадают при перезагрузке домена
- `Tools/InputTools.cs` `InputStep` — формат шага; проверка шагов — `Tools/Common/InputSteps.cs`
- Input System 1.18 в проекте тестов, `InputEventTrace` в ней есть
- `BatchTests.Tools_that_may_wait_are_declared` — список `AllowInBatch = false` и число `CompleteWhen` (сейчас 22)
- В batchmode нет настоящих устройств, а `Application.isFocused` зависит от порядка тестов: фильтры записи нужно подменять, как `InputTakeover.IsReal` в `InputToolsTests`
- `ReplayController.PlayAllEventsAccordingToTimestamps` без скорости; по умолчанию события идут на записанные id устройств, а их `InputTakeover` отключает
- `InputEventTrace` по умолчанию — кольцевой буфер 1 МБ: старые события затираются молча

## Approach

### Shape
Запись хранится в `Library/UnityAiBridge/Recordings/<name>/`. Там описание и данные одного из двух видов. Вид `events` — поток событий настоящих устройств, записанный `InputEventTrace`. Вид `steps` — шаги `simulate_input` в его же формате.

Начало записи включает слежение за событиями настоящих клавиатуры, мыши и геймпада. Устройства моста не пишутся. Запись кончается вызовом остановки, выходом из Play Mode, по сроку или по заполнению буфера. Пока у редактора нет фокуса, события не пишутся. У `simulate_input` появляется необязательное имя, под которым он сохраняет свои шаги. Повтор берёт запись, отрезает настоящие устройства и подаёт события на виртуальные того же вида с исходными паузами. В конце все виртуальные устройства отпускаются. Он следит за значениями и снимает кадры той же частью `InputScenario`.

### Flow
Человек: агент вызывает начало записи, человек играет и выходит из Play Mode, запись сохраняется сама. Агент видит её в списке, входит в Play Mode той же сцены и проигрывает с наблюдением за полями.

### Contracts
- `start_input_recording(name, maxSeconds?)` — `ReadOnly`, Play; `maxSeconds` по умолчанию 300, не больше 1800; имя `[A-Za-z0-9_-]{1,64}`, занятое — ошибка
- `stop_input_recording()` — `ReadOnly`, Play; ответ `name`, `seconds`, `events`, `devices`
- `list_input_recordings(limit?, cursor?)` — `ReadOnly`; строки `name`, `kind` (`events` | `steps`), `seconds`, `scene`, `created`
- `delete_input_recording(name)` — `AssetWrite`, `UsesUndo = false`, `Destructive = true`
- `replay_input(name, watch?, screenshotEvery?, maxSize?, speed?)` — ⚠️ `SceneWrite`, не `ReadOnly`: повтор подаёт игре тот же ввод, что и `simulate_input`, и с `ReadOnly` обходил бы его уровень; Play, `AllowInBatch = false`, `CompleteWhen`; `speed` 0.25–4; ответ как у `simulate_input` плюс `sceneMatches`, `screenMatches`, `skippedEvents`, `unmappedDevices`
- отображение: каждое записанное устройство → виртуальное того же вида через `WithDeviceMappedFromTo`; лишние устройства пропускаются и считаются
- `kind: steps` — `speed` масштабирует паузы шагов `wait`
- запись во время `simulate_input` или `replay_input` и они во время записи — `WRONG_EDITOR_STATE`
- `simulate_input(..., saveAs?)` — новое необязательное имя записи `steps`
- `meta.json`: `kind`, `state` (`recording` | `done` | `truncated`), `stopReason`, `scene`, `screen` `{w,h}`, `seconds`, `created`, `unityVersion`, `devices`, у `events` — `firstEventAt` и `resets`; данные: `events.inputtrace` или `steps.json`
- ошибки: `OBJECT_NOT_FOUND` для имени, `WRONG_EDITOR_STATE` для записи вне игры и для второй записи сразу, `INPUT_BACKEND_UNSUPPORTED` без Input System

### Decisions
- **Двоичный `InputEventTrace`** rather than перевод событий в шаги: перевод теряет аналоговые оси и точное время, а формат Unity читает и пишет сам.
- **Запись в `Library`** rather than в `Assets`: записи не нужны в сборке игры и не должны попадать в контроль версий сами.
- **Без фокуса не писать** rather than писать всё: иначе в запись попадёт ввод в других программах, например пароль.
- **Своя подача событий по кадрам** rather than `PlayAllEventsAccordingToTimestamps`: у него нет скорости, а события надо направить на виртуальные устройства.
- **Растущий буфер с пределом и остановкой** rather than кольцевого: обрезанное начало даёт повтор из состояния, которого в игре не было.
- **Другая сцена — предупреждение** rather than отказ: иногда запись нарочно проигрывают на другом уровне.

## Risks and open questions
- Повтор расходится с записью из-за физики и случайности — ответ даёт `watch` и снимки, чтобы увидеть, где разошлось; это ограничение в описании инструмента
- Перезагрузка домена во время записи теряет её — запись сбрасывается в файл раз в 5 с; при загрузке редактора запись в состоянии `recording` без живого записывающего становится `truncated`
- Раскладка клавиатуры человека другая — Input System пишет клавиши по положению, повтор совпадает

## Success criteria
- Ввод, сделанный на виртуальной клавиатуре в тесте, после повтора двигает тестовый объект в ту же точку с точностью 0,05
- Выход из Play Mode сохраняет идущую запись, и она есть в списке
- Сценарий `simulate_input` с `saveAs` повторяется `replay_input` с тем же итогом
- Во время повтора настоящая мышь не мешает, после него ввод возвращается
- События при потерянном фокусе в запись не попадают

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный в конце); линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** журнал команд фиксирует каждый вызов; `Debug.Log` моста при автоматической остановке записи с причиной и числом событий

## Implementation Steps

### Task 1: Хранилище записей

**Model:** sonnet/medium — файлы, имена и список по образцу `BuildReports`

**Files:**
- Create: `unity/com.unityaibridge/Tools/Common/InputRecordings.cs`, `Tools/RecordingTools.cs`, `Tests/Editor/RecordingToolsTests.cs`

- [x] `InputRecordings` пишет и читает `meta.json`, проверяет имя, перечисляет записи по дате
- [x] `list_input_recordings` и `delete_input_recording` поверх него
- [x] write tests: имя с `..` и пробелом отклонено, список по дате, листание, удаление, битый `meta.json` пропускается с пометкой
- [x] run tests - must pass before task 2

### Task 2: Сохранение сценария агента

**Model:** sonnet/medium — небольшое расширение готового инструмента

**Files:**
- Modify: `unity/com.unityaibridge/Tools/InputTools.cs`, `Tests/Editor/InputToolsTests.cs`

- [x] `simulate_input` принимает `saveAs`; имя проверяется до начала сценария
- [x] шаги сохраняются в `steps.json` после успешного конца сценария
- [x] write tests: запись создана, занятое имя — ошибка до ввода, неудачный сценарий запись не создаёт
- [x] run tests - must pass before task 3

### Task 3: Запись настоящего ввода

**Model:** opus/high — `InputEventTrace`, фокус, срок и выход из игры

**Files:**
- Create: `unity/com.unityaibridge/Tools.InputSystem/InputRecorder.cs`
- Modify: `Tools/IInputBackend.cs`, `Tools/RecordingTools.cs`, `Tests/Editor/RecordingToolsTests.cs`

- [x] интерфейс записи в `IInputBackend.cs`, реализация в `InputRecorder` на `InputEventTrace` с `growBuffer` и пределом 64 МБ
- [x] фильтр: `InputTakeover.IsReal(device) && !VirtualDevices.IsOurs(device)` и подменяемый `InputRecorder.IsFocused`
- [x] сброс в файл раз в 5 с; остановка при выходе из игры, по сроку и по полному буферу с `stopReason`
- [x] `[InitializeOnLoad]` вне процессов импорта переводит зависшие `recording` в `truncated`
- [x] write tests: виртуальная клавиатура записана при подменённых фильтрах, без фокуса пусто, срок и полный буфер останавливают, выход из игры сохраняет, вторая запись и запись во время `simulate_input` — ошибка, зависшая запись — `truncated`
- [x] run tests - must pass before task 4

### Task 4: Повтор записи

**Model:** opus/high — время событий, отображение устройств, ожидание через `CompleteWhen`

**Files:**
- Modify: `unity/com.unityaibridge/Tools/RecordingTools.cs`, `Tools.InputSystem/InputRecorder.cs`, `Tools/Common/InputScenario.cs`, `Tests/Editor/RecordingToolsTests.cs`, `Tests/Editor/Dispatching/BatchTests.cs`

- [x] `events`: `VirtualDevices.Require`, `WithDeviceMappedFromTo`, затем `PlayOneEvent` из `InputSystem.onBeforeUpdate`, пока время события не больше прошедшего, умноженного на `speed` (сделано без `ReplayController`: `InputReplay` сам перебирает события и шлёт `InputSystem.QueueEvent` с подменой id, иначе события лишних устройств не пропустить)
- [x] `steps`: повтор через существующий `InputScenario`
- [x] `watch` и снимки — тем же `InputScenario`; `InputTakeover` на время повтора; в конце при любом исходе каждому виртуальному устройству — состояние по умолчанию
- [x] добавить `replay_input` в список `BatchTests.Tools_that_may_wait_are_declared` по алфавиту, число `CompleteWhen` 22 → 23 (на деле было 23, стало 24)
- [x] write tests: объект пришёл в ту же точку, `speed` 2 вдвое быстрее, другая сцена — `sceneMatches: false`, зажатая в конце клавиша отпущена, перезагрузка домена — `TOOL_FAILED` и ввод возвращён, нет записи — `OBJECT_NOT_FOUND`
- [x] run tests - must pass before task 5

### Task 5: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2` без `-Quick` (сервер 254/254; EditMode 2812: 2798 прошли, 0 упали, 14 пропущены)
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [x] check every statement in `## Success criteria` holds

### Task 6: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [x] добавить инструменты в каталог `README.md`, в `CHANGELOG.md` и в `skills/unity-ai-bridge/references/tools.md`
- [x] описать запись и повтор в `docs/playtest.md` и в скилле: когда просить человека сыграть
- [x] записать новые ловушки в `CLAUDE.md`, если они появились

## Post-Completion
Проверить вручную: записать свой заезд в гонке, выйти из игры, дать агенту повторить его и сравнить место финиша.
