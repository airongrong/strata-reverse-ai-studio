using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using StrataWorkbench.Core;

namespace StrataWorkbench.App.UI;

/// <summary>
/// Module 26: UI/GraphView.xaml - Zoomable on-demand call graph with cycle deduplication and 100-node initial viewport cap.
/// </summary>
public partial class GraphView : UserControl
{
    private CallGraph? _callGraph;
    private string? _rootKey;
    private int _currentDepth = 1;

    public GraphView()
    {
        InitializeComponent();
    }

    public void Bind(CallGraph callGraph, string rootStableKey)
    {
        _callGraph = callGraph;
        _rootKey = rootStableKey;
        _currentDepth = 1;
        Render();
    }

    public void Expand()
    {
        _currentDepth = Math.Min(5, _currentDepth + 1);
        Render();
    }

    public void Collapse()
    {
        _currentDepth = Math.Max(1, _currentDepth - 1);
        Render();
    }

    private void Render()
    {
        GraphCanvas.Children.Clear();
        if (_callGraph is null || string.IsNullOrWhiteSpace(_rootKey)) return;

        var sub = _callGraph.GetNeighbors(_rootKey, maxDepth: _currentDepth, maxNodes: CallGraph.DefaultViewportNodeCap);
        var positions = new Dictionary<string, Point>(StringComparer.Ordinal);
        var byDepth = sub.Nodes.GroupBy(n => n.Depth).OrderBy(g => g.Key).ToList();

        int colIdx = 0;
        foreach (var grp in byDepth)
        {
            int rowIdx = 0;
            foreach (var node in grp)
            {
                double x = 40 + colIdx * 240;
                double y = 40 + rowIdx * 70;
                positions[node.StableKey] = new Point(x + 90, y + 20);

                var border = new Border
                {
                    Width = 180,
                    Height = 40,
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1.5),
                    BorderBrush = node.IsUnknownTarget ? Brushes.OrangeRed : Brushes.CornflowerBlue,
                    Background = new SolidColorBrush(Color.FromRgb(31, 41, 55)),
                    Child = new TextBlock
                    {
                        Text = node.DisplayName,
                        Foreground = Brushes.White,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(6, 0, 6, 0)
                    }
                };
                Canvas.SetLeft(border, x);
                Canvas.SetTop(border, y);
                GraphCanvas.Children.Add(border);
                rowIdx++;
            }
            colIdx++;
        }

        foreach (var edge in sub.Edges)
        {
            var dstKey = edge.IsIndirectUnknown || string.IsNullOrEmpty(edge.DstStableKey) ? $"unknown::{edge.Id}" : edge.DstStableKey;
            if (positions.TryGetValue(edge.SrcStableKey, out var p1) && positions.TryGetValue(dstKey, out var p2))
            {
                var line = new Line
                {
                    X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                    Stroke = edge.IsIndirectUnknown ? Brushes.Orange : Brushes.LightSlateGray,
                    StrokeThickness = 1.5
                };
                GraphCanvas.Children.Insert(0, line);
            }
        }

        GraphMetaText.Text = $"节点: {sub.Nodes.Count} | 边: {sub.Edges.Count} | 深度: {_currentDepth}" +
                             (sub.HasCycles ? " | 检测到循环调用（已去重）" : "") +
                             (sub.TruncatedAtViewportLimit ? " | 已按首屏 100 节点上限截断" : "");
    }

    private void OnExpandClick(object sender, RoutedEventArgs e) => Expand();
    private void OnCollapseClick(object sender, RoutedEventArgs e) => Collapse();
    private void OnZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CanvasScale is null) return;
        CanvasScale.ScaleX = e.NewValue;
        CanvasScale.ScaleY = e.NewValue;
    }
}
