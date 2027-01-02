using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using CheatL.Assistant;
using CheatL.Assistant.AgentTools;

namespace CheatL.Desktop;

public sealed record AssistantToolStepRow(int Step, string ToolName, string StatusBadge, string Summary);

public partial class AssistantPanel
{
    static readonly Regex ToolCallTagRegex = new(
        @"<tool_call>\s*(\{[\s\S]*?\})\s*</tool_call>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    readonly ObservableCollection<AssistantToolStepRow> toolStepRows = [];
    readonly HashSet<string> sessionApprovedMutationKeys = new(StringComparer.Ordinal);
    TtcToolDispatcher? toolDispatcher;
    Func<string, string, (bool Saved, string Message)>? saveExperienceCallback;
    TtcPendingMutationProposal? activePendingProposal;
    string lastSuccessfulToolSummary = "";
    readonly HashSet<string> reducedToolNotes = new(StringComparer.Ordinal);

    string ToolNote(string name, string payload)
    {
        string summary = AssistantContextBudget.Summarize(payload);
        string note = $"[{name}] {summary}";
        if (summary != payload) reducedToolNotes.Add(note);
        return note;
    }
    bool toolActionBusy;
    bool replyIncomplete;
    string lastProbeBlock = "";

    void RemoveProbe()
    {
        if (lastProbeBlock.Length == 0) return;
        string original = Context.Text;
        int offset = original.IndexOf(lastProbeBlock, StringComparison.Ordinal);
        if (offset >= 0)
            Context.Text = original.Remove(offset, lastProbeBlock.Length).TrimEnd();
        lastProbeBlock = "";
    }

    internal void BindToolControl(
        TtcToolDispatcher dispatcher,
        Func<string, string, (bool Saved, string Message)> saveExperience)
    {
        if (toolDispatcher != null && !ReferenceEquals(toolDispatcher, dispatcher)) ClearPendingToolState();
        toolDispatcher = dispatcher;
        saveExperienceCallback = saveExperience;
        if (ToolStepsList != null)
            ToolStepsList.ItemsSource = toolStepRows;
        UpdateToolCardUi();
    }

    int toolSessionRevision;
    CancellationTokenSource? toolActionCts;

    internal void ClearPendingToolState()
    {
        toolSessionRevision++;
        toolActionBusy = false;
        toolDispatcher?.ResetTurnBudget();
        var oldCts = toolActionCts;
        toolActionCts = null;
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            try { oldCts.Dispose(); } catch (ObjectDisposedException) { }
        }
        activePendingProposal = null;
        lastSuccessfulToolSummary = "";
        toolStepRows.Clear();
        UpdateToolCardUi();
    }

    CancellationToken BeginToolActionCancellation()
    {
        var oldCts = toolActionCts;
        var next = new CancellationTokenSource();
        toolActionCts = next;
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
            try { oldCts.Dispose(); } catch (ObjectDisposedException) { }
        }
        return next.Token;
    }

    async void RunReadOnlyProbe_Click(object sender, RoutedEventArgs e) => await RunReadOnlyProbeAsync();

    async Task RunReadOnlyProbeAsync()
    {
        if (toolActionBusy || cancellation != null) return;
        if (toolDispatcher is null)
        {
            ToolStatus("Tools.Missing");
            return;
        }
        toolActionBusy = true;
        int startRev = toolSessionRevision;
        CancellationToken ct = BeginToolActionCancellation();
        try
        {
            toolDispatcher.ResetTurnBudget();
            activePendingProposal = null;
            lastSuccessfulToolSummary = "";
            toolStepRows.Clear();
            RemoveProbe();
            UpdateToolCardUi();

            var probes = new[]
            {
                new TtcToolCallRequest("probe-1", "ttc_inspect_game_capabilities", "{}"),
                new TtcToolCallRequest("probe-2", "ttc_get_session_overview", "{}"),
                new TtcToolCallRequest("probe-3", "ttc_list_engine_fields", "{}"),
                new TtcToolCallRequest("probe-4", "ttc_list_scan_candidates", "{}"),
                new TtcToolCallRequest("probe-5", "ttc_capture_dr0_writer", "{}"),
                new TtcToolCallRequest("probe-6", "ttc_inspect_save_summary", "{}"),
                new TtcToolCallRequest("probe-7", "ttc_query_experience_store", "{}"),
                new TtcToolCallRequest("probe-8", "ttc_query_decision_index", """{"concept_key":"health"}""")
            };

            var digests = new List<string>();
            int unavailableCount = 0;
            foreach (var req in probes)
            {
                var res = await toolDispatcher.DispatchFromModelAsync(req, ct);
                if (ct.IsCancellationRequested || toolSessionRevision != startRev) return;
                bool payloadHasError = res.Status == TtcToolExecutionStatus.Succeeded
                    && TryExtractReadOnlyToolError(res.PayloadJson, out string errCode);
                string badge = res.Status != TtcToolExecutionStatus.Succeeded
                    ? res.Status.ToString()
                    : payloadHasError ? PanelLanguage.Current["Tools.Unready"] : PanelLanguage.Current["Tools.Success"];
                string shortPayload = res.PayloadJson.Length > 180 ? res.PayloadJson[..180] + "…" : res.PayloadJson;
                toolStepRows.Add(new AssistantToolStepRow(toolStepRows.Count + 1, req.ToolName, badge, shortPayload));
                if (res.Status == TtcToolExecutionStatus.Succeeded && !payloadHasError)
                    digests.Add(ToolNote(req.ToolName, res.PayloadJson));
                else
                    unavailableCount++;
            }
            if (ct.IsCancellationRequested || toolSessionRevision != startRev) return;

            if (digests.Count > 0)
            {
                string summaryHeader = PanelLanguage.Current["Tools.Header"];
                string block = summaryHeader + "\n"
                    + string.Join("\n", digests)
                    + "\n\n" + TtcToolDispatcher.BuildCompactToolProtocolGuide();
                // Remove only the previous generated block, never user notes containing a similar heading.
                string prefix = Context.Text.TrimEnd();
                Context.Text = string.IsNullOrEmpty(prefix) ? block : prefix + "\n\n" + block;
                lastProbeBlock = block;
                lastSuccessfulToolSummary = block;
                RefreshPreview();
            }
            // Manual preflight probe should not exhaust the upcoming AI reply's 8-step read-only tool budget.
            toolDispatcher.ResetTurnBudget();
            ToolStepsExpander.IsExpanded = true;
            UpdateToolCardUi();
            AiStatus.Text = digests.Count > 0
                ? PanelLanguage.Message("Tools.Summary", toolStepRows.Count, digests.Count, unavailableCount)
                : PanelLanguage.Message("Tools.None", toolStepRows.Count);
        }
        catch (OperationCanceledException) when (toolSessionRevision != startRev)
        {
            // Target switched or panel stopped during in-flight probe; ignore stale cancellation.
        }
        catch (Exception ex)
        {
            if (toolSessionRevision == startRev)
                ToolStatus("Tools.Interrupted", ex.Message);
        }
        finally
        {
            if (startRev == toolSessionRevision)
            {
                toolActionBusy = false;
                toolActionCts?.Dispose();
                toolActionCts = null;
            }
        }
    }

    async void ParseToolCalls_Click(object sender, RoutedEventArgs e) => await ParseToolCallsAsync();

    async Task ParseToolCallsAsync()
    {
        if (toolActionBusy || cancellation != null || replyIncomplete || activePendingProposal != null) return;
        if (toolDispatcher is null)
        {
            ToolStatus("Tools.Missing");
            return;
        }

        string raw = Answer.Text ?? "";
        var calls = TryExtractToolCallsFromReply(raw);
        if (calls.Count > 0 && !TtcToolDispatcher.IsConsistentBatch(calls.Select(x=>x.ToolName)))
        {
            ToolStatus("Tools.Failed",calls.Count);
            return;
        }
        if (calls.Count == 0)
        {
            ToolStatus("Tools.NoCalls");
            return;
        }

        toolActionBusy = true;
        int startRev = toolSessionRevision;
        CancellationToken ct = BeginToolActionCancellation();
        try
        {
            int executedReadOnly = 0;
            foreach (var (toolName, argsJson) in calls)
            {
                var res = await toolDispatcher.DispatchFromModelAsync(
                    new TtcToolCallRequest($"ai-{toolStepRows.Count + 1}", toolName, argsJson), ct);
                if (ct.IsCancellationRequested || toolSessionRevision != startRev) return;

                if (res.Status == TtcToolExecutionStatus.RequiresExplicitUserConfirmation && res.PendingProposal is { } prop)
                {
                    string mode = SelectedToolConfirmMode;
                    string approvalKey = BuildSessionApprovalKey(prop.ToolName, prop.TargetSummary);
                    bool autoApprove = mode == AiToolConfirmModes.Auto
                        || (mode == AiToolConfirmModes.SessionSameTarget && sessionApprovedMutationKeys.Contains(approvalKey));
                    if (autoApprove)
                    {
                        var outcome = await ExecuteProposalCoreAsync(prop, startRev, ct, autoApproved: true);
                        if (toolSessionRevision != startRev) return;
                        if (outcome == MutationPayloadOutcome.Blocked)
                        {
                            ToolStepsExpander.IsExpanded = true;
                            UpdateToolCardUi();
                            return;
                        }
                        executedReadOnly++;
                        continue;
                    }
                    activePendingProposal = prop;
                    toolStepRows.Add(new AssistantToolStepRow(
                        toolStepRows.Count + 1, toolName, PanelLanguage.Current["Tools.Waiting"],
                        $"{prop.TargetSummary} · {prop.PlannedChangeSummary}"));
                    ToolStepsExpander.IsExpanded = true;
                    UpdateToolCardUi();
                    ToolStatus("Tools.Approve");
                    return;
                }

                bool payloadHasError = res.Status == TtcToolExecutionStatus.Succeeded
                    && TryExtractReadOnlyToolError(res.PayloadJson, out _);
                string badge = res.Status != TtcToolExecutionStatus.Succeeded
                    ? res.Status.ToString()
                    : payloadHasError ? PanelLanguage.Current["Tools.Unready"] : PanelLanguage.Current["Tools.Success"];
                string shortPayload = res.PayloadJson.Length > 180 ? res.PayloadJson[..180] + "…" : res.PayloadJson;
                toolStepRows.Add(new AssistantToolStepRow(toolStepRows.Count + 1, toolName, badge, shortPayload));
                if (res.Status == TtcToolExecutionStatus.Succeeded && !payloadHasError)
                {
                    executedReadOnly++;
                    lastSuccessfulToolSummary = ToolNote(toolName, res.PayloadJson);
                    Context.Text = Context.Text.TrimEnd() + "\n\n" + lastSuccessfulToolSummary;
                    RefreshPreview();
                }
                if (res.Status == TtcToolExecutionStatus.BudgetExceeded)
                {
                    ToolStepsExpander.IsExpanded = true;
                    UpdateToolCardUi();
                    ToolStatus("Tools.Budget", toolDispatcher.MaxReadOnlySteps);
                    return;
                }
            }

            ToolStepsExpander.IsExpanded = true;
            UpdateToolCardUi();
            if (executedReadOnly > 0)
                ToolStatus("Tools.Complete", executedReadOnly, calls.Count);
            else ToolStatus("Tools.Failed", calls.Count);
        }
        catch (OperationCanceledException) when (toolSessionRevision != startRev)
        {
            // Target switched or panel stopped during in-flight tool call; ignore stale cancellation.
        }
        catch (Exception ex)
        {
            if (toolSessionRevision == startRev)
                ToolStatus("Tools.Error", ex.Message);
        }
        finally
        {
            if (startRev == toolSessionRevision)
            {
                toolActionBusy = false;
                toolActionCts?.Dispose();
                toolActionCts = null;
            }
        }
    }

    internal static bool TryExtractReadOnlyToolError(string? payloadJson, out string errorCode)
    {
        errorCode = "";
        if (string.IsNullOrWhiteSpace(payloadJson)) { errorCode = "empty_reply"; return true; }
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !UniqueKeys(doc.RootElement))
            { errorCode = "invalid_reply"; return true; }
            if (doc.RootElement.TryGetProperty("error", out var errEl)
                && errEl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string? msg = errEl.GetString();
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    errorCode = msg.Trim();
                    return true;
                }
            }
            if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                errorCode = "ok_false";
                return true;
            }
            if (doc.RootElement.TryGetProperty("available", out var availEl) && availEl.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                errorCode = "unavailable";
                return true;
            }
        }
        catch (System.Text.Json.JsonException) { errorCode = "invalid_reply"; return true; }
        return false;
    }

    enum MutationPayloadOutcome { Confirmed, Queued, Blocked }

    static MutationPayloadOutcome ClassifyMutationOutcome(TtcToolCallResult res)
    {
        if (res.Status != TtcToolExecutionStatus.Succeeded)
            return MutationPayloadOutcome.Blocked;
        if (string.IsNullOrWhiteSpace(res.PayloadJson)) return MutationPayloadOutcome.Blocked;
        try
        {
            using var doc = JsonDocument.Parse(res.PayloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !UniqueKeys(root) ||
                root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null &&
                    (error.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(error.GetString())))
                return MutationPayloadOutcome.Blocked;
            bool queued = root.TryGetProperty("queued", out var queue) && queue.ValueKind == JsonValueKind.True;
            bool confirmed = false;
            foreach (string key in new[] { "ok", "added", "restored", "applied", "queued" })
            {
                if (!root.TryGetProperty(key, out var item)) continue;
                if (item.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return MutationPayloadOutcome.Blocked;
                if (key == "queued") continue;
                if (!item.GetBoolean() && !(queued && key == "applied")) return MutationPayloadOutcome.Blocked;
                confirmed |= item.GetBoolean();
            }
            return queued ? MutationPayloadOutcome.Queued :
                confirmed ? MutationPayloadOutcome.Confirmed : MutationPayloadOutcome.Blocked;
        }
        catch (JsonException) { return MutationPayloadOutcome.Blocked; }
    }

    string BuildSessionApprovalKey(string toolName, string targetSummary) =>
        $"{targetToken}|{toolName}|{targetSummary}";

    void ToolConfirmMode_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!ready || loading) return;
        if (SelectedToolConfirmMode == AiToolConfirmModes.Ask)
            sessionApprovedMutationKeys.Clear();
        UpdateAutoConfirmBanner();
    }

    void ResetAutoConfirm_Click(object sender, RoutedEventArgs e)
    {
        sessionApprovedMutationKeys.Clear();
        if (ToolConfirmModeCombo != null)
            ToolConfirmModeCombo.SelectedIndex = 0;
        UpdateAutoConfirmBanner();
    }

    void UpdateAutoConfirmBanner()
    {
        if (AutoConfirmWarningBanner != null)
        {
            bool auto = SelectedToolConfirmMode == AiToolConfirmModes.Auto;
            AutoConfirmWarningBanner.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
            if (auto && AdvancedToolsExpander != null) AdvancedToolsExpander.IsExpanded = true;
        }
    }

    async Task<MutationPayloadOutcome> ExecuteProposalCoreAsync(
        TtcPendingMutationProposal prop,
        int startRev,
        CancellationToken ct,
        bool autoApproved)
    {
        var res = await toolDispatcher!.ExecuteApprovedProposalAsync(prop.ProposalId, explicitUserApproved: true, ct);
        if (toolSessionRevision != startRev) return MutationPayloadOutcome.Blocked;
        activePendingProposal = null;
        string shortPayload = res.PayloadJson.Length > 180 ? res.PayloadJson[..180] + "…" : res.PayloadJson;
        var outcome = ClassifyMutationOutcome(res);
        string badge = outcome switch
        {
            MutationPayloadOutcome.Confirmed => PanelLanguage.Current[autoApproved ? "Tools.AutoConfirmed" : "Tools.Confirmed"],
            MutationPayloadOutcome.Queued => PanelLanguage.Current["Tools.Queued"],
            _ => PanelLanguage.Current["Tools.Blocked"]
        };
        toolStepRows.Add(new AssistantToolStepRow(
            toolStepRows.Count + 1, prop.ToolName, badge, shortPayload));
        if (outcome is MutationPayloadOutcome.Confirmed or MutationPayloadOutcome.Queued)
        {
            sessionApprovedMutationKeys.Add(BuildSessionApprovalKey(prop.ToolName, prop.TargetSummary));
            if (outcome == MutationPayloadOutcome.Confirmed)
            {
                lastSuccessfulToolSummary = $"{prop.ToolName}: {prop.TargetSummary} -> {prop.PlannedChangeSummary}";
                Context.Text = Context.Text.TrimEnd() + "\n\n" + ToolNote(prop.ToolName, res.PayloadJson);
                RefreshPreview();
            }
        }
        UpdateToolCardUi();
        AiStatus.Text = outcome switch
        {
            MutationPayloadOutcome.Confirmed => PanelLanguage.Message(autoApproved ? "Tools.AutoDone" : "Tools.Done", prop.ToolName, prop.RollbackSummary),
            MutationPayloadOutcome.Queued => PanelLanguage.Message("Tools.Pending", prop.ToolName, shortPayload),
            _ => PanelLanguage.Message("Tools.Stopped", shortPayload)
        };
        return outcome;
    }

    async void ApproveMutation_Click(object sender, RoutedEventArgs e) => await ApproveMutationAsync();

    async Task ApproveMutationAsync()
    {
        if (toolActionBusy || toolDispatcher is null || activePendingProposal is not { } prop) return;
        toolActionBusy = true;
        int startRev = toolSessionRevision;
        CancellationToken ct = BeginToolActionCancellation();
        try
        {
            await ExecuteProposalCoreAsync(prop, startRev, ct, autoApproved: false);
        }
        catch (OperationCanceledException) when (toolSessionRevision != startRev) { }
        catch (Exception ex)
        {
            if (toolSessionRevision != startRev) return;
            activePendingProposal = null;
            UpdateToolCardUi();
            ToolStatus("Tools.ConfirmError", ex.Message);
        }
        finally
        {
            if (startRev == toolSessionRevision)
            {
                toolActionBusy = false;
                toolActionCts?.Dispose();
                toolActionCts = null;
            }
        }
    }

    async void RejectMutation_Click(object sender, RoutedEventArgs e) => await RejectMutationAsync();

    async Task RejectMutationAsync()
    {
        if (toolActionBusy || toolDispatcher is null || activePendingProposal is not { } prop) return;
        toolActionBusy = true;
        int startRev = toolSessionRevision;
        CancellationToken ct = BeginToolActionCancellation();
        try
        {
            await toolDispatcher.ExecuteApprovedProposalAsync(prop.ProposalId, explicitUserApproved: false, ct);
            if (toolSessionRevision != startRev) return;
            activePendingProposal = null;
            toolStepRows.Add(new AssistantToolStepRow(
                toolStepRows.Count + 1, prop.ToolName, PanelLanguage.Current["Tools.Rejected"], PanelLanguage.Current["Tools.Unchanged"]));
            UpdateToolCardUi();
            ToolStatus("Tools.Declined", prop.ToolName);
        }
        catch (OperationCanceledException) when (toolSessionRevision != startRev) { }
        catch (Exception ex)
        {
            if (toolSessionRevision != startRev) return;
            activePendingProposal = null;
            UpdateToolCardUi();
            ToolStatus("Tools.DeclineError", ex.Message);
        }
        finally
        {
            if (startRev == toolSessionRevision)
            {
                toolActionBusy = false;
                toolActionCts?.Dispose();
                toolActionCts = null;
            }
        }
    }

    void SaveExperience_Click(object sender, RoutedEventArgs e)
    {
        if (saveExperienceCallback is null)
        {
            ToolStatus("Tools.NoStore");
            return;
        }
        string summary = !string.IsNullOrWhiteSpace(lastSuccessfulToolSummary)
            ? lastSuccessfulToolSummary
            : (Answer.Text ?? "").Trim();
        string question = (Question.Text ?? "").Trim();
        if (summary.Length < 4)
        {
            ToolStatus("Tools.Empty");
            return;
        }
        var (saved, msg) = saveExperienceCallback(question, summary);
        AiStatus.Text = msg;
        if (saved)
        {
            toolStepRows.Add(new AssistantToolStepRow(
                toolStepRows.Count + 1, "experience_store", PanelLanguage.Current["Tools.Saved"], msg));
            UpdateToolCardUi();
        }
    }

    void ToolStatus(string key, params object?[] values) =>
        PanelLanguage.Bind(AiStatus, System.Windows.Controls.TextBlock.TextProperty, key, values);

    void UpdateToolCardUi()
    {
        UpdateAutoConfirmBanner();
        if (ToolStepsExpander != null && toolDispatcher != null)
        {
            ToolStepsExpander.Header = PanelLanguage.Message("Tools.Steps", toolDispatcher.ReadOnlyStepsUsed, toolDispatcher.MaxReadOnlySteps, toolStepRows.Count);
            ToolStepsExpander.Visibility = toolStepRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (MutationConfirmCard != null)
        {
            if (activePendingProposal is { } prop)
            {
                if (AdvancedToolsExpander != null) AdvancedToolsExpander.IsExpanded = true;
                MutationConfirmCard.Visibility = Visibility.Visible;
                ProposalTargetText.Text = PanelLanguage.Message("Tools.Target", prop.TargetSummary);
                ProposalChangeText.Text = PanelLanguage.Message("Tools.Request", prop.ToolName, prop.PlannedChangeSummary);
                ProposalRollbackText.Text = PanelLanguage.Message("Tools.Rollback", prop.RollbackSummary);
            }
            else
            {
                MutationConfirmCard.Visibility = Visibility.Collapsed;
            }
        }
    }

    internal static (string ToolName, string ArgumentsJson)? TryExtractToolCallFromReply(string raw)
    {
        var all = TryExtractToolCallsFromReply(raw);
        return all.Count > 0 ? all[0] : null;
    }

    internal static IReadOnlyList<(string ToolName, string ArgumentsJson)> TryExtractToolCallsFromReply(string raw)
    {
        var list = new List<(string ToolName, string ArgumentsJson)>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        var matches = ToolCallTagRegex.Matches(raw);
        if (raw.Contains("<tool_call", StringComparison.OrdinalIgnoreCase) || raw.Contains("</tool_call", StringComparison.OrdinalIgnoreCase))
        {
            if (matches.Count == 0 || matches.Count > 16 ||
                Regex.Count(raw, "<tool_call", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) != matches.Count ||
                Regex.Count(raw, "</tool_call", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) != matches.Count) return [];
            foreach (Match m in matches)
            {
                if (TryParseToolObject(m.Groups[1].Value) is { } parsed)
                    list.Add(parsed);
                else return [];
            }
            return list;
        }

        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start >= 0 && end > start && TryParseToolObject(raw[start..(end + 1)]) is { } fallback)
            list.Add(fallback);
        return list;
    }

    static bool UniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().All(UniqueKeys);
        if (element.ValueKind != JsonValueKind.Object) return true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(p => seen.Add(p.Name) && UniqueKeys(p.Value));
    }

    static (string ToolName, string ArgumentsJson)? TryParseToolObject(string candidateJson)
    {
        if (string.IsNullOrWhiteSpace(candidateJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(candidateJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !UniqueKeys(root) ||
                root.EnumerateObject().Count(p => p.Name is "name" or "tool" or "tool_name") != 1) return null;
            string? name = null;
            if (root.TryGetProperty("name", out var n1) && n1.ValueKind == JsonValueKind.String) name = n1.GetString();
            else if (root.TryGetProperty("tool", out var n2) && n2.ValueKind == JsonValueKind.String) name = n2.GetString();
            else if (root.TryGetProperty("tool_name", out var n3) && n3.ValueKind == JsonValueKind.String) name = n3.GetString();
            if (string.IsNullOrWhiteSpace(name) || (name != "diagnose_discovery_gap" && !name.StartsWith("ttc_", StringComparison.Ordinal)))
                return null;
            string argsJson = root.TryGetProperty("arguments", out var argsEl)
                ? (argsEl.ValueKind == JsonValueKind.String ? argsEl.GetString() ?? "{}" : argsEl.GetRawText())
                : "{}";
            using var args = JsonDocument.Parse(argsJson);
            if (args.RootElement.ValueKind != JsonValueKind.Object || !UniqueKeys(args.RootElement)) return null;
            return (name, argsJson);
        }
        catch
        {
            return null;
        }
    }
}
