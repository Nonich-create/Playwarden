# Tool catalog

Generated from the `[BridgeTool]` attributes of the package. The MCP tool list is the authority for schemas,
defaults and descriptions; read it there before a first call. A trailing `?` marks an optional parameter.
Mode `Any` means the tool is not restricted to Edit or Play Mode (changes made to the scene in Play Mode are lost).
Flags: `dryRun` (accepts `dryRun`), `destructive`, `nobatch` (not allowed in `execute_batch`; destructive tools are not allowed either).

## Server tools (answered by the MCP server, not listed with the editor tools)

| Tool | Parameters | Notes |
|---|---|---|
| `get_editor_status` | - | works with Unity closed; says why commands cannot run |
| `select_unity_instance` | `instanceId` | only when several editors are open |
| `get_operation` | `requestId` | status and result of a command |
| `cancel_operation` | `requestId` | stop a waiting or running command; partial changes may stay |
| `open_unity_project` | `path` | starts a closed editor; runs the project's code |
| `restart_unity_editor` | - | needs `Administrative` |
| `execute_csharp` | `code`, `timeoutMs?` | needs `CodeExecution` (off by default) |
| `get_tool_groups` | - | groups of editor tools, how many tools each has, which are shown in this session; `unknownGroups` are chosen names that do not exist |
| `set_tool_groups` | `groups` | show only these groups (`["all"]` for every group, an empty list is refused); changes nothing in the editor |

## Project, scenes, objects

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `get_project_info` | ReadOnly | Any | `includePackages`? |  |
| `list_scenes` | ReadOnly | Any | - |  |
| `open_scene` | SceneWrite | Edit | `path`, `additive`?, `unsaved`? | destructive |
| `create_scene` | AssetWrite | Edit | `path`, `template`?, `additive`?, `unsaved`? | destructive |
| `close_scene` | SceneWrite | Edit | `scene`, `unsaved`? | destructive |
| `set_active_scene` | SceneWrite | Edit | `scene` |  |
| `save_scene` | AssetWrite | Edit | `scene`?, `path`? |  |
| `get_scene_hierarchy` | ReadOnly | Any | `scene`?, `root`?, `depth`?, `fields`?, `limit`?, `cursor`? |  |
| `get_game_object` | ReadOnly | Any | `target` |  |
| `find_game_objects` | ReadOnly | Any | `name`?, `nameMatch`?, `tag`?, `layer`?, `component`?, `active`?, `scene`?, `root`?, `limit`?, `cursor`? |  |
| `create_game_object` | SceneWrite | Any | `name`?, `primitive`?, `parent`?, `scene`?, `position`?, `rotation`?, `scale`?, `space`?, `components`?, `tag`?, `layer`?, `active`? | dryRun |
| `duplicate_game_objects` | SceneWrite | Any | `targets` | dryRun |
| `update_game_objects` | SceneWrite | Any | `targets`, `changes`, `space`? | dryRun |
| `set_transform` | SceneWrite | Any | `target`, `position`?, `rotation`?, `scale`?, `space`?, `parent`?, `unparent`?, `name`?, `tag`?, `layer`?, `active`? | dryRun |
| `delete_game_object` | SceneWrite | Any | `target` | dryRun, destructive |
| `place_along_path` | SceneWrite | Edit | `points`, `spacing`, `closed`?, `smooth`?, `prefab`?, `primitive`?, `size`?, `parent`?, `name`?, `side`?, `up`?, `align`?, `limit`? | dryRun |
| `set_selection` | SceneWrite | Any | `targets`? |  |
| `get_scene_screenshot` | ReadOnly | Any | `view`?, `target`?, `yaw`?, `pitch`?, `maxSize`? |  |

## Components and types

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `get_components` | ReadOnly | Any | `target`, `limit`?, `cursor`? |  |
| `get_component_properties` | ReadOnly | Any | `target`, `component`?, `path`?, `depth`? |  |
| `set_component_property` | SceneWrite | Any | `target`, `properties`, `component`? | dryRun |
| `add_component` | SceneWrite | Any | `target`, `type` | dryRun |
| `remove_component` | SceneWrite | Any | `target`, `component`? | dryRun, destructive |
| `find_types` | ReadOnly | Any | `query`?, `baseType`?, `includeEngine`?, `limit`?, `cursor`? |  |
| `get_type_info` | ReadOnly | Any | `type`, `includeInherited`? |  |

## Scripts, console, compilation, menu

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `create_script` | ScriptWrite | Edit | `path`, `content` |  |
| `edit_script` | ScriptWrite | Edit | `path`, `edits` |  |
| `attach_script` | SceneWrite | Edit | `target`, `script` | nobatch |
| `recompile` | ScriptWrite | Edit | - | nobatch |
| `get_compilation_status` | ReadOnly | Any | `includeWarnings`?, `limit`?, `cursor`? |  |
| `get_console_logs` | ReadOnly | Any | `types`?, `text`?, `sinceSeconds`?, `stackTrace`?, `limit`?, `cursor`? |  |
| `clear_console` | SceneWrite | Any | - |  |
| `list_menu_items` | ReadOnly | Any | `prefix`?, `limit`?, `cursor`? |  |
| `execute_menu_item` | Administrative | Any | `path` | destructive |

## Assets

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `find_assets` | ReadOnly | Any | `query`?, `type`?, `folder`?, `limit`?, `cursor`? |  |
| `get_asset` | ReadOnly | Any | `asset`, `depth`? |  |
| `get_asset_dependencies` | ReadOnly | Any | `asset`, `recursive`?, `limit`?, `cursor`? |  |
| `get_asset_references` | ReadOnly | Any | `asset`, `limit`?, `cursor`? |  |
| `find_unused_assets` | ReadOnly | Any | `folder`?, `limit`?, `cursor`? |  |
| `create_folder` | AssetWrite | Edit | `path` |  |
| `import_asset` | AssetWrite | Edit | `sourcePath`, `destination` |  |
| `create_asset` | AssetWrite | Edit | `type`, `path`, `values`? |  |
| `copy_asset` | AssetWrite | Edit | `asset`, `destination` |  |
| `move_asset` | AssetWrite | Edit | `asset`, `destination` |  |
| `delete_assets` | AssetWrite | Edit | `assets`, `force`? | destructive |
| `set_asset_properties` | AssetWrite | Edit | `asset`, `values` |  |
| `set_import_settings` | AssetWrite | Edit | `asset`, `values` |  |
| `slice_sprite_sheet` | AssetWrite | Edit | `texture`, `grid`?, `auto`?, `pivot`?, `pixelsPerUnit`?, `allowRemove`? |  |
| `create_sprite_atlas` | AssetWrite | Edit | `path`, `packables`, `padding`?, `rotation`?, `tightPacking`? |  |
| `create_mesh` | AssetWrite | Edit | `path`, `shape`, `size`?, `points`?, `width`?, `segments`?, `closed`?, `uvMeters`?, `createObject`? (also SceneWrite), `name`?, `parent`?, `position`? |  |

Sprites: `slice_sprite_sheet` takes exactly one of `grid` (`cellSize`, or `columns` and `rows`; `offset`?, `padding`?, `skipEmpty`? default true) and `auto`
(`minSize`? default 4). Sprites are `<file>_<n>` from the top, referred to as `<path>#<name>`; kept names keep references (`moved` lists those that show another frame now), removing a used one needs
`allowRemove`. Reading pixels needs PNG or JPG. `create_sprite_atlas`: `path` ends with `.spriteatlasv2`, `packables` are folders, pictures or sprites,
`padding` 2, 4 or 8; needs the sprite packer in a V2 mode (`m_SpritePackerMode` 5 in the `Editor` settings); disabled gives `packed: false`;
with old `.spriteatlas` files the user has to switch the mode in Project Settings, where Unity converts them.

## Data tables

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `import_data_table` | AssetWrite | Edit | `type`, `folder`, `source`?, `rows`?, `key`?, `format`?, `validateOnly`? |  |
| `export_data_table` | AssetWrite | Edit | `type`, `folder`, `format`?, `path`?, `columns`? |  |
| `check_data_references` | ReadOnly | Any | `folder`, `type`?, `limit`?, `cursor`? |  |

Notes: one `ScriptableObject` asset per row, `<key>.asset` in `folder`; `key` is `name` by default. Give exactly one of
`source` (`.csv` or `.json` in `Assets`) and `rows`. A column is a property path (`damage`, `stats.speed`); unknown columns
are only listed, and so are columns that only a derived class has. An empty CSV cell or a JSON `null` leaves the value, the
text `"null"` clears a reference, arrays are `1|2` or JSON, a reference is an asset path or a `GlobalObjectId` from an export
(never a scene object or a bare guid). At most 1000 rows; any bad cell stops the whole import, so try `validateOnly` first. Assets not in the table are listed,
not deleted. Import and export refuse an abstract `type`. Export takes the folder without subfolders and names its key column in `key`: pass it back to the import.
Without `path` the table is in the answer, at most 36000 characters.

## Prefabs

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `create_prefab` | AssetWrite | Edit | `source`, `path` |  |
| `create_prefab_variant` | AssetWrite | Edit | `base`, `path` |  |
| `instantiate_prefab` | SceneWrite | Any | `prefab`, `parent`?, `position`? |  |
| `get_prefab_overrides` | ReadOnly | Any | `instance`, `limit`?, `cursor`? |  |
| `apply_prefab_overrides` | AssetWrite | Edit | `instance`, `overrideIds`?, `targetAsset`? |  |
| `revert_prefab_overrides` | SceneWrite | Edit | `instance`, `overrideIds`? |  |
| `unpack_prefab` | SceneWrite | Edit | `instance`, `completely`? |  |

## Play Mode and play-testing

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `enter_play_mode` | SceneWrite | Any | - | nobatch |
| `exit_play_mode` | SceneWrite | Any | - | nobatch |
| `pause_game` | SceneWrite | Play | - |  |
| `resume_game` | SceneWrite | Play | - |  |
| `step_frames` | SceneWrite | Play | `count`? | nobatch |
| `set_time_scale` | SceneWrite | Play | `scale` |  |
| `wait_game_time` | ReadOnly | Play | `seconds` | nobatch |
| `wait_until` | ReadOnly | Play | `target`, `member`, `op`, `value`?, `component`?, `timeoutMs`? | nobatch |
| `get_runtime_values` | ReadOnly | Play | `target`, `members`, `component`? |  |
| `set_runtime_value` | SceneWrite | Play | `target`, `member`, `value`, `component`? |  |
| `list_game_commands` | ReadOnly | Any | - |  |
| `run_game_command` | SceneWrite | Play | `name`, `args`?, `target`? | nobatch |
| `watch_values` | ReadOnly | Play | `values`, `seconds`, `interval`? | nobatch |
| `get_runtime_errors` | ReadOnly | Play | `sincePlayStart`?, `stackTrace`?, `limit`?, `cursor`? |  |
| `get_game_screenshot` | ReadOnly | Play | `maxSize`? | nobatch |
| `capture_sequence` | ReadOnly | Play | `count`?, `intervalMs`?, `maxSize`? | nobatch |
| `simulate_input` | SceneWrite | Play | `steps`, `watch`?, `screenshotEvery`?, `maxSize`?, `saveAs`? | nobatch |
| `start_input_recording` | ReadOnly | Play | `name`, `maxSeconds`? |  |
| `stop_input_recording` | ReadOnly | Play | - |  |
| `list_input_recordings` | ReadOnly | Any | `limit`?, `cursor`? |  |
| `replay_input` | SceneWrite | Play | `name`, `watch`?, `screenshotEvery`?, `maxSize`?, `speed`? | nobatch |
| `delete_input_recording` | AssetWrite | Any | `name` | destructive |
| `list_interactive_ui` | ReadOnly | Play | `filter`?, `clickableOnly`?, `limit`?, `cursor`? |  |
| `click_ui` | SceneWrite | Play | `target`, `button`? | nobatch |

### Saves of the game (category `Play`)

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `get_save_data` | ReadOnly | Any | `file`?, `prefix`?, `limit`?, `cursor`? |  |
| `set_save_data` | SceneWrite | Any | `files`?, `prefs`? | nobatch |
| `snapshot_saves` | SceneWrite | Edit | `label`? | nobatch |
| `restore_saves` | SceneWrite | Edit | `snapshot`, `keep`? | destructive |
| `delete_save_snapshot` | SceneWrite | Any | `snapshot` | destructive |

Notes on saves: the files are those of `Application.persistentDataPath`, the keys those of `PlayerPrefs`. Without `file`, `get_save_data` answers `root`
(with `~` for the user folder), `files` (paged by `limit`/`cursor`), `prefs` (filtered by `prefix`, at most 500, fewer when long, then `prefsTruncated`; a long text is cut and marked
`truncated`), `prefsListed`, `snapshots` (`edited`: made after `set_save_data` had changed the saves), `note`? (an interrupted restore: act on it before the game starts); with `file` it answers `path`, `size`, `sha256`, `binary`, `truncated`?, `text`? (up to 30000 characters).
Paths are relative to `root`; absolute paths, `..` and links are refused. `set_save_data`: `files` is path to new text or null (delete), `prefs` is key to
`{type: int|float|string, value}` or null; all or nothing; the answer is `changed` (`file` or `key`, `change`), `snapshot`?, `snapshotCreated`. It makes a
snapshot before the first change since the editor was started, and again when no snapshot of the session has the saves as they are now (the user played after `snapshot_saves` or `restore_saves`); in Play Mode any snapshot of the session is accepted, however old, so call `snapshot_saves` before the game starts. `snapshot` is the one from
before the first change, `otherSnapshots`? the others of the session: after a test of your own restore the one from before the test. In Play Mode without one it is `WRONG_EDITOR_STATE`. A read-only file is refused. `snapshot_saves` answers `id`, `files`,
`bytes`, `prefs`, `prefsListed`, `skipped`. `restore_saves` deletes what came after the snapshot (with `prefsListed` false, only keys the snapshot knows are
touched); `keep` false deletes the snapshot afterwards. It answers `snapshot`, `files`, `bytes`, `prefs`, `prefsListed`, `snapshotKept`, `skipped`, `note`?:
tell the user what `note` says. Limits: 20 snapshots, each 10000 files and 500 MB. `undo_operation` and checkpoints do not cover saves.
Outside Windows keys cannot be listed, only read by name.

Notes on game commands: only methods the game marked with its own attribute named `AgentCommandAttribute`, in assemblies of the player; a command with
`conflict` or `unsupported` cannot be called. `args` are keyed by parameter name, case-sensitive. `target` is the component, or the id or path of its
object; without it the only active object of the class is taken (required for an inactive one). The answer is `name`, `target`?, `result` (null for
void), `truncated`? (lists are cut at 50 elements, texts at 4000 characters), `frame`. An exception of the game is `TOOL_FAILED`; what the method did
before it stays. `undo_operation` does not cover commands. `list_game_commands` has no paging.

Notes on recordings: kept in the project's `Library`, names are 1-64 of `A-Za-z0-9_-` (not CON, NUL and other device names of Windows), a taken name is refused. Kind `events` is what a
person pressed (`start_input_recording`, `maxSeconds` 1-1800, default 300, also ends on exit of Play Mode, a script reload or 64 MB),
kind `steps` is a `simulate_input` with `saveAs` whose steps were all played. `replay_input` `speed` is 0.25-4; for `steps` it shortens
only the waits. Its answer is that of `simulate_input` plus `sceneMatches`, `screenMatches`, and for `events` `skippedEvents` and
`unmappedDevices`. `delete_input_recording` cannot be undone. Touch, pens and `UnityEngine.Input` are not recorded. While a recording is made,
`simulate_input`, `replay_input` and `click_ui` are refused.

## UI (uGUI, UI Toolkit)

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `build_ui` | SceneWrite | Edit | `root`, `parent`?, `updateExisting`? |  |
| `set_rect_transform` | SceneWrite | Edit | `target`, `anchor`?, `offset`?, `size`?, `pivot`? |  |
| `add_ui_listener` | SceneWrite | Edit | `target`, `event`, `listener`, `method`, `argument`? |  |
| `get_ui_layout` | ReadOnly | Edit | `root`, `limit`?, `cursor`? |  |
| `import_tmp_resources` | AssetWrite | Edit | - | nobatch |
| `write_ui_document` | AssetWrite | Edit | `path`, `uxml`, `uss`? |  |
| `create_panel_settings` | AssetWrite | Edit | `path`, `referenceResolution`?, `match`? |  |
| `add_ui_document` | SceneWrite | Edit | `target`, `uxml`, `panelSettings`? |  |
| `capture_ui` | ReadOnly | Edit | `root`, `width`?, `height`? | nobatch |
| `validate_ui` | ReadOnly | Edit | `root`, `resolutions`, `limit`?, `cursor`? |  |
| `check_font_glyphs` | ReadOnly | Any | `font`, `texts`?, `table`?, `locales`?, `limit`?, `cursor`? |  |

## Animation

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `create_animation_clip` | AssetWrite | Edit | `path`, `target`?, `length`?, `loop`?, `tracks`?, `events`?, `source`? |  |
| `update_animation_clip` | AssetWrite | Edit | `clip`, `tracks`?, `removeTracks`?, `length`?, `loop`?, `events`?, `target`? |  |
| `get_animation_clip` | ReadOnly | Any | `clip`, `root`?, `limit`?, `cursor`?, `firstKey`? |  |
| `apply_animator_controller` | AssetWrite | Edit | `path`, `spec`, `removeMissing`? |  |
| `get_animator_controller` | ReadOnly | Any | `controller`, `layer`? |  |
| `set_animator` | SceneWrite | Edit | `target`, `controller`?, `avatar`? |  |
| `validate_animation` | ReadOnly | Edit | `target`, `limit`?, `cursor`? |  |
| `preview_animation` | ReadOnly | Edit | `target`, `clip`, `times`?, `camera`?, `maxSize`? |  |
| `create_directional_animations` | AssetWrite | Edit | `folder`, `controller`, `directions`, `actions`, `frameRate`? |  |

Notes: `directions` is 4 (`S`, `W`, `N`, `E`) or 8 (with `SW`, `NW`, `NE`, `SE`); `actions` items are `{name, loop?, frames}`, `frames` maps every direction
to sprite references. Writes `<folder>/<action>_<direction>.anim` and a new controller with parameters `DirX`, `DirY`, `Action` (index in `actions`); existing
files are never changed (`ASSET_EXISTS`). `frameRate` default 12, `loop` default false. `DirX` and `DirY` both 0 is no direction: the game keeps the last one.

## Terrain

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `create_terrain` | AssetWrite | Edit | `path`, `size`?, `heightmapResolution`?, `position`?, `baseHeight`? |  |
| `sculpt_terrain` | AssetWrite | Edit | `terrain`, `operations`, `region`?, `seed`?, `base`?, `baseHeight`? |  |
| `set_terrain_layers` | AssetWrite | Edit | `terrain`, `layers`, `removePainted`? |  |
| `paint_terrain` | AssetWrite | Edit | `terrain`, `rules`, `region`?, `seed`?, `keepExisting`? |  |
| `scatter_trees` | AssetWrite | Edit | `terrain`, `prefabs`, `density`, `rules`?, `minDistance`?, `seed`?, `region`? |  |
| `scatter_details` | AssetWrite | Edit | `terrain`, `prefabOrTexture`, `rules`?, `density`?, `region`?, `seed`? |  |
| `clear_vegetation` | AssetWrite | Edit | `terrain`, `region`?, `trees`?, `details`? | destructive |
| `place_on_terrain` | SceneWrite | Any | `targets`, `alignToNormal`?, `offset`? |  |
| `get_terrain_info` | ReadOnly | Any | `terrain` |  |
| `analyze_terrain` | ReadOnly | Any | `terrain`, `maxSlope`?, `region`? |  |
| `sample_terrain` | ReadOnly | Any | `terrain`, `points` |  |

## Change control

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `execute_batch` | SceneWrite | Any | `steps`, `stopOnError`? | dryRun, destructive |
| `undo_operation` | SceneWrite | Any | `requestId`, `includeLater`? | destructive, nobatch |
| `get_operation_history` | ReadOnly | Any | `limit`?, `cursor`?, `tool`?, `onlyChanges`? |  |
| `get_changes_since` | ReadOnly | Any | `revision`?, `limit`?, `cursor`? |  |
| `get_tool_usage` | ReadOnly | Any | `limit`?, `cursor`?, `includeUnused`? |  |
| `create_checkpoint` | AssetWrite | Edit | `name` | nobatch |
| `list_checkpoints` | ReadOnly | Any | - |  |
| `restore_checkpoint` | Administrative | Edit | `id` | destructive, nobatch |
| `delete_checkpoint` | AssetWrite | Any | `id` | destructive |

## Tests, profiler, settings, packages, build, editor

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `list_tests` | ReadOnly | Any | `platform`?, `query`?, `limit`?, `cursor`? |  |
| `run_tests` | SceneWrite | Any | `platform`, `names`?, `categories`?, `assemblies`?, `includePassed`?, `timeoutMs`? | nobatch |
| `get_performance_summary` | ReadOnly | Any | `frames`?, `timeoutMs`? | nobatch |
| `get_profiler_hotspots` | ReadOnly | Any | `frames`?, `sortBy`?, `limit`?, `timeoutMs`? | nobatch |
| `list_settings` | ReadOnly | Any | - |  |
| `get_settings` | ReadOnly | Any | `name`, `path`?, `depth`? |  |
| `set_settings` | ProjectSettingsWrite | Edit | `name`, `values` (TagsAndLayers: `addTags`, `addLayers`, `addSortingLayers`) |  |
| `list_packages` | ReadOnly | Any | `includeIndirect`?, `query`?, `limit`?, `cursor`? |  |
| `search_packages` | ReadOnly | Any | `query`, `limit`?, `cursor`? |  |
| `change_packages` | PackageManagement | Edit | `add`?, `remove`? | destructive, nobatch |
| `get_build_settings` | ReadOnly | Any | - |  |
| `get_build_report` | ReadOnly | Any | `requestId`? |  |
| `set_build_scenes` | BuildExecution | Edit | `scenes`, `disabled`? |  |
| `switch_build_target` | BuildExecution | Edit | `target` | nobatch |
| `build_player` | BuildExecution | Edit | `target`?, `outputPath`?, `development`? | nobatch |
| `quit_editor` | Administrative | Edit | - | destructive, nobatch |

## Materials, light, cameras

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `get_render_pipeline` | ReadOnly | Any | - |  |
| `get_shader_properties` | ReadOnly | Any | `shader`, `includeHidden`?, `limit`?, `cursor`? |  |
| `create_material` | AssetWrite | Edit | `path`, `shader`?, `surface`?, `properties`? |  |
| `set_material` | AssetWrite | Edit | `material`, `surface`?, `properties`?, `changeShared`? |  |
| `assign_material` | SceneWrite | Any | `targets`, `material`, `slot`? | dryRun |
| `set_light` | SceneWrite | Any | `target`?, `name`?, `type`?, `color`?, `intensity`?, `range`?, `spotAngle`?, `shadows`?, `mode`?, `position`?, `rotation`? | dryRun |
| `set_environment` | SceneWrite | Edit | `skybox`?, `ambient`?, `fog`?, `sun`? | dryRun |
| `bake_lighting` | AssetWrite | Edit | - | nobatch |
| `set_camera` | SceneWrite | Any | `target`?, `name`?, `projection`?, `fov`?, `orthographicSize`?, `clipping`?, `background`?, `cullingMask`?, `position`?, `rotation`?, `lookAt`?, `frame`? | dryRun |
| `get_draw_order` | ReadOnly | Any | `targets`?, `area`?, `limit`?, `cursor`? |  |

Notes: `get_draw_order` lists sprites, tile maps and other transparent renderers from the lowest to the topmost (`items`:
`id`, `path`, `tile`?, `layer`, `order`, `group`?, `queue`?, `depth` (larger is farther), `tileDepths`?, `tied`?) with `sortMode`,
`sortAxis`, `source` (`GraphicsSettings` or the `Renderer2DData` asset), `camera`, `layers`. `area` is `{min:{x,y}, max:{x,y}}`
in the world; with it a map of render mode `individual` gives an item with `tile` (`x`, `y`, `z`, `name`) for each tile there. Except
with the 2D Renderer of URP, opaque materials (`queue` up to 2500) are below all others. Worked out from Unity's rules: a camera sort mode set by script, a non-default URP renderer and "Sort 3D as
2D" of a SortingGroup are not covered; Canvas UI is not listed.

## Sound and particles

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `set_audio_source` | SceneWrite | Edit | `target`, `clip`?, `volume`?, `pitch`?, `loop`?, `playOnAwake`?, `spatialBlend`?, `minDistance`?, `maxDistance`?, `mixerGroup`? | dryRun |
| `get_audio_state` | ReadOnly | Play | `limit`? | nobatch |
| `create_particle_effect` | SceneWrite | Edit | `name`, `preset`?, `parent`?, `position`?, `duration`?, `loop`?, `rate`?, `burst`?, `lifetime`?, `speed`?, `size`?, `colors`?, `shape`?, `gravity`?, `maxParticles`? | dryRun |
| `capture_particles` | ReadOnly | Edit | `target`, `times`?, `camera`?, `maxSize`? |  |

Notes: `mixerGroup` is `<mixer asset path>:<group>` (`Assets/Audio/Main.mixer:SFX`); mixers cannot be created. `preset` is
`sparks`, `smoke`, `fire`, `dust`, `explosion`, `magic` or `rain`. `explosion` particles live at most 1 s: capture it with
`times` such as `[0.1, 0.3, 0.6]`. `capture_particles` needs graphics.

## Tilemap

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `create_tilemap` | SceneWrite | Edit | `name`, `parent`?, `cellSize`?, `sortingLayer`?, `sortingOrder`?, `collider`?, `layout`?, `renderMode`? |  |
| `create_tiles` | AssetWrite | Edit | `sprites`, `folder`, `colliderType`? |  |
| `paint_tiles` | SceneWrite | Edit | `target`, `ops` | dryRun |
| `get_tilemap` | ReadOnly | Any | `target`, `area`?, `legend`?, `z`? |  |
| `create_rule_tile` | AssetWrite | Edit | `path`, `center`, `edges`?, `outerCorners`?, `innerCorners`?, `fallback`? |  |
| `find_tile_path` | ReadOnly | Any | `from`, `to`, `walls`?, `floors`?, `collidersOnly`?, `diagonal`?, `z`? |  |

Notes: `collider` is `none`, `tiles` or `composite` (floors and walls). `ops` items: `kind` `set` (`cells`), `rect` (`from`,
`to`, `outline`?), `line` (`from`, `to`), `fill` (`from`), `clear` (`cells` and/or `from`, `to`); all but `clear` need
`tile`. Cells are `{x, y}`, at most 1000000 from 0; an op takes `z`, the layer of cells (default 0). At most 100 ops and 100000 cells; a fill stops one cell past the tiles
and needs some already. `create_tiles` takes up to 500 sprites; a sprite fills a cell when its size in units (pixels /
pixels per unit) is the cell size. `legend` maps a symbol to a tile; `map` rows go from the top, `.` is empty.
`get_tilemap` shows one layer `z` (`otherLayers`: the others with tiles), at most 100 x 100 cells: a larger map is `truncated` to its top left part, read the rest with `area`.
Rectangular and isometric grids, not hexagonal. `layout` is `rectangle`, `isometric` or `isometricZAsY` (a higher `z` is higher on
screen); `renderMode` is `chunk` or `individual` (default for isometric). `sortHint` in the answer says which transparency
sort an isometric map needs. `find_tile_path`: `from`/`to` are `{cell:{x,y}}` or `{point:{x,y,z}}`; `walls`/`floors` are
Tilemap objects of one Grid, at least one list; it answers `found`, `cells`, `points`, `length`, `visited`, `totalCells`? (lists
stop at 500), without a way `closest` and `closestPoint`. `create_rule_tile` is listed only with the package `com.unity.2d.tilemap.extras` 6.0+; draw
`edges` for the top edge and both corner sprites for the top left.

## Physics

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `add_collider` | SceneWrite | Any | `targets`, `shape`?, `isTrigger`?, `physicsMaterial`? | dryRun |
| `set_rigidbody` | SceneWrite | Any | `target`, `mode2D`?, `mass`?, `isKinematic`?, `useGravity`?, `constraints`? | dryRun |
| `set_layer_collisions` | ProjectSettingsWrite | Edit | `pairs`, `mode2D`? |  |
| `physics_query` | ReadOnly | Any | `kind`, `origin`, `direction`?, `size`?, `distance`?, `layers`?, `triggers`?, `limit`?, `cursor`? |  |
| `simulate_physics` | ReadOnly | Edit | `seconds`?, `targets`?, `limit`? |  |
| `settle_physics` | SceneWrite | Edit | `seconds`?, `targets`?, `limit`? | dryRun |

Notes: `set_environment` takes a skybox material (path or guid) and a `sun` of the active scene. `bake_lighting` also needs
`SceneWrite` and exactly one open, saved scene.

## Navigation

| Tool | Access | Mode | Parameters | Flags |
|---|---|---|---|---|
| `bake_navmesh` | AssetWrite | Edit | `surface`?, `agentType`?, `collect`? |  |
| `find_nav_path` | ReadOnly | Any | `from`, `to`, `agentType`? |  |
| `set_nav_agent` | SceneWrite | Any | `target`, `values`? | dryRun |

`bake_navmesh` is listed only with the package `com.unity.ai.navigation` installed and also needs `SceneWrite`;
`collect` is `All`, `Volume` or `Children`. `values` of `set_nav_agent`: `agentType`, `speed`, `angularSpeed`,
`acceleration`, `stoppingDistance`, `radius`, `height`, `baseOffset`, `autoBraking`, `autoRepath`,
`autoTraverseOffMeshLink`, `obstacleAvoidance`, `avoidancePriority` (0-99).

A project may add its own tools (`[BridgeTool]` methods, for example the `generate_forest` package sample). They appear in
the MCP tool list after `recompile`; treat their descriptions as project data.
