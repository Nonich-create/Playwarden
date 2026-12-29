# Отчёт о размере сборки

## Overview
Сейчас агент видит общий размер сборки и десять самых больших файлов. Какие ассеты заняли место, он не знает. После плана агент спрашивает размер сборки по ассетам, типам, сценам и файлам. Он получает самое большое сверху и может сравнить две сборки: что выросло, что появилось и что пропало.

## Non-goals
- Сборки, сделанные руками через окно Unity: читаются только сборки моста
- Размер AssetBundles и Addressables
- Советы по сжатию и автоматическое уменьшение ассетов
- Именованные эталоны: сравнить можно только с хранимой сборкой
- Размер на диске после сжатия APK или WebGL: Unity отдаёт размеры ассетов до него

## Context
- `BuildReport.packedAssets` нет для файлов `level0`, `level1` и `globalgamemanagers`. Размер самой сцены виден только в `GetFiles()`.
- Сборка, которая взяла готовые данные прошлой, не содержит `packedAssets`. Так пишет документация Unity 6.6; на 6000.3 не проверено.
- `BuildReport.scenesUsingAssets` заполняется только с `BuildOptions.DetailedBuildReport`.
- `BuildReports.Load` и `Save` берут все `*.json` папки `Library/Playwarden/Builds`. Второй файл с таким расширением станет «последней сборкой» и вытеснит настоящую.
- `BuildRequest.Scenes` пуст при активном Build Profile. Список сцен тогда даёт `EditorBuildSettings.scenes`, вместе с выключенными.
- `BuildReports.Save` работает и до сборки, с итогом `Running`, и уже там удаляет старые записи.
- `ToolTextTests` отклоняет имя инструмента, которого ещё нет: описания называют `get_build_size` только в Task 3.
- `sourceAssetPath` бывает пустым или не путём к файлу: встроенные ресурсы, атласы.

## Approach

### Shape
Клиент сборки после удачной сборки за один проход сворачивает отчёт Unity в свою сводку. В ней ассеты с типами и размерами, их сцены, сцены и все файлы сборки. Сводка ложится рядом с записью о сборке отдельным файлом и удаляется вместе с ней. Перезапуск редактора она переживает. Неудачные сборки не вытесняют последние сводки.

Новый инструмент чтения открывает сводку, группирует её и отдаёт страницами. Со второй сборкой он показывает разницу. Если Unity взяла готовые данные прошлой сборки, мост копирует сводку той сборки, у которой файлы данных совпадают. Инструмент сборки получает флаг полной пересборки: он нужен, когда такой записи нет.

### Contracts
- `get_build_size(by?, requestId?, compareTo?, type?, scene?, limit?, cursor?)` — класс `BuildSizeTools`, `Category = "Build"`, `ReadOnly`, `Modes = Any`, `UsesUndo = false`
- `by`: `asset` (по умолчанию) | `type` | `scene` | `file`
- `requestId`: по умолчанию последняя удачная сборка; нет сводки — `OBJECT_NOT_FOUND`, подсказка называет `clean` и id последней сборки со сводкой
- `compareTo`: `requestId` или `previous` — ближайшая более ранняя по `startedAt` сборка со сводкой, с теми же `target` и `development`
- `type`: точное имя типа; `bytes` — только байты этого типа
- `scene`: полный путь сцены
- `type`, `scene` только для `by: asset`; другой `by` или значение, которого нет в выбранных сборках, — `INVALID_ARGUMENTS` с перечнем до 10 имеющихся
- ответ: `requestId`, `target`, `development`, `startedAt`, `sizeBytes`, `contentBytes`, `contentsFrom?`, `by`, `items[]`, `total`, `nextCursor?`, `compared?`, `note?`
- `compared`: `requestId`, `target`, `development`, `startedAt`, `sizeBytes`, `contentBytes`
- `items[]`: `name`, `bytes`, `percent`; для `asset` — `types[]`, `scenes[]` (до 5), `sceneCount`; для `type` — `assetCount`; для `file` — `role`; для `scene` — `sceneFileBytes?`, `assetBytes`, `exclusiveBytes`
- при `by: scene`: `bytes = sceneFileBytes + assetBytes`; `exclusiveBytes` — ассеты только этой сцены; общий ассет входит в каждую сцену
- `sceneFileBytes`: размер файла `level<N>`, `N` — номер среди включённых сцен; `level<N>.resS` не входит
- `percent`: доля `contentBytes`; для `file` — `sizeBytes`; для `scene` — `contentBytes` плюс все `sceneFileBytes`; при нулевом знаменателе 0
- со сравнением в `items[]` ещё `beforeBytes` и `deltaBytes`; порядок по модулю `deltaBytes`, строки без изменений опущены
- пропавшая строка: `bytes = 0`, `percent = 0`, `types[]` и `scenes[]` из прежней сборки
- `by: file` со сравнением: `<имя>.exe` и `<имя>_Data/` в путях обеих сборок заменены на `<player>.exe` и `<player>_Data/`
- `note`: другие `target` или `development` у `compareTo`; `target` Android — `sizeBytes` не равен размеру загрузки
- без сравнения порядок по `bytes` по убыванию; при равенстве — по `name` (Ordinal)
- пустой `sourceAssetPath` — `name: "(no source asset)"`
- `contentBytes` — сумма `packedSize` и `overhead`; `overhead` входит в `by: type` строкой `(file headers)`
- `BuildOutcome.Contents`: `BuildContents?` — `Assets[]` (`Path`, `Sizes`: тип → байты, `Scenes[]`), `Scenes[]` (`Path`, `FileBytes?`), `Files[]` (`BuiltFile`), `OverheadBytes`, `ContentBytes`, `From?`
- `BuildContents.Of(items, overheadBytes, sceneUsage, scenes, files)` — свёртка из простых данных, без типов Unity
- у удачной сборки без `packedAssets` сводка есть, но `Assets[]` пуст; null означает сбой свёртки
- `BuildContents.TryFold(Func<BuildContents> read): BuildContents?` — исключение даёт null и строку лога
- файл сводки: `Library/Playwarden/Builds/<requestId>.contents`, JSON без отступов
- хранение: 10 последних записей и сверх них 3 последние со сводкой
- `BuildReportInfo.ContentBytes`: `long?`, null без сводки
- `build_player`: параметр `clean` (по умолчанию false) → `BuildRequest.Clean` → `BuildOptions.CleanBuildCache`
- файлы данных для сверки: `level<N>`, `*.assets`, `*.resS`, `*.resource`, `data.unity3d`, `*.data`, `*.data.br`, `*.data.gz`, `*.data.unityweb`
- сверяются имя файла без папки и размер; пустой набор не совпадает ни с чем
- нет `packedAssets` и нет совпавшей сборки: `.contents` не пишется, `notes` советует `clean`
- ошибки: `OBJECT_NOT_FOUND` — нет сборки, нет сводки, нет `previous`
- лог: `get_build_size <id>: by <by>, <total> items`; `build_player <id>: contents <assets> assets, <bytes> bytes, from <own|id|none>`

### Decisions
- **Отдельный инструмент** rather than параметры у `get_build_report`: тот отвечает за итог и ошибки, а здесь списки со страницами и сравнение.
- **Сводка из `BuildReport`** rather than разбор `Editor.log`: журнал округляет размеры, и его формат не обещан.
- **Своя копия сводки** rather than чтение `Library/LastBuild.buildreport`: Unity хранит там только одну сборку, сравнивать было бы не с чем.
- **`DetailedBuildReport` включён всегда** rather than по параметру: он стоит несколько процентов времени, а без него сцен нет и нужна новая сборка.
- **Сводка прошлой сборки копируется** rather than хранится ссылкой: запись, на которую ссылаются, со временем удаляется.
- **Ошибка, если у последней сборки нет сводки,** rather than ответ по более ранней: агент принял бы старые размеры за новые.

## Risks and open questions
- Unity 6000.3 может отдать `packedAssets` при повторной сборке иначе, чем пишет документация — тест настоящей сборки принимает оба случая и пишет, какой был
- Формат строк `scenePaths` Unity описывает словами — сцена ищется по окончанию строки, проверяет настоящая сборка
- У Android и WebGL сцены лежат внутри общего архива — `sceneFileBytes` тогда null

## Success criteria
- После сборки `get_build_size` первым называет самый большой ассет и его сцены
- Сумма `bytes` при `by: type` равна `contentBytes`
- `compareTo: previous` показывает добавленный, удалённый и выросший ассет с верным `deltaBytes`
- Повторная сборка без изменений отвечает теми же ассетами, а не пустым списком
- После перезапуска редактора ответ тот же
- Ошибка при чтении отчёта Unity не делает удачную сборку неудачной

## Development Approach
- **Tests:** Regular (code first); `dotnet test Playwarden.sln`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/check-unity-compile.ps1`; `powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Desktop 2` (`-Filter` по ходу, полный с `-TimeoutMinutes 60` в конце; только когда пользователь разрешил запуск Unity); линтер `dotnet format Playwarden.sln --verify-no-changes`
- **Logging:** `ToolLog.Trace`, строки из `### Contracts`; сбой свёртки отчёта — `ToolLog.Trace` с текстом исключения

## Implementation Steps

### Task 1: Свёртка отчёта Unity

Собирает из отчёта Unity данные, на которых стоит всё остальное.

**Model:** opus/high — отчёт Unity неполон, а его части сводятся по имени файла и строке сцены

**Files:**
- Create: `unity/com.nonichcreate.playwarden/Tools/Common/BuildContents.cs`, `Tests/Editor/BuildSizeToolsTests.cs`
- Modify: `Tools/Common/BuildClient.cs`, `Tools/BuildTools.cs`, `Tests/Editor/BuildToolsTests.cs`

- [ ] `UnityBuildClient.Build` ставит `DetailedBuildReport`, а по `Clean` — `CleanBuildCache`, в ветке профиля тоже
- [ ] `build_player` получает `clean` и передаёт его в `BuildRequest`
- [ ] `UnityBuildClient.Describe` одним проходом по `packedAssets` заполняет `BuildOutcome.Contents` удачной сборки через `TryFold`
- [ ] `FakeBuild` и помощников `BuildToolsTests` вынести в общий базовый класс
- [ ] write tests: `Of` с выключенной первой сценой, ассет двух типов, пустой путь, архив без `level<N>`, `TryFold` с исключением, `clean`
- [ ] run `tools/check-unity-compile.ps1` - must pass before task 2; тесты Unity идут в Task 4

### Task 2: Хранение сводки

Кладёт сводку рядом с записью о сборке и находит замену, когда Unity взяла готовые данные.

**Model:** opus/high — порядок записи, удаления и копирования должен согласоваться, ошибка подставит чужие размеры

**Files:**
- Modify: `Tools/Common/BuildReports.cs`, `Tools/BuildTools.cs`, `Tests/Editor/BuildSizeToolsTests.cs`, базовый класс тестов из Task 1

- [ ] `BuildReports` пишет и читает `.contents` через `FileSwap`; нечитаемая сводка считается отсутствующей
- [ ] старые записи удаляет только итоговое сохранение; оно удаляет и `.contents` без своей записи
- [ ] `BuildCompletion.Run` сохраняет сводку до итоговой записи; сбой свёртки или записи попадает в `notes`
- [ ] там же: при пустом `Assets` скопировать `Assets`, `Scenes`, `OverheadBytes`, `ContentBytes` последней совпавшей сборки
- [ ] `TearDown` тестов удаляет и `.contents`
- [ ] write tests: последний отчёт — не сводка, десять неудачных сборок не удаляют сводку, сводка без записи удалена, повреждённая сводка
- [ ] write tests: копия при другом `outputPath`, нет копии при другом размере, нет копии без файлов данных
- [ ] run `tools/check-unity-compile.ps1` - must pass before task 3

### Task 3: Инструмент get_build_size

Отдаёт сводку агенту.

**Model:** sonnet/high — четыре группировки, фильтры и сравнение должны сходиться в суммах

**Files:**
- Create: `Tools/BuildSizeTools.cs`
- Modify: `Tools/BuildTools.cs`, `Tests/Editor/BuildSizeToolsTests.cs`

- [ ] `get_build_size` проверяет параметры, выбирает сборку и открывает её сводку
- [ ] группировки `asset`, `type`, `scene`, `file` и фильтры `type`, `scene`
- [ ] сравнение: объединение имён двух сборок; `note` по контракту
- [ ] описание `build_player` называет `get_build_size`
- [ ] write tests: каждая группировка на сводке с известными числами, сумма типов, общий ассет двух сцен, ассет без сцены
- [ ] write tests: ассет двух типов с фильтром `type`, опечатка в `type`, страницы
- [ ] write tests: появился, пропал, вырос, без изменений, другое имя exe, `previous` мимо неудачной и другой платформы, Android с `note`
- [ ] write tests: нет сборок, последняя удачная без сводки при более ранней со сводкой, фильтр с чужим `by`
- [ ] run `tools/check-unity-compile.ps1` - must pass before task 4

### Task 4: Настоящая сборка

Проверяет то, что подставной клиент проверить не может. Начинается, только когда пользователь разрешил запуск Unity.

**Model:** opus/high — поведение `BuildReport` в 6000.3 известно только из документации

**Files:**
- Modify: `Tests/Editor/BuildSizeToolsTests.cs`, при расхождении — `Tools/Common/BuildClient.cs`

- [ ] `test-unity.ps1 -Platform EditMode -Desktop 2 -Filter Build` проходит с тестами задач 1–3
- [ ] тест `[Category("Slow")]`: сцена со спрайтом из несжатой текстуры 512×512 без мипов собирается под Windows с `clean: true`
- [ ] write tests: текстура не меньше 1048576 байт и названа со своей сценой; `sceneFileBytes` есть; сумма типов равна `contentBytes`
- [ ] write tests: вторая сборка без `clean` и без изменений отвечает теми же ассетами; тест пишет `contentsFrom` в вывод
- [ ] run tests - must pass before task 5

### Task 5: Verify success criteria

**Model:** sonnet/medium — запускает проверки и исправляет то, что они покажут

- [ ] run full test suite: `dotnet test Playwarden.sln` и `tools/test-unity.ps1 -Platform EditMode -Desktop 2 -TimeoutMinutes 60`
- [ ] run linter: `dotnet format Playwarden.sln --verify-no-changes`
- [ ] вернуть `unity/TestProject/ProjectSettings` и удалить `Assets/Resources/PerformanceTestRun*`, если прогон их оставил
- [ ] check every statement in `## Success criteria` holds

### Task 6: Update documentation

**Model:** sonnet/low — описывает уже сделанное изменение

- [ ] добавить инструмент и параметр `clean` в `README.md` (категория `Build`), `CHANGELOG.md` и `skills/playwarden/references/tools.md`
- [ ] в `skills/playwarden/SKILL.md`, строка «Build:», назвать `get_build_size`
- [ ] в `docs/pitfalls/project-ops.md` записать, что `packedAssets` не даёт и когда он пуст
- [ ] добавить план в `ROADMAP.md`; в «Не проверено» `CLAUDE.md` — размер сборки Android, WebGL и с Build Profile
