# Журнал изменений

Формат — [Keep a Changelog](https://keepachangelog.com/ru/1.1.0/). Версии пакета и сервера пока совпадают: 0.1.0.

## [Не выпущено]

### Добавлено
- Проверка игры в Play Mode (план `docs/plans/20261217-03-playtest.md`, [docs/playtest.md](docs/playtest.md)): время (`pause_game`, `resume_game`,
  `step_frames`, `set_time_scale`, `wait_game_time`), состояние (`get_runtime_values`, `set_runtime_value`, `wait_until`,
  `get_runtime_errors`), снимки игры с интерфейсом (`get_game_screenshot`, `capture_sequence`), ввод через виртуальные устройства
  Input System (`simulate_input`), интерфейс (`list_interactive_ui`, `click_ui`). Ошибки `INPUT_BACKEND_UNSUPPORTED` и `UI_BLOCKED`.
  Старый `UnityEngine.Input` не поддерживается; проверка на настоящей Match3Game не сделана.

### Изменено
- Долгая операция, у которой истёк срок, получает `Cancel`: раньше она продолжалась и мешала следующему вызову.
- `package.json` объявляет модули Unity, которые нужны пакету (`screencapture`, `uielements` и другие).

### Исправлено
- `get_scene_screenshot`: вид Scene был пустым, если окно Scene переключили в 2D, а его вкладка скрыта.
- `get_scene_screenshot`: вид Game показывал старый текст интерфейса сразу после изменения.
- `get_scene_screenshot`: вид Game оставлял в консоли предупреждение `Releasing render texture...`.
- `get_operation` и `cancel_operation` больше не говорят, что команда не выполнялась, если редактор не удалось спросить.

## [0.1.0]

Первая версия: ядро и MVP (план `docs/plans/20261217-01-core-mvp.md`).

### Добавлено
- Протокол обмена между сервером и редактором: кадр из 4 байт длины и JSON, 13 типов сообщений, версия протокола 1.
- Пакет Unity `com.unityaibridge`: слушатель на loopback с токеном, файл экземпляра, очередь главного потока,
  журнал команд, переживающий перезагрузку домена, группы Undo, копии файлов, уровни доступа и страница
  Preferences > AI Bridge.
- Отмена команд вместе с файлами. Файл, который после команды изменил кто-то другой, заменяется только с разрешения,
  его версия сохраняется.
- SDK: `[BridgeTool]`, `[ToolParam]`, `ToolContext`, `ToolResult`, `ToolException`, `ToolServices`,
  `IResumableCompletion`. Образец `Samples~/CustomTool` (`generate_forest`).
- MCP-сервер на .NET 10: поиск редакторов, переподключение, судьба команд после разрыва, список инструментов из
  манифеста редактора и с диска, изображения, обрезка длинных ответов.
- Инструменты сервера: `get_editor_status`, `select_unity_instance`, `get_operation`, `cancel_operation`.
- Инструменты сцены: `get_project_info`, `get_scene_hierarchy`, `get_game_object`, `find_game_objects`,
  `create_game_object`, `delete_game_object`, `set_transform`, `save_scene`.
- Инструменты компонентов: `get_components`, `add_component`, `remove_component`, `get_component_properties`,
  `set_component_property`.
- Инструменты редактора: `get_console_logs`, `clear_console`, `get_compilation_status`, `recompile`,
  `enter_play_mode`, `exit_play_mode`, `get_scene_screenshot`, `undo_operation`.
- Тесты: сервер (`dotnet test UnityAiBridge.sln`), Unity EditMode (`tools/test-unity.ps1`), сквозные
  (`tests/UnityAiBridge.E2E`, 30 тестов), в том числе 14 шагов сценария MVP и два клиента MCP с одним редактором.

### Известные ограничения
См. раздел «Известные ограничения» в README.md.
