# Импорт внешних файлов: настройки в том же вызове и замена файла

## Overview
Агент уже умеет скопировать один файл с диска в проект. Настройки импорта он пишет вторым вызовом и должен знать внутренние имена Unity. Заменить картинку новой версией нельзя: занятый путь отклоняется. После плана агент одним вызовом импортирует картинку, звук или модель с понятными настройками. Он же заменяет файл новой версией, и ссылки на ассет остаются.

## Non-goals
- Загрузка по адресу в интернете
- Импорт папки целиком и список файлов в одном вызове: до 50 файлов одной отменой берёт `execute_batch`
- Именованные настройки в `set_import_settings`
- Настройки для отдельных платформ
- Нарезка листа спрайтов: это делает `slice_sprite_sheet`

## Context
- `import_asset` уже есть в `Tools/AssetEditTools.cs`. При сбое файлы возвращает диспетчер.
- `AssetPaths.ResolveNew` вызывают ещё 16 мест. Их поведение не меняется.
- `AssetImporter.GetAtPath` до первого импорта возвращает null. Настройки можно записать только после него.
- `AssetPostprocessor` в пакете недопустим: он заставит Unity заново импортировать ассеты в проектах пользователей.
- `IPropertyAccessor.Write` пишет шаг Undo, а у `import_asset` — `UsesUndo = false`. С группой Undo любой шаг пользователя после импорта запретил бы `undo_operation`.
- Тестовый проект настроен на 3D. В 2D-проекте Unity сама делает новую картинку спрайтом, и её режим может быть `Multiple`.
- Новым файлам `.cs` нужны `.meta`: Unity сейчас не запускают.

## Approach

### Shape
Новый инструмент не появляется: расширяется существующий импорт. Рядом с ним появляется один класс с описанием именованных настроек. Он проверяет их до копирования, применяет к импортёру и читает обратно. Настройки, для которых имён нет, передаются путями, как в отдельном инструменте настроек.

Замена проходит через тот же вызов с явным разрешением. Прежний файл и его `.meta` сначала попадают в журнал файлов, затем готовая копия одним шагом встаёт на место старого файла. Поэтому guid, старые настройки и ссылки сохраняются. Любой сбой возвращает прежний файл.

### Flow
Инструмент проверяет аргументы, размер и цель. Затем он регистрирует файл, копирует его и импортирует. Если заданы настройки, он сверяет вид файла, пишет их и импортирует ещё раз. В ответ попадают настройки, прочитанные после последнего импорта.

### Contracts
- `import_asset(sourcePath, destination, texture?, audio?, model?, values?, overwrite = false)` — `AssetWrite`, `Modes = Edit`, `UsesUndo = false`, в `execute_batch` разрешён
- `texture`: `type` (`Default|Sprite|NormalMap`), `pixelsPerUnit`, `filter` (`Point|Bilinear|Trilinear`), `wrap` (`Repeat|Clamp`), `maxSize`, `compression` (`None|Low|Normal|High`), `mipmaps`
- `audio`: `loadType` (`DecompressOnLoad|CompressedInMemory|Streaming`), `compression` (`PCM|Vorbis|ADPCM`), `quality` (0–1), `mono`
- `model`: `scale`, `rig` (`None|Legacy|Generic|Humanoid`), `animation`, `colliders`
- классы `TextureImportOptions`, `AudioImportOptions`, `ModelImportOptions` — и параметр, и часть ответа; все поля nullable
- `texture.compression`: `None` = `Uncompressed`, `Low` = `CompressedLQ`, `Normal` = `Compressed`, `High` = `CompressedHQ`; `model.rig`: `Humanoid` = `Human`
- значение импортёра вне перечня — поля в ответе нет
- `values`: путь → значение, как в `set_import_settings`; пишутся после именованных настроек
- ответ `AssetChangeResult` дополняется: `replaced?`, `texture?`, `audio?`, `model?` (прочитаны после импорта, только переданный вид), `changes?` (по `values`; `before` — до записи именованных настроек)
- `type: Sprite` для картинки другого типа: без mipmaps, `alphaIsTransparency = true`; явный `mipmaps` важнее
- `type: Sprite` ставит `spriteImportMode = Single`; прежний режим остаётся только у заменённого файла, который уже был спрайтом
- `rig: Generic` и `Humanoid` при `avatarSetup = NoAvatar` ставят `CreateFromThisModel`
- `INVALID_ARGUMENTS` до копирования: два вида сразу; пустой `texture`, `audio`, `model` или `values`; `pixelsPerUnit` или `scale` не больше 0 или не конечны; `quality` вне 0–1; `maxSize` не степень двойки от 32 до 16384; файл больше `MaxSourceBytes = 512L * 1024 * 1024`
- `INVALID_ARGUMENTS` после первого импорта с откатом: вид не подходит импортёру; неверный путь или значение в `values`; `pixelsPerUnit` у картинки, которая не станет спрайтом
- `overwrite: false` и занятый путь — `ASSET_EXISTS`, как сейчас; подсказка называет `overwrite`
- `overwrite: true` и свободный путь — обычный импорт
- `overwrite: true` — `INVALID_ARGUMENTS` для папки, сцены, префаба и ассета в собственном формате Unity (`AssetDatabase.IsNativeAsset`)
- `overwrite: true` и файл только на диске, только в `AssetDatabase` или чужой `.meta` без файла — `ASSET_EXISTS` с советом `recompile`
- `AssetPaths.ResolveNew(destination, currentName, mayExist = false)`: при `true` возвращает путь существующего ассета в его регистре
- `source` и тексты ошибок с путём источника проходят через `SaveStore.HideUser`; он узнаёт профиль и с `/`, и с `\`
- `note`: Unity не знает формат (`DefaultAsset`); картинка больше `maxTextureSize`; у нарезанного листа изменился размер картинки; переопределение платформы перекрывает переданные настройки; `Humanoid` без годного `Avatar`
- журнал: `ToolLog.Trace` — путь ассета, размер, `replaced`, вид настроек, `requestId`; пути источника нет

### Decisions
- **Расширить `import_asset`** rather than новый инструмент: два похожих импорта путали бы агента.
- **Именованные настройки и `values` вместе** rather than только `values`: до импорта агент не может прочитать внутренние имена.
- **Прямая запись в импортёр и `Undo.ClearUndo`** rather than `UsesUndo = true`: отмена импорта не должна зависеть от шагов пользователя в сцене.
- **Два импорта при заданных настройках** rather than запись `.meta` заранее: формат `.meta` не документирован.
- **Замена только с `overwrite`** rather than молча: прежний файл может быть работой пользователя.
- **Нативные форматы не заменяются** rather than общая замена: открытая сцена вызвала бы окно Reload, а несохранённый ассет потерялся бы.

## Risks and open questions
- Крупный файл импортируется дважды и держит главный поток — предел 512 МБ и предупреждение в описании инструмента
- Постпроцессор или пресет проекта может перебить настройки — ответ показывает значения после импорта
- Новая картинка другого размера сдвигает вырезанные спрайты — `note` советует `slice_sprite_sheet`
- Падение Unity посреди импорта замены: `undo_operation` после перезапуска откажет, но копия остаётся в папке копий моста
- Поведение `rig` и сжатия звука проверяется только в Unity — тесты ждут разрешённого прогона

## Success criteria
- PNG с `type: Sprite`, `pixelsPerUnit: 16` и `filter: Point` после одного вызова загружается как `Sprite` с 16 пикселями на единицу
- WAV с `compression: ADPCM` и `mono`, OBJ с `scale: 2` и `colliders` импортированы с этими настройками
- После замены картинки guid и ссылка материала прежние, а размер текстуры новый
- `undo_operation` возвращает прежний файл и `.meta` побайтово
- Неверная настройка не оставляет в проекте нового файла и не меняет старый
- Без `overwrite` занятый путь отклонён, в ответах и ошибках нет папки профиля
- Исходный файл не меняется ни в одном случае

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/check-unity-compile.ps1`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Quick` по ходу; полный с `-TimeoutMinutes 60`); линтер `dotnet format Playwarden.sln --verify-no-changes`. Unity запускать только с разрешения пользователя. До него тесты Unity пишутся и компилируются.
- **Logging:** строка из `### Contracts` пишется до замены и после удачного импорта; ошибки пишет диспетчер

## Implementation Steps

### Task 1: Замена файла и предел размера

Замена трогает файлы пользователя, поэтому идёт первой и отдельно от настроек.

**Model:** opus/high — данные пользователя: сбой посреди замены не должен их терять

**Files:** (от `unity/com.nonichcreate.playwarden`)
- Modify: `Tools/AssetEditTools.cs`, `Tools/Assets/AssetPaths.cs`, `Tools/Common/SaveStore.cs`, `Tests/Editor/AssetEditToolsTests.cs`, `Tests/Editor/SaveDataToolsTests.cs`

- [ ] добавить `mayExist` в `AssetPaths.ResolveNew`
- [ ] в `ImportAsset` проверить размер источника до первого изменения
- [ ] для существующего файла до изменения вызвать `RequireWritable`, `OpenUiDocuments.RequireSaved`, `SavePending` и `Files.Backup`
- [ ] скопировать источник в `<цель>.pwd-tmp`, снять `ReadOnly`, вызвать `FileSwap.Put`; при сбое удалить копию
- [ ] импортировать замену с `ForceUpdate`; ошибки прежнего файла не считать известными
- [ ] научить `HideUser` обоим разделителям и провести через него `source` и ошибки
- [ ] добавить `replaced`, `note` о формате и `ToolLog.Trace`
- [ ] write tests: замена сохраняет guid и ссылку, отмена побайтово, повреждённая замена возвращает файл, другой регистр, свободный путь
- [ ] write tests: отказ для сцены, префаба, материала, папки, файла только для чтения, файла вне базы, `.meta` без файла, `.cs` без `ScriptWrite`
- [ ] write tests: предел размера через `FileStream.SetLength`, неизвестный формат, профиль скрыт с `/` и `\`
- [ ] run tests - must pass before task 2: `check-unity-compile.ps1`, `dotnet test`, линтер; тесты Unity — если прогон разрешён

### Task 2: Настройки картинки и `values`

Задача вводит общий ход «импорт, настройки, повторный импорт». Звук и модель встают на него в задаче 3.

**Model:** opus/high — порядок записи, откат и два импорта должны согласоваться

**Files:** (от `unity/com.nonichcreate.playwarden`)
- Create: `Tools/Common/ImportOptions.cs`, `Tests/Editor/ImportOptionsTests.cs` и их `.meta`
- Modify: `Tools/AssetEditTools.cs`, `Tools/SpriteSheetTools.cs`

- [ ] описать `texture` в `ImportOptions` и проверить значения до копирования
- [ ] вынести из `SliceSpriteSheet` в `ImportOptions.BecomeSprite` только `textureType`, `mipmapEnabled`, `alphaIsTransparency`; условие и режим остаются у вызывающих
- [ ] после первого импорта проверить только вид импортёра и вызвать `PropertyWrites.Read`
- [ ] записать `texture`, затем `values`, вызвать `Undo.ClearUndo(importer)` и один `SaveAndReimport`; `CheckImport` — после него
- [ ] прочитать настройки обратно в ответ, добавить `note` о размерах и переопределении платформы
- [ ] write tests: все поля `texture` сразу, спрайт в режимах проекта 3D и 2D, явный `mipmaps`, `values` поверх `texture`, каждая неверная граница, `texture` для WAV
- [ ] write tests: неверное значение в `values` не оставляет файла, а при замене и изменённого импортёра; шаг пользователя в сцене не мешает `undo_operation`
- [ ] write tests: замена нарезанного листа, замена с переопределением Standalone, `execute_batch` с ошибкой в третьем файле
- [ ] run tests - must pass before task 3: `check-unity-compile.ps1`, `dotnet test`, линтер; тесты Unity — если прогон разрешён

### Task 3: Настройки звука и модели

Добавляет два вида в готовый ход задачи 2. Порядок импортов не меняется.

**Model:** sonnet/medium — два вида по образцу картинки

**Files:** (от `unity/com.nonichcreate.playwarden`)
- Modify: `Tools/Common/ImportOptions.cs`, `Tools/AssetEditTools.cs`, `Tests/Editor/ImportOptionsTests.cs`

- [ ] применить `audio` через `AudioImporter.defaultSampleSettings` и `forceToMono`, незаданные поля оставить
- [ ] применить `model` через `globalScale`, `animationType`, `avatarSetup`, `importAnimation`, `addCollider`
- [ ] дополнить описание `import_asset`: виды настроек, `overwrite`, `execute_batch` для нескольких файлов
- [ ] write tests: WAV с ADPCM и моно, `Streaming` с `quality: 0.5`, `quality` вне границ, переопределение Standalone, `audio` для PNG, два вида сразу
- [ ] write tests: OBJ с масштабом и коллайдером, каждый `rig`, `animation: false`, `Humanoid` без скелета даёт `note` или ошибку импорта
- [ ] run tests - must pass before task 4: `check-unity-compile.ps1`, `dotnet test`, линтер; тесты Unity — если прогон разрешён

### Task 4: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] run full test suite: `dotnet test Playwarden.sln` и, если прогон разрешён, `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -TimeoutMinutes 60`
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если их оставил прогон
- [ ] check every statement in `## Success criteria` holds

### Task 5: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [ ] описать новые параметры в `README.md` и `CHANGELOG.md`, отметить новый предел 512 МБ
- [ ] обновить строку `import_asset` в `skills/playwarden/references/tools.md` и советы в `skills/playwarden/SKILL.md`
- [ ] в `docs/tilemap.md` заменить два вызова на один импорт с `texture`
- [ ] записать в `docs/pitfalls/project-ops.md`: импортёр есть только после первого импорта, `PropertyWrites.Read` — до любой записи, `AssetPostprocessor` недопустим
- [ ] добавить `AssetEditTools` в строку «Читать до правки» этого файла и в таблицу `CLAUDE.md`

## Post-Completion
Без разрешения на прогон тесты Unity и критерии остаются непроверенными. Проверить на настоящем проекте: FBX персонажа с `rig: Humanoid`, длинный OGG со `Streaming`, замену картинки, открытой в Sprite Editor с несохранёнными правками.
