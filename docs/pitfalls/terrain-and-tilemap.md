# Ловушки: Ландшафт и Tilemap

Читать до правки: `Terrain*Tools`, `TerrainSupport/`, `TilemapTools`, `SortingTools`, `TilePathTools`, `Tools.Tilemap`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- Ландшафт: мазок кисти до отпускания кнопки живёт на видеокарте, и `GetHeights` / `GetAlphamaps` его не видят, а `SetAlphamaps` поверх теряет. Перед снимком и сверкой —
  `TerrainTarget.Sync` (её вызывают `TerrainAccess.Find` и `RequireSame`). Тест с мазком заканчивать `PaintContext.ApplyDelayedActions()`, иначе следующее сохранение ищет удалённый `Terrain`.
- Ландшафт: наибольшая густота травы в клетке — `maxDetailScatterPerRes` (255 или 16, по `detailScatterMode`), не константа: с 16 в режиме Coverage Unity не рисует ни травинки.
- Ландшафт: `TerrainData` и `.terrainlayer` бывают общими у нескольких ландшафтов. Файл слоя не менять, а создавать новый (`TerrainLayerPlans`); меняя данные, вызывать
  `TerrainTarget.WarnOfOthers`. Деревья и траву `SyncHeightmap` сам ставит на новую землю. Пример в `docs/terrain.md` выполняет `TerrainExampleTests`.
- Tilemap: `SetTile` и `SetTiles` сами в Undo не пишут: сначала `Undo.RegisterCompleteObjectUndo(map, ...)`. В тестах Edit Mode перед `pathCount` вызвать
  `TilemapCollider2D.ProcessTilemapChanges()`, затем `CompositeCollider2D.GenerateGeometry()`. `Rigidbody2D` добавлять до `CompositeCollider2D` и делать статичным.
- Порядок отрисовки (`SortingTools`): слой, порядок в слое, очередь материала, глубина. Глубина и слой рендера в `SortingGroup` — у группы, внутри неё глубина не считается. `SortingGroup` в Edit Mode
  обновляется только со следующим кадром: в тесте перед снимком вызвать `SortingGroup.UpdateAllSortingGroups()`. 2D Renderer в URP берёт режим и ось из своего ассета `Renderer2DData`, а не из `GraphicsSettings`.
  Карта `Chunk` — один элемент с точкой в середине её границ, в `Individual` каждая плитка сортируется по своему месту (якорю), а не по середине спрайта: оба правила проверяют только
  снимки в `SortingToolsTests`. `SRPBatch` сортируется как `Chunk` и во встроенном конвейере, и в URP. Границы карты не учитывают `transform` плиток: камера, которая видит только
  сдвинутую плитку, отсекает карту целиком (в тесте задать `chunkCullingBounds` вручную). Плитки одной клетки на разных слоях `z` вдоль оси (0, 1, 0) равны.
- Сетка `IsometricZAsY`: `WorldToCell` зависит от z точки (высота сдвигает клетку по экрану). Чтобы получить клетку заданного слоя, локальный z точки заменить высотой этого слоя
  (`find_tile_path`, `TilePathTools.CellOf`). Координаты брать у `Tilemap`, а не у `Grid`: карта может быть сдвинута внутри него. `Tilemap.GetCellCenterWorld` даёт якорь плитки, а не середину клетки.
