using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using k8s;
using k8s.KubeConfigModels;
using k8s.Models;

namespace KubeLogViewer;

/// <summary>Represents a single context entry shown in the cluster ComboBox.</summary>
public record ClusterItem(string DisplayName, string KubeconfigPath, string ContextName)
{
    public string? ServerAddress { get; init; }
    public override string ToString() => DisplayName;
}

public record NodeTopMetric(
    string Name,
    string CpuCores,
    double? CpuPercent,
    string MemoryBytes,
    double? MemoryPercent)
{
    public string CpuPercentDisplay => CpuPercent.HasValue ? $"{CpuPercent.Value:0.#}%" : "n/a";
    public string MemoryPercentDisplay => MemoryPercent.HasValue ? $"{MemoryPercent.Value:0.#}%" : "n/a";
}

public record DeploymentInfo(string Namespace, string Name, string ReadyReplicas);

public record LoadBalancerServiceInfo(string Namespace, string Name, string ExternalAddress, string Ports);

/// <summary>
/// Thin wrapper around the official KubernetesClient library.
/// All operations are async and accept a CancellationToken.
/// </summary>
public class KubernetesService
{
    private IKubernetes? _client;

    public bool IsConnected => _client != null;

    // ─── Configuration ──────────────────────────────────────────────────────

    /// <summary>Load kubeconfig and connect to the given context.</summary>
    public void Connect(string kubeconfigPath, string contextName)
    {
        var config = KubernetesClientConfiguration.BuildConfigFromConfigFile(
            new FileInfo(kubeconfigPath), contextName);
        _client = new Kubernetes(config);
    }

    /// <summary>Parse a kubeconfig file and return all its named contexts.</summary>
    public static List<ClusterItem> GetContexts(
        string kubeconfigPath, string? displayName = null,
        IReadOnlyDictionary<string, string>? contextNames = null, string? originalPath = null)
    {
        var items    = new List<ClusterItem>();
        try
        {
            var raw = KubernetesClientConfiguration.LoadKubeConfig(new FileInfo(kubeconfigPath));
            if (raw.Contexts is null) return items;

            return FormatContexts(kubeconfigPath, raw.Contexts, raw.Clusters,
                displayName, contextNames, originalPath);
        }
        catch { /* Invalid/inaccessible kubeconfig – skip */ }
        return items;
    }

    public static List<ClusterItem> GetContextsFromText(
        string text, string kubeconfigPath, string? displayName = null,
        IReadOnlyDictionary<string, string>? contextNames = null, string? originalPath = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var config = KubernetesClientConfiguration.LoadKubeConfig(stream);
        if (config == null)
            throw new InvalidDataException("The kubeconfig is empty.");
        var contexts = config.Contexts?.ToList() ?? new List<Context>();
        if (contexts.Any(ctx => ctx == null || string.IsNullOrWhiteSpace(ctx.Name) ||
                                ctx.ContextDetails == null || string.IsNullOrWhiteSpace(ctx.ContextDetails.Cluster)) ||
            contexts.Select(ctx => ctx.Name).Distinct(StringComparer.Ordinal).Count() != contexts.Count)
            throw new InvalidDataException("The kubeconfig contains invalid contexts.");
        return FormatContexts(kubeconfigPath, contexts, config.Clusters, displayName, contextNames, originalPath);
    }

    private static List<ClusterItem> FormatContexts(
        string path, IEnumerable<Context> contexts, IEnumerable<Cluster>? clusters, string? displayName,
        IReadOnlyDictionary<string, string>? aliases, string? originalPath)
    {
        var contextList = contexts.ToList();
        var clusterList = clusters?.ToList();
        var fileName = Path.GetFileName(string.IsNullOrEmpty(originalPath) ? path : originalPath);
        var configName = string.IsNullOrWhiteSpace(displayName) ? fileName : displayName;
        return contextList.Select(context =>
        {
            var name = context.Name;
            var display = aliases != null && aliases.TryGetValue(name, out var alias) &&
                          !string.IsNullOrWhiteSpace(alias)
                ? alias
                : contextList.Count > 1 || !string.Equals(configName, fileName, StringComparison.OrdinalIgnoreCase)
                    ? $"{name}  ({configName})"
                    : name;
            var clusterName = context.ContextDetails?.Cluster;
            var server = string.IsNullOrEmpty(clusterName) ? null :
                clusterList?.FirstOrDefault(cluster => cluster?.Name == clusterName)?.ClusterEndpoint?.Server;
            return new ClusterItem(display, path, name) { ServerAddress = server };
        }).ToList();
    }

    // ─── Core API ────────────────────────────────────────────────────────────

    public async Task<List<string>> GetNamespacesAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        var result = await _client!.CoreV1.ListNamespaceAsync(cancellationToken: ct);
        return result.Items.Select(n => n.Metadata.Name).OrderBy(n => n).ToList();
    }

    public async Task<List<string>> GetPodsAsync(string ns, CancellationToken ct = default)
    {
        EnsureConnected();
        var result = await _client!.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct);
        return result.Items
            .Select(p => p.Metadata.Name)
            .OrderBy(n => n)
            .ToList();
    }

    public async Task<List<DeploymentInfo>> GetDeploymentsAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        var result = await _client!.AppsV1.ListDeploymentForAllNamespacesAsync(cancellationToken: ct);
        return result.Items
            .Select(deployment => new DeploymentInfo(
                deployment.Metadata.NamespaceProperty,
                deployment.Metadata.Name,
                $"{deployment.Status?.ReadyReplicas ?? 0}/{deployment.Spec?.Replicas ?? 0}"))
            .OrderBy(deployment => deployment.Namespace, StringComparer.Ordinal)
            .ThenBy(deployment => deployment.Name, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<List<LoadBalancerServiceInfo>> GetLoadBalancerServicesAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        var result = await _client!.CoreV1.ListServiceForAllNamespacesAsync(cancellationToken: ct);
        return result.Items
            .Where(service => string.Equals(service.Spec?.Type, "LoadBalancer", StringComparison.Ordinal))
            .Select(service =>
            {
                var addresses = service.Status?.LoadBalancer?.Ingress?
                    .Select(ingress => string.IsNullOrWhiteSpace(ingress.Ip) ? ingress.Hostname : ingress.Ip)
                    .Where(address => !string.IsNullOrWhiteSpace(address))
                    .OfType<string>()
                    .ToList() ?? new List<string>();
                var externalAddress = addresses.Count > 0 ? string.Join(", ", addresses) : "Pending";
                var ports = service.Spec?.Ports?
                    .Select(port =>
                    {
                        var protocol = string.IsNullOrWhiteSpace(port.Protocol) ? "TCP" : port.Protocol;
                        var target = port.TargetPort?.ToString() ?? port.Port.ToString(CultureInfo.InvariantCulture);
                        var nodePort = port.NodePort is > 0
                            ? $" (NodePort {port.NodePort.Value})"
                            : "";
                        return $"{port.Port}/{protocol} -> {target}{nodePort}";
                    })
                    .ToList() ?? new List<string>();

                return new LoadBalancerServiceInfo(
                    service.Metadata.NamespaceProperty,
                    service.Metadata.Name,
                    externalAddress,
                    ports.Count > 0 ? string.Join(", ", ports) : "No ports");
            })
            .OrderBy(service => service.Namespace, StringComparer.Ordinal)
            .ThenBy(service => service.Name, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<Dictionary<string, int>> GetRunningPodCountsByNodeAsync(CancellationToken ct = default)
    {
        EnsureConnected();
        var result = await _client!.CoreV1.ListPodForAllNamespacesAsync(
            fieldSelector: "status.phase=Running",
            cancellationToken: ct);

        return result.Items
            .Where(p => !string.IsNullOrWhiteSpace(p.Spec?.NodeName))
            .GroupBy(p => p.Spec!.NodeName!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }

    public async Task<List<string>> GetContainersAsync(string ns, string podName, CancellationToken ct = default)
    {
        EnsureConnected();
        var pod = await _client!.CoreV1.ReadNamespacedPodAsync(podName, ns, cancellationToken: ct);
        var containers = pod.Spec.Containers.Select(c => c.Name).ToList();
        if (pod.Spec.InitContainers?.Count > 0)
            containers.AddRange(pod.Spec.InitContainers.Select(c => c.Name));
        return containers;
    }

    /// <summary>
    /// Open a log stream for the given container.
    /// The caller is responsible for disposing the returned Stream.
    /// </summary>
    public async Task<Stream> GetLogStreamAsync(
        string ns,
        string podName,
        string container,
        int?   tailLines,
        bool   follow,
        bool   previous,
        CancellationToken ct)
    {
        EnsureConnected();
        return await _client!.CoreV1.ReadNamespacedPodLogAsync(
            podName,
            ns,
            container:  container,
            follow:     follow,
            tailLines:  tailLines < 0 ? null : tailLines,  // -1 means "All"
            previous:   previous,
            cancellationToken: ct);
    }

    public async Task<List<NodeTopMetric>> GetTopNodesAsync(
        string kubeconfigPath,
        string contextName,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "kubectl",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--kubeconfig");
        psi.ArgumentList.Add(kubeconfigPath);
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add(contextName);
        psi.ArgumentList.Add("top");
        psi.ArgumentList.Add("nodes");
        psi.ArgumentList.Add("--no-headers");

        using var process = new Process { StartInfo = psi };

        if (!process.Start())
            throw new InvalidOperationException("Failed to start kubectl process.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(reason)
                ? $"kubectl exited with code {process.ExitCode}."
                : reason.Trim());
        }

        return ParseTopNodes(stdout);
    }

    public async Task<Dictionary<string, bool>> GetNodeSchedulingStatesAsync(
        string kubeconfigPath,
        string contextName,
        CancellationToken ct = default)
    {
        var args = new[]
        {
            "get",
            "nodes",
            "-o",
            "custom-columns=NAME:.metadata.name,UNSCHEDULABLE:.spec.unschedulable",
            "--no-headers"
        };

        var output = await RunKubectlCaptureOutputAsync(kubeconfigPath, contextName, args, ct);
        return ParseNodeSchedulingStates(output);
    }

    public async Task DrainNodeAsync(
        string kubeconfigPath,
        string contextName,
        string nodeName,
        CancellationToken ct = default)
    {
        var args = new[]
        {
            "drain",
            nodeName,
            "--ignore-daemonsets",
            "--delete-emptydir-data",
            "--force"
        };

        await RunKubectlAsync(kubeconfigPath, contextName, args, ct);
    }

    public async Task UncordonNodeAsync(
        string kubeconfigPath,
        string contextName,
        string nodeName,
        CancellationToken ct = default)
    {
        var args = new[]
        {
            "uncordon",
            nodeName
        };

        await RunKubectlAsync(kubeconfigPath, contextName, args, ct);
    }

    public async Task RestartDeploymentAsync(
        string kubeconfigPath,
        string contextName,
        string ns,
        string deploymentName,
        CancellationToken ct = default)
    {
        var args = new[]
        {
            "rollout",
            "restart",
            "deployment",
            deploymentName,
            "--namespace",
            ns
        };

        await RunKubectlAsync(kubeconfigPath, contextName, args, ct);
    }

    private static async Task RunKubectlAsync(
        string kubeconfigPath,
        string contextName,
        IEnumerable<string> kubectlArgs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "kubectl",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--kubeconfig");
        psi.ArgumentList.Add(kubeconfigPath);
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add(contextName);

        foreach (var arg in kubectlArgs)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };

        if (!process.Start())
            throw new InvalidOperationException("Failed to start kubectl process.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(reason)
                ? $"kubectl exited with code {process.ExitCode}."
                : reason.Trim());
        }
    }

    private static async Task<string> RunKubectlCaptureOutputAsync(
        string kubeconfigPath,
        string contextName,
        IEnumerable<string> kubectlArgs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "kubectl",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--kubeconfig");
        psi.ArgumentList.Add(kubeconfigPath);
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add(contextName);

        foreach (var arg in kubectlArgs)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };

        if (!process.Start())
            throw new InvalidOperationException("Failed to start kubectl process.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(reason)
                ? $"kubectl exited with code {process.ExitCode}."
                : reason.Trim());
        }

        return stdout;
    }

    private static List<NodeTopMetric> ParseTopNodes(string stdout)
    {
        var results = new List<NodeTopMetric>();
        if (string.IsNullOrWhiteSpace(stdout))
            return results;

        foreach (var rawLine in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = rawLine.Replace("\r", string.Empty);
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
                continue;

            results.Add(new NodeTopMetric(
                parts[0],
                parts[1],
                ParsePercent(parts[2]),
                parts[3],
                ParsePercent(parts[4])));
        }

        return results.OrderBy(n => n.Name).ToList();
    }

    private static double? ParsePercent(string raw)
    {
        var value = raw.Trim().TrimEnd('%');
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static Dictionary<string, bool> ParseNodeSchedulingStates(string stdout)
    {
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(stdout))
            return result;

        foreach (var rawLine in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = rawLine.Replace("\r", string.Empty);
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            var nodeName = parts[0];
            var unschedulableRaw = parts.Length > 1 ? parts[1] : string.Empty;
            var isSchedulingDisabled = string.Equals(unschedulableRaw, "true", StringComparison.OrdinalIgnoreCase);
            result[nodeName] = isSchedulingDisabled;
        }

        return result;
    }

    private void EnsureConnected()
    {
        if (_client is null)
            throw new InvalidOperationException("Not connected. Call Connect() first.");
    }
}
