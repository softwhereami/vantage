using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private bool _bindingModels;
    private int _loadingRevision = -1;

    public CodexModel? PromptModel
    {
        get => _promptModel;
        set
        {
            if (_bindingModels || value is null || value == _promptModel || !AvailableModels.Contains(value)) return;
            BindModel(value, null);
            SaveModel();
        }
    }

    public IReadOnlyList<string> AvailableEfforts => PromptModel?.Efforts ?? [];

    public string? PromptEffort
    {
        get => _promptEffort;
        set
        {
            if (_bindingModels || value == _promptEffort || value is null || !AvailableEfforts.Contains(value)) return;
            Set(ref _promptEffort, value);
            SaveModel();
        }
    }

    private void SaveModel()
    {
        if (SelectedSession is not { IsSubagent: false } chat) return;
        UpdateResume(chat.Id, ResumeFor(chat.Id) with
        {
            ModelId = PromptModel?.Id, Effort = PromptEffort, ModelChosenAt = DateTimeOffset.UtcNow
        });
    }

    private void RestoreRecordedModel(string id, ActivityEvent? settings)
    {
        if (settings is null || SelectedSession is not { IsSubagent: false } current || current.Id != id) return;
        var state = ResumeFor(id);
        if (state.ModelId is not null) return;
        var lines = settings.Detail.Split('\n');
        if (lines.Length != 2 || !lines[0].StartsWith("Model: ", StringComparison.Ordinal)
            || !lines[1].StartsWith("Reasoning: ", StringComparison.Ordinal)) return;
        var model = lines[0]["Model: ".Length..].Trim();
        var effort = lines[1]["Reasoning: ".Length..].Trim();
        if (model is "" or "Unavailable") return;
        UpdateResume(id, state with { ModelId = model, Effort = effort is "" or "Unavailable" ? null : effort,
            ModelChosenAt = settings.Timestamp });
        RestoreModel();
    }

    public bool LastUsedModel { get; set; }

    private void InheritModel(string id)
    {
        if (!LastUsedModel) return;
        var latest = _resume.Values.Where(x => x.ModelId is not null && x.ModelChosenAt != default)
            .MaxBy(x => x.ModelChosenAt);
        if (latest is not null)
            UpdateResume(id, ResumeFor(id) with { ModelId = latest.ModelId, Effort = latest.Effort });
    }

    private void BindModel(CodexModel? model, string? effort)
    {
        _bindingModels = true;
        try
        {
            _promptModel = model;
            _promptEffort = effort is not null && model?.Efforts.Contains(effort) == true ? effort : null;
            Changed(nameof(PromptModel));
            Changed(nameof(AvailableEfforts));
            Changed(nameof(PromptEffort));
        }
        finally { _bindingModels = false; }
    }

    private void RestoreModel()
    {
        var state = ResumeFor(SelectedSession?.Id ?? "");
        var match = AvailableModels.FirstOrDefault(x => x.Id == state.ModelId);
        BindModel(match ?? AvailableModels.FirstOrDefault(), match is null ? null : state.Effort);
        if (AvailableModels.Count > 0 && state.ModelId is { Length: > 0 } && match is null)
            ReportStatus("Saved model unavailable. Using session default until you choose another model.");
    }

    private void ApplyModels(IReadOnlyList<CodexModel> models)
    {
        _bindingModels = true;
        try
        {
            AvailableModels.Clear();
            if (models.Count > 0) AvailableModels.Add(new CodexModel("", "Session default", []));
            foreach (var model in models) AvailableModels.Add(model);
        }
        finally { _bindingModels = false; }
        RestoreModel();
    }

    private void AccountChanged()
    {
        _accountRevision++;
        _sessionCatalogs.Clear();
        Changed(nameof(AccountRevision));
        AccountUsage = null;
        AccountLimits = "Waiting for account limits.";
        Changed(nameof(AccountUsage));
        ApplyModels([]);
        _ = LoadModelsAsync();
        _ = RefreshAccountLimitsAsync();
    }

    public async Task LoadModelsAsync()
    {
        var revision = _accountRevision;
        if (_loadingRevision == revision || _lifetime.IsCancellationRequested) return;
        _loadingRevision = revision;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var current = SelectedControl?.AccountRevision == revision ? _control : null;
            await using var temporary = current is null ? await CodexAppServerConnection.StartAsync(timeout.Token) : null;
            var models = await (current ?? temporary!).ListModelsAsync(timeout.Token);
            if (revision == _accountRevision && !_lifetime.IsCancellationRequested) ApplyModels(models);
        }
        catch (Exception ex)
        {
            if (revision == _accountRevision && !_lifetime.IsCancellationRequested)
                ReportStatus($"Models unavailable: {CodexTurnFailure.Sanitize(ex.Message)}");
        }
        finally { if (_loadingRevision == revision) _loadingRevision = -1; }
    }
}
