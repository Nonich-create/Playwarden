# Ловушки: Интерфейс: uGUI, TextMeshPro, UI Toolkit

Читать до правки: `Tools.UGui`, `UiToolkitTools`, `RuntimeUiTools`, `CaptureUiTool`, `click_ui`. Общие ловушки и список остальных областей — в [CLAUDE.md](../../CLAUDE.md).

- Текстовые поля uGUI берут символы из событий окна (`EditorGUIUtility.QueueGameViewInputEvent`), не из Input System.
- Клик по интерфейсу (`click_ui`): перекрытие определяют тем же `EventSystem.RaycastAll` и `IPanel.Pick`, что и игрок; вид модуля ввода
  (`InputSystemUIInputModule`) узнают по имени класса, без ссылки на Input System. Панель UI Toolkit может быть крупнее экрана
  (`scaledPixelsPerPoint`): `PanelMap` переводит координаты в пиксели экрана. В тесте `Graphic` нельзя добавить второй раз на объект
  (`DisallowMultipleComponent`), а MonoBehaviour теста должен лежать в файле с тем же именем.
- Клик между uGUI и панелями UI Toolkit делит EventSystem по порядку (`UiPanels`, `UGuiRuntimeInspector`); без него — сами панели.
- UI Toolkit без `EventSystem` не берёт ввод, пока `Application.isFocused` ложно (зависит от порядка тестов): это снимает `InputTakeover`.
- `TMP_Settings.instance` без ресурсов TextMeshPro открывает окно импорта, и его спрашивает любой новый текст: сначала `TmpResources.Require()`.
  Тестам ресурсы даёт `TmpTestResources.Import()` и удаляет после последнего теста: в `Assets/TextMesh Pro` репозитория их быть не должно.
- Части нового элемента uGUI создавать через `UiControls.NewObject`: `ObjectFactory` и `TMP_DefaultControls` создают их в активной сцене
  и пишут в Undo, даже когда элемент идёт в префаб.
- `PanelSettings` в редакторе сам пишет тему `Assets/UI Toolkit/UnityThemes/UnityDefaultRuntimeTheme.tss`, когда в проекте нет ни одной: файлы, которые
  инструмент так создаёт, он сообщает журналу заранее (`PanelSettingsFactory`); тесты убирают `Assets/UI Toolkit` до и после себя.
- Импортёр UXML и USS пишет ошибку в консоль при каждом импорте, а импорт USS заново импортирует UXML, который на него ссылается: ошибок бывает
  больше одной, поэтому тесты битого документа берут `LogAssert.ignoreFailingMessages`, а не `Expect`. Неизвестный элемент и неизвестный
  атрибут UXML импорт не замечает (Unity показывает метку «Unknown type» и ругается, когда строит экран): их ищет `UxmlScan`.
- Снимок и проверка интерфейса работают с копией: `UGuiCopy` собирает холст заново в сцене предпросмотра (клон запустил бы скрипты игры), поэтому
  новый вид компонента виден в копии, только если он из uGUI или TextMeshPro. Панель UI Toolkit Unity рисует после команды: `UiToolkitShot`
  ждёт её и удаляет временные объекты при любом исходе, в том числе перед перезагрузкой домена.
- `PanelSettings.colorClearValue` в линейном цветовом пространстве — линейное значение. Проект тестов работает в Gamma, поэтому цвета снимков
  проверять и в Linear: временно `m_ActiveColorSpace: 1` в `ProjectSettings.asset`, затем вернуть файл.
- UI Builder с несохранённым документом при импорте его UXML или USS открывает модальное окно, а при удалении открытого UXML — и без изменений.
  Инструмент, который пишет, переносит или удаляет такие файлы, сначала вызывает `OpenUiDocuments.RequireSaved` или `RequireClosed`.
- Буквы шрифта проверяет только `FontGlyphs` (`validate_ui` и `check_font_glyphs`). TextMesh Pro ищет и в шрифте по умолчанию из TMP Settings, а у
  «LiberationSans SDF» есть динамический запасной с кириллицей: тест, которому нужна пропавшая буква, на время обнуляет `TMP_Settings.defaultFontAsset` и
  `fallbackFontAssets`. `HasCharacters` для проверки не годится: останавливается на пустом месте списка запасных (рисование его пропускает) и считает
  своими буквы, которые рисование занесло в `characterLookupTable` из других шрифтов (свои — те, у которых `textAsset` — сам шрифт).
- Нарисованный текст не значит, что его буквы есть в атласе динамического шрифта: с `UpperCase` или `SmallCaps` TextMesh Pro просит только прописные.
- У `FontEngine` одно загруженное начертание на весь редактор: после своего `LoadFontFace` вернуть прежнее (`FontGlyphs.Restore`).
- У `FaceInfo` номер начертания не публичный: читать через `SerializedObject` (`m_FaceInfo.m_FaceIndex`).
- Для выключенных элементов Unity не считает раскладку: их `RectTransform` под `LayoutGroup` хранит старое место (`outdated` в `get_ui_layout`).
