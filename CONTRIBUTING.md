# Contributing

Issues and pull requests are welcome in English or Russian. For a large change, open an issue first.

## Before a pull request

```powershell
dotnet test Playwarden.sln
dotnet format Playwarden.sln --verify-no-changes
```

GitHub runs the same two checks. Changes of the Unity package also need the tests in the editor, which need an installed and activated Unity 6000.3:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -Quick
powershell -NoProfile -ExecutionPolicy Bypass -File tools/test-unity.ps1 -Platform EditMode -TimeoutMinutes 60
```

The first skips the slow tests. The second is the full run and takes about 30 minutes. If you could not run them, say so in the pull request.

## Rules

- Code, comments, logs and the texts of tools are in English. The detailed documentation is in Russian for now.
- Keep the `.meta` files: add, move and delete them together with their files.
- Before you change an area, read its file in [docs/pitfalls](docs/pitfalls). The rules for assemblies and tools are in [CLAUDE.md](CLAUDE.md)
  and [docs/custom-tools.md](docs/custom-tools.md) (both in Russian).
- Do not attach logs without checking them: they may hold tokens.

By contributing you agree that your contribution is licensed under the [MIT license](LICENSE).
