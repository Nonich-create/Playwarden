# Изометрия в Tilemap, порядок отрисовки и путь по клеткам

## Overview
Инструменты Tilemap отклоняют изометрическую сетку, а для изометрической RPG она основная. Агент не видит, почему один спрайт рисуется поверх другого, и не может добавить Sorting Layer. Путь по клеткам ему тоже не найти: `find_nav_path` только трёхмерный. После плана агент строит изометрическую карту с высотой, добавляет слои сортировки, читает порядок отрисовки и ищет путь по клеткам.

## Non-goals
- Шестиугольные сетки
- Навигация по физике 2D и NavMesh для 2D
- Смена оси сортировки отдельным инструментом. Её пишут `set_settings` или `set_asset_properties`, а `get_draw_order` говорит, где она лежит.
- Изометрические Rule Tile

## Context
- `Tools/TilemapTools.cs` — `RequireRectangular` вызывают `create_tilemap` для данного `Grid` и `FindMap` для всех остальных инструментов. Тест `Hexagonal_and_isometric_maps_are_refused` проверяет этот отказ.
- Слой `z = 0` зашит в `TileOps.cs:194` (чтение клеток), `TileScan` (`TileOps.cs:415-439`, занятые клетки и границы) и `TilemapTools.cs:310`. Описания `TilemapTools.cs:283,344` тоже говорят про `z = 0`.
- `set_settings` в `TagsAndLayers` умеет `addTags` и `addLayers`. Ключ `m_SortingLayers` сейчас проходит мимо проверки `TagOrLayers` и пишется целиком.
- Ось сортировки в Built-in и в URP с Universal Renderer лежит в `GraphicsSettings`, в URP с 2D Renderer — в ассете `Renderer2DData`. Сборка инструментов не ссылается на URP: ассет читается через `SerializedObject`.
- `Tests/Editor/TestPipeline.cs` уже умеет `Use("URP2D")` с `Renderer2DData`
- `TilemapRenderer.mode` `Chunk` сортирует карту целиком. Персонажи между плитками сортируются только при `Individual`.

## Approach

### Shape
Tilemap принимает раскладки Rectangle, Isometric и Isometric Z as Y. `create_tilemap` получает раскладку и режим рендера. Для изометрии размер клетки по умолчанию — 1 на 0.5. `paint_tiles` и `get_tilemap` получают слой `z`. Клетки по-прежнему целые координаты сетки, поэтому операции не меняются.

Новый инструмент чтения `get_draw_order` перечисляет 2D-рендеры в порядке отрисовки. Он учитывает сортировочный слой, порядок в слое, `SortingGroup` и расстояние по оси. Он сообщает режим и ось сортировки и где они записаны. `set_settings` получает `addSortingLayers`. Новый инструмент `find_tile_path` ищет путь A* по клеткам одного `Grid`. Непроходимы клетки с плиткой на картах-стенах и пустые клетки на картах пола.

### Contracts
- `create_tilemap`: параметры `layout` (`rectangle` | `isometric` | `isometricZAsY`, по умолчанию `rectangle`) и `renderMode` (`chunk` | `individual`; для изометрии по умолчанию `individual`)
- данный `Grid` сохраняет свою раскладку; `layout`, отличный от неё, — `INVALID_ARGUMENTS`
- для `isometricZAsY` новый `Grid` получает `cellSize.z = 1`
- ответ `create_tilemap`: `layout`, `renderMode`, `sortHint` — текст или null для `rectangle`; для изометрии называет `CustomAxis (0, 1, 0)`, для Z as Y — `(0, 1, -0.26)`, и где ставить ось
- `TileOp.z` (по умолчанию 0) и параметр `z` у `get_tilemap`; диапазон ±1 000 000
- `set_settings` в `TagsAndLayers`: `addSortingLayers` — массив имён в конец списка; существующее имя отклоняется; прямая запись `m_SortingLayers` отклоняется с подсказкой `addSortingLayers`
- `get_draw_order(targets?, area?, limit?, cursor?)` — `ReadOnly`, `Modes = Any`; `area` — `{min:{x,y}, max:{x,y}}` в мире
- ответ `get_draw_order`: `sortMode`, `sortAxis`, `source` (`GraphicsSettings` или путь ассета `Renderer2DData`), `layers[]`, `items[]` (`id`, `path`, `layer`, `order`, `group?`, `depth`) от нижнего к верхнему, `total`, `nextCursor`
- `find_tile_path(from, to, walls?, floors?, collidersOnly?, diagonal?, z?)` — `ReadOnly`; `from`/`to` — `{cell:{x,y}}` или `{point:{x,y,z}}`; `walls`/`floors` — объекты `Tilemap` одного `Grid`; `collidersOnly` касается только `walls`
- ответ `find_tile_path`: `found`, `cells[]`, `points[]` (центры клеток в мире), `length`, `visited`; без пути — `closest`
- поле поиска — границы карт вместе с `from` и `to`, плюс 1; лимит — 1 000 000 клеток
- ошибки: `INVALID_ARGUMENTS` — карты из разных `Grid`, шестиугольная сетка, нет ни `walls`, ни `floors`, старт или цель непроходимы, поле больше лимита

### Decisions
- **`z` — параметр операции** rather than третья координата каждой клетки: одна операция пишет один слой высоты, вызов остаётся коротким.
- **`get_draw_order` считает порядок сам** rather than снимок с подсветкой: Unity не отдаёт порядок отрисовки, а текст агент сравнивает точнее.
- **Диагонали по умолчанию выключены** rather than включены: в изометрии срез угла клетки выглядит как проход сквозь стену. С `diagonal` угол стены запрещает срез.
- **Клетки поля читаются один раз через `GetTilesBlock`** rather than `GetTile` на каждого соседа: миллион клеток на восемь соседей иначе вешает редактор.

## Risks and open questions
- Сортировка `SortingGroup` и спрайтов с `spriteSortPoint = Pivot` может отличаться от Unity в редких случаях — тест сверяет порядок со снимком камеры

## Success criteria
- Изометрическая карта 10×10 с плитками на высоте 1 строится тремя вызовами и читается `get_tilemap` с `z: 1`
- Rectangle-карты работают как раньше: прежние тесты Tilemap проходят, кроме отказа изометрии
- `addSortingLayers` добавляет слой, и `create_tilemap` его принимает
- Цвет точки перекрытия трёх спрайтов на снимке — цвет последнего элемента `get_draw_order`
- `find_tile_path` обходит стену в изометрической карте и сообщает `found: false` для замкнутой комнаты

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный в конце); линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace` для `find_tile_path`: старт, цель, число посещённых клеток, итог; для `addSortingLayers` — новые имена

## Implementation Steps

### Task 1: Изометрическая раскладка и высота

**Model:** sonnet/high — слой `z` проходит через несколько мест, которые должны согласоваться

**Files:**
- Modify: `unity/com.unityaibridge/Tools/TilemapTools.cs`, `Tools/Common/TileOps.cs`, `Tests/Editor/TilemapToolsTests.cs`

- [x] `RequireRectangular` отказывает только шестиугольной сетке; подсказка `TilemapTools.cs:527` и тест `Hexagonal_and_isometric_maps_are_refused` — тоже
- [x] `create_tilemap` ставит `cellLayout`, `cellSize` и `TilemapRenderer.mode` по `layout` и `renderMode`
- [x] передать `z` в `TilePlan`, `TileScan.Occupied`, `TileScan.Bounds` и `TilemapTools.cs:310`; описания `:283,344` назвать слой `z`
- [x] write tests: изометрическая и Z as Y сетка, карта только на `z = 1` с границами и картой символов, данный `Grid` с другим `layout`, `sortHint`, шестиугольная отклонена, `z` вне диапазона
- [x] run tests - must pass before task 2 — компиляция, `dotnet test`, линтер; прогон Unity ждёт (Task 4)

### Task 2: Sorting Layers и порядок отрисовки

**Model:** opus/high — порядок сортировки Unity восстанавливается по правилам, ошибка видна только на снимке

**Files:**
- Modify: `Tools/SettingsTools.cs`, `Tests/Editor/SettingsToolsTests.cs`
- Create: `Tools/SortingTools.cs`, `Tests/Editor/SortingToolsTests.cs`

- [x] `addSortingLayers` пишет `m_SortingLayers` с новым `uniqueID` через `SettingsSections.Save`; описание и подсказка `SettingsTools.cs:153,163,296` называют его
- [x] `TagOrLayers` ловит и `m_SortingLayers`
- [x] `get_draw_order` находит ось в `GraphicsSettings` или в `Renderer2DData` конвейера и сортирует рендеры
- [x] write tests: новый слой, повтор имени, прямая запись отклонена, порядок по слою и порядку, `SortingGroup`, ось `CustomAxis`, `TestPipeline.Use("URP2D")` даёт `source` ассета
- [x] write tests: три спрайта разных цветов, `SceneRenderer.Capture`, пиксель перекрытия совпадает с последним элементом
- [x] run tests - must pass before task 3 — компиляция, `dotnet test`, линтер; прогон Unity ждёт (Task 4)

### Task 3: Путь по клеткам

**Model:** sonnet/high — A* с лимитами и правилом срезания углов

**Files:**
- Create: `Tools/TilePathTools.cs`, `Tests/Editor/TilePathToolsTests.cs`

- [x] `find_tile_path` проверяет карты, поле, старт и цель до поиска
- [x] клетки поля читаются в массив через `GetTilesBlock`; A* по четырём или восьми соседям без среза угла стены
- [x] write tests: прямой путь, обход стены, замкнутая комната с `closest`, цель за границами стен, пропасть на карте пола, диагональ без среза, `collidersOnly`, изометрическая карта на `z = 1`, лимит, карты разных `Grid`
- [x] run tests - must pass before task 4 — компиляция, `dotnet test`, линтер; прогон Unity ждёт (Task 4)

### Task 4: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2` без `-Quick` — 2026-12-30: 3246 тестов, 3232 прошли, 14 пропущено, 0 упало; сервер 274, E2E 48
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [x] check every statement in `## Success criteria` holds — подтверждено тестами прогона 2026-12-30

### Task 5: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [x] добавить инструменты в каталог `README.md`, в `CHANGELOG.md` и в `skills/unity-ai-bridge/references/tools.md`
- [x] в `docs/tilemap.md` описать изометрию, высоту, порядок отрисовки и путь по клеткам; убрать ограничения в строках 32 и 81
- [x] записать новые ловушки в `CLAUDE.md`, если они появились

## Отклонения реализации
Разделы выше — замысел; как сделано, описано в [docs/tilemap.md](../../tilemap.md), разделы «Изометрия и высота», «Слои и порядок отрисовки» и «Путь по клеткам».
- `create_tilemap`: без `layout` для данного `Grid` берётся его раскладка, а не `rectangle`. `cellSize.z = 1` получает новый `Grid` обеих изометрических раскладок, не только Z as Y. Изометрическому рендеру ставится `sortOrder: TopRight`.
- `sortHint`: ось для Z as Y вычисляется по клетке (`-0.5 × cellSize.y - 0.01`, -0.26 при 1 × 0.5); добавлены предупреждения (`isometric` без высоты, режим `chunk`, `cellSize.z = 0`).
- `get_tilemap`: `bounds`, `counts` и `total` относятся к одному слою `z`; добавлен `otherLayers` (до 50).
- `set_settings`: ответ с `addedSortingLayers`; с 2D Renderer — `note` про списки слоёв у `Light2D`.
- `get_draw_order`: сверх контракта `camera`, `queue`, `tile`, `tileDepths`, `tied`. С `area` карта, сортирующая плитки по одной, даёт элемент на плитку. Вне 2D Renderer непрозрачные материалы стоят ниже прозрачных. Очередь материала сравнивается после порядка в слое. `sortAxis` равен null при расстоянии от перспективной камеры.
- `find_tile_path`: сверх контракта `totalCells` (списки обрезаются на 500) и `closestPoint`; z у `point` не учитывается; точки мира считаются по первой карте `floors`, без них `walls`; карта без `Grid` тоже `INVALID_ARGUMENTS`.
