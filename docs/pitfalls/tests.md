# Ловушки: Тесты Unity и тестовый раннер

Читать до правки: `Tools.TestRunner`, тесты, которые пишут `.cs`, компилируют или входят в Play Mode, скрипты `unity/TestProject/Assets`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- `ScriptAttachTests` без `ScriptCompilationTests` в одном фильтре может сорвать прогон: оставленная компиляция перезагружает домен.
- Отложенная перезагрузка скриптов (после тестов, создававших `.cs`) срабатывает при входе в Play Mode и срывает весь прогон. Тест Play Mode, который
  идёт после `ScriptCompilationTests`, сначала перезагружает домен сам в `[UnitySetUp]`: `UiPlayModeTests`.
- Скрипт редактора в `unity/TestProject/Assets` обязан иметь свою asmdef: в `Assembly-CSharp-Editor` отложенная компиляция после тестов с `.cs` перезагружает домен при входе в Play Mode и срывает прогон.
- `EnterPlayMode` тестового фреймворка снимает блокировку перезагрузки скриптов, которую держит раннер, и без перезагрузки домена её никто не возвращает: скрипт,
  импортированный позже (`ScriptAttachTests`), перезагружал домен посреди прогона (`Unexpected assembly reload`). Её возвращает `ReloadLockKeeper`, только пока идёт прогон; проверяет `ReloadLockTests`.
- Тестовый раннер (`Tools.TestRunner`): на отмену и на обрыв он не отвечает, после перезагрузки домена забывает слушателей. Конец прогона узнают по
  внутреннему `TestRunnerApi.IsRunActive`, а не по `RunFinished`: сцены возвращаются позже. Если домен перезагрузился посреди теста в игре, раннер бросает свою сцену
  `Assets/InitTestScene*` и `runInBackground`: их возвращает `TestRunTracker`. Прогон откатывает всё с текущей группы Undo, поэтому `Start` открывает новую.
- Зависший прогон пользователя узнаёт `EditorTestRunner.WaitsForGame` по внутренностям test-framework (отражение): переименуют — прогон снова считается идущим.
- Внутри прогона тестов второй не запустить: `TestRunToolsTests` играет раннер сам (`FakeRunner`), настоящий проверяют `TestRunTests` (E2E).
- Раннер Unity вечно ждёт первый тест, если игру остановили до него: через 5 с такой прогон снимает `TestRunTracker.StopStuckRunner`. `ProjectSettings.asset`, записанный во время прогона
  Play Mode, хранит чужой `runInBackground: 1`, и E2E после этого падает: вернуть файл из HEAD.
- Фильтр раннера только по сборке или категории запускает и тесты `[Explicit]`: `EditorTestRunner.CreateFilter` добавляет имя с `!`. `Client.SearchAll` не отдаёт `com.unity.nuget.*`: их находит
  `Client.Search(имя)`.
- Движок шрифтов (`FontEngine`) держит открытым файл последнего загруженного шрифта, и `AssetDatabase.DeleteAsset` его папки молча отвечает false: сначала `FontEngine.UnloadAllFontFaces()`,
  ответ проверять (`TmpTestResources.Delete`). Оставшаяся `Assets/TextMesh Pro` пропускала тесты `TmpResourcesTests`.
- С `-Windowed` в тест попадает настоящая мышь, а ввод с паузы доходит до игры после неё: такие тесты `InputRecorderTests` пропускаются.
