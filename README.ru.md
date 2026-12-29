# Playwarden

[English](README.md) | Русский

AI agent bridge for Unity. Мост между Claude и редактором Unity. Состоит из трёх частей:

- MCP-сервер на .NET 10 (`src/Playwarden.Server`). Claude Code запускает его как дочерний процесс.
- Пакет Unity `com.nonichcreate.playwarden` (`unity/com.nonichcreate.playwarden`). Он работает в редакторе и выполняет команды.
- SDK для своих инструментов. Он лежит в том же пакете.

Через мост Claude читает сцену, создаёт и меняет объекты и компоненты, смотрит консоль, перекомпилирует скрипты,
запускает игру, делает снимки и отменяет сделанное. Версия 0.1.0 (см. [CHANGELOG.md](CHANGELOG.md)).

## Известные ограничения

Прочитайте до первого подключения.

- Мост меняет живой проект. Сделайте копию проекта или держите его под системой контроля версий до первого подключения.
- Отмена (`undo_operation`) работает не всегда и не для всего (что возвращает Undo, копии файлов и контрольные точки — [docs/undo-and-checkpoints.md](docs/undo-and-checkpoints.md)):
  - Undo не возвращает работу `execute_csharp` мимо `Undo` и `ctx.Files`, пункты меню, команды игры (`run_game_command`), саму игру и перекомпиляцию; записи истории кода, пунктов меню и команд игры помечены `mayHaveChangedMore`;
  - сохранения игры (`set_save_data`, `restore_saves`) Undo не возвращает: только `restore_saves` из снимка;
  - повтора нет, отмена задевает и более поздние операции;
  - команды, выполненные до перезапуска редактора, не отменяются;
  - команды, выполненные в Edit Mode, не отменяются в Play Mode: сначала `exit_play_mode`;
  - если файл после команды изменил кто-то другой (или ассет изменён в редакторе и не сохранён), инструмент отказывает. С `includeLater` он вернёт файл, а заменённую
    версию сохранит и назовёт в поле `replacedFiles`;
  - чтобы агент вернул файлы, нужны включённые уровни доступа тех команд, которые их изменили; вам в окне (кнопка Undo) они не нужны;
  - если команда сохранила сцену поверх файла другой сцены, отмена вернёт файл, но открытая сцена останется привязана
    к нему: следующее сохранение снова его затрёт. Об этом предупредит поле `notes`;
  - полный список отказов — в [docs/protocol.md](docs/protocol.md), раздел «Отмена»;
  - после отмены сцена может остаться помеченной как несохранённая;
  - сцены, которые сохранил `unsaved: save` (`open_scene`, `create_scene`, `close_scene`), остаются сохранёнными: это работа
    пользователя. Отмена `save_scene` возвращает прежний файл, а то, что было сохранено, оставляет копией, см. `replacedFiles`.
- Если Claude Code запущен вне проекта Unity и открыт ровно один редактор, сервер берёт его без вопроса.
  Команды попадут в этот проект. См. «Какой редактор выбирает сервер».
- Уровни доступа защищают от ошибок агента, а не от злого умысла. Агент с доступом к shell может обойти их, например
  отредактировать файлы проекта напрямую. То же с `ScriptWrite`, который включён по умолчанию: скрипт работает в редакторе со всеми его правами и
  может сделать то, что запрещают остальные переключатели, а код `execute_csharp` (`CodeExecution`) делает это сразу.
- `run_game_command` (`SceneWrite`, включён по умолчанию) выполняет в идущей игре методы, которые игра сама пометила для агента. Правки ассетов (`ScriptableObject`), файлов и
  `PlayerPrefs`, сделанные таким методом, остаются и после игры. Не нужно — выключите инструмент или категорию `Play` в Preferences > Playwarden.
- Emergency Stop отказывает всем вызовам, но не останавливает уже запущенный код: обработчики, потоки и скрипты проекта, а также цикл, который
  держит редактор. Уберите скрипт (Undo, контрольная точка) и дайте Unity скомпилировать или перезапустите редактор.
- Контрольные точки (`create_checkpoint`, `restore_checkpoint`) копируют все файлы `Assets`, `Packages` и `ProjectSettings`. Восстановление теряет всё, что изменено
  после точки, в том числе правки человека (перед ним делается автоматическая точка). Не входят `Library`, `UserSettings`, пакеты вне проекта и сам мост из `Packages/`.
  В большом проекте точки медленные: 1000 файлов по 1 МБ, все изменены, — создание 46 с, восстановление около 110 с.
- Протокол версии 2: сервер и пакет обновляйте вместе. Пара разных версий получает `PROTOCOL_MISMATCH` с подсказкой, что обновить.
- Окно в светлой теме редактора и мост, установленный из git (не по пути `file:`), не проверены.
- Проверено только на Windows и Unity 6000.3.10f1. macOS и Linux не проверялись.
- Материалы, свет, физика и частицы: URP проверен только в тестовом проекте, HDRP не проверен. См. [docs/rendering.md](docs/rendering.md).
- Не проверено: настоящий проект с Render Pipeline, перекомпиляция в большом проекте, отмена при нескольких открытых
  сценах, полностью заполненный диск, снимок Game View при холодном кэше шейдеров.
- Если в консоли Unity включена Error Pause, игра останавливается на первой ошибке. Ответ `enter_play_mode` сообщает о паузе;
  снимает её `resume_game`, по кадрам ведёт `step_frames`.
- Редактор без фокуса может не импортировать изменённые файлы сам. Перекомпиляцию запускайте через `recompile`.
  На вызовы он отвечает быстро: в тестах 1–21 мс. Модальное окно останавливает главный поток: `get_editor_status` покажет это.
- Если при старте Unity есть ошибки компиляции, он входит в Safe Mode и пакет не загружается. Тогда
  `get_editor_status` отдаёт из `Editor.log` только строки `error CS`.
- Ландшафт: не проверены URP и HDRP, деревья из настоящих моделей, сборка с ландшафтом. См. [ROADMAP.md](ROADMAP.md).
- Проект, тесты, профайлер и сборка: числа профайлера — редактора, не собранной игры; идущую сборку остановить нельзя; сборка WebGL, смена платформы, настоящий Build Profile, время GPU и открытие настоящего проекта не проверены (в тестах процесс Unity подставной).
- Ассеты, префабы и скрипты:
  - ссылки на ассет ищутся в `Assets/`, во встроенных (embedded) и локальных (`file:`) пакетах и в несохранённых изменениях открытого,
    в остальных пакетах — нет; `find_unused_assets` приблизителен: он не видит ассеты, которые код грузит по имени;
  - менять можно только `Assets/` и встроенные пакеты, остальные (из реестра, Git, локальные) только читаются;
  - если в Prefab Mode есть несохранённые изменения, инструменты, которые закрыли бы этот префаб или взяли его файл, отказывают;
  - префаб с отсутствующим скриптом изменить нельзя: Unity не сохранит его, ошибка называет объекты;
  - одна команда меняет либо сцену, либо префабы, не то и другое;
  - `execute_menu_item` требует уровень `Administrative`, он выключен по умолчанию. Инструмент отказывает для
    `File/Exit`, `File/Quit`, `File/New Project`, `File/Open Project`, `Edit/Undo`, `Edit/Redo`;
  - `list_menu_items` без префикса показывает только стандартные меню; пункты проекта видны с префиксом;
  - скрипт с настоящими ошибками компиляции проверен только имитацией, на живой перезагрузке с ошибкой не проверялся.
- Опубликованный exe занимает 76 МБ, если собирать командой `--self-contained false` без `-p:`. Причина и способ
  обойти — в разделе «Публикация сервера».

## Требования

- Unity 6000.3 или новее.
- .NET SDK 10 (в `global.json` — 10.0.201, `rollForward: latestFeature`) для сборки сервера.
- Claude Code.

## Установка пакета в проект Unity

Вариант 1. В Unity: Window > Package Manager > «+» > Add package from disk, выберите
`unity/com.nonichcreate.playwarden/package.json`.

Вариант 2. В `Packages/manifest.json` проекта добавьте путь к пакету:

```json
"com.nonichcreate.playwarden": "file:C:/path/to/playwarden/unity/com.nonichcreate.playwarden"
```

Пакет сам подтянет `com.unity.nuget.newtonsoft-json` 3.2.1. После импорта и компиляции мост стартует сам, окно не нужно.
Проверка: в Preferences появилась страница Playwarden.

Тесты пакета видны только в проектах, где пакет перечислен в `testables` файла `manifest.json`
(как в `unity/TestProject`).

### Уровни доступа

Страница Preferences > Playwarden включает и выключает уровни доступа, категории и отдельные инструменты.
По умолчанию включены `ReadOnly`, `SceneWrite`, `AssetWrite`, `ScriptWrite`. Остальные пять выключены:
`ProjectSettingsWrite`, `PackageManagement`, `BuildExecution`, `CodeExecution`, `Administrative`.
Настройки лежат в `EditorPrefs` (ключ `Playwarden.<instanceId>.access`), а не в файлах проекта, и не попадают в
репозиторий. Отказ называет нужный переключатель, например `the access level 'ScriptWrite' is turned off`.

### Batchmode

В batchmode мост молчит. Чтобы запустить его, задайте переменную окружения `PLAYWARDEN=1`.
Процессы импорта ассетов мост пропускает всегда.

## Публикация сервера

```powershell
dotnet publish src/Playwarden.Server -c Release -p:PublishSingleFile=true -p:SelfContained=false -o dist
```

Результат: `dist/Playwarden.Server.exe` (около 13,8 МБ: в нём Roslyn для `execute_csharp`; без него было 3,6 МБ; нужен установленный .NET 10) и `.pdb`.
Каталог `dist` в `.gitignore`.

Про размер. Команда с `--self-contained false` дала exe в 76 МБ. Та же сборка с `-p:SelfContained=false`
дала 3,5 МБ. Вероятно, `--self-contained false` в этой версии SDK не отключает упаковку рантайма вместе с
`PublishSingleFile`. Это вывод из сравнения двух сборок, причину в коде SDK мы не искали.

Перед повторной публикацией закройте сессии Claude Code: запущенный exe занят.

## Подключение к Claude Code

Зарегистрируйте сервер. Выполните команду в папке проекта Unity, один раз для каждого проекта
(она меняет ваши настройки Claude Code):

```powershell
claude mcp add unity -- "C:\path\to\playwarden\dist\Playwarden.Server.exe"
```

Без `--scope` действует область `local`: сервер доступен только в этом проекте. С `--scope user` он запускался бы в сессиях
Claude Code во всех папках. Тогда сессия вне проектов Unity могла бы без вопроса менять единственный открытый проект.

### Группы инструментов

Каждый инструмент в списке MCP занимает контекст агента, даже если не нужен: полный список — около 200 КБ схем. Группа — это категория
инструмента (`Scene`, `Asset`, `UI`, `Terrain`, `Play` и другие, у своих инструментов без категории — `Custom`). По умолчанию сеанс видит все группы.

- При запуске: аргумент `--tool-groups Scene,Asset,Editor` (или `--tool-groups=Scene,Asset,Editor`) или переменная `PWD_TOOL_GROUPS` (аргумент важнее); `all` или пусто — все группы.
  Лишнее имя не ошибка: такой группы просто нет, сервер пишет об этом в свой журнал, а `get_tool_groups` называет его в `unknownGroups`.
  Пример: `claude mcp add unity -- "C:\path\to\playwarden\dist\Playwarden.Server.exe" --tool-groups Scene,Components,Asset,Prefab,Editor`.
- В сеансе: `get_tool_groups` показывает группы, число инструментов и какие видны; `set_tool_groups(groups)` оставляет названные (`["all"]` — все); пустой список и неизвестное имя отклоняются.
  Клиент получает `tools/list_changed`. Выбор живёт до конца сеанса и переживает перезагрузку скриптов.
- Инструменты самого сервера видны всегда. Скрытая группа — не запрет: это экономия контекста, а доступ по-прежнему решают уровни и выключатели в редакторе.

### Какой редактор выбирает сервер

1. Открыт проект, внутри которого запущен Claude Code, — сервер берёт его.
2. Claude Code запущен внутри проекта Unity, но этот проект не открыт, — команды получают отказ, даже если открыт другой
   редактор.
3. Claude Code запущен вне проектов Unity и открыт один редактор — сервер берёт его без вопроса.
4. Claude Code запущен вне проектов Unity и открыто несколько редакторов — нужен `select_unity_instance`.

Выбранный редактор сервер сам не меняет. Перейти на другой можно только через `select_unity_instance`.
Если Unity ещё закрыта, `get_editor_status` всё равно отвечает и говорит, почему команды не выполняются.
Последний список инструментов сервер хранит в `%LOCALAPPDATA%/Playwarden/manifests`, поэтому клиент видит
полный список и без запущенной Unity.

Клиенты на протоколе MCP 2026-07-28 получают изменения списка инструментов только после `subscriptions/listen`.
Новый инструмент проекта появляется после `recompile`; клиенту без подписки может понадобиться новая сессия.

## Скилл для Claude Code

В `skills/playwarden` лежит скилл: с чего начать, сценарии, какой инструмент когда брать, частые ошибки и что делать только с согласия пользователя.
Скопируйте папку в `<проект>/.claude/skills/` или в `~/.claude/skills/`. Подробнее — [skills/playwarden/README.md](skills/playwarden/README.md).

## Что видит агент

Первый текстовый блок ответа — данные JSON, затем картинки. После изменяющих инструментов и вызовов в Play Mode есть
последний блок `{"tool","requestId","playMode","persistent","note"}` (у ReadOnly инструментов без `persistent` и `note`).
`requestId` нужен для `undo_operation` и `get_operation`. Текст длиннее 40 000 символов обрезается. Сервер советует листать только у параметра с именем
`cursor`. Списки принимают `limit` (по умолчанию 50, максимум 500) и `cursor` и отвечают `nextCursor` и `total`.
Сервер даёт редактору на команду 120 секунд. Не успела начаться — `TIMEOUT`, ничего не изменено. Началась и не закончилась —
`OUTCOME_UNKNOWN`, итог берут через `get_operation`.

## Инструменты

Сервер: `get_editor_status` (отвечает и без открытой Unity), `select_unity_instance`, `get_operation`, `cancel_operation`,
`get_tool_groups` и `set_tool_groups` (какие группы инструментов видит сеанс, см. «Группы инструментов»).
Запуск редактора: `open_unity_project` и `restart_unity_editor` (сервер; закрытый проект открывается версией из `ProjectVersion.txt` из папок Unity Hub, только с мостом в `manifest.json`),
`quit_editor` (`Administrative`, выключен по умолчанию; отказывает при несохранённой работе). Подробности — [docs/protocol.md](docs/protocol.md).

Сцена и объекты: `get_project_info`, `get_scene_hierarchy`, `get_game_object`, `find_game_objects`,
`create_game_object`, `delete_game_object`, `set_transform`, `save_scene`.

Уровни (подробности — [docs/rendering.md](docs/rendering.md)): `place_along_path` (`SceneWrite`, Edit Mode) ставит копии префаба или примитивы вдоль пути по точкам;
`create_mesh` (`AssetWrite`, для объекта в сцене ещё `SceneWrite`; Edit Mode) создаёт ассет простой сетки: рампу, ленту дороги или цилиндр.

Компоненты: `get_components`, `add_component`, `remove_component`, `get_component_properties`,
`set_component_property`.

Редактор: `get_console_logs`, `clear_console`, `get_compilation_status`, `recompile`, `enter_play_mode`,
`exit_play_mode`, `get_scene_screenshot`, `undo_operation`.

Проверка игры в Play Mode (категория `Play`, только в Play Mode; доступ в скобках; подробности и пример — [docs/playtest.md](docs/playtest.md)):

- время: `pause_game`, `resume_game`, `step_frames`, `set_time_scale` (`SceneWrite`), `wait_game_time` (`ReadOnly`);
- состояние: `get_runtime_values`, `wait_until`, `watch_values`, `get_runtime_errors` (`ReadOnly`), `set_runtime_value` (`SceneWrite`);
- команды игры (методы, которые игра пометила атрибутом `AgentCommandAttribute`): `list_game_commands` (`ReadOnly`, работает и в Edit Mode), `run_game_command` (`SceneWrite`); [docs/playtest.md](docs/playtest.md), раздел «Команды игры»;
- снимки (`ReadOnly`): `get_game_screenshot`, `capture_sequence`;
- ввод (`SceneWrite`): `simulate_input`;
- запись и повтор ввода (нужен Input System): `start_input_recording`, `stop_input_recording`, `list_input_recordings` (`ReadOnly`), `replay_input` (`SceneWrite`),
  `delete_input_recording` (`AssetWrite`, необратимо). Человек играет — агент повторяет и смотрит, что вышло;
- интерфейс: `list_interactive_ui` (`ReadOnly`), `click_ui` (`SceneWrite`).

Сохранения игры — файлы в `Application.persistentDataPath` и ключи `PlayerPrefs` (категория `Play`, работают и без игры; подробности — [docs/playtest.md](docs/playtest.md), раздел «Сохранения игры»):

- чтение: `get_save_data` (`ReadOnly`) — список файлов, ключей и снимков или один файл;
- правка: `set_save_data` (`SceneWrite`, включён по умолчанию) — записать и удалить файлы и ключи вне проекта одним вызовом; перед первой правкой сеанса редактора мост сам делает снимок;
- снимки: `snapshot_saves`, `restore_saves` (`SceneWrite`, только Edit Mode), `delete_save_snapshot` (`SceneWrite`). `restore_saves` и `delete_save_snapshot` необратимы.
  `undo_operation` и контрольные точки сохранения не возвращают. Ключи перечисляются только в Windows.

Пример: `list_interactive_ui`, затем `click_ui` по кнопке, `wait_until` по полю игры и `get_game_screenshot`.
Пример повтора: `enter_play_mode`, `start_input_recording`, человек играет и выходит из игры; затем `enter_play_mode` и `replay_input` с `watch`.
Игры только на старом `UnityEngine.Input` не поддерживаются.

Контроль изменений (категория `Editor`; подробности и границы — [docs/undo-and-checkpoints.md](docs/undo-and-checkpoints.md)):

- история: `get_operation_history` (что изменила каждая команда), `get_changes_since` (что изменилось с прошлой проверки, у каждого изменения источник `agent` или `user`) — `ReadOnly`;
- статистика: `get_tool_usage` (`ReadOnly`) — по каждому инструменту число команд, сколько не удалось и с какими кодами, среднее и наибольшее время, последний вызов;
  с `includeUnused` — и инструменты без единого вызова. Считаются только команды, которые ещё хранит журнал; отказ до запуска инструмента (неверные аргументы, нет доступа) в журнал не попадает, шаги `execute_batch` отдельно не считаются;
- контрольные точки: `create_checkpoint`, `delete_checkpoint` (`AssetWrite`), `list_checkpoints` (`ReadOnly`), `restore_checkpoint` (`Administrative`, выключен по умолчанию);
- пакет: `execute_batch` (до 50 шагов одной командой и одной отменой, ссылки `$steps[0].id`, откат при ошибке, `dryRun`; уровень каждого шага проверяется до первого);
  пробный прогон (`dryRun`) есть у инструментов, которые его объявили;
- код: `execute_csharp` (уровень `CodeExecution`, выключен по умолчанию; текст кода виден в журнале и в окне; песочницы нет).

Окно `Window > Playwarden`: состояние, история с кнопкой Undo, контрольные точки, уровни и инструменты. Кнопка Emergency Stop отказывает всем вызовам
агентов (`AGENT_STOPPED`) до нажатия Start, даже после перезапуска редактора; уже работающий код она не останавливает.

Интерфейс (категория `UI`; всё, кроме `check_font_glyphs`, только в Edit Mode; подробности и примеры — [docs/ui.md](docs/ui.md)):

- uGUI с TextMeshPro: `build_ui`, `set_rect_transform`, `add_ui_listener` (`SceneWrite`), `get_ui_layout` (`ReadOnly`),
  `import_tmp_resources` (`AssetWrite`);
- UI Toolkit: `write_ui_document`, `create_panel_settings` (`AssetWrite`), `add_ui_document` (`SceneWrite`);
- снимок и проверка: `capture_ui`, `validate_ui` (`ReadOnly`);
- буквы, которых нет в шрифте TextMeshPro: `check_font_glyphs` (`ReadOnly`, в любом режиме).

Пример: `build_ui` с деревом меню, `capture_ui` в 1920x1080 и 1080x2400, `validate_ui`, `add_ui_listener` для кнопок.

`save_scene` требует уровень `AssetWrite`, `recompile` — `ScriptWrite`, оба работают только в Edit Mode. `save_scene` с новым
`path` работает как «Сохранить как»: прежний файл сцены остаётся, файл по новому пути заменяется.

Проект: тесты, профайлер, настройки, пакеты, сборка, редактор (план `20261217-05-project-ops`). Уровень доступа — в скобках; уровни `ProjectSettingsWrite`,
`PackageManagement`, `BuildExecution` и `Administrative` выключены по умолчанию, включите нужный в Preferences > Playwarden.

- тесты (категория `Test`): `list_tests` (`ReadOnly`), `run_tests` (`SceneWrite`; ждёт конца прогона, отказывает при несохранённых сценах `SCENE_DIRTY`);
- профайлер (категория `Performance`, `ReadOnly`, не входят в `execute_batch`): `get_performance_summary` (кадры, память, GC), `get_profiler_hotspots` (самый тяжёлый код). Числа — редактора,
  не собранной игры; в ответе названы измеренные кадры, а счётчик, который Unity не поддерживает, — `null`, не 0;
- настройки (категория `Project`): `list_settings`, `get_settings` (`ReadOnly`), `set_settings` (`ProjectSettingsWrite`, Edit Mode; `undo_operation` возвращает и файл, и настройки в памяти;
  пароли и ключи не показываются; поля, через которые попадает код, требуют ещё `CodeExecution` или `ScriptWrite`);
- пакеты (категория `Project`): `list_packages`, `search_packages` (`ReadOnly`), `change_packages` (`PackageManagement`, Edit Mode; пакет из git или с локального пути выполняет чужой код;
  ставит, убирает и меняет версию; отказывает, пока идут тесты или сборка; при ошибке возвращает свои записи в `manifest.json`; пароли в адресах скрыты);
- сборка (категория `Build`): `get_build_settings`, `get_build_report` (`ReadOnly`), `set_build_scenes`, `switch_build_target`, `build_player` (`BuildExecution`, Edit Mode;
  `build_player` пишет только в `Builds/` проекта и не трогает чужие файлы; идущую сборку не остановят ни `cancel_operation`, ни Emergency Stop);
- редактор: `quit_editor` (`Administrative`; отказывает при несохранённой работе, отвечает до закрытия).

Пример: `run_tests` для EditMode, при падении `get_profiler_hotspots` в Play Mode, `set_settings` для качества, `build_player` под Windows в `Builds/Win`.

Сцены: `list_scenes`, `open_scene`, `create_scene`, `close_scene`, `set_active_scene`. Объекты: `duplicate_game_objects`,
`update_game_objects`, `set_selection`.

Чтение ассетов (`ReadOnly`): `find_assets`, `get_asset`, `get_asset_dependencies`, `get_asset_references`,
`find_unused_assets`. Изменение ассетов (`AssetWrite`, только Edit Mode): `create_folder`, `import_asset`, `create_asset`,
`copy_asset`, `move_asset`, `delete_assets`, `set_asset_properties`, `set_import_settings`. Файлы возвращает `undo_operation`,
с прежними guid. `delete_assets` отказывает с `ASSET_IN_USE` и списком мест, пока нет `force`.

Спрайты (`AssetWrite`, только Edit Mode; подробности — [docs/tilemap.md](docs/tilemap.md), раздел «Листы спрайтов и Sprite Atlas»): `slice_sprite_sheet` режет картинку по сетке или по прозрачности,
спрайты с прежними именами сохраняют ссылки; `create_sprite_atlas` собирает `.spriteatlasv2` (нужен упаковщик Sprite Atlas V2).

Префабы: `create_prefab`, `create_prefab_variant`, `apply_prefab_overrides` (`AssetWrite`); `instantiate_prefab`
(`SceneWrite`); `revert_prefab_overrides`, `unpack_prefab` (`SceneWrite`, Edit Mode); `get_prefab_overrides` (`ReadOnly`).
Объекты и компоненты внутри префаба меняют те же инструменты, что и в сцене: ссылка `Assets/E.prefab#/E/Weapon`.
Файл префаба при этом требует `AssetWrite`.

Анимация (категория `Animation`, подробности и примеры — [docs/animation.md](docs/animation.md)):
`create_animation_clip`, `update_animation_clip`, `apply_animator_controller` (`AssetWrite`, Edit Mode); `set_animator` (`SceneWrite`, Edit Mode);
`get_animation_clip`, `get_animator_controller` (`ReadOnly`); `validate_animation`, `preview_animation` (`ReadOnly`, Edit Mode; нужна графика).
`create_directional_animations` (`AssetWrite`, Edit Mode) делает клипы спрайтов на 4 или 8 направлений и контроллер с blend tree за один вызов.
Контроллер описывается целиком одним вызовом и применяется как разница. Клипы моделей (`.fbx`) читаются, но не меняются (`CLIP_READ_ONLY`): `source` у `create_animation_clip` делает изменяемую копию.
Пример: `create_animation_clip`, `apply_animator_controller`, `set_animator`, `validate_animation`, затем `preview_animation`.

Скрипты и типы: `create_script`, `edit_script` (`ScriptWrite`, Edit Mode); `attach_script` (`SceneWrite`, Edit Mode; если скрипт
ещё не скомпилирован, то и `ScriptWrite`); `find_types`, `get_type_info` (`ReadOnly`). Меню: `list_menu_items` (`ReadOnly`), `execute_menu_item` (`Administrative`).

Уровни по коду: `open_scene`, `close_scene`, `set_active_scene` — `SceneWrite` (Edit Mode), `create_scene` — `AssetWrite`.
Если нужен файл `.cs` или `.dll`, `import_asset`, `copy_asset`, `move_asset` и `delete_assets` ещё требуют `ScriptWrite`.
Пример: `create_script`, затем `attach_script` с `target` и путём файла: он дождётся компиляции или назовёт её ошибки.
Файл, который агент записал на диск сам и которого Unity ещё не видела, `attach_script` сначала импортирует.

Пример из пакета (Samples~/CustomTool): `generate_forest`. Схемы и описания параметров агент берёт из списка
инструментов MCP. Объект указывается параметром `target`: `id`, путь `/Root/Child` (с индексом `/Root/Child[1]`),
путь ассета `Assets/...` или `GlobalObjectId_V1-...`. `id` действует до перезагрузки сцены. Если в ответе нет пути, берите `id`.
Правила путей: [docs/protocol.md](docs/protocol.md), раздел «Ссылки на объекты».

Ландшафт (категория `Terrain`, Edit Mode; подробности и пример острова с горой — [docs/terrain.md](docs/terrain.md)):
`create_terrain`, `sculpt_terrain`, `set_terrain_layers`, `paint_terrain`, `scatter_trees`, `scatter_details`, `clear_vegetation` (`AssetWrite`),
`place_on_terrain` (`SceneWrite`), `get_terrain_info`, `analyze_terrain`, `sample_terrain` (`ReadOnly`). Тот же seed даёт тот же рельеф и лес; файл данных возвращает `undo_operation`.
Пример: `create_terrain`, `sculpt_terrain` (гора, площадка), `set_terrain_layers`, `paint_terrain` (трава на пологом, камень на крутом), `scatter_trees`, `analyze_terrain`.

Материалы, свет, камеры, физика и навигация (категории `Rendering`, `Physics`, `Navigation`; доступ в скобках; подробности — [docs/rendering.md](docs/rendering.md)):

- материалы: `get_render_pipeline`, `get_shader_properties` (`ReadOnly`), `create_material`, `set_material` (`AssetWrite`), `assign_material` (`SceneWrite`);
- свет и камеры: `set_light`, `set_environment`, `set_camera` (`SceneWrite`), `bake_lighting` (`AssetWrite`);
- физика: `add_collider`, `set_rigidbody`, `settle_physics` (`SceneWrite`), `physics_query`, `simulate_physics` (`ReadOnly`), `set_layer_collisions` (`ProjectSettingsWrite`);
- навигация: `bake_navmesh` (`AssetWrite`, только с пакетом `com.unity.ai.navigation`), `find_nav_path` (`ReadOnly`), `set_nav_agent` (`SceneWrite`).

Пример: `create_material` с `surface`, `assign_material`, `add_collider`, `set_rigidbody`, `simulate_physics`, `bake_navmesh`, `find_nav_path`.

Плитки для 2D-уровней (категория `Tilemap`; подробности — [docs/tilemap.md](docs/tilemap.md)):
`create_tilemap` (сетка прямоугольная или изометрическая, с высотой), `paint_tiles` (`SceneWrite`), `create_tiles` (`AssetWrite`), `get_tilemap` (`ReadOnly`, карта символами),
`find_tile_path` (`ReadOnly`, путь по клеткам), `create_rule_tile` (`AssetWrite`, только с пакетом `com.unity.2d.tilemap.extras`).
Порядок отрисовки 2D читает `get_draw_order` (категория `Rendering`, `ReadOnly`); Sorting Layers добавляет `set_settings` (`addSortingLayers`).
Пример: `create_tiles`, `create_tilemap` с `collider: composite`, `paint_tiles` (рамка и заливка), `get_tilemap`.

Звук и частицы (подробности — [docs/rendering.md](docs/rendering.md), проверка звука в игре — [docs/playtest.md](docs/playtest.md)):

- звук (категория `Audio`): `set_audio_source` (`SceneWrite`, Edit Mode), `get_audio_state` (`ReadOnly`, Play Mode);
- частицы (категория `Rendering`, Edit Mode): `create_particle_effect` (`SceneWrite`), `capture_particles` (`ReadOnly`; нужна графика).

Пример: `create_particle_effect` с `preset: sparks`, `capture_particles`; `set_audio_source`, `enter_play_mode`, `get_audio_state`.

Таблицы данных (категория `Asset`; подробности и пример — [docs/data-tables.md](docs/data-tables.md)):
`import_data_table` (`AssetWrite`, Edit Mode) создаёт и обновляет ассеты `ScriptableObject` из CSV или JSON, по одному на строку; `export_data_table` (`AssetWrite`, Edit Mode)
выгружает их обратно в таблицу; `check_data_references` (`ReadOnly`) находит пустые и битые ссылки.
Пример: `export_data_table` с `path`, правка таблицы, `import_data_table` с `validateOnly`, затем без него.

Свои инструменты: [docs/custom-tools.md](docs/custom-tools.md).

## Файлы и журналы

- `%LOCALAPPDATA%/Playwarden/instances` — файл на каждый запущенный редактор (порт, токен). Сервер читает их.
  Файл с токеном даёт доступ к редактору: не публикуйте его.
- `%LOCALAPPDATA%/Playwarden/logs` — журналы сервера, хранятся около 20 последних. Сервер пишет и в stderr, stdout занят протоколом.
- `%LOCALAPPDATA%/Playwarden/manifests` — последний список инструментов по проектам.
- `<проект>/Library/Playwarden/journal.jsonl` — журнал команд (ротация при 5 МБ, хранится один прошлый файл). В нём аргументы и ответы команд, в том числе тексты сохранений и значения
  `PlayerPrefs` из `get_save_data` и `set_save_data`: не публикуйте.
- `<проект>/Library/Playwarden/Recordings/<name>` — записи ввода (`replay_input`): в сборку игры и в контроль версий не попадают.
  В них всё, что набрано в игре, в том числе пароли в её полях: не публикуйте. Сами не удаляются (до 64 МБ каждая), удаляет `delete_input_recording`.
- `<проект>/Library/Playwarden/SaveSnapshots/<id>` — снимки сохранений: копии файлов и значения `PlayerPrefs`. В них могут быть личные данные и токены: не публикуйте.
  Сами не удаляются, удаляет `delete_save_snapshot`; вместе с `Library` пропадут и они.
- `<проект>/Library/Playwarden/backups/<requestId>` — копии файлов для отмены. Здесь же файлы `*.replaced`:
  чужие версии, которые заменила отмена. Всё это удаляется, когда журнал забывает команду.

Сбои моста в консоли Unity начинаются с `[Playwarden]`.

## Сборка и тесты

```powershell
dotnet build Playwarden.sln
dotnet test Playwarden.sln
dotnet format Playwarden.sln --verify-no-changes
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -TimeoutMinutes 60
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Filter ИмяТеста -Windowed
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Quick
dotnet test tests/Playwarden.E2E
powershell -NoProfile -ExecutionPolicy Bypass -File tools/check-unity-compile.ps1
```

- `check-unity-compile.ps1` компилирует сборки пакета компилятором Unity без запуска редактора (около 25 с; `-Assembly <имя>` — одну сборку и те,
  что от неё зависят). Параметры он берёт из последней компиляции Unity в `unity/TestProject/Library`, поэтому новую сборку или новый пакет не видит.
  Тесты он не заменяет.
- `test-unity.ps1` берёт Unity из `UNITY_EDITOR_PATH` или из Unity Hub по версии проекта. Коды возврата: 0 — упавших
  нет, 1 — есть упавшие или без результата (inconclusive), 2 — тесты не запустились (в том числе ни одного теста).
  Пропущенные тесты скрипт выводит с причинами, код они не меняют. Логи и XML — в `artifacts/`; копии после неудачного прогона
  (и E2E) — в `artifacts/failed/`, хранится 10 последних. Не публикуйте их: в журнале может быть токен Unity Hub.
- `-Quick` — без категории `Slow` и тестов `[Explicit]`, с `-Filter` — пересечение; перед завершением работы нужен полный прогон.
  Полный прогон EditMode идёт 26–30 минут, а по умолчанию скрипт снимает Unity через 30: задавайте `-TimeoutMinutes 60`.
  Класс тестов, который идёт дольше 15 с, пишет `.cs` или запускает компиляцию, помечается `[Category("Slow")]`.
- `-Desktop <номер>` или переменная `PWD_TEST_DESKTOP` — виртуальный рабочий стол Windows для окон тестовой Unity (параметр важнее,
  `0` — не переносить; E2E читают переменную). Переменную можно задать для всей машины: окна переносятся только в прогоне
  скрипта и E2E, открытый вручную проект их не трогает.
- `-Windowed` запускает редактор с окном. Для полного прогона он не нужен: два теста снимков пропускаются, если открыто
  окно Scene или Game.
- `tests/Playwarden.E2E` не входит в решение. Нужен закрытый `unity/TestProject`. Это 48 тестов, они идут
  около 6 минут. Прогон падает и тогда, когда Unity не закрылась сама. Тесты открывают окно Unity и могут ненадолго
  увести фокус на рабочий стол. Не щёлкайте по окну Unity, пока они идут: иначе упадёт проверка ответа без фокуса. Картинки — `artifacts/e2e-*.png`.
- PlayMode-тестов нет: игру проверяют сквозные тесты, в том числе без перезагрузки домена.
- Нужна лицензия Unity: войдите в Unity Hub.

Документация: [docs/architecture.md](docs/architecture.md), [docs/protocol.md](docs/protocol.md), [docs/undo-and-checkpoints.md](docs/undo-and-checkpoints.md),
[docs/custom-tools.md](docs/custom-tools.md), [docs/rendering.md](docs/rendering.md), [docs/tilemap.md](docs/tilemap.md), [docs/data-tables.md](docs/data-tables.md), [docs/adr/0001-transport-and-topology.md](docs/adr/0001-transport-and-topology.md).
Для разработчиков и агентов: [CLAUDE.md](CLAUDE.md).

## Лицензия

[MIT](LICENSE).

Playwarden is not sponsored by or affiliated with Unity Technologies or its affiliates. Unity is a trademark or registered trademark of
Unity Technologies or its affiliates in the U.S. and elsewhere.
