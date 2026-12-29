# Интерфейс: uGUI и UI Toolkit

Инструменты категории `UI` строят экран одним вызовом, показывают его в нескольких разрешениях и ищут типичные ошибки раскладки.
Все, кроме `check_font_glyphs`, работают только в Edit Mode (`Modes = Edit`). План: [20261217-06-ui](plans/20261217-06-ui.md).

## Инструменты

| Инструмент | Доступ | Что делает |
|---|---|---|
| `build_ui` | `SceneWrite` | Создаёт экран uGUI (Canvas, тексты TextMeshPro) из одного описания, одной группой отмены; `updateExisting` меняет уже созданное |
| `set_rect_transform` | `SceneWrite` | Якоря, смещение, размер и точку опоры элемента; при новом якоре без смещения место на экране сохраняется |
| `add_ui_listener` | `SceneWrite` | Постоянный слушатель `UnityEvent` (`onClick` и другие); повтор даёт `alreadyExists` |
| `get_ui_layout` | `ReadOnly` | Прямоугольники элементов в пикселях экрана (от левого нижнего угла); только uGUI |
| `import_tmp_resources` | `AssetWrite` | Импортирует TMP Essential Resources; нужен после `TMP_RESOURCES_MISSING` |
| `write_ui_document` | `AssetWrite` | Пишет UXML и USS, импортирует их, отдаёт ошибки импортёра (`UXML_INVALID`, файлы возвращаются как были) |
| `create_panel_settings` | `AssetWrite` | Создаёт ассет `PanelSettings` с темой по умолчанию |
| `add_ui_document` | `SceneWrite` | Добавляет на объект `UIDocument` с UXML и `PanelSettings` |
| `capture_ui` | `ReadOnly` | Картинка экрана uGUI или UI Toolkit в заданном разрешении (стороны 16–4096) |
| `validate_ui` | `ReadOnly` | Замечания по 1–10 разрешениям; только uGUI |
| `check_font_glyphs` | `ReadOnly` | Буквы текстов, которых нет в шрифте TextMeshPro; работает в любом режиме |

Замечания `validate_ui`: `OFF_SCREEN`, `OVERLAP`, `TEXT_OVERFLOW`, `NO_EVENT_SYSTEM`, `WRONG_INPUT_MODULE`, `MISSING_FONT`, `ZERO_SIZE`.
Ошибки: `TMP_RESOURCES_MISSING`, `UXML_INVALID`.

Порядок работы: `build_ui` (или `write_ui_document`, `create_panel_settings`, `add_ui_document`), затем `capture_ui` и `validate_ui` на каждом
разрешении, которое есть у игры, затем `add_ui_listener` для кнопок.

## Буквы, которых нет в шрифте

`check_font_glyphs(font, texts)` берёт Font Asset TextMeshPro и строки и отвечает, какие буквы вместо себя покажут квадрат: `missing[]`
(`char`, `code` вида `U+0416`, `count`, `examples`), а также `total`, `dynamic`, `checkedFallbacks` и `note`. Список идёт от частых букв к редким и
листается (`limit`, `cursor`). Вместо `texts` можно дать `table` — имя коллекции таблиц строк (и `locales`), но для этого нужен пакет
`com.unity.localization` и инструменты для него; без них ответ `INVALID_ARGUMENTS`.

Проверяются шрифт, его запасные шрифты, запасные из TMP Settings и шрифт по умолчанию. У динамического шрифта читается и файл-источник:
буква, которой ещё нет в атласе, но есть в файле, не считается пропавшей. Ни один ассет не меняется. Теги rich text и символы, которые рисует
Sprite Asset по умолчанию, не считаются, как и пробелы, управляющие и другие невидимые символы и область частного использования. Эмодзи и символы их блоков ищутся и в запасных ассетах для эмодзи из TMP Settings: знак вроде
`⚠`, который есть только там, TextMeshPro рисует лишь вместе с U+FE0F, а проверка этого не различает. `validate_ui` находит те же буквы (`MISSING_FONT`), но только
в текстах одного экрана, причём у TextMeshPro с выключенным rich text теги для него — обычные буквы. `check_font_glyphs` теги убирает всегда.

Чего проверка не различает:

- латинская вставка в угловых скобках вроде `<name>` выглядит как тег и не проверяется (`<Жук>` и `HP < 50` проверяются);
- Sprite Asset, назначенный самому тексту, не учитывается, только общий из TMP Settings и запасные для эмодзи;
- проверяются буквы, как они написаны: стиль вроде `UpperCase` у статического шрифта может попросить другие;
- символ вне блоков эмодзи, который становится эмодзи только с U+FE0F (например `™`), может числиться пропавшим, хотя запасной для эмодзи его нарисует.

`note` предупреждает о том, чего проверка не знает: файл-источник не читается (тогда считаются только буквы из атласа); у динамического шрифта без
Multi Atlas Textures атлас может заполниться, и буква из файла в него не войдёт (этого не видит и `validate_ui`); шрифт Dynamic OS берёт буквы из шрифтов
устройства, а проверен на этом компьютере.

## Пример: меню uGUI

Без ресурсов TextMeshPro `build_ui` с текстом отвечает `TMP_RESOURCES_MISSING`: сначала вызвать `import_tmp_resources`.
Меню с заголовком, тремя кнопками и списком (один вызов; `undo_operation` отменяет его целиком):

```json
{
  "root": {
    "type": "canvas", "name": "UI",
    "children": [
      {"type": "image", "name": "Back", "anchor": "stretch", "style": {"color": "#203040"}},
      {"type": "text", "name": "Title", "anchor": "topCenter", "offset": [0, -80], "size": [900, 120],
       "text": "Match3", "style": {"fontSize": 80, "alignment": "center", "color": "#FFCC00"}},
      {"type": "button", "name": "Play", "anchor": "topCenter", "offset": [0, -260], "size": [400, 90], "text": "Play"},
      {"type": "button", "name": "Options", "anchor": "topCenter", "offset": [0, -370], "size": [400, 90], "text": "Options"},
      {"type": "button", "name": "Quit", "anchor": "topCenter", "offset": [0, -480], "size": [400, 90], "text": "Quit"},
      {"type": "list", "name": "News", "anchor": "bottomCenter", "offset": [0, 40], "size": [700, 300],
       "layout": {"type": "vertical", "spacing": 6},
       "children": [
         {"type": "text", "name": "Row1", "text": "New levels", "size": [null, 50]},
         {"type": "text", "name": "Row2", "text": "Weekly event", "size": [null, 50]},
         {"type": "text", "name": "Row3", "text": "Patch 1.2", "size": [null, 50]}
       ]}
    ]
  }
}
```

Дети раскладки (строки списка) получают размер, но не якорь и смещение. Дальше:
`capture_ui` с `root` = путь Canvas и `width`/`height` 1920x1080, затем 1080x2400; `validate_ui` с `resolutions`
`[{"width":1920,"height":1080},{"width":1080,"height":2400}]`; `add_ui_listener` с `target` = `/UI/Play`, `event` = `onClick`,
`listener` = объект с нужным компонентом, `method` = имя метода.

## Пример: UI Toolkit

`write_ui_document` с `path` = `Assets/UI/Menu.uxml` и `uss`:

```xml
<ui:UXML xmlns:ui="UnityEngine.UIElements">
    <Style src="Menu.uss"/>
    <ui:VisualElement class="box">
        <ui:Label text="Match3" class="title"/>
        <ui:Button text="Play" class="btn"/>
        <ui:Button text="Quit" class="btn"/>
        <ui:Label text="v1.2" class="corner"/>
    </ui:VisualElement>
</ui:UXML>
```

```css
.box { flex-grow: 1; align-items: center; justify-content: center; background-color: #203040; }
.title { font-size: 64px; color: #FFCC00; margin-bottom: 24px; }
.btn { width: 300px; height: 70px; margin: 6px; }
.corner { position: absolute; right: 12px; bottom: 8px; color: #AABBCC; }
```

Затем `create_panel_settings` (`path` = `Assets/UI/PanelSettings.asset`), `add_ui_document` (`target` = объект сцены,
`uxml` = `Assets/UI/Menu.uxml`, `panelSettings` по желанию) и `capture_ui` с `root` = этот объект.

## Как это устроено и пределы

- Текст всегда TextMeshPro. Ресурсы TMP импортируются отдельным вызовом: они добавляют файлы в проект.
- Снимок и проверка работают с копией, которую собирает `UGuiCopy` в сцене предпросмотра: скрипты игры не запускаются, сцена, её
  флаг изменений и выделение не меняются. Новый вид компонента виден на копии, только если он из uGUI или TextMeshPro. Если интерфейс
  меняют скрипты, нужен снимок Play Mode (`get_game_screenshot`).
- `capture_ui` отказывает для Canvas в режиме World Space; Screen Space Overlay на копии рисуется камерой. Картинка больше 20 МБ уменьшается вдвое.
- `PanelSettings` для снимка копируется и не создаёт файлов темы. Для настоящего ассета `create_panel_settings` Unity сама
  записывает `Assets/UI Toolkit/UnityThemes/UnityDefaultRuntimeTheme.tss`, если темы в проекте ещё нет.
- `capture_ui` рисует вместе все `UIDocument` одной панели. Каждый Canvas рисуется и проверяется отдельно: остальные экраны называет `note`.
- `validate_ui` не считает ошибкой окно над меню и окно с затемнением. `OFF_SCREEN` означает и то, до чего нельзя докрутить список.
- `build_ui`: новый `list` получает отступ 8, если он не задан; содержимое `scrollView` без `layout` растёт до последнего элемента;
  `updateExisting` без `parent` ищет корень только в активной сцене.
- `get_ui_layout`: место выключенных элементов в раскладке Unity не считает, у них `outdated: true`.
- `add_ui_listener` выбирает метод, который берёт значение события, и отказывает, если событие не сохраняется в сцене.
- Файл, открытый в UI Builder с несохранёнными правками, не меняется: `SCENE_DIRTY`. Открытый там UXML нельзя удалить: `ASSET_IN_USE`.
  Иначе Unity показала бы модальное окно, и мост ждал бы ответа человека.
- `get_ui_layout` и `validate_ui` для `UIDocument` отвечают `INVALID_ARGUMENTS`.
- Для кнопок нужен `EventSystem`; в проекте с Input System — `InputSystemUIInputModule` (`validate_ui`: `NO_EVENT_SYSTEM`,
  `WRONG_INPUT_MODULE`). Пакеты uGUI и Input System необязательны: без uGUI инструментов `build_ui` и других uGUI нет.

### Не проверено

Render Pipeline (URP, HDRP); Canvas в режимах Screen Space Camera и World Space; настоящий проект с готовым интерфейсом
(проверка на Match3Game не сделана); импорт TMP Essential Resources в большом проекте; UI Toolkit в 3D-мире; макеты с
собственными шрифтами и динамическими атласами.
