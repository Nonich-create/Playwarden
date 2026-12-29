# Playwarden

English | [Русский](README.ru.md)

**An AI agent bridge for Unity: an open-source MCP server and editor package.** Playwarden lets Claude Code read, change and playtest a Unity project through the running editor,
with a history of every change, undo, and access levels that you control.

> **Experimental, version 0.1.0.** Tested only on Windows with Unity 6000.3.10f1. It changes a live project: keep the project under version control.

## What it does

- **170+ ready-made tools** for scenes, prefabs, assets, scripts, UI, animation, materials, lighting, physics, navigation, terrain, Tilemap, audio,
  particles and data tables, so the agent does not have to write editor code for every step.
- **Playtesting.** The agent enters Play Mode, simulates input, clicks the UI, waits for conditions, watches values, takes screenshots,
  and records and replays input.
- **Changes you can see and take back.** A history of commands, undo per operation, project checkpoints, batches with rollback and dry runs.
- **Access levels.** Building, packages, project settings, running C# and administrative commands are off until you turn them on.
  An Emergency Stop button refuses every call of the agents.
- **Your own tools.** Mark a static method with `[BridgeTool]` and the agent sees it. See the
  [sample](unity/com.nonichcreate.playwarden/Samples~/CustomTool).

It has three parts: an MCP server (.NET 10) that Claude Code starts, a Unity package that runs the commands in the editor, and an SDK for custom tools.

## When to use it

Playwarden fits when you want Claude Code to:

- build or change scenes, prefabs, UI, animation, terrain or 2D tile levels in an open Unity editor;
- play the game itself to check a change: input, waiting for conditions, screenshots, recorded input;
- work with a history of its changes, undo and access levels.

Choose something else when:

- you use Unity older than 6000.3, or need macOS or Linux today: Playwarden has not been tested there;
- you need a tool with official support, or control of a built player. Unity's own free [Unity CLI](https://docs.unity.com/en-us/unity-cli/use-unity-cli)
  works with Unity 6.0 and newer, also has an MCP mode, and can drive a development build. Its approach differs: it runs C# in the editor through `eval` and
  commands that you add, and its [security guide](https://docs.unity.com/en-us/unity-cli/unity-cli-security) advises to rely on version control for going back.
  Playwarden offers ready-made tools with checked parameters, and keeps running C# off by default. (Compared by documentation on 2026-12-29.)
- you want to generate art or sound: Playwarden arranges and configures assets, it does not generate them.

## Requirements

- Unity 6000.3 or newer
- .NET SDK 10 (10.0.201 or a newer 10.0 feature band) to build the server
- Claude Code. Other MCP clients have not been tested.

## Quick start

1. **Build the server.** There is no prebuilt download yet.

   ```powershell
   git clone https://github.com/Nonich-create/Playwarden.git
   cd Playwarden
   dotnet publish src/Playwarden.Server -c Release -p:PublishSingleFile=true -p:SelfContained=false -o dist
   ```

2. **Add the package to your Unity project.** Window > Package Manager > "+" > Add package from disk, then choose
   `unity/com.nonichcreate.playwarden/package.json`. Installing from a git URL has not been tested.
   When the page Preferences > Playwarden appears, the bridge is running.

3. **Register the server.** Run this in the folder of your Unity project:

   ```powershell
   claude mcp add unity -- "C:\path\to\Playwarden\dist\Playwarden.Server.exe"
   ```

4. **Optional: install the skill** that teaches Claude Code how to work with the tools. Copy `skills/playwarden` to
   `<project>/.claude/skills/` or `~/.claude/skills/`.

5. Start Claude Code in the project folder and ask, for example: *"Show the scene hierarchy, then add a ramp and a ball and check that the ball rolls down."*

All tool schemas together take about 200 KB of the agent's context. To show only some groups, add for example
`--tool-groups Scene,Components,Asset,Prefab,Editor` after the path of the server.

## Install with an AI agent

You can give this to your agent: *"Install Playwarden from https://github.com/Nonich-create/Playwarden in my Unity project. Follow the section 'Install with an AI agent'."*

Steps for the agent:

1. **Check the requirements.** `ProjectSettings/ProjectVersion.txt` of the project names Unity 6000.3 or newer; `dotnet --version` prints 10.0.201 or a newer 10.0 version.
   If something is missing, tell the user; do not install it without their consent.
2. **Tell the user what will change, and get their consent:** a new package in `Packages/manifest.json`, and a new MCP server in their Claude Code settings.
   The bridge changes a live project, so check that the project is under version control or has a copy.
3. **Clone and build** in a folder outside of the Unity project, as in step 1 of the quick start. The folder has to stay: the project refers to it.
4. **Add the package** to `dependencies` in `Packages/manifest.json`, with the absolute path and forward slashes:

   ```json
   "com.nonichcreate.playwarden": "file:C:/path/to/Playwarden/unity/com.nonichcreate.playwarden"
   ```

5. **Register the server** from the folder of the Unity project: `claude mcp add unity -- "C:\path\to\Playwarden\dist\Playwarden.Server.exe"`.
   If a server named `unity` exists already, ask the user before replacing it.
6. **Copy the skill** `skills/playwarden` to `.claude/skills/` of the project.
7. **Ask the user** to open the project in Unity, let it compile, and start a new Claude Code session in the project folder. The tools appear only in a new session.
8. **Check:** call `get_editor_status`. It answers even when Unity is closed and says what is wrong. Then `get_project_info` must name the right project.

Do not turn on access levels for the user: they do it in Preferences > Playwarden.

## Safety: read this first

- **Access levels protect against mistakes of an agent, not against malice.** An agent with a shell can edit project files directly,
  and a script it writes runs with all the rights of the editor.
- On by default: `ReadOnly`, `SceneWrite`, `AssetWrite`, `ScriptWrite`. Off by default: `ProjectSettingsWrite`, `PackageManagement`, `BuildExecution`,
  `CodeExecution`, `Administrative`. Change them in Preferences > Playwarden.
- **Undo does not cover everything.** It cannot take back what arbitrary C#, menu items or game commands did outside of Unity's Undo, changes of game saves,
  or commands from before a restart of the editor.
- Restoring a checkpoint discards everything changed after it, including your own work. A checkpoint of the present state is made first.
- Emergency Stop does not stop code that is already running.
- If Claude Code runs outside of a Unity project and exactly one editor is open, the server uses that editor without asking.
- The command journal in `Library/Playwarden` holds the arguments and results of commands. Do not publish it.

## Known limitations

- macOS, Linux and HDRP have not been tested; URP only in the test project.
- Games that use only the old `UnityEngine.Input` are not supported by input simulation.
- Update the server and the package together: different protocol versions refuse to connect.
- Checkpoints are slow in large projects: with 1000 changed files of 1 MB, creating one took 46 s and restoring about 110 s.

The full list is in the [Russian README](README.ru.md).

## Documentation

The detailed documentation is in Russian for now: [architecture](docs/architecture.md), [protocol](docs/protocol.md),
[undo and checkpoints](docs/undo-and-checkpoints.md), [custom tools](docs/custom-tools.md), [playtesting](docs/playtest.md), [UI](docs/ui.md),
[animation](docs/animation.md), [rendering and physics](docs/rendering.md), [terrain](docs/terrain.md), [Tilemap](docs/tilemap.md),
[data tables](docs/data-tables.md). The descriptions of the tools and the messages of the bridge are in English.

## Contributing

Bug reports from real projects are especially welcome, above all from macOS, Linux, HDRP and large projects. See [CONTRIBUTING.md](CONTRIBUTING.md).
Report vulnerabilities privately, see [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE).

Playwarden is not sponsored by or affiliated with Unity Technologies or its affiliates. Unity is a trademark or registered trademark of
Unity Technologies or its affiliates in the U.S. and elsewhere.
