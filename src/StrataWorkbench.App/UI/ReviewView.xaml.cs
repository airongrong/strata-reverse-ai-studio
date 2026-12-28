using System.Windows;
using System.Windows.Controls;
using StrataWorkbench.AI;
using StrataWorkbench.Models;

namespace StrataWorkbench.App.UI;

/// <summary>
/// Module 27: UI/ReviewView.xaml - Displays dual-model divergences and provides traceable Confirm / Reject / Revert actions.
/// </summary>
public partial class ReviewView : UserControl
{
    public event Func<NoteState, string, Task>? DecisionSubmitted;

    public ReviewView()
    {
        InitializeComponent();
    }

    public void BindDivergences(IEnumerable<ReviewDivergence> divergences)
    {
        DivergenceList.ItemsSource = divergences;
    }

    public async Task Confirm(string noteBody)
    {
        if (DecisionSubmitted is not null)
            await DecisionSubmitted(NoteState.Confirmed, noteBody);
    }

    public async Task Reject(string noteBody)
    {
        if (DecisionSubmitted is not null)
            await DecisionSubmitted(NoteState.Rejected, noteBody);
    }

    private async void OnConfirmClick(object sender, RoutedEventArgs e) =>
        await Confirm("人工核对证据后确认当前静态分析结论。");

    private async void OnRejectClick(object sender, RoutedEventArgs e) =>
        await Reject("人工复核驳回模型结论，需补充静态证据。");

    private async void OnRevertClick(object sender, RoutedEventArgs e)
    {
        if (DecisionSubmitted is not null)
            await DecisionSubmitted(NoteState.Draft, "已撤回为草稿状态，待进一步核实。");
    }
}
