using System.Diagnostics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SysWard;

internal sealed record NuGetArtifact(string Id, string Path)
{
    public string? Kind { get; init; }
}

internal sealed partial class NuGetInventory
{
    private const int MaxArtifacts = 16;
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private const int MaxPackages = 4_096;
    private const int ToolScanBudgetMs = 20_000;

    [JsonProperty("state")] public string State { get; private set; } = "complete";
    [JsonProperty("artifacts")] public List<NuGetArtifactReport> Artifacts { get; } = [];

    public static NuGetInventory? Read(NuGetArtifact[]? selected)
    {
        if (selected == null)
            return null;

        var inventory = new NuGetInventory();
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var elapsed = Stopwatch.StartNew();
        int remaining = MaxPackages;
        foreach (var artifact in selected.Take(MaxArtifacts))
        {
            if (artifact?.Id == null || !PackageId().IsMatch(artifact.Id) || !identifiers.Add(artifact.Id))
            {
                inventory.State = "partial";
                continue;
            }
            var report = artifact.Kind == "tool-path"
                ? ReadTools(artifact, remaining, Math.Max(0, ToolScanBudgetMs - (int)elapsed.ElapsedMilliseconds))
                : ReadArtifact(artifact, remaining);
            remaining -= report.Packages.Count;
            inventory.Artifacts.Add(report);
            if (report.State != "complete")
                inventory.State = "partial";
        }
        if (selected.Length > MaxArtifacts)
            inventory.State = "partial";
        return inventory;
    }

    private static NuGetArtifactReport ReadArtifact(NuGetArtifact artifact, int remaining)
    {
        string format = "unsupported";
        try
        {
            if (artifact.Kind != null || !IsLocalPath(artifact.Path))
                throw new InvalidDataException("Use a fully qualified local path");

            string name = Path.GetFileName(artifact.Path);
            format = name.ToLowerInvariant() switch
            {
                "packages.lock.json" => "lockfile",
                "project.assets.json" => "assets",
                var runtime when runtime.EndsWith(".deps.json", StringComparison.Ordinal) => "deps",
                _ => throw new InvalidDataException("Unsupported artifact name")
            };
            using var file = new FileStream(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxFileBytes)
                throw new InvalidDataException("NuGet artifact exceeds size limit");
            using var stream = new StreamReader(file);
            using var reader = new JsonTextReader(stream) { MaxDepth = 64, DateParseHandling = DateParseHandling.None };
            var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read())
                throw new InvalidDataException("Unexpected extra data");

            var targets = RequiredObject(root, format == "lockfile" ? "dependencies" : "targets");
            if (targets.Count == 0)
                throw new InvalidDataException("Missing NuGet targets");
            string? runtimeTarget = format == "deps" ? root["runtimeTarget"]?.Value<string>("name") : null;
            if (format == "deps" && (runtimeTarget == null || targets[runtimeTarget] is not JObject))
                throw new InvalidDataException("Missing active runtime target");

            var packages = new List<NuGetResolvedPackage>();
            var libraries = format == "deps" ? RequiredObject(root, "libraries") : null;
            foreach (var target in targets.Properties())
            {
                if (runtimeTarget != null && target.Name != runtimeTarget)
                    continue;
                if (!TargetName().IsMatch(target.Name) || target.Value is not JObject graph)
                    throw new InvalidDataException("Invalid NuGet target");
                var direct = format switch
                {
                    "assets" => DirectAssetDependencies(root, target.Name),
                    "deps" => DirectRuntimeDependencies(graph, libraries!, name[..^".deps.json".Length]),
                    _ => null
                };
                foreach (var library in graph.Properties())
                {
                    if (library.Value is not JObject info)
                        throw new InvalidDataException("Invalid package entry");
                    string? type = format == "deps" ? libraries?[library.Name]?.Value<string>("type") : info.Value<string>("type");
                    if (type == null)
                        throw new InvalidDataException("Missing library type");
                    if (format == "lockfile" ? type == "Project" : type != "package")
                        continue;

                    int separator = library.Name.IndexOf('/');
                    string id = format == "lockfile" || separator < 0 ? library.Name : library.Name[..separator];
                    string? version = format == "lockfile" ? info.Value<string>("resolved") : library.Name[(separator + 1)..];
                    if (!PackageId().IsMatch(id) || version == null || version.Length > 128 || !PackageVersion().IsMatch(version))
                        throw new InvalidDataException("Invalid NuGet identity");
                    string relationship = format == "lockfile"
                        ? type switch { "Direct" => "direct", "Transitive" => "transitive", _ => "unknown" }
                        : direct == null ? "unknown" : direct.Contains(id) ? "direct" : "transitive";
                    var dependencies = info["dependencies"] as JObject;
                    var edges = dependencies?.Properties().Select(edge => edge.Name).ToArray() ?? [];
                    if (packages.Count >= remaining || edges.Length > 256 || edges.Any(edge => !PackageId().IsMatch(edge)))
                        throw new InvalidDataException("Invalid or oversized NuGet dependency graph");
                    packages.Add(new NuGetResolvedPackage(id, version, target.Name, relationship, edges));
                }
            }
            return new NuGetArtifactReport(artifact.Id, format, "complete", packages);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException or
            UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // Artifact paths and JSON input can contain private project information.
            return new NuGetArtifactReport(artifact.Id, format, "failed", []);
        }
    }

    private static bool IsLocalPath(string path) => Path.IsPathFullyQualified(path) &&
        Path.GetPathRoot(path)?.Length == 3 && !path.AsSpan(3).Contains(':');

    private static NuGetArtifactReport ReadTools(NuGetArtifact artifact, int remaining, int timeout)
    {
        try
        {
            if (timeout <= 0 || !IsLocalPath(artifact.Path) || !Directory.Exists(artifact.Path))
                return new NuGetArtifactReport(artifact.Id, "tools", "failed", []);

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string sdkRoot = Path.Combine(programFiles, "dotnet");
            var executable = new FileInfo(Path.Combine(sdkRoot, "dotnet.exe"));
            if (!executable.Exists || !WindowsInstallationTrust.HasProtectedAcl(executable, false) ||
                !WindowsInstallationTrust.ProtectedDirectoryChain(sdkRoot, programFiles))
                return new NuGetArtifactReport(artifact.Id, "tools", "failed", []);

            var start = new ProcessStartInfo(executable.FullName)
            {
                WorkingDirectory = sdkRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            foreach (string argument in new[] { "tool", "list", "--tool-path", artifact.Path })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start .NET SDK");
            var output = process.StandardOutput.ReadToEndAsync();
            var diagnostics = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                process.Kill(entireProcessTree: true);
                return new NuGetArtifactReport(artifact.Id, "tools", "failed", []);
            }
            if (process.ExitCode != 0 || diagnostics.GetAwaiter().GetResult().Length != 0)
                return new NuGetArtifactReport(artifact.Id, "tools", "failed", []);
            return new NuGetArtifactReport(artifact.Id, "tools", "complete", ParseToolList(output.GetAwaiter().GetResult(), remaining));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or IOException or
            InvalidDataException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return new NuGetArtifactReport(artifact.Id, "tools", "failed", []);
        }
    }

    internal static List<NuGetResolvedPackage> ParseToolList(string output, int remaining)
    {
        using var lines = new StringReader(output);
        string? header = lines.ReadLine();
        string? separator = lines.ReadLine()?.Trim();
        if (header?.StartsWith("Package Id", StringComparison.Ordinal) != true ||
            string.IsNullOrEmpty(separator) || separator.Trim('-').Length != 0)
            throw new InvalidDataException("Unexpected .NET tool list header");

        var packages = new List<NuGetResolvedPackage>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (lines.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var values = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (values.Length != 3 || packages.Count >= remaining || !PackageId().IsMatch(values[0]) ||
                values[1].Length > 128 || !PackageVersion().IsMatch(values[1]) || !ids.Add(values[0]))
                throw new InvalidDataException("Unexpected or oversized .NET tool list");
            packages.Add(new NuGetResolvedPackage(values[0], values[1], "tool-path", "direct", []));
        }
        return packages;
    }

    private static JObject RequiredObject(JObject value, string name) =>
        value[name] as JObject ?? throw new InvalidDataException("Missing NuGet metadata section");

    private static HashSet<string>? DirectAssetDependencies(JObject root, string target)
    {
        var frameworks = root["project"]?["frameworks"] as JObject;
        string framework = target.Split('/')[0];
        var record = frameworks?[framework] as JObject ?? frameworks?.Properties().Select(item => item.Value)
            .OfType<JObject>().FirstOrDefault(value => value.Value<string>("targetAlias") == framework);
        if (record == null)
            return null;
        return (record["dependencies"] as JObject)?.Properties().Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string>? DirectRuntimeDependencies(JObject target, JObject libraries, string appName)
    {
        var roots = target.Properties().Where(item =>
            string.Equals(item.Name.Split('/')[0], appName, StringComparison.OrdinalIgnoreCase) &&
            libraries[item.Name]?.Value<string>("type") == "project").Take(2).ToArray();
        if (roots.Length != 1)
            return null;
        return (roots[0].Value["dependencies"] as JObject)?.Properties().Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageId();

    [GeneratedRegex(@"^[0-9]+(?:\.[0-9]+){0,3}(?:-[A-Za-z0-9.-]+)?(?:\+[A-Za-z0-9.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageVersion();

    [GeneratedRegex(@"^[A-Za-z0-9.+_,=/\-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetName();
}

internal sealed record NuGetArtifactReport(
    [property: JsonProperty("id")] string Id,
    [property: JsonProperty("format")] string Format,
    [property: JsonProperty("state")] string State,
    [property: JsonProperty("packages")] List<NuGetResolvedPackage> Packages);

internal sealed record NuGetResolvedPackage(
    [property: JsonProperty("id")] string Id,
    [property: JsonProperty("version")] string Version,
    [property: JsonProperty("target")] string Target,
    [property: JsonProperty("relationship")] string Relationship,
    [property: JsonProperty("dependencies")] string[] Dependencies);
