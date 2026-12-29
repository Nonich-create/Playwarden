# Ловушки: Сервер, запуск редактора, выполнение C# и окно моста

Читать до правки: `src/Playwarden.Server`, `EditorLauncher`, `CodeTools`, `BridgePanel`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- Запуск редактора (`Server/Editor/EditorLauncher`): сервер открывает Unity только по версии из `ProjectVersion.txt` (она становится именем папки: `UnityInstalls.IsVersion`) и только проект
  с мостом в манифесте; процесс не завершает никогда, а его `-logFile` отдельный: из журнала наружу выходят лишь строки `error CS` (`EditorLog.ReadCompileErrors`), остальное — токен Unity
  Hub и лицензия. Тесты не запускают Unity: процесс играет `FakeStarter`, редактор — `FakeEditor`. `quit_editor` выходит через `EditorApplication.update` после ответа
  (`EditorExit`, срок в `SessionState`), перед выходом проверяет всё снова и отменяется Emergency Stop (`AgentSignals.Stopped`). Выход редактора в тестах — `EditorExit.Exit`.
- `instanceId` — хэш пути проекта: у перезапущенного редактора он тот же, различает их `pid`. `EditorConnection.Select` того же id с другим процессом забывает, что прежний закрыт,
  иначе ожидание сразу получает старый отказ.
- `execute_csharp`: уровень `CodeExecution` включает только пользователь в редакторе, никогда инструмент, пакет или код агента. Части инструмента в редакторе
  (`get_compile_references`, `run_compiled_code`) помечены `[ServerPart]`: в `toolList` их нет, в доступе и журнале они носят имя `execute_csharp`.
  Roslyn есть только в сервере и тянет его exe с 3,6 до 13,8 МБ: не подключать его к пакету.
- Группы инструментов (`GroupTools`, `ToolCatalog.ShowGroups`): скрывает только сервер, редактор о них не знает и доступ не меняется. Имена из `--tool-groups` принимаются до первого
  списка редактора, неизвестные видны потом в `unknownGroups`. Новый инструмент сервера вписывается в `ToolTextTests.ToolsOfTheServer`, иначе тексты пакета не могут его назвать.
- Окно `BridgePanel` перерисовывается по `BridgeActivity.Version` и в скрытой вкладке ничего не делает: не добавлять опрос чаще. Кнопки Undo, Restore и Create
  идут через `BridgeHost.RunForUser` и не зависят от уровней: так задумано, уровни ограничивают агентов.
