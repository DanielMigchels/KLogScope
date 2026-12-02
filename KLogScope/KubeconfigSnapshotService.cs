using System.Globalization;
using System.IO;
using YamlDotNet.RepresentationModel;

namespace KubeLogViewer;

public static class KubeconfigSnapshotService
{
    private static readonly string SnapshotDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "KubeLogViewer", "kubeconfigs");

    public static string NewPath() => Path.Combine(SnapshotDirectory, $"{Guid.NewGuid():N}.yaml");

    public static string ReadSource(string sourcePath)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var text = File.ReadAllText(fullPath);
        return ResolveRelativePaths(text, Path.GetDirectoryName(fullPath)!);
    }

    public static void WriteNew(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var created = false;
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            using var writer = new StreamWriter(stream);
            writer.Write(content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (created)
            {
                try { File.Delete(path); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Could not write or remove snapshot {path}.", ex);
                }
            }
            throw;
        }
    }

    public static string ResolveRelativePaths(string text, string baseDirectory)
    {
        var yaml = new YamlStream();
        using (var reader = new StringReader(text)) yaml.Load(reader);
        if (yaml.Documents.Count == 0 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            return text;

        var changed = false;
        if (Get(root, "clusters") is YamlSequenceNode clusters)
            foreach (var item in clusters.Children.OfType<YamlMappingNode>())
                if (Get(item, "cluster") is YamlMappingNode cluster)
                    changed |= MakeAbsolute(cluster, "certificate-authority", baseDirectory);

        if (Get(root, "users") is YamlSequenceNode users)
            foreach (var item in users.Children.OfType<YamlMappingNode>())
                if (Get(item, "user") is YamlMappingNode user)
                {
                    changed |= MakeAbsolute(user, "client-certificate", baseDirectory);
                    changed |= MakeAbsolute(user, "client-key", baseDirectory);
                    changed |= MakeAbsolute(user, "tokenFile", baseDirectory);
                    changed |= MakeAbsolute(user, "token-file", baseDirectory);
                    if (Get(user, "exec") is YamlMappingNode exec)
                        changed |= MakeAbsolute(exec, "command", baseDirectory, executable: true);
                }

        if (!changed) return text;
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        yaml.Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    private static YamlNode? Get(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static bool MakeAbsolute(YamlMappingNode mapping, string key, string baseDirectory, bool executable = false)
    {
        if (Get(mapping, key) is not YamlScalarNode { Value: { Length: > 0 } value } scalar ||
            Path.IsPathFullyQualified(value) ||
            (executable && !value.Contains('/') && !value.Contains('\\')))
            return false;
        scalar.Value = Path.GetFullPath(value, baseDirectory);
        return true;
    }

    public static List<string> MigrateLegacyPaths(AppSettings settings) =>
        MigrateLegacyPaths(settings, NewPath, SettingsService.SaveOrThrow);

    internal static List<string> MigrateLegacyPaths(
        AppSettings settings, Func<string> newPath, Action<AppSettings> saveSettings)
    {
        var paths = settings.KubeconfigPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var names = new Dictionary<string, string>(settings.KubeconfigNames, StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, Dictionary<string, string>>(settings.ContextNames, StringComparer.OrdinalIgnoreCase);
        var origins = new Dictionary<string, string>(settings.KubeconfigOrigins, StringComparer.OrdinalIgnoreCase);
        var hidden = new Dictionary<string, List<string>>(settings.HiddenContexts, StringComparer.OrdinalIgnoreCase);
        var lastPath = settings.LastKubeconfigPath;
        var created = new List<string>();
        var failed = new List<string>();

        foreach (var path in paths.ToList())
        {
            if (origins.ContainsKey(path)) continue;
            try
            {
                var content = ReadSource(path);
                var snapshot = newPath();
                WriteNew(snapshot, content);
                created.Add(snapshot);
                var index = paths.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                paths[index] = snapshot;
                origins[snapshot] = Path.GetFullPath(path);
                if (names.Remove(path, out var name)) names[snapshot] = name;
                if (aliases.Remove(path, out var contextNames)) aliases[snapshot] = contextNames;
                if (hidden.Remove(path, out var hiddenNames)) hidden[snapshot] = hiddenNames;
                if (string.Equals(lastPath, path, StringComparison.OrdinalIgnoreCase)) lastPath = snapshot;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       YamlDotNet.Core.YamlException or ArgumentException or NotSupportedException)
            {
                failed.Add(path);
            }
        }

        if (created.Count == 0) return failed;
        var previousPaths = settings.KubeconfigPaths;
        var previousNames = settings.KubeconfigNames;
        var previousAliases = settings.ContextNames;
        var previousOrigins = settings.KubeconfigOrigins;
        var previousHidden = settings.HiddenContexts;
        var previousLastPath = settings.LastKubeconfigPath;
        settings.KubeconfigPaths = paths;
        settings.KubeconfigNames = names;
        settings.ContextNames = aliases;
        settings.KubeconfigOrigins = origins;
        settings.HiddenContexts = hidden;
        settings.LastKubeconfigPath = lastPath;
        try
        {
            saveSettings(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settings.KubeconfigPaths = previousPaths;
            settings.KubeconfigNames = previousNames;
            settings.ContextNames = previousAliases;
            settings.KubeconfigOrigins = previousOrigins;
            settings.HiddenContexts = previousHidden;
            settings.LastKubeconfigPath = previousLastPath;
            var cleanupFailures = new List<string>();
            foreach (var file in created)
            {
                try { File.Delete(file); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    cleanupFailures.Add(file);
                }
            }
            if (cleanupFailures.Count > 0)
                throw new IOException($"Could not save settings or remove these new snapshots: {string.Join(", ", cleanupFailures)}", ex);
            throw;
        }
        return failed;
    }
}
