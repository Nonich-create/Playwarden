# Playwarden

English | [Русский](README.ru.md)

**An AI agent bridge for Unity.** Playwarden lets Claude Code read, change and playtest a Unity project through the running editor,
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
