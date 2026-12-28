using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using StrataWorkbench.Host;
using StrataWorkbench.Models;
using StrataWorkbench.Strata;

namespace StrataWorkbench.App.UI;

/// <summary>
/// Module 28: UI/Settings.xaml - Per-model settings, loopback Strata endpoint & credential manager, tool paths, Test & Save.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly WorkbenchSettings _settings;
    private readonly SecretStore _secretStore = new();

    public SettingsWindow(WorkbenchSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        LoadFromSettings();
    }

    private void LoadFromSettings()
    {
        BaseUrlBox.Text = _settings.StrataBaseUrl;
        PrimaryModelBox.Text = _settings.PrimaryModelId;
        ReviewerModelBox.Text = _settings.ReviewerModelId;
        AssistantModelBox.Text = _settings.AssistantModelId;
        VramGuardBox.Text = _settings.VramPauseThresholdGiB.ToString("F1", CultureInfo.InvariantCulture);
        IlSpyBox.Text = _settings.IlSpyCmdPath;
        JadxBox.Text = _settings.JadxPath;
        ApktoolBox.Text = _settings.ApktoolPath;
        GhidraBox.Text = _settings.GhidraHeadlessPath;
        ContextCombo.SelectedIndex = _settings.ContextTier switch
        {
            ContextTier.Ctx16K => 1,
            ContextTier.Ctx32K => 2,
            _ => 0
        };
    }

    public async Task<CapabilityMatrix> Test()
    {
        ApplyInputsToSettings();
        using var client = new StrataClient(_settings.StrataBaseUrl, _secretStore);
        var cap = await new CapabilityProber(client).ProbeAsync(_settings.PrimaryModelId, _settings.ReviewerModelId, _settings.EmbeddingModelId);
        ProbeResultText.Text = $"models={cap.Models}, chat={cap.Chat}, stream={cap.Stream}, usage={cap.Usage}, modelSwitch={cap.ModelSwitch} | {cap.DiagnosticSummary}";
        return cap;
    }

    public void Save()
    {
        ApplyInputsToSettings();
        DialogResult = true;
        Close();
    }

    private void ApplyInputsToSettings()
    {
        _settings.StrataBaseUrl = StrataClient.ValidateAndNormalizeLoopbackBaseUrl(BaseUrlBox.Text);
        if (!string.IsNullOrEmpty(ApiKeyBox.Password))
        {
            _secretStore.Write(_settings.StrataBaseUrl, ApiKeyBox.Password);
        }
        _settings.PrimaryModelId = PrimaryModelBox.Text.Trim();
        _settings.ReviewerModelId = ReviewerModelBox.Text.Trim();
        _settings.AssistantModelId = AssistantModelBox.Text.Trim();
        if (double.TryParse(VramGuardBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var vram))
            _settings.VramPauseThresholdGiB = Math.Clamp(vram, 0.5, 12.0);
        if (ContextCombo.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out var ctx))
            _settings.ContextTier = (ContextTier)ctx;
        _settings.IlSpyCmdPath = IlSpyBox.Text.Trim();
        _settings.JadxPath = JadxBox.Text.Trim();
        _settings.ApktoolPath = ApktoolBox.Text.Trim();
        _settings.GhidraHeadlessPath = GhidraBox.Text.Trim();
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        try { await Test(); }
        catch (Exception ex) { ProbeResultText.Text = $"校验失败：{ex.Message}"; }
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        var def = WorkbenchSettings.CreateDefaults();
        _settings.StrataBaseUrl = def.StrataBaseUrl;
        _settings.PrimaryModelId = def.PrimaryModelId;
        _settings.ReviewerModelId = def.ReviewerModelId;
        _settings.AssistantModelId = def.AssistantModelId;
        _settings.ContextTier = def.ContextTier;
        _settings.VramPauseThresholdGiB = def.VramPauseThresholdGiB;
        LoadFromSettings();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        try { Save(); }
        catch (Exception ex) { ProbeResultText.Text = $"保存失败：{ex.Message}"; }
    }
}
