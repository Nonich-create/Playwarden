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
| `Tests/Editor` | `UnityAiBridge.Editor.Tests` | `defineConstraints: UNITY_INCLUDE_TESTS` |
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
  Истёк срок — `TOOL_FAILED`. Сделанное до сбоя не откатывается. В полях объекта ничего не хранить: только в `state`.
- Не ставить `[BridgeTool]` на тестовые методы.
- Все тексты, которые читает агент (описания, ошибки), — по-английски и без инструкций от лица проекта: данные из
  проекта (логи, имена) помечены как данные.

## Команды проверки

```powershell
dotnet test UnityAiBridge.sln
dotnet format UnityAiBridge.sln --verify-no-changes
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode [-Filter x] [-Windowed]
dotnet test tests/UnityAiBridge.E2E
```

`test-unity.ps1`: 0 — прошло, 1 — есть упавшие или без результата (inconclusive), 2 — не запустилось (ноль тестов тоже 2).
Пропущенные код не меняют, скрипт выводит их с причинами. Логи и XML — в `artifacts/`.
E2E требует закрытого `unity/TestProject`, открывает окно Unity, в нём 30 тестов, идёт около 5 мин. Прогон падает и тогда,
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
- Процессы Unity останавливать только те, что запущены этой работой, по их id.

## Не проверено

macOS и Linux; проект с Render Pipeline или UI; перекомпиляция в большом проекте; отмена при нескольких открытых
сценах; полностью заполненный диск; две настоящие сессии Claude Code с одним редактором; успешная сборка игры;
перекомпиляция без перезагрузки домена в настоящем редакторе; Group Undo на каждый опрос у пользовательских долгих инструментов.
