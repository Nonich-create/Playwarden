# Архитектура

## Контекст системы

```mermaid
flowchart LR
    user([Разработчик])
    claude[Claude Code<br/>MCP-клиент]
    server[MCP-сервер<br/>.NET 10, stdio]
    editor[Редактор Unity<br/>пакет com.unityaibridge]
    files[(Файлы экземпляров<br/>%LOCALAPPDATA%/UnityAiBridge)]
    user --> claude
    user --> editor
    claude -- "MCP, stdin/stdout" --> server
    server -- "TCP 127.0.0.1, кадры JSON" --> editor
    editor -- "пишет порт и токен" --> files
    server -- "читает" --> files
```

Claude Code запускает сервер как дочерний процесс. Сессия MCP живёт, пока жив Claude Code. Редактор слушает порт на
`127.0.0.1`, сервер подключается сам (причины — в [ADR 0001](adr/0001-transport-and-topology.md)).

## Контейнеры

```mermaid
flowchart TB
    subgraph srv[Сервер: src/UnityAiBridge.Server]
        mcp[ToolCatalog и UnityTool<br/>инструменты MCP]
        conn[EditorConnection<br/>ping, переподключение, query]
        loc[InstanceLocator<br/>выбор редактора]
        pend[PendingCalls<br/>команды в пути]
    end
    subgraph pkg[Пакет: unity/com.unityaibridge]
        proto[Protocol<br/>сообщения, FrameCodec]
        sdk[Sdk<br/>BridgeTool, ToolContext]
        subgraph ed[Editor]
            listen[BridgeListener, ClientSession, RequestRouter<br/>сетевые потоки]
            disp[MainThreadDispatcher<br/>очередь главного потока]
            reg[ToolRegistry, ToolInvoker<br/>ArgumentBinder, AccessPolicy]
            jr[CommandJournal, CompletionRunner<br/>UndoScope, FileBackupService]
        end
        tl[Tools<br/>инструменты, видят только Sdk]
    end
    mcp --> conn
    conn --> loc
    conn --> pend
    conn -- кадры --> listen
    listen -- "ToolInvoker.Prepare: доступ, аргументы" --> reg
    listen -- "Enqueue, Query, Cancel" --> disp
    disp -- "InvokeAsync в главном потоке" --> reg
    disp --> jr
    reg --> tl
    tl --> sdk
    conn -.-> proto
    listen -.-> proto
```

- `Protocol` компилируется и в сервере (`<Compile Include>`), и в Unity. Общий формат без копирования.
- Сетевой поток принимает сообщения, отвечает на `ping` и `listTools` и проверяет команду до очереди. В нём работают
  `RequestRouter`, `ToolInvoker.Prepare`, `ArgumentBinder`, `AccessPolicy.Demand`, `Query` и `Cancel` диспетчера.
  Они не вызывают Unity API и не ждут главный поток.
- Инструменты выполняет главный поток в `EditorApplication.update`. Перед вызовом он ещё раз проверяет доступ: пользователь
  мог выключить инструмент, пока команда ждала. Режим (Edit или Play) тоже проверяется здесь. Редактор будится через `EditorApplication.SignalTick` (рефлексия), если метод есть.
- `Tools` видит только `Sdk`. Внутренности редактора доступны инструментам через `ToolContext`.
- Список инструментов строит `ToolRegistry` через `TypeCache` в первом `EditorApplication.update` после загрузки домена.
  Редактор присылает его в `toolList`, сервер строит из него инструменты MCP.

## Жизнь команды

```mermaid
sequenceDiagram
    participant C as Claude Code
    participant S as Сервер
    participant L as Сетевой поток редактора
    participant M as Главный поток
    participant J as Журнал и Undo
    C->>S: tools/call get_game_object
    S->>L: call(requestId, tool, args, timeoutMs)
    L->>L: доступ (AccessPolicy), аргументы (ArgumentBinder)
    L->>M: в очередь (таймер timeoutMs запущен)
    M->>J: открыть группу Undo "AI: tool"
    M->>J: запись Running на диск
    M->>M: ещё раз доступ, затем режим Edit или Play
    M->>M: выполнить метод инструмента
    M->>J: итог в журнал, номер группы Undo
    M-->>L: result
    L-->>S: result(ok, data, images, playMode, persistent)
    S-->>C: текст JSON, картинки, блок requestId
```

- Повторный `requestId` возвращает сохранённый итог без выполнения.
- Не успели начать за `timeoutMs` — команда снимается из очереди, ответ `TIMEOUT`, ничего не изменено.
- Успели начать, но не закончили — ответ `OUTCOME_UNKNOWN`. Команда идёт дальше, итог отдаёт `get_operation`.
- Ошибка инструмента откатывает группу Undo. Если в группу попали чужие правки, ответ говорит о частичном результате.
- Инструмент с `ToolResult.CompleteWhen<T>` переходит в состояние `Waiting`. `CompletionRunner` опрашивает
  `TryComplete` раз в 100 мс, вокруг каждого опроса открывается группа Undo, если у инструмента `UsesUndo`.
  Истёк срок — `Cancel` операции и `TOOL_FAILED`. Сбой, срок или отмена долгой операции не откатывают сделанное раньше, ошибка говорит об этом.

Состояния команды: `Queued`, `Running`, `Waiting`, `Succeeded`, `Failed`, `Cancelled`, `Interrupted`, `NotReceived`.

## Перезагрузка домена

```mermaid
sequenceDiagram
    participant S as Сервер
    participant E as Редактор (старый домен)
    participant N as Редактор (новый домен)
    S->>E: call recompile
    E->>E: CompletionRunner: ожидание в SessionState
    Note over E: beforeAssemblyReload
    E->>E: закрыть порт, файл экземпляра = Reloading, сохранить журнал
    E--xS: соединение разорвано
    S->>S: ждёт; вызовы без отправки ждут до 120 с
    N->>N: новый домен: новый порт и токен, файл экземпляра = Ready
    S->>N: hello, welcome
    S->>N: listTools
    S->>N: query по каждой незавершённой команде
    N-->>S: queryResult (Waiting, Succeeded, Interrupted, NotReceived...)
    N->>N: CompletionRunner продолжает опрос до тайм-аута
    N-->>S: result recompile
```

- Порт после каждой перезагрузки новый, токен тоже. Старый слушатель не может перехватить подключение.
- Команда, которую сервер ещё не отправлял, ждёт подключения до 120 секунд. Не дождалась — `EDITOR_NOT_CONNECTED`.
- Отправленную команду сервер никогда не отправляет вторично, даже если она ушла не целиком. После переподключения он
  спрашивает о ней через `query`. На ответ `NotReceived` он через секунду спрашивает ещё раз. Если ответ тот же, команда заканчивается с
  `EDITOR_NOT_CONNECTED`: она не выполнялась, агент может её повторить.
- Если редактор дольше 3 минут (`ReloadTimeout`) остаётся без порта, сервер отказывает сразу и называет причину.
  Отправленные команды без итога получают `OUTCOME_UNKNOWN`. Когда мост запустится, команды снова заработают.
- Если мост не смог запуститься, он удаляет файл экземпляра. Сервер тогда не ждёт, а сразу сообщает, что редактора нет.
- Отмена переживает перезагрузку, кроме редкого случая, когда она приходит в самый момент остановки моста. Отмену,
  данную в состоянии `Reloading`, сервер повторяет после переподключения. Отмену ждущей операции,
  которую редактор не успел выполнить до перезагрузки, он хранит в `SessionState`. Отмену, которую не удалось отправить из-за разрыва, сервер отправляет после переподключения
  (кроме случая, когда уже выбран другой редактор).
- После перезагрузки ждущая операция может закончиться на 2 секунды позже. Редактор ждёт, пока о ней спросят, чтобы клиент
  успел сообщить об отмене.
- При загрузке домена команды `Running` и `Waiting`, которых нет в `SessionState`, становятся `Interrupted`.
- `editorSessionId` лежит в `SessionState`: переживает перезагрузку домена, меняется при запуске редактора.
  Отмена (`undo_operation`) для операций прошлого сеанса редактора отклоняется.

## Выбор редактора

`InstanceLocator` читает `%LOCALAPPDATA%/UnityAiBridge/instances/<instanceId>.json` и пропускает мёртвые `pid`.
`instanceId` — первые 12 hex-символов SHA-256 от нормализованного пути проекта. `InstanceLocator.Choose` решает по порядку:

1. Редактор уже используется или выбран — остаётся он. Если он закрыт, команды получают отказ: другой сам его не заменит.
2. Открыт проект, внутри которого лежит рабочий каталог сервера, — берётся он. Из вложенных берётся самый глубокий.
3. Рабочий каталог внутри проекта Unity, но этот проект не открыт — отказ, даже если открыт другой редактор.
4. Рабочий каталог вне проектов, открыт один редактор — он берётся без вопроса.
5. Рабочий каталог вне проектов, открыто несколько редакторов — отказ, нужен `select_unity_instance`.

Проект вокруг каталога узнаётся по файлу `ProjectSettings/ProjectVersion.txt`.

## Данные на диске

| Где | Что |
|---|---|
| `%LOCALAPPDATA%/UnityAiBridge/instances` | Файл редактора: `instanceId, projectPath, unityVersion, pid, port, token, state` |
| `%LOCALAPPDATA%/UnityAiBridge/manifests` | Последний список инструментов проекта; клиент видит его без запущенной Unity |
| `%LOCALAPPDATA%/UnityAiBridge/logs` | Журнал сервера |
| `<проект>/Library/UnityAiBridge/journal.jsonl` | Журнал команд без содержимого `images`; ротация при 5 МБ, один прошлый файл. Поля `access` (уровень инструмента) и `sequence` (порядок запуска) нужны для отмены, `undoableFrom` — граница, старше которой отменять уже нельзя |
| `<проект>/Library/UnityAiBridge/backups/<requestId>` | Копии файлов и их список `manifest.json`. Поля `after` и `afterMeta` — вид файла и его `.meta` после команды: SHA-256, `absent` или `folder`. Файлы `*.replaced` — чужие версии, которые заменила отмена. Удаляются вместе с записью команды |
| `EditorPrefs`, `UnityAiBridge.<instanceId>.access` | Уровни доступа, выключенные категории и инструменты |
| `SessionState` | `editorSessionId`, ожидающие завершения (`UnityAiBridge.completions`) |

## Отмена операций

`undo_operation` по `requestId` возвращает группы Undo и файлы. Стек Undo линеен, поэтому отмена задевает и более поздние
операции: пока не передан `includeLater`, инструмент только перечисляет их. Файлы возвращаются в обратном порядке вместе
со стеком. Файлы открытых сцен `FileBackupService.Restore` возвращает сам: копии проверяются по SHA-256, текущий файл
откладывается и возвращается при сбое. Повтора нет.

После команды `FileBackupService` запоминает, какими она оставила файлы. Если файл с тех пор изменился, отмена отказывает до
`includeLater`, а затем сохраняет заменённую версию в `*.replaced`. Ассет, изменённый в редакторе без сохранения, — тоже более
позднее изменение: с `includeLater` он сначала сохраняется; если Unity не сохранила его, отмена отказывает. Так же сохраняется файл, для которого инструмент вызвал `KeepOnUndo`. Изменения одного `.meta` отказа не вызывают: Unity пишет их
сама. Чужие файлы в папке, которую создала команда, отмена не удаляет. Условия отказа и поля ответа — в [protocol.md](protocol.md), раздел «Отмена».

## Доступ

`AccessPolicy` проверяет уровень (`AccessLevel`), категорию и имя инструмента дважды: до очереди и перед вызовом. Отказ `ACCESS_DENIED` называет
переключатель в Preferences > AI Bridge. Подробнее — в README.
