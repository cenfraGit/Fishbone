using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Fishbone;
using NuGet.Versioning;

namespace SpineIDE.Services;

/// <summary>A plugin folder. A folder copied in by hand has no version.</summary>
public sealed record InstalledPlugin(string Id, string? Version, string Folder, bool RemovalPending, string? UpdatePending);

/// <summary>A plugin package on the feed, at its latest version.</summary>
public sealed record AvailablePlugin(string Id, string Version, string Description);

/// <summary>What a change did: it's done, or it finishes when nothing has the plugin loaded.</summary>
public enum PluginChange { Done, NeedsRestart }

/// <summary>A plugin that can't be installed, with the reason to show.</summary>
public sealed class PluginInstallException(string message) : Exception(message);

/// <summary>
/// Installs, updates and removes plugins in a plugins folder, from Fishbone's own packages on
/// a NuGet feed. A package is unpacked flat into a folder named after it, with its dependencies.
/// A loaded plugin's files can't be replaced, so changes to one wait in the folder's dot folders
/// until <see cref="ApplyPending"/> runs before plugins load.
/// </summary>
public sealed class PluginManager(string directory, HttpClient http, string serviceIndex = "https://api.nuget.org/v3/index.json")
{
    /// <summary>The only packages offered: ours, by their id and by who owns them on the feed.</summary>
    public const string IdPrefix = "Fishbone.Plugins.";
    public static readonly IReadOnlyList<string> AllowedOwners = ["cenfraGit"];

    // the host ships these already, so a plugin uses its copy
    private static readonly HashSet<string> HostPackages = new(StringComparer.OrdinalIgnoreCase) { "Fishbone", "Antlr4.Runtime.Standard" };
    private const string ManifestName = "plugin.json", PendingFolder = ".pending", TrashFolder = ".trash";

    private string? _searchUrl, _packagesUrl;

    /// <summary>The Fishbone this host runs, which a plugin has to be built for.</summary>
    public static NuGetVersion HostFishboneVersion { get; } = NuGetVersion.Parse(
        typeof(FishboneConfiguration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]);

    public IReadOnlyList<InstalledPlugin> Installed()
    {
        if (!Directory.Exists(directory))
            return [];
        var plugins = new List<InstalledPlugin>();
        foreach (string folder in Directory.EnumerateDirectories(directory))
        {
            string name = Path.GetFileName(folder);
            if (name.StartsWith('.'))
                continue;
            var (id, version) = ReadManifest(folder) ?? (name, null);
            plugins.Add(new InstalledPlugin(id, version, name,
                File.Exists(Path.Combine(folder, FishbonePluginLoader.RemoveMarkerFileName)),
                ReadManifest(Path.Combine(directory, PendingFolder, name))?.Version));
        }
        return plugins;
    }

    /// <summary>Our plugin packages on the feed, newest version of each.</summary>
    public async Task<IReadOnlyList<AvailablePlugin>> SearchAsync(CancellationToken cancellation = default) =>
        [.. (await SearchPackagesAsync(IdPrefix.TrimEnd('.'), cancellation)).Select(package => new AvailablePlugin(package.Id, package.Version, package.Description))];

    /// <summary>Installs a plugin, or updates it when it's there already. Progress hears each package as it downloads.</summary>
    public async Task<PluginChange> InstallAsync(string id, string version, IProgress<string>? progress = null, CancellationToken cancellation = default)
    {
        // checked again here, not only in the list, so nothing but our packages can get in
        if (!(await SearchPackagesAsync($"packageid:{id}", cancellation)).Any(package => package.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            throw new PluginInstallException($"{id} isn't one of Fishbone's plugin packages.");

        string staging = Path.Combine(directory, PendingFolder, $"{id}.{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        try
        {
            var picked = new Dictionary<string, NuGetVersion>(StringComparer.OrdinalIgnoreCase);
            await UnpackAsync(id, NuGetVersion.Parse(version), staging, picked, isPlugin: true, progress, cancellation);
            File.WriteAllText(Path.Combine(staging, ManifestName), JsonSerializer.Serialize(new Manifest(id, picked[id].ToNormalizedString())));
        }
        catch
        {
            TryDelete(staging);
            throw;
        }

        string target = Path.Combine(directory, id);
        string pending = Path.Combine(directory, PendingFolder, id);
        TryDelete(pending);
        // windows lets a loaded dll's folder move, but this process keeps running the old copy
        bool loadedHere = Directory.Exists(target) && LoadedHere(target);
        bool now = !Directory.Exists(target) || Retire(target);
        if (TryMove(staging, now ? target : pending))
            return now && !loadedHere ? PluginChange.Done : PluginChange.NeedsRestart;
        TryDelete(staging);
        throw new PluginInstallException($"{id} couldn't be put in place, something has its files open. Try again in a moment.");
    }

    /// <summary>Removes a plugin folder, or marks it to go once nothing has it loaded.</summary>
    public PluginChange Remove(string folder)
    {
        TryDelete(Path.Combine(directory, PendingFolder, folder));
        string path = Path.Combine(directory, folder);
        if (!Directory.Exists(path) || Retire(path))
            return PluginChange.Done;
        File.WriteAllText(Path.Combine(path, FishbonePluginLoader.RemoveMarkerFileName), "");
        return PluginChange.NeedsRestart;
    }

    /// <summary>
    /// Finishes the changes that waited on a loaded plugin: removals, and updates swapped in.
    /// Run it before plugins load. Whatever is still locked waits for the next time, so it
    /// tries each folder once rather than waiting on it.
    /// </summary>
    public void ApplyPending()
    {
        if (!Directory.Exists(directory))
            return;
        foreach (string folder in Directory.EnumerateDirectories(directory))
            if (File.Exists(Path.Combine(folder, FishbonePluginLoader.RemoveMarkerFileName)))
                Retire(folder, attempts: 1);

        string pendingRoot = Path.Combine(directory, PendingFolder);
        if (Directory.Exists(pendingRoot))
            foreach (string pending in Directory.EnumerateDirectories(pendingRoot))
            {
                // a .tmp folder is an install that didn't finish
                if (pending.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    TryDelete(pending);
                    continue;
                }
                string target = Path.Combine(directory, Path.GetFileName(pending));
                if (!Directory.Exists(target) || Retire(target, attempts: 1))
                    TryMove(pending, target, attempts: 1);
            }
        if (Directory.Exists(pendingRoot) && !Directory.EnumerateFileSystemEntries(pendingRoot).Any())
            TryDelete(pendingRoot);
        TryDelete(Path.Combine(directory, TrashFolder));
    }

    private static bool LoadedHere(string folder)
    {
        string prefix = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        return AppDomain.CurrentDomain.GetAssemblies().Any(assembly => !assembly.IsDynamic && assembly.Location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    // moves a folder out of the loader's way, then deletes it. a folder something holds open
    // can't be moved, so it stays whole rather than half deleted
    private bool Retire(string folder, int attempts = 10)
    {
        string trash = Path.Combine(directory, TrashFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
        if (!TryMove(folder, trash, attempts))
            return false;
        TryDelete(trash);
        return true;
    }

    // antivirus scans new dlls and holds them open for a moment, which looks just like a loaded
    // plugin. so a folder only counts as locked once it stays that way for a couple of seconds
    private static bool TryMove(string from, string to, int attempts = 10)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == attempts - 1)
                    return false;
                Thread.Sleep(200);
            }
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // something still has a file open. it's in a dot folder, so the next cleanup gets it
        }
    }

    private static (string Id, string? Version)? ReadManifest(string folder)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(folder, ManifestName)));
            return manifest is null ? null : (manifest.Id, manifest.Version);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed record Manifest(string Id, string Version);

    // --------------------------------------------------------------------------------
    // the feed
    // --------------------------------------------------------------------------------

    private sealed record FoundPackage(string Id, string Version, string Description);

    private async Task<IReadOnlyList<FoundPackage>> SearchPackagesAsync(string query, CancellationToken cancellation)
    {
        await FindServicesAsync(cancellation);
        string url = $"{_searchUrl}?q={Uri.EscapeDataString(query)}&prerelease=true&semVerLevel=2.0.0&take=100";
        using JsonDocument found = JsonDocument.Parse(await http.GetStringAsync(url, cancellation));
        var packages = new List<FoundPackage>();
        foreach (JsonElement package in found.RootElement.GetProperty("data").EnumerateArray())
        {
            string id = package.GetProperty("id").GetString()!;
            bool owned = package.TryGetProperty("owners", out JsonElement owners) && owners.ValueKind == JsonValueKind.Array
                && owners.EnumerateArray().Any(owner => AllowedOwners.Contains(owner.GetString(), StringComparer.OrdinalIgnoreCase));
            if (owned && id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase))
                packages.Add(new FoundPackage(id, package.GetProperty("version").GetString()!,
                    package.TryGetProperty("description", out JsonElement description) ? description.GetString() ?? "" : ""));
        }
        return packages;
    }

    private async Task FindServicesAsync(CancellationToken cancellation)
    {
        if (_searchUrl is not null && _packagesUrl is not null)
            return;
        using JsonDocument index = JsonDocument.Parse(await http.GetStringAsync(serviceIndex, cancellation));
        foreach (JsonElement resource in index.RootElement.GetProperty("resources").EnumerateArray())
        {
            string type = resource.GetProperty("@type").GetString()!, url = resource.GetProperty("@id").GetString()!;
            if (type.StartsWith("SearchQueryService", StringComparison.Ordinal))
                _searchUrl ??= url;
            else if (type == "PackageBaseAddress/3.0.0")
                _packagesUrl ??= url.EndsWith('/') ? url : url + "/";
        }
        if (_searchUrl is null || _packagesUrl is null)
            throw new PluginInstallException("The package feed doesn't offer search and downloads.");
    }

    private async Task<IReadOnlyList<NuGetVersion>> VersionsAsync(string id, CancellationToken cancellation)
    {
        using JsonDocument versions = JsonDocument.Parse(await http.GetStringAsync($"{_packagesUrl}{id.ToLowerInvariant()}/index.json", cancellation));
        return [.. versions.RootElement.GetProperty("versions").EnumerateArray().Select(version => NuGetVersion.Parse(version.GetString()!))];
    }

    // unpacks a package and, after it, its dependencies. each package is unpacked once, at the
    // lowest version every range so far allows, which is how nuget picks too
    private async Task UnpackAsync(string id, NuGetVersion version, string target, Dictionary<string, NuGetVersion> picked, bool isPlugin,
        IProgress<string>? progress, CancellationToken cancellation)
    {
        // ponytail: two ranges that want different versions of one dependency get the first pick.
        // our plugins have small graphs, add real conflict resolution if one ever needs it
        if (!picked.TryAdd(id, version))
            return;

        progress?.Report($"downloading {id} {version}");
        string lower = id.ToLowerInvariant(), versionText = version.ToNormalizedString().ToLowerInvariant();
        // ponytail: a dependency for another platform, like a linux runtime, downloads too, since only
        // its files say what it's for. skip by name if download size starts to hurt
        byte[] bytes = await http.GetByteArrayAsync($"{_packagesUrl}{lower}/{versionText}/{lower}.{versionText}.nupkg", cancellation);
        using var package = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);

        ZipArchiveEntry nuspec = package.Entries.FirstOrDefault(entry => !entry.FullName.Contains('/') && entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            ?? throw new PluginInstallException($"{id} {version} has no .nuspec.");
        XDocument manifest;
        using (Stream stream = nuspec.Open())
            manifest = XDocument.Load(stream);
        var dependencies = Dependencies(manifest);

        if (isPlugin && dependencies.FirstOrDefault(dependency => dependency.Id.Equals("Fishbone", StringComparison.OrdinalIgnoreCase)) is { Id: not null } fishbone
            && !fishbone.Range.Satisfies(HostFishboneVersion))
            throw new PluginInstallException($"{id} {version} is built for Fishbone {fishbone.Range.PrettyPrint()}, and this SpineIDE has {HostFishboneVersion}. Update SpineIDE first.");

        Extract(package, target);

        foreach (var (dependencyId, range) in dependencies)
        {
            if (HostPackages.Contains(dependencyId))
                continue;
            NuGetVersion best = range.FindBestMatch(await VersionsAsync(dependencyId, cancellation))
                ?? throw new PluginInstallException($"No version of {dependencyId} matches {range.PrettyPrint()}, which {id} needs.");
            await UnpackAsync(dependencyId, best, target, picked, isPlugin: false, progress, cancellation);
        }
    }

    // the dependency group for the framework this host runs on
    private static List<(string Id, VersionRange Range)> Dependencies(XDocument manifest)
    {
        XElement? dependencies = manifest.Descendants().FirstOrDefault(element => element.Name.LocalName == "dependencies");
        if (dependencies is null)
            return [];
        var groups = dependencies.Elements().Where(element => element.Name.LocalName == "group").ToList();
        IEnumerable<XElement> chosen;
        if (groups.Count == 0)
            chosen = dependencies.Elements();
        else
        {
            string? best = BestFramework(groups.Select(group => (string?)group.Attribute("targetFramework") ?? "").Where(name => name.Length > 0));
            chosen = groups.FirstOrDefault(group => best is not null && NormalizeFramework((string?)group.Attribute("targetFramework") ?? "") == best)?.Elements()
                ?? groups.FirstOrDefault(group => group.Attribute("targetFramework") is null)?.Elements()
                ?? [];
        }
        return [.. chosen.Where(element => element.Name.LocalName == "dependency")
            .Select(element => ((string)element.Attribute("id")!, VersionRange.Parse((string?)element.Attribute("version") ?? "0.0.0")))];
    }

    // lib/<framework>, then the runtime's own files over them, flat into the folder
    private static void Extract(ZipArchive package, string target)
    {
        var entries = package.Entries.Where(entry => entry.Name.Length > 0 && entry.Name != "_._").ToList();
        string? lib = BestFramework(entries.Select(entry => FolderUnder(entry.FullName, "lib/")).OfType<string>().Distinct());
        var files = entries.Where(entry => lib is not null && entry.FullName.StartsWith($"lib/{lib}/", StringComparison.OrdinalIgnoreCase)
            && entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (string runtime in Runtimes())
        {
            string native = $"runtimes/{runtime}/native/", managed = $"runtimes/{runtime}/lib/";
            files.AddRange(entries.Where(entry => entry.FullName.StartsWith(native, StringComparison.OrdinalIgnoreCase)));
            var runtimeLibs = entries.Where(entry => entry.FullName.StartsWith(managed, StringComparison.OrdinalIgnoreCase)).ToList();
            string? runtimeLib = BestFramework(runtimeLibs.Select(entry => FolderUnder(entry.FullName, managed)).OfType<string>().Distinct());
            files.AddRange(runtimeLibs.Where(entry => runtimeLib is not null && entry.FullName.StartsWith($"{managed}{runtimeLib}/", StringComparison.OrdinalIgnoreCase)));
        }
        foreach (ZipArchiveEntry file in files)
            file.ExtractToFile(Path.Combine(target, file.Name), overwrite: true);
    }

    // "lib/net8.0/a.dll" under "lib/" is "net8.0"
    private static string? FolderUnder(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path.IndexOf('/', root.Length) is > 0 and var end
            ? path[root.Length..end]
            : null;

    // the general runtime folder, then the specific one, whose files win: win, then win-x64
    private static IEnumerable<string> Runtimes()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return [os, $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}"];
    }

    // the framework folder or group this runtime can use, newest first
    private static string? BestFramework(IEnumerable<string> frameworks)
    {
        var normalized = frameworks.Select(NormalizeFramework).ToHashSet();
        return Preferred().FirstOrDefault(normalized.Contains);

        static IEnumerable<string> Preferred()
        {
            for (int major = Environment.Version.Major; major >= 5; major--)
                yield return $"net{major}.0";
            foreach (string version in new[] { "3.1", "3.0", "2.2", "2.1", "2.0" })
                yield return $"netcoreapp{version}";
            foreach (string version in new[] { "2.1", "2.0", "1.6", "1.5", "1.4", "1.3", "1.2", "1.1", "1.0" })
                yield return $"netstandard{version}";
        }
    }

    // ".NETStandard2.0" is "netstandard2.0", ".NETCoreApp8.0" is "net8.0"
    private static string NormalizeFramework(string framework)
    {
        string name = framework.Trim().TrimStart('.').ToLowerInvariant();
        if (name.StartsWith("netcoreapp", StringComparison.Ordinal) && double.TryParse(name["netcoreapp".Length..], System.Globalization.CultureInfo.InvariantCulture, out double version) && version >= 5)
            return $"net{(int)version}.0";
        return name;
    }
}
