# Серии прогонов для баланса

## Overview
Агент может запустить команду игры один раз, но не может узнать, чем в среднем кончается бой. Для баланса нужны сотни прогонов с разными числами. После плана агент одним вызовом играет сценарий много раз с несколькими наборами параметров. В ответ он получает распределение исходов по каждому набору.

## Non-goals
- Перезагрузка сцены между прогонами: начальное состояние ставит стартовая команда игры
- Автоматический перебор сетки параметров и подбор лучших чисел: наборы называет агент
- Смена `timeScale` самим инструментом: для этого есть `set_time_scale`
- Прогоны в Edit Mode и в собранной игре
- Сохранение серии в файл

## Context
- `Tools` видит только `Sdk`, а вызов команд лежит во внутренних методах `CommandTools` в `Editor`. `FrameWatcher`, `WaitCondition` и `WatchedSource` лежат в `Tools`.
- Инструмент с параметром внутреннего типа `Sdk` должен лежать во внутреннем классе, как `CommandTools`.
- После `CompleteWhen` очередь свободна: другие команды выполняются между кадрами серии.
- Сервер ждёт ответа 120 с, затем агент спрашивает итог через `get_operation`.
- `FrameWatcher` проверяет раз в кадр игры и на паузе молчит. Проверка не должна бросать исключений.
- `WatchedSource.List` сразу ищет объекты, а их может создать только стартовая команда.
- `MemberJson` отдаёт NaN и бесконечность строками.
- `BatchTests.Tools_that_may_wait_are_declared` хранит список инструментов и число мест `CompleteWhen` (сейчас 24). Параллельные планы меняют то же число.

## Approach

### Shape
Вызов команды игры выделяется из существующего инструмента в отдельный класс сборки редактора. Он доступен сборке инструментов через внутренний интерфейс в SDK. Прежний инструмент вызывает команды через него же.

Новый инструмент и исполнитель серии лежат в обычной сборке инструментов. Исполнитель живёт в статическом поле и работает раз в кадр игры. Отдельный класс без Unity считает статистику. Операция ожидания следит за сроками и паузой и отдаёт накопленный ответ.

### Flow
Прогон начинается стартовой командой с аргументами набора. Если условия конца нет, исходом служит результат команды, и за кадр проходит много прогонов. Если условие есть, исполнитель проверяет его в каждом следующем кадре. Затем он читает исходы и переходит к следующему прогону.

Наборы чередуются: первый прогон каждого набора, затем второй. Прерванная серия поэтому сравнима по всем наборам.

### Contracts
- `run_game_series(start, sets?, runs?, seed?, until?, outcomes?, maxSeconds?, maxMinutes?)` — категория `Play`, `SceneWrite`, `Modes = Play`, `UsesUndo = false`, `AllowInBatch = false`
- `start`: `{command, args?, target?, seedArg?}`; `seedArg` — имя параметра команды, который получает зерно прогона
- `sets`: от 1 до 20 объектов аргументов; набор дополняет и перекрывает `start.args`; без `sets` — один пустой набор
- `runs`: прогонов на набор, 1–1000, по умолчанию 20; всего не больше 10 000
- `seed`: по умолчанию 1; зерно прогона — `seed` + номер прогона в наборе с нуля
- `until`: `{target, component?, member, op, value?}`, `op` — `WaitOperator`
- `outcomes`: до 8 `RuntimeWatch`; без `until` читаются сразу после команды
- `maxSeconds`: игровых секунд на прогон, 0.1–3600, по умолчанию 60; только с `until`
- `maxMinutes`: минут часов на серию, 1–60, по умолчанию 10; срок `CompleteWhen` на минуту больше
- исходы: `seconds` (только с `until`); `result` или `result.<поле>` — число, bool или текст из ответа команды; `<target> <Component>.<member>`
- исходов всего до 8; первыми идут `seconds` и `outcomes`, лишние поля `result` названы в `note`
- ответ: `completed`, `done`, `planned`, `sets[]`, `timeScale` (на старте), `gameErrors?` (`count`, `first`), `note?`
- `timeScale` менялся во время серии — `note` называет наименьшее и наибольшее значение
- `gameErrors` — из `RuntimeErrors.Since(mark)`; `mark` берётся перед первым прогоном
- `sets[]`: `index`, `args` (до 300 символов), `runs` (вошли в статистику), `unfinished`, `failed`, `firstFailure?` (до 300 символов), `outcomes` по имени
- число: `count`, `min`, `max`, `mean`, `stdDev` (n−1; нет при `count` < 2), `p10`, `p50`, `p90` (линейная интерполяция)
- bool: `count`, `trueShare`; текст: `count`, `values` (5 самых частых, до 40 символов, с числом), `other`
- `unread?` у каждого исхода: сколько раз пришли `{error}`, `NaN`, `Infinity` или `-Infinity`; в `count` они не входят
- исход разных типов в одном наборе считается текстом
- ответ не длиннее 36 000 символов: сначала убираются `values`, затем `args`, затем `firstFailure`; убранное названо в `note`
- `unfinished`: вышли `maxSeconds` или 10 с часов без хода игрового времени; в статистику прогон не входит
- `failed`: ошибка команды или её подготовки; условие верно сразу после старта и ещё 10 кадров подряд
- пять `failed` подряд в наборе исключают набор, `note` его называет; исключены все — `completed: false`
- вызов начинается с `GameState.RequireFrames`; на паузе — `WRONG_EDITOR_STATE`
- до первого прогона проверяются команда, аргументы всех наборов, `target`, лимиты, пустые поля `until` и `outcomes`, число в `value` для `gt` и `lt`, `value` для `contains`; ошибки — как у `run_game_command`
- объекты `until` и `outcomes` ищутся после старта, заново в каждом прогоне
- первый прогон `unfinished`, и `WaitCondition.Evaluate` со `strict: true` бросает, — `TOOL_FAILED` с этим текстом; то же для исхода с `{error}` в первом прогоне
- пауза, конец игры, `maxMinutes`, перезагрузка скриптов, исключение исполнителя — `completed: false`, накопленная статистика и `note`
- то же без единого законченного прогона любого вида: `WRONG_EDITOR_STATE` для паузы и конца игры, иначе `TOOL_FAILED`
- отмена — `CANCELLED`, текст называет число сделанных прогонов; вторая серия одновременно — `WRONG_EDITOR_STATE`
- перед каждым прогоном: `AgentSignals.IsStopped`, `CancellationToken` вызова, `isPlaying` вместе с `isPlayingOrWillChangePlaymode`; стоп — новый прогон не начинается
- паузу, конец игры, `maxMinutes` и 10 с без игрового времени проверяет `SeriesCompletion`, а не проверка кадра
- кадр без `until`: новые прогоны начинаются, пока с начала проверки прошло меньше 50 мс
- `Random.state` запоминается до первого прогона и возвращается при любом конце серии
- `SessionState`: ключ `Playwarden.gameSeries.<requestId>`; стирают `TryComplete` и `Cancel`; нет ни серии, ни ключа — `TOOL_FAILED`
- `internal static void GameSeries.Forget()` сбрасывает статическое поле; его вызывает и тест
- `internal interface IGameCommands { IGameCommand Find(string name); }` в `Sdk`; регистрация — `ToolServices.Register` из `[InitializeOnLoadMethod]`
- `internal interface IGameCommand { IGameCommandCall Prepare(ToolContext context, JObject args, string? target); }`
- `internal interface IGameCommandCall { string? TargetId { get; } JToken Invoke(bool trace, out string? truncated); }`
- `Find` — один раз на серию; `Prepare` — перед каждым прогоном, заново строит аргументы и ищет объект
- `trace: false` не пишет ни строку вызова, ни стек; `run_game_command` передаёт `true`
- `Find` отвечает `ACCESS_DENIED`, если `run_game_command` выключен; политику тесты подменяют через `GameCommandCaller.Policy`
- `HistoryTools.MayHaveChangedMore` верно и для `run_game_series`

### Decisions
- **Начальное состояние ставит команда игры** rather than перезагрузка сцены: перезагрузка не сбрасывает статические поля и `DontDestroyOnLoad`, а несохранённую сцену вернуть нельзя.
- **Явные наборы** rather than сетка параметров: сетка быстро растёт, а агенту обычно нужны несколько вариантов.
- **Одинаковые зёрна во всех наборах** rather than случайные: разница между наборами видна на меньшем числе прогонов. Мост вызывает `UnityEngine.Random.InitState` перед каждым стартом.
- **Условие, верное сразу после старта, сначала должно стать ложным** rather than мгновенный конец: иначе флаг прошлого боя дал бы правдоподобную ложную статистику. Десять кадров дают сработать `LoadScene` и `Destroy`.
- **Выключатель `run_game_command` запрещает и серию** rather than отдельный запрет: пользователь выключал запуск кода игры, а не один инструмент.
- **Незаконченные прогоны вне статистики** rather than значения на момент срока: число `unfinished` показывает, что срок мал.

## Risks and open questions
- При большом `timeScale` кадр длиннее и исход неточен — документация советует сверить набор при `timeScale = 1`
- `System.Random`, физика и частота кадров не повторяются по зерну — описание обещает повторяемость только для `UnityEngine.Random` и `seedArg`
- Команда игры может писать сохранения и ассеты тысячи раз — описание советует `snapshot_saves` до игры
- Другие команды во время серии меняют её бой — описание советует только ждать итога через `get_operation`
- Бесконечная команда вешает редактор, как у `run_game_command` — её имя остаётся в `Editor.log`

## Success criteria
- Серия из 3 наборов по 100 прогонов мгновенной команды возвращает `min`, `max`, `mean` и перцентили, равные посчитанным вручную
- Серия с `until` играет бой по кадрам и возвращает `seconds` каждого набора
- Два одинаковых вызова с командой на `UnityEngine.Random` дают одинаковую статистику
- Пауза посреди серии возвращает накопленное с `completed: false`
- После отмены и Emergency Stop команда игры больше не вызывается
- `run_game_command` работает как раньше: его прежние тесты проходят без правок

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный с `-TimeoutMinutes 60`); пока Unity запускать нельзя — `tools/check-unity-compile.ps1`; линтер `dotnet format Playwarden.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace` на начало и конец серии, первую ошибку набора, отмену и остановку, с `requestId` и числом прогонов; значения аргументов и исходов не пишутся. `trace: true` — только у первого прогона каждого набора.

## Implementation Steps

### Task 1: Вызов команды через SDK

Серии нужен тот же вызов, что у `run_game_command`, но из другой сборки. Поведение прежнего инструмента не меняется.

**Model:** opus/high — перенос границы ошибок игры без изменения поведения

**Files:**
- Create: `unity/com.nonichcreate.playwarden/Sdk/IGameCommands.cs`, `Editor/Commands/GameCommandCaller.cs`
- Modify: `Editor/BuiltinTools/CommandTools.cs`, `Tests/Editor/CommandPlayModeTests.cs`

- [ ] объявить `IGameCommands`, `IGameCommand` и `IGameCommandCall` в `Sdk`
- [ ] перенести `Find`, `Bind`, `InstanceFor` и вызов из `CommandTools` в `GameCommandCaller`
- [ ] `run_game_command` вызывает `GameCommandCaller`; его сигнатура не меняется, `RequireGame` срабатывает до `Find`
- [ ] зарегистрировать `GameCommandCaller` в `ToolServices`
- [ ] write tests: `Prepare` не вызывает метод, команда меняет список из аргумента, а следующий `Prepare` даёт исходный, пересозданный объект находится, `run_game_command` выключен
- [ ] run tests - must pass before task 2; без разрешения на Unity — `check-unity-compile.ps1`, `dotnet test` и линтер

### Task 2: Статистика исходов

Чистый код без игры. Исполнитель складывает в него исходы.

**Model:** sonnet/medium — известные формулы с тестами на числах

**Files:**
- Create: `Tools/Common/SeriesStatistics.cs`, `Tests/Editor/SeriesStatisticsTests.cs`

- [ ] `SeriesStatistics` копит исходы набора и выдаёт сводку числа, bool и текста по Contracts
- [ ] исходы прогона из `JToken` команды раскладываются на `result` и `result.<поле>`
- [ ] ответ укладывается в 36 000 символов по правилу Contracts
- [ ] write tests: одно значение, чётное и нечётное число значений, перцентили, bool, шесть разных текстов, смешанные типы, строка `NaN`, `{error}`, вложенное поле, больше 8 полей
- [ ] write tests: 20 наборов по 8 числовых и по 8 текстовых исходов помещаются в предел
- [ ] run tests - must pass before task 3; без разрешения на Unity — `check-unity-compile.ps1`, `dotnet test` и линтер

### Task 3: Серия мгновенных команд

Инструмент работает целиком для команд, которые сами считают бой. Параметры `until`, `outcomes` и `maxSeconds` добавляет Task 4.

**Model:** opus/high — жизненный цикл серии, отмена и бюджет кадра

**Files:**
- Create: `Tools/SeriesTools.cs`, `Tools/Common/GameSeries.cs`, `Tests/Components/BattleProbe.cs`, `Tests/Editor/SeriesPlayModeTests.cs`
- Modify: `Editor/BuiltinTools/HistoryTools.cs`, `Tests/Editor/History/HistoryToolsTests.cs`, `Tests/Editor/Dispatching/BatchTests.cs`, `Tests/Editor/PlayModeToolsTests.cs`

- [ ] `run_game_series` проверяет всё по Contracts до первого прогона
- [ ] `GameSeries` чередует наборы, ставит зерно и вызывает команду в проверке `FrameWatcher`
- [ ] проверка кадра ловит любое исключение и останавливает серию
- [ ] `SeriesCompletion` сообщает прогресс, проверяет паузу, конец игры и `maxMinutes`, отдаёт ответ, при отмене останавливает серию
- [ ] добавить инструмент в `MayHaveChangedMore`, в список `BatchTests` (число мест +1) и в список `PlayModeToolsTests`
- [ ] write tests: три набора, зерно и `seedArg`, порядок наборов, один плохой набор из трёх, неверный аргумент второго набора, лимиты, вторая серия, отказ в пакете, `gameErrors`
- [ ] write tests: пауза до вызова и посреди серии, выход из игры, `maxMinutes` без новых кадров, исключение в проверке кадра
- [ ] write tests: отмена и Emergency Stop без опроса `SeriesCompletion`, `Random.state` после конца и отмены
- [ ] run tests - must pass before task 4; без разрешения на Unity — `check-unity-compile.ps1`, `dotnet test` и линтер

### Task 4: Прогоны по кадрам и перезагрузка скриптов

Добавляет к серии бои, которые идут много кадров.

**Model:** opus/high — условие конца, сроки и перезагрузка скриптов пересекаются

**Files:**
- Modify: `Tools/SeriesTools.cs`, `Tools/Common/GameSeries.cs`, `Tools/Common/InputScenario.cs`, `Tests/Components/BattleProbe.cs`, `Tests/Editor/SeriesPlayModeTests.cs`

- [ ] `WatchedSource` в `InputScenario.cs` получает создание без поиска объекта
- [ ] `GameSeries` проверяет `until` через `WaitCondition.Evaluate` и завершает прогоны по строкам `unfinished` и `failed` из Contracts
- [ ] `GameSeries.StopForReload` в `beforeAssemblyReload` кладёт ответ в `SessionState`, `SeriesCompletion` отдаёт его после перезагрузки
- [ ] write tests: бой на несколько кадров, объекты создаёт стартовая команда, старт через `LoadScene` и через `Destroy`
- [ ] write tests: флаг никогда не сброшен, опечатка в `member`, `gt` на тексте
- [ ] write tests: объект исхода исчез, `maxSeconds`, `timeScale = 0`, `StopForReload` и `Forget`, новая игра без старой серии
- [ ] run tests - must pass before task 5; без разрешения на Unity — `check-unity-compile.ps1`, `dotnet test` и линтер

### Task 5: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] run full test suite: `dotnet test Playwarden.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -TimeoutMinutes 60` без `-Quick`; без разрешения на Unity пункт остаётся открытым
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [ ] check every statement in `## Success criteria` holds

### Task 6: Update documentation

**Model:** sonnet/medium — новое понятие для авторов игр: стартовая команда серии

- [ ] добавить инструмент в `README.md` (каталог и выключатель `run_game_command`), `CHANGELOG.md`, `ROADMAP.md`, `skills/playwarden/SKILL.md` и `references/tools.md`
- [ ] в `docs/playtest.md` описать серию: стартовая команда сбрасывает бой, пример мгновенной и покадровой серии, сверка при `timeScale = 1`
- [ ] в `docs/architecture.md` описать `IGameCommands`, в `docs/undo-and-checkpoints.md` назвать `run_game_series` рядом с `run_game_command`
- [ ] записать новые ловушки в `docs/pitfalls/input-and-play.md`

## Post-Completion
Проверить серию на настоящей игре: бой, который длится десятки секунд, при `timeScale` 1 и 10. Средние должны быть близки. Проверить, что серия дольше двух минут отдаёт итог через `get_operation` в настоящей сессии Claude Code.
