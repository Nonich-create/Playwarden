# Свои инструменты

Инструмент — публичный static-метод с атрибутом `[BridgeTool]`. Мост находит его сам после компиляции, правок сервера не нужно.
Пример из пакета: `unity/com.nonichcreate.playwarden/Samples~/CustomTool/ForestTool.cs` (Package Manager > Playwarden > Samples > Custom tool).

## Где лежит код

Сборка инструмента ссылается только на `Playwarden.Sdk` и собирается только для редактора:

```json
{
  "name": "MyProject.AiTools",
  "references": ["Playwarden.Sdk"],
  "includePlatforms": ["Editor"]
}
```

Без asmdef подойдёт любой скрипт в папке `Editor`. Встроенные инструменты лежат в `Playwarden.Tools` и `Playwarden.Editor`.
Если имя уже занято, лишний инструмент исключается, а в консоли появляется ошибка с префиксом `[Playwarden]`.
Встроенный инструмент заменить нельзя: при совпадении имён побеждает встроенный.

## Атрибут

`[BridgeTool(name, description, ...)]`. Имя — буквы, цифры, `_` и `-`. Описание говорит агенту, что делает инструмент и когда
его звать.

| Свойство | По умолчанию | Смысл |
|---|---|---|
| `Category` | `"Custom"` | группа, которую пользователь выключает целиком; по ней же сервер показывает или скрывает инструменты в сеансе (README, «Группы инструментов») |
| `Access` | `SceneWrite` | уровень, который должен быть включён. Для инструмента, который ничего не меняет, ставьте `ReadOnly` |
| `Modes` | `Any` | `Edit`, `Play` или `Any` |
| `Destructive` | `false` | клиент может спросить пользователя |
| `UsesUndo` | `true` | `false`, если Undo не отменит работу: перекомпиляция, Play Mode. Тогда нет группы Undo, и `undo_operation` не считает вызов изменением |
| `SupportsDryRun` | `false` | инструмент можно вызвать на пробу: мост выполнит его и сразу вернёт всё через Undo. См. «Пробный прогон и пакет» |
| `AllowInBatch` | `true` | `false`, если инструмент ждёт (`CompleteWhen`) или требует отдельной команды. Тогда `execute_batch` отклонит его до первого шага |
| `Version` | `"1.0"` | версия инструмента в списке |

Уровни `AccessLevel`: `ReadOnly, SceneWrite, AssetWrite, ScriptWrite, ProjectSettingsWrite, PackageManagement, BuildExecution,
CodeExecution, Administrative`. По умолчанию у пользователя включены первые четыре.

## Параметры и результат

- Параметр обязателен, если у него нет значения по умолчанию и он не `Nullable<T>`. Члены DTO необязательны, если не помечены `[JsonRequired]`.
- `[ToolParam("описание")]` попадает в схему. Поддержаны примитивы, enum, nullable, массивы, словари, DTO,
  `Vector2/3/4`, `Quaternion`, `Color`, `JToken`.
- JSON: camelCase, `null` пропускается, enum именами, векторы `{x,y,z}`. Неизвестный параметр отклоняется с подсказкой похожего имени.
- Внедряются и не попадают в схему: `ToolContext`, `CancellationToken` и типы, зарегистрированные через `ToolServices.Register<T>(instance)`.
  Регистрируйте из `[InitializeOnLoad]` или `[InitializeOnLoadMethod]`: сразу после них мост собирает инструменты.
  Тип параметра должен точно совпадать с `T`:

  ```csharp
  [UnityEditor.InitializeOnLoadMethod]
  private static void RegisterServices() => ToolServices.Register<IForestPlanner>(new ForestPlanner());
  ```

- Возвращаемое значение: `ToolResult`, DTO или `Task` от них. `UnityEngine.Object`, `void` и `Task` без результата отклоняются.
  Код после `await` идёт в главном потоке.
- `ToolResult.Ok(object)`, `ToolResult.Image(png, object)` и `ToolResult.CompleteWhen<T>(state, timeout)`.

Ошибка — исключение `ToolException(code, message, hint)` с кодами из `ToolErrorCodes`:

```csharp
throw new ToolException(ToolErrorCodes.InvalidArguments, "'radius' must be positive, got -1.", "Pass a number above 0.");
```

При ошибке мост откатывает группу Undo инструмента. Не вызывайте `Undo.IncrementCurrentGroup`.

## ToolContext

| Член | Для чего |
|---|---|
| `RequestId` | идентификатор вызова |
| `CancellationToken` | отмена; проверяйте в циклах |
| `ReportProgress(float, string)` | прогресс от 0 до 1 |
| `IsDryRun` | это пробный прогон: всё, что вы сделаете, будет сразу отменено |
| `Objects` (`IObjectResolver`) | `Resolve<T>(reference)` по `id`, пути, пути ассета, GlobalObjectId; `GetId(object)` |
| `Properties` (`IPropertyAccessor`) | `Read(target, path, depth)`, `Write(target, path, value)` по сериализованным полям |
| `Members` (`IMemberAccessor`) | `Read(target, path)` и `Write(target, path, value)` по полям и свойствам живого объекта, в том числе закрытым и несериализуемым: `inventory.items[0].count`. Сбой геттера возвращается как значение, запись в ассет отклоняется. Для инструментов Play Mode |
| `Types` (`ITypeResolver`) | `Resolve(name, baseType)`: тип по короткому или полному имени |
| `Files` (`IFileJournal`) | `Backup(path)` до изменения, перемещения или удаления файла либо папки целиком, `RegisterCreated(path)` для нового, `RegisterCopy(source, destination)` до копирования или перемещения, `KeepOnUndo(path)` после них, если в файл попадёт и чужая работа: при отмене она останется копией |
| `Demand(AccessLevel)` | уровень доступа, который нужен только при некоторых аргументах (например `ScriptWrite` для `.cs`); вызывайте до первого изменения. Отказ `ACCESS_DENIED` называет переключатель. Уровень пишется в журнал, отмена его тоже требует |
| `ReportChange(target, before, after)` | подпись к истории (`get_operation_history`) для того, чего Unity не показывает: у удалённого объекта нет имени. `target` — путь сцены или ассета, `before` — как было (`null`: объекта не было, он «создан»), `after` — как стало (`null`: объекта больше нет, он «удалён»). Вызывайте в главном потоке до изменения, по разу на объект. Остальное история соберёт сама из Undo, событий Unity и копий файлов |
| `Prefabs` (`IPrefabEditor`) | `Edit(target)`: вызывайте для каждого объекта или компонента перед изменением, если инструмент должен работать и в префабе. Возвращает объект, который нужно менять; для сцены — тот же. Файл сохраняется, когда инструмент успешен, и отбрасывается при ошибке. Работает и внутри `CompleteWhen`. `Check(path)` — те же проверки файла без копии и загрузки: для инструмента, который сначала ждёт |

Ссылка на содержимое префаба: `Assets/E.prefab#/E/Weapon[1]#Type[n]`. `context.Objects.Resolve<T>` принимает её, как любую другую.
Объект внутри префаба меняйте через `context.Prefabs.Edit`, а не напрямую. Ассет префаба открыт только для чтения.

Одна команда меняет либо сцену, либо префабы, не то и другое. Шаг Undo команды, менявшей префаб, отбрасывается: файлы
возвращаются из копий. Префаб с отсутствующим скриптом Unity не сохранит; ошибка называет объекты.

Пути вне `Assets`, `Packages` и `ProjectSettings` отклоняются (`INVALID_ARGUMENTS`). Всё, что инструмент меняет через Undo API
(`Undo.RecordObject`, `Undo.RegisterCreatedObjectUndo`, `Undo.DestroyObjectImmediate`), `undo_operation` вернёт.
Файлы, которые не отменит Undo, копируйте через `Files`. Файл открытой сцены не пишите в обход Unity: появится окно Reload.
Закончите запись файлов до конца команды. Мост запоминает их вид, когда команда закончилась. То, что записано позже,
выглядит для `undo_operation` как чужое изменение.
`RegisterCreated` принимает и папку. Файлы в ней тоже регистрируйте: иначе отмена сочтёт их чужими и откажет.

## Пробный прогон и пакет

`SupportsDryRun = true` можно объявить, только если инструмент с уровнем `SceneWrite` делает всё через Undo: `UsesUndo = true`, метод не
возвращает `Task`, своего параметра `dryRun` нет. Иначе инструмент не регистрируется. Не объявляйте его, если инструмент
меняет файлы, настройки, окна или свои статические поля: этого Undo не вернёт. Обращение к `context.Files` в пробном прогоне — ошибка.
Код с `[ExecuteAlways]`, `OnValidate` и колбэки редактора в пробном прогоне выполняются, их побочные действия остаются.

В пакете (`execute_batch`) инструмент работает как обычно: свой `ToolContext`, свой уровень и `Demand`. Отличия: `RequestId` — общий для
всех шагов, а `CompleteWhen` невозможен. Инструменту, который может его вернуть, ставьте `AllowInBatch = false`: без него операция
получит `Cancel`, а шаг — ошибку. `Destructive` инструменты и методы с `Task` в пакет не берутся.

## Долгая операция

Метод возвращает `ToolResult.CompleteWhen<T>(state, timeout)`, где `T` — класс с открытым конструктором без параметров,
реализующий `IResumableCompletion`:

```csharp
public sealed class WaitForFlag : IResumableCompletion
{
    public bool TryComplete(ToolContext ctx, JObject state, out ToolResult result)
    {
        if (!SomeStaticFlag.IsSet) { result = null; return false; }
        result = ToolResult.Ok(new { done = true });
        return true;
    }

    public void Cancel(JObject state) { /* снять то, что начали */ }
}
```

- `TryComplete` вызывается раз в 100 мс. `state` хранится как JSON и переживает перезагрузку домена.
- После перезагрузки домена мост создаёт объект заново. Ничего не храните в его полях, всё нужное кладите в `state`.
  Изменения `state` внутри `TryComplete` сохраняются.
- `TryComplete` возвращает окончательный итог: снова вернуть `CompleteWhen` нельзя. `true` с `result = null` — успех без данных.
- Истёк срок — мост вызывает `Cancel`, и команда кончается с `TOOL_FAILED`. Прерывайте в `Cancel` то, что начали: иначе оно пойдёт
  дальше без присмотра и помешает следующему вызову. Исключение из `Cancel` попадает в текст ошибки и не скрывает сам срок.
  `ToolException` сбоем не считается: её текст говорит агенту, что уже сделано и остаётся.
- Сбой, срок и отмена не откатывают то, что инструмент сделал раньше. Откатывается только группа Undo последней, упавшей
  попытки `TryComplete`. Если что-то осталось, ошибка говорит об этом и советует `undo_operation`.
- Не запускайте работу из `EditorApplication.delayCall`: в свёрнутом редакторе он может не сработать. Используйте `EditorApplication.update`.
- Если инструмент ничего не меняет через Undo, поставьте `UsesUndo = false`: иначе на каждый опрос открывается группа Undo.
- Запрашивать итог после `OUTCOME_UNKNOWN` будет `get_operation`.

## Списки

Для списков используйте параметры `limit` (по умолчанию 50, максимум 500) и `cursor`, ответ с `nextCursor` и `total`.
Сервер обрезает текст длиннее 40 000 символов и советует листать, только если параметр называется ровно `cursor`.

## Адаптер к стороннему пакету

Если проект использует пакет с собственным API (здесь вымышленный `Acme.Terrain.Api`), оберните его вызов своим инструментом.
Сторонний пакет подключите в asmdef инструмента, чтобы сборка видела его типы:

```json
{
  "name": "MyProject.AiTools.Acme",
  "references": ["Playwarden.Sdk", "Acme.Terrain"],
  "includePlatforms": ["Editor"]
}
```

```csharp
using Acme.Terrain;
using Playwarden.Sdk;

public static class AcmeTerrainTools
{
    public sealed class Raised
    {
        public string Id { get; set; }
        public float Height { get; set; }
        public float Radius { get; set; }
    }

    [BridgeTool("acme_raise_terrain", "Raises the Acme terrain around a point.", Category = "Acme")]
    public static Raised RaiseTerrain(
        ToolContext context,
        [ToolParam("The terrain object: id, scene path or asset path.")] string target,
        [ToolParam("Height to add, in units.")] float height,
        [ToolParam("Radius in units.")] float radius = 10f)
    {
        var terrain = context.Objects.Resolve<AcmeTerrain>(target);
        if (height == 0)
        {
            throw new ToolException(ToolErrorCodes.InvalidArguments, "'height' must not be 0.");
        }

        UnityEditor.Undo.RecordObject(terrain, "Raise terrain");
        terrain.Raise(height, radius);
        return new Raised { Id = context.Objects.GetId(terrain), Height = height, Radius = radius };
    }
}
```

Правила адаптера: проверить аргументы до изменения; вызвать `Undo.RecordObject` до правки; не выдавать наружу типы стороннего
пакета (вернуть свой DTO); при сбое пакета бросить `ToolException` с подсказкой. Этот пример не компилировался:
`Acme.Terrain` вымышлен.

## Проверка

После добавления вызовите `recompile`. Новый инструмент появится в списке. Создать `ToolContext` в своём
тесте нельзя: его конструктор внутренний, как и `ToolTestHelper` из тестов пакета. Есть два пути:

- вынесите логику в метод без `ToolContext` и проверяйте его обычным тестом;
- вызовите инструмент через MCP после `recompile`.

Не ставьте `[BridgeTool]` на тестовые методы.
