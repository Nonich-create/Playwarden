# CLAUDE.md

Playwarden: MCP-сервер (.NET 10) + пакет Unity + SDK инструментов. Пользовательское описание — в [README.md](README.md) (английское, краткое) и [README.ru.md](README.ru.md) (полное, править вместе),
устройство — в [docs/architecture.md](docs/architecture.md). Документы и общение — по-русски, код, комментарии и тексты логов — по-английски.

## Структура

- `src/Playwarden.Server` — MCP-сервер. Протокол подключён ссылкой на исходники пакета (`<Compile Include>`).
- `tests/Playwarden.Server.Tests` — тесты сервера (`FakeEditor`, `BridgeServerTests.StartAsync`).
- `tests/Playwarden.E2E` — сквозные тесты с настоящим Unity. Не входят в `Playwarden.sln`.
- `unity/com.nonichcreate.playwarden` — пакет. `unity/TestProject` — проект для тестов, подключает пакет и перечисляет его в `testables`.
- `tools/test-unity.ps1` — запуск тестов Unity. `docs/plans` — планы, `docs/` — документация.

## Границы сборок пакета

Все сборки с `includePlatforms: ["Editor"]`, кроме `Tests/Components` и пустой `Tests/PlayMode`: они для всех платформ.

| Каталог | Сборка | Видит |
|---|---|---|
| `Protocol/` | `Playwarden.Protocol` | ничего от движка; общий код с сервером |
| `Sdk/` | `Playwarden.Sdk` | ничего из пакета (только Newtonsoft и движок); публичный контракт инструментов |
| `Editor/` | `Playwarden.Editor` | Protocol, Sdk; реестр, соединение, главный поток, журнал |
| `Tools/` | `Playwarden.Tools` | только Sdk |
| `Tools.InputSystem/` | `Playwarden.Tools.InputSystem` | Sdk, Tools, Input System; собирается, только если пакет Input System установлен (`PWD_INPUT_SYSTEM`), и сообщает о себе через `InputBackends.Register` |
| `Tools.UGui/` | `Playwarden.Tools.UGui` | Sdk, Tools, uGUI, TextMeshPro и Input System, если он установлен (`PWD_INPUT_SYSTEM`); собирается, только если установлен `com.unity.ugui` (`PWD_UGUI`), и сообщает о себе через `RuntimeUi.Register`; UI Toolkit проверяет сама `Tools` |
| `Tools.TestRunner/` | `Playwarden.Tools.TestRunner` | Sdk, Tools и Unity Test Framework; собирается, только если он установлен (`PWD_TEST_FRAMEWORK`) |
| `Tools.Navigation/` | `Playwarden.Tools.Navigation` | Sdk, Tools и AI Navigation; собирается, только если установлен `com.unity.ai.navigation` (`PWD_AI_NAVIGATION`); в ней только `bake_navmesh` |
| `Tools.Tilemap/` | `Playwarden.Tools.Tilemap` (пространство имён `Playwarden.Tools.RuleTiles`) | Sdk, Tools и 2D Tilemap Extras; собирается, только если установлен `com.unity.2d.tilemap.extras` 6.0.0+ (`PWD_TILEMAP_EXTRAS`); в ней только `create_rule_tile` |
| `Tests/Editor` | `Playwarden.Editor.Tests` | `defineConstraints: UNITY_INCLUDE_TESTS` |
| `Tests/Editor.UGui` | `Playwarden.Tools.UGui.Tests` | тесты `Tools.UGui`; `defineConstraints: PWD_UGUI`; `UiTestBase` и `DispatcherHarness` из `Tests/Editor` |
| `Tests/Editor.Navigation` | `Playwarden.Tools.Navigation.Tests` | тесты `Tools.Navigation`; `defineConstraints: UNITY_INCLUDE_TESTS`, `PWD_AI_NAVIGATION` |
| `Tests/Editor.Tilemap` | `Playwarden.Tools.Tilemap.Tests` | тесты `Tools.Tilemap`; `defineConstraints: UNITY_INCLUDE_TESTS`, `PWD_TILEMAP_EXTRAS` |
| `Tests/Components` | `Playwarden.TestComponents` | тестовые MonoBehaviour: редакторские скрипты Unity не принимает; разрешён `unsafe` |

Правила:
- Код `Protocol/` компилируют и Unity (C# 9, без `IsExternalInit`), и сервер: нет `init` и `record`.
- Преобразование `EntityId` в строку и обратно — только в `Editor/Objects/ObjectResolver.cs`, только в главном потоке.
- В сетевом потоке работают `RequestRouter`, `ToolInvoker.Prepare`, `ArgumentBinder`, `AccessPolicy.Demand`,
  `MainThreadDispatcher.Query` и `Cancel`. В них нельзя вызывать Unity API и ждать главный поток.
- Инструменты выполняет главный поток. Перед вызовом `ToolInvoker.InvokeAsync` ещё раз проверяет доступ, а также режим
  (Edit или Play).
- Отложенную работу вешать на `EditorApplication.update`, не на `delayCall`
  (в свёрнутом редакторе он может не выполниться).
- Журнал команд и ожидающие операции переживают перезагрузку домена. Команда не выполняется второй раз.
- Файлы, которые инструмент меняет, сначала копируются: `context.Files.Backup(path)`; новые — `RegisterCreated(path)`.
  Пути вне Assets, Packages, ProjectSettings отклоняются.

## Правила написания инструмента

Подробно: [docs/custom-tools.md](docs/custom-tools.md).

- Публичный static-метод с `[BridgeTool(name, description)]` в `Tools/`. Имя уникально, `snake_case`.
- Значения по умолчанию атрибута: `Access=SceneWrite`, `Modes=Any`, `Category="Custom"`, `UsesUndo=true`.
  Инструмент, который ничего не меняет, обязан поставить `Access = AccessLevel.ReadOnly`.
- `UsesUndo = false` — если Undo не отменит работу инструмента (перекомпиляция, Play Mode, очистка консоли).
- Не вызывать `Undo.IncrementCurrentGroup`: группу `AI: <tool>` открывает диспетчер.
- Вернуть `ToolResult`, DTO или `Task` от них. `UnityEngine.Object`, `void` и `Task` без результата отклоняются.
- Параметр обязателен, если у него нет значения по умолчанию и он не `Nullable<T>`. Члены DTO необязательны без `[JsonRequired]`.
  Описывать параметры через `[ToolParam]`. JSON: camelCase, null пропускается, enum по имени, векторы `{x,y,z}`.
- Ошибки — `throw new ToolException(ToolErrorCodes.X, message, hint)`. Сообщение говорит, что не так, подсказка — что делать.
- Списки: `limit` (по умолчанию 50, максимум 500), `cursor`, ответ с `nextCursor` и `total`. Есть `Tools/Common/Paging`.
  Курсор должен называться ровно `cursor`: только тогда сервер советует листать при обрезке текста.
- Объект — параметр `target` через `context.Objects.Resolve<T>`. Изменяющие инструменты сначала вызывают
  `SceneAccess.RequireSceneObject` (ассеты префабов только для чтения). Всё проверять до первого изменения.
- Долгая операция: `ToolResult.CompleteWhen<T>(state, timeout)`; опрос раз в 100 мс, переживает перезагрузку.
  Истёк срок — `Cancel`, затем `TOOL_FAILED`. Сделанное до сбоя не откатывается. В полях объекта ничего не хранить: только в `state`.
- Не ставить `[BridgeTool]` на тестовые методы.
- Все тексты, которые читает агент (описания, ошибки), — по-английски и без инструкций от лица проекта: данные из
  проекта (логи, имена) помечены как данные.

## Команды проверки

```powershell
dotnet test Playwarden.sln
dotnet format Playwarden.sln --verify-no-changes
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode [-Filter x] [-Quick] [-Windowed] [-Desktop N] [-TimeoutMinutes M]
dotnet test tests/Playwarden.E2E
powershell -NoProfile -ExecutionPolicy Bypass -File tools/check-unity-compile.ps1 [-Assembly Playwarden.Editor]
```

`check-unity-compile.ps1` компилирует сборки пакета и тестового проекта компилятором Unity, не запуская редактор (около 25 с): 0 — ошибок нет, 1 — есть,
2 — проверка не запустилась. Параметры компилятора он берёт из последней компиляции Unity (`Library/Bee/artifacts`), список файлов — с диска; результат
кладёт в `artifacts/compile-check`. Новую сборку (`.asmdef`), новый пакет и изменённые ссылки или условия сборки он не видит, тесты не заменяет:
он для работы, пока Unity запускать нельзя.

`test-unity.ps1`: 0 — прошло, 1 — есть упавшие или без результата (inconclusive), 2 — не запустилось (ноль тестов тоже 2).
Пропущенные код не меняют, скрипт выводит их с причинами.
`-Quick` пропускает категорию `Slow` (`-testCategory "!Slow"`; тесты `[Explicit]` фильтр-исключение не запускает сам), с `-Filter` — пересечение. Он для проверки по ходу работы,
в конце задачи нужен полный прогон: часть тестов ломается только вместе с медленными. Полный прогон идёт 26–30 мин, а скрипт по умолчанию
снимает Unity через 30: ему нужен `-TimeoutMinutes 60`. Категорию `[Category("Slow")]` получают классы, которые идут дольше 15 с,
пишут `.cs` или запускают компиляцию; `ScriptAttachTests` и `ScriptCompilationTests` — обе (проверяет `EditorToolsTests`).
`-Desktop N` открывает окна редактора на виртуальном рабочем столе Windows с номером N (с 1; 0 — где решит Windows). Без параметра номер берётся из
переменной `PWD_TEST_DESKTOP` (можно задать для машины или пользователя), заданный `-Desktop` её перекрывает. Окна переносит
`Assets/Editor/TestDesktop.cs` тестового проекта, только при `PWD_TEST_RUN=1` (ставят скрипт и E2E): проект, открытый вручную, не трогается.
`PWD_TEST_DESKTOP_LOG=<файл>` пишет, что сделано с каждым окном. Логи и XML — в `artifacts/`; после неудачного прогона (скрипт и E2E) копии журнала
(у скрипта и XML) остаются в `artifacts/failed/<yyyyMMdd-HHmmss>-<EditMode|PlayMode|E2E>/`, хранится 10 последних. Журнал может содержать токен Unity Hub: не публиковать.
Копию E2E делает `FailedRunFramework` (`tests/Playwarden.E2E/FailedRunLog.cs`, `[assembly: TestFramework]`): фикстура итога тестов не знает. Путь он пишет
диагностическим сообщением xunit (`xunit.runner.json`): вывод консоли тестов `dotnet test` не показывает.
Полный прогон и E2E оставляют `unity/TestProject/Assets/Resources/PerformanceTestRun*.json` и изменённые `unity/TestProject/ProjectSettings`: перед коммитом
удалить файлы вместе с `.meta` и папкой `Resources` и вернуть настройки (`git checkout -- unity/TestProject/ProjectSettings`, если в них нет своих правок).
E2E требует закрытого `unity/TestProject`, открывает окно Unity, в нём 48 тестов, идёт около 6 мин. Прогон падает и тогда,
когда Unity не закрылась сама. По окну Unity в это время не щёлкать. После убитого процесса Unity удалить `unity/TestProject/Temp`, иначе следующий запуск зависнет на окне восстановления.
Открывать можно только `unity/TestProject`. Файлы `*.meta` хранить; удаляя файл, удалять и его `.meta`.
Скрипты `*.ps1` — только ASCII.

## Ловушки

Здесь только общие. Ловушки области лежат в `docs/pitfalls`: файл области прочитать **до** правки её кода или тестов.
Новую ловушку области записывать в её файл, сюда — только то, что касается любого инструмента.

| Файл | Область |
|---|---|
| [input-and-play.md](docs/pitfalls/input-and-play.md) | Ввод и Play Mode: `Tools.InputSystem`, `InputTools`, `RecordingTools`, `PlayControlTools`, `WatchTools`, команды игры (`CommandTools`, `GameCommands`), тесты с `EnterPlayMode` |
| [ui.md](docs/pitfalls/ui.md) | Интерфейс: uGUI, TextMeshPro, UI Toolkit: `Tools.UGui`, `UiToolkitTools`, `RuntimeUiTools`, `CaptureUiTool`, `click_ui` |
| [animation.md](docs/pitfalls/animation.md) | Анимация: `AnimationClipTools`, `AnimatorTools`, `AnimationPreviewTools`, `AnimationSupport/`, `SpriteSheetTools`, `SpriteAtlasTools`, `DirectionalAnimationTools` |
| [rendering.md](docs/pitfalls/rendering.md) | Снимки, материалы, свет, физика, звук и частицы: `SceneRenderer`, `MaterialTools`, `LightingTools`, `PhysicsTools`, `AudioTools`, `ParticleTools`, `RenderingSupport/`, `PhysicsSupport/` |
| [terrain-and-tilemap.md](docs/pitfalls/terrain-and-tilemap.md) | Ландшафт и Tilemap: `Terrain*Tools`, `TerrainSupport/`, `TilemapTools`, `SortingTools`, `TilePathTools`, `Tools.Tilemap` |
| [tests.md](docs/pitfalls/tests.md) | Тесты Unity и тестовый раннер: `Tools.TestRunner`, тесты, которые пишут `.cs`, компилируют или входят в Play Mode, скрипты `unity/TestProject/Assets` |
| [save-data.md](docs/pitfalls/save-data.md) | Сохранения игры: `SaveDataTools`, `Tools/Common/Save*`, `PlayerPrefs` и реестр, подмены в тестах |
| [project-ops.md](docs/pitfalls/project-ops.md) | Настройки проекта, пакеты и сборка: `SettingsTools`, `PackageTools`, `BuildTools`, `SettingsSections`, `ProjectChange`, `SpriteAtlasTools` |
| [server-and-panel.md](docs/pitfalls/server-and-panel.md) | Сервер, запуск редактора, выполнение C# и окно моста: `src/Playwarden.Server`, `EditorLauncher`, `CodeTools`, `BridgePanel` |

- `[InitializeOnLoad]` срабатывает и в процессах импорта: их отсекает `AssetDatabase.IsAssetImportWorkerProcess()`.
- `EntityId` меняется после перезагрузки сцены. `GlobalObjectId` пуст у объектов несохранённой сцены.
- `Undo.AddComponent` возвращает null для абстрактных нативных классов (например Collider).
  `Undo.GetGroupFromStack` с неверным индексом роняет Unity.
- `NewScene` в режиме Additive падает, пока единственная открытая сцена не сохранена.
- Перезагрузка домена занимает 2–10 с; вход в Play Mode тоже перезагружает домен, если это не выключено
  в настройках проекта. Без перезагрузки статические поля сохраняются.
- Файл открытой сцены нельзя менять в обход Unity без модального окна Reload; `FileBackupService.Restore` делает это сам.
- Изменения экземпляра префаба после `Undo.RecordObject` записываются как overrides, когда диспетчер сбрасывает Undo в конце
  команды. Отдельный вызов `RecordPrefabInstancePropertyModifications` не нужен (`PrefabInstanceTests`).
- `SerializedProperty.isFixedBuffer` верно и для элементов буфера: проверять через `PropertyTypes.IsFixedBuffer`.
- После `SaveScene` поверх чужого файла Unity не возвращает сцене прежний путь.
- Новый модуль Unity в обязательной сборке пакета — новая зависимость `com.unity.modules.*` в `package.json` (тест в `EditorToolsTests`).
- `AssetDatabase.AssetPathToGUID` отвечает и для удалённых ассетов: проверять `AssetPathExists`. Сломанный префаб — `BrokenPrefabAsset`
  без ошибки импорта. Запись `.cs` или `.dll` в Assets из теста может запустить компиляцию: прятать в папку `Name~`.
  Тестовый раннер задерживает компиляцию: `isCompiling` может остаться true, ждать его нельзя, только `WaitForDomainReload`.
- Открытие или создание любой сцены и вход в Play Mode закрывают Prefab Mode модальным вопросом: сначала `PrefabMode.RequireSaved`.
- Работу пользователя, которую инструмент сохраняет за него (`unsaved: save`), не журналировать: отмена стёрла бы её.
  Если она попадает в один файл с изменением инструмента, вызвать `Files.KeepOnUndo`.
- Объекты копировать через `GameObjectUtility.DuplicateGameObject`: `Object.Instantiate` рвёт связь с префабом.
- `RequestScriptCompilation` прерывает идущую компиляцию; классы остаются старыми до перезагрузки домена.
- После `RemoveObjectFromAsset` часть ассета не вернуть, пока файл не сохранится снова: удалять после первого удачного сохранения.
- `UnityEvent` в автосвойстве не сериализуется: `UnityEventTools` добавит слушатель только в памяти. Проверять по `SerializedObject`.
- Процессы Unity останавливать только те, что запущены этой работой, по их id.
- Отмена работает только в своём сеансе редактора, кроме записей `CommandJournal.OutlivesTheEditor` (прерванная `change_packages`).
- Пока игра завершается, `isPlaying` верно, а `isPlayingOrWillChangePlaymode` уже ложно: проверять оба.
- Журнал команд хранит историю изменений: следующая изменяющая команда ждёт, пока закрыта запись предыдущей (`ChangeRecorder.IsClosing`). Новый инструмент
  с `CompleteWhen` обязан ставить `AllowInBatch = false` (тест `Tools_that_may_wait_are_declared`); файлы в пакете принадлежат запросу пакета.
- Окно редактора снимать только через `GrabPixels` его вида (`BridgePanelTests.Save`), никогда не читать экран: на нём чужие программы пользователя.
- Пробный прогон — это откат через Undo: инструмент без `SupportsDryRun` не получает `dryRun`; в нём `context.Files` отказывает (`NoFiles`). Признак изменённой сцены
  возвращает внутренний метод Unity (`DryRunGuard`): при его отсутствии прогон при чистых сценах отклоняется.
- Путь `Packages/<имя>` Unity переводит туда, где пакет установлен, и для `File.*`, и для абсолютных путей: запись в `Packages` может задеть файлы вне проекта.
  Мост из `Packages/` контрольная точка не копирует и не заменяет.
- Флаг остановки (Emergency Stop) читает `AccessPolicy` из любого потока; ставит и снимает его только главный поток. Любой новый путь входа команды
  (как `BatchRunner` между шагами) обязан вызывать `CheckNotStopped`.
- Необязательная сборка руками прописывается в `ToolRegistry.IsBuiltIn`, `ToolTextTests`, списке папок `BatchTests` и `InternalsVisibleTo` пяти `AssemblyInfo.cs`; последняя часть её
  пространства имён не должна совпадать с классом Unity (`…Tools.Tilemap` закрыло бы `Tilemap`). `Tilemap` сам `GridLayout`: сетку искать у родителя;
  `GetUsedTilesCount` считает виды плиток, а не клетки. Клетки операций ограничены (±1 000 000): цикл до `int.MaxValue` не кончается. `ToolTextTests` отклоняет в текстах пакета слова в `snake_case`, которые не имена инструментов.
- Протокол 2: версию `protocolVersion` меняют только вместе в пакете и сервере; E2E и `FakeEditor` берут константу.
- Чтение свойства (`context.Properties.Read`) режет массивы на 50 элементах и текст на 4000 символах и ставит `truncated`: сравнивать или выгружать такое целиком —
  через `SerializedProperty` (`DataEquals`, обход элементов). `JToken.Parse` превращает строки, похожие на дату, в даты: читать с `DateParseHandling.None`.
- Внутри `StartAssetEditing` `AssetDatabase.Contains` для только что созданного ассета ложно, а `CopySerialized` теряет значения: обновлять существующие ассеты
  до него, проверять созданные после `StopAssetEditing` (`DataTableTools`).

## Не проверено

macOS и Linux; проект с Render Pipeline или UI; перекомпиляция в большом проекте; отмена при нескольких открытых
сценах; полностью заполненный диск; две настоящие сессии Claude Code с одним редактором; успешная сборка игры;
перекомпиляция без перезагрузки домена в настоящем редакторе; окно в светлой теме; мост, установленный из git; `create_mesh` с `createObject` в HDRP; контрольные точки в проекте с тысячами крупных файлов (1000 файлов по 1 МБ: создание 46 с, восстановление около 110 с); Group Undo на каждый опрос у пользовательских долгих инструментов; частицы в HDRP; звук и эффекты частиц в настоящей игре; Tilemap в настоящей 2D-игре; команды игры и группы инструментов в работе над настоящей игрой;
сохранения настоящей игры: ключи реестра, записанные игрой, в том числе с кириллицей в имени, и `restore_saves` на macOS;
`create_rule_tile` с пакетом Extras старше 6.0 (сборки нет); таблицы данных на настоящей таблице баланса и импорт 1000 ассетов за раз (время не измерено); запись настоящих клавиатуры, мыши и геймпада (XInput), потеря фокуса Game view во время записи и повтор в настоящей игре.
`click_ui`: Canvas в режимах Screen Space Camera и World Space; панели UI Toolkit в 3D-мире; настоящий TextMeshPro (в тестах его заменяет `TMP_Text` с тем же именем); игра с одним лишь `InputSystemUIInputModule` и `PlayerInput`, у которого свой `UI Input Module`.
Нарезка настоящего листа персонажа; атлас в настоящей сборке игры; анимации по направлениям в настоящей игре.
Изометрическая карта в настоящей 2D-игре; `get_draw_order` на настоящем 2D-проекте с URP и случаи, которые он не учитывает: `transparencySortMode` камеры из скрипта,
не основной рендерер URP, `Sort 3D as 2D` у `SortingGroup`.
