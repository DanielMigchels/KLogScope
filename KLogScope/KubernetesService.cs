using System.IO;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Autorest;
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

    public KubernetesService() { }

    internal KubernetesService(IKubernetes client) => _client = client;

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

    public async Task<(List<NodeTopMetric> Metrics, Dictionary<string, bool> SchedulingStates)> GetNodeStatsAsync(
        CancellationToken ct = default)
    {
        EnsureConnected();
        var client = _client!;
        var nodes = await client.CoreV1.ListNodeAsync(cancellationToken: ct);
        var metrics = await client.CustomObjects.ListClusterCustomObjectAsync<NodeMetricsList>(
            "metrics.k8s.io", "v1beta1", "nodes", cancellationToken: ct);
        var nodesByName = nodes.Items.ToDictionary(node => node.Metadata.Name, StringComparer.Ordinal);
        var schedulingStates = nodes.Items.ToDictionary(
            node => node.Metadata.Name, node => node.Spec?.Unschedulable == true, StringComparer.Ordinal);

        var results = new List<NodeTopMetric>();
        foreach (var metric in metrics.Items)
        {
            if (!metric.Usage.TryGetValue("cpu", out var cpu) ||
                !metric.Usage.TryGetValue("memory", out var memory))
                throw new InvalidDataException($"Missing CPU or memory metrics for node {metric.Metadata.Name}.");

            nodesByName.TryGetValue(metric.Metadata.Name, out var node);
            var allocatable = node?.Status?.Allocatable;
            ResourceQuantity? cpuCapacity = null;
            ResourceQuantity? memoryCapacity = null;
            allocatable?.TryGetValue("cpu", out cpuCapacity);
            allocatable?.TryGetValue("memory", out memoryCapacity);
            var cpuCores = cpu.ToDecimal();
            var memoryBytes = memory.ToDecimal();
            results.Add(new NodeTopMetric(
                metric.Metadata.Name,
                $"{decimal.Ceiling(cpuCores * 1000):0}m",
                Percentage(cpuCores, cpuCapacity),
                $"{decimal.Floor(memoryBytes / (1024 * 1024)):0}Mi",
                Percentage(memoryBytes, memoryCapacity)));
        }

        return (results.OrderBy(metric => metric.Name, StringComparer.Ordinal).ToList(), schedulingStates);
    }

    private static double? Percentage(decimal usage, ResourceQuantity? capacity)
    {
        if (capacity is null || capacity.ToDecimal() <= 0)
            return null;
        return (double)decimal.Floor(usage * 100 / capacity.ToDecimal());
    }

    public async Task DrainNodeAsync(string nodeName, CancellationToken ct = default)
    {
        EnsureConnected();
        var client = _client!;
        await SetNodeSchedulingAsync(client, nodeName, true, ct);
        var pods = await client.CoreV1.ListPodForAllNamespacesAsync(
            fieldSelector: $"spec.nodeName={nodeName}", cancellationToken: ct);
        var toEvict = new List<V1Pod>();

        foreach (var pod in pods.Items)
        {
            if (pod.Metadata.Annotations?.ContainsKey("kubernetes.io/config.mirror") == true)
                continue;

            var daemonSet = pod.Metadata.OwnerReferences?.FirstOrDefault(owner =>
                owner.Controller == true && owner.Kind == "DaemonSet");
            if (daemonSet != null && pod.Status?.Phase is not ("Succeeded" or "Failed"))
            {
                try
                {
                    await client.AppsV1.ReadNamespacedDaemonSetAsync(
                        daemonSet.Name, pod.Metadata.NamespaceProperty, cancellationToken: ct);
                    continue;
                }
                catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
                {
                    // --force allows pods whose controller no longer exists.
                }
            }

            if (string.IsNullOrEmpty(pod.Metadata.Uid))
                throw new InvalidDataException($"Pod {pod.Metadata.NamespaceProperty}/{pod.Metadata.Name} has no UID.");
            toEvict.Add(pod);
        }

        foreach (var pod in toEvict)
        {
            if (pod.Metadata.DeletionTimestamp != null)
                continue;

            var eviction = new V1Eviction
            {
                ApiVersion = "policy/v1",
                Kind = "Eviction",
                Metadata = new V1ObjectMeta { Name = pod.Metadata.Name, NamespaceProperty = pod.Metadata.NamespaceProperty },
                DeleteOptions = new V1DeleteOptions
                {
                    Preconditions = new V1Preconditions { Uid = pod.Metadata.Uid }
                }
            };
            while (true)
            {
                try
                {
                    await client.CoreV1.CreateNamespacedPodEvictionAsync(
                        eviction, pod.Metadata.Name, pod.Metadata.NamespaceProperty, cancellationToken: ct);
                    break;
                }
                catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
                {
                    break;
                }
                catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
        }

        foreach (var pod in toEvict)
        {
            while (true)
            {
                try
                {
                    var current = await client.CoreV1.ReadNamespacedPodAsync(
                        pod.Metadata.Name, pod.Metadata.NamespaceProperty, cancellationToken: ct);
                    if (current.Metadata.Uid != pod.Metadata.Uid)
                        break;
                }
                catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
                {
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    public async Task UncordonNodeAsync(string nodeName, CancellationToken ct = default)
    {
        EnsureConnected();
        await SetNodeSchedulingAsync(_client!, nodeName, false, ct);
    }

    private static async Task SetNodeSchedulingAsync(
        IKubernetes client, string nodeName, bool unschedulable, CancellationToken ct)
    {
        var patch = new V1Patch(
            $"{{\"spec\":{{\"unschedulable\":{unschedulable.ToString().ToLowerInvariant()}}}}}",
            V1Patch.PatchType.MergePatch);
        await client.CoreV1.PatchNodeAsync(patch, nodeName, cancellationToken: ct);
    }

    public async Task RestartDeploymentAsync(
        string ns,
        string deploymentName,
        CancellationToken ct = default)
    {
        EnsureConnected();
        var client = _client!;
        var deployment = await client.AppsV1.ReadNamespacedDeploymentAsync(deploymentName, ns, cancellationToken: ct);
        if (deployment.Spec?.Paused == true)
            throw new InvalidOperationException("Cannot restart a paused deployment. Resume it first.");
        if (string.IsNullOrEmpty(deployment.Metadata?.ResourceVersion))
            throw new InvalidDataException("Deployment has no resource version.");

        var patch = JsonSerializer.Serialize(new
        {
            metadata = new { resourceVersion = deployment.Metadata.ResourceVersion },
            spec = new
            {
                template = new
                {
                    metadata = new
                    {
                        annotations = new Dictionary<string, string>
                        {
                            ["kubectl.kubernetes.io/restartedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                        }
                    }
                }
            }
        });
        await client.AppsV1.PatchNamespacedDeploymentAsync(
            new V1Patch(patch, V1Patch.PatchType.StrategicMergePatch), deploymentName, ns, cancellationToken: ct);
    }

    public async Task<PodShellSession> OpenPodShellAsync(
        string ns, string pod, string container, string shell, CancellationToken ct = default)
    {
        EnsureConnected();
        var socket = await _client!.WebSocketNamespacedPodExecAsync(
            pod, ns, new[] { shell, "-i" }, container,
            stderr: true, stdin: true, stdout: true, tty: false,
            webSocketSubProtocol: WebSocketProtocol.V4BinaryWebsocketProtocol,
            cancellationToken: ct);
        return new PodShellSession(socket);
    }

    private void EnsureConnected()
    {
        if (_client is null)
            throw new InvalidOperationException("Not connected. Call Connect() first.");
    }
}
