using System.Windows;
using System.IO;
using System.Windows.Controls;

namespace KubeLogViewer;

public partial class KubeconfigEditorWindow : Window
{
    private readonly bool _requiresContent;
    public string DisplayName => NameTextBox.Text.Trim();
    public string ContentText => ContentTextBox.Text;

    public KubeconfigEditorWindow(string title, string name, string content, bool showContent, bool readOnly)
    {
        InitializeComponent();
        Title = title;
        NameTextBox.Text = name;
        ContentTextBox.Text = content;
        ContentPanel.Visibility = showContent ? Visibility.Visible : Visibility.Collapsed;
        _requiresContent = showContent && !readOnly;

        if (readOnly)
        {
            DescriptionText.Text = "Read-only view. This file may contain credentials.";
            NamePanel.Visibility = Visibility.Collapsed;
            ContentTextBox.IsReadOnly = true;
            CancelButton.Visibility = Visibility.Collapsed;
            SaveButton.Content = "Close";
        }
        else if (!showContent)
        {
            DescriptionText.Text = "Only the name shown in KLogScope will change.";
            Width = 480;
            MinWidth = 440;
            Height = 250;
            MinHeight = 250;
            ResizeMode = ResizeMode.NoResize;
        }
        else
        {
            DescriptionText.Text = "Enter a name and paste your kubeconfig. Save changes in the kubeconfig window to finish.";
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (NamePanel.Visibility == Visibility.Visible)
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        }
        else
            ContentTextBox.Focus();
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ErrorText != null) ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string message, Control control)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        control.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (NamePanel.Visibility == Visibility.Visible && string.IsNullOrWhiteSpace(DisplayName))
        {
            ShowError("Enter a display name.", NameTextBox);
            return;
        }
        if (_requiresContent && string.IsNullOrWhiteSpace(ContentText))
        {
            ShowError("Paste a kubeconfig.", ContentTextBox);
            return;
        }
        if (_requiresContent)
        {
            try
            {
                var path = KubeconfigSnapshotService.NewPath();
                var content = KubeconfigSnapshotService.ResolveRelativePaths(ContentText, Path.GetDirectoryName(path)!);
                if (KubernetesService.GetContextsFromText(content, path).Count == 0)
                {
                    ShowError("This kubeconfig has no contexts.", ContentTextBox);
                    return;
                }
            }
            catch (Exception ex) when (ex is YamlDotNet.Core.YamlException or InvalidOperationException or
                                       ArgumentException or IOException or InvalidDataException or NotSupportedException)
            {
                ShowError("The kubeconfig could not be read. Check the YAML and try again.", ContentTextBox);
                return;
            }
        }
        DialogResult = true;
    }
}
