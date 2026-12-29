# Ловушки: Настройки проекта, пакеты и сборка

Читать до правки: `SettingsTools`, `PackageTools`, `BuildTools`, `SettingsSections`, `ProjectChange`, `SpriteAtlasTools`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- Файлы `ProjectSettings/*.asset` Unity пишет сам только при закрытии, а `AssetDatabase.SaveAssetIfDirty` их не пишет. `SettingsSections.Save` пишет их через копии из
  `InternalEditorUtility.LoadSerializedFileAndForget` (объекты из `LoadAllAssetsAtPath` Unity писать отказывается) и уничтожает копии, иначе в редакторе остаётся второй
  менеджер того же вида. После записи `ClearDirty`: иначе `undo_operation` принимает объекты за несохранённую работу пользователя. Файл, изменённый на диске, редактор перечитывает при `AssetDatabase.Refresh` и
  `ImportAsset`, даже поверх несохранённых правок: перед записью — `SettingsFiles.RequireCurrent`. Без Refresh файл, возвращённый из копии, он не перечитывает: `SettingsMemory.Reload` (вызывает `FileBackupService.Restore`) копирует его в объекты. Раздел Player `SettingsSections.Save` после записи импортирует (`ImportAsset`): иначе при следующей правке PlayerSettings Unity перечитывает
  записанный файл и теряет её (цветовое пространство); файл в этот миг совпадает с памятью, так что импорт ничего не теряет. Файл, возвращённый из копии, `SettingsMemory.Reload` импортирует так же. Другие разделы не импортировать. Тесты настроек сверяют файлы по байтам и возвращают их в `TearDown`;
  перечитывать в тесте `AudioManager` не нужно: Unity пишет в журнал ассерт (`ADTM`), и тест падает.
- Пакеты (`PackageTools`): `Client.AddAndRemove` может обрушить компиляцию, поэтому перед ним копии `manifest.json` и `packages-lock.json` для возврата лежат в `Library/Playwarden/PackageChanges`
  (копии для `undo_operation` — в журнале), и запрос `Request` Unity теряется вместе с доменом. Итог читают по самим файлам (`PackageFiles`), а не по запросу; тишина редактора
  (`PackageEnvironment.Settle`) отделяет «установлено» от «компиляция ещё не началась». Тесты играют Package Manager (`IPackageClient`) и редактор (`EditorView`), файлы пакетов —
  во временном проекте (`PackageFiles.RootOverride`); настоящий — `PackageTests` (E2E, нужна сеть или кэш). Необязательная сборка с работой, которую смена пакетов не должна прерывать (тесты), сообщает о себе
  через `ProjectActivity.Register`. `com.unity.inputsystem` при `activeInputHandler = 0` открывает модальное окно с перезапуском: сначала `set_settings` и перезапуск.
- Сборка (`BuildTools`): `BuildPipeline.BuildPlayer` держит главный поток, поэтому `build_player` идёт через `CompleteWhen`, и сборку запускает опрос диспетчера через обновление после ответа о ходе
  (состояние `Building` объявляет `BuildWatcher` в начале сборки). Итог `BuildReports` пишет в `Library/Playwarden/Builds/<requestId>.json` до сборки (`Running`) и после неё: запись есть — команда
  второй раз не собирает (оборванная читается как `Interrupted`), поэтому тесты с настоящим проектом берут уникальные `requestId`. Выходная папка — только внутри `Builds/` и только своя
  (`BuildPaths`, файл `.playwarden-build` со всеми файлами прошлой сборки моста, их размером и временем; `building` — сборка оборвана): сборка WebGL очищает папку, чужие файлы так не потерять. `EditorBuildSettings.scenes` Unity пишет в
  `ProjectSettings/EditorBuildSettings.asset` только при закрытии: `set_build_scenes` пишет файл через `SettingsSections.Save`. Тесты играют систему сборки (`IBuildClient`, `BuildClients.Current`) и
  временный корень (`BuildPaths.RootOverride`); настоящая сборка пустой сцены Windows — `BuildToolsTests` (около 30 с без кэша, 2 с с ним), с ошибкой в самом начале сборки — `BuildTests` (E2E,
  `e2e_fail_next_build`): `IPreprocessBuildWithReport` из сборки тестов Unity не вызывает.
- `BuildProfile.SetActiveBuildProfile` запускает компиляцию, и она срывает тесты после него: в тесте профиль подставляет `FakeBuild.SceneOwner`. При активном профиле со своим списком
  `EditorBuildSettings.scenes` — список профиля, список настроек — `globalScenes`.
- Файлы `.spriteatlasv2` Unity импортирует только в режимах упаковщика V2 (`EditorSettings.spritePackerMode`, `m_SpritePackerMode` 5 или 6); при `Disabled` импортёра, по-видимому, нет, и настройки упаковки
  не сохранить (не проверено). Старые `.spriteatlas` преобразует только переключение режима в окне Project Settings (`SpriteAtlasImporter.MigrateAllSpriteAtlases`), а не запись настройки. В тестовом проекте упаковщик выключен: тест, который меняет режим, возвращает его в `TearDown` (`SpriteAtlasToolsTests`).
- Новый слой сортировки (`addSortingLayers`) обязан получить свой `uniqueID`: вставка в массив копирует прежний, а рендеры ищут слой по нему. События `SortingLayer.onLayerAdded`
  поднимает только окно Tags and Layers, поэтому `Light2D` новый слой сам не получает: ответ предупреждает в `note`.
- Смена пакетов и платформы на время ожидания записана в `ProjectChange` (`SessionState`) и занимает проект через `ProjectActivity`. Запись файла поверх другого — `FileSwap`, адреса в текстах —
  `Secrets.Hide`.
