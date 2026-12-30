# Ловушки: Снимки, материалы, свет, физика, звук и частицы

Читать до правки: `SceneRenderer`, `MaterialTools`, `LightingTools`, `PhysicsTools`, `AudioTools`, `ParticleTools`, `RenderingSupport/`, `PhysicsSupport/`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- `SceneView.camera` и `cameraDistance` обновляются, только когда окно рисуется: для скрытой вкладки брать `pivot`, `rotation`,
  `size` и `orthographic`. Интерфейс перед снимком перестраивать через `Canvas.ForceUpdateCanvases()`.
- `EditorUtility.CollectDependencies` не возвращает `LightingDataAsset`.
- Материалы: ключевые слова и смешивание выводит из свойств `ShaderGUI.ValidateMaterial` (`SurfaceMapper.Validate`), руками их не ставить: сбросит. Эмиссию он выключает, пока
  `globalIlluminationFlags` говорит `EmissiveIsBlack`. HDR-свойство (`_EmissionColor`) Unity в Linear не переводит: переводит `SurfaceMapper`.
- URP при импорте `.mat` дописывает в него объект с версией и оставляет несохранённым: после создания и правки материала сохранить файл ещё раз и
  проверить `UnsavedAssets` (`MaterialTools.Save`), иначе отмена сочтёт это чужой правкой.
- URP рисует материал, вариант шейдера которого компилируется в этом же снимке, другим вариантом (без эмиссии): `SceneRenderer.Capture` рисует в URP и HDRP дважды.
- Подходит ли шейдер конвейеру, решает `PipelineInfo`: `isSupported` и число подшейдеров обманывают, потому что у шейдеров URP в конце есть запасной, который рисует пурпурным.
- Пакет не зависит от URP, в проекте тестов он есть, но конвейер по умолчанию Built-in. URP сам создаёт `Assets/UniversalRenderPipelineGlobalSettings.asset`, `Assets/DefaultVolumeProfile.asset` и
  запись в `GraphicsSettings.asset` после каждой перезагрузки домена: они лежат в репозитории, не удалять. Тест включает URP через `TestPipeline.Use` и возвращает всё в `Dispose`
  (URP меняет и `QualitySettings.antiAliasing`, и `lightsUseColorTemperature`).
- Физику в редакторе двигать только в копии (`PhysicsSandbox`): сцена предпросмотра имеет свою `PhysicsScene`, скриптов в копии нет. `Physics.Simulate` в самой сцене ломает соединения
  и портит состояние тел. `Physics.ContactEvent` общий для всех сцен и сообщает только о коллайдерах с `providesContacts`; о триггерах не сообщает. Из-за порядка тел тесная куча
  в копии может лечь чуть иначе, чем в сцене: сверять на телах, которые не касаются друг друга.
- `SkinnedMeshRenderer.BakeMesh(mesh, true)` даёт точки без масштаба объекта (как у `MeshFilter`), с `false` — с ним (`PhysicsToolsTests`).
- Unity запекает свет всех открытых сцен вместе, кладёт данные у активной и меняет каждую сцену: `bake_lighting` берёт только одну. Сцену в конце ищет по пути
  и сохраняет вместе с правками, сделанными во время запекания (`KeepOnUndo`). Без вести от Unity результат — только данные, записанные после начала.
- Звук: `AudioSource.GetOutputData` начинает копить выход только после первого запроса (первый раз — нули), поэтому `get_audio_state` читает дважды; каналы берут
  по `AudioSettings.speakerMode`, а не из клипа. В batchmode звук смешивается не всегда: тест сигнала может пропускаться, проверять его с `-Windowed`.
- Частицы: шейдер частиц Built-in в URP не пурпурный в снимке теста (у него нет тега `LightMode`), поэтому пригодность материала решает `PipelineInfo.ParticleObjection`, а не вид картинки.
  У Renderer2D `defaultParticleMaterial` — материал спрайта без картинки частицы: `ParticleMaterial` берёт для него `ParticlesUnlit.mat` пакета URP.
  `Simulate` — только на копии, и её ссылки на объекты сцены (sub emitters) перенаправлять на копии или обнулять (`ParticleCopy.Redirect`): иначе моделируется и оригинал.
  Масштаб родителей копия берёт одним объектом-заменителем, а свой transform сохраняет: каждый `scalingMode` складывает масштабы по-своему (`ParticleCopy.Build`).
