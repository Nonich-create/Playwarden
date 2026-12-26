# CLAUDE.md

Unity AI Bridge: MCP-сервер (.NET 10) + пакет Unity + SDK инструментов. Пользовательское описание — в [README.md](README.md),
устройство — в [docs/architecture.md](docs/architecture.md). Документы и общение — по-русски, код, комментарии и тексты логов — по-английски.

## Структура

- `src/UnityAiBridge.Server` — MCP-сервер. Протокол подключён ссылкой на исходники пакета (`<Compile Include>`).
- `tests/UnityAiBridge.Server.Tests` — тесты сервера (`FakeEditor`, `BridgeServerTests.StartAsync`).
- `tests/UnityAiBridge.E2E` — сквозные тесты с настоящим Unity. Не входят в `UnityAiBridge.sln`.
- `unity/com.unityaibridge` — пакет. `unity/TestProject` — проект для тестов, подключает пакет и перечисляет его в `testables`.
- `tools/test-unity.ps1` — запуск тестов Unity. `docs/plans` — планы, `docs/` — документация.

## Границы сборок пакета

Все сборки с `includePlatforms: ["Editor"]`, кроме `Tests/Components` и пустой `Tests/PlayMode`: они для всех платформ.

| Каталог | Сборка | Видит |
|---|---|---|
| `Protocol/` | `UnityAiBridge.Protocol` | ничего от движка; общий код с сервером |
| `Sdk/` | `UnityAiBridge.Sdk` | ничего из пакета (только Newtonsoft и движок); публичный контракт инструментов |
| `Editor/` | `UnityAiBridge.Editor` | Protocol, Sdk; реестр, соединение, главный поток, журнал |
| `Tools/` | `UnityAiBridge.Tools` | только Sdk |
| `Tools.InputSystem/` | `UnityAiBridge.Tools.InputSystem` | Sdk, Tools, Input System; собирается, только если пакет Input System установлен (`UAB_INPUT_SYSTEM`), и сообщает о себе через `InputBackends.Register` |
| `Tools.UGui/` | `UnityAiBridge.Tools.UGui` | Sdk, Tools, uGUI, TextMeshPro и Input System, если он установлен (`UAB_INPUT_SYSTEM`); собирается, только если установлен `com.unity.ugui` (`UAB_UGUI`), и сообщает о себе через `RuntimeUi.Register`; UI Toolkit проверяет сама `Tools` |
| `Tools.TestRunner/` | `UnityAiBridge.Tools.TestRunner` | Sdk, Tools и Unity Test Framework; собирается, только если он установлен (`UAB_TEST_FRAMEWORK`) |
| `Tools.Navigation/` | `UnityAiBridge.Tools.Navigation` | Sdk, Tools и AI Navigation; собирается, только если установлен `com.unity.ai.navigation` (`UAB_AI_NAVIGATION`); в ней только `bake_navmesh` |
| `Tools.Tilemap/` | `UnityAiBridge.Tools.Tilemap` (пространство имён `UnityAiBridge.Tools.RuleTiles`) | Sdk, Tools и 2D Tilemap Extras; собирается, только если установлен `com.unity.2d.tilemap.extras` 6.0.0+ (`UAB_TILEMAP_EXTRAS`); в ней только `create_rule_tile` |
| `Tests/Editor` | `UnityAiBridge.Editor.Tests` | `defineConstraints: UNITY_INCLUDE_TESTS` |
| `Tests/Editor.UGui` | `UnityAiBridge.Tools.UGui.Tests` | тесты `Tools.UGui`; `defineConstraints: UAB_UGUI`; `UiTestBase` и `DispatcherHarness` из `Tests/Editor` |
| `Tests/Editor.Navigation` | `UnityAiBridge.Tools.Navigation.Tests` | тесты `Tools.Navigation`; `defineConstraints: UNITY_INCLUDE_TESTS`, `UAB_AI_NAVIGATION` |
| `Tests/Editor.Tilemap` | `UnityAiBridge.Tools.Tilemap.Tests` | тесты `Tools.Tilemap`; `defineConstraints: UNITY_INCLUDE_TESTS`, `UAB_TILEMAP_EXTRAS` |
| `Tests/Components` | `UnityAiBridge.TestComponents` | тестовые MonoBehaviour: редакторские скрипты Unity не принимает; разрешён `unsafe` |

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
dotnet test UnityAiBridge.sln
dotnet format UnityAiBridge.sln --verify-no-changes
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode [-Filter x] [-Quick] [-Windowed] [-Desktop N]
dotnet test tests/UnityAiBridge.E2E
```

`test-unity.ps1`: 0 — прошло, 1 — есть упавшие или без результата (inconclusive), 2 — не запустилось (ноль тестов тоже 2).
Пропущенные код не меняют, скрипт выводит их с причинами.
`-Quick` пропускает категорию `Slow` (`-testCategory "!Slow"`; тесты `[Explicit]` фильтр-исключение не запускает сам), около 7 мин против 17, с `-Filter` — пересечение. Он для проверки по ходу работы,
в конце задачи нужен полный прогон: часть тестов ломается только вместе с медленными. Категорию `[Category("Slow")]` получают классы, которые идут дольше 15 с,
пишут `.cs` или запускают компиляцию; `ScriptAttachTests` и `ScriptCompilationTests` — обе (проверяет `EditorToolsTests`).
`-Desktop N` открывает окна редактора на виртуальном рабочем столе Windows с номером N (с 1; 0 — где решит Windows). Без параметра номер берётся из
переменной `UAB_TEST_DESKTOP` (можно задать для машины или пользователя), заданный `-Desktop` её перекрывает. Окна переносит
`Assets/Editor/TestDesktop.cs` тестового проекта, только при `UAB_TEST_RUN=1` (ставят скрипт и E2E): проект, открытый вручную, не трогается.
`UAB_TEST_DESKTOP_LOG=<файл>` пишет, что сделано с каждым окном. Логи и XML — в `artifacts/`; после неудачного прогона (скрипт и E2E) копии журнала
(у скрипта и XML) остаются в `artifacts/failed/<yyyyMMdd-HHmmss>-<EditMode|PlayMode|E2E>/`, хранится 10 последних. Журнал может содержать токен Unity Hub: не публиковать.
Копию E2E делает `FailedRunFramework` (`tests/UnityAiBridge.E2E/FailedRunLog.cs`, `[assembly: TestFramework]`): фикстура итога тестов не знает. Путь он пишет
диагностическим сообщением xunit (`xunit.runner.json`): вывод консоли тестов `dotnet test` не показывает.
Полный прогон и E2E оставляют `unity/TestProject/Assets/Resources/PerformanceTestRun*.json` и изменённые `unity/TestProject/ProjectSettings`: перед коммитом
удалить файлы вместе с `.meta` и папкой `Resources` и вернуть настройки (`git checkout -- unity/TestProject/ProjectSettings`, если в них нет своих правок).
E2E требует закрытого `unity/TestProject`, открывает окно Unity, в нём 48 тестов, идёт около 6 мин. Прогон падает и тогда,
когда Unity не закрылась сама. По окну Unity в это время не щёлкать. После убитого процесса Unity удалить `unity/TestProject/Temp`, иначе следующий запуск зависнет на окне восстановления.
Открывать можно только `unity/TestProject`. Файлы `*.meta` хранить; удаляя файл, удалять и его `.meta`.
Скрипты `*.ps1` — только ASCII.

## Ловушки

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
- `SceneView.camera` и `cameraDistance` обновляются, только когда окно рисуется: для скрытой вкладки брать `pivot`, `rotation`,
  `size` и `orthographic`. Интерфейс перед снимком перестраивать через `Canvas.ForceUpdateCanvases()`.
- После `SaveScene` поверх чужого файла Unity не возвращает сцене прежний путь.
- Тест Play Mode: `yield return new EnterPlayMode(false)` принимается, только если он в методе самого теста, не во вложенном
  `IEnumerator`. Домен при этом не перезагружается (`EditorSettings.enterPlayModeOptions`, возвращается в `[UnityTearDown]`).
  Кадр в игре считают по `Time.frameCount` в `EditorApplication.update`, а не по опросу раз в 100 мс: `StepDriver`, `FrameWatcher`.
  Поля игры каждый кадр читает `WatchedSource` (`simulate_input`, `watch_values`); собранное ими лежит в статических полях по `requestId`, в `state` — только id:
  перезагрузка домена теряет запись, и `TryComplete` отвечает `TOOL_FAILED`. Это исключение из правила долгих операций: строки снимают каждые 20 мс.
- Пространство имён сборки ввода — `UnityAiBridge.Tools.InputBackend`: `…InputSystem` закрыло бы класс `InputSystem`.
- Ввод в игре: между нажатием и отпусканием нужен кадр; следующее событие ставить, когда обработано прежнее (`InputSystem.onEvent`).
  Из кода редактора `isPressed` читает не игровой буфер: в тестах ввод читает `InputProbe` в `Update`.
- Текстовые поля uGUI берут символы из событий окна (`EditorGUIUtility.QueueGameViewInputEvent`), не из Input System.
- В batchmode нет ни одного настоящего устройства ввода. Размер экрана игры в коде редактора — `Handles.GetMainGameViewSize()`.
- Ошибка в консоли ставит игру на паузу, если в Console включён Error Pause (настройка пользователя): тест не должен от неё зависеть.
- Клик по интерфейсу (`click_ui`): перекрытие определяют тем же `EventSystem.RaycastAll` и `IPanel.Pick`, что и игрок; вид модуля ввода
  (`InputSystemUIInputModule`) узнают по имени класса, без ссылки на Input System. Панель UI Toolkit может быть крупнее экрана
  (`scaledPixelsPerPoint`): `PanelMap` переводит координаты в пиксели экрана. В тесте `Graphic` нельзя добавить второй раз на объект
  (`DisallowMultipleComponent`), а MonoBehaviour теста должен лежать в файле с тем же именем.
- На паузе и при `Step()` Input System обрабатывает только события редактора: действия (`InputAction`) остаются нажатыми. Отпускание
  на паузе — только через `VirtualDevices.ReleaseAll`.
- Запись ввода (`InputRecorder`, `InputReplay`): `InputEventTrace` по умолчанию кольцевой и молча теряет начало — берётся растущий с пределом. События редакторских
  обновлений не пишутся. Повтор шлёт события сам (`QueueEvent` с подменой id устройства): у `ReplayController` нет скорости. Состояние другого формата (геймпад XInput)
  принимает только виртуальное устройство того же layout (`VirtualDevices.RequireLayout`). `InputSystem.ResetDevice` выполняется сразу и на паузе. Часы `InputState.currentTime`
  и времени событий в каждой игре свои (сбрасываются при входе в Play Mode): запись хранит время от начала (`firstEventAt`), повтор считает от первого события. Сброс устройства
  событием не записывается: его ловит `onDeviceChange` (`resets`), повтор шлёт `DeviceResetEvent` через очередь; сброс из кода редактора (`ResetDevice` в тесте) игра не видит.
  `ResetDevice` из кода редактора берёт положение указателя из редакторского буфера, а события шли в игровой, и мышь уезжает в (0,0): `VirtualDevices.ResetAll` возвращает его из последнего события.
  В тестах подменяют `InputTakeover.IsReal`, `InputRecorder.IsRecorded` и `IsFocused`, а записи пишут во временный корень (`InputRecordings.RootOverride`).
  Перезагрузку скриптов в игре тест не вызывает (она срывает прогон): её играют `InputRecorder.StopForReload` и `InputScenario.Abandon`.
- Input System передаёт игре только изменения: без `VirtualDevices.ShowMouse` клик в прежнюю точку после движения настоящей мыши уходит под неё.
- `Screen.height` вне кадра игры — высота рисуемого окна. Размер экрана игры брать из `ScreenPoints.Size`.
- Клик между uGUI и панелями UI Toolkit делит EventSystem по порядку (`UiPanels`, `UGuiRuntimeInspector`); без него — сами панели.
- Новый модуль Unity в обязательной сборке пакета — новая зависимость `com.unity.modules.*` в `package.json` (тест в `EditorToolsTests`).
- `AssetDatabase.AssetPathToGUID` отвечает и для удалённых ассетов: проверять `AssetPathExists`. Сломанный префаб — `BrokenPrefabAsset`
  без ошибки импорта. Запись `.cs` или `.dll` в Assets из теста может запустить компиляцию: прятать в папку `Name~`.
  Тестовый раннер задерживает компиляцию: `isCompiling` может остаться true, ждать его нельзя, только `WaitForDomainReload`.
- Открытие или создание любой сцены и вход в Play Mode закрывают Prefab Mode модальным вопросом: сначала `PrefabMode.RequireSaved`.
- Работу пользователя, которую инструмент сохраняет за него (`unsaved: save`), не журналировать: отмена стёрла бы её.
  Если она попадает в один файл с изменением инструмента, вызвать `Files.KeepOnUndo`.
- Объекты копировать через `GameObjectUtility.DuplicateGameObject`: `Object.Instantiate` рвёт связь с префабом.
- `EditorUtility.CollectDependencies` не возвращает `LightingDataAsset`.
- `RequestScriptCompilation` прерывает идущую компиляцию; классы остаются старыми до перезагрузки домена.
- `ScriptAttachTests` без `ScriptCompilationTests` в одном фильтре может сорвать прогон: оставленная компиляция перезагружает домен.
- Анимация: дорожки со ссылками (`m_Sprite`) `AnimationMode` применяет, только если у корня есть `Animator`. Клип внутри FBX только для чтения.
  Если сохранение отклонено (`OnWillSaveAssets`), файл не меняется и восстановление из копии не перечитывает ассет: после отказа забывать правки в памяти
  (`ControllerApplier.Forget`). Значения форматировать через `InvariantCulture`. Подробнее: [docs/animation.md](docs/animation.md).
- Анимация: кривая одной оси `position`, `rotation`, `scale` обнуляет остальные (у `scale` — 1): писать все три. `m_LocalPosition.x|y` под типом
  `RectTransform` Unity не проигрывает: писать под `Transform`. `clip.length` учитывает и события.
- После `RemoveObjectFromAsset` часть ассета не вернуть, пока файл не сохранится снова: удалять после первого удачного сохранения.
- `SkinnedMeshRenderer` в одном кадре рисует одну позу на все `Camera.Render`, если не включить `forceMatrixRecalculationPerRender`; его `bounds`
  после смены позы старые (`SceneRenderer.PosedBoundsOf`).
- UI Toolkit без `EventSystem` не берёт ввод, пока `Application.isFocused` ложно (зависит от порядка тестов): это снимает `InputTakeover`.
- `TMP_Settings.instance` без ресурсов TextMeshPro открывает окно импорта, и его спрашивает любой новый текст: сначала `TmpResources.Require()`.
  Тестам ресурсы даёт `TmpTestResources.Import()` и удаляет после последнего теста: в `Assets/TextMesh Pro` репозитория их быть не должно.
- Части нового элемента uGUI создавать через `UiControls.NewObject`: `ObjectFactory` и `TMP_DefaultControls` создают их в активной сцене
  и пишут в Undo, даже когда элемент идёт в префаб.
- Отложенная перезагрузка скриптов (после тестов, создававших `.cs`) срабатывает при входе в Play Mode и срывает весь прогон. Тест Play Mode, который
  идёт после `ScriptCompilationTests`, сначала перезагружает домен сам в `[UnitySetUp]`: `UiPlayModeTests`.
- Скрипт редактора в `unity/TestProject/Assets` обязан иметь свою asmdef: в `Assembly-CSharp-Editor` отложенная компиляция после тестов с `.cs` перезагружает домен при входе в Play Mode и срывает прогон.
- `EnterPlayMode` тестового фреймворка снимает блокировку перезагрузки скриптов, которую держит раннер, и без перезагрузки домена её никто не возвращает: скрипт,
  импортированный позже (`ScriptAttachTests`), перезагружал домен посреди прогона (`Unexpected assembly reload`). Её возвращает `ReloadLockKeeper`, только пока идёт прогон; проверяет `ReloadLockTests`.
- `PanelSettings` в редакторе сам пишет тему `Assets/UI Toolkit/UnityThemes/UnityDefaultRuntimeTheme.tss`, когда в проекте нет ни одной: файлы, которые
  инструмент так создаёт, он сообщает журналу заранее (`PanelSettingsFactory`); тесты убирают `Assets/UI Toolkit` до и после себя.
- Импортёр UXML и USS пишет ошибку в консоль при каждом импорте, а импорт USS заново импортирует UXML, который на него ссылается: ошибок бывает
  больше одной, поэтому тесты битого документа берут `LogAssert.ignoreFailingMessages`, а не `Expect`. Неизвестный элемент и неизвестный
  атрибут UXML импорт не замечает (Unity показывает метку «Unknown type» и ругается, когда строит экран): их ищет `UxmlScan`.
- Снимок и проверка интерфейса работают с копией: `UGuiCopy` собирает холст заново в сцене предпросмотра (клон запустил бы скрипты игры), поэтому
  новый вид компонента виден в копии, только если он из uGUI или TextMeshPro. Панель UI Toolkit Unity рисует после команды: `UiToolkitShot`
  ждёт её и удаляет временные объекты при любом исходе, в том числе перед перезагрузкой домена.
- `PanelSettings.colorClearValue` в линейном цветовом пространстве — линейное значение. Проект тестов работает в Gamma, поэтому цвета снимков
  проверять и в Linear: временно `m_ActiveColorSpace: 1` в `ProjectSettings.asset`, затем вернуть файл.
- UI Builder с несохранённым документом при импорте его UXML или USS открывает модальное окно, а при удалении открытого UXML — и без изменений.
  Инструмент, который пишет, переносит или удаляет такие файлы, сначала вызывает `OpenUiDocuments.RequireSaved` или `RequireClosed`.
- Для выключенных элементов Unity не считает раскладку: их `RectTransform` под `LayoutGroup` хранит старое место (`outdated` в `get_ui_layout`).
- `UnityEvent` в автосвойстве не сериализуется: `UnityEventTools` добавит слушатель только в памяти. Проверять по `SerializedObject`.
- Процессы Unity останавливать только те, что запущены этой работой, по их id.
- Материалы: ключевые слова и смешивание выводит из свойств `ShaderGUI.ValidateMaterial` (`SurfaceMapper.Validate`), руками их не ставить: сбросит. Эмиссию он выключает, пока
  `globalIlluminationFlags` говорит `EmissiveIsBlack`. HDR-свойство (`_EmissionColor`) Unity в Linear не переводит: переводит `SurfaceMapper`.
- URP при импорте `.mat` дописывает в него объект с версией и оставляет несохранённым: после создания и правки материала сохранить файл ещё раз и
  проверить `UnsavedAssets` (`MaterialTools.Save`), иначе отмена сочтёт это чужой правкой.
- URP рисует материал, вариант шейдера которого компилируется в этом же снимке, другим вариантом (без эмиссии): `SceneRenderer.Capture` рисует в URP и HDRP дважды.
- Подходит ли шейдер конвейеру, решает `PipelineInfo`: `isSupported` и число подшейдеров обманывают, потому что у шейдеров URP в конце есть запасной, который рисует пурпурным.
- Пакет не зависит от URP, в проекте тестов он есть, но конвейер по умолчанию Built-in. URP сам создаёт `Assets/UniversalRenderPipelineGlobalSettings.asset`, `Assets/DefaultVolumeProfile.asset` и
  запись в `GraphicsSettings.asset` после каждой перезагрузки домена: они лежат в репозитории, не удалять. Тест включает URP через `TestPipeline.Use` и возвращает всё в `Dispose`
  (URP меняет и `QualitySettings.antiAliasing`, и `lightsUseColorTemperature`).
- Физику в редакторе двигать только в копии (`PhysicsSandbox`): сцена предпросмотра имеет свою `PhysicsScene`, скриптов в копии нет. `Physics.Simulate` в самой сцене ломает соединения
  и портит состояние тел. `Physics.ContactEvent` общий для всех сцен и сообщает только о коллайдерах с `providesContacts`; о триггерах не сообщает. Из-за порядка тел тесная куча
  в копии может лечь чуть иначе, чем в сцене: сверять на телах, которые не касаются друг друга.
- `SkinnedMeshRenderer.BakeMesh(mesh, true)` даёт точки без масштаба объекта (как у `MeshFilter`), с `false` — с ним (`PhysicsToolsTests`).
- Unity запекает свет всех открытых сцен вместе, кладёт данные у активной и меняет каждую сцену: `bake_lighting` берёт только одну. Сцену в конце ищет по пути
  и сохраняет вместе с правками, сделанными во время запекания (`KeepOnUndo`). Без вести от Unity результат — только данные, записанные после начала.
- Ландшафт: мазок кисти до отпускания кнопки живёт на видеокарте, и `GetHeights` / `GetAlphamaps` его не видят, а `SetAlphamaps` поверх теряет. Перед снимком и сверкой —
  `TerrainTarget.Sync` (её вызывают `TerrainAccess.Find` и `RequireSame`). Тест с мазком заканчивать `PaintContext.ApplyDelayedActions()`, иначе следующее сохранение ищет удалённый `Terrain`.
- Ландшафт: наибольшая густота травы в клетке — `maxDetailScatterPerRes` (255 или 16, по `detailScatterMode`), не константа: с 16 в режиме Coverage Unity не рисует ни травинки.
- Ландшафт: `TerrainData` и `.terrainlayer` бывают общими у нескольких ландшафтов. Файл слоя не менять, а создавать новый (`TerrainLayerPlans`); меняя данные, вызывать
  `TerrainTarget.WarnOfOthers`. Деревья и траву `SyncHeightmap` сам ставит на новую землю. Пример в `docs/terrain.md` выполняет `TerrainExampleTests`.
- Тестовый раннер (`Tools.TestRunner`): на отмену и на обрыв он не отвечает, после перезагрузки домена забывает слушателей. Конец прогона узнают по
  внутреннему `TestRunnerApi.IsRunActive`, а не по `RunFinished`: сцены возвращаются позже. Если домен перезагрузился посреди теста в игре, раннер бросает свою сцену
  `Assets/InitTestScene*` и `runInBackground`: их возвращает `TestRunTracker`. Прогон откатывает всё с текущей группы Undo, поэтому `Start` открывает новую.
- Зависший прогон пользователя узнаёт `EditorTestRunner.WaitsForGame` по внутренностям test-framework (отражение): переименуют — прогон снова считается идущим.
- Отмена работает только в своём сеансе редактора, кроме записей `CommandJournal.OutlivesTheEditor` (прерванная `change_packages`).
- Пока игра завершается, `isPlaying` верно, а `isPlayingOrWillChangePlaymode` уже ложно: проверять оба.
- Внутри прогона тестов второй не запустить: `TestRunToolsTests` играет раннер сам (`FakeRunner`), настоящий проверяют `TestRunTests` (E2E).
- Файлы `ProjectSettings/*.asset` Unity пишет сам только при закрытии, а `AssetDatabase.SaveAssetIfDirty` их не пишет. `SettingsSections.Save` пишет их через копии из
  `InternalEditorUtility.LoadSerializedFileAndForget` (объекты из `LoadAllAssetsAtPath` Unity писать отказывается) и уничтожает копии, иначе в редакторе остаётся второй
  менеджер того же вида. После записи `ClearDirty`: иначе `undo_operation` принимает объекты за несохранённую работу пользователя. Файл, изменённый на диске, редактор перечитывает при `AssetDatabase.Refresh` и
  `ImportAsset`, даже поверх несохранённых правок: перед записью — `SettingsFiles.RequireCurrent`. Без Refresh файл, возвращённый из копии, он не перечитывает: `SettingsMemory.Reload` (вызывает `FileBackupService.Restore`) копирует его в объекты. Раздел Player `SettingsSections.Save` после записи импортирует (`ImportAsset`): иначе при следующей правке PlayerSettings Unity перечитывает
  записанный файл и теряет её (цветовое пространство); файл в этот миг совпадает с памятью, так что импорт ничего не теряет. Файл, возвращённый из копии, `SettingsMemory.Reload` импортирует так же. Другие разделы не импортировать. Тесты настроек сверяют файлы по байтам и возвращают их в `TearDown`;
  перечитывать в тесте `AudioManager` не нужно: Unity пишет в журнал ассерт (`ADTM`), и тест падает.
- Пакеты (`PackageTools`): `Client.AddAndRemove` может обрушить компиляцию, поэтому перед ним копии `manifest.json` и `packages-lock.json` для возврата лежат в `Library/UnityAiBridge/PackageChanges`
  (копии для `undo_operation` — в журнале), и запрос `Request` Unity теряется вместе с доменом. Итог читают по самим файлам (`PackageFiles`), а не по запросу; тишина редактора
  (`PackageEnvironment.Settle`) отделяет «установлено» от «компиляция ещё не началась». Тесты играют Package Manager (`IPackageClient`) и редактор (`EditorView`), файлы пакетов —
  во временном проекте (`PackageFiles.RootOverride`); настоящий — `PackageTests` (E2E, нужна сеть или кэш). Необязательная сборка с работой, которую смена пакетов не должна прерывать (тесты), сообщает о себе
  через `ProjectActivity.Register`. `com.unity.inputsystem` при `activeInputHandler = 0` открывает модальное окно с перезапуском: сначала `set_settings` и перезапуск.
- Сборка (`BuildTools`): `BuildPipeline.BuildPlayer` держит главный поток, поэтому `build_player` идёт через `CompleteWhen`, и сборку запускает опрос диспетчера через обновление после ответа о ходе
  (состояние `Building` объявляет `BuildWatcher` в начале сборки). Итог `BuildReports` пишет в `Library/UnityAiBridge/Builds/<requestId>.json` до сборки (`Running`) и после неё: запись есть — команда
  второй раз не собирает (оборванная читается как `Interrupted`), поэтому тесты с настоящим проектом берут уникальные `requestId`. Выходная папка — только внутри `Builds/` и только своя
  (`BuildPaths`, файл `.unityaibridge-build` со всеми файлами прошлой сборки моста, их размером и временем; `building` — сборка оборвана): сборка WebGL очищает папку, чужие файлы так не потерять. `EditorBuildSettings.scenes` Unity пишет в
  `ProjectSettings/EditorBuildSettings.asset` только при закрытии: `set_build_scenes` пишет файл через `SettingsSections.Save`. Тесты играют систему сборки (`IBuildClient`, `BuildClients.Current`) и
  временный корень (`BuildPaths.RootOverride`); настоящая сборка пустой сцены Windows — `BuildToolsTests` (около 30 с без кэша, 2 с с ним), с ошибкой в самом начале сборки — `BuildTests` (E2E,
  `e2e_fail_next_build`): `IPreprocessBuildWithReport` из сборки тестов Unity не вызывает.
- `BuildProfile.SetActiveBuildProfile` запускает компиляцию, и она срывает тесты после него: в тесте профиль подставляет `FakeBuild.SceneOwner`. При активном профиле со своим списком
  `EditorBuildSettings.scenes` — список профиля, список настроек — `globalScenes`.
- Раннер Unity вечно ждёт первый тест, если игру остановили до него: через 5 с такой прогон снимает `TestRunTracker.StopStuckRunner`. `ProjectSettings.asset`, записанный во время прогона
  Play Mode, хранит чужой `runInBackground: 1`, и E2E после этого падает: вернуть файл из HEAD.
- Фильтр раннера только по сборке или категории запускает и тесты `[Explicit]`: `EditorTestRunner.CreateFilter` добавляет имя с `!`. `Client.SearchAll` не отдаёт `com.unity.nuget.*`: их находит
  `Client.Search(имя)`.
- Смена пакетов и платформы на время ожидания записана в `ProjectChange` (`SessionState`) и занимает проект через `ProjectActivity`. Запись файла поверх другого — `FileSwap`, адреса в текстах —
  `Secrets.Hide`.
- Запуск редактора (`Server/Editor/EditorLauncher`): сервер открывает Unity только по версии из `ProjectVersion.txt` (она становится именем папки: `UnityInstalls.IsVersion`) и только проект
  с мостом в манифесте; процесс не завершает никогда, а его `-logFile` отдельный: из журнала наружу выходят лишь строки `error CS` (`EditorLog.ReadCompileErrors`), остальное — токен Unity
  Hub и лицензия. Тесты не запускают Unity: процесс играет `FakeStarter`, редактор — `FakeEditor`. `quit_editor` выходит через `EditorApplication.update` после ответа
  (`EditorExit`, срок в `SessionState`), перед выходом проверяет всё снова и отменяется Emergency Stop (`AgentSignals.Stopped`). Выход редактора в тестах — `EditorExit.Exit`.
- `instanceId` — хэш пути проекта: у перезапущенного редактора он тот же, различает их `pid`. `EditorConnection.Select` того же id с другим процессом забывает, что прежний закрыт,
  иначе ожидание сразу получает старый отказ.
- Журнал команд хранит историю изменений: следующая изменяющая команда ждёт, пока закрыта запись предыдущей (`ChangeRecorder.IsClosing`). Новый инструмент
  с `CompleteWhen` обязан ставить `AllowInBatch = false` (тест `Tools_that_may_wait_are_declared`); файлы в пакете принадлежат запросу пакета.
- Окно редактора снимать только через `GrabPixels` его вида (`BridgePanelTests.Save`), никогда не читать экран: на нём чужие программы пользователя.
- Пробный прогон — это откат через Undo: инструмент без `SupportsDryRun` не получает `dryRun`; в нём `context.Files` отказывает (`NoFiles`). Признак изменённой сцены
  возвращает внутренний метод Unity (`DryRunGuard`): при его отсутствии прогон при чистых сценах отклоняется.
- Путь `Packages/<имя>` Unity переводит туда, где пакет установлен, и для `File.*`, и для абсолютных путей: запись в `Packages` может задеть файлы вне проекта.
  Мост из `Packages/` контрольная точка не копирует и не заменяет.
- `execute_csharp`: уровень `CodeExecution` включает только пользователь в редакторе, никогда инструмент, пакет или код агента. Части инструмента в редакторе
  (`get_compile_references`, `run_compiled_code`) помечены `[ServerPart]`: в `toolList` их нет, в доступе и журнале они носят имя `execute_csharp`.
  Roslyn есть только в сервере и тянет его exe с 3,6 до 13,8 МБ: не подключать его к пакету.
- Флаг остановки (Emergency Stop) читает `AccessPolicy` из любого потока; ставит и снимает его только главный поток. Любой новый путь входа команды
  (как `BatchRunner` между шагами) обязан вызывать `CheckNotStopped`.
- Окно `BridgePanel` перерисовывается по `BridgeActivity.Version` и в скрытой вкладке ничего не делает: не добавлять опрос чаще. Кнопки Undo, Restore и Create
  идут через `BridgeHost.RunForUser` и не зависят от уровней: так задумано, уровни ограничивают агентов.
- Звук: `AudioSource.GetOutputData` начинает копить выход только после первого запроса (первый раз — нули), поэтому `get_audio_state` читает дважды; каналы берут
  по `AudioSettings.speakerMode`, а не из клипа. В batchmode звук смешивается не всегда: тест сигнала может пропускаться, проверять его с `-Windowed`.
- `EnterPlayMode` в тесте открывает окно Game даже в batchmode, и оно остаётся: такой тест закрывает его сам (`AudioStateToolsTests`, `GameWindows`).
- Частицы: шейдер частиц Built-in в URP не пурпурный в снимке теста (у него нет тега `LightMode`), поэтому пригодность материала решает `PipelineInfo.ParticleObjection`, а не вид картинки.
  `Simulate` — только на копии, и её ссылки на объекты сцены (sub emitters) перенаправлять на копии или обнулять (`ParticleCopy.Redirect`): иначе моделируется и оригинал.
  Масштаб родителей копия берёт одним объектом-заменителем, а свой transform сохраняет: каждый `scalingMode` складывает масштабы по-своему (`ParticleCopy.Build`).
- Tilemap: `SetTile` и `SetTiles` сами в Undo не пишут: сначала `Undo.RegisterCompleteObjectUndo(map, ...)`. В тестах Edit Mode перед `pathCount` вызвать
  `TilemapCollider2D.ProcessTilemapChanges()`, затем `CompositeCollider2D.GenerateGeometry()`. `Rigidbody2D` добавлять до `CompositeCollider2D` и делать статичным.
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
перекомпиляция без перезагрузки домена в настоящем редакторе; окно в светлой теме; мост, установленный из git; `create_mesh` с `createObject` в HDRP; контрольные точки в проекте с тысячами крупных файлов (1000 файлов по 1 МБ: создание 46 с, восстановление около 110 с); Group Undo на каждый опрос у пользовательских долгих инструментов; частицы в HDRP; звук и эффекты частиц в настоящей игре; Tilemap в настоящей 2D-игре;
`create_rule_tile` с пакетом Extras старше 6.0 (сборки нет); таблицы данных на настоящей таблице баланса и импорт 1000 ассетов за раз (время не измерено); запись настоящих клавиатуры, мыши и геймпада (XInput), потеря фокуса Game view во время записи и повтор в настоящей игре.
`click_ui`: Canvas в режимах Screen Space Camera и World Space; панели UI Toolkit в 3D-мире; настоящий TextMeshPro (в тестах его заменяет `TMP_Text` с тем же именем); игра с одним лишь `InputSystemUIInputModule` и `PlayerInput`, у которого свой `UI Input Module`.
