using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Input;
using StrataWorkbench.AI;
using StrataWorkbench.Core;
using StrataWorkbench.Export;
using StrataWorkbench.Host;
using StrataWorkbench.Import;
using StrataWorkbench.Models;
using StrataWorkbench.Runtime;
using StrataWorkbench.Search;
using StrataWorkbench.Strata;

namespace StrataWorkbench.App.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Func<object?, Task>? _asyncExec;
    private readonly Action<object?>? _syncExec;
    private readonly Predicate<object?>? _canExec;

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _syncExec = execute;
        _canExec = canExecute;
    }

    public RelayCommand(Func<object?, Task> executeAsync, Predicate<object?>? canExecute = null)
    {
        _asyncExec = executeAsync;
        _canExec = canExecute;
    }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => _canExec?.Invoke(parameter) ?? true;
    public async void Execute(object? parameter)
    {
        if (_syncExec is not null) _syncExec(parameter);
        else if (_asyncExec is not null) await _asyncExec(parameter);
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private ProjectStore? _store;
    private SearchIndex? _searchIndex;
    private StrataClient? _strataClient;
    private CancellationTokenSource? _activeTaskCts;
    private readonly SecretStore _secretStore = new();
    private readonly MetricsSampler _metricsSampler = new();
    private readonly ResourceGuard _resourceGuard;
    private readonly ModelRouter _router = new();

    public WorkbenchSettings Settings { get; set; } = WorkbenchSettings.CreateDefaults();
    public CapabilityMatrix Capabilities { get; private set; } = new();

    public ObservableCollection<ArtifactRecord> Artifacts { get; } = new();
    public ObservableCollection<FunctionRecord> Functions { get; } = new();
    public ObservableCollection<SearchHit> SearchHits { get; } = new();
    public ObservableCollection<NoteRecord> Notes { get; } = new();
    public ObservableCollection<ReviewDivergence> Divergences { get; } = new();

    private FunctionRecord? _selectedFunction;
    public FunctionRecord? SelectedFunction
    {
        get => _selectedFunction;
        set { _selectedFunction = value; OnPropertyChanged(); LoadSelectedFunctionDetails(); }
    }

    private string _connectionStatus = "未连接（请先在设置中探测本机 Strata 接口）";
    public string ConnectionStatus { get => _connectionStatus; set { _connectionStatus = value; OnPropertyChanged(); } }

    private string _currentTaskStatus = "空闲";
    public string CurrentTaskStatus { get => _currentTaskStatus; set { _currentTaskStatus = value; OnPropertyChanged(); } }

    private string _vramStatus = "未知";
    public string VramStatus { get => _vramStatus; set { _vramStatus = value; OnPropertyChanged(); } }

    private string _ramStatus = "未知";
    public string RamStatus { get => _ramStatus; set { _ramStatus = value; OnPropertyChanged(); } }

    private string _speedStatus = "TTFT: 未知 | 速度: 未知";
    public string SpeedStatus { get => _speedStatus; set { _speedStatus = value; OnPropertyChanged(); } }

    private string _originalCodeText = string.Empty;
    public string OriginalCodeText { get => _originalCodeText; set { _originalCodeText = value; OnPropertyChanged(); } }

    private string _refactoredCodeText = string.Empty;
    public string RefactoredCodeText { get => _refactoredCodeText; set { _refactoredCodeText = value; OnPropertyChanged(); } }

    private string _aiOutputText = string.Empty;
    public string AiOutputText { get => _aiOutputText; set { _aiOutputText = value; OnPropertyChanged(); } }

    private string _searchQuery = string.Empty;
    public string SearchQuery { get => _searchQuery; set { _searchQuery = value; OnPropertyChanged(); } }

    private double _editorFontSize = 13.0;
    public double EditorFontSize { get => _editorFontSize; set { _editorFontSize = Math.Clamp(value, 10, 24); OnPropertyChanged(); } }

    public string ActiveProjectPath => _store?.ProjectDirectory ?? "尚未打开项目";
    public ProjectStore? CurrentStore => _store;

    public MainViewModel()
    {
        _resourceGuard = new ResourceGuard(Settings);
    }

    public void OpenProject(string projectDirectory)
    {
        _store?.Dispose();
        _store = ProjectStore.Open(projectDirectory);
        _searchIndex = new SearchIndex(_store);
        RefreshProjectLists();
        OnPropertyChanged(nameof(ActiveProjectPath));
        CurrentTaskStatus = $"已打开隔离项目：{_store.ProjectId}";
    }

    public void RefreshProjectLists()
    {
        if (_store is null) return;
        Artifacts.Clear();
        foreach (var a in _store.ListArtifacts()) Artifacts.Add(a);
        Functions.Clear();
        foreach (var f in _store.ListFunctions(limit: 500)) Functions.Add(f);
        Notes.Clear();
        foreach (var n in _store.GetNotes()) Notes.Add(n);
    }

    public async Task ImportFileAsync(string filePath)
    {
        if (_store is null || _searchIndex is null)
        {
            OpenProject(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "StrataWorkbenchProjects", "DefaultProject"));
        }

        CurrentTaskStatus = $"正在只读识别与解析：{Path.GetFileName(filePath)}";
        var cls = await new ArtifactClassifier().IdentifyAsync(filePath);
        var art = await _store!.UpsertArtifactAsync(cls.Sha256, cls.Kind, cls.Architecture, Path.GetFileName(filePath));

        if (cls.Kind == ArtifactKind.GhidraJsonl)
        {
            foreach (var gf in new ExportReader().ReadJsonl(filePath))
            {
                var fn = await _store.UpsertFunctionAsync(art.Id, $"rva:{gf.Module}:{gf.Rva}", gf.Name, gf.Signature, filePath);
                var text = string.Join("\n", gf.Lines.Select(l => l.Text));
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
                await _store.AddFragmentAsync(fn.Id, "pseudocode", text, 1, Math.Max(1, gf.Lines.Count), hash);
                await _searchIndex!.Upsert("function", fn.Id, art.Version, fn.OriginalName, fn.Signature + "\n" + text);
                foreach (var callee in gf.Calls)
                    await _store.AddEdgeAsync(fn.StableKey, $"rva:{gf.Module}:{callee}", "call", $"jsonl:{gf.Rva}", 0.95);
            }
        }
        else if (cls.Kind == ArtifactKind.ClrAssembly)
        {
            var clr = new ClrReader().ReadMetadata(filePath);
            foreach (var m in clr.Methods)
            {
                var fn = await _store.UpsertFunctionAsync(art.Id, m.StableKey, m.MethodName, m.Signature, clr.AssemblyName);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.IlPreview))).ToLowerInvariant();
                await _store.AddFragmentAsync(fn.Id, "il", m.IlPreview, 1, m.IlPreview.Split('\n').Length, hash);
                await _searchIndex!.Upsert("function", fn.Id, art.Version, fn.OriginalName, fn.Signature + "\n" + m.IlPreview);
            }
        }
        else if (cls.Kind is ArtifactKind.PeNative or ArtifactKind.ElfNative)
        {
            var nr = new NativeReader();
            var sum = cls.Kind == ArtifactKind.PeNative ? nr.ReadPe(filePath) : nr.ReadElf(filePath);
            foreach (var sym in sum.ExportedSymbols)
            {
                var fn = await _store.UpsertFunctionAsync(art.Id, $"{sum.Format.ToLowerInvariant()}:{sym.AddressKey}:{sym.Name}", sym.Name, $"{sym.Kind} {sym.Name} @ {sym.AddressKey}");
                await _searchIndex!.Upsert("function", fn.Id, art.Version, fn.OriginalName, fn.Signature);
            }
        }

        RefreshProjectLists();
        CurrentTaskStatus = $"导入完成：{art.RelativePath} ({cls.Kind}, {cls.Architecture})";
    }

    public void ExecuteSearch()
    {
        SearchHits.Clear();
        if (_searchIndex is null || string.IsNullOrWhiteSpace(SearchQuery)) return;
        foreach (var hit in _searchIndex.Search(SearchQuery)) SearchHits.Add(hit);
    }

    public async Task SampleResourcesAsync()
    {
        var s = await _metricsSampler.SampleAsync();
        VramStatus = s.VramDisplay;
        RamStatus = s.RamDisplay;
        _resourceGuard.Evaluate(s);
        if (_resourceGuard.IsBackgroundPaused && _resourceGuard.PauseReason is not null)
        {
            CurrentTaskStatus = _resourceGuard.PauseReason;
        }
    }

    public async Task<CapabilityMatrix> ProbeStrataAsync()
    {
        _strataClient?.Dispose();
        _strataClient = new StrataClient(Settings.StrataBaseUrl, _secretStore);
        Capabilities = await new CapabilityProber(_strataClient).ProbeAsync(Settings.PrimaryModelId, Settings.ReviewerModelId, Settings.EmbeddingModelId);
        ConnectionStatus = Capabilities.InferenceReady ? $"推理可用 · {Settings.StrataBaseUrl}" : $"未就绪 · {Capabilities.DiagnosticSummary}";
        return Capabilities;
    }

    public async Task RunPrimaryAnalysisAsync()
    {
        if (_store is null || SelectedFunction is null) return;
        _strataClient ??= new StrataClient(Settings.StrataBaseUrl, _secretStore);
        _activeTaskCts?.Cancel();
        _activeTaskCts = new CancellationTokenSource();
        CurrentTaskStatus = $"正在调用 {Settings.PrimaryModelId} 初析 {SelectedFunction.OriginalName}...";
        AiOutputText = "";

        var svc = new AnalysisService(_store, _strataClient);
        var outcome = await svc.Explain(SelectedFunction.Id, Settings.PrimaryModelId, Settings, onDelta: d => AiOutputText += d, ct: _activeTaskCts.Token);
        if (outcome.Parsed is not null)
        {
            RefactoredCodeText = outcome.Parsed.Rewrite;
            await _store.SaveNoteAsync(SelectedFunction.Id, outcome.RunId, NoteState.Draft, outcome.Parsed.Summary);
            RefreshProjectLists();
        }
        if (outcome.Metric is not null)
        {
            var spd = outcome.Metric.TokensPerSec.HasValue ? $"{outcome.Metric.TokensPerSec.Value:F1} tok/s" : (outcome.Metric.CharsPerSec.HasValue ? $"{outcome.Metric.CharsPerSec.Value:F1} 字符/s" : "未知");
            SpeedStatus = $"TTFT: {(outcome.Metric.TtftMs?.ToString("F0") ?? "未知")} ms | 速度: {spd}";
        }
        CurrentTaskStatus = outcome.Success ? "初析完成（草稿状态，等待人工确认）" : (outcome.ErrorMessage ?? "分析未完成");
    }

    public async Task RunIndependentReviewAsync()
    {
        if (_store is null || SelectedFunction is null) return;
        _strataClient ??= new StrataClient(Settings.StrataBaseUrl, _secretStore);
        var reviewSvc = new ReviewService(new AnalysisService(_store, _strataClient), _router);
        CurrentTaskStatus = "正在执行双模型独立复核...";
        var report = await reviewSvc.CompareAsync(SelectedFunction.Id, Settings, Capabilities);
        Divergences.Clear();
        foreach (var d in report.Divergences) Divergences.Add(d);
        CurrentTaskStatus = report.AutoReviewBlocked ? (report.BlockReason ?? "自动复核已暂停") : $"复核完成，发现 {report.Divergences.Count} 处分歧。";
    }

    public async Task RecordDecisionAsync(NoteState state, string body)
    {
        if (_store is null || SelectedFunction is null) return;
        await _store.SaveNoteAsync(SelectedFunction.Id, null, state, body);
        RefreshProjectLists();
    }

    public void CancelActiveTask()
    {
        _activeTaskCts?.Cancel();
        CurrentTaskStatus = "已请求取消当前推理任务。";
    }

    private void LoadSelectedFunctionDetails()
    {
        if (_store is null || SelectedFunction is null) return;
        var frags = _store.GetFragments(SelectedFunction.Id);
        var sb = new StringBuilder();
        foreach (var f in frags)
        {
            var lines = f.Text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
                sb.AppendLine($"F{f.Id}:L{f.StartLine + i} | {lines[i]}");
        }
        OriginalCodeText = sb.ToString();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        _activeTaskCts?.Cancel();
        _activeTaskCts?.Dispose();
        _strataClient?.Dispose();
        _store?.Dispose();
    }
}