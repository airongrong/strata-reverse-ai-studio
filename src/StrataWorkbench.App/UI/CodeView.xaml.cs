using System.Windows;
using System.Windows.Controls;

namespace StrataWorkbench.App.UI;

/// <summary>
/// Module 25: UI/CodeView.xaml - Virtualized original/pseudocode viewer, side-by-side refactor comparison, and evidence jump.
/// </summary>
public partial class CodeView : UserControl
{
    public CodeView()
    {
        InitializeComponent();
    }

    public void Compare(string originalText, string refactoredText)
    {
        OriginalLinesList.ItemsSource = string.IsNullOrEmpty(originalText)
            ? Array.Empty<string>()
            : originalText.Replace("\r\n", "\n").Split('\n');
        RefactoredTextBox.Text = refactoredText ?? string.Empty;
        JumpStatusText.Text = string.Empty;
    }

    public bool Jump(string evidenceRef)
    {
        if (string.IsNullOrWhiteSpace(evidenceRef)) return false;
        var items = OriginalLinesList.ItemsSource as IEnumerable<string>;
        if (items is null) return false;

        int index = 0;
        foreach (var line in items)
        {
            if (line.StartsWith(evidenceRef.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                OriginalLinesList.SelectedIndex = index;
                OriginalLinesList.ScrollIntoView(OriginalLinesList.SelectedItem);
                JumpStatusText.Text = string.Empty;
                return true;
            }
            index++;
        }

        JumpStatusText.Text = $"无效证据引用（已标红）：{evidenceRef}";
        return false;
    }

    private void OnJumpClick(object sender, RoutedEventArgs e) => Jump(JumpRefBox.Text);

    private void OnCompareToggle(object sender, RoutedEventArgs e)
    {
        if (RightCol is null || RefactorGroup is null) return;
        bool show = SideBySideCheck.IsChecked == true;
        RightCol.Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        RefactorGroup.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
