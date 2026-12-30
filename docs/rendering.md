# Материалы, свет, камеры, физика, навигация и сборка уровней

Категории `Rendering`, `Physics` и `Navigation`. Инструменты делают сцену видимой и проходимой и проверяют результат без запуска игры.
`place_along_path` (категория `Scene`) и `create_mesh` (`Asset`) — в разделе «Раскладка вдоль пути и простые сетки».
Значения параметров-перечислений пишутся по имени (`Point`, `Auto`, `Ray`).
Звук (категория `Audio`) и частицы (категория `Rendering`) — в разделе «Звук и частицы».

## Инструменты

| Инструмент | Доступ | Что делает |
|---|---|---|
| `get_render_pipeline` | `ReadOnly` | конвейер (`BuiltIn`, `URP`, `HDRP`, `Custom`), его ассет и рендерер, цветовое пространство, шейдер нового материала |
| `get_shader_properties` | `ReadOnly` | свойства шейдера или материала и какие слова `surface` он понимает |
| `create_material` | `AssetWrite`, Edit Mode | новый `.mat` по пути `path`; `shader`, `surface`, `properties` |
| `set_material` | `AssetWrite`, Edit Mode | меняет `material`: `surface`, `properties`, `changeShared` |
| `assign_material` | `SceneWrite` | ставит материал в слот `slot` рендерера каждого объекта из `targets` |
| `set_light` | `SceneWrite` | меняет свет или создаёт новый: `Directional`, `Point`, `Spot`, `Area`, `Global` (2D) |
| `set_environment` | `SceneWrite`, Edit Mode | `skybox`, `ambient`, `fog`, `sun` активной сцены |
| `bake_lighting` | `AssetWrite` (и `SceneWrite`), Edit Mode | запекает свет единственной открытой сцены, ждёт конца и сохраняет сцену |
| `get_draw_order` | `ReadOnly` | что поверх чего рисуется в 2D; см. [tilemap.md](tilemap.md#слои-и-порядок-отрисовки) |
| `set_camera` | `SceneWrite` | проекция, `fov` или `orthographicSize`, `clipping`, фон, слои, `lookAt`, `frame` |
| `add_collider` | `SceneWrite` | коллайдер по форме объекта; `shape`, `isTrigger`, `physicsMaterial` |
| `set_rigidbody` | `SceneWrite` | `Rigidbody` или `Rigidbody2D`: `mode2D`, `mass`, `isKinematic`, `useGravity`, `constraints` |
| `set_layer_collisions` | `ProjectSettingsWrite`, Edit Mode | какие слои сталкиваются; `pairs`, `mode2D` |
| `physics_query` | `ReadOnly` | `Ray`, `Box`, `Sphere`, `Overlap`, `Ray2D`, `Overlap2D` |
| `simulate_physics` | `ReadOnly`, Edit Mode | где окажутся тела через `seconds`; сцена не меняется |
| `settle_physics` | `SceneWrite`, Edit Mode | то же, но объекты остаются там, где остановились |
| `bake_navmesh` | `AssetWrite` (и `SceneWrite`), Edit Mode | запекает `NavMeshSurface`; нужен пакет `com.unity.ai.navigation` |
| `find_nav_path` | `ReadOnly` | можно ли дойти из `from` в `to` |
| `set_nav_agent` | `SceneWrite` | добавляет и настраивает `NavMeshAgent` |

`ProjectSettingsWrite` по умолчанию выключен (Preferences > Playwarden). `dryRun` есть у `assign_material`, `set_light`, `set_environment`,
`set_camera`, `add_collider`, `set_rigidbody`, `settle_physics` и `set_nav_agent`.

## Раскладка вдоль пути и простые сетки

Инструменты для сборки уровней: бортики, фонари, разметка, рампа, дорога. Оба работают только в Edit Mode и отменяются одним `undo_operation`.

| Инструмент | Доступ | Что делает |
|---|---|---|
| `place_along_path` | `SceneWrite`, есть `dryRun` | копии префаба или примитивы вдоль пути по точкам |
| `create_mesh` | `AssetWrite` (объект в сцене — ещё `SceneWrite`) | ассет `.asset` с сеткой `wedge`, `ribbon` или `cylinder`, по желанию и объект в сцене |

### `place_along_path`

- `points` — точки в мировых координатах (от 2, для замкнутого пути от 3, до 1000; не дальше 1 000 000 м от начала координат). `smooth` строит сглаженную кривую (Catmull-Rom) вместо
  ломаной, `closed` возвращает путь в первую точку. Точки ближе 1 мм склеиваются.
- `spacing` — метры между объектами по длине пути, от 0,1 до 1000. На замкнутом пути шаг подгоняется, чтобы объекты стояли равномерно и без
  двойного на стыке; ответ называет фактический `spacing`.
- Ровно одно из `prefab` (связь с префабом сохраняется) и `primitive` (`Cube`, `Cylinder`, `Sphere`, `Capsule`, `Plane`, `Quad`);
  `size` — только для примитива.
- `side` сдвигает вправо от пути в плоскости XZ, `up` — вверх по миру (оба — до 1 000 000 м; части `size` — больше 0). `align` (по умолчанию) поворачивает ось Z по ходу пути.
- Объекты `<name> 1`, `<name> 2`… идут под `parent` или под новый пустой объект `<name> Path`. Если нужно больше `limit` штук (по умолчанию
  500, максимум 1000), ничего не создаётся. Ответ называет первые 50 объектов, их число и длину пути. `parent` может быть и внутри файла
  префаба: `Assets/Track.prefab#/Track`.

### `create_mesh`

- `wedge` — рампа: `size` {ширина x, высота y, длина z}, подъём от высоты 0 при `z=0` до `size.y` при `z=size.z`, начало координат по
  центру ширины у основания.
- `ribbon` — лента по `points` шириной `width`, лицом вверх (нормали смотрят прямо вверх и на подъёме); `closed` замыкает, `segments` (1–256) делит по ширине на полосы.
  Точек от 2 (для замкнутой от 3) до 1000, ограничения на них те же, что у пути. Поперёк лента горизонтальна; на изломе края сходятся (выступ не
  дальше ширины от точки), а при развороте круче примерно 170° каждый отрезок получает свой торец.
- `cylinder` — стоит на основании в начале координат: `size.x` — диаметр, `size.y` — высота, `segments` — граней (3–256, по умолчанию 16).
- UV — в метрах, делённых на `uvMeters`. Только расширение `.asset`; занятый путь — `ASSET_EXISTS`, папка должна существовать. Размеры — до 10 000 м.
- `createObject` создаёт объект с `MeshFilter`, `MeshRenderer` (материал конвейера по умолчанию) и `MeshCollider`; с ним работают `name`,
  `parent` (и внутри файла префаба) и `position`; без `createObject` они отклоняются. Объект в сцене требует ещё и `SceneWrite`.

```json
place_along_path { "points": [{ "x": 0, "y": 0, "z": 0 }, { "x": 20, "y": 0, "z": 0 }, { "x": 20, "y": 0, "z": 20 }], "spacing": 2, "primitive": "Cube", "size": { "x": 0.3, "y": 0.5, "z": 1 }, "smooth": true, "side": 3 }
create_mesh      { "path": "Assets/Meshes/Ramp.asset", "shape": "Wedge", "size": { "x": 4, "y": 1, "z": 6 }, "createObject": true }
```

## Материалы и `surface`

`surface` описывает вид поверхности словами, одинаковыми для всех конвейеров. Что не задано, не меняется.

| Слово | Значение |
|---|---|
| `color` | `"#3366FF80"` или `{r, g, b, a}` от 0 до 1; умножается на текстуру. Альфа видна только с `transparent` или `alphaClip` |
| `texture` | основная текстура: путь или guid. `SpriteRenderer` показывает картинку своего спрайта, а не её |
| `metallic`, `smoothness` | от 0 до 1; текстура металличности в материале важнее числа (будет предупреждение) |
| `normalMap` | текстура, импортированная как карта нормалей |
| `emission`, `emissionIntensity` | цвет свечения, каким он должен выглядеть, и множитель яркости (только вместе с `emission`) |
| `transparent` | прозрачность по альфе |
| `alphaClip` | порог отсечения пикселей; 0 выключает |
| `tiling` | повторы основной текстуры `{x, y}` |

Точные свойства шейдера задаёт `properties` (`{"_BumpScale": 0.5}`), они важнее слов. Ключевые слова, смешивание и очередь рисования
выводит из свойств сам шейдер (`ValidateMaterial`), вручную их не выставляют. Если значение свойства шейдер после этого пересчитал, ответ это скажет.

Отказы, при которых ничего не меняется:

- у шейдера нет свойства или ничего для слова из `surface` — `SHADER_PROPERTY_MISSING` (Unity молча пропустила бы запись);
- шейдер чужого конвейера — `WRONG_PIPELINE_SHADER` с названием подходящего;
- путь занят — `ASSET_EXISTS`;
- материал нужен нескольким объектам открытых сцен или нескольким файлам — `ASSET_IN_USE`, пока нет `changeShared: true`.

`assign_material` пишет `sharedMaterials`: копий материала в сцене не появляется. Объект внутри префаба (`Assets/E.prefab#/E/Body`) требует ещё `AssetWrite`.

## Поддержка конвейеров

Конвейер берётся у уровня качества, а если там пусто, из настроек Graphics. Пакет моста не зависит от URP и HDRP.

| Конвейер | Шейдер по умолчанию | Что проверено |
|---|---|---|
| Built-in | `Standard` | тесты и снимки |
| URP (Universal Renderer) | `Universal Render Pipeline/Lit` | тесты и снимки в тестовом проекте |
| URP (`Renderer2D`) | спрайтовый (`Universal Render Pipeline/2D/Sprite-Lit-Default`) | тесты и снимки в тестовом проекте |
| HDRP | `HDRP/Lit` | только материалы и определение конвейера, **не проверено**: пакета в тестовом проекте нет |

Если `shader` не задан, берётся шейдер ассета конвейера (в таблице — обычные значения); `Lit`, `Unlit` и `Sprite` называют шейдер текущего конвейера.
2D-рендерер освещает спрайты только `Light2D`; материалы 3D-объектов он рисует без света, об этом говорят `note` и предупреждения.
На настоящей 2D-игре (URP, `Renderer2D`, Linear) проверены `create_particle_effect` и `create_material` со спрайтовым шейдером. Круг частиц (`shape: circle`) в 2D-проекте смотрит на камеру, в остальных лежит на земле.

## Свет и камеры

- `set_light` без `target` создаёт новый объект. При `Renderer2D` это `Light2D` (`Point` или `Global`; `Directional` значит `Global`,
  `Spot` — `Point` с углом, `Area` нет). `Spot` без `spotAngle` получает угол 30°. `Area` освещает только после запекания.
- `set_environment` меняет настройки освещения активной сцены (отмена через Undo); `"none"` убирает `skybox` или `sun`. `skybox` — материал
  со скайбокс-шейдером, а не имя шейдера; `sun` — свет активной сцены, не префаба и не другой открытой сцены.
- `bake_lighting` требует сохранённой сцены (`SCENE_DIRTY`) из проекта, а не из пакета, установленного из другого места. Открыта должна быть
  одна сцена: Unity запекает все открытые сцены вместе и меняет каждую. Инструмент копирует сцену и прежние данные освещения, ждёт до 60 минут
  и в конце сохраняет сцену, найденную по пути, — вместе с тем, что в ней изменили во время запекания; `undo_operation` перед возвратом
  копирует такую сцену и называет копию. Без вести от Unity результатом считаются только данные, записанные после начала. `cancel_operation`
  вызывает `Lightmapping.Cancel`. Свет и объекты должны быть помечены для запекания (`mode` `Baked` или `Mixed`, статичные объекты).
- `set_camera` с `frame` двигает камеру вдоль её взгляда так, чтобы объекты вошли в кадр, ответ `framed` проверяет это.

```json
create_material { "path": "Assets/Materials/Glass.mat", "surface": { "color": "#3366FF80", "transparent": true } }
assign_material { "targets": ["/Window"], "material": "Assets/Materials/Glass.mat" }
set_light       { "type": "Point", "color": "#FFE0B0", "intensity": 3, "range": 8, "position": { "x": 0, "y": 3, "z": 0 } }
set_camera      { "frame": ["/Window"] }
get_scene_screenshot { }
```

## Звук и частицы

| Инструмент | Доступ | Что делает |
|---|---|---|
| `set_audio_source` | `SceneWrite`, Edit Mode, есть `dryRun` | ставит `AudioSource` на объект или меняет имеющийся |
| `get_audio_state` | `ReadOnly`, Play Mode | что звучит в игре; описан в [playtest.md](playtest.md) |
| `create_particle_effect` | `SceneWrite`, Edit Mode, есть `dryRun` | новый объект с `ParticleSystem` из заготовки и значений |
| `capture_particles` | `ReadOnly`, Edit Mode | сетка снимков эффекта в заданные моменты |

### `set_audio_source`

Параметры: `clip` (путь или id `AudioClip`), `volume` (0–1), `pitch` (от -3 до 3), `loop`, `playOnAwake`, `spatialBlend` (0 — 2D, 1 — 3D),
`minDistance`, `maxDistance` (больше `minDistance`), `mixerGroup`. Что не задано, не меняется. Группа — из готового микшера:
`Assets/Audio/Main.mixer:SFX` (имя или путь от Master); неоднозначное имя — ошибка со списком групп. В ответах группа записана так же: путь от Master,
если её имя есть ещё у одной группы. У объекта с несколькими `AudioSource` `target` — id одного из них, иначе ошибка со списком id. Микшеры инструмент не создаёт:
у Unity нет для этого открытого API. Ответ: `target`, `source` (id изменённого `AudioSource`), `created`, `changes` (значения до и после по именам параметров).
`target` внутри файла префаба требует ещё `AssetWrite`.

### `create_particle_effect`

- `name` (обязателен), `parent` (объект или место в префабе — тогда нужен ещё `AssetWrite`), `position` (мировые координаты).
- `preset`: `sparks`, `smoke`, `fire`, `dust`, `explosion`, `magic`, `rain`. Заданные параметры перекрывают заготовку; без неё значения —
  как у нового `ParticleSystem`.
- `duration`, `loop`, `rate` (частиц в секунду), `burst` (всплеск в начале цикла); `lifetime`, `speed`, `size` — число или `[min, max]`;
  `colors` — 1–8 цветов по времени жизни; `shape` — `cone`, `sphere`, `box`, `circle`, `edge`; `gravity`, `maxParticles`.
- `rate` и `burst` не могут быть оба 0. Ответ — значения эффекта и `warnings`, если `maxParticles` обрезает всплеск или поток.
- Материал — стандартный материал частиц конвейера проекта (ассет, поэтому префаб из эффекта его сохраняет). Нет подходящего —
  `WRONG_PIPELINE_SHADER`, объект не создаётся.
- Остальные модули меняет `set_component_property`. VFX Graph не поддерживается.

### `capture_particles`

- `times` — от 1 до 9 моментов в секундах от начала эффекта, каждый от 0 до 60 (по умолчанию `[0.1, 0.5, 1]`), `camera`, `maxSize`.
  Каждый момент моделируется с начала в главном потоке, поэтому срок ограничен. У `explosion` частицы
  живут не дольше секунды: берите моменты вроде `[0.1, 0.3, 0.6]`.
- `target` — объект открытой сцены или префаба, открытого в Prefab Mode; файл префаба не принимается (поставьте экземпляр в сцену).
- Эффект моделируется на копии в сцене предпросмотра с фиксированным зерном: сцена, сам эффект и Undo не меняются, все кадры — один прогон.
- Копируются только системы частиц объекта и его детей: остальной сцены на снимках нет, а ссылки на другие объекты сцены (меш формы,
  плоскости столкновений) отбрасываются, об этом говорит `note`.
- `camera` задаёт только точку зрения; без неё временная камера охватывает частицы всех моментов и не движется между кадрами.
- Ответ: картинка-сетка и число частиц в каждый момент. Нужна графика.

```json
create_particle_effect { "name": "Sparks", "preset": "sparks", "colors": ["#FFE080", "#FF600000"], "position": { "x": 0, "y": 1, "z": 0 } }
capture_particles      { "target": "/Sparks", "times": [0.1, 0.5, 1] }
set_audio_source       { "target": "/Car", "clip": "Assets/Audio/Engine.wav", "loop": true, "spatialBlend": 1, "mixerGroup": "Assets/Audio/Main.mixer:SFX" }
```

## Физика

- `add_collider` с `Auto` смотрит на сетку или спрайт и отвечает, какую форму взял и почему (`Box`, `Sphere`, `Capsule`, `ConvexMesh`,
  `Mesh`, `Box2D`, `Circle2D`, `Polygon2D`). 3D и 2D физика друг друга не видят, на одном объекте их вместе не бывает.
- `physics_query` видит только коллайдеры. Перед запросом положения синхронизируются. Ответ: `hits` (`object`, `point`, `normal`, `distance`), ближние первыми.
- `simulate_physics` двигает копию физики в сцене предпросмотра: сцены, скорости, соединения и Undo не меняются. Скрипты, анимации и навигация
  не работают, тела начинают из покоя. `seconds` от 0 до 30, `targets` — какие тела двигаются (остальные стоят как стены). Редактор на это
  время занят, не дольше 10 секунд: `simulate_physics` отдаст то, что успел, с предупреждением, а `settle_physics` ничего не изменит.
- `settle_physics` меняет только позиции и повороты объектов с телами; отменяется одним Undo.
- `set_layer_collisions` пишет `ProjectSettings` для всего проекта (таблицы 3D и 2D раздельные), `undo_operation` возвращает их.

```json
add_collider     { "targets": ["/Floor", "/Crate"] }
set_rigidbody    { "target": "/Crate", "mass": 2 }
simulate_physics { "seconds": 3 }
settle_physics   { "seconds": 3 }
```

## Навигация

`bake_navmesh` есть только с пакетом `com.unity.ai.navigation` (сборка `Playwarden.Tools.Navigation`); `find_nav_path` и `set_nav_agent`
работают и без него по уже запечённой сетке.

- `bake_navmesh` берёт единственную поверхность открытых сцен или создаёт её; `collect`: `All`, `Volume`, `Children`. Сцена должна быть хоть раз
  сохранена. Данные лежат ассетом в папке сцены, повторное запекание пишет в тот же файл. После запекания сохраните сцену (`save_scene`).
- `find_nav_path` отвечает `status` (`complete`, `partial`, `invalid`, `startOffMesh`, `endOffMesh`), `length` и `corners`.
- `set_nav_agent` меняет только переданные значения. Агент ходит лишь в игре и только если скрипт задаёт цель.

```json
bake_navmesh  { }
find_nav_path { "from": "/Player", "to": { "x": 10, "y": 0, "z": 4 } }
```
