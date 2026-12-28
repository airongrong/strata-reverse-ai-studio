using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using StrataWorkbench.App.ViewModels;
using StrataWorkbench.Core;
using StrataWorkbench.Export;

namespace StrataWorkbench.App.UI;

/// <summary>
/// Module 24: UI/MainWindow.xaml - Simplified Chinese 3-pane desktop workbench with drag-and-drop import,
/// theme switching, keyboard navigation, and 2-second real resource monitoring.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly DispatcherTimer _resourceTimer;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        ReviewPanel.DecisionSubmitted += (state, body) => _vm.RecordDecisionAsync(state, body);

        _resourceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _resourceTimer.Tick += async (_, _) => await _vm.SampleResourcesAsync();
        _resourceTimer.Start();
        Loaded += async (_, _) => await _vm.SampleResourcesAsync();
        Closed += (_, _) => { _resourceTimer.Stop(); _vm.Dispose(); };
    }

    public void OpenProject(string projectDirectory)
    {
        _vm.OpenProject(projectDirectory);
    }

    private void OnOpenProjectClick(object sender, RoutedEventArgs e)
    {
        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "StrataWorkbenchProjects", "Workspace_" + DateTime.Now.ToString("yyyyMMdd"));
        OpenProject(defaultDir);
    }

    private async void OnImportFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要只读分析的本地文件（PE/CLR/ELF/APK/DEX/Ghidra JSONL/文本）",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            foreach (var f in dlg.FileNames)
                await _vm.ImportFileAsync(f);
        }
    }

    private async void OnFileDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            foreach (var f in files)
                await _vm.ImportFileAsync(f);
        }
    }

    private void OnFunctionSelected(object sender, SelectionChangedEventArgs e)
    {
        CodeViewer.Compare(_vm.OriginalCodeText, _vm.RefactoredCodeText);
        if (_vm.CurrentStore is not null && _vm.SelectedFunction is not null)
        {
            CallGraphViewer.Bind(new CallGraph(_vm.CurrentStore), _vm.SelectedFunction.StableKey);
        }
    }

    private void OnSearchClick(object sender, RoutedEventArgs e) => _vm.ExecuteSearch();

    private async void OnAnalyzeClick(object sender, RoutedEventArgs e)
    {
        await _vm.RunPrimaryAnalysisAsync();
        CodeViewer.Compare(_vm.OriginalCodeText, _vm.RefactoredCodeText);
    }

    private async void OnReviewClick(object sender, RoutedEventArgs e)
    {
        await _vm.RunIndependentReviewAsync();
        ReviewPanel.BindDivergences(_vm.Divergences);
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_vm.CurrentStore is null)
        {
            MessageBox.Show("请先打开或导入项目。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "导出静态分析报告",
            Filter = "Markdown (*.md)|*.md|离线 HTML (*.html)|*.html|JSON (*.json)|*.json|PDF (*.pdf)|*.pdf",
            FileName = "strata-report.md"
        };
        if (dlg.ShowDialog() == true)
        {
            var fmt = Path.GetExtension(dlg.FileName).ToLowerInvariant() switch
            {
                ".html" => ExportFormat.Html,
                ".json" => ExportFormat.Json,
                ".pdf" => ExportFormat.Pdf,
                _ => ExportFormat.Markdown
            };
            var outPath = new Reporter(_vm.CurrentStore).Export(dlg.FileName, new ExportOptions(fmt, _vm.Settings.HideAbsolutePathsInExport));
            MessageBox.Show($"已安全导出报告：\n{outPath}", "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_vm.Settings) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _ = _vm.ProbeStrataAsync();
        }
    }

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        _vm.Settings.DarkTheme = !_vm.Settings.DarkTheme;
        App.ApplyTheme(_vm.Settings.DarkTheme);
    }

    private void OnCancelTaskClick(object sender, RoutedEventArgs e) => _vm.CancelActiveTask();
}
