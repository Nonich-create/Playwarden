# Раскладка вдоль пути, простые сетки и замеры в игре

## Overview
Агент, собиравший гонку, ставил сотни кубов по координатам, посчитанным вручную, и мерил скорость по кускам. Он не знал, что перезапуск редактора уже есть. План добавляет раскладку объектов вдоль пути, простые сетки и запись значений в игре за отрезок времени. Ещё он учит скилл экономить вызовы и перезапускать редактор.

## Non-goals
- Сплайны в сцене и редактор кривых: путь передаётся точками в вызове
- Произвольные сетки и импорт моделей
- Новый инструмент перезапуска: `restart_unity_editor` уже есть
- Новый снимок интерфейса: `get_game_screenshot` уже включает интерфейс, собранный кодом, если открыто окно Game

## Context
- `Tools/GameObjectTools.cs` `CreateGameObject` — образец порядка: всё проверить, создать, `Undo.RegisterCreatedObjectUndo`, родитель, трансформ
- `Tools/MaterialTools.cs`, `TerrainTools.cs` — образец нового ассета: `AssetPaths.ResolveNew`, `context.Files.RegisterCreated`, `AssetDatabase.CreateAsset`
- `simulate_input` уже следит за полями в каждом кадре: `RuntimeWatch` в `Tools/InputTools.cs`, `InputScenario.Watch`, `Common/FrameWatcher.cs`. Их данные статические и не переживают перезагрузку домена
- `WaitGameTimeCompletion` на паузе и в конце игры бросает `WRONG_EDITOR_STATE`, частичного ответа не даёт
- Сервер обрезает текст ответа после 40 000 символов (`ToolResults.MaxTextLength`); `InputScenario` держит ответ до 36 000
- `BatchTests.Tools_that_may_wait_are_declared` — точный список инструментов с `AllowInBatch = false` и число вызовов `CompleteWhen` (сейчас 21)
- `Tools/SettingsTools.cs` `set_settings` уже возвращает `restartRequired` и `Note`; `restart_unity_editor` — инструмент сервера уровня `Administrative`
- Снимок `get_game_screenshot` включает интерфейс Screen Space Overlay, только когда открыто окно Game

## Approach

### Shape
Два новых инструмента сцены и ассетов живут в `Tools/`. Раскладка строит ломаную или сглаженную кривую по точкам. Она ставит копии префаба или примитивы с заданным шагом, повёрнутые по ходу пути, и сдвигает их вбок и вверх. Всё создание — одна группа Undo, как у `create_game_object`. Сетка строится из формы и размеров и сохраняется ассетом `.asset`. По желанию сразу создаётся объект с рендером и коллайдером.

Запись значений в игре — долгий инструмент. Он снимает выбранные поля нескольких объектов с заданным шагом игрового времени тем же наблюдателем кадров, что и `simulate_input`. Ответ — таблица с наименьшим и наибольшим значением каждой величины. Скилл получает раздел об экономии и о перезапуске, ответ `set_settings` называет `restart_unity_editor`.

### Contracts
- `place_along_path(points[], closed=false, smooth=false, spacing, prefab?, primitive?, size?, parent?, name="Piece", side=0, up=0, align=true, limit=500)`: `SceneWrite`, `Modes = Edit`, `SupportsDryRun`
- ответ: `created[]{id, path, position}` (первые 50), `count`, `length`, `spacing` (фактический), `parent`
- `spacing` от 0,1 до 1000 м; `limit` до 1000; ровно одно из `prefab` и `primitive`; больше `limit` штук — `INVALID_ARGUMENTS`; точки не дальше 10⁶ м от начала координат
- `primitive`: `Cube|Cylinder|Sphere|Capsule|Plane|Quad`; `size` только с `primitive`, с `prefab` — `INVALID_ARGUMENTS`
- `side` — метры вправо от касательной в плоскости XZ; `up` — метры по мировой Y
- `align` поворачивает ось Z по касательной; на изломе ломаной — по своему отрезку
- точки ближе 1 мм склеиваются; при `closed` повтор первой точки в конце отбрасывается; вертикальная касательная берёт прежнее направление
- `create_mesh(path, shape, size?, points[]?, width?, segments=16, closed=false, uvMeters=1, createObject=false, name?, parent?, position?)`: `AssetWrite` (объект в сцене — ещё `SceneWrite`), `Modes = Edit`; только `.asset`; `name`, `parent`, `position` без `createObject` — `INVALID_ARGUMENTS`
- `wedge`: `size {x ширина, y высота, z длина}`, подъём от `z=0` (высота 0) к `z=size.z`, начало координат по центру `x` у основания
- `ribbon`: лента по `points` шириной `width`, `closed`, нормали вверх (+Y), UV по длине через `uvMeters`; `segments` — полосы по ширине, 1–256, по умолчанию 1
- `cylinder`: `size.x` — диаметр, `size.y` — высота по Y, `segments` — число граней
- `points` не больше 1000, `segments` от 3 до 256; больше 65 535 вершин — `IndexFormat.UInt32`
- `createObject`: материал по умолчанию текущего конвейера (`GraphicsSettings.currentRenderPipeline.defaultMaterial`, в Built-in — `Default-Material`)
- ответ: `asset`, `vertices`, `triangles`, `bounds`, `object?`
- `watch_values(values[]{target, component, member}, seconds, interval=0.1)`: `ReadOnly`, `Modes = Play`, `AllowInBatch = false`
- `values[]` — `RuntimeWatch` из `InputTools.cs`
- `seconds` от 0,1 до 120, `interval` от 0,02 до 5, не больше 500 строк, не больше 10 величин
- ответ: `samples[]{time, frame, values[]}`, `series[]{name, min, max, first, last}`, `note?`; текст до 36 000 символов, лишние строки выбрасываются равномерно, `note` называет их число
- пауза, `timeScale = 0`, конец игры или срок вызова у замедлившейся игры: `Ok` с собранными строками и `note`; ноль строк — `WRONG_EDITOR_STATE`; вызов на паузе или при `timeScale = 0` отклоняется
- перезагрузка домена посреди записи: `TOOL_FAILED`, как у `simulate_input`
- к нынешнему `Note` в `SettingsTools.cs` при `restartRequired` дописать ` To apply them, ask the user, then call restart_unity_editor (needs Administrative; the scenes must be saved).`
- `BatchTests`: `"watch_values"` после `"wait_until"`, число `CompleteWhen` 21 → 22

### Decisions
- **Путь — точки в вызове**, а не сплайн-компонент в сцене: так не нужна новая зависимость и данные сцены.
- **Сетка — ассет `.asset`**, а не `.fbx` или `.obj`: Unity создаёт его сам, и отмена работает как у материалов.
- **Строки снимает `FrameWatcher` в каждом кадре по `Time.time`**, а не опрос `CompleteWhen` раз в 100 мс: шаг 0,02 с иначе невозможен. Строки живут в памяти, поэтому перезагрузка домена обрывает запись.

## Risks and open questions
- Запись длиннее перезагрузки домена невозможна — агенту это говорит описание инструмента; вход в игру без перезагрузки домена делает её редкой

## Success criteria
- `place_along_path` по 8 точкам замкнутого овала с `spacing 2` ставит `round(length/2)` объектов без двойного на стыке, один `undo_operation` убирает все
- луч `physics_query` вниз над серединой `wedge` попадает в наклонную грань на высоте `size.y/2` с точностью 0,01
- `watch_values` на `Rigidbody.linearVelocity` тела под постоянной силой за 1 с с шагом 0,1 даёт 9–11 строк и растущую скорость
- Скилл называет `restart_unity_editor` после `restartRequired` и советует короткие сессии и пакеты

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2`; линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** журнал команд фиксирует каждый вызов; длина пути и число объектов, форма и размер сетки, число строк записи

## Implementation Steps

### Task 1: Раскладка вдоль пути

**Model:** opus/medium — геометрия кривой и поворотов, но по готовому образцу создания объектов

**Files:**
- Create: `unity/com.unityaibridge/Tools/PathTools.cs`, `Tools/Common/PathCurve.cs`

- [x] `PathCurve` строит ломаную или Catmull-Rom по точкам, считает длину и точку с направлением по пройденному расстоянию
- [x] `place_along_path` проверяет всё до первого изменения, затем ставит объекты одной группой Undo
- [x] префаб ставится через `PrefabUtility.InstantiatePrefab`, связь с префабом сохраняется
- [x] write tests: прямая, замкнутый овал без двойного объекта на стыке, повтор и вертикальные точки, `side` и `up`, префаб, больше `limit`, одно Undo, пробный прогон
- [x] run tests - must pass before task 2

### Task 2: Простые сетки

**Model:** opus/medium — нормали, UV и обход треугольников легко перепутать

**Files:**
- Create: `unity/com.unityaibridge/Tools/MeshTools.cs`, `Tools/Common/MeshShapes.cs`

- [x] `MeshShapes` строит `wedge`, `ribbon` и `cylinder` с нормалями, UV по метрам и `RecalculateBounds`
- [x] `create_mesh` сохраняет ассет по образцу `MaterialTools`; при `createObject` создаёт объект с `MeshFilter`, `MeshRenderer`, `MeshCollider`
- [x] занятый путь — `ASSET_EXISTS`; `ribbon` меньше чем из 2 точек — `INVALID_ARGUMENTS`
- [x] write tests: размеры и границы каждой формы, нормали, лента больше 65 535 вершин, материал в URP и Built-in, отмена убирает ассет и объект, луч в рампу
- [x] run tests - must pass before task 3

### Task 3: Запись значений в игре

**Model:** opus/high — долгая операция, переживающая перезагрузку, и время игры

**Files:**
- Create: `unity/com.unityaibridge/Tools/WatchTools.cs`
- Modify: `unity/com.unityaibridge/Tests/Editor/Dispatching/BatchTests.cs`

- [x] `watch_values` проверяет игру и все поля до старта тем же разбором, что `InputScenario.Watch`
- [x] строки снимает `FrameWatcher` по `Time.time`, `CompleteWhen` только забирает их по готовности
- [x] ответ укладывается в 36 000 символов по правилу из Contracts
- [x] `BatchTests`: правка из Contracts
- [x] write tests: шаг 0,1 за 1 с даёт 9–11 строк, `min`/`max`, пауза через 0,5 с даёт около 5 строк и `note`, 500 строк × 10 векторов короче 40 000, неверное поле до старта
- [x] run tests - must pass before task 4

### Task 4: Перезапуск и скилл

**Model:** sonnet/medium — тексты и одно примечание в ответе

**Files:**
- Modify: `unity/com.unityaibridge/Tools/SettingsTools.cs`, `skills/unity-ai-bridge/SKILL.md`, `skills/unity-ai-bridge/references/tools.md`

- [x] скилл: раздел об экономии — короткие сессии на шаг, `execute_batch`, снимки только в контрольных точках
- [x] скилл: после `restartRequired` спросить пользователя и вызвать `restart_unity_editor`
- [x] `set_settings`: дописать `Note` из Contracts
- [x] скилл: `place_along_path`, `create_mesh`, `watch_values` в таблице выбора и каталоге; интерфейс в снимке — только с открытым окном Game
- [x] write tests: `Note` `set_settings` для `activeColorSpace` называет `restart_unity_editor`
- [x] run tests - must pass before task 5

### Task 5: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2`
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] check every statement in `## Success criteria` holds

### Task 6: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [x] добавить инструменты в каталог `README.md`, `CHANGELOG.md` и `docs/playtest.md`
- [x] описать раскладку и сетки в `docs/rendering.md`

## Post-Completion
Проверить в проекте гонки: бортики и разметка ставятся одним `place_along_path`, машина въезжает на рампу `create_mesh` без удара о торец, `watch_values` показывает разгон машины.
