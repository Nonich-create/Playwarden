# Журнал изменений

Формат — [Keep a Changelog](https://keepachangelog.com/ru/1.1.0/). Версии пакета и сервера пока совпадают: 0.1.0.

## [Не выпущено]

### Исправлено (первый полный прогон тестов и работа над настоящей 2D-игрой)
- `create_particle_effect` отказывал в проекте с Renderer2D (`WRONG_PIPELINE_SHADER`): теперь берёт материал частиц URP. Круг частиц в таком проекте смотрит на камеру, а не лежит на земле.
- `get_save_data`: ключи `PlayerPrefs` с кириллицей и другими не-ASCII буквами в имени не попадали в список.
- `get_draw_order`: выключенный объект, указанный как `target`, считался нарисованным; карта в режиме SRPBatch сортируется целиком, а не по плиткам.

### Исправлено (смена редактора)
- После `select_unity_instance` сервер мог спросить у нового редактора о команде, отправленной прежнему.

### Изменено (название)
- Проект называется Playwarden (раньше Unity AI Bridge) и распространяется под лицензией MIT. Записи ниже этого раздела называют прежние имена.
- Пакет `com.unityaibridge` стал `com.nonichcreate.playwarden`, пространства имён и сборки `UnityAiBridge.*` — `Playwarden.*`, сервер — `Playwarden.Server.exe`, скилл — `playwarden`,
  переменные `UNITY_AI_BRIDGE` и `UAB_*` — `PLAYWARDEN` и `PWD_*`, префикс в консоли — `[Playwarden]`, окно — `Window > Playwarden`.
- Что сделать: заменить пакет в `Packages/manifest.json`, `using` и ссылки `.asmdef` своих инструментов, заново зарегистрировать сервер. Прежние данные в `Library/UnityAiBridge`
  (журнал, контрольные точки, снимки сохранений, записи ввода) и уровни доступа не переносятся.

### Добавлено (глифы шрифта, план `docs/plans/20261226-05-localization.md`)
- `check_font_glyphs`: какие буквы текстов не нарисует шрифт TextMeshPro — с учётом запасных шрифтов и файла-источника динамического; шрифт не меняется. Подробности — [docs/ui.md](docs/ui.md).

### Изменено (глифы шрифта)
- `validate_ui`: `MISSING_FONT` для текстов TextMeshPro проверяет буквы так же, как `check_font_glyphs`: читает файлы-источники динамических шрифтов, ищет во всех запасных шрифтах (пустое место в списке поиск не обрывает), не считает тегами скобки вроде `<Жук>`. Эмодзи в запасных ассетах больше не скрывают прочие пропавшие символы начиная с U+2190.

### Добавлено (листы спрайтов и анимации по направлениям, план `docs/plans/completed/20261226-04-sprite-sheets.md`)
- `slice_sprite_sheet`: нарезка картинки по сетке или по прозрачности; спрайты с прежними именами сохраняют ссылки, убрать используемый спрайт можно только с `allowRemove`.
- `create_sprite_atlas`: Sprite Atlas V2 из папок, картинок и спрайтов с упаковкой сразу. Подробности — [docs/tilemap.md](docs/tilemap.md).
- `create_directional_animations`: клипы на каждую пару действия и направления (4 или 8) и контроллер с 2D blend tree по `DirX`, `DirY` и переходами по `Action`. Подробности — [docs/animation.md](docs/animation.md).

### Добавлено (изометрия и порядок отрисовки, план `docs/plans/completed/20261226-03-isometric-tilemap.md`)
- `create_tilemap`: параметры `layout` (`rectangle`, `isometric`, `isometricZAsY`) и `renderMode` (`chunk`, `individual`); ответ с `layout`, `renderMode`, `sortHint`. Отклоняются только шестиугольные сетки.
- Высота: поле `z` у операций `paint_tiles` и параметр `z` у `get_tilemap`; `otherLayers` в его ответе называет другие слои с плитками.
- `get_draw_order`: что поверх чего рисуется, режим и ось сортировки и где они заданы.
- `find_tile_path`: кратчайший путь по клеткам карт одного `Grid`.
- `set_settings` в `TagsAndLayers`: `addSortingLayers`; прямая запись `m_SortingLayers` теперь отклоняется. Подробности — [docs/tilemap.md](docs/tilemap.md).

### Добавлено (сохранения игры, план `docs/plans/completed/20261226-02-save-data.md`)
- `get_save_data`: файлы в `persistentDataPath` (список или один файл: текст либо размер и SHA-256), ключи `PlayerPrefs` с типами и список снимков.
- `set_save_data`: записывает и удаляет файлы и ключи одним вызовом — всё или ничего. Перед первой правкой сам делает снимок, если в этом сеансе редактора нет снимка нынешних сохранений (после `restore_saves` — снова); в Play Mode без снимка отказывает. Пути и имена изменённых ключей видны в истории операций; `set_save_data` и `snapshot_saves` не входят в `execute_batch`.
- `snapshot_saves`, `restore_saves`, `delete_save_snapshot`: копия сохранений в `Library/UnityAiBridge/SaveSnapshots`, возврат её побайтово и удаление. До 20 снимков по 500 МБ и 10 000 файлов.
- Подробности — [docs/playtest.md](docs/playtest.md). Ключи перечисляются только в Windows.

### Добавлено (команды игры, план `docs/plans/completed/20261226-01-game-commands.md`)
- `list_game_commands`: методы, которые игра пометила атрибутом с именем `AgentCommandAttribute` (объявляется в самой игре), с параметрами; в Play Mode — и число объектов.
- `run_game_command`: вызывает такую команду в идущей игре без `execute_csharp`, на уровне `SceneWrite`. Непомеченный метод вызвать нельзя. Подробности — [docs/playtest.md](docs/playtest.md).

### Добавлено (цена сеанса для агента)
- Сервер: группы инструментов. `get_tool_groups` и `set_tool_groups` выбирают, какие категории инструментов редактора видит сеанс; при запуске — аргумент
  `--tool-groups` или переменная `UAB_TOOL_GROUPS`. По умолчанию видны все, как раньше. Скрытая группа не занимает контекст агента; доступ это не меняет.
- `get_tool_usage`: статистика по журналу команд — число вызовов каждого инструмента, неудачи с кодами ошибок, среднее и наибольшее время, инструменты без вызовов.

### Изменено
- `CLAUDE.md`: ловушки отдельных областей перенесены в `docs/pitfalls/*.md` (файл стал вдвое меньше), в нём остались общие и таблица областей.

### Добавлено (запись и повтор ввода, план `docs/plans/completed/20261225-06-input-recording.md`)
- `start_input_recording`, `stop_input_recording`: запись того, что человек делает настоящими клавиатурой, мышью и геймпадом в идущей игре. Пишется только при фокусе окна Unity.
- `replay_input`: повтор записи на виртуальных устройствах с исходными паузами (`speed` 0.25–4), с `watch` и снимками, как `simulate_input`. `list_input_recordings`, `delete_input_recording`.
- `simulate_input`: параметр `saveAs` сохраняет сценарий как запись. Нужен Input System. Подробности — [docs/playtest.md](docs/playtest.md).

### Добавлено (таблицы данных, план `docs/plans/20261225-05-data-tables.md`)
- `import_data_table`: ассеты `ScriptableObject` из CSV или JSON, по одному на строку; все строки проверяются до первой записи, есть `validateOnly`. Подробности — [docs/data-tables.md](docs/data-tables.md).
- `export_data_table`: ассеты папки обратно в таблицу. `check_data_references`: пустые и битые ссылки в данных.

### Добавлено (Tilemap, план `docs/plans/20261225-04-tilemap.md`)
- `create_tilemap`, `create_tiles`, `paint_tiles` (клетки, прямоугольники, линии, заливка, очистка одной отменой), `get_tilemap` (карта символами). Подробности — [docs/tilemap.md](docs/tilemap.md).
- `create_rule_tile`: плитка с краями и углами; отдельная сборка, нужен `com.unity.2d.tilemap.extras`.
- Зависимость пакета `com.unity.modules.tilemap`; в тестовый проект добавлен `com.unity.2d.tilemap.extras`.

### Добавлено (звук и частицы, план `docs/plans/20261225-03-audio-particles.md`)
- `set_audio_source`: ставит и настраивает `AudioSource`, в том числе группу готового микшера. `get_audio_state`: что звучит в идущей игре и с каким уровнем сигнала. Подробности — [docs/playtest.md](docs/playtest.md).
- `create_particle_effect`: эффект частиц из заготовки (`sparks`, `smoke`, `fire`, `dust`, `explosion`, `magic`, `rain`) с материалом конвейера проекта. `capture_particles`: снимки эффекта в несколько моментов без запуска игры. Подробности — [docs/rendering.md](docs/rendering.md).
- Зависимости пакета `com.unity.modules.audio` и `com.unity.modules.particlesystem`.

### Добавлено (тестовая обвязка, план `docs/plans/20261225-02-test-harness.md`)
- `tools/test-unity.ps1 -Quick`: без категории `Slow` (её получили медленные наборы EditMode) и тестов `[Explicit]`.
- Копии журналов неудачных прогонов скрипта и E2E — в `artifacts/failed/`, хранится 10 последних.

### Изменено (тестовая обвязка)
- `tools/test-unity.ps1`: без `-Desktop` рабочий стол берётся из `UAB_TEST_DESKTOP`, заданный `-Desktop` (и `0`) её перекрывает.
- `TestDesktop.cs` переносит окна только в тестовом прогоне (`UAB_TEST_RUN=1`).
- Исправлены два плавающих теста: `UiPlayModeTests` и `A_restart_asks` (`EditorLauncherTests`).
- Сервер: перезапуск редактора изредка отвечал «не открыт в редакторе с мостом», хотя новый редактор уже поднялся. Теперь выбор редактора с тем же id и другим процессом забывает, что прежний закрыт.

### Добавлено (раскладка, сетки и замеры, план `docs/plans/20261225-01-level-tools-and-watch.md`)
- `place_along_path`: копии префаба или примитивы вдоль ломаной или сглаженной кривой, одной отменой. Подробности — [docs/rendering.md](docs/rendering.md).
- `create_mesh`: ассет простой сетки (`wedge`, `ribbon`, `cylinder`), по желанию с объектом и коллайдером.
- `watch_values`: значения компонентов идущей игры за отрезок игрового времени, с минимумом и максимумом. Подробности — [docs/playtest.md](docs/playtest.md).
- `set_settings` при `restartRequired` называет `restart_unity_editor`; скилл советует, как экономить вызовы, и описывает перезапуск.

### Исправлено
- `set_settings`: после записи раздела Player файл импортируется заново; раньше изменение цветового пространства после принудительного сохранения могло молча теряться.

### Добавлено (материалы, свет, камеры, физика, навигация)
- План `docs/plans/20261217-08-rendering-physics-nav.md`, [docs/rendering.md](docs/rendering.md).
- Материалы: `get_render_pipeline`, `get_shader_properties`, `create_material`, `set_material`, `assign_material`; одни слова `surface` для Built-in, URP и HDRP
  (HDRP не проверен). Ошибки `SHADER_PROPERTY_MISSING` и `WRONG_PIPELINE_SHADER`.
- Свет и камеры: `set_light` (в том числе `Light2D` при `Renderer2D`), `set_environment`, `bake_lighting`, `set_camera` (с кадрированием объектов).
- Физика: `add_collider`, `set_rigidbody`, `set_layer_collisions`, `physics_query`, `simulate_physics` (сцена не меняется), `settle_physics`.
- Навигация: `find_nav_path`, `set_nav_agent` и `bake_navmesh` (отдельная сборка, нужен `com.unity.ai.navigation`).
- `package.json` объявляет модули `com.unity.modules.ai` и `com.unity.modules.physics2d`.
- `tools/test-unity.ps1 -Desktop <номер>`: окна редактора открываются на указанном виртуальном рабочем столе Windows.

### Добавлено (ландшафт)
- Ландшафт (план `docs/plans/20261217-09-terrain.md`, [docs/terrain.md](docs/terrain.md)): `create_terrain`, `sculpt_terrain`, `set_terrain_layers`, `paint_terrain`,
  `scatter_trees`, `scatter_details`, `clear_vegetation`, `place_on_terrain`, `get_terrain_info`, `analyze_terrain`, `sample_terrain`; один seed даёт один результат.
- `set_terrain_layers` не теряет раскраску: слой называют по `index` или `asset`, изменённый слой получает новый файл, слой с землёй убирает только `removePainted`. Траве доступна
  вся густота режима ландшафта, редкая трава растёт в части клеток. Ответы называют другие ландшафты с тем же файлом данных; мазки кисти, которые ещё на видеокарте, учитываются.

### Добавлено (тесты и профайлер, план `docs/plans/20261217-05-project-ops.md`)
- `list_tests`, `run_tests` (категория `Test`, отдельная сборка, нужен пакет Test Framework): прогон EditMode и PlayMode, счётчики и упавшие тесты; отказ при несохранённых сценах.
- `get_performance_summary`, `get_profiler_hotspots` (`ReadOnly`): числа редактора, не собранной игры; не поддержанный счётчик — `null`; состояние профайлера возвращается после отмены, срока, остановки и перезагрузки домена.

### Добавлено (запуск редактора, план `docs/plans/20261217-05-project-ops.md`)
- `open_unity_project` и `restart_unity_editor` (сервер, работают и при закрытой Unity) и `quit_editor` (плагин, `Administrative`). Сервер открывает проект версией из
  `ProjectVersion.txt` из папок Unity Hub (в том числе из папки в настройках Hub), ничего не скачивает и никогда не завершает процесс. Только проекты с мостом в `manifest.json`
  (`BRIDGE_NOT_INSTALLED`), только установленная версия (`UNITY_VERSION_NOT_INSTALLED`). Ждёт мост до 10 минут и сообщает о ходе; ошибки компиляции (строки `error CS`, больше ничего
  из журнала) и `pid` возвращает сразу. После запуска сеанс работает с новым редактором, и когда открыто несколько. `quit_editor` отказывает при несохранённых сценах, префабе в
  Prefab Mode, документе UI Builder и ассетах, отвечает до закрытия и закрывает через `EditorApplication.update`; перезапуск присылает его один раз. Подробности — [docs/protocol.md](docs/protocol.md).
- Границы: настоящий Unity в тестах не запускается (процесс и редактор подставные; настоящий процесс — только скрипт для проверки аргументов); macOS и Linux не проверены.
- Emergency Stop между ответом `quit_editor` и выходом отменяет выход, а `restart_unity_editor` сразу отвечает `AGENT_STOPPED`. Unity запускается в папке проекта и не получает переменные
  клиента и моста (`CLAUDE*`, `ANTHROPIC_*`, `MCP_*` и др.).

### Добавлено (настройки проекта, план `docs/plans/20261217-05-project-ops.md`)
- `list_settings`, `get_settings`, `set_settings`: разделы Player, Quality, Physics, Physics2D, Time, Graphics, TagsAndLayers, Input, Audio, Editor; значения по путям
  сериализованных свойств, ответ со значениями до и после, поля, которым нужен перезапуск редактора (`restartRequired`) или перекомпиляция (`recompiles`);
  теги и слои — `addTags`, `addLayers` (занятый и встроенный слой, повтор имени отклоняются). Уровень `ProjectSettingsWrite`. Пароли и ключи не показываются и не меняются.
  `undo_operation` возвращает файл и настройки в памяти редактора; несохранённая правка пользователя сохраняется до копии и остаётся.
- Поля, через которые в проект попадает код, требуют ещё один уровень: аргументы компилятора, IL2CPP и Emscripten и сервер кэша — `CodeExecution`, `scriptingDefineSymbols` и
  `allowUnsafeCode` — `ScriptWrite`. Файл, изменённый на диске (git), сначала перечитывается; если в редакторе есть несохранённые правки того же файла — отказ, ничего не теряется.

### Добавлено (сборка, план `docs/plans/20261217-05-project-ops.md`)
- `get_build_settings` (активная платформа, какие модули установлены, список сцен, активный Build Profile, путь сборки по умолчанию), `set_build_scenes` (заменяет список сцен
  `EditorBuildSettings.asset`; уровень `BuildExecution` и ещё `ProjectSettingsWrite`; `undo_operation` возвращает файл и список в памяти; несохранённый список пользователя
  сохраняется до копии), `switch_build_target` (ждёт переимпорта и перезагрузки скриптов, переживает перезагрузку домена, предупреждает, что переимпорт идёт долго), `build_player`
  и `get_build_report`.
- `build_player` (уровень `BuildExecution`): до начала проверяет модуль и активность платформы (`BUILD_TARGET_NOT_INSTALLED`, `BUILD_TARGET_NOT_ACTIVE`), несохранённые сцены
  (`SCENE_DIRTY`), ошибки компиляции, идущие тесты, Play Mode и список сцен. Собирает из следующего обновления редактора после ответа о ходе (`EditorApplication.update` диспетчера),
  а не из `delayCall`. Путь только внутри `Builds/` проекта, и только в пустую папку или в папку прошлой сборки моста (файл `.unityaibridge-build` помнит, что туда положил мост): чужие
  и изменённые файлы, в том числе в подпапках, не перезаписываются и не удаляются; папка оборванной сборки используется снова; ссылки и `..` отклоняются. Сборка не оставляет проект изменённым: список сцен, признак Development и дефайны возвращаются, если сборка их
  меняла. Итог пишется в `Library/UnityAiBridge/Builds` (10 последних) до сборки и после неё: оборванная сборка читается как `Interrupted` и сама не повторяется. Сборка с ошибкой
  отвечает `TOOL_FAILED` с текстом Unity.
- Границы: идущую сборку не останавливают ни `cancel_operation`, ни Emergency Stop (редактор не отвечает до её конца; об этом сказано в описании инструмента); `switch_build_target`
  не отменяется `undo_operation`; сборка под WebGL и смена платформы в сквозных тестах не проверяются (только отказы и подставной клиент); Build Profile: сборка идёт через
  `BuildPlayerWithProfileOptions`, без проверки списка сцен профиля, настоящим профилем не проверена. `set_build_scenes` меняет список активного профиля, если он свой (ещё уровень `AssetWrite`). Файлы сборки не копируются: пути вне `Assets`, `Packages`, `ProjectSettings` журнал не принимает.

### Добавлено (пакеты проекта, план `docs/plans/20261217-05-project-ops.md`)
- `list_packages` и `search_packages` (имя, версия, источник; поиск без сети отвечает из кэша Package Manager и говорит об этом), `change_packages` (уровень
  `PackageManagement`): ставит и убирает пакеты одним шагом, ждёт разрешения зависимостей и компиляции, после обрыва или перезагрузки домена продолжает. При ошибке
  разрешения или новых ошибках компиляции возвращает `manifest.json` и `packages-lock.json`, вызывает `Client.Resolve` и отвечает `PACKAGE_RESOLVE_FAILED`.
  Мост и всё, что ему нужно, удалить нельзя; `com.unity.inputsystem` при старом вводе отклоняется с порядком действий; пока идут тесты или сборка, отказ.
  `name@version` меняет версию установленного пакета вверх и вниз, тот же git-адрес берёт новый коммит. Откат возвращает только записи своего вызова: правки `manifest.json`, сделанные тем
  временем пользователем, остаются. Пока идёт смена пакетов или платформы, отклоняются `quit_editor`, `run_tests`, `build_player` и вторая смена. Смену, оборванную закрытием редактора,
  называют окно моста и `list_packages` (`unfinished`). Пароли и токены в адресах скрыты в ответах, журнале и истории.
  Пакет из git-адреса или локального пути выполняет чужой код: об этом сказано в описании инструмента и в ответе. `undo_operation` возвращает оба файла и просит Unity прочитать их.

### Добавлено (контроль изменений)
- Контроль изменений (план `docs/plans/20261217-04-change-control.md`, [docs/undo-and-checkpoints.md](docs/undo-and-checkpoints.md)):
  - история с описанием изменений: `get_operation_history` (объекты и файлы каждой команды, `mayHaveChangedMore`), `get_changes_since` (что изменилось
    с прошлой проверки, источник `agent` или `user`);
  - контрольные точки: `create_checkpoint`, `list_checkpoints`, `restore_checkpoint`, `delete_checkpoint` (копия `Assets`, `Packages`, `ProjectSettings`;
    20 точек, первая точка запуска не вытесняется; перед восстановлением — автоматическая точка);
  - `execute_batch`: до 50 шагов одной командой с одной отменой, ссылки `$steps[0].id`, откат при ошибке, `dryRun`; пробный прогон есть у инструментов
    с `SupportsDryRun`; в SDK `ToolContext.IsDryRun` и `ToolContext.ReportChange`;
  - `execute_csharp`: код компилирует сервер, уровень `CodeExecution` выключен по умолчанию, исходник пишется в журнал;
  - окно `Window > Unity AI Bridge` (State, History, Checkpoints, Tools): кнопки Start, Connect, Disconnect, Reconnect, Cancel, Emergency Stop;
    остановка (`AGENT_STOPPED`) переживает перезагрузку домена и перезапуск редактора.
- `attach_script` сам импортирует файл скрипта, который есть на диске, но Unity ещё неизвестен.
- Протокол версии 2 (поле `call.dryRun`, `toolList.supportsDryRun`, коды `COMPILATION_FAILED` и `AGENT_STOPPED`). Сервер и пакет выходят вместе: пара
  с разными версиями получает `PROTOCOL_MISMATCH` с подсказкой, что обновить.
- Опубликованный exe вырос с 3,6 до 13,8 МБ (Roslyn для `execute_csharp`).
- Границы: Undo не возвращает код `execute_csharp`, игру и файлы мимо `context.Files`; `ScriptWrite` и `CodeExecution` обходят остальные переключатели;
  Emergency Stop не останавливает уже работающий код; восстановление точки в проекте с 1000 файлов по 1 МБ идёт около 110 с (создание 46 с); светлая тема окна
  и мост, установленный из git, не проверены.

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
