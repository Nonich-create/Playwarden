# Ловушки: Ввод и Play Mode

Читать до правки: `Tools.InputSystem`, `InputTools`, `RecordingTools`, `PlayControlTools`, `WatchTools`, `CommandTools`, `GameCommands`, тесты с `EnterPlayMode`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- Тест Play Mode: `yield return new EnterPlayMode(false)` принимается, только если он в методе самого теста, не во вложенном
  `IEnumerator`. Домен при этом не перезагружается (`EditorSettings.enterPlayModeOptions`, возвращается в `[UnityTearDown]`).
  Кадр в игре считают по `Time.frameCount` в `EditorApplication.update`, а не по опросу раз в 100 мс: `StepDriver`, `FrameWatcher`.
  Поля игры каждый кадр читает `WatchedSource` (`simulate_input`, `watch_values`); собранное ими лежит в статических полях по `requestId`, в `state` — только id:
  перезагрузка домена теряет запись, и `TryComplete` отвечает `TOOL_FAILED`. Это исключение из правила долгих операций: строки снимают каждые 20 мс.
- Пространство имён сборки ввода — `Playwarden.Tools.InputBackend`: `…InputSystem` закрыло бы класс `InputSystem`.
- Ввод в игре: между нажатием и отпусканием нужен кадр; следующее событие ставить, когда обработано прежнее (`InputSystem.onEvent`).
  Из кода редактора `isPressed` читает не игровой буфер: в тестах ввод читает `InputProbe` в `Update`.
- В batchmode нет ни одного настоящего устройства ввода. Размер экрана игры в коде редактора — `Handles.GetMainGameViewSize()`.
- Ошибка в консоли ставит игру на паузу, если в Console включён Error Pause (настройка пользователя): тест не должен от неё зависеть.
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
- `EnterPlayMode` в тесте открывает окно Game даже в batchmode, и оно остаётся: такой тест закрывает его сам (`AudioStateToolsTests`, `GameWindows`).
- Команды игры (`GameCommands`): сборку игры узнают по `CompilationPipeline.GetAssemblies(PlayerWithoutTestAssemblies)`; `Playwarden.TestComponents` в нём нет (у неё
  ограничение тестов) и добавлена по имени. `TypeCache` видит и редакторские сборки: им — `unsupported`. Результат команды читать внутри того же `try`: ленивая
  последовательность выполняет код игры только при чтении. Умолчание параметра `Nullable<enum>` отражение отдаёт числом (`CommandTools.DefaultOf`).
  Настоящую сборку игрока в тестах играет `unity/TestProject/Assets/Game`. Историю команды помечает `HistoryTools.MayHaveChangedMore` по имени инструмента.
  Инструменты лежат в `Editor/BuiltinTools`, а не в `Tools`: им нужны внутренние `MemberAccessor` и `MemberJson`.
