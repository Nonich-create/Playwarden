# Листы спрайтов, Sprite Atlas и анимации на 8 направлений

## Overview
Персонаж изометрической игры — лист кадров на 4 или 8 направлений. Агент сейчас не может нарезать лист на спрайты, собрать атлас и сделать из кадров клипы по направлениям. После плана лист режется по сетке или по прозрачности одним вызовом. Атлас собирается из папок и спрайтов. Клипы всех направлений и действий вместе с контроллером на blend tree создаются вторым вызовом.

## Non-goals
- Скелетная 2D-анимация (`com.unity.2d.animation`)
- Правка пикселей и упаковка нескольких картинок в один лист
- Варианты атласа и упаковка по платформам
- Атласы старого формата V1

## Context
- `TextureImporter.spritesheet` в 6000.3 работает без пакета 2D Sprite. Тесты уже режут им листы: `AnimationClipToolsTests.cs:1410`, `UiBuilderTests.cs:793`.
- Ссылки сцен и клипов на спрайт идут по `fileID` из `nameFileIdTable` в `.meta`. Unity сопоставляет его по имени спрайта.
- `Tools/Assets/ReferenceIndex.cs` находит, кто ссылается на ассет
- `SpriteAtlas` и `SpriteAtlasUtility` есть в самом редакторе. Файлы `.spriteatlasv2` импортируются только в режимах упаковщика V2. В проекте тестов `m_SpritePackerMode: 0` (выключен).
- `Tools/AnimationSupport/ControllerApplier.cs` пишет контроллеры с blend tree. `ClipBuilder.Plan` требует корневой `GameObject`, а у нового инструмента цели нет.
- Нарезка меняет `.meta` картинки: сначала `context.Files.Backup` для `.meta`

## Approach

### Shape
Все инструменты живут в обычной сборке инструментов. Нарезка режет картинку по сетке клеток или по островам непрозрачных пикселей. Имена спрайтов — `<имя файла>_<номер>` по строкам сверху вниз. Pivot и Pixels Per Unit задаются одним значением на весь лист. Старая нарезка заменяется целиком. Спрайт с прежним именем сохраняет `fileID`, поэтому ссылки на него не рвутся.

Атлас создаётся из папок, картинок и спрайтов и упаковывается сразу. Инструмент направленных анимаций берёт кадры по действиям и направлениям и делает клип на каждую пару. Дорожка спрайта пишется прямо в клип, без объекта в сцене. Затем он создаёт контроллер: состояние на действие с 2D blend tree по `DirX` и `DirY`.

### Contracts
- `slice_sprite_sheet(texture, grid?, auto?, pivot?, pixelsPerUnit?, allowRemove?)` — `AssetWrite`, `Modes = Edit`
- `grid`: `cellSize {x,y}` или `columns` и `rows`, `offset?`, `padding?`, `skipEmpty` (по умолчанию true); `auto`: `minSize` (по умолчанию 4 пикселя); нужен ровно один из двух
- ответ `slice_sprite_sheet`: `texture`, `sprites[]` (`name`, `rect`), `kept` (спрайты с прежним именем), `removed[]`
- спрайт исчезает, а `ReferenceIndex` знает его пользователей — `INVALID_ARGUMENTS` со списком, если нет `allowRemove: true`
- импорт: `spriteImportMode = Multiple`; `textureType`, кроме `Default` и `Sprite`, — `INVALID_ARGUMENTS`
- `create_sprite_atlas(path, packables, padding?, rotation?, tightPacking?)` — `AssetWrite`, `Modes = Edit`; `path` оканчивается `.spriteatlasv2`; ответ `path`, `sprites`, `packerMode`, `packed`
- упаковщик V1 — `INVALID_ARGUMENTS` с подсказкой `set_settings` раздела `Editor`; выключенный — атлас создаётся, `packed: false` с той же подсказкой
- `create_directional_animations(folder, controller, directions, actions, frameRate?)` — `AssetWrite`, `Modes = Edit`
- `directions`: `4` (`S`, `W`, `N`, `E`) или `8` (`S`, `SW`, `W`, `NW`, `N`, `NE`, `E`, `SE`)
- точки blend tree: `S (0,-1)`, `SW (-0.707,-0.707)`, `W (-1,0)`, `NW (-0.707,0.707)`, `N (0,1)`, `NE (0.707,0.707)`, `E (1,0)`, `SE (0.707,-0.707)`; тип `SimpleDirectional2D`
- `actions[]`: `name`, `loop`, `frames` — по направлению список спрайтов: `{"S": ["Assets/Hero.png#Hero_0", ...]}`
- клипы: `<folder>/<action>_<dir>.anim`, дорожка `SpriteRenderer.m_Sprite` с путём `""` через `AnimationUtility.SetObjectReferenceCurve`
- контроллер: параметры `DirX`, `DirY` (float), `Action` (int); состояние на действие; первое — по умолчанию; переход из Any State при `Action == i`, длительность 0, без перехода в себя
- ответ `create_directional_animations`: `clips[]`, `controller`, `parameters[]`
- ошибки: `ASSET_EXISTS` — клип или контроллер уже есть, до создания; `INVALID_ARGUMENTS` — у действия не хватает направления или кадров

### Decisions
- **`TextureImporter.spritesheet`** rather than `ISpriteEditorDataProvider` из пакета 2D Sprite: свойство работает в этой версии, а пакет требует сети и отдельной сборки.
- **Спрайты сопоставляются по имени** rather than новые: переразрезка листа иначе рвёт ссылки во всех клипах и сценах.
- **Переходы — через параметр `Action`** rather than триггеры: состояние игры задаёт одно число, и агент проверяет его через `watch_values`.

## Risks and open questions
- Unity уберёт `spritesheet` в следующей версии — нарезку перенесём на `ISpriteEditorDataProvider`, контракт инструмента не меняется
- Острова прозрачности на кадре с отдельными частицами дают лишние спрайты — `minSize` их отсекает, ответ перечисляет спрайты

## Success criteria
- Лист 4×8 кадров режется на 32 спрайта, и после повторной нарезки `SpriteRenderer` в сцене показывает тот же спрайт
- Нарезка, которая убрала бы используемый спрайт, отклоняется без `allowRemove`
- Атлас из папки упаковывается при упаковщике V2, а при выключенном отвечает `packed: false`
- Из листа на 8 направлений и двух действий создаются 16 клипов и контроллер, и `validate_animation` не находит ошибок
- В Play Mode `DirX = -1` и `Action = 1` дают спрайт кадра `W` второго действия

## Отклонения реализации
Разделы выше — замысел; как сделано, описано в [docs/tilemap.md](../../tilemap.md), раздел «Листы спрайтов и Sprite Atlas», и в [docs/animation.md](../../animation.md), раздел «Анимации по направлениям».
- Ответ `slice_sprite_sheet` дополнительно отдаёт `moved[]` (сохранившие имя спрайты, которые теперь показывают другую часть картинки) и `note` (лишние пиксели вне сетки, картинка больше `maxTextureSize`).
- Использование убираемого спрайта ищется не только через `ReferenceIndex`: id спрайта — в самих файлах, а у несохранённых ассетов, открытого префаба и `ProjectSettings` — и в памяти; двоичный файл считается использующим все убираемые спрайты. Из одноимённых спрайтов старой нарезки id передаёт только первый.
- Нарезка всегда выключает `npotScale`, сохраняет или создаёт `m_SpriteID` и проверяет результат после импорта (`TOOL_FAILED`). `auto` и `skipEmpty` читают только PNG и JPG; пересекающиеся рамки островов объединяются; не больше 2048 спрайтов.
- `create_sprite_atlas` принимает и режим `SpriteAtlasV2Build`, отдаёт `note`; `padding` — только 2, 4 или 8. Если в проекте есть `.spriteatlas`, вместо `set_settings` подсказка отправляет в Project Settings.
- `create_directional_animations` отклоняет имена действий `Any`, `Entry`, `Exit`, повторы с другим регистром и лишние направления; `frameRate` по умолчанию 12, `loop` — `false`; `UsesUndo = false`. `DirX = DirY = 0` — не направление.

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный в конце); линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace`: картинка, число спрайтов, сохранённые и убранные; путь атласа и число спрайтов; число клипов и путь контроллера

## Implementation Steps

### Task 1: Нарезка листа

**Model:** sonnet/high — сохранение ссылок при переразрезке и поиск островов

**Files:**
- Create: `unity/com.unityaibridge/Tools/SpriteSheetTools.cs`, `Tests/Editor/SpriteSheetToolsTests.cs`

- [x] `slice_sprite_sheet` строит прямоугольники по сетке или по островам непрозрачных пикселей
- [x] до записи сверяет убранные спрайты с `ReferenceIndex`
- [x] копирует `.meta`, пишет `spritesheet` и переимпортирует картинку
- [x] write tests: сетка по размеру и по числу, отступ и зазор, пустые клетки, острова и `minSize`, переразрезка сохраняет ссылку `SpriteRenderer` и ключ `m_Sprite` клипа, убранный используемый спрайт, `allowRemove`, `Normal map` отклонён, Undo возвращает `.meta`
- [x] run tests - must pass before task 2 (компиляция сборок, `dotnet test`, линтер; тесты Unity написаны, но не запускались)

### Task 2: Sprite Atlas

**Model:** sonnet/medium — создание ассета по готовому образцу

**Files:**
- Create: `Tools/SpriteAtlasTools.cs`, `Tests/Editor/SpriteAtlasToolsTests.cs`

- [x] `create_sprite_atlas` проверяет режим упаковщика и все `packables` до создания
- [x] создаёт `SpriteAtlasAsset`, регистрирует файл и упаковывает через `SpriteAtlasUtility.PackAtlases`
- [x] write tests: атлас из папки и из спрайтов при V2, выключенный упаковщик даёт `packed: false`, V1 отклонён, не тот файл в `packables`, занятый путь; режим возвращается в `TearDown`
- [x] run tests - must pass before task 3 (компиляция сборок, `dotnet test`, линтер; тесты Unity написаны, но не запускались)

### Task 3: Анимации по направлениям

**Model:** sonnet/high — много ассетов за вызов, все проверки до первого файла

**Files:**
- Create: `Tools/DirectionalAnimationTools.cs`, `Tests/Editor/DirectionalAnimationToolsTests.cs`

- [x] `create_directional_animations` проверяет направления, кадры и пути до первого файла
- [x] `RegisterCreated` для каждого клипа и контроллера до его записи
- [x] клип на пару действия и направления через `AnimationUtility.SetObjectReferenceCurve`, без объекта в сцене
- [x] контроллер через `ControllerApplier` по Contracts
- [x] write tests: 4 и 8 направлений, недостающее направление, занятый путь, `validate_animation` без ошибок, в Play Mode `DirX = -1`, `Action = 1` дают кадр `W` второго действия
- [x] run tests - must pass before task 4 (компиляция сборок, `dotnet test`, линтер; тесты Unity написаны, но не запускались)

### Task 4: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2` без `-Quick` — 2026-12-30: 3246 тестов, 3232 прошли, 14 пропущено, 0 упало; сервер 274, E2E 48
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [x] check every statement in `## Success criteria` holds — подтверждено тестами прогона 2026-12-30

### Task 5: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [x] добавить инструменты в каталог `README.md`, в `CHANGELOG.md` и в `skills/unity-ai-bridge/references/tools.md`
- [x] в `docs/animation.md` описать направленные анимации, в `docs/tilemap.md` — нарезку листа и атлас
- [x] записать новые ловушки в `CLAUDE.md`: `spritesheet` и `fileID` по имени, режим упаковщика
