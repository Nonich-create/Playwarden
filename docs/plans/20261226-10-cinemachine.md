# Камера Cinemachine, следящая за героем

## Overview
Мост умеет поставить неподвижную камеру, но не камеру, которая идёт за героем. После плана агент одним вызовом создаёт следящую камеру для 2D, изометрии или вида сзади. Камера не выходит за границы карты. Агент читает, какая камера сейчас главная, переключает камеры с плавным переходом и настраивает тряску. Инструменты есть в списке, только если в проекте установлен Cinemachine 3.1 или новее.

## Non-goals
- Cinemachine 2.x: там другие классы и другая сборка
- Вращение камеры мышью или стиком, полёт по рельсам, Timeline
- Несколько игроков на одном экране (каналы Cinemachine)
- Отдельный переход для каждой пары камер
- Зоны, которые переключают камеры сами. Это скрипт игры: он меняет приоритет.
- Камера внутри файла префаба

## Context
- Пакета Cinemachine в `unity/TestProject` нет. Поставить его может только запущенный редактор.
- `manifest.json` редактора 6000.3.10f1 рекомендует Cinemachine 2.10.5. Без версии в запросе можно получить 2.x, где инструментов не будет.
- `tools/check-unity-compile.ps1` увидит новые сборки только после первой компиляции в Unity.
- `Reset()` компонента не вызывается в Play Mode. Поля Cinemachine остались бы нулевыми: тряска молчит, сглаживания нет.
- `CinemachineBrain` каждый кадр пишет положение и линзу камеры, и в Edit Mode тоже, мимо Undo.
- `CinemachineConfiner2D` принимает только `BoxCollider2D`, `PolygonCollider2D` и `CompositeCollider2D`, в том числе выключенные. Смещение `BoxCollider2D` он не учитывает, новый размер сам не замечает.
- Очередь камер помнит старый `Priority` до следующего кадра.
- Когда сборка загружена, `ToolTextTests` знает только готовые инструменты. Тексты называют новый инструмент не раньше его задачи.

## Approach

### Shape
Появляется необязательная сборка инструментов Cinemachine и сборка её тестов. Они устроены как пара сборок для Rule Tile. Обязательные сборки на Cinemachine не ссылаются.

Первый инструмент создаёт или меняет следящую камеру. Он сам добавляет управляющий компонент на обычную камеру сцены и сразу ставит её на место. Второй перечисляет следящие камеры и называет главную. Третий настраивает источник тряски на объекте, четвёртый запускает её в игре. Существующий инструмент обычной камеры предупреждает, если ею управляет Cinemachine.

Граница карты для 2D — прямоугольник вокруг всего, что нарисовано под указанным объектом, или готовый коллайдер. Внутри остаётся весь кадр. Для 3D нужен готовый объёмный коллайдер, и внутри остаётся только сама камера.

### Contracts
- сборка `Playwarden.Tools.Cinemachine` в `Tools.Cinemachine/`, пространство имён такое же; ссылки `Playwarden.Sdk`, `Playwarden.Tools`, `Unity.Cinemachine`
- сборка `Playwarden.Tools.Cinemachine.Tests` в `Tests/Editor.Cinemachine/`
- `versionDefines`: `com.unity.cinemachine`, `3.1.0`, `PWD_CINEMACHINE`
- пакет в `unity/TestProject`: `com.unity.cinemachine@3.1.8`
- все инструменты: `Category = "Rendering"`; `set_follow_camera` и `set_camera_shake`: `SupportsDryRun = true`
- `set_follow_camera(target?, name?, follow?, style?, camera?, distance?, pitch?, yaw?, offset?, damping?, deadZone?, orthographicSize?, fov?, bounds?, priority?, blend?, shake?)` — `SceneWrite`, `Modes = Any`
- `target` — объект с `CinemachineCamera`; без него создаётся новый, тогда `follow` обязателен; имя по умолчанию `Follow Camera`
- у существующей камеры пропущенный параметр не меняется; набор `other` заменяется только при явном `style`
- `style`: `flat` | `angled` | `behind`; для новой камеры по умолчанию `flat` при ортографической `camera` без поворота, иначе `angled`
- `flat`: `CinemachinePositionComposer`, поворот 0
- `angled`: `CinemachinePositionComposer`, поворот `(pitch, yaw, 0)`, по умолчанию 30 и 45
- `behind`: `CinemachineFollow` с `LockToTargetWithWorldUp` и `CinemachineRotationComposer`; `pitch` по умолчанию 20
- `camera` — объект с `Camera`; по умолчанию `Camera.main`
- `distance` по умолчанию 10; `damping` по умолчанию 1; `offset` — `{x, y, z}` в осях героя
- `flat`, `angled`: `distance` → `CameraDistance`, `offset` → `TargetOffset`, `damping` → `Damping`, `deadZone` → `Composition.DeadZone`
- `behind`: `FollowOffset = (0, distance·sin(pitch), -distance·cos(pitch))`, `damping` → `TrackerSettings.PositionDamping`; `offset` и `deadZone` → `CinemachineRotationComposer`
- диапазоны: `distance`, `orthographicSize`, `seconds`, `radius` > 0; `damping` 0–20; `deadZone` — `{x, y}` 0–1; `fov` 1–179; `pitch` -89–89; `blend.seconds` ≥ 0
- отклоняются: `pitch` и `yaw` при `flat`, `yaw` при `behind`, `fov` при ортографической `camera`, `orthographicSize` при перспективной
- `orthographicSize` и `fov` — в `CinemachineCamera.Lens`; новая камера берёт линзу через `LensSettings.FromCamera`
- `bounds` — объект или `none`; `none` снимает ограничение
- `flat`: поддерживаемый `Collider2D` самого объекта берётся как есть, если под объектом нет `Tilemap`; иначе строится прямоугольник
- `angled`, `behind`: `Collider` самого объекта
- прямоугольник: занятые клетки `Tilemap` (`TileScan`) и `Renderer.bounds` остального
- объект прямоугольника: `Camera Bounds` в корне сцены, выключенный `BoxCollider2D`, `offset = 0`
- `Camera Bounds` меняется, если на него ссылается только эта камера; иначе создаётся новый
- `priority` — целое, по умолчанию 0; `blend` — `{style, seconds}`: `cut` | `easeInOut` | `linear`, пишется в `CinemachineBrain.DefaultBlend`
- `shake` — есть ли `CinemachineImpulseListener`; для новой камеры `true`; `flat` ставит `Use2DDistance`
- ответ: `object`, `path`, `created`, `camera`, `createdBrain`, `live`, `style`, `follow`, `priority`, `position`, `rotation`, `bounds?` (`object`, `created`, `min`, `max`), `warnings?`
- `warnings`: другая включённая камера с тем же наибольшим `priority`; кадр `flat` больше границы; камера у героя вне объёма; скрипты из `Assets` на обычной камере
- `get_follow_cameras(limit?, cursor?)` — `ReadOnly`, `Modes = Any`
- ответ: `brains[]` (`camera`, `active`, `blending`, `blend`), `items[]` (`object`, `path`, `priority`, `live`, `enabled`, `follow`, `style`, `bounds`, `shake`, `position`), `total`, `nextCursor`; чужой набор компонентов — `style: "other"`
- `set_camera_shake(target, shape?, seconds?, direction?, radius?)` — `SceneWrite`, `Modes = Edit`; `CinemachineImpulseSource` на объекте
- `shape`: `recoil` | `bump` | `explosion` | `rumble`, по умолчанию `bump`; `seconds` по умолчанию 0.2; `direction` по умолчанию `(0, -1, 0)`; без `radius` — `Uniform`, с ним — `Dissipating` и `DissipationDistance`
- ответ `set_camera_shake`: `object`, `path`, `created`, `shape`, `seconds`, `direction`, `radius?`, `warnings?`
- `shake_camera(target, force?)` — `SceneWrite`, `Modes = Play`, `UsesUndo = false`; `GenerateImpulseWithForce`, `force` по умолчанию 1; ответ `listeners` — главные камеры, которые слушают канал источника; при 0 — `warnings`
- `INVALID_ARGUMENTS`: герой, камера и `target` в разных сценах или в префабе; у `bounds` нет ни коллайдера, ни нарисованного; нет `Collider` для 3D; невыпуклый `MeshCollider`; `shake_camera` без источника
- `set_camera` для объекта с `CinemachineVirtualCameraBase` без `Camera`: `INVALID_ARGUMENTS`, подсказка `set_follow_camera`
- `WRONG_EDITOR_STATE`: нет камеры в сцене; новая камера или новый компонент в Play Mode
- `AMBIGUOUS_OBJECT`: нет `camera` и `Camera.main`, а камер несколько

### Decisions
- **Прямоугольник вокруг карты** rather than ромб изометрической карты: внутри ромба экран не доходит до углов, и герой уходит из кадра.
- **У Tilemap коллайдер не берётся за границу** rather than первый найденный `Collider2D`: на карте стен это форма стен, а не карты.
- **Коллайдер прямоугольника выключен** rather than триггер на отдельном слое: `physics_query` находит триггеры на всех слоях и счёл бы всю карту занятой.
- **Только Cinemachine 3.1+** rather than обе ветки: у 2.x другие имена классов, это был бы второй набор инструментов.
- **Переключение через `priority`** rather than отдельный инструмент: так же камеры переключает сама игра.
- **Создание только в Edit Mode** rather than заполнение всех полей вручную в игре: такая камера всё равно исчезла бы после выхода.

## Risks and open questions
- Другой план или пользователь может поставить в проект Cinemachine 2.x — сборки не будет, подсказка называет нужную версию
- Скрипт на обычной камере может спорить с Cinemachine — ответ называет скрипты проекта на этой камере
- Карту перерисовали, а прямоугольник старый — повторный вызов с `bounds` пересчитывает его, документация говорит об этом
- Тесты Unity прошлых планов ещё не запускались — до задачи 2 нужен их полный прогон, иначе падения смешаются
- Имена классов взяты из исходников ветки 3.1.9 — задача 2 сверяет их с установленной версией

## Success criteria
- В проекте без Cinemachine мост компилируется, а новых инструментов нет в списке
- Один вызов ставит камеру на героя, и снимок сцены из неё показывает героя в центре
- У края карты кадр `flat` остаётся внутри прямоугольника, а камера `angled` — внутри объёма
- В игре камера идёт за героем, а повышение `priority` второй камеры делает её главной
- `shake_camera` сдвигает камеру, и после тряски она возвращается
- `undo_operation` убирает следящую камеру, и обычная камера стоит на прежнем месте

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (по ходу `-Filter Cinemachine`, полный прогон с `-TimeoutMinutes 60`); без Unity — `tools/check-unity-compile.ps1`; линтер `dotnet format Playwarden.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace` в каждом меняющем инструменте: объект, стиль, граница, приоритет, `RequestId`

## Implementation Steps

### Task 1: Сборки, регистрация и обычная камера

Всё, что делается без пакета и без запуска Unity.

**Model:** sonnet/medium — правки по образцу сборки Rule Tile в известных местах

**Files:**
- Modify: `unity/com.nonichcreate.playwarden/Editor/Registry/ToolRegistry.cs`, `Tools/CameraTools.cs`
- Modify: `AssemblyInfo.cs` в `Protocol`, `Sdk`, `Editor`, `Tools`, `Tests/Editor`
- Modify: `Tests/Editor/ToolTextTests.cs`, `Tests/Editor/Dispatching/BatchTests.cs`
- Create: `Tools.Cinemachine/` и `Tests/Editor.Cinemachine/`: `.asmdef`, `AssemblyInfo.cs`, `.meta`

- [ ] создать обе сборки по образцу `Tools.Tilemap` и `Tests/Editor.Tilemap`
- [ ] добавить `Playwarden.Tools.Cinemachine` в `ToolRegistry.IsBuiltIn`, списки `ToolTextTests` и папки `BatchTests`
- [ ] добавить `InternalsVisibleTo` для тестовой сборки в пять `AssemblyInfo.cs`, для сборки инструментов — в `Tools`
- [ ] в `ToolTextTests` считать четыре новых имени известными, когда сборки нет
- [ ] `set_camera` предупреждает, если на камере есть компонент `Unity.Cinemachine.CinemachineBrain`, найденный по имени типа
- [ ] `set_camera` не добавляет `Camera` объекту следящей камеры, а отвечает ошибкой из `### Contracts`
- [ ] run tests: `check-unity-compile.ps1` и `dotnet test` - must pass before task 2

### Task 2: Установка пакета

Нужны два запуска Unity: до установки и после. Без разрешения пользователя задача не начинается. Потом сборки проверяет `check-unity-compile.ps1`, и задачи 3–6 пишутся без редактора.

**Model:** sonnet/medium — образец есть, но надо сверить имена классов с установленным пакетом

**Files:**
- Modify: `unity/TestProject/Packages/manifest.json`, `packages-lock.json`

- [ ] до установки пакета запустить тесты с `-Filter ToolTextTests`: мост компилируется без Cinemachine
- [ ] записать `com.unity.cinemachine` `3.1.8` в `manifest.json` и дать Unity обновить `packages-lock.json`
- [ ] если пакет не установился, вернуть оба файла и остановить план
- [ ] сверить имена из `### Contracts` с исходниками в `Library/PackageCache`
- [ ] run tests: `ToolTextTests` и `BatchTests` с пакетом; `check-unity-compile.ps1` печатает `OK` для обеих сборок

### Task 3: Следящая камера

**Model:** opus/high — порядок обновления Cinemachine в Edit Mode, Undo и смена стиля должны сойтись

**Files:**
- Create: `Tools.Cinemachine/FollowCameraTools.cs`, `Tools.Cinemachine/FollowRig.cs`, `Tests/Editor.Cinemachine/FollowCameraToolsTests.cs`

- [ ] `set_follow_camera` проверяет все аргументы до первого изменения; пока без `bounds`, `priority` и `blend`
- [ ] `FollowRig` ставит компоненты стиля через Undo и удаляет компоненты прежнего стиля
- [ ] записать `Transform` и `Camera` обычной камеры через `Undo.RegisterCompleteObjectUndo`
- [ ] в Edit Mode по порядку: `UpdateCameraState(up, -1)` следящей камеры, затем `ManualUpdate` обычной с временным `UpdateMethod`
- [ ] write tests: герой в центре при трёх стилях, смена стиля, чужая сцена, нет камеры, `pitch` при `flat`, `fov` при ортографической
- [ ] write tests: отмена после сдвига героя по другой оси, пробный прогон без следов
- [ ] run tests: `check-unity-compile.ps1` без ошибок; прогон Unity — задача 7

### Task 4: Список камер и переключение

**Model:** sonnet/high — главную камеру выбирает очередь Cinemachine, ответ должен совпасть с ней

**Files:**
- Modify: `Tools.Cinemachine/FollowCameraTools.cs`, `Tools/CameraTools.cs`, `Tests/Editor.Cinemachine/FollowCameraToolsTests.cs`

- [ ] `set_follow_camera` пишет `priority` и `blend`; при новом `priority` вызывает `Prioritize()` до обновления камер
- [ ] `get_follow_cameras` перечисляет камеры открытых сцен через `Paging`
- [ ] описание `set_camera` называет `set_follow_camera` и пакет `com.unity.cinemachine` 3.1
- [ ] write tests: новый `priority` сразу даёт `live`, равные приоритеты, неглавная камера стоит у героя, `priority` у `other` не трогает компоненты
- [ ] write tests: предупреждение и отказ `set_camera`, страницы списка, сцена без камер
- [ ] run tests: `check-unity-compile.ps1` без ошибок; прогон Unity — задача 7

### Task 5: Границы карты

**Model:** opus/high — запекание границы и проверка краёв кадра в двух видах

**Files:**
- Create: `Tools.Cinemachine/CameraBounds.cs`, `Tests/Editor.Cinemachine/CameraBoundsTests.cs`
- Modify: `Tools.Cinemachine/FollowCameraTools.cs`

- [ ] `CameraBounds` выбирает готовый коллайдер или строит `Camera Bounds`; свой прежний объект меняет, а не создаёт второй
- [ ] `flat` ставит `CinemachineConfiner2D`, `angled` и `behind` — `CinemachineConfiner3D`
- [ ] после изменения вызвать `InvalidateBoundingShapeCache` и `BakeBoundingShape`, затем обновить камеру
- [ ] добавить предупреждения о большом кадре и о камере вне объёма
- [ ] write tests, `flat`: край прямоугольной и изометрической карты, стены с `CompositeCollider2D`, стёртый край карты, `none`, маленькая карта, `CircleCollider2D`, пустой объект
- [ ] write tests: `angled` внутри `BoxCollider`, без коллайдера, невыпуклая сетка
- [ ] write tests: две камеры с разными картами, `physics_query` не находит `Camera Bounds`
- [ ] run tests: `check-unity-compile.ps1` без ошибок; прогон Unity — задача 7

### Task 6: Тряска и проверка в игре

**Model:** sonnet/high — тесты Play Mode со своими ловушками

**Files:**
- Create: `Tools.Cinemachine/CameraShakeTools.cs`, `Tests/Editor.Cinemachine/CameraPlayTests.cs`

- [ ] прочитать `docs/pitfalls/input-and-play.md` и `docs/pitfalls/tests.md` до тестов
- [ ] `set_camera_shake` ставит источник и предупреждает, если ни одна камера не слушает тряску
- [ ] `shake_camera` запускает источник и возвращает число слушающих камер
- [ ] write tests, Edit Mode: источник с `radius` и без, повторный вызов, `shake_camera` вне игры отклонён
- [ ] write tests, Play Mode, `Category("Slow")`: камера идёт за героем, приоритет переключает, тряска сдвигает и затихает, новая камера отклонена
- [ ] write tests, Play Mode: объект без источника, слушатель только на неглавной камере даёт 0, дальний источник с `radius` слабее
- [ ] run tests: `check-unity-compile.ps1` без ошибок; прогон Unity — задача 7

### Task 7: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -Filter Cinemachine`: исправить упавшие до полного прогона
- [ ] run full test suite: `dotnet test Playwarden.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -TimeoutMinutes 60`
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*` с `.meta`
- [ ] check every statement in `## Success criteria` holds

### Task 8: Update documentation

**Model:** sonnet/medium — объясняет новую область: стили, границы, приоритет

- [ ] в `docs/rendering.md` описать следящую камеру: установка с версией, стили, границы, переключение и тряска из кода игры
- [ ] в `SKILL.md`: положение и линзу камеры под управлением Cinemachine меняет только `set_follow_camera`, а не `set_transform`
- [ ] добавить план в `ROADMAP.md`, непроверенное — в «Не проверено» `CLAUDE.md`
- [ ] добавить инструменты в `README.md`, `CHANGELOG.md`, `skills/playwarden/SKILL.md` и `references/tools.md`
- [ ] убрать Cinemachine из «не поддерживается» в `docs/animation.md` и `SKILL.md`
- [ ] добавить обе сборки в таблицу `CLAUDE.md` и в `docs/architecture.md`
- [ ] записать ловушки в `docs/pitfalls/rendering.md` и область в таблицу ловушек `CLAUDE.md`

## Post-Completion
Посмотреть в настоящей изометрической игре, нравится ли плавность, мёртвая зона и сила тряски: тест этого не решит. Проверить камеру с Pixel Perfect Camera из URP: Cinemachine требует для неё своего расширения.
