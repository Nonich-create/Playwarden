# Ловушки: Анимация

Читать до правки: `AnimationClipTools`, `AnimatorTools`, `AnimationPreviewTools`, `AnimationSupport/`, `SpriteSheetTools`, `SpriteAtlasTools`, `DirectionalAnimationTools`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- Анимация: дорожки со ссылками (`m_Sprite`) `AnimationMode` применяет, только если у корня есть `Animator`. Клип внутри FBX только для чтения.
  Если сохранение отклонено (`OnWillSaveAssets`), файл не меняется и восстановление из копии не перечитывает ассет: после отказа забывать правки в памяти
  (`ControllerApplier.Forget`). Значения форматировать через `InvariantCulture`. Подробнее: [docs/animation.md](docs/animation.md).
- Анимация: кривая одной оси `position`, `rotation`, `scale` обнуляет остальные (у `scale` — 1): писать все три. `m_LocalPosition.x|y` под типом
  `RectTransform` Unity не проигрывает: писать под `Transform`. `clip.length` учитывает и события.
- `SkinnedMeshRenderer` в одном кадре рисует одну позу на все `Camera.Render`, если не включить `forceMatrixRecalculationPerRender`; его `bounds`
  после смены позы старые (`SceneRenderer.PosedBoundsOf`).
- Листы спрайтов: ссылки идут по `fileID` спрайта, а не по имени; при перезаписи `TextureImporter.spritesheet` id сохраняются по имени через
  `m_SpriteSheet.m_Sprites[].m_InternalID` (`SpriteSheetTools.KeepIds`), после импорта это проверяется. Там же `m_SpriteID`: о спрайте без него Sprite Editor спрашивает пользователя. Свойство помечено устаревшим: замена —
  `ISpriteEditorDataProvider` из пакета 2D Sprite. `ReferenceIndex` знает, кто ссылается на файл, но не на спрайт внутри него: id ищутся в самих файлах, а у несохранённых ассетов,
  открытого префаба и `ProjectSettings` — ещё и в памяти.
- `create_directional_animations` пишет клипы до контроллера: всё, в чём откажет контроллер (имя состояния), проверять заранее (`CheckActions`). В blend tree `2DSimple` без клипа в точке (0,0) она даёт всем
  направлениям поровну, а спрайты не смешиваются: какой кадр виден, не определено.
- `SpriteAtlasTools` зависит от режима упаковщика спрайтов: [project-ops.md](project-ops.md).
