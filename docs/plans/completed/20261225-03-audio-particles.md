# Звук и частицы

## Overview
Мост не умеет ни звук, ни эффекты частиц. Агент не может поставить источник звука с нужными настройками и не может узнать в игре, что звучит. Эффект частиц он собирает вручную по десяткам свойств и не видит результат. После плана агент одним вызовом настраивает источник звука, видит в игре играющие звуки и их громкость. Эффект частиц он создаёт по описанию и смотрит снимки эффекта в несколько моментов времени.

## Non-goals
- Создание микшеров: у Unity нет открытого API для этого. Группу микшера можно только выбрать из готового.
- Правка модулей частиц сверх описания: остальное — через `set_component_property`
- Звук в batchmode и без устройства вывода
- VFX Graph

## Context
- `unity/com.unityaibridge/package.json` — модулей `com.unity.modules.audio` и `com.unity.modules.particlesystem` нет; `EditorToolsTests.Package_declares_the_modules_of_Unity_that_it_uses` сам выводит модули из ссылок сборок, его не менять
- `Tools/Common/SceneRenderer.cs` рисует синхронно: `ParticleSystem.Simulate` прямо перед `Render` попадает в снимок
- `Tools/AnimationPreviewTools.cs` `preview_animation` — образец снимков в моменты времени: `SceneRenderer.WithCamera`, `DrawOnly`, `GameSequence.ComposeGrid`, `ScreenshotTools.RequireGraphics`, отказ в Prefab Mode
- Новый `ParticleSystemRenderer` получает материал Built-in, и URP рисует его пурпурным; `PipelineInfo` о частицах не знает
- `AudioSource.GetOutputData` даёт выборку только в Play Mode, для играющего источника и после первого буфера звука; тесты идут в `-batchmode`, где звука может не быть
- `BatchTests.Tools_that_may_wait_are_declared` — точный список инструментов с `AllowInBatch = false`

## Approach

### Shape
Новый файл инструментов звука даёт два инструмента. Первый ставит или настраивает `AudioSource` на объекте: клип, громкость, высоту, петлю, 2D или 3D, расстояния, группу микшера. Второй в Play Mode перечисляет играющие источники с клипом, временем, громкостью и уровнем сигнала. Он же сообщает, есть ли в сцене ровно один `AudioListener`.

Новый файл инструментов частиц тоже даёт два инструмента. Первый создаёт объект с `ParticleSystem` из заготовки и короткого описания: длительность, петля, поток и всплеск, время жизни, скорость, размер, цвет по времени, форма, гравитация. Материал подбирается под конвейер проекта. Второй рисует эффект в режиме редактирования в заданные моменты времени и отдаёт одну картинку-сетку. Снимок делается на копии, сцена не меняется.

### Contracts
- `set_audio_source(target, clip?, volume?, pitch?, loop?, playOnAwake?, spatialBlend?, minDistance?, maxDistance?, mixerGroup?)` — `SceneWrite`, Edit; создаёт `AudioSource`, если его нет; `mixerGroup` = путь ассета микшера и имя группы `Assets/Audio/Main.mixer:SFX`
- ответ `set_audio_source`: `target`, `created`, `changes` — как у `PropertyWrites.Compare`
- `get_audio_state(limit?)` — `ReadOnly`, Play; строки `object`, `clip`, `time`, `volume`, `spatialBlend`, `mixerGroup`, `rms`, `peak`; `listeners` (число), `muted` (`EditorUtility.audioMasterMute`), `warning` при `listeners != 1`; `rms` и `peak` — `null`, пока источник не отыграл одного буфера
- `create_particle_effect(name, preset?, parent?, position?, duration?, loop?, rate?, burst?, lifetime?, speed?, size?, colors?, shape?, gravity?, maxParticles?)` — `SceneWrite`, Edit, `SupportsDryRun`
- `preset`: `sparks`, `smoke`, `fire`, `dust`, `explosion`, `magic`, `rain`; явные параметры перекрывают заготовку
- `colors` — список цветов градиента по времени жизни, 1–8 штук; `shape`: `cone`, `sphere`, `box`, `circle`, `edge`
- `capture_particles(target, times?, camera?, maxSize?)` — `ReadOnly`, Edit; параметры и отказы как у `preview_animation`; `times` — 1–9 моментов в секундах, по умолчанию `[0.1, 0.5, 1]`; ответ — картинка-сетка и число частиц в каждый момент
- материал эффекта: `GraphicsSettings.currentRenderPipeline.defaultParticleMaterial`, в Built-in `GetBuiltinExtraResource<Material>("Default-ParticleSystem.mat")`; нет материала — `WRONG_PIPELINE_SHADER`
- ошибки: `INVALID_ARGUMENTS` для клипа не `AudioClip` и группы не из микшера, `WRONG_EDITOR_STATE` для `get_audio_state` вне игры

### Decisions
- **Заготовки с перекрытием** rather than только сырые параметры: агенту проще сказать «искры, оранжевые», чем помнить 15 полей.
- **Уровень сигнала через `GetOutputData`** rather than только флаг `isPlaying`: источник может играть с нулевой громкостью или за пределами слышимости.
- **Снимок частиц в режиме редактирования через `Simulate`** rather than в Play Mode: можно смотреть любой момент без запуска игры и без её скриптов.
- **`Simulate` на копии в сцене предпросмотра** rather than на самом компоненте: зерно и состояние частиц пользователя не трогаются ни при каком исходе.
- **Готовый материал частиц конвейера** rather than `new Material`: материал в памяти встраивается в сцену, и префаб из эффекта его теряет.

## Risks and open questions
- Заготовки выглядят по-разному в Built-in и URP — тест проверяет оба через `TestPipeline.Use`
- В `-batchmode` `GetOutputData` может давать нули — тест сигнала пропускается там с причиной и проверяется прогоном с `-Windowed`

## Success criteria
- Агент одним вызовом ставит 3D-источник с клипом и группой микшера, Undo убирает его целиком
- В игре `get_audio_state` показывает играющий клип с ненулевым `rms` и не показывает остановленный
- `create_particle_effect` с заготовкой `sparks` даёт видимые частицы на снимке и в Built-in, и в URP
- `capture_particles` возвращает сетку снимков, а сцена после него не помечена изменённой

## Development Approach
- **Tests:** Regular (code first); `dotnet test UnityAiBridge.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу, полный в конце); линтер `dotnet format UnityAiBridge.sln --verify-no-changes`
- **Logging:** журнал команд фиксирует каждый вызов; число источников и частиц в ответе

## Implementation Steps

### Task 1: Источник звука

Нужен первым: проверка в игре опирается на источники, которые он ставит.

**Model:** sonnet/medium — обычный инструмент правки компонента по готовому образцу

**Files:**
- Create: `unity/com.unityaibridge/Tools/AudioTools.cs`, `Tests/Editor/AudioToolsTests.cs`
- Modify: `unity/com.unityaibridge/package.json`

- [x] добавить `com.unity.modules.audio` в `package.json`
- [x] `set_audio_source` проверяет клип и группу до первого изменения, затем пишет через `Undo`
- [x] группа микшера ищется по имени в `AudioMixer.FindMatchingGroups`; неоднозначное имя — ошибка со списком
- [x] write tests: новый источник, правка существующего, клип не того типа, группа не найдена, одно Undo
- [x] run tests - must pass before task 2

### Task 2: Что звучит в игре

**Model:** sonnet/high — выборка сигнала и состояние Play Mode; легко получить ложный ноль

**Files:**
- Modify: `unity/com.unityaibridge/Tools/AudioTools.cs`, `Tests/Editor/AudioToolsTests.cs`

- [x] `get_audio_state` перечисляет `AudioSource` с `isPlaying` во всех загруженных сценах, по убыванию `rms`, с `limit` и `total`
- [x] `rms` и `peak` считаются по 1024 выборкам `GetOutputData` каждого канала
- [x] ответ сообщает `listeners` и `muted`; ноль или два слушателя дают предупреждение
- [x] тест сигнала в `-batchmode` без звука пропускается через `Assert.Ignore` с причиной
- [x] write tests: играет клип из синусоиды, остановленный не виден, громкость 0 даёт `rms` 0, только что запущенный даёт `null`, нет слушателя, вне игры `WRONG_EDITOR_STATE`
- [x] run tests - must pass before task 3

### Task 3: Эффект частиц по описанию

**Model:** opus/medium — много модулей и заготовок, материал под разные конвейеры

**Files:**
- Create: `unity/com.unityaibridge/Tools/ParticleTools.cs`, `Tools/Common/ParticlePresets.cs`, `Tests/Editor/ParticleToolsTests.cs`
- Modify: `unity/com.unityaibridge/package.json`, `Tools/RenderingSupport/PipelineInfo.cs`

- [x] добавить `com.unity.modules.particlesystem` в `package.json`
- [x] `ParticlePresets` хранит 7 заготовок как наборы значений модулей
- [x] `create_particle_effect` проверяет всё, затем создаёт объект одной группой Undo
- [x] материал берётся по контракту; `PipelineInfo` получает проверку, что это шейдер частиц текущего конвейера
- [x] write tests: каждая заготовка, перекрытие цвета и размера, неверная форма, пробный прогон, Built-in и URP без пурпурного, префаб из эффекта сохраняет материал
- [x] run tests - must pass before task 4

### Task 4: Снимок эффекта

**Model:** opus/medium — копия в сцене предпросмотра и уборка при любом исходе

**Files:**
- Modify: `unity/com.unityaibridge/Tools/ParticleTools.cs`, `Tests/Editor/ParticleToolsTests.cs`

- [x] `capture_particles` копирует объект в сцену предпросмотра, как `PhysicsSandbox`, и удаляет копию в `finally`
- [x] для каждого момента `Simulate(t, true, true)` на копии и кадр через `SceneRenderer`; сетка — `GameSequence.ComposeGrid`
- [x] write tests: три момента дают три кадра, число частиц растёт, у оригинала зерно и `isPlaying` прежние, Undo пуст, сцена не грязная, то же при исключении в середине, объект без `ParticleSystem` — ошибка
- [x] run tests - must pass before task 5

### Task 5: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [x] run full test suite: `dotnet test UnityAiBridge.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2` без `-Quick`
- [x] прогнать `AudioToolsTests` с `-Windowed -Desktop 2`: тест сигнала не пропущен и проходит
- [x] run linter: `dotnet format UnityAiBridge.sln --verify-no-changes`
- [x] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [x] check every statement in `## Success criteria` holds

### Task 6: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [x] добавить инструменты в каталог `README.md`, в `CHANGELOG.md` и в `skills/unity-ai-bridge/references/tools.md`
- [x] описать звук и частицы в `docs/rendering.md`, проверку звука — в `docs/playtest.md`
- [x] записать новые ловушки в `CLAUDE.md`, если они появились

## Post-Completion
Проверить в гонке: искры от трения о бортик через `create_particle_effect`, звук мотора с ненулевым `rms` в `get_audio_state`.
