# Журнал изменений

Формат — [Keep a Changelog](https://keepachangelog.com/ru/1.1.0/). Версии пакета и сервера пока совпадают: 0.1.0.

## [Не выпущено]

### Добавлено (интерфейс)
- Интерфейс (план `docs/plans/20261217-06-ui.md`, [docs/ui.md](docs/ui.md)): uGUI с TextMeshPro (`build_ui`, `set_rect_transform`,
  `add_ui_listener`, `get_ui_layout`, `import_tmp_resources`), UI Toolkit (`write_ui_document`, `create_panel_settings`, `add_ui_document`),
  снимок `capture_ui` и проверка раскладки `validate_ui` в нескольких разрешениях. Ошибки `TMP_RESOURCES_MISSING` и `UXML_INVALID`.
  Сборка `UnityAiBridge.Tools.UGui` появляется, только если установлен `com.unity.ugui`. Не проверено: Render Pipeline, Canvas
  в режимах Screen Space Camera и World Space, настоящий проект с готовым интерфейсом.
- Файлы, открытые в UI Builder с несохранёнными правками, инструменты ассетов и отмена не трогают (`SCENE_DIRTY`, `ASSET_IN_USE`).

### Добавлено (анимация)
- Клипы и Animator (план `docs/plans/20261217-07-animation.md`, [docs/animation.md](docs/animation.md)): `create_animation_clip`,
  `update_animation_clip`, `get_animation_clip`, `apply_animator_controller`, `get_animator_controller`, `set_animator`,
  `validate_animation` (`MISSING_BINDING`, `UNREACHABLE_STATE`, `MISSING_MOTION`, `UNKNOWN_PARAMETER`), `preview_animation` (сетка из 1-9 моментов).
  Ошибка `CLIP_READ_ONLY`. `package.json` объявляет модуль `com.unity.modules.animation`.

### Исправлено
- Инструменты ассетов отказывают до первого изменения, если Unity не сохранила несохранённую работу пользователя в этом ассете.
- `undo_operation` считает более поздним изменением и ассет, изменённый в редакторе без сохранения: раньше эта работа терялась молча.
- `click_ui` и `simulate_input`: клик по UI Toolkit в сцене без `EventSystem` доходит, когда окно игры не в фокусе.

### Добавлено (проверка игры)
- Проверка игры в Play Mode (план `docs/plans/20261217-03-playtest.md`, [docs/playtest.md](docs/playtest.md)): время (`pause_game`, `resume_game`,
  `step_frames`, `set_time_scale`, `wait_game_time`), состояние (`get_runtime_values`, `set_runtime_value`, `wait_until`,
  `get_runtime_errors`), снимки игры с интерфейсом (`get_game_screenshot`, `capture_sequence`), ввод через виртуальные устройства
  Input System (`simulate_input`), интерфейс (`list_interactive_ui`, `click_ui`). Ошибки `INPUT_BACKEND_UNSUPPORTED` и `UI_BLOCKED`.
  Старый `UnityEngine.Input` не поддерживается; проверка на настоящей Match3Game не сделана.

### Добавлено (ассеты, префабы, скрипты)
- Сцены: `list_scenes`, `open_scene`, `create_scene`, `close_scene`, `set_active_scene`; объекты: `duplicate_game_objects`,
  `update_game_objects`, `set_selection`.
- Ассеты: `find_assets`, `get_asset`, `get_asset_dependencies`, `get_asset_references`, `find_unused_assets`, `create_folder`,
  `import_asset`, `create_asset`, `copy_asset`, `move_asset`, `delete_assets`, `set_asset_properties`, `set_import_settings`.
- Префабы: `create_prefab`, `create_prefab_variant`, `instantiate_prefab`, `get_prefab_overrides`, `apply_prefab_overrides`,
  `revert_prefab_overrides`, `unpack_prefab`; ссылка `Assets/E.prefab#/E/Weapon` для объектов внутри префаба.
- Скрипты и типы: `create_script`, `edit_script`, `attach_script`, `find_types`, `get_type_info`; меню: `list_menu_items`, `execute_menu_item`.
- Коды ошибок `SCENE_DIRTY`, `ASSET_IN_USE`, `ASSET_EXISTS`, `PREFAB_IMMUTABLE`.
- SDK: `context.Demand`, `context.Prefabs`, `context.Files.RegisterCopy`, `context.Files.KeepOnUndo`.

### Изменено
- Долгая операция, у которой истёк срок, получает `Cancel`: раньше она продолжалась и мешала следующему вызову.
- `package.json` объявляет модули Unity, которые нужны пакету (`screencapture`, `uielements` и другие).

### Исправлено
- `get_scene_screenshot`: вид Scene был пустым, если окно Scene переключили в 2D, а его вкладка скрыта.
- `get_scene_screenshot`: вид Game показывал старый текст интерфейса сразу после изменения.
- `get_scene_screenshot`: вид Game оставлял в консоли предупреждение `Releasing render texture...`.
- Отмена `save_scene` не теряет работу пользователя, сохранённую вместе с изменениями агента: она остаётся копией (`replacedFiles`).
- `save_scene` отказывает, если файл только для чтения или лежит в пакете, установленном из другого места.
- `enter_play_mode` отказывает, если в Prefab Mode есть несохранённые изменения: Unity спросила бы о них в модальном окне.
- Сбой долгой операции не советует отмену, если файл скопирован, но не изменён.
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
