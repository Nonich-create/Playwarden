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
  { "kind": "Flatten", "center": { "x": 250, "z": 300 }, "radius": 40, "height": 12, "falloff": 15 } ] }
set_terrain_layers { "terrain": "/Island", "layers": [
  { "diffuse": "Assets/Terrain/Grass.png" }, { "diffuse": "Assets/Terrain/Rock.png" }, { "diffuse": "Assets/Terrain/Snow.png" } ] }
paint_terrain   { "terrain": "/Island", "seed": 7, "rules": [
  { "layer": 0 },
  { "layer": 1, "slope": { "min": 35, "falloff": 8 } },
  { "layer": 2, "height": { "min": 180, "falloff": 20 } } ] }
scatter_trees   { "terrain": "/Island", "seed": 7, "density": 120, "minDistance": 4,
  "prefabs": [ { "prefab": "Assets/Trees/Pine.prefab" } ],
  "rules": { "layers": [0], "slope": { "max": 30 }, "height": { "max": 150 } },
  "region": { "x": 0, "z": 0, "width": 1000, "length": 1000 } }
scatter_details { "terrain": "/Island", "prefabOrTexture": "Assets/Terrain/GrassBlade.png", "seed": 7,
  "rules": { "layers": [0], "slope": { "max": 30 } } }
analyze_terrain { "terrain": "/Island" }
```

Площадка (высота 12 м, радиус 40 м) остаётся голой, если деревья посадить с правилом по уклону или через `region`, который её обходит;
проверка — `analyze_terrain` и `sample_terrain`. Точные имена и значения по умолчанию берите из схем инструментов в списке MCP.

## Правила

- Высоты в `Plateau` и `Flatten` — мировые (y). Уклон в градусах: 0 плоско, 90 стена. Края правил мягкие (`falloff`).
- Один и тот же `seed` при тех же аргументах и той же земле даёт тот же рельеф, ту же раскраску, тот же лес и ту же траву. Seed есть в ответе.
- `scatter_trees` не убирает чужие деревья, а `minDistance` держится и от уже стоящих. Убирает только `clear_vegetation`.
- Если пользователь менял ландшафт, пока шла команда, команда отказывает, его работа остаётся. Несохранённую работу пользователя перед копией сохраняют.

## Границы

- За вызов: 1-50 операций, 1-50 правил раскраски, 1-16 слоёв, 1-20 видов деревьев, не больше 50 000 мест для деревьев (большой ландшафт сажают частями).
- Разрешение карты высот: 33, 65, 129, 257, 513, 1025 или 2049.
- Только Edit Mode. Деревья из префаба становятся прототипом один раз.

## Отмена

`sculpt_terrain`, `paint_terrain`, `set_terrain_layers`, деревья и трава меняют файл данных, а не сцену: `UsesUndo = false`, возврат — через `undo_operation`
(копия файла, как у ассетов), он записан в истории. `create_terrain` и `place_on_terrain` — обычный шаг Undo сцены.

## Не проверено

URP и HDRP, деревья из настоящих моделей, сборка игры с ландшафтом, рисование кистью человеком одновременно с командой.
