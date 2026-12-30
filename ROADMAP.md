# Дорожная карта

Планы лежат в `docs/plans`. Этот файл — их список; отдельного `TASKS.md` нет.

## Сделано

- [20261217-01-core-mvp](docs/plans/20261217-01-core-mvp.md) — ядро, SDK, сервер, инструменты сцены, компонентов и редактора, E2E.
  Остались пункты проверки, которые делает человек (см. раздел «Post-Completion» плана).

- [20261217-02-assets-prefabs-scripts](docs/plans/20261217-02-assets-prefabs-scripts.md) — сцены, ассеты, настройки импорта,
  префабы, скрипты. Скрипт с настоящими ошибками компиляции проверен только имитацией.
- [20261217-03-playtest](docs/plans/20261217-03-playtest.md) — время, состояние, имитация ввода, снимки с интерфейсом, клик по UI в Play Mode.
  Проверка на настоящей Match3Game осталась (раздел «Post-Completion» плана).
- [20261217-06-ui](docs/plans/20261217-06-ui.md) — интерфейс: uGUI с TextMeshPro и UI Toolkit, снимок и проверка раскладки ([docs/ui.md](docs/ui.md)).
  Не проверено: Render Pipeline, Canvas в режимах Screen Space Camera и World Space.
- [20261217-07-animation](docs/plans/20261217-07-animation.md) — клипы, контроллер Animator одним описанием, проверка и покадровый просмотр
  ([docs/animation.md](docs/animation.md)). Не проверено: клипы гуманоидов на настоящей модели, SRP-проект.
- [20261217-04-change-control](docs/plans/20261217-04-change-control.md) — история изменений, контрольные точки, пакетное выполнение с пробным прогоном,
  выполнение C# и окно плагина с аварийной остановкой ([docs/undo-and-checkpoints.md](docs/undo-and-checkpoints.md)). Не проверено: светлая тема окна, мост из git,
  проект с тысячами крупных файлов (создание и восстановление точки там долгие).

- [20261217-05-project-ops](docs/plans/20261217-05-project-ops.md) — тесты проекта, профайлер, настройки, пакеты, сборка, запуск редактора.
  Не проверено: сборка WebGL, смена платформы, настоящий Build Profile, время GPU, macOS и Linux, открытие настоящего проекта; числа профайлера — редактора.
- [20261217-08-rendering-physics-nav](docs/plans/20261217-08-rendering-physics-nav.md) — материалы, свет, камеры, физика, NavMesh ([docs/rendering.md](docs/rendering.md)).
  Не проверено: HDRP, настоящая 2D-игра на URP.
- [20261217-09-terrain](docs/plans/20261217-09-terrain.md) — ландшафт по описанию: рельеф, раскраска, деревья и трава, анализ ([docs/terrain.md](docs/terrain.md)).
  Не проверено: URP и HDRP, деревья из настоящих моделей, сборка игры с ландшафтом, кисть в руках человека одновременно с командой.
- [20261225-03-audio-particles](docs/plans/completed/20261225-03-audio-particles.md) — источник звука, что звучит в игре, эффекты частиц по заготовкам и их снимки
  ([docs/rendering.md](docs/rendering.md), [docs/playtest.md](docs/playtest.md)). Не проверено: HDRP, настоящая игра.
- [20261225-04-tilemap](docs/plans/completed/20261225-04-tilemap.md) — плитки для 2D-уровней: карта с коллайдером, плитки из спрайтов, рисование, карта символами,
  Rule Tile с пакетом Extras ([docs/tilemap.md](docs/tilemap.md)). Не проверено: настоящая 2D-игра (раздел «Post-Completion» плана).
- [20261225-05-data-tables](docs/plans/completed/20261225-05-data-tables.md) — ассеты `ScriptableObject` из таблицы CSV или JSON и обратно, поиск пустых и битых ссылок
  ([docs/data-tables.md](docs/data-tables.md)). Не проверено: настоящая таблица баланса (раздел «Post-Completion» плана).
- [20261225-06-input-recording](docs/plans/completed/20261225-06-input-recording.md) — запись ввода человека и сценариев агента и их повтор с паузами, значениями и снимками
  ([docs/playtest.md](docs/playtest.md)). Не проверено: настоящие устройства в руках человека (раздел «Post-Completion» плана).
- [20261226-01-game-commands](docs/plans/completed/20261226-01-game-commands.md) — методы, которые игра пометила атрибутом `AgentCommandAttribute`, агент видит и вызывает в Play Mode
  без `execute_csharp` ([docs/playtest.md](docs/playtest.md)). Не проверено: настоящая игра.
- [20261226-02-save-data](docs/plans/completed/20261226-02-save-data.md) — сохранения игры: чтение, правка, снимок и возврат файлов `persistentDataPath` и `PlayerPrefs`
  ([docs/playtest.md](docs/playtest.md)). Проверено на ключах настоящей игры в Windows; macOS не проверена.
- [20261226-03-isometric-tilemap](docs/plans/completed/20261226-03-isometric-tilemap.md) — изометрические карты плиток с высотой, Sorting Layers и порядок отрисовки, путь по клеткам
  ([docs/tilemap.md](docs/tilemap.md)). Изометрия в настоящей 2D-игре не проверена.
- [20261226-04-sprite-sheets](docs/plans/completed/20261226-04-sprite-sheets.md) — нарезка листов спрайтов, Sprite Atlas, клипы на 4 или 8 направлений с контроллером
  ([docs/tilemap.md](docs/tilemap.md), [docs/animation.md](docs/animation.md)). Настоящий лист персонажа и атлас в сборке игры не проверены.

## В планах

| План | О чём |
|---|---|
| [20261226-05-localization](docs/plans/20261226-05-localization.md) | Локализация: таблицы строк, язык игры и глифы шрифтов. Сделана проверка глифов (`check_font_glyphs`); таблицы и язык ждут сеанса Unity: пакет `com.unity.localization` ставит только редактор |
| [20261226-06-font-assets](docs/plans/20261226-06-font-assets.md) | Сборка Font Asset TextMeshPro с нужными символами и подключение запасным шрифтом |
| [20261226-07-external-import](docs/plans/20261226-07-external-import.md) | Импорт файла с диска сразу с настройками импорта и замена файла с сохранением ссылок |
| [20261226-08-input-actions](docs/plans/20261226-08-input-actions.md) | Карты действий Input System: чтение и запись `.inputactions` |
| [20261226-09-snapshot-compare](docs/plans/20261226-09-snapshot-compare.md) | Сравнение снимков с эталоном: что изменилось и где |
| [20261226-10-cinemachine](docs/plans/20261226-10-cinemachine.md) | Камера Cinemachine, следящая за героем; нужен пакет `com.unity.cinemachine` 3.1.8 |
| [20261226-11a-physics-2d](docs/plans/20261226-11a-physics-2d.md) | 2D-физика: капсула, коллайдер готовой карты плиток, составной коллайдер, параметры тела, запросы |
| [20261226-11b-light-2d](docs/plans/20261226-11b-light-2d.md) | 2D-свет: слои и форма света, тени, что освещает каждый слой |
| [20261226-12-balance-runs](docs/plans/20261226-12-balance-runs.md) | Серии прогонов для баланса поверх команд игры |
| [20261226-13-build-size-report](docs/plans/20261226-13-build-size-report.md) | Отчёт о размере сборки по ассетам, типам и сценам |
| [20261226-14-audio-mixer](docs/plans/20261226-14-audio-mixer.md) | Audio Mixer: группы, снимки, вынесенные параметры |
| [20261226-15-timeline](docs/plans/20261226-15-timeline.md) | Timeline: катсцены по описанию; нужен пакет `com.unity.timeline` |

## Идеи без плана

- Скрыть тестовые инструменты от агентов (в списке TestProject они есть).
- Удобство по итогам проверки на Match3Game: показывать в `get_editor_status` игру и несохранённые сцены; одинаковый список
  компонентов во всех инструментах (сейчас Transform есть только в `get_components`); назвать счётчики консоли так, чтобы было
  видно, что они считаются без фильтра; пояснить, что `playMode` — режим до команды.
- Повтор (redo): сейчас шаг повторяют теми же командами.
- Набор групп «ядро» по умолчанию (`--tool-groups`): выбрать по данным `get_tool_usage` после работы над настоящей игрой. Сейчас по умолчанию видны все группы.
- Счётчики `get_tool_usage` живут, пока жив журнал (два файла по 5 МБ); отказы до запуска инструмента (`INVALID_ARGUMENTS`, `ACCESS_DENIED`) и шаги `execute_batch` не считаются: инструмент, который зовут в основном
  в пакетах, выглядит ненужным.
- Разобраться с размером exe при `--self-contained false` (см. README.ru.md, раздел «Публикация сервера»).
- Не открывать группу Undo на каждый опрос у долгих пользовательских инструментов, которые ничего не меняют через Undo.
- Упростить журнал команд: держать строки в памяти, а не смещения в файле. Файл ограничен 5 МБ, прошлый тоже.

## Каких документов нет

Раздел 16 `StartPlan.txt` просит больше документов, чем есть. Это сознательный пробел.

- Нет совсем: Vision and Scope, функциональные требования, нефункциональные требования, C4 Component Diagram.
  Требования пока описывает сам `StartPlan.txt`.
- Есть только частично:
  - модель состояний редактора — список состояний в [docs/protocol.md](docs/protocol.md), без переходов;
  - каталог инструментов — список имён в [README.ru.md](README.ru.md), параметры агент берёт из MCP;
  - руководство по тестированию — раздел «Сборка и тесты» в README.ru.md;
  - публичные контракты — [docs/custom-tools.md](docs/custom-tools.md), без полного справочника.

## Не проверено

Две настоящие сессии Claude Code с одним редактором: проверены два клиента MCP в E2E и одна настоящая сессия;
macOS и Linux; настоящий проект с Render Pipeline или UI; HDRP; перекомпиляция в большом проекте; отмена при нескольких открытых сценах;
полностью заполненный диск; снимок Game View при холодном кэше шейдеров;
сборка под WebGL и смена платформы; настоящий Build Profile; время GPU; открытие настоящего проекта; перекомпиляция без перезагрузки домена в настоящем редакторе.
