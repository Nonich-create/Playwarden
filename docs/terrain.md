# Ландшафт

Категория `Terrain`. Инструменты работают с компонентом Terrain, файлом его данных (`TerrainData`, `.asset`) и слоями текстур.
Нужен встроенный модуль Unity Terrain (зависимость в `package.json`).

## Инструменты

| Инструмент | Доступ | Что делает |
|---|---|---|
| `create_terrain` | `AssetWrite` | плоский ландшафт: файл данных и объект в активной сцене; Edit Mode |
| `sculpt_terrain` | `AssetWrite` | рельеф списком операций: `Noise`, `Mountain`, `Valley`, `Plateau`, `Flatten`, `Smooth`, `Terrace` |
| `set_terrain_layers` | `AssetWrite` | слои текстур по порядку (1-16) |
| `paint_terrain` | `AssetWrite` | раскраска правилами по высоте, уклону и шуму |
| `scatter_trees` | `AssetWrite` | деревья по правилам, плотность на гектар, `minDistance` |
| `scatter_details` | `AssetWrite` | трава и мелкие меши по тем же правилам |
| `clear_vegetation` | `AssetWrite` | убирает деревья и траву в прямоугольнике (в том числе чужие) |
| `place_on_terrain` | `SceneWrite` | ставит объекты сцены на землю, `alignToNormal`, `offset` |
| `get_terrain_info`, `analyze_terrain`, `sample_terrain` | `ReadOnly` | описание, измерение области, высоты и уклоны в точках |

## Путь от пустой сцены до ландшафта

1. `create_terrain` с `path` (`Assets/Terrain/Island.asset`, папка уже есть) и `size`. Земля лежит выше дна, поэтому долины можно вырезать.
2. `sculpt_terrain`: сначала крупные формы, плоские места последними (операции идут по порядку). Места задают в мировых метрах.
3. `set_terrain_layers`: слой 0 раскраска берёт за основу. Затем `paint_terrain`: правила по порядку, поздние ложатся поверх ранних.
4. `scatter_trees` и `scatter_details` с правилами (`height`, `slope`, `noise`, `layers`).
5. `place_on_terrain` для домов и персонажей, затем `analyze_terrain`, `get_scene_screenshot`.

## Пример: остров с горой

Ландшафт 1000 x 600 x 1000 м (по умолчанию), гора в середине, ровная площадка для лагеря у берега, трава на пологом, камень на крутом, сосны ниже снега.

```json
create_terrain  { "path": "Assets/Terrain/Island.asset" }
sculpt_terrain  { "terrain": "/Island", "seed": 7, "operations": [
  { "kind": "Noise", "scale": 200, "octaves": 4, "amplitude": 20 },
  { "kind": "Mountain", "center": { "x": 500, "z": 500 }, "radius": 250, "height": 220, "roughness": 0.5 },
  { "kind": "Flatten", "rect": { "x": 210, "z": 260, "width": 80, "length": 80 }, "height": 12, "falloff": 15 } ] }
set_terrain_layers { "terrain": "/Island", "layers": [
  { "diffuse": "Assets/Terrain/Grass.png" }, { "diffuse": "Assets/Terrain/Rock.png" }, { "diffuse": "Assets/Terrain/Snow.png" } ] }
paint_terrain   { "terrain": "/Island", "seed": 7, "rules": [
  { "layer": 0 },
  { "layer": 1, "slope": { "min": 35, "falloff": 8 } },
  { "layer": 2, "height": { "min": 180, "falloff": 20 } } ] }
scatter_trees   { "terrain": "/Island", "seed": 7, "density": 120, "minDistance": 4,
  "prefabs": [ { "prefab": "Assets/Trees/Pine.prefab" } ],
  "rules": { "layers": [0], "slope": { "max": 30 }, "height": { "max": 150 },
    "exclude": [ { "x": 205, "z": 255, "width": 90, "length": 90 } ] } }
scatter_details { "terrain": "/Island", "prefabOrTexture": "Assets/Terrain/GrassBlade.png", "seed": 7,
  "rules": { "layers": [0], "slope": { "max": 30 },
    "exclude": [ { "x": 205, "z": 255, "width": 90, "length": 90 } ] } }
analyze_terrain { "terrain": "/Island" }
```

Площадка (80 x 80 м на высоте 12 м) остаётся голой благодаря `exclude`: сама по себе она пологая, и правило по уклону её не защитит.
Проверка — `analyze_terrain` с `region` площадки. Пример выполняет тест `TerrainExampleTests`: меняя пример, запустите его.
Нужные файлы (`Grass.png`, `Rock.png`, `Snow.png`, `GrassBlade.png`, `Pine.prefab` с `LODGroup`) в проекте уже должны быть. Точные имена и значения по умолчанию берите из схем инструментов в списке MCP.

## Слои текстур

Список в `set_terrain_layers` заменяет прежний. Раскраска слоя остаётся на месте, если слой назван:

- `index` — слой, который у ландшафта уже есть (номера, файлы и размеры показывает `get_terrain_info`), или `asset` — файл `.terrainlayer`;
- `diffuse` — по текстуре: находится слой с этой текстурой, каким бы ни был его размер, тон и маска.

`diffuse`, `normal` и `tileSize` рядом с `index` или `asset` меняют только себя, остальное берётся из прежнего слоя; `"normal": ""` убирает карту нормалей.
Изменённый слой — всегда новый файл рядом с ландшафтом: файл, который уже есть, не меняется, им может пользоваться другой ландшафт.
Слой, которого в списке нет, уходит. Если он занимает хоть часть земли, команда отказывает; с `removePainted: true` его земля достаётся остальным слоям.

## Правила

- Высоты в `Plateau` и `Flatten` — мировые (y). Уклон в градусах: 0 плоско, 90 стена. Края правил мягкие (`falloff`).
- Один и тот же `seed` при тех же аргументах и той же земле даёт тот же рельеф, ту же раскраску, тот же лес и ту же траву. Seed есть в ответе.
- `scatter_trees` не убирает чужие деревья, а `minDistance` держится и от уже стоящих. Убирает только `clear_vegetation`.
- Деревья и трава стоят на земле: `sculpt_terrain` поднимает и опускает их вместе с ней, сажать заново не нужно.
- `density` травы: 1 — сколько вмещает клетка (255 в режиме Coverage, в нём создаёт ландшафт `create_terrain`; 16 в Instance Count). Редкая трава растёт в части клеток, их выбирает seed.
- Копия ландшафта в сцене (Ctrl+D) использует тот же файл данных, и любая правка видна на обеих. Инструменты, которые меняют данные, в том числе
  `clear_vegetation`, не отказывают, а называют такие ландшафты открытых сцен в `warnings`; `get_terrain_info` показывает их заранее.
- `place_on_terrain` берёт только объекты сцены, не файлы префабов. Порядок в списке не важен: родитель ставится раньше ребёнка.
- Мазок кистью, который Unity ещё держит на видеокарте (кнопка мыши не отпущена), тоже учитывается.
- Если пользователь менял ландшафт, пока шла команда, команда отказывает, его работа остаётся. Несохранённую работу пользователя перед копией сохраняют.

## Границы

- За вызов: 1-50 операций, 1-50 правил раскраски, 1-16 слоёв, 1-20 видов деревьев, не больше 50 000 мест для деревьев (большой ландшафт сажают частями),
  `paint_terrain` — не больше 32 млн весов (клетки области x слои), `clear_vegetation` — 32 млн (клетки x виды травы).
- Разрешение карты высот: 33, 65, 129, 257, 513, 1025 или 2049.
- Только Edit Mode. Деревья из префаба становятся прототипом один раз.

## Отмена

`sculpt_terrain`, `paint_terrain`, `set_terrain_layers`, деревья и трава меняют файл данных, а не сцену: `UsesUndo = false`, возврат — через `undo_operation`
(копия файла, как у ассетов), он записан в истории. `create_terrain` и `place_on_terrain` — обычный шаг Undo сцены.

## Не проверено

URP и HDRP, деревья из настоящих моделей, сборка игры с ландшафтом, рисование кистью человеком одновременно с командой.
