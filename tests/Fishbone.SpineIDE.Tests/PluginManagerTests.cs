using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using NuGet.Versioning;
using SpineIDE.Services;

namespace Fishbone.SpineIDE.Tests;

public sealed class PluginManagerTests : IDisposable
{
    private readonly string _plugins = Path.Combine(Path.GetTempPath(), $"fishbone-plugin-manager-{Guid.NewGuid():N}");
    private readonly FakeFeed _feed = new();
    private readonly PluginManager _manager;

    public PluginManagerTests() => _manager = new PluginManager(_plugins, new HttpClient(_feed), "https://feed.test/index.json");

    public void Dispose()
    {
        // a dll a test loaded stays locked on windows, so the folder only goes where it can
        try { Directory.Delete(_plugins, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Host => PluginManager.HostFishboneVersion.ToNormalizedString();
    private string Folder(string id) => Path.Combine(_plugins, id);

    [Fact]
    public async Task Install_UnpacksThePluginAndItsDependenciesFlat()
    {
        // the net8.0 group is the one followed. Fishbone isn't on the feed, so fetching it would fail
        _feed.Add("Fishbone.Plugins.Demo", "1.0.0", files: new() { ["lib/net8.0/Demo.dll"] = "demo" }, dependencies: $"""
            <group targetFramework="net8.0">
              <dependency id="Fishbone" version="{Host}" />
              <dependency id="Dep.Lib" version="1.0.0" />
            </group>
            <group targetFramework=".NETStandard2.0">
              <dependency id="Wrong.Dep" version="1.0.0" />
            </group>
            """);
        // the lowest version the range allows is the one picked
        foreach (string version in new[] { "0.9.0", "1.0.0", "1.5.0" })
            _feed.Add("Dep.Lib", version, files: new()
            {
                ["lib/netstandard2.0/Dep.dll"] = "netstandard " + version,
                ["lib/net8.0/Dep.dll"] = "net8 " + version,
                ["lib/net8.0/Dep.xml"] = "docs",
                ["runtimes/win-x64/native/dep_native.dll"] = "windows",
                ["runtimes/linux-x64/native/libdep.so"] = "linux",
            });

        var reports = new List<string>();
        PluginChange change = await _manager.InstallAsync("Fishbone.Plugins.Demo", "1.0.0", new SyncProgress(reports.Add));

        Assert.Equal(PluginChange.Done, change);
        Assert.Equal(["downloading Fishbone.Plugins.Demo 1.0.0", "downloading Dep.Lib 1.0.0"], reports);
        string folder = Folder("Fishbone.Plugins.Demo");
        Assert.Equal("demo", File.ReadAllText(Path.Combine(folder, "Demo.dll")));
        Assert.Equal("net8 1.0.0", File.ReadAllText(Path.Combine(folder, "Dep.dll")));
        Assert.False(File.Exists(Path.Combine(folder, "Dep.xml")));
        Assert.Equal(OperatingSystem.IsWindows(), File.Exists(Path.Combine(folder, "dep_native.dll")));
        Assert.Equal(OperatingSystem.IsLinux(), File.Exists(Path.Combine(folder, "libdep.so")));
        InstalledPlugin installed = Assert.Single(_manager.Installed());
        Assert.Equal(("Fishbone.Plugins.Demo", "1.0.0", false, (string?)null), (installed.Id, installed.Version, installed.RemovalPending, installed.UpdatePending));
    }

    [Fact]
    public async Task Search_OffersOnlyOurPrefix_FromTheAllowedOwners()
    {
        _feed.Add("Fishbone.Plugins.Ours", "1.0.0");
        _feed.Add("Fishbone.Plugins.Ours", "1.2.0-alpha.1");
        _feed.Add("Fishbone.Plugins.Lookalike", "9.0.0", owners: ["someone-else"]);
        _feed.Add("Fishbone.Unrelated", "1.0.0");

        IReadOnlyList<AvailablePlugin> found = await _manager.SearchAsync();

        AvailablePlugin only = Assert.Single(found);
        Assert.Equal(("Fishbone.Plugins.Ours", "1.2.0-alpha.1"), (only.Id, only.Version));
    }

    [Fact]
    public async Task Install_RefusesAPackageSomeoneElseOwns()
    {
        _feed.Add("Fishbone.Plugins.Lookalike", "1.0.0", owners: ["someone-else"]);

        await Assert.ThrowsAsync<PluginInstallException>(() => _manager.InstallAsync("Fishbone.Plugins.Lookalike", "1.0.0"));

        Assert.Empty(_manager.Installed());
        Assert.Equal(0, _feed.Downloads);
    }

    [Fact]
    public async Task Install_RefusesAPluginBuiltForANewerFishbone()
    {
        NuGetVersion host = PluginManager.HostFishboneVersion;
        _feed.Add("Fishbone.Plugins.Future", "1.0.0", dependencies: $"""
            <group targetFramework="net8.0">
              <dependency id="Fishbone" version="{host.Major}.{host.Minor + 1}.0" />
            </group>
            """);

        var error = await Assert.ThrowsAsync<PluginInstallException>(() => _manager.InstallAsync("Fishbone.Plugins.Future", "1.0.0"));

        Assert.Contains("Update SpineIDE", error.Message);
        Assert.Empty(_manager.Installed());
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_plugins, ".pending")));
    }

    [Fact]
    public async Task Update_OfAPluginNothingHasOpen_IsDoneRightAway()
    {
        _feed.Add("Fishbone.Plugins.Demo", "1.0.0", files: new() { ["lib/net8.0/Old.dll"] = "old" });
        _feed.Add("Fishbone.Plugins.Demo", "2.0.0", files: new() { ["lib/net8.0/New.dll"] = "new" });
        await _manager.InstallAsync("Fishbone.Plugins.Demo", "1.0.0");

        PluginChange change = await _manager.InstallAsync("Fishbone.Plugins.Demo", "2.0.0");

        Assert.Equal(PluginChange.Done, change);
        Assert.Equal("2.0.0", Assert.Single(_manager.Installed()).Version);
        // the old version's files go with it
        Assert.Equal(["New.dll", "plugin.json"], Directory.GetFiles(Folder("Fishbone.Plugins.Demo")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void Remove_DeletesAFolderNothingHasOpen_EvenOneCopiedByHand()
    {
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Folder("ByHand")).FullName, "ByHand.dll"), "");
        InstalledPlugin manual = Assert.Single(_manager.Installed());
        Assert.Equal(("ByHand", (string?)null), (manual.Id, manual.Version));

        PluginChange change = _manager.Remove("ByHand");

        Assert.Equal(PluginChange.Done, change);
        Assert.False(Directory.Exists(Folder("ByHand")));
        Assert.Empty(_manager.Installed());
    }

    // windows keeps an open file's folder from moving, the way a loaded plugin's dll does
    [Fact]
    public async Task Remove_OfAPluginInUse_WaitsForApplyPending()
    {
        if (!OperatingSystem.IsWindows())
            return;
        _feed.Add("Fishbone.Plugins.Demo", "1.0.0", files: new() { ["lib/net8.0/Demo.dll"] = "demo" });
        await _manager.InstallAsync("Fishbone.Plugins.Demo", "1.0.0");

        using (File.Open(Path.Combine(Folder("Fishbone.Plugins.Demo"), "Demo.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(PluginChange.NeedsRestart, _manager.Remove("Fishbone.Plugins.Demo"));
            Assert.True(Assert.Single(_manager.Installed()).RemovalPending);
            // nothing was deleted while in use: the plugin keeps working until the restart
            Assert.True(File.Exists(Path.Combine(Folder("Fishbone.Plugins.Demo"), "Demo.dll")));
            _manager.ApplyPending();
            Assert.True(Directory.Exists(Folder("Fishbone.Plugins.Demo")));
        }

        _manager.ApplyPending();

        Assert.False(Directory.Exists(Folder("Fishbone.Plugins.Demo")));
        Assert.Empty(_manager.Installed());
    }

    [Fact]
    public async Task Update_OfAPluginInUse_IsSwappedInByApplyPending()
    {
        if (!OperatingSystem.IsWindows())
            return;
        _feed.Add("Fishbone.Plugins.Demo", "1.0.0", files: new() { ["lib/net8.0/Demo.dll"] = "one" });
        _feed.Add("Fishbone.Plugins.Demo", "2.0.0", files: new() { ["lib/net8.0/Demo.dll"] = "two" });
        await _manager.InstallAsync("Fishbone.Plugins.Demo", "1.0.0");

        using (File.Open(Path.Combine(Folder("Fishbone.Plugins.Demo"), "Demo.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(PluginChange.NeedsRestart, await _manager.InstallAsync("Fishbone.Plugins.Demo", "2.0.0"));
            InstalledPlugin waiting = Assert.Single(_manager.Installed());
            Assert.Equal(("1.0.0", "2.0.0"), (waiting.Version, waiting.UpdatePending));
        }

        _manager.ApplyPending();

        InstalledPlugin updated = Assert.Single(_manager.Installed());
        Assert.Equal(("2.0.0", (string?)null), (updated.Version, updated.UpdatePending));
        Assert.Equal("two", File.ReadAllText(Path.Combine(Folder("Fishbone.Plugins.Demo"), "Demo.dll")));
        Assert.False(Directory.Exists(Path.Combine(_plugins, ".pending")));
    }

    [Fact]
    public async Task Update_OfAPluginLoadedInThisProcess_NeedsARestart()
    {
        // any assembly next to the tests that isn't loaded yet stands in for the plugin
        var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string stand = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
            .First(dll => !loaded.Contains(Path.GetFileNameWithoutExtension(dll)) && IsAssembly(dll));
        _feed.Add("Fishbone.Plugins.Demo", "1.0.0");
        _feed.Add("Fishbone.Plugins.Demo", "2.0.0");
        await _manager.InstallAsync("Fishbone.Plugins.Demo", "1.0.0");
        string copy = Path.Combine(Folder("Fishbone.Plugins.Demo"), Path.GetFileName(stand));
        File.Copy(stand, copy);
        // LoadFile, since LoadFrom would hand back the copy the test app itself lists
        System.Reflection.Assembly.LoadFile(copy);

        PluginChange change = await _manager.InstallAsync("Fishbone.Plugins.Demo", "2.0.0");

        // the files are swapped, but what runs here is the old copy until a restart
        Assert.Equal(PluginChange.NeedsRestart, change);
        Assert.Equal("2.0.0", Assert.Single(_manager.Installed()).Version);
    }

    private static bool IsAssembly(string dll)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(dll);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    // Progress<T> reports on the thread pool later, this one right away
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    // a nuget v3 feed in memory: the service index, search, and the flat container
    private sealed class FakeFeed : HttpMessageHandler
    {
        private readonly List<(string Id, string Version, string[] Owners, byte[] Package)> _packages = [];

        public int Downloads { get; private set; }

        public void Add(string id, string version, Dictionary<string, string>? files = null, string dependencies = "", string[]? owners = null)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(zip, $"{id}.nuspec", $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                      <metadata><id>{id}</id><version>{version}</version><dependencies>{dependencies}</dependencies></metadata>
                    </package>
                    """);
                foreach (var (path, content) in files ?? [])
                    Write(zip, path, content);
            }
            _packages.Add((id, version, owners ?? [.. PluginManager.AllowedOwners], stream.ToArray()));
        }

        private static void Write(ZipArchive zip, string path, string content)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open());
            writer.Write(content);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            string path = uri.AbsolutePath;
            if (path == "/index.json")
                return Json(new
                {
                    resources = new object[]
                    {
                        new Dictionary<string, string> { ["@id"] = "https://feed.test/query", ["@type"] = "SearchQueryService" },
                        new Dictionary<string, string> { ["@id"] = "https://feed.test/flat/", ["@type"] = "PackageBaseAddress/3.0.0" },
                    },
                });
            if (path == "/query")
            {
                string query = Uri.UnescapeDataString(uri.Query.Split('&')[0]["?q=".Length..]);
                var data = _packages
                    .Where(package => query.StartsWith("packageid:")
                        ? package.Id.Equals(query["packageid:".Length..], StringComparison.OrdinalIgnoreCase)
                        : package.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(package => package.Id)
                    .Select(group => group.MaxBy(package => NuGetVersion.Parse(package.Version)))
                    .Select(package => new { id = package.Id, version = package.Version, description = "", owners = package.Owners });
                return Json(new { data });
            }
            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["flat", var lowerId, "index.json"])
                return Json(new { versions = _packages.Where(package => package.Id.ToLowerInvariant() == lowerId).Select(package => package.Version) });
            if (parts is ["flat", var id, var version, _]
                && _packages.FirstOrDefault(package => package.Id.ToLowerInvariant() == id && package.Version.ToLowerInvariant() == version) is { Package: not null } found)
            {
                Downloads++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(found.Package) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(object value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") });
    }
}
