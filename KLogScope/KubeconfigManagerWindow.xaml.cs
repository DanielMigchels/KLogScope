using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace KubeLogViewer;

public partial class KubeconfigManagerWindow : Window, INotifyPropertyChanged
{
    private readonly List<string> _paths;
    private readonly Dictionary<string, string> _names;
    private readonly Dictionary<string, Dictionary<string, string>> _contextNames;
    private readonly Dictionary<string, string> _origins;
    private readonly Dictionary<string, HashSet<string>> _hiddenContexts;
    private readonly Dictionary<string, string> _newConfigs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ClusterItem? _currentCluster;
    private KubeconfigEntry? _selectedEntry;
    private bool _hasChanges;

    public ObservableCollection<KubeconfigEntry> Entries { get; } = new();
    public IReadOnlyList<string> KubeconfigPaths => _paths;
    public IReadOnlyDictionary<string, string> KubeconfigNames => _names;
    public IReadOnlyDictionary<string, Dictionary<string, string>> ContextNames => _contextNames;
    public IReadOnlyDictionary<string, string> KubeconfigOrigins => _origins;
    public IReadOnlyDictionary<string, List<string>> HiddenContexts => _hiddenContexts.ToDictionary(
        pair => pair.Key, pair => pair.Value.ToList(), StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, string> NewConfigs => _newConfigs;

    public KubeconfigEntry? SelectedEntry
    {
        get => _selectedEntry;
        set
        {
            if (ReferenceEquals(_selectedEntry, value)) return;
            _selectedEntry = value;
            OnPropertyChanged();
            UpdateSelectionControls();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public KubeconfigManagerWindow(AppSettings settings, ClusterItem? currentCluster = null)
    {
        InitializeComponent();
        _currentCluster = currentCluster;
        _paths = settings.KubeconfigPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _names = new Dictionary<string, string>(settings.KubeconfigNames, StringComparer.OrdinalIgnoreCase);
        _contextNames = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, names) in settings.ContextNames)
            _contextNames[path] = new Dictionary<string, string>(names, StringComparer.Ordinal);
        _origins = new Dictionary<string, string>(settings.KubeconfigOrigins, StringComparer.OrdinalIgnoreCase);
        _hiddenContexts = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, names) in settings.HiddenContexts)
            _hiddenContexts[path] = new HashSet<string>(names, StringComparer.Ordinal);
        DataContext = this;
        CollectionViewSource.GetDefaultView(Entries).Filter = MatchesSearch;
        RefreshEntries(currentCluster?.KubeconfigPath, currentCluster?.ContextName);
    }

    private void AddMenu_Click(object sender, RoutedEventArgs e)
    {
        AddMenu.PlacementTarget = AddButton;
        AddMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        AddMenu.IsOpen = true;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new KubeconfigEditorWindow("Add kubeconfig", "", "", true, false) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var path = KubeconfigSnapshotService.NewPath();
        string content;
        try
        {
            content = KubeconfigSnapshotService.ResolveRelativePaths(dialog.ContentText, Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) when (IsImportError(ex))
        {
            MessageBox.Show(this, "The kubeconfig could not be imported. Check its file paths and try again.",
                "Add kubeconfig", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var contexts = KubernetesService.GetContextsFromText(content, path);
        _newConfigs.Add(path, content);
        _paths.Add(path);
        _origins[path] = "";
        if (contexts.Count == 1)
            _contextNames[path] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [contexts[0].ContextName] = dialog.DisplayName
            };
        else
            _names[path] = dialog.DisplayName;
        RefreshEntries(path);
        MarkChanged();
    }

    private void AddFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select kubeconfig file",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube")
        };
        if (dialog.ShowDialog(this) != true) return;
        if (ContainsSource(dialog.FileName))
        {
            MessageBox.Show(this, "That kubeconfig is already in the list. Restore a hidden cluster or replace its file to import it again.", "Already added",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var path = AddSnapshot(dialog.FileName);
            if (path == null)
            {
                ShowNoContexts(dialog.FileName);
                return;
            }
            RefreshEntries(path);
            MarkChanged();
        }
        catch (Exception ex) when (IsImportError(ex))
        {
            ShowImportError(dialog.FileName);
        }
    }

    private void ImportOpenLens_Click(object sender, RoutedEventArgs e)
    {
        var found = OpenLensDiscovery.DiscoverKubeconfigPaths().Where(path => !ContainsSource(path)).ToList();
        if (found.Count == 0)
        {
            MessageBox.Show(this, "No new kubeconfigs were found.", "Import OpenLens",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var (lastAdded, noContexts, failed) = ImportSnapshots(found);
        if (lastAdded != null)
        {
            RefreshEntries(lastAdded);
            MarkChanged();
        }
        if (failed.Count > 0 || noContexts.Count > 0)
        {
            var messages = new List<string>();
            if (noContexts.Count > 0)
                messages.Add($"Skipped files without contexts:\n{string.Join("\n", noContexts)}");
            if (failed.Count > 0)
                messages.Add($"Could not import these files:\n{string.Join("\n", failed)}");
            MessageBox.Show(this, string.Join("\n\n", messages), "Import OpenLens",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private (string? LastAdded, List<string> NoContexts, List<string> Failed) ImportSnapshots(IEnumerable<string> sources)
    {
        var noContexts = new List<string>();
        var failed = new List<string>();
        string? lastAdded = null;
        foreach (var source in sources)
        {
            try
            {
                var added = AddSnapshot(source);
                if (added == null) noContexts.Add(source);
                else lastAdded = added;
            }
            catch (Exception ex) when (IsImportError(ex)) { failed.Add(source); }
        }
        return (lastAdded, noContexts, failed);
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is not { } entry) return;
        if (!_origins.ContainsKey(entry.Path)) return;
        try
        {
            var content = _newConfigs.TryGetValue(entry.Path, out var text) ? text : File.ReadAllText(entry.Path);
            new KubeconfigEditorWindow("View kubeconfig", "", content, true, true) { Owner = this }.ShowDialog();
        }
        catch (IOException ex)
        {
            MessageBox.Show(this, $"Could not read the kubeconfig: {ex.Message}", "View kubeconfig",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (UnauthorizedAccessException ex)
        {
            MessageBox.Show(this, $"Could not read the kubeconfig: {ex.Message}", "View kubeconfig",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is not { ContextName: { } context } entry) return;
        var dialog = new KubeconfigEditorWindow("Rename cluster", entry.DisplayName, "", false, false) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.DisplayName == entry.DisplayName) return;
        if (!_contextNames.TryGetValue(entry.Path, out var names))
            _contextNames[entry.Path] = names = new Dictionary<string, string>(StringComparer.Ordinal);
        names[context] = dialog.DisplayName;
        RefreshEntries(entry.Path, context);
        MarkChanged();
    }

    private void ChangeFile_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is not { } entry) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select replacement kubeconfig file",
            Filter = "All files (*.*)|*.*",
            InitialDirectory = Path.GetDirectoryName(entry.Path)
        };
        if (dialog.ShowDialog(this) != true) return;
        var source = Path.GetFullPath(dialog.FileName);
        if (ContainsSource(source, entry.Path))
        {
            MessageBox.Show(this, "That kubeconfig is already in the list.", "Already added",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            var content = KubeconfigSnapshotService.ReadSource(source);
            var newPath = KubeconfigSnapshotService.NewPath();
            if (!HasContexts(content, newPath, source))
            {
                ShowNoContexts(source);
                return;
            }
            var index = _paths.FindIndex(path => string.Equals(path, entry.Path, StringComparison.OrdinalIgnoreCase));
            _paths[index] = newPath;
            _newConfigs[newPath] = content;
            _origins.Remove(entry.Path);
            _origins[newPath] = source;
            if (_names.Remove(entry.Path, out var name)) _names[newPath] = name;
            if (_contextNames.Remove(entry.Path, out var aliases)) _contextNames[newPath] = aliases;
            if (_hiddenContexts.Remove(entry.Path, out var hidden)) _hiddenContexts[newPath] = hidden;
            _newConfigs.Remove(entry.Path);
            RefreshEntries(newPath, entry.ContextName);
            MarkChanged();
        }
        catch (Exception ex) when (IsImportError(ex))
        {
            ShowImportError(source);
        }
    }

    private void Visibility_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is not { ContextName: { } context } entry) return;
        if (!_hiddenContexts.TryGetValue(entry.Path, out var hidden))
            _hiddenContexts[entry.Path] = hidden = new HashSet<string>(StringComparer.Ordinal);
        if (!hidden.Remove(context)) hidden.Add(context);
        if (hidden.Count == 0) _hiddenContexts.Remove(entry.Path);
        RefreshEntries(entry.Path, context);
        MarkChanged();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntry is not { } entry) return;
        var result = MessageBox.Show(this,
            "Remove this kubeconfig and all its contexts from KLogScope?\n\nThe file itself will not be deleted.",
            "Remove kubeconfig", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;
        _paths.RemoveAll(path => string.Equals(path, entry.Path, StringComparison.OrdinalIgnoreCase));
        _names.Remove(entry.Path);
        _contextNames.Remove(entry.Path);
        _origins.Remove(entry.Path);
        _hiddenContexts.Remove(entry.Path);
        _newConfigs.Remove(entry.Path);
        RefreshEntries();
        MarkChanged();
    }

    private void Done_Click(object sender, RoutedEventArgs e) => DialogResult = _hasChanges;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_hasChanges || DialogResult == true) return;
        e.Cancel = MessageBox.Show(this, "Discard your unsaved kubeconfig changes?",
            "Discard changes", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes;
    }

    private void MarkChanged()
    {
        _hasChanges = true;
        ChangesText.Text = "You have unsaved changes.";
        CancelButton.Visibility = Visibility.Visible;
        DoneButton.Content = "Save changes";
    }

    private bool ContainsSource(string source, string? exceptPath = null)
    {
        var fullPath = Path.GetFullPath(source);
        return _origins.Any(pair =>
                   !string.Equals(pair.Key, exceptPath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(pair.Value, fullPath, StringComparison.OrdinalIgnoreCase)) ||
               _paths.Any(path => !_origins.ContainsKey(path) &&
                   !string.Equals(path, exceptPath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Path.GetFullPath(path), fullPath, StringComparison.OrdinalIgnoreCase));
    }

    private string? AddSnapshot(string source)
    {
        source = Path.GetFullPath(source);
        var content = KubeconfigSnapshotService.ReadSource(source);
        var path = KubeconfigSnapshotService.NewPath();
        if (!HasContexts(content, path, source)) return null;
        _paths.Add(path);
        _newConfigs.Add(path, content);
        _origins[path] = source;
        return path;
    }

    private static bool HasContexts(string content, string path, string source) =>
        KubernetesService.GetContextsFromText(content, path, originalPath: source).Count > 0;

    private static bool IsImportError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or YamlDotNet.Core.YamlException or
              ArgumentException or InvalidOperationException or NotSupportedException;

    private void ShowNoContexts(string source) =>
        MessageBox.Show(this, $"This kubeconfig has no contexts:\n\n{source}",
            "Import kubeconfig", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void ShowImportError(string source) =>
        MessageBox.Show(this, $"Could not import this kubeconfig:\n\n{source}\n\nCheck that it is readable and contains valid contexts.",
            "Import kubeconfig", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void RefreshEntries(string? selectedPath = null, string? selectedContext = null)
    {
        Entries.Clear();
        foreach (var path in _paths)
        {
            if (!_origins.TryGetValue(path, out var origin))
            {
                Entries.Add(new KubeconfigEntry(Path.GetFileName(path), path, null,
                    "Could not import the original file. Replace or remove it.", false, null));
                continue;
            }
            _names.TryGetValue(path, out var name);
            _contextNames.TryGetValue(path, out var aliases);
            var contexts = _newConfigs.TryGetValue(path, out var text)
                ? KubernetesService.GetContextsFromText(text, path, name, aliases, origin)
                : KubernetesService.GetContexts(path, name, aliases, origin);
            if (contexts.Count == 0)
                Entries.Add(new KubeconfigEntry(name ?? Path.GetFileName(path), path, null,
                    File.Exists(path) ? "No contexts found or invalid kubeconfig" : "Stored copy not found", false, null));
            else
                foreach (var context in contexts)
                {
                    var isHidden = _hiddenContexts.TryGetValue(path, out var hidden) && hidden.Contains(context.ContextName);
                    var isCurrent = _currentCluster != null &&
                        string.Equals(_currentCluster.KubeconfigPath, path, StringComparison.OrdinalIgnoreCase) &&
                        _currentCluster.ContextName == context.ContextName;
                    Entries.Add(new KubeconfigEntry(context.DisplayName, path, context.ContextName,
                        isHidden ? "Hidden from the cluster list" :
                        isCurrent ? "Currently selected in the cluster list" : "Shown in the cluster list",
                        isHidden, context.ServerAddress));
                }
        }
        var selected = Entries.FirstOrDefault(entry =>
            string.Equals(entry.Path, selectedPath, StringComparison.OrdinalIgnoreCase) &&
            (selectedContext == null || entry.ContextName == selectedContext));
        if (selected != null && !MatchesSearch(selected)) SearchBox.Clear();
        SelectedEntry = selected;
        UpdateEmptyState();
    }

    private bool MatchesSearch(object item)
    {
        if (item is not KubeconfigEntry entry) return false;
        var search = SearchBox.Text.Trim();
        return search.Length == 0 ||
               entry.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               (entry.ContextName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (entry.ServerAddress?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               entry.Path.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DataContext == null) return;
        CollectionViewSource.GetDefaultView(Entries).Refresh();
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        var empty = CollectionViewSource.GetDefaultView(Entries).IsEmpty;
        EmptyMessage.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = Entries.Count == 0
            ? "No kubeconfigs yet. Use Add kubeconfig to get started."
            : "No clusters match your search.";
    }

    private void UpdateSelectionControls()
    {
        var hasSelection = SelectedEntry != null;
        SelectionMessage.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
        DetailScroll.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        ViewButton.IsEnabled = hasSelection && _origins.ContainsKey(SelectedEntry!.Path);
        RenameButton.IsEnabled = SelectedEntry?.ContextName != null;
        VisibilityButton.IsEnabled = SelectedEntry?.ContextName != null;
        VisibilityButton.Content = SelectedEntry?.IsHidden == true ? "Restore cluster" : "Remove cluster";
        ChangeFileButton.IsEnabled = hasSelection;
        RemoveButton.IsEnabled = hasSelection;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public record KubeconfigEntry(
    string DisplayName, string Path, string? ContextName, string Status, bool IsHidden, string? ServerAddress)
{
    public string ContextDisplay => ContextName ?? "Not available";
    public string ServerAddressDisplay => string.IsNullOrWhiteSpace(ServerAddress) ? "Not available" : ServerAddress;
    public string ListStatus => ContextName == null
        ? "Unavailable"
        : IsHidden ? "Hidden" : Status == "Currently selected in the cluster list" ? "Current" : "";
}
