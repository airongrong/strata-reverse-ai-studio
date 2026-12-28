using System.Text.Json.Serialization;

namespace StrataWorkbench.Models;

public enum ArtifactKind
{
    Unknown,
    PeNative,
    ClrAssembly,
    ElfNative,
    AndroidApk,
    AndroidDex,
    GhidraJsonl,
    ExternalTextReport
}

public enum CapabilityState
{
    Unknown,
    Supported,
    Unsupported
}

public enum JobStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
    Paused
}

public enum NoteState
{
    Draft,          // 草稿
    PendingReview,  // 待复核
    Confirmed,      // 已确认
    Rejected        // 已驳回
}

public enum ContextTier
{
    Ctx8K = 8192,
    Ctx16K = 16384,
    Ctx32K = 32768
}

public sealed record ArtifactRecord(
    long Id,
    string Sha256,
    ArtifactKind Kind,
    string Arch,
    string RelativePath,
    int Version,
    string ToolVersion,
    DateTimeOffset ImportedAt);

public sealed record FunctionRecord(
    long Id,
    long ArtifactId,
    string StableKey,
    string OriginalName,
    string Signature,
    string SourceRef);

public sealed record FragmentRecord(
    long Id,
    long FunctionId,
    string Kind,
    string Text,
    int StartLine,
    int EndLine,
    string ContentHash);

public sealed record EdgeRecord(
    long Id,
    string SrcStableKey,
    string? DstStableKey,
    string Kind,
    string EvidenceId,
    double Confidence,
    bool IsIndirectUnknown = false);

public sealed record JobRecord(
    long Id,
    string Step,
    string InputHash,
    JobStatus Status,
    string Checkpoint,
    int Attempt,
    string? ErrorCode,
    DateTimeOffset UpdatedAt,
    int Priority = 0,
    string? ModelGroup = null);

public sealed record RunRecord(
    long Id,
    long FunctionId,
    string RequestedModel,
    string ActualModel,
    string PromptVersion,
    string ParamsJson,
    string ContextHash,
    string ResultJson,
    bool Complete,
    bool ModelVerified,
    DateTimeOffset CreatedAt);

public sealed record NoteRecord(
    long Id,
    long FunctionId,
    long? RunId,
    NoteState State,
    string Body,
    int Revision,
    DateTimeOffset CreatedAt);

public sealed record DocRecord(
    long Id,
    string Scope,
    string Hash,
    string Title,
    string Body);

public sealed record ChunkRecord(
    long Id,
    long DocId,
    string Locator,
    string Text);

public sealed record MetricRecord(
    long RunId,
    bool? Cold,
    double? TtftMs,
    double TotalMs,
    int? OutputTokens,
    double? TokensPerSec,
    double? CharsPerSec,
    double? GpuPeakMiB,
    double? RamPeakMiB);

public sealed class WorkbenchSettings
{
    public string StrataBaseUrl { get; set; } = "http://127.0.0.1:13196/v1/";
    public string PrimaryModelId { get; set; } = "Qwen4-35B-A3B-GSQ-RCO-Q4_K_S-ABLITERATED";
    public string ReviewerModelId { get; set; } = "NemoChonk-Nano-95B-A7B-GSQ-RCO-IQ3_S";
    public string AssistantModelId { get; set; } = "Muse-Glimmer-1.5-30B-GSQ-RCO-IQ3_XXS";
    public string EmbeddingModelId { get; set; } = string.Empty;
    public ContextTier ContextTier { get; set; } = ContextTier.Ctx8K;
    public double Temperature { get; set; } = 0.2;
    public int OutputReserveTokens { get; set; } = 2048;
    public int FirstTokenTimeoutSeconds { get; set; } = 180;
    public int MaxInferenceConcurrency { get; set; } = 1;
    public int MaxParserConcurrency { get; set; } = 1;
    public int MaxIndexThreads { get; set; } = 2;
    public double VramPauseThresholdGiB { get; set; } = 1.5;
    public double VramResumeThresholdGiB { get; set; } = 2.5;
    public double RamPauseThresholdGiB { get; set; } = 5.0;
    public double RamResumeThresholdGiB { get; set; } = 7.0;
    public int GuardPauseDurationSeconds { get; set; } = 10;
    public int GuardResumeDurationSeconds { get; set; } = 15;
    public bool DarkTheme { get; set; } = true;
    public double EditorFontSize { get; set; } = 13.0;
    public bool HideAbsolutePathsInExport { get; set; } = true;

    // External read-only tool paths (user-configurable, never bundled)
    public string IlSpyCmdPath { get; set; } = "ilspycmd";
    public string JadxPath { get; set; } = string.Empty;
    public string ApktoolPath { get; set; } = string.Empty;
    public string GhidraHeadlessPath { get; set; } = string.Empty;
    public string JavaPath { get; set; } = string.Empty;
    public string StrataInstallDir { get; set; } = @"D:\Strata";
    public string StrataDataDir { get; set; } = @"G:\Documents\Strata";

    public static WorkbenchSettings CreateDefaults() => new();
}

public sealed class CapabilityMatrix
{
    public CapabilityState Models { get; set; } = CapabilityState.Unknown;
    public CapabilityState Chat { get; set; } = CapabilityState.Unknown;
    public CapabilityState Stream { get; set; } = CapabilityState.Unknown;
    public CapabilityState Usage { get; set; } = CapabilityState.Unknown;
    public CapabilityState Vision { get; set; } = CapabilityState.Unknown;
    public CapabilityState Embeddings { get; set; } = CapabilityState.Unknown;
    public CapabilityState ModelSwitch { get; set; } = CapabilityState.Unknown;
    public CapabilityState Unload { get; set; } = CapabilityState.Unknown;
    public CapabilityState Context { get; set; } = CapabilityState.Unknown;
    public CapabilityState Draft { get; set; } = CapabilityState.Unknown;

    public bool InferenceReady => Chat == CapabilityState.Supported;
    public string? DiagnosticSummary { get; set; }
    public DateTimeOffset ProbedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AnalysisClaim
{
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("basis")] public string Basis { get; set; } = "inferred";
    [JsonPropertyName("evidence")] public List<string> Evidence { get; set; } = new();
    [JsonPropertyName("confidence")] public string Confidence { get; set; } = "medium";
}

public sealed class AnalysisResultPayload
{
    [JsonPropertyName("summary")] public string Summary { get; set; } = string.Empty;
    [JsonPropertyName("parameters")] public List<string> Parameters { get; set; } = new();
    [JsonPropertyName("returns")] public string Returns { get; set; } = string.Empty;
    [JsonPropertyName("effects")] public List<string> Effects { get; set; } = new();
    [JsonPropertyName("flow")] public List<string> Flow { get; set; } = new();
    [JsonPropertyName("calls")] public List<string> Calls { get; set; } = new();
    [JsonPropertyName("types")] public List<string> Types { get; set; } = new();
    [JsonPropertyName("rewrite")] public string Rewrite { get; set; } = string.Empty;
    [JsonPropertyName("names")] public List<string> Names { get; set; } = new();
    [JsonPropertyName("comments")] public List<string> Comments { get; set; } = new();
    [JsonPropertyName("claims")] public List<AnalysisClaim> Claims { get; set; } = new();
    [JsonPropertyName("unknowns")] public List<string> Unknowns { get; set; } = new();
}
