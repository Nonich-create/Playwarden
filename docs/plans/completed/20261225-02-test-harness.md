# Тестовая обвязка: окна, нестабильные тесты, быстрый прогон

## Overview
Полный прогон EditMode идёт около 18 минут, два теста иногда падают, а журнал упавшего прогона затирается следующим. Окна тестовой Unity уходят на другой рабочий стол, только если не забыть ключ. План делает это значением по умолчанию с машины, сохраняет журналы упавших прогонов, чинит два теста и даёт быстрый прогон без медленных наборов.

## Non-goals
- Ускорение самих медленных тестов
- Параллельный запуск нескольких Unity

## Context
- `tools/test-unity.ps1` объявляет `[int]$Desktop = 0` и обнуляет `$env:UAB_TEST_DESKTOP` при 0: переменная машины не доходит до Unity. Старый журнал удаляется в начале прогона
- `TestProject/Assets/Editor/TestDesktop.cs` смотрит только на `UAB_TEST_DESKTOP`; `ChildEnvironment.Clean` сервера не убирает `UAB_`, поэтому переменная машины дошла бы и до обычного открытия проекта
- `tests/UnityAiBridge.E2E/EditorFixture.cs` запускает Unity с `UseShellExecute = true`: переменные окружения наследуются от процесса тестов
- `[Category]` в тестах нет. Фильтр только по категории запускает и `[Explicit]` (`CLAUDE.md`); такие тесты есть в `CheckpointStoreTests`, `Terrain*Tests`, `TestRunToolsTests`
- `ScriptAttachTests` без `ScriptCompilationTests` в одном прогоне может сорвать его (`CLAUDE.md`)
- `MvpScenarioTests.Idle_editor_without_focus_answers_soon` (E2E) проверяет фокус окна Unity; журнал E2E — `artifacts/unity-E2E.log` из `EditorFixture`
- `Tests/Editor.UGui/UiPlayModeTests.cs` ждёт ровно 5 кадров после входа в игру
- `tests/UnityAiBridge.Server.Tests/Editor/EditorLauncherTests.cs` `A_restart_asks_the_editor_once…` держится на задержках 50–100 мс
- Скрипты `*.ps1` — только ASCII

## Approach

### Shape
Скрипт запуска тестов берёт рабочий стол из переменной машины, если ключ не задан. Скрипт окон тестового проекта действует только в прогоне тестов. После неудачного прогона скрипт и E2E копируют журнал в отдельную папку с меткой времени. Ключ быстрого прогона исключает категорию медленных тестов и тесты `[Explicit]`. Медленные наборы получают категорию по замеренному времени. Тест интерфейса в игре ждёт готовности систем событий, а не число кадров. Тест перезапуска на сервере ждёт сигналов поддельного редактора, а не задержек.

### Contracts
- `-Desktop` задан (`$PSBoundParameters.ContainsKey('Desktop')`): его значение, 0 обнуляет переменную для Unity; не задан: `$env:UAB_TEST_DESKTOP` как есть
- `test-unity.ps1` и `EditorFixture` ставят Unity `UAB_TEST_RUN=1`; `TestDesktop` действует только при нём
- `-Quick`: `-testCategory "!Slow"`. Тесты `[Explicit]` фильтр-исключение не выбирает (`AndFilterExtended.IsExplicitMatch`), отдельный список не нужен (ревью: разбор исходников из первой версии убран)
- код не 0 после старта Unity: копии в `artifacts/failed/<yyyyMMdd-HHmmss>-<Platform>/` (журнал и XML, что есть), путь в выводе, хранятся 10 последних
- E2E: `FailedRunFramework` (`tests/UnityAiBridge.E2E/FailedRunLog.cs`, `[assembly: TestFramework]`) после прогона с любым сбоем (тест или очистка фикстуры) копирует `unity-E2E.log`, записанный в этом прогоне, туда же с `<Platform>` = `E2E`; путь — диагностическим сообщением xunit (`xunit.runner.json`). Фикстура итога тестов не знает
- `[Category("Slow")]`: классы дольше 15 с по `duration` в `artifacts/unity-EditMode.xml`, и все, что пишут `.cs` или запускают компиляцию, вместе с `ScriptAttachTests`
- `EditorLauncherTests`: `A_restart_asks…` ждёт сигналов, а не задержек: вопроса лаунчера «жив ли процесс» после ответа на `quit_editor` и ещё одного после `Quit` (`LauncherAsks`), всё через `WaitAsync(Limit)` без `Task.Delay`

### Decisions
- **Категория `Slow`** вместе с отрицанием в фильтре, а не список имён в скрипте: новый медленный класс помечается там же, где пишется.
- **Рабочий стол по умолчанию — переменная машины**, а не 2 в скрипте: на другой машине стола 2 может не быть.

## Risks and open questions
- Журналы Unity могут содержать токен Unity Hub — копии лежат только в `artifacts/` и не больше 10
- `-Quick` пропускает тесты, которые ломаются только вместе с медленными (перезагрузка домена) — полный прогон остаётся обязательным в конце задачи

## Success criteria
- С переменной `UAB_TEST_DESKTOP=2` и без ключа окна тестовой Unity скрыты со стола 1, и в EditMode, и в E2E
- Прогон с упавшим тестом оставляет журнал в `artifacts/failed/`, следующий прогон его не трогает
- `-Quick` идёт заметно быстрее полного и не запускает ни одного теста `Slow` и `[Explicit]`
- `UiPlayModeTests` и `EditorLauncherTests.A_restart_asks…` проходят 10 запусков подряд, `UiPlayModeTests` — и с `-Desktop 0`, и с `-Desktop 2`
- Обычное открытие `unity/TestProject` при `UAB_TEST_DESKTOP=2` оставляет окна на месте

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2`; `dotnet test tests/UnityAiBridge.E2E`; линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** скрипт пишет выбранный рабочий стол, режим `-Quick` и путь копии журнала

## Implementation Steps

### Task 1: Скрипт запуска тестов

**Model:** sonnet/medium — PowerShell по образцу того же файла

**Files:**
- Modify: `tools/test-unity.ps1`, `unity/TestProject/Assets/Editor/TestDesktop.cs`, `tests/UnityAiBridge.E2E/EditorFixture.cs`, `tests/UnityAiBridge.E2E/UnityAiBridge.E2E.csproj`
- Create: `tests/UnityAiBridge.E2E/FailedRunLog.cs`, `tests/UnityAiBridge.E2E/xunit.runner.json`

- [x] `EditorFixture`: `UAB_TEST_RUN=1` для Unity и копия журнала при падении
- [x] `-Desktop` и `UAB_TEST_RUN` по Contracts
- [x] копии журналов по Contracts, в том числе перед `Stop-WithError` при зависании и пустом XML
- [x] `-Quick` по Contracts, выбранный режим пишется в вывод
- [x] `TestDesktop.cs`: действовать только при `UAB_TEST_RUN=1`
- [x] проверить: `-Filter` на несуществующее имя даёт код 2 и копию журнала; `-Desktop 0` при `UAB_TEST_DESKTOP=2` оставляет окна на месте
- [x] run tests - must pass before task 2

### Task 2: Категория медленных тестов

**Model:** sonnet/low — механическая разметка классов

**Files:**
- Modify: классы в `unity/com.unityaibridge/Tests/`, выбранные по Contracts; `Tests/Editor/EditorToolsTests.cs` проверяет, что `ScriptAttachTests` и `ScriptCompilationTests` обе `Slow`

- [x] выбрать классы по `duration` из XML последнего полного прогона и по записи `.cs` (`rg RequestScriptCompilation` и запись `.cs`)
- [x] поставить на них `[Category("Slow")]`
- [x] прогнать `-Quick` и полный прогон, записать оба времени в отчёт (EditMode: `-Quick` около 7 мин, 1955/1959; полный около 17 мин, 2539/2553)
- [x] run tests - must pass before task 3

### Task 3: Нестабильные тесты

**Model:** opus/high — причина плавающего падения не найдена

**Files:**
- Modify: `unity/com.unityaibridge/Tests/Editor.UGui/UiPlayModeTests.cs`, `tests/UnityAiBridge.Server.Tests/Editor/EditorLauncherTests.cs`

- [x] `UiPlayModeTests`: после входа в игру ждать `EventSystem.current` и активный модуль ввода, не дольше 120 кадров
- [x] `UiPlayModeTests`: после щелчка по списку ждать появления его элементов, а не следующего кадра
- [x] `EditorLauncherTests`: сигналы по Contracts (`LauncherAsks`)
- [x] проверить: цикл из 10 запусков `test-unity.ps1 -Filter UiPlayModeTests` с `-Desktop 0` и с `-Desktop 2`, и 10 запусков `dotnet test --filter A_restart_asks`
- [x] ➕ (найдено этапом u-test) гонка в сервере: перезапущенный редактор с тем же id получал отказ о закрытом прежнем. Правка в `src/UnityAiBridge.Server/Connection/EditorConnection.cs` (`Select`), тест в `EditorLauncherTests`
- [x] E2E `Idle_editor_without_focus_answers_soon` с `UAB_TEST_DESKTOP=2`: починить или пропускать с причиной (проходит 3 из 3, ответы 2-3 мс: правка не нужна)
- [x] run tests - must pass before task 4

### Task 4: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln`, полный EditMode и `dotnet test tests/UnityAiBridge.E2E` с `UAB_TEST_DESKTOP=2`
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] check every statement in `## Success criteria` holds

### Task 5: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [x] `CLAUDE.md`, раздел «Команды проверки»: `-Quick`, `UAB_TEST_DESKTOP`, `artifacts/failed/`, правило категории `Slow`
- [x] `README.md`, раздел «Сборка и тесты»: то же коротко

## Post-Completion
Проверить глазами: во время прогона с перезагрузкой домена окна тестовой Unity не появляются на столе 1.