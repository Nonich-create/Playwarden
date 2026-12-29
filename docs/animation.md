# Клипы и Animator

Категория `Animation`. Claude делает клип, описывает автомат состояний целиком, назначает его объекту и смотрит анимацию без запуска игры.
Схемы и параметры агент берёт из списка инструментов MCP.

## Инструменты

| Задача | Инструмент | Доступ | Режим |
|---|---|---|---|
| Создать клип | `create_animation_clip` | `AssetWrite` | Edit |
| Изменить клип | `update_animation_clip` | `AssetWrite` | Edit |
| Прочитать клип | `get_animation_clip` | `ReadOnly` | любой |
| Создать или изменить контроллер | `apply_animator_controller` | `AssetWrite` | Edit |
| Прочитать контроллер | `get_animator_controller` | `ReadOnly` | любой |
| Дать объекту Animator, контроллер, аватар | `set_animator` | `SceneWrite` | Edit |
| Проверить анимацию объекта | `validate_animation` | `ReadOnly` | Edit |
| Увидеть клип кадрами | `preview_animation` | `ReadOnly` | Edit |
| Клипы и контроллер персонажа на 4 или 8 направлений | `create_directional_animations` | `AssetWrite` | Edit |

## Клипы

Клип описывается дорожками: `{path, component, property, keys[{time, value, tangent}]}`. `path` считается от объекта с `Animator`
(`target`); пустой — сам объект. `tangent` — как значение идёт от этого ключа к следующему: `auto`, `linear`, `constant`; у последнего
ключа он ничего не значит. `Transform`: `position.x|y|z`, `rotation.x|y|z` (градусы), `scale.x|y|z`. Дорожка спрайтов: `SpriteRenderer`, `m_Sprite`, значение ключа — ссылка на спрайт (`Assets/Sheet.png#Sheet_2` для листа).
`events[]`: `{time, function, argument, optional}`; переданный список заменяет прежний, пустой убирает все. `argument` — строка, число,
`{"object": "Assets/Step.wav"}` для ассета или несколько значений сразу: `{string, int, float, object}`. `optional: true` — не ошибка, если метода нет.
Событие позже последнего ключа удлиняет клип, ответ предупреждает об этом.

Оси `position`, `rotation` и `scale` Unity анимирует только втроём: без дорожки ось падает в 0 (у `scale` — в 1). Поэтому недостающие оси
получают дорожку с нынешним значением `target`, и ответ называет их. Кривые поворота — одна группа, в каком бы виде они ни были записаны:
три оси `rotation` заменяют кватернион, одна или две отклоняются (иначе пропало бы остальное движение). `removeTracks` принимает
`property: "rotation"` — убрать весь поворот. `position`, `rotation`, `scale` у `RectTransform` — те же дорожки, что у `Transform`, под ним они и пишутся: кривые `position.x|y`
под именем `RectTransform` Unity не проигрывает.

Каждая дорожка проверяется по `target`: Unity молча игнорирует неверный путь или свойство, а здесь вызов падает и называет существующие имена.
Дорожка, которая кончается раньше длины клипа, держит последнее значение. Занятый путь — `ASSET_EXISTS`. Клип внутри модели (`.fbx`)
читается (`Assets/Models/Hero.fbx#Run`), но не меняется: `CLIP_READ_ONLY`. Его копию делает `create_animation_clip` с `source`: копируются все
кривые, события, настройки и частота кадров, `tracks` применяются поверх, `events` заменяют скопированные.
`get_animation_clip` принимает `root` и помечает дорожки, которые на нём ничего не делают (`problem`); дорожки листаются через `limit` и `cursor`.
Дорожка показывает до 200 ключей; при `keysTruncated` следующие читаются с `firstKey: 200`. Кватернионы и ключи с `tangent: free` обратно
не записать, их переносит только `source`.

Если в клипе или контроллере есть несохранённая работа пользователя, инструмент сначала сохраняет её. Когда Unity сохранить не дала
(система контроля версий, скрипт проекта), вызов отклоняется (`WRONG_EDITOR_STATE`) и ничего не меняет.

Пример:

```json
{ "tool": "create_animation_clip",
  "path": "Assets/Anim/Bob.anim", "target": "/Hero", "length": 1, "loop": true,
  "tracks": [ { "path": "Body", "component": "Transform", "property": "position.y",
                "keys": [ {"time": 0, "value": 0}, {"time": 0.5, "value": 0.2}, {"time": 1, "value": 0} ] } ],
  "events": [ { "time": 0.5, "function": "Step" } ] }
```

## Контроллер

`apply_animator_controller(path, spec, removeMissing)` описывает весь граф одним вызовом. Описание сравнивается с контроллером, меняется только
отличие: тот же вызов дважды ничего не меняет, ручные правки и расстановка узлов сохраняются (новые состояния кладутся по сетке, старые
не двигаются). Параметры, слои и состояния ищутся по имени, переходы — по `from`, `to` и порядку в паре. Всё проверяется до первой
правки: после ошибки ничего не изменено. То, что совпадает с контроллером, проходит всегда, даже если создать такое нельзя (пустой Blend Tree,
имя с точкой или пробелом на краю, клип Legacy). Ответ: `added[]`, `changed[]`, `removed[]`, `unmatched[]`.

Порядок переходов — это порядок их проверки в Unity. Новый переход встаёт перед следующим из описания, который уже есть, а без такого — в конец;
взаимный порядок прежних меняется, только если его меняет описание (`transitionOrder` в `changed[]`).

- Параметр: `{name, type: float|int|bool|trigger, default}`.
- Слой: `{name, weight, blending, mask, states[], transitions[]}`.
- Состояние: `{name, motion | blendTree, speed, isDefault}`. `blendTree`: `{type: 1D|2DSimple|2DFreeform|2DCartesian, parameters[], children[{motion, threshold | position}]}`.
- Переход: `{from, to, conditions[{parameter, op, value}], hasExitTime, exitTime, duration, fixedDuration, canTransitionToSelf}`;
  `from` принимает `Any` и `Entry`, `to` — `Exit`. `op`: `if`, `ifNot` (bool, trigger), `greater`, `less` (float, int), `equals`, `notEqual` (int).
- Незаданное при создании: `weight = 1`, `speed = 1`, `hasExitTime = false`, `exitTime = 1`, `duration = 0.25`, `canTransitionToSelf = false`.
  При обновлении незаданное не меняется. Для спрайтов ставьте `duration = 0`: их нельзя смешивать.
- Лишнее остаётся и попадает в `unmatched[]`, пока не задан `removeMissing`. При непустом `unsupported[]` контроллера `removeMissing` отклоняется.
- `get_animator_controller` отдаёт то же описание и `unsupported[]`: вложенные автоматы, `Direct`, синхронные слои, `StateMachineBehaviour`.
  Применение оставляет это как есть. Параметр `layer` сокращает ответ одним слоем.
- `notDescribed[]` — настройки, для которых в описании нет поля и которые отличаются от значений Unity: параметры скорости, времени, `mirror` и
  `cycleOffset` состояния, `writeDefaultValues`, `footIK`, `tag`; `offset`, `interruptionSource`, `mute`, `solo` перехода; `timeScale`, `mirror`,
  `cycleOffset` ребёнка Blend Tree; `ikPass` слоя. Применение их сохраняет, `removeMissing` они не мешают.
- Удалённые части уходят из файла вторым сохранением. Если Unity его не дала, `note` говорит об этом: части уйдут при следующем сохранении,
  а отмена попросит `includeLater`.

Пример (идёт и в обратную сторону: `get_animator_controller` отвечает в этой же форме):

```json
{ "tool": "apply_animator_controller", "path": "Assets/Anim/Hero.controller",
  "spec": {
    "parameters": [ {"name": "Speed", "type": "float"}, {"name": "Jump", "type": "trigger"} ],
    "layers": [ {
      "name": "Base",
      "states": [
        { "name": "Idle", "motion": "Assets/Anim/Idle.anim", "isDefault": true },
        { "name": "Move", "blendTree": { "type": "1D", "parameters": ["Speed"],
            "children": [ {"motion": "Assets/Anim/Walk.anim", "threshold": 0}, {"motion": "Assets/Anim/Run.anim", "threshold": 3} ] } },
        { "name": "Jump", "motion": "Assets/Anim/Jump.anim" } ],
      "transitions": [
        { "from": "Idle", "to": "Move", "conditions": [ {"parameter": "Speed", "op": "greater", "value": 0.1} ] },
        { "from": "Move", "to": "Idle", "conditions": [ {"parameter": "Speed", "op": "less", "value": 0.1} ] },
        { "from": "Any",  "to": "Jump", "conditions": [ {"parameter": "Jump", "op": "if"} ] },
        { "from": "Jump", "to": "Idle", "hasExitTime": true, "exitTime": 0.9 } ] } ] } }
```

Затем `set_animator` с `target`, `controller` и (для гуманоида) `avatar`: добавит `Animator`, если его нет; пустая строка убирает контроллер или аватар.
Принимает объект сцены или место внутри префаба (`Assets/Hero.prefab#/Hero`). Контроллер может быть `AnimatorOverrideController`.

## Анимации по направлениям

`create_directional_animations(folder, controller, directions, actions, frameRate?)` делает набор 2D-персонажа за один вызов. Кадры — спрайты
(лист режет `slice_sprite_sheet`, см. [docs/tilemap.md](tilemap.md), раздел «Листы спрайтов и Sprite Atlas»).

- `directions`: `4` (`S`, `W`, `N`, `E`) или `8` (`S`, `SW`, `W`, `NW`, `N`, `NE`, `E`, `SE`).
- `actions[]`: `{name, loop?, frames}`; `frames` — для каждого направления список спрайтов по порядку показа. `loop` по умолчанию `false`,
  `frameRate` — 12 кадров в секунду на все клипы.
- Клипы `<folder>/<action>_<направление>.anim` меняют `m_Sprite` у `SpriteRenderer` объекта, на котором стоит `Animator`.
- Контроллер: параметры `DirX`, `DirY` (float) и `Action` (int); на действие — состояние с blend tree `2DSimple`; первое действие — состояние по
  умолчанию; переход из `Any` при `Action == i` (номер в `actions`, с 0), длительность 0, без перехода в себя.
- Точки blend tree: `S (0, -1)`, `W (-1, 0)`, `N (0, 1)`, `E (1, 0)`, диагонали — `±0.707`.

Всё проверяется до первого файла: у действия есть каждое направление и хотя бы один кадр, пути свободны (`ASSET_EXISTS`), папки существуют.
Имя действия — без точек, косой черты и пробелов по краям, не `Any`, `Entry`, `Exit`; имена, различающиеся только регистром, и лишние
направления отклоняются. Существующие файлы не меняются: изменить готовый набор — `update_animation_clip` и `apply_animator_controller`.

```json
{ "tool": "create_directional_animations",
  "folder": "Assets/Anim/Hero", "controller": "Assets/Anim/Hero/Hero.controller", "directions": 4,
  "actions": [ { "name": "Walk", "loop": true, "frames": {
    "S": ["Assets/Art/Hero.png#Hero_0", "Assets/Art/Hero.png#Hero_1"], "W": ["Assets/Art/Hero.png#Hero_2"],
    "N": ["Assets/Art/Hero.png#Hero_3"], "E": ["Assets/Art/Hero.png#Hero_4"] } } ] }
```

Затем `set_animator` объекту со `SpriteRenderer` и `validate_animation`. Игра задаёт `DirX`, `DirY` и `Action` сама. `DirX = DirY = 0` (так контроллер и
начинает) — не направление: какой кадр покажет Unity, не определено. Поэтому игра задаёт направление сразу и, когда персонаж остановился, оставляет последнее, а не
передаёт нулевой вектор движения. При 4 направлениях так же не определена точная диагональ.

## Проверка и просмотр

`validate_animation(target)` берёт контроллер из `Animator` объекта и находит то, о чём Unity молчит. Каждая находка называет, что делать:

| Код | Что значит |
|---|---|
| `MISSING_BINDING` | у дорожки клипа нет объекта, компонента или свойства |
| `UNREACHABLE_STATE` | в состояние ничего не ведёт |
| `MISSING_MOTION` | у состояния или ребёнка Blend Tree нет клипа |
| `UNKNOWN_PARAMETER` | переход, состояние или Blend Tree берёт параметр, которого нет в контроллере |

Валидатор идёт по override-контроллерам и синхронным слоям. Дорожки гуманоидных клипов не проверяются (они называют мышцы), ответ говорит об этом.
Находки листаются через `limit` и `cursor`.

`preview_animation(target, clip, times[], camera, maxSize)` кладёт объект в позу клипа в режиме анимации редактора, снимает от 1 до 9 моментов
(по умолчанию 6 по всей длине) и возвращает сетку с подписями времени. Сцена не меняется, объект возвращается на место. Без `camera`
временная камера смотрит спереди (спрайт) или с угла (модель), не двигается между моментами и рисует только `target`: стена перед ним не мешает.
Камера сцены (`camera`) рисует всё, что видит. `maxSize` — 64..2048, длинная сторона картинки.

Не поддерживается: объект в Prefab Mode и файл префаба (поставьте экземпляр в сцену); клип со спрайтами у объекта без `Animator`
(`set_animator`); окно Animation в режиме записи или просмотра (режим анимации один на редактор). Нужна графика: в `-batchmode -nographics`
картинки нет.

## Не поддерживается

Timeline и Cinemachine, скелет, веса и ретаргетинг моделей, запись анимации с движений в сцене, обратная кинематика.
Вложенные автоматы, Blend Tree типа `Direct`, синхронные слои и `StateMachineBehaviour` описание не создаёт и не меняет.

## Что не проверено

Клипы гуманоидов на настоящей модели; просмотр в SRP-проекте; отказ сохранения из-за настоящей системы контроля версий (в тестах — `OnWillSaveAssets`).
Имя объекта с косой чертой Unity проигрывает только при `Animator` на корне. `create_directional_animations`: тесты Unity написаны, но не запускались;
настоящий персонаж в игре.
