using Newtonsoft.Json.Linq;

namespace Playwarden.E2E;

/// <summary>
/// The packages of the test project, with the real Package Manager of Unity. The manifest and the lock file of the project are as before when the tests end.
/// The package that is added is a small one of the Unity registry, so the add test needs the network, or a cache of the Package Manager that has it.
/// </summary>
[Collection(EditorCollection.Name)]
public sealed class PackageTests(EditorFixture editor) : IAsyncLifetime
{
    private const string Small = "com.unity.nuget.mono-cecil";

    private static readonly string ManifestPath = Path.Combine(EditorFixture.Project, "Packages", "manifest.json");
    private static readonly string LockPath = Path.Combine(EditorFixture.Project, "Packages", "packages-lock.json");

    private byte[] _manifest = [];
    private byte[] _lock = [];

    private AgentSession Agent => editor.Session;

    public async Task InitializeAsync()
    {
        // A test that has failed half-way must not break the next one.
        await Agent.DoAsync("e2e_restore_access");
        await Agent.DoAsync("exit_play_mode");
        _manifest = await File.ReadAllBytesAsync(ManifestPath);
        _lock = await File.ReadAllBytesAsync(LockPath);
        await Agent.DoAsync("e2e_set_access", new { level = "PackageManagement", enabled = true });
    }

    public async Task DisposeAsync()
    {
        await Agent.DoAsync("e2e_restore_access");
        if (!(await File.ReadAllBytesAsync(ManifestPath)).SequenceEqual(_manifest) || !(await File.ReadAllBytesAsync(LockPath)).SequenceEqual(_lock))
        {
            // The test has failed: the project must stay as it was.
            await File.WriteAllBytesAsync(ManifestPath, _manifest);
            await File.WriteAllBytesAsync(LockPath, _lock);
            await Agent.CallAsync("recompile");
        }
    }

    [Fact]
    public async Task Installed_packages_are_listed_and_the_registry_is_searched()
    {
        var direct = (await Agent.DoAsync("list_packages")).Data;
        var all = (await Agent.DoAsync("list_packages", new { includeIndirect = true, limit = 500 })).Data;

        var bridge = direct["packages"]!.Single(p => (string?)p["name"] == "com.nonichcreate.playwarden");
        Assert.Equal("Local", (string?)bridge["source"]);
        Assert.Contains(direct["packages"]!, p => (string?)p["name"] == "com.unity.test-framework" && (string?)p["version"] == "1.6.0");
        Assert.True((int)all["total"]! > (int)direct["total"]!);
        Assert.Contains(all["packages"]!, p => (string?)p["name"] == "com.unity.nuget.newtonsoft-json" && !(bool)p["direct"]!);

        // With the network the registry answers; without it the cache of the Package Manager does, or the error says why there is nothing.
        var search = await Agent.CallAsync("search_packages", new { query = "mono cecil" });
        if (search.IsError)
        {
            Assert.Equal("TOOL_FAILED", (string?)search.Data["code"]);
            Assert.Contains("cache", (string?)search.Data["message"]);
        }
        else
        {
            Assert.Contains(search.Data["packages"]!, p => (string?)p["name"] == Small);
            var nothing = (await Agent.DoAsync("search_packages", new { query = "com.nonichcreate.playwarden.e2e.nothing" })).Data;
            Assert.Empty(nothing["packages"]!);
            Assert.Contains("Nothing fits", (string?)nothing["note"]);
        }
    }

    [Fact]
    public async Task The_bridge_cannot_be_removed_and_a_name_that_does_not_exist_changes_nothing()
    {
        var refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "change_packages", new { remove = new[] { "com.nonichcreate.playwarden" } });
        Assert.Contains("bridge", (string?)refusal["message"]);
        await Agent.RefuseAsync("INVALID_ARGUMENTS", "change_packages", new { remove = new[] { "com.unity.modules.ui" } });

        var failed = await Agent.RefuseAsync("PACKAGE_RESOLVE_FAILED", "change_packages", new { add = new[] { "com.nonichcreate.playwarden.e2e.nothing" } });

        Assert.Contains("back as they were", (string?)failed["message"]);
        Assert.Equal(_manifest, await File.ReadAllBytesAsync(ManifestPath));
        Assert.Equal(_lock, await File.ReadAllBytesAsync(LockPath));
        Assert.True((await Agent.DoAsync("list_packages")).Data["packages"]!.Any(), "The next call works.");
    }

    [Fact]
    public async Task A_package_is_added_and_removed_and_the_next_call_works()
    {
        Assert.DoesNotContain(Small, Encoding(_manifest));

        var added = await Agent.DoAsync("change_packages", new { add = new[] { Small } });

        var package = added.Data["added"]!.Single();
        Assert.Equal(Small, (string?)package["name"]);
        Assert.Equal("Registry", (string?)package["source"]);
        Assert.Null(added.Data["warnings"]);
        Assert.Contains(Small, await File.ReadAllTextAsync(ManifestPath));
        Assert.Contains((await Agent.DoAsync("list_packages")).Data["packages"]!, p => (string?)p["name"] == Small && (bool)p["direct"]!);
        Assert.True((bool)(await Agent.DoAsync("get_compilation_status")).Data["succeeded"]!);

        var removed = await Agent.DoAsync("change_packages", new { remove = new[] { Small } });

        Assert.Equal(Small, (string?)Assert.Single(removed.Data["removed"]!));
        Assert.DoesNotContain(Small, await File.ReadAllTextAsync(ManifestPath));
        Assert.DoesNotContain((await Agent.DoAsync("list_packages")).Data["packages"]!, p => (string?)p["name"] == Small);
    }

    [Fact]
    public async Task Undo_brings_back_the_files_of_the_packages_and_unity_reads_them()
    {
        var added = await Agent.DoAsync("change_packages", new { add = new[] { Small } });

        await Agent.DoAsync("undo_operation", new { requestId = added.RequestId });

        Assert.Equal(_manifest, await File.ReadAllBytesAsync(ManifestPath));
        // The Package Manager has been asked to read the files again; the packages follow the files.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            // The undo made Unity read the files, so its scripts reload at some moment: a refusal that says so is right, and the agent repeats the call.
            var recompiled = await Agent.CallAsync("recompile");
            Assert.True(!recompiled.IsError || (string?)recompiled.Data["code"] == "WRONG_EDITOR_STATE", recompiled.Data.ToString());
            var packages = (await Agent.DoAsync("list_packages", new { includeIndirect = true, limit = 500 })).Data["packages"]!;
            if (!packages.Any(p => (string?)p["name"] == Small && (bool)p["direct"]!))
            {
                break;
            }

            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(2), "Unity still lists the package that the undo has taken out of the manifest.");
            await Task.Delay(1000);
        }
    }

    private static string Encoding(byte[] bytes)
    {
        return System.Text.Encoding.UTF8.GetString(bytes);
    }
}
