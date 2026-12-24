# Материалы, свет, камеры, физика и навигация

## Overview
Claude может создать объекты, но не может сделать сцену красивой и проходимой. План даёт ему материалы с учётом Render Pipeline, свет, камеры, физику и NavMesh. Он же даёт проверки: где объекты проваливаются и можно ли дойти из точки в точку.

## Non-goals
- Написание шейдеров и графы Shader Graph
- Visual Effect Graph и системы частиц
- Переключение проекта с одного Render Pipeline на другой
- Ткань, транспорт и ragdoll

## Context
- Инструмент — статический метод с `[BridgeTool]` из `UnityAiBridge.Sdk`, образец в `unity/com.unityaibridge/Tools/SceneTools.cs`. MCP-сервер при этом не меняется. Тесты лежат в `Tests/Editor` и `Tests/PlayMode` пакета.
- Группу Undo открывает и закрывает диспетчер. Внутри инструмента `Undo.IncrementCurrentGroup` вызывать нельзя.
- В URP цвет материала — `_BaseColor`, в Built-in — `_Color`. Запись в несуществующее свойство проходит молча.
- Прозрачность и эмиссию в URP пересчитывает `ShaderGUI.ValidateMaterial`. Ключевые слова, выставленные вручную, он сбросит.
- `renderer.material` в редакторе создаёт копию материала в сцене. Нужен `sharedMaterial`.
- `com.unity.ai.navigation` — необязательный пакет. ArcanumEngine его использует, Match3Game — нет.
- Match3Game — 2D-проект с `Renderer2D`: спрайты освещает `Light2D`, а не `Light`. URP в нём назначен через `QualitySettings`.
- `BuildNavMesh` каждый раз создаёт новый `NavMeshData`. В ArcanumEngine он не сохранён отдельным ассетом.

## Approach

### Shape
Инструменты материалов работают с понятными именами: цвет, металличность, прозрачность. Описание шейдера переводит их в свойства текущего Render Pipeline. Свет, камеры и окружение настраиваются одним вызовом на объект или сцену.

Физика добавляет подбор коллайдера по форме объекта и проверку лучами. Симуляция продвигает физику в редакторе, показывает результат и возвращает объекты назад. Навигация запекает поверхности и строит путь между точками. Без пакета навигации недоступно только запекание.

### Contracts
- `get_render_pipeline()`: `kind (BuiltIn, URP, HDRP), asset, colorSpace, defaultShader`
- `create_material(path, shader, surface)`, `set_material(material, surface, properties)`, `assign_material(targets[], material, slot)`, `get_shader_properties(shader)`
- `surface`: `color, texture, metallic, smoothness, normalMap, emission, transparent, alphaClip, tiling`
- `set_light(target, type, color, intensity, range, spotAngle, shadows)`, `set_environment(skybox, ambient, fog, sun)`, `bake_lighting()`
- `set_camera(target, projection, fov, orthographicSize, clipping, background, cullingMask, lookAt, frame[])`
- `add_collider(targets[], shape, isTrigger, physicsMaterial)`; `shape`: `auto`, `box`, `sphere`, `capsule`, `mesh`, `convexMesh`, `box2D`, `circle2D`, `polygon2D`
- `set_rigidbody(target, mode2D, mass, isKinematic, useGravity, constraints)`, `set_layer_collisions(pairs[]{a, b, collide}, mode2D)`
- `physics_query(kind, origin, direction, size, distance, layers)`; `kind`: `ray`, `box`, `sphere`, `overlap`, `ray2D`, `overlap2D`
- Ответ запроса: `hits[]{object, point, normal, distance}`
- `simulate_physics(seconds, targets[], limit)`: `bodies[]{object, position, rotation, sleeping, moved, speed, falling}`, `contacts[]{a, b, trigger, time}`; `seconds` от 0 до 30, `Modes = Edit`
- `settle_physics(seconds, targets[], limit)` — та же симуляция, но объекты остаются там, где остановились (вместо `keep`: у инструмента один уровень доступа, а `ReadOnly` не может потребовать больший)
- `bake_navmesh(surface, agentType, collect)`; `collect`: `all`, `volume`, `children`
- `find_nav_path(from, to, agentType)`: `status, length, corners[]`; `status`: `complete`, `partial`, `invalid`, `startOffMesh`, `endOffMesh`
- `set_nav_agent(target, values)`
- Сборка: `UnityAiBridge.Tools.Navigation`, символ `UAB_AI_NAVIGATION`, в ней только `bake_navmesh`; тесты — `Tests/Editor.Navigation` с тем же ограничением
- `ReadOnly`: `get_*`, `physics_query`, `simulate_physics`, `find_nav_path`
- `AssetWrite`: `create_material`, `set_material`, `bake_lighting`, `bake_navmesh`; `ProjectSettingsWrite`: `set_layer_collisions`; остальные — `SceneWrite`
- Ошибки: `SHADER_PROPERTY_MISSING`, `WRONG_PIPELINE_SHADER`

### Decisions
- **Понятные имена поверхности поверх свойств шейдера.** Одна команда работает в любом Render Pipeline, а точные свойства остаются доступны через `properties`.
- **Неизвестное свойство шейдера — ошибка**, хотя Unity его молча игнорирует. Иначе агент считает материал настроенным.
- **`simulate_physics` не меняет сцену**, результат оставляет только `settle_physics`. Чаще нужно проверить, а не изменить сцену.
- **HDRP поддержан только для материалов и определения конвейера.** Ни один из текущих проектов его не использует.

## Risks and open questions
- Запекание света долгое. Оно идёт асинхронно с прогрессом и отменой через `Lightmapping.Cancel`.
- Симуляция в самой сцене двигала бы все её тела. Поэтому `PhysicsSandbox` двигает копию физики в сцене предпросмотра, и возвращать нечего.
- HDRP проверяется только вручную: пакета нет в тестовом проекте.

## Success criteria
- Одна команда создаёт прозрачный синий материал в URP и в Built-in, и он виден на снимке
- `assign_material` не создаёт копий материала в сцене
- Куб над полом после `simulate_physics` показан лежащим, а в сцене остался на месте
- `find_nav_path` в ArcanumEngine отличает достижимую точку от отрезанной стеной
- Без пакета навигации остальные инструменты работают, а пакет компилируется без ошибок

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -File tools/test-unity.ps1 -Platform EditMode`; линтер: `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** журнал команд фиксирует каждый вызов; выбранный шейдер и конвейер, длительность запекания света и NavMesh

## Implementation Steps

### Task 1: Материалы

Делает материалы независимыми от Render Pipeline.

**Model:** opus/high — три конвейера с разными правилами прозрачности и ключевых слов

**Files:**
- Create: `unity/com.unityaibridge/Tools/RenderingSupport/PipelineInfo.cs`, `SurfaceMapper.cs`
- Create: `unity/com.unityaibridge/Tools/MaterialTools.cs`
- Modify: `unity/TestProject/Packages/manifest.json` — `com.unity.render-pipelines.universal`

- [x] `PipelineInfo` определяет конвейер по `GraphicsSettings.currentRenderPipeline`, его шейдер и `Renderer2D`
- [x] `SurfaceMapper` переводит `surface` в свойства Standard, URP Lit/Unlit/Sprite и HDRP Lit, затем вызывает `ValidateMaterial`
- [x] `create_material` по занятому пути отклонять с `ASSET_EXISTS`, как все инструменты ассетов (код появился после этого плана)
- [x] шейдер чужого конвейера отклонять с `WRONG_PIPELINE_SHADER` и названием подходящего
- [x] `assign_material` меняет `sharedMaterials` нужного слота у списка объектов
- [x] write tests в Built-in и URP: прозрачность, эмиссия после повторной валидации, неизвестное свойство, чужой шейдер, занятый путь, нет копий материала
- [x] run tests - must pass before task 2

### Task 2: Свет, окружение и камеры

Настраивает вид сцены.

**Model:** sonnet/medium — однотипные инструменты поверх открытого API

**Files:**
- Create: `unity/com.unityaibridge/Tools/LightingTools.cs`, `CameraTools.cs`

- [x] `set_light` и `set_camera` меняют существующий объект или создают новый, если `target` не задан
- [x] при `Renderer2D` `set_light` создаёт `Light2D`
- [x] `frame` подбирает положение камеры так, чтобы указанные объекты вошли в кадр
- [x] `set_environment` пишет `RenderSettings` активной сцены с отменой
- [x] `bake_lighting` копирует прежние данные освещения и запускает `BakeAsync`; `false` возвращает как `TOOL_FAILED`
- [x] исход брать из `bakeCompleted` и `bakeCancelled`; `Cancel` завершения вызывает `Lightmapping.Cancel`
- [x] write tests: новый свет, свет в 2D, 2D-камера, кадрирование трёх объектов, туман с отменой, отмена запекания
- [x] run tests - must pass before task 3

### Task 3: Физика

Добавляет тела и проверяет их поведение без запуска игры.

**Model:** opus/high — симуляция не должна оставить следов в сцене

**Files:**
- Create: `unity/com.unityaibridge/Tools/PhysicsSupport/PhysicsSandbox.cs`
- Create: `unity/com.unityaibridge/Tools/PhysicsTools.cs`

- [x] `add_collider` с `auto` выбирает форму по сетке или спрайту и сообщает выбор
- [x] `physics_query` вызывает `Physics.SyncTransforms` перед запросом и отдаёт объекты, точки, расстояния
- [x] `PhysicsSandbox` копирует тела, коллайдеры и соединения в сцену предпросмотра, шагает её `PhysicsScene` и `PhysicsScene2D`; сцена не меняется при любом исходе
- [x] столкновения брать из `Physics.ContactEvent` и `GetContacts`, триггеры — из перекрытий; обратные вызовы скриптов на это время выключить
- [x] добавление 2D- и 3D-физики на один объект отклонять с пояснением
- [x] write tests: падение куба, `keep`, 2D-падение, триггер, луч мимо, исключение посреди симуляции, обе матрицы слоёв
- [x] run tests - must pass before task 4

### Task 4: Навигация

Запекает поверхность и проверяет проходимость.

**Model:** sonnet/medium — необязательная сборка по образцу, API небольшой

**Files:**
- Create: `unity/com.unityaibridge/Tools.Navigation/UnityAiBridge.Tools.Navigation.asmdef`, `NavMeshBakeTools.cs`
- Create: `unity/com.unityaibridge/Tools/NavigationTools.cs`
- Modify: `unity/TestProject/Packages/manifest.json` — `com.unity.ai.navigation`

- [x] `bake_navmesh` создаёт или обновляет `NavMeshSurface`, хранит данные ассетом рядом со сценой и сохраняет его GUID
- [x] перед запеканием сделать `Backup`, смену `navMeshData` записать в Undo
- [x] `find_nav_path` привязывает точки через `NavMesh.SamplePosition` и сообщает, если точка далеко от сетки
- [x] `set_nav_agent` добавляет и настраивает `NavMeshAgent`
- [x] write tests: прямой путь, стена, частичный путь, точка вне сетки, отмена запекания с ассетом и без него
- [x] run tests - must pass before task 5

### Task 5: Verify success criteria

Прогоняет всё целиком и чинит найденное.

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1` для EditMode
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [ ] check every statement in `## Success criteria` holds

### Task 6: Update documentation

Синхронизирует документы со сделанным.

**Model:** sonnet/low — описывает уже сделанное изменение

**Files:**
- Modify: `README.md`, `CHANGELOG.md`, `ROADMAP.md`, `docs/rendering.md`

- [x] добавить новые инструменты в каталог `README.md` с уровнем доступа и примером
- [x] описать `surface` и поддержку конвейеров в `docs/rendering.md`
