# Сравнение снимков с эталоном

## Overview
Агент проверяет вид сцены, игры и интерфейса глазами. Мелкие отличия он пропускает, а каждая пара картинок занимает его контекст. После плана агент сохраняет снимок как эталон под именем. Позже один вызов снимает тот же вид заново и отвечает, изменилась ли картинка, где и насколько. Если отличий нет, ответ занимает несколько строк.

## Non-goals
- Имена объектов, из-за которых изменилась картинка: ответ даёт области в пикселях
- Эталоны для `capture_sequence`, `preview_animation` и `capture_particles`
- Эталоны в git и сравнение между машинами: рендер зависит от видеокарты
- Автоматическая проверка всех эталонов одним вызовом
- Сравнение, которое прощает сдвиг или сглаживание

## Context
- `Tools/ScreenshotTools.cs` — вид Scene берёт положение и пропорции окна пользователя, вид Object — границы объекта. Повторный вызов с теми же параметрами снимает другой кадр.
- `get_game_screenshot` и `capture_ui` для UI Toolkit отвечают не сразу, а через `CompleteWhen`. Завершение не может вернуть новый `CompleteWhen`: `CompletionRunner` это отклоняет.
- Режим (`Modes`) вложенного инструмента при прямом вызове метода никто не проверяет
- `BatchTests.Tools_that_may_wait_are_declared` хранит список таких инструментов и число мест с `CompleteWhen` (сейчас 24)
- `EntityId` меняется после перезагрузки сцены: хранить путь объекта из `ScenePaths.Of`
- `PixelFont` умеет только цифры и несколько букв. `ComposeGrid` ставит подпись поверх левого верхнего угла каждой плитки.
- Окон Game и Scene нет в прогоне без `-Windowed`: снимок игры идёт с камеры, вид Scene показывает всю сцену
- На паузе снимок игры показывает старый экран: `PausedNote` в `GameScreenshotTools.cs`

## Approach

### Shape
Все инструменты живут в обычной сборке инструментов. Эталон — папка в `Library/Playwarden/Baselines`: картинка и описание вида. Описание хранит всё, что нужно для повторного снимка. Для видов Scene и Object это сама камера: положение, проекция, фон и слои. Для камеры сцены и интерфейса это путь объекта и размер, для игры — предел размера.

Снимки игры и интерфейса делают существующие инструменты. Новое завершение оборачивает их завершения и обрабатывает готовую картинку. Отдельный класс сравнивает два массива пикселей, собирает изменённые клетки в области и рисует отчёт. Отчёт — сетка из трёх картинок: эталон, нынешний вид и нынешний вид с отмеченными изменениями.

### Contracts
Сохранение:
- `save_baseline(name, source?, target?, yaw?, pitch?, maxSize?, width?, height?, replace?)` — `SceneWrite`, `Modes = Any`, `UsesUndo = false`, `AllowInBatch = false`; возвращает картинку
- `source`: `Scene` | `Object` | `Camera` | `Game` | `Ui`; без него новый эталон — `Scene`
- `target`: обязателен для `Object` и `Ui`; для `Camera` по умолчанию главная камера; хранится путь, а объект без пути — `INVALID_ARGUMENTS`
- `yaw`, `pitch` — только `Object`; `width`, `height` (16–2048, по умолчанию 1920×1080) — только `Ui`; `maxSize` (64–2048, по умолчанию 1024) — остальные
- параметр, лишний для `source`, — `INVALID_ARGUMENTS`; параметры вида — `Nullable`, умолчания подставляются после проверки
- имя занято без `replace: true` — `INVALID_ARGUMENTS`
- `replace: true` без параметров вида берёт вид из `meta.json`; с любым из них вид задаётся заново; при свободном имени — новый эталон
- `replace: true` для существующего эталона — `context.Demand(AccessLevel.AssetWrite)` до съёмки
- ответ `save_baseline`: `name`, `source`, `target?`, `width`, `height`, `scene`, `playing`, `replaced`, `note?`

Сравнение:
- `compare_to_baseline(name, tolerance?, ignore?)` — `ReadOnly`, `Modes = Any`, `UsesUndo = false`, `AllowInBatch = false`
- разница пикселя — наибольшая из разниц R, G, B; пиксель изменён, если она больше `tolerance` (0–255, по умолчанию 8)
- `ignore[]` — до 20 прямоугольников `{x, y, width, height}`
- координаты — в пикселях эталона от левого верхнего угла
- ответ: `name`, `same`, `width`, `height`, `changedPixels`, `changedPercent`, `maxDifference`, `regions[]`, `moreRegions?`, `note?`; картинка — только при `same: false`
- `changedPercent` — от всех пикселей картинки, 2 знака; `maxDifference` — по всем пикселям вне `ignore`
- `regions[]`: `index`, `x`, `y`, `width`, `height`, `changedPixels`, `meanDifference` (среднее по изменённым пикселям); до 20, от большей к меньшей; `moreRegions` — число остальных
- область — изменённые клетки 16×16, соседние по стороне или углу; прямоугольник охватывает только изменённые пиксели
- плитки отчёта: `#1` эталон, `#2` нынешний вид, `#3` изменения; номера областей — без `#`; порядок назван в описании инструмента
- `note` обоих инструментов начинается с `note` вложенного снимка
- `note` при сравнении также называет другую сцену, версию Unity, конвейер, цветовое пространство, видеокарту; для `Scene`, `Object`, `Camera` — другой `playing`

Список и удаление:
- `list_baselines(limit?, cursor?)` — `ReadOnly`; `items[]` (`name`, `source`, `target?`, `width`, `height`, `scene`, `created`), `broken[]`, `total`, `nextCursor`
- `delete_baseline(name)` — `AssetWrite`, `Destructive = true`, `UsesUndo = false`; ответ `name`; удаляет и битый эталон
- категория всех четырёх — `Scene`

Хранение:
- `<name>/meta.json`: `name`, `source`, `target?`, `width`, `height`, `scene`, `playing`, `created` (UTC), `picture`, `camera?`, `maxSize?`, `screen?`, `gameSource?`, `unityVersion`, `pipeline`, `colorSpace`, `graphicsDevice`
- `camera`: `position`, `rotation`, `orthographic`, `orthographicSize`, `fieldOfView`, `nearClipPlane`, `farClipPlane`, `clearFlags`, `backgroundColor`, `cullingMask`
- `screen` — `ScreenPoints.Size`, экран игры до уменьшения
- `gameSource` — `GameScreenshotSource`; в Edit Mode `Camera`, если `ScreenshotInfo.Camera` задан, иначе `GameView`
- картинка `<name>/<guid>.png` пишется первой, `meta.json` — последним через `FileSwap.Write`, затем удаляются остальные картинки папки; сбой удаления — только `ToolLog.Trace`
- сбой первого сохранения удаляет папку
- `BaselineCompletion`: состояние `action`, `source`, `inner` (состояние вложенного завершения), параметры вызова; `Cancel` передаётся вложенному

Ошибки:
- `INVALID_ARGUMENTS`: 101-й эталон, неверное имя, `tolerance` вне границ, 21-й прямоугольник, прямоугольник пустой или выходит за картинку, `ignore` закрывает всё
- `OBJECT_NOT_FOUND`: нет эталона, подсказка `list_baselines`; нет объекта `Camera` или `Ui`
- `TOOL_FAILED`: битый `meta.json` или картинка; подсказка — `replace: true` с параметрами вида
- `WRONG_EDITOR_STATE`: `Ui` в Play Mode; у `Game` другой `screen`, `playing` или `gameSource` при сравнении и при `replace` без параметров вида; эталон появился, заменён или удалён за время ожидания

### Decisions
- **Эталоны в `Library`** rather than в `Assets`: снимок с другой видеокарты дал бы ложные отличия, а картинки в `Assets` Unity импортирует и включает в контрольные точки.
- **Эталон помнит вид и сам снимает заново** rather than сравнение двух присланных картинок: агент не повторит положение окна сцены, и отличался бы весь кадр.
- **Камера вида Object закреплена** rather than наводится заново: иначе сдвиг объекта не был бы виден.
- **Точное сравнение с допуском по цвету** rather than поиск похожего пикселя рядом: на одной машине рендер повторяется, а сдвиг на пиксель — настоящее изменение.
- **Отдельные инструменты** rather than параметр у трёх инструментов съёмки: их описания и так длинные, а чтение не должно писать файлы.
- **Замена требует `AssetWrite`** rather than `SceneWrite`: прежний эталон не вернуть, как и после удаления.

## Risks and open questions
- Анимация, частицы и часы в игре меняют кадр сами — описание советует `pause_game`, `step_frames` после правки и `ignore`
- Рендер может дать шум выше допуска — тест снимает неизменную сцену дважды, агент поднимает `tolerance`
- Путь с индексом, как `/Cam[1]`, после правки соседей ведёт к другому объекту — `note` при сохранении советует уникальное имя

## Success criteria
- Неизменная сцена даёт `same: true` без картинки, даже если окно Scene повернули после сохранения
- Сдвинутый куб даёт области на старом и новом месте, а на картинке отчёта они обведены
- Изменённый цвет кнопки виден в сравнении интерфейса, и область лежит на этой кнопке
- Изменение внутри `ignore` не влияет на `same`
- Снимок игры при другом размере экрана отклоняется, и сообщение называет оба размера
- `replace: true` без параметров вида принимает новый вид с той же камеры

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный с `-TimeoutMinutes 60` в конце); пока Unity запускать нельзя — `tools/check-unity-compile.ps1`; линтер `dotnet format Playwarden.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace` на сохранение, сравнение, удаление и сбой: имя, вид, размер, число изменённых пикселей и областей, время сравнения, `requestId`

## Implementation Steps

Пути — от `unity/com.nonichcreate.playwarden`, если не сказано иное.

### Task 1: Сравнение пикселей и картинка отчёта

Чистая обработка массивов пикселей. На ней стоят остальные задачи.

**Model:** opus/high — алгоритм областей и координаты с перевёрнутыми строками

**Files:**
- Create: `Tools/Common/PictureDiff.cs`, `Tests/Editor/PictureDiffTests.cs`
- Modify: `Tools/Common/PixelFont.cs`

- [ ] `PictureDiff.Compare` принимает два массива `Color32[]`, размер, `tolerance` и `ignore`; считает изменения и области
- [ ] `PixelFont.DrawLabel` получает перегрузку с местом надписи
- [ ] `PictureDiff.Draw` собирает отчёт через `GameSequence.TileSize` и `ComposeGrid`, длинная сторона до 2048
- [ ] третья картинка: нынешний вид притушен, изменённые пиксели пурпурные, области обведены и пронумерованы после уменьшения
- [ ] write tests: равные картинки, разница ровно в допуск и на 1 больше, один пиксель в углу, две далёкие области, соседство по углу, 21 область, координаты от верха
- [ ] write tests: `ignore` закрывает область целиком и частично, числа ответа, рамка одного пикселя после уменьшения, номер области под подписью плитки виден
- [ ] run tests - must pass before task 2

### Task 2: Эталоны сцены, объекта и камеры

Хранилище и сохранение для видов, которые снимаются сразу.

**Model:** opus/high — повторный кадр обязан совпасть до пикселя, а замена не должна терять эталон

**Files:**
- Create: `Tools/BaselineTools.cs`, `Tools/Common/Baselines.cs`, `Tests/Editor/BaselineToolsTests.cs`
- Modify: `Tools/ScreenshotTools.cs`, `Tools/Common/InputRecordings.cs`, `Tests/Editor/Dispatching/BatchTests.cs`

- [ ] в `ScreenshotTools` отделить настройку камеры видов Scene и Object от съёмки; ответы `get_scene_screenshot` не меняются
- [ ] `Baselines` пишет, читает, перечисляет и удаляет эталоны; `Baselines.RootOverride` подменяет корень в тестах
- [ ] `save_baseline` снимает Scene и Object камерой, восстановленной из `camera`, а Camera — по пути объекта и размеру
- [ ] `InputRecordings.RequireName` получает параметр с названием вещи; тексты для записей не меняются
- [ ] `list_baselines` и `delete_baseline`; `save_baseline` добавлен в список `BatchTests`; тексты ещё не называют `compare_to_baseline`
- [ ] write tests: `replace` с видом, без вида, при свободном имени и при битом эталоне; сбой первой записи и сбой замены; лишняя картинка в папке убирается
- [ ] write tests: занятое имя, `replace` без `AssetWrite`, битый `meta.json` в `broken`, 101-й эталон, неверное имя, лишний параметр вида, объект без пути
- [ ] run tests - must pass before task 3

### Task 3: Сравнение с эталоном

Главный вызов агента, пока для видов сцены.

**Model:** sonnet/high — соединяет готовые части, но ответ и заметки должны совпасть с контрактом

**Files:**
- Modify: `Tools/BaselineTools.cs`, `Tests/Editor/BaselineToolsTests.cs`, `Tests/Editor/Dispatching/BatchTests.cs`

- [ ] `compare_to_baseline` снимает вид из описания, вызывает `PictureDiff` и отдаёт картинку только при отличиях
- [ ] для `Object` путь при сравнении не разрешается: удалённый объект виден как отличие
- [ ] `note` перечисляет отличия окружения из `meta.json`
- [ ] добавить `compare_to_baseline` в список `BatchTests` и назвать его в описании `save_baseline`
- [ ] write tests: неизменная сцена, сдвинутый куб в видах Scene, Object и Camera, удалённый объект, другая сцена в `note`, сцена не помечена изменённой
- [ ] write tests: своё окно Scene, как в `EditorToolsTests.Scene_window_that_was_not_drawn_since_its_view_changed_gives_the_right_picture`, повёрнуто через `LookAt` после сохранения — `same: true`
- [ ] write tests: границы `tolerance` и `ignore`, удалённая камера, нет эталона, картинка удалена, обрезана или другого размера
- [ ] run tests - must pass before task 4

### Task 4: Эталоны игры и интерфейса

Виды, которые снимаются с ожиданием.

**Model:** opus/high — обёртка завершений переживает перезагрузку домена и отмену

**Files:**
- Modify: `Tools/BaselineTools.cs`, `Tests/Editor/BaselineToolsTests.cs`, `Tests/Editor/Dispatching/BatchTests.cs`
- Create: `Tests/Editor.UGui/UiBaselineTests.cs`, `Tests/Editor/GameBaselineTests.cs`

- [ ] `Ui` вызывает `CaptureUiTool.CaptureUi`; `Game` — `GetGameScreenshot` в Play Mode и `GetSceneScreenshot` с видом Game в Edit Mode
- [ ] `BaselineCompletion` оборачивает `UiToolkitCaptureCompletion` или `GameScreenCompletion` и обрабатывает их картинку
- [ ] проверить режим, `screen`, `playing` и `gameSource` до сравнения и до замены
- [ ] после ожидания заново прочитать `meta.json` и повторить проверки имени и предела
- [ ] `CompleteWhen` вызывается в одном месте; число мест в `BatchTests` — 25
- [ ] write tests: цвет кнопки uGUI, UI Toolkit с ожиданием, новый экземпляр завершения с сохранённым состоянием, `Cancel` освобождает снимок, `Ui` в Play Mode
- [ ] write tests: два ожидающих сохранения одного имени, удаление эталона во время ожидания сравнения
- [ ] `GameBaselineTests` по образцу `GameScreenshotTests`: игра на паузе с заметкой про `step_frames`, другие `screen`, `playing` и `gameSource` при сравнении и замене
- [ ] там же с `-Windowed`: при `IgnoreGameViewTexture` эталон сохраняется через `GameScreenCompletion`
- [ ] run tests - must pass before task 5

### Task 5: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] run full test suite: `dotnet test Playwarden.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -TimeoutMinutes 60`
- [ ] прогнать `tools/test-unity.ps1 -Platform EditMode -Windowed -Desktop 2 -Filter GameBaselineTests`: окно Game и `GameScreenCompletion`
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [ ] check every statement in `## Success criteria` holds

### Task 6: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [ ] добавить инструменты в `README.md`, `CHANGELOG.md` и `skills/playwarden/references/tools.md`
- [ ] в `skills/playwarden/SKILL.md` добавить порядок: эталон, правка, сравнение
- [ ] в `docs/rendering.md` описать виды, допуск, `ignore` и место хранения; в `docs/architecture.md` — папку `Baselines`
- [ ] добавить строки в таблицы `docs/ui.md` и `docs/playtest.md`
- [ ] в `README.md`, «Файлы и журналы», описать папку `Baselines`: до 100 эталонов, сами не удаляются, на снимках могут быть личные данные
- [ ] новые ловушки записать в `docs/pitfalls/rendering.md`

## Post-Completion
Проверить на настоящей игре в URP: сохранить эталон экрана на паузе, поменять один цвет, вызвать `step_frames` и сравнить. Посмотреть, хватает ли допуска 8 при включённой постобработке со случайным зерном.
