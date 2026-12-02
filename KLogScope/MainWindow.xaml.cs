using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace KubeLogViewer;

// ─────────────────────────────────────────────────────────────────────────────
// LogLine – one line of log output, bound to each row in LogView
// ─────────────────────────────────────────────────────────────────────────────
public class LogLine : INotifyPropertyChanged
{
    private bool _isSearchMatch;

    public string Text { get; set; } = "";

    public bool IsSearchMatch
    {
        get => _isSearchMatch;
        set
        {
            if (_isSearchMatch == value) return;
            _isSearchMatch = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HighlightBackground)));
        }
    }

    public System.Windows.Media.Brush HighlightBackground =>
        _isSearchMatch
            ? System.Windows.Media.Brushes.Yellow
            : System.Windows.Media.Brushes.Transparent;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public class NodeStatsRow
{
    public string Name { get; set; } = "";
    public bool? IsSchedulingDisabled { get; set; }
    public string SchedulingStatusDisplay => IsSchedulingDisabled switch
    {
        true => "SchedulingDisabled",
        false => "Schedulable",
        _ => "Unknown"
    };
    public Visibility DrainButtonVisibility => IsSchedulingDisabled == false
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility UncordonButtonVisibility => IsSchedulingDisabled == true
        ? Visibility.Visible
        : Visibility.Collapsed;
    public int? RunningPodCount { get; set; }
    public string RunningPodCountDisplay => RunningPodCount?.ToString() ?? "n/a";
    public string CpuCores { get; set; } = "";
    public string CpuPercentDisplay { get; set; } = "n/a";
    public string MemoryBytes { get; set; } = "";
    public string MemoryPercentDisplay { get; set; } = "n/a";
    public double? CpuPercent { get; set; }
    public double? MemoryPercent { get; set; }
}

// ─────────────────────────────────────────────────────────────────────────────
// MainWindow
// ─────────────────────────────────────────────────────────────────────────────
public partial class MainWindow : Window
{
    // Services & state
    private readonly KubernetesService         _k8s         = new();
    private          AppSettings               _settings    = new();
    private          CancellationTokenSource?  _streamCts;
    private          bool                      _paused;
    private          Process?                  _podShellProcess;
    private          CancellationTokenSource?  _podShellCts;
    private          int                       _podTerminalInputStart;

    // Log buffers
    private readonly ObservableCollection<LogLine> _displayLines = new();
    private readonly List<LogLine>                 _allLines     = new();
    private readonly object                        _pendingLock  = new();
    private          List<LogLine>                 _pendingLines = new(256);
    private          int                           _nextDisplayIndex; // how many _allLines have been pushed to _displayLines
    private readonly ObservableCollection<NodeStatsRow> _nodeStats = new();
    private readonly ObservableCollection<DeploymentInfo> _deployments = new();
    private readonly ObservableCollection<LoadBalancerServiceInfo> _loadBalancerServices = new();
    private          DispatcherTimer?                   _nodeStatsTimer;
    private          bool                               _isRefreshingNodeStats;
    private          bool                               _isRunningNodeAction;
    private          bool                               _isRefreshingClusterResources;
    private          bool                               _isRunningDeploymentAction;

    // Flush timer – fires on the UI thread every 150 ms
    private DispatcherTimer? _flushTimer;

    // ─── Window lifecycle ────────────────────────────────────────────────────

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = SettingsService.Load();
        _settings.KubeconfigOrigins = new Dictionary<string, string>(_settings.KubeconfigOrigins, StringComparer.OrdinalIgnoreCase);
        _settings.HiddenContexts = new Dictionary<string, List<string>>(_settings.HiddenContexts, StringComparer.OrdinalIgnoreCase);
        try
        {
            var failed = KubeconfigSnapshotService.MigrateLegacyPaths(_settings);
            if (failed.Count > 0)
                MessageBox.Show(this,
                    $"These kubeconfigs could not be imported and will not be used until replaced:\n\n{string.Join("\n", failed)}",
                    "Kubeconfig import", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Could not save kubeconfig snapshots: {ex.Message}\n\nOriginal files will not be used.",
                "Kubeconfig import", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        ApplyWindowBounds();

        LogView.ItemsSource = _displayLines;
        NodeStatsGrid.ItemsSource = _nodeStats;
        DeploymentsGrid.ItemsSource = _deployments;
        LoadBalancerServicesGrid.ItemsSource = _loadBalancerServices;
        ResetNodeStatsDashboard();
        ResetClusterResourcesDashboard();

        _flushTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(150),
            DispatcherPriority.Background,
            FlushPending,
            Dispatcher);
        _flushTimer.Start();

        _nodeStatsTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(30),
            DispatcherPriority.Background,
            NodeStatsTimer_Tick,
            Dispatcher);
        SyncNodeStatsTimerState();

        RefreshClusterList();
        UpdatePodShellTargetText();
        ResetPodTerminal();

        // Restore the previously-used cluster
        if (_settings.LastKubeconfigPath != null && _settings.LastContext != null)
        {
            foreach (ClusterItem item in ClusterComboBox.Items)
            {
                if (item.KubeconfigPath == _settings.LastKubeconfigPath &&
                    item.ContextName    == _settings.LastContext)
                {
                    ClusterComboBox.SelectedItem = item;
                    break;
                }
            }
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        StopStream();
        StopPodShellProcess();
        _flushTimer?.Stop();
        _nodeStatsTimer?.Stop();

        // Persist window state
        if (WindowState == WindowState.Normal)
        {
            _settings.WindowLeft   = Left;
            _settings.WindowTop    = Top;
            _settings.WindowWidth  = Width;
            _settings.WindowHeight = Height;
        }
        _settings.WindowState = WindowState;

        if (ClusterComboBox.SelectedItem is ClusterItem cluster)
        {
            _settings.LastKubeconfigPath = cluster.KubeconfigPath;
            _settings.LastContext        = cluster.ContextName;
        }
        if (NamespaceList.SelectedItem is string ns)
            _settings.LastNamespace = ns;

        if (TailComboBox.SelectedItem is ComboBoxItem tailItem
            && int.TryParse(tailItem.Tag?.ToString(), out var tailVal))
            _settings.LastTailLines = tailVal;

        SettingsService.Save(_settings);
    }

    private void ApplyWindowBounds()
    {
        WindowState = _settings.WindowState;
        if (_settings.WindowState == WindowState.Normal)
        {
            Left   = _settings.WindowLeft;
            Top    = _settings.WindowTop;
            Width  = _settings.WindowWidth;
            Height = _settings.WindowHeight;
        }

        // Restore tail selection
        foreach (ComboBoxItem item in TailComboBox.Items)
        {
            if (int.TryParse(item.Tag?.ToString(), out var v) && v == _settings.LastTailLines)
            {
                item.IsSelected = true;
                break;
            }
        }
    }

    // ─── Cluster management ──────────────────────────────────────────────────

    private void RefreshClusterList()
    {
        var selected = ClusterComboBox.SelectedItem as ClusterItem;
        ClusterComboBox.Items.Clear();

        foreach (var path in _settings.KubeconfigPaths)
        {
            if (!_settings.KubeconfigOrigins.TryGetValue(path, out var origin)) continue;
            _settings.KubeconfigNames.TryGetValue(path, out var displayName);
            _settings.ContextNames.TryGetValue(path, out var contextNames);
            _settings.HiddenContexts.TryGetValue(path, out var hidden);
            foreach (var item in KubernetesService.GetContexts(path, displayName, contextNames, origin))
            {
                if (hidden != null && hidden.Contains(item.ContextName, StringComparer.Ordinal)) continue;
                ClusterComboBox.Items.Add(item);
            }
        }

        // Re-select the same item if it is still present
        if (selected != null)
        {
            foreach (ClusterItem item in ClusterComboBox.Items)
            {
                if (item.KubeconfigPath == selected.KubeconfigPath &&
                    item.ContextName    == selected.ContextName)
                {
                    ClusterComboBox.SelectedItem = item;
                    break;
                }
            }
        }
    }

    private void ManageKubeconfigs_Click(object sender, RoutedEventArgs e)
    {
        var selectedBefore = ClusterComboBox.SelectedItem as ClusterItem;
        var oldPaths = _settings.KubeconfigPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manager = new KubeconfigManagerWindow(_settings, selectedBefore) { Owner = this };
        if (manager.ShowDialog() != true) return;

        var oldConfigPaths = _settings.KubeconfigPaths;
        var oldNames = _settings.KubeconfigNames;
        var oldContextNames = _settings.ContextNames;
        var oldOrigins = _settings.KubeconfigOrigins;
        var oldHiddenContexts = _settings.HiddenContexts;
        var oldLastPath = _settings.LastKubeconfigPath;
        var oldLastContext = _settings.LastContext;
        var selectedRemoved = selectedBefore != null &&
            (!manager.KubeconfigPaths.Contains(selectedBefore.KubeconfigPath, StringComparer.OrdinalIgnoreCase) ||
             (manager.HiddenContexts.TryGetValue(selectedBefore.KubeconfigPath, out var hidden) &&
              hidden.Contains(selectedBefore.ContextName, StringComparer.Ordinal)));
        var createdFiles = new List<string>();
        try
        {
            foreach (var (path, content) in manager.NewConfigs)
            {
                KubeconfigSnapshotService.WriteNew(path, content);
                createdFiles.Add(path);
            }
            _settings.KubeconfigPaths = manager.KubeconfigPaths.ToList();
            _settings.KubeconfigNames = new Dictionary<string, string>(manager.KubeconfigNames, StringComparer.OrdinalIgnoreCase);
            _settings.ContextNames = new Dictionary<string, Dictionary<string, string>>(manager.ContextNames, StringComparer.OrdinalIgnoreCase);
            _settings.KubeconfigOrigins = new Dictionary<string, string>(manager.KubeconfigOrigins, StringComparer.OrdinalIgnoreCase);
            _settings.HiddenContexts = new Dictionary<string, List<string>>(manager.HiddenContexts, StringComparer.OrdinalIgnoreCase);
            if (selectedRemoved)
            {
                _settings.LastKubeconfigPath = null;
                _settings.LastContext = null;
            }
            SettingsService.SaveOrThrow(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _settings.KubeconfigPaths = oldConfigPaths;
            _settings.KubeconfigNames = oldNames;
            _settings.ContextNames = oldContextNames;
            _settings.KubeconfigOrigins = oldOrigins;
            _settings.HiddenContexts = oldHiddenContexts;
            _settings.LastKubeconfigPath = oldLastPath;
            _settings.LastContext = oldLastContext;
            var cleanupErrors = new List<string>();
            foreach (var path in createdFiles)
            {
                try { File.Delete(path); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    cleanupErrors.Add(path);
                }
            }
            var cleanupMessage = cleanupErrors.Count == 0 ? "" :
                $"\n\nCould not remove these newly created files:\n{string.Join("\n", cleanupErrors)}";
            MessageBox.Show(this, $"Could not save kubeconfig changes: {ex.Message}{cleanupMessage}",
                "Manage kubeconfigs", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (selectedRemoved)
        {
            StopStream();
            StopPodShellProcess();
            ClearLogs();
            NamespaceList.Items.Clear();
            PodList.Items.Clear();
            ContainerList.Items.Clear();
            ResetNodeStatsDashboard();
            ConnStatusText.Text = "Not connected";
        }

        RefreshClusterList();
        var added = _settings.KubeconfigPaths.Count(path => !oldPaths.Contains(path));
        SetStatus(added > 0
            ? $"Added {added} kubeconfig(s)."
            : "Kubeconfig list updated.");
    }

    // ─── Node stats dashboard ───────────────────────────────────────────────

    private async void RefreshNodeStatsBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshNodeStatsAsync();
    }

    private void NodeStatsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateNodeActionState();
    }

    private async void RowDrainNodeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NodeStatsRow selectedNode })
            return;

        if (ClusterComboBox.SelectedItem is not ClusterItem)
        {
            SetStatus("Select a cluster first.");
            return;
        }

        await DrainNodeAsync(selectedNode);
    }

    private async Task DrainNodeAsync(NodeStatsRow selectedNode)
    {
        if (selectedNode.IsSchedulingDisabled == true)
        {
            SetStatus($"Node {selectedNode.Name} is already SchedulingDisabled.");
            return;
        }

        var decision = MessageBox.Show(
            $"Drain node '{selectedNode.Name}'?\n\nThis marks the node unschedulable and evicts workloads, including unmanaged pods. EmptyDir data will be lost. DaemonSet and mirror pods are ignored.",
            "Confirm drain node",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (decision != MessageBoxResult.Yes)
            return;

        await RunNodeActionAsync(
            async ct => await _k8s.DrainNodeAsync(selectedNode.Name, ct),
            $"Draining node {selectedNode.Name}…",
            $"Node {selectedNode.Name} drained.",
            "Failed to drain node.",
            selectedNode.Name);
    }

    private async void RowUncordonNodeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NodeStatsRow selectedNode })
            return;

        if (ClusterComboBox.SelectedItem is not ClusterItem)
        {
            SetStatus("Select a cluster first.");
            return;
        }

        await UncordonNodeAsync(selectedNode);
    }

    private async Task UncordonNodeAsync(NodeStatsRow selectedNode)
    {
        if (selectedNode.IsSchedulingDisabled == false)
        {
            SetStatus($"Node {selectedNode.Name} is already schedulable.");
            return;
        }

        await RunNodeActionAsync(
            async ct => await _k8s.UncordonNodeAsync(selectedNode.Name, ct),
            $"Uncordoning node {selectedNode.Name}…",
            $"Node {selectedNode.Name} uncordoned.",
            "Failed to uncordon node.",
            selectedNode.Name);
    }

    private void NodeStatsAutoRefreshCheck_Changed(object sender, RoutedEventArgs e)
    {
        SyncNodeStatsTimerState();
    }

    private async void WorkspaceTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, WorkspaceTabControl))
            return;

        if (ClusterDashboardTab.IsSelected)
            await RefreshNodeStatsAsync();
        else if (ClusterResourcesTab.IsSelected)
            await RefreshClusterResourcesAsync();

        SyncNodeStatsTimerState();
    }

    private async void NodeStatsTimer_Tick(object? sender, EventArgs e)
    {
        if (!ClusterDashboardTab.IsSelected)
            return;

        await RefreshNodeStatsAsync();
    }

    private void SyncNodeStatsTimerState()
    {
        if (_nodeStatsTimer is null)
            return;

        if (NodeStatsAutoRefreshCheck.IsChecked == true && ClusterDashboardTab.IsSelected)
            _nodeStatsTimer.Start();
        else
            _nodeStatsTimer.Stop();
    }

    private async Task RefreshNodeStatsAsync()
    {
        if (_isRefreshingNodeStats)
            return;

        if (ClusterComboBox.SelectedItem is not ClusterItem cluster)
        {
            NodeStatsHintText.Text = "Select a cluster to load node metrics.";
            SetStatus("Select a cluster first.");
            return;
        }

        _isRefreshingNodeStats = true;
        RefreshNodeStatsBtn.IsEnabled = false;
        UpdateNodeActionState();
        try
        {
            SetStatus("Loading node metrics…");
            var (metrics, schedulingStates) = await _k8s.GetNodeStatsAsync();
            if (ClusterComboBox.SelectedItem is not ClusterItem currentCluster || currentCluster != cluster)
                return;
            Dictionary<string, int>? runningPodCounts = null;
            string? podCountWarning = null;

            try
            {
                runningPodCounts = await _k8s.GetRunningPodCountsByNodeAsync();
            }
            catch (Exception ex)
            {
                podCountWarning = ex.Message;
            }

            if (ClusterComboBox.SelectedItem is not ClusterItem selectedCluster || selectedCluster != cluster)
                return;

            _nodeStats.Clear();
            foreach (var metric in metrics)
            {
                schedulingStates.TryGetValue(metric.Name, out var isSchedulingDisabled);
                var runningPodCount = runningPodCounts?.GetValueOrDefault(metric.Name);

                _nodeStats.Add(new NodeStatsRow
                {
                    Name = metric.Name,
                    IsSchedulingDisabled = schedulingStates.ContainsKey(metric.Name) ? isSchedulingDisabled : null,
                    RunningPodCount = runningPodCount,
                    CpuCores = metric.CpuCores,
                    CpuPercentDisplay = metric.CpuPercentDisplay,
                    MemoryBytes = metric.MemoryBytes,
                    MemoryPercentDisplay = metric.MemoryPercentDisplay,
                    CpuPercent = metric.CpuPercent,
                    MemoryPercent = metric.MemoryPercent
                });
            }

            UpdateNodeStatsSummary(metrics);
            NodeStatsUpdatedText.Text = $"Last updated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            NodeStatsHintText.Text = metrics.Count == 0
                ? "No node metrics returned. Ensure metrics-server is installed and healthy."
                : podCountWarning is null
                    ? $"Loaded {metrics.Count} node metric(s) from {cluster.ContextName}."
                    : $"Loaded {metrics.Count} node metric(s), but running pod counts are unavailable: {podCountWarning}";
            SetStatus(metrics.Count == 0 ? "No node metrics returned." : "Node metrics loaded.");
            UpdateNodeActionState();
        }
        catch (Exception ex)
        {
            if (ClusterComboBox.SelectedItem is ClusterItem currentCluster && currentCluster == cluster)
            {
                NodeStatsHintText.Text = $"Failed to load node metrics: {ex.Message}";
                SetStatus("Failed to load node metrics.");
            }
            UpdateNodeActionState();
        }
        finally
        {
            RefreshNodeStatsBtn.IsEnabled = true;
            _isRefreshingNodeStats = false;
            UpdateNodeActionState();
            if (ClusterDashboardTab.IsSelected &&
                ClusterComboBox.SelectedItem is ClusterItem currentCluster && currentCluster != cluster)
                await RefreshNodeStatsAsync();
        }
    }

    private void UpdateNodeStatsSummary(List<NodeTopMetric> metrics)
    {
        NodeCountValueText.Text = metrics.Count.ToString();

        var cpuSamples = metrics.Where(m => m.CpuPercent.HasValue).Select(m => m.CpuPercent!.Value).ToList();
        AvgCpuValueText.Text = cpuSamples.Count > 0
            ? $"{cpuSamples.Average():0.#}%"
            : "n/a";

        var memSamples = metrics.Where(m => m.MemoryPercent.HasValue).Select(m => m.MemoryPercent!.Value).ToList();
        AvgMemoryValueText.Text = memSamples.Count > 0
            ? $"{memSamples.Average():0.#}%"
            : "n/a";

        var hottest = metrics
            .Where(m => m.CpuPercent.HasValue)
            .OrderByDescending(m => m.CpuPercent)
            .FirstOrDefault();
        PeakNodeValueText.Text = hottest is null
            ? "-"
            : $"{hottest.Name} ({hottest.CpuPercentDisplay})";
    }

    private void ResetNodeStatsDashboard()
    {
        _nodeStats.Clear();
        NodeStatsGrid.SelectedItem = null;
        NodeCountValueText.Text = "0";
        AvgCpuValueText.Text = "0%";
        AvgMemoryValueText.Text = "0%";
        PeakNodeValueText.Text = "-";
        NodeStatsUpdatedText.Text = "Last updated: never";
        NodeStatsHintText.Text = "Select a cluster, then refresh node metrics.";
        UpdateNodeActionState();
    }

    private async Task RunNodeActionAsync(
        Func<CancellationToken, Task> action,
        string runningStatus,
        string successStatus,
        string failureStatus,
        string selectedNode)
    {
        if (_isRunningNodeAction)
            return;

        _isRunningNodeAction = true;
        ClusterComboBox.IsEnabled = false;
        ManageKubeconfigsBtn.IsEnabled = false;
        UpdateNodeActionState();

        try
        {
            SetStatus(runningStatus);
            using var cts = new CancellationTokenSource();
            await action(cts.Token);
            SetStatus(successStatus);

            await RefreshNodeStatsAsync();
            ReselectNode(selectedNode);
        }
        catch (Exception ex)
        {
            _nodeStats.Clear();
            await RefreshNodeStatsAsync();
            NodeStatsHintText.Text = $"{ex.Message} The node state may have changed; refresh to check.";
            SetStatus(failureStatus);
        }
        finally
        {
            _isRunningNodeAction = false;
            ClusterComboBox.IsEnabled = true;
            ManageKubeconfigsBtn.IsEnabled = true;
            UpdateNodeActionState();
        }
    }

    private void ReselectNode(string nodeName)
    {
        var match = _nodeStats.FirstOrDefault(n => string.Equals(n.Name, nodeName, StringComparison.Ordinal));
        NodeStatsGrid.SelectedItem = match;
    }

    private void UpdateNodeActionState()
    {
        NodeStatsGrid.IsEnabled = !_isRefreshingNodeStats && !_isRunningNodeAction;
    }

    private async void RefreshClusterResourcesBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshClusterResourcesAsync();
    }

    private async void RestartDeploymentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DeploymentInfo deployment })
            return;

        if (ClusterComboBox.SelectedItem is not ClusterItem cluster)
        {
            SetStatus("Select a cluster first.");
            return;
        }

        var decision = MessageBox.Show(
            $"Restart deployment '{deployment.Namespace}/{deployment.Name}'?\n\nIts current pods will be terminated and recreated.",
            "Confirm deployment restart",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (decision != MessageBoxResult.Yes || _isRunningDeploymentAction)
            return;

        _isRunningDeploymentAction = true;
        UpdateClusterResourceActionState();
        var restarted = false;
        try
        {
            SetStatus($"Restarting deployment {deployment.Namespace}/{deployment.Name}…");
            await _k8s.RestartDeploymentAsync(
                cluster.KubeconfigPath, cluster.ContextName, deployment.Namespace, deployment.Name);
            SetStatus($"Restart requested for {deployment.Namespace}/{deployment.Name}.");
            restarted = true;
        }
        catch (Exception ex)
        {
            ClusterResourcesHintText.Text = $"Failed to restart deployment: {ex.Message}";
            SetStatus("Failed to restart deployment.");
        }
        finally
        {
            _isRunningDeploymentAction = false;
            UpdateClusterResourceActionState();
        }

        if (restarted)
            await RefreshClusterResourcesAsync();
    }

    private async Task RefreshClusterResourcesAsync()
    {
        if (_isRefreshingClusterResources || _isRunningDeploymentAction)
            return;

        if (ClusterComboBox.SelectedItem is not ClusterItem cluster)
        {
            ClusterResourcesHintText.Text = "Select a cluster to load deployments and LoadBalancer services.";
            SetStatus("Select a cluster first.");
            return;
        }

        _isRefreshingClusterResources = true;
        UpdateClusterResourceActionState();
        try
        {
            SetStatus("Loading deployments and LoadBalancer services…");
            var deployments = await _k8s.GetDeploymentsAsync();
            var services = await _k8s.GetLoadBalancerServicesAsync();
            if (ClusterComboBox.SelectedItem is not ClusterItem currentCluster || currentCluster != cluster)
                return;

            _deployments.Clear();
            foreach (var deployment in deployments)
                _deployments.Add(deployment);

            _loadBalancerServices.Clear();
            foreach (var service in services)
                _loadBalancerServices.Add(service);

            ClusterResourcesUpdatedText.Text = $"Last updated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
            ClusterResourcesHintText.Text =
                services.Count == 0
                    ? $"Loaded {deployments.Count} deployment(s) from {cluster.ContextName}. No LoadBalancer services found."
                    : $"Loaded {deployments.Count} deployment(s) and {services.Count} LoadBalancer service(s) from {cluster.ContextName}.";
            SetStatus("Cluster resources loaded.");
        }
        catch (Exception ex)
        {
            ClusterResourcesHintText.Text = $"Failed to load cluster resources: {ex.Message}";
            SetStatus("Failed to load cluster resources.");
        }
        finally
        {
            _isRefreshingClusterResources = false;
            UpdateClusterResourceActionState();
        }
    }

    private void ResetClusterResourcesDashboard()
    {
        _deployments.Clear();
        _loadBalancerServices.Clear();
        ClusterResourcesUpdatedText.Text = "Last updated: never";
        ClusterResourcesHintText.Text =
            "Select a cluster, then refresh deployments and LoadBalancer services.";
        UpdateClusterResourceActionState();
    }

    private void UpdateClusterResourceActionState()
    {
        var isEnabled = !_isRefreshingClusterResources && !_isRunningDeploymentAction;
        RefreshClusterResourcesBtn.IsEnabled = isEnabled;
        DeploymentsGrid.IsEnabled = isEnabled;
        LoadBalancerServicesGrid.IsEnabled = isEnabled;
    }

    // ─── Navigation: cluster → namespace → pod → container ──────────────────

    private async void ClusterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClusterComboBox.SelectedItem is not ClusterItem item) return;

        StopPodShellProcess();
        StopStream();
        ClearLogs();
        ResetNodeStatsDashboard();
        ResetClusterResourcesDashboard();
        NamespaceList.Items.Clear();
        PodList.Items.Clear();
        ContainerList.Items.Clear();
        ConnStatusText.Text = $"Connecting: {item.ContextName}…";

        try
        {
            _k8s.Connect(item.KubeconfigPath, item.ContextName);
            SetStatus("Loading namespaces…");
            var namespaces = await _k8s.GetNamespacesAsync();
            foreach (var ns in namespaces)
                NamespaceList.Items.Add(ns);

            ConnStatusText.Text = $"Connected: {item.ContextName}";
            SetStatus($"Loaded {namespaces.Count} namespace(s).");

            // Restore previously-selected namespace
            if (_settings.LastNamespace != null &&
                NamespaceList.Items.Contains(_settings.LastNamespace))
                NamespaceList.SelectedItem = _settings.LastNamespace;

            if (ClusterDashboardTab.IsSelected)
                await RefreshNodeStatsAsync();
            else if (ClusterResourcesTab.IsSelected)
                await RefreshClusterResourcesAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"Connection error: {ex.Message}");
            ConnStatusText.Text = "Connection failed";
        }
    }

    private async void NamespaceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        StopPodShellProcess();
        UpdatePodShellTargetText();

        if (NamespaceList.SelectedItem is not string ns) return;

        StopStream();
        ClearLogs();
        PodList.Items.Clear();
        ContainerList.Items.Clear();

        try
        {
            SetStatus($"Loading pods in {ns}…");
            var pods = await _k8s.GetPodsAsync(ns);
            foreach (var pod in pods)
                PodList.Items.Add(pod);
            SetStatus($"Loaded {pods.Count} pod(s) in {ns}.");
        }
        catch (Exception ex)
        {
            SetStatus($"Error loading pods: {ex.Message}");
        }
    }

    private async void PodList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        StopPodShellProcess();
        UpdatePodShellTargetText();

        if (PodList.SelectedItem is not string pod) return;
        if (NamespaceList.SelectedItem is not string ns) return;

        StopStream();
        ClearLogs();
        ContainerList.Items.Clear();

        try
        {
            SetStatus($"Loading containers for {pod}…");
            var containers = await _k8s.GetContainersAsync(ns, pod);
            foreach (var c in containers)
                ContainerList.Items.Add(c);
            SetStatus($"Pod: {pod}");

            if (containers.Count == 1)
                ContainerList.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            SetStatus($"Error loading containers: {ex.Message}");
        }
    }

    private void PodList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ClusterDashboardTab.IsSelected)
            return;

        if (e.OriginalSource is not DependencyObject source)
            return;

        var item = FindAncestor<ListBoxItem>(source);
        if (item?.DataContext is not string podName)
            return;

        if (PodList.SelectedItem is string selectedPod && selectedPod == podName)
            WorkspaceTabControl.SelectedItem = PodWorkspaceTab;
    }

    private void ContainerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        StopPodShellProcess();
        UpdatePodShellTargetText();

        if (ContainerList.SelectedItem is not string) return;

        if (ClusterDashboardTab.IsSelected)
            WorkspaceTabControl.SelectedItem = PodWorkspaceTab;

        StartStream();
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T typed)
                return typed;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    // ─── Log streaming ───────────────────────────────────────────────────────

    private void StartStream()
    {
        StopStream();
        ClearLogs();

        if (ContainerList.SelectedItem  is not string container) return;
        if (PodList.SelectedItem        is not string pod)       return;
        if (NamespaceList.SelectedItem  is not string ns)        return;

        var tail     = GetTailLines();
        var previous = PreviousCheck.IsChecked == true;

        _streamCts = new CancellationTokenSource();
        var ct = _streamCts.Token;

        _ = Task.Run(() => StreamLoopAsync(ns, pod, container, tail, previous, ct));
    }

    private async Task StreamLoopAsync(
        string ns, string pod, string container,
        int?   tail, bool previous,
        CancellationToken ct)
    {
        Dispatch(() => SetStatus("Connecting…"));
        bool firstConnect = true;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Can't follow previous-run logs – they're already finished
                bool follow = !previous;

                // On reconnect, we've already seen the initial tail; request only new lines
                int? effectiveTail = firstConnect ? tail : null;
                firstConnect = false;

                var stream = await _k8s.GetLogStreamAsync(
                    ns, pod, container, effectiveTail, follow, previous, ct);

                Dispatch(() => SetStatus($"Streaming  {pod}/{container}"));

                using var reader = new StreamReader(stream);
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;  // EOF
                    EnqueueLine(line);
                }

                if (ct.IsCancellationRequested) break;

                // Previous-container logs don't reconnect
                if (previous)
                {
                    Dispatch(() => SetStatus("Previous container logs loaded."));
                    break;
                }

                Dispatch(() => SetStatus("Stream ended – reconnecting in 3 s…"));
                await Task.Delay(3_000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Dispatch(() => SetStatus($"Stream error: {ex.Message}  –  retrying in 5 s…"));
                try { await Task.Delay(5_000, ct); } catch { break; }
            }
        }

        Dispatch(() =>
        {
            if (!ct.IsCancellationRequested)
                ConnStatusText.Text = "Stream ended";
        });
    }

    private void StopStream()
    {
        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _streamCts = null;
        _paused         = false;
        PauseBtn.Content = "Pause";
    }

    // ─── Log buffer ──────────────────────────────────────────────────────────

    /// <summary>Called from background threads – thread-safe.</summary>
    private void EnqueueLine(string text)
    {
        lock (_pendingLock)
            _pendingLines.Add(new LogLine { Text = text });
    }

    /// <summary>Fires on the UI thread every 150 ms via DispatcherTimer.</summary>
    private void FlushPending(object? sender, EventArgs e)
    {
        List<LogLine> incoming;
        lock (_pendingLock)
        {
            if (_pendingLines.Count == 0) return;
            incoming      = _pendingLines;
            _pendingLines = new List<LogLine>(256);
        }

        _allLines.AddRange(incoming);

        if (!_paused)
            FlushDisplayFromIndex();
    }

    /// <summary>Push _allLines[_nextDisplayIndex..] through filter/search into _displayLines.</summary>
    private void FlushDisplayFromIndex()
    {
        var filter     = FilterBox.Text;
        var search     = SearchBox.Text;
        var filterComp = FilterCaseCheck.IsChecked == true
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        var searchComp = SearchCaseCheck.IsChecked == true
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        bool hasFilter = !string.IsNullOrEmpty(filter);
        bool hasSearch = !string.IsNullOrEmpty(search);

        int before = _displayLines.Count;

        for (int i = _nextDisplayIndex; i < _allLines.Count; i++)
        {
            var line = _allLines[i];
            if (hasFilter && !line.Text.Contains(filter, filterComp))
                continue;

            line.IsSearchMatch = hasSearch && line.Text.Contains(search, searchComp);
            _displayLines.Add(line);
        }

        _nextDisplayIndex = _allLines.Count;

        if (_displayLines.Count != before)
        {
            UpdateLineCount();
            if (AutoScrollCheck.IsChecked == true && _displayLines.Count > 0)
                LogView.ScrollIntoView(_displayLines[^1]);
        }
    }

    // ─── Log toolbar handlers ────────────────────────────────────────────────

    private void TailComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Only take effect when a container is already selected (restart stream)
        if (ContainerList.SelectedItem is string && IsLoaded)
            StartStream();
    }

    private void PauseBtn_Click(object sender, RoutedEventArgs e)
    {
        _paused          = !_paused;
        PauseBtn.Content = _paused ? "Resume" : "Pause";

        if (!_paused)
            FlushDisplayFromIndex(); // drain any lines buffered during pause
    }

    private void PreviousCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (ContainerList.SelectedItem is string && IsLoaded)
            StartStream();
    }

    private void ClearBtn_Click(object sender, RoutedEventArgs e) => ClearLogs();

    private void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var pod       = PodList.SelectedItem       as string ?? "pod";
        var container = ContainerList.SelectedItem as string ?? "container";
        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title       = "Save Logs",
            Filter      = "Text files (*.txt)|*.txt|Log files (*.log)|*.log|All files (*.*)|*.*",
            DefaultExt  = ".txt",
            FileName    = $"{pod}_{container}_{timestamp}"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            File.WriteAllLines(dlg.FileName, _displayLines.Select(l => l.Text));
            SetStatus($"Saved {_displayLines.Count:N0} lines → {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to save: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ─── Search ──────────────────────────────────────────────────────────────

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
        ApplySearchHighlighting();

    private void SearchCaseCheck_Changed(object sender, RoutedEventArgs e) =>
        ApplySearchHighlighting();

    private void ApplySearchHighlighting()
    {
        var search = SearchBox.Text;
        var comp   = SearchCaseCheck.IsChecked == true
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        bool hasSearch = !string.IsNullOrEmpty(search);

        foreach (var line in _displayLines)
            line.IsSearchMatch = hasSearch && line.Text.Contains(search, comp);
    }

    // ─── Filter ──────────────────────────────────────────────────────────────

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) =>
        RebuildDisplay();

    private void FilterCaseCheck_Changed(object sender, RoutedEventArgs e) =>
        RebuildDisplay();

    /// <summary>Re-filter _allLines from scratch and rebuild _displayLines.</summary>
    private void RebuildDisplay()
    {
        _displayLines.Clear();
        _nextDisplayIndex = 0;
        FlushDisplayFromIndex();
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private void ClearLogs()
    {
        StopFlushingPending();
        _displayLines.Clear();
        _allLines.Clear();
        _nextDisplayIndex = 0;
        UpdateLineCount();
    }

    private void StopFlushingPending()
    {
        lock (_pendingLock)
            _pendingLines.Clear();
    }

    private int? GetTailLines()
    {
        if (TailComboBox.SelectedItem is ComboBoxItem item
            && int.TryParse(item.Tag?.ToString(), out var v))
            return v == -1 ? null : v;
        return 500;
    }

    private void UpdateLineCount() =>
        LineCountText.Text = _allLines.Count == _displayLines.Count
            ? $"{_displayLines.Count:N0} lines"
            : $"{_displayLines.Count:N0} / {_allLines.Count:N0} lines";

    private void SetStatus(string message) => StatusText.Text = message;

    private void Dispatch(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.Invoke(action);
    }

    // ─── Pod shell ───────────────────────────────────────────────────────────

    private async void RunPodShellBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_podShellProcess is { HasExited: false })
        {
            SetStatus("Pod shell session already connected.");
            return;
        }

        if (ClusterComboBox.SelectedItem is not ClusterItem cluster)
        {
            SetStatus("Select a cluster first.");
            return;
        }
        if (NamespaceList.SelectedItem is not string ns)
        {
            SetStatus("Select a namespace first.");
            return;
        }
        if (PodList.SelectedItem is not string pod)
        {
            SetStatus("Select a pod first.");
            return;
        }
        if (ContainerList.SelectedItem is not string container)
        {
            SetStatus("Select a container first.");
            return;
        }

        var shellPath = (PodShellComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "/bin/sh";
        var psi = BuildInteractivePodShellStartInfo(cluster, ns, pod, container, shellPath);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        try
        {
            if (!process.Start())
            {
                SetStatus("Failed to start kubectl exec.");
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not start kubectl. Ensure kubectl is installed and available in PATH.\n\n{ex.Message}",
                "kubectl not available",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        _podShellProcess = process;
        _podShellCts = new CancellationTokenSource();
        process.StandardInput.NewLine = "\n";

        RunShellBtn.IsEnabled = false;
        StopShellBtn.IsEnabled = true;
        PodTerminalBox.IsReadOnly = false;
        PodTerminalBox.Focus();

        AppendPodTerminalText($"Connected: {ns}/{pod}/{container}  ({shellPath})" + Environment.NewLine);
        SetStatus($"Connected pod shell to {pod}/{container}.");

        _ = Task.Run(() => PumpPodShellOutputAsync(process.StandardOutput, _podShellCts.Token));
        _ = Task.Run(() => PumpPodShellOutputAsync(process.StandardError, _podShellCts.Token));

        try
        {
            await process.WaitForExitAsync();
            AppendPodTerminalText(Environment.NewLine + $"[session ended: exit {process.ExitCode}]" + Environment.NewLine);
            SetStatus($"Pod shell disconnected (exit {process.ExitCode}).");
        }
        catch (Exception ex)
        {
            AppendPodTerminalText(Environment.NewLine + $"[pod shell error] {ex.Message}" + Environment.NewLine);
            SetStatus("Pod shell failed.");
        }
        finally
        {
            process.Dispose();
            if (ReferenceEquals(_podShellProcess, process))
                _podShellProcess = null;

            _podShellCts?.Cancel();
            _podShellCts?.Dispose();
            _podShellCts = null;

            RunShellBtn.IsEnabled = true;
            StopShellBtn.IsEnabled = false;
            PodTerminalBox.IsReadOnly = true;
            _podTerminalInputStart = PodTerminalBox.Text.Length;
        }
    }

    private void StopPodShellBtn_Click(object sender, RoutedEventArgs e)
    {
        StopPodShellProcess();
        SetStatus("Pod shell disconnected.");
    }

    private void ClearPodShellBtn_Click(object sender, RoutedEventArgs e)
    {
        ResetPodTerminal();
        SetStatus("Pod terminal cleared.");
    }

    private ProcessStartInfo BuildInteractivePodShellStartInfo(
        ClusterItem cluster,
        string ns,
        string pod,
        string container,
        string shellPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "kubectl",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("--kubeconfig");
        psi.ArgumentList.Add(cluster.KubeconfigPath);
        psi.ArgumentList.Add("--context");
        psi.ArgumentList.Add(cluster.ContextName);
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add(ns);
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(pod);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(container);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(shellPath);
        psi.ArgumentList.Add("-i");

        return psi;
    }

    private async Task PumpPodShellOutputAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[256];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                AppendPodTerminalText(new string(buffer, 0, read));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // session is being stopped
        }
        catch (Exception ex)
        {
            AppendPodTerminalText(Environment.NewLine + $"[read error] {ex.Message}" + Environment.NewLine);
        }
    }

    private void StopPodShellProcess()
    {
        _podShellCts?.Cancel();

        var process = _podShellProcess;
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            AppendPodTerminalText(Environment.NewLine + $"[stop error] {ex.Message}" + Environment.NewLine);
        }
        finally
        {
            if (ReferenceEquals(_podShellProcess, process))
                _podShellProcess = null;

            RunShellBtn.IsEnabled = true;
            StopShellBtn.IsEnabled = false;
            PodTerminalBox.IsReadOnly = true;
            _podTerminalInputStart = PodTerminalBox.Text.Length;
        }
    }

    private void PodTerminalBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_podShellProcess is null || _podShellProcess.HasExited)
        {
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            // If text is selected, let WPF copy it. If not, send Ctrl+C to the remote shell.
            if (PodTerminalBox.SelectionLength > 0)
                return;

            e.Handled = true;
            try
            {
                _podShellProcess.StandardInput.Write("\x3");
                _podShellProcess.StandardInput.Flush();
            }
            catch { }
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var current = PodTerminalBox.Text;
            var command = current.Length >= _podTerminalInputStart
                ? current[_podTerminalInputStart..]
                : string.Empty;

            // Remove local typed echo so the command appears only once when the remote shell echoes it.
            if (current.Length >= _podTerminalInputStart)
            {
                PodTerminalBox.Text = current[.._podTerminalInputStart];
                PodTerminalBox.CaretIndex = PodTerminalBox.Text.Length;
            }

            try
            {
                _podShellProcess.StandardInput.Write(command);
                _podShellProcess.StandardInput.Write("\n");
                _podShellProcess.StandardInput.Flush();
            }
            catch (Exception ex)
            {
                AppendPodTerminalText($"[write error] {ex.Message}" + Environment.NewLine);
            }

            return;
        }

        if (e.Key == Key.Back && PodTerminalBox.CaretIndex <= _podTerminalInputStart)
        {
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.Left || e.Key == Key.Home) && PodTerminalBox.CaretIndex <= _podTerminalInputStart)
        {
            e.Handled = true;
            return;
        }

        if (PodTerminalBox.SelectionStart < _podTerminalInputStart)
        {
            e.Handled = true;
            PodTerminalBox.CaretIndex = PodTerminalBox.Text.Length;
        }
    }

    private void PodTerminalBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_podShellProcess is null || _podShellProcess.HasExited)
        {
            e.Handled = true;
            return;
        }

        if (PodTerminalBox.SelectionStart < _podTerminalInputStart)
            e.Handled = true;
    }

    private void PodTerminalBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        // Intentionally allow selecting old output so users can copy from the terminal.
    }

    private void UpdatePodShellTargetText()
    {
        var ns = NamespaceList.SelectedItem as string;
        var pod = PodList.SelectedItem as string;
        var container = ContainerList.SelectedItem as string;

        PodShellTargetText.Text =
            ns is null || pod is null || container is null
                ? "Select namespace, pod, and container"
                : $"{ns}/{pod}/{container}";
    }

    private void ResetPodTerminal()
    {
        PodTerminalBox.Clear();
        _podTerminalInputStart = 0;
        AppendPodTerminalText("Pod terminal ready. Click Connect to start a shell session." + Environment.NewLine);
    }

    private void AppendPodTerminalText(string text)
    {
        Dispatch(() =>
        {
            PodTerminalBox.AppendText(text);
            PodTerminalBox.CaretIndex = PodTerminalBox.Text.Length;
            PodTerminalBox.ScrollToEnd();
            _podTerminalInputStart = PodTerminalBox.Text.Length;
        });
    }
}
