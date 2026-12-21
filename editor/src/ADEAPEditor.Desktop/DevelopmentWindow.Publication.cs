using System;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AdeapEditor.Desktop;

public partial class DevelopmentWindow
{
    internal sealed record BaselineChoice(string Id, string Digest, string DefaultId);
    internal BaselineChoice? RestoreChoice { get; init; }
    internal BaselineChoice? CurrentChoice => Baseline.SelectedItem is string id && _published.TryGetValue(id, out var digest)
        ? new(id, digest, _current) : null;

    private int ResultCandidate()
    {
        if (!Selected(Batches, _batches)) return -1;
        var batch = _batches[Batches.SelectedIndex];
        if (!batch.TryGetProperty("candidateId", out var id)) return -1;
        string hash = Text(batch.GetProperty("results").GetProperty("candidate"), "snapshot");
        return Array.FindIndex(_candidates, c => Text(c, "id") == id.GetString() && Text(c, "digest") == hash);
    }

    private void OnUseResult(object? sender, RoutedEventArgs args)
    {
        int index = ResultCandidate();
        if (index < 0) return;
        var item = _candidates[index];
        string label = Text(item, "candidate");
        string digest = Text(item, "digest");
        if (_published.TryGetValue(label, out var pinned) && pinned == digest)
        {
            ShowHistory(false);
            Baseline.SelectedItem = label;
            Status.Text = T("BaseReady");
        }
        else Ask("publish-base", Text(item, "id"), string.Format(T("AskPublishBase"), Display(label), digest[7..19]));
    }

    private string? CandidateId => Selected(Candidates, _candidates) ? Text(_candidates[Candidates.SelectedIndex], "id") : null;
    private string? BatchId => Selected(Batches, _batches) ? Text(_batches[Batches.SelectedIndex], "id") : null;

    private void ClearPending()
    {
        _pending = null;
        Confirmation.IsVisible = false;
    }

    private void OnCancelAction(object? sender, RoutedEventArgs args) => ClearPending();

    private void OnPublished(object? sender, SelectionChangedEventArgs args)
    {
        if (_loading || _root.Length == 0) return;
        ClearPending();
        UpdateActions();
    }

    private void Ask(string action, string target, string message)
    {
        _pending = (action, target);
        Question.Text = message;
        Confirmation.IsVisible = true;
    }

    private void OnPublish(object? sender, RoutedEventArgs args)
    {
        if (CandidateId is not { } id) return;
        var item = _candidates[Candidates.SelectedIndex];
        Ask("publish", id, string.Format(T("AskPublish"), Display(Text(item, "candidate")), Text(item, "digest")[7..19]));
    }

    private void OnSwitch(object? sender, RoutedEventArgs args)
    {
        if (Published.SelectedItem is string name && name != _current)
            Ask("switch", name, string.Format(T("AskSwitch"), Display(_current), Display(name)));
    }

    private void OnRollback(object? sender, RoutedEventArgs args)
    {
        if (_previousDefault is { } previous)
            Ask("rollback", previous, string.Format(T("AskRollback"), Display(_current), Display(previous)));
    }

    private async void OnRefresh(object? sender, RoutedEventArgs args)
    {
        await Perform("Loading", async () =>
        {
            string old = _revision;
            await Reload(CandidateId, BatchId);
            ManifestChanged |= old != _revision;
            return T("Ready");
        });
    }

    private async void OnConfirm(object? sender, RoutedEventArgs args)
    {
        if (_pending is not { } pending || _loading) return;
        string request = JsonSerializer.Serialize(new { revision = _revision, target = pending.Target });
        bool useBase = pending.Action == "publish-base";
        string action = useBase ? "publish" : pending.Action;
        string? highlight = action == "publish"
            ? Text(Array.Find(_candidates, c => Text(c, "id") == pending.Target), "candidate") : null;
        await Perform("Writing", async () =>
        {
            try
            {
                await _service.InvokeAsync(action, request);
            }
            catch (InvalidOperationException conflict) when (conflict.Message == "manifest_conflict")
            {
                ManifestChanged = true;
                await Reload(CandidateId, BatchId);
                return T("Error.manifest_conflict");
            }
            ManifestChanged = true;
            await Reload(CandidateId, BatchId, highlight);
            if (useBase)
            {
                ShowHistory(false);
                Baseline.SelectedItem = highlight;
                Saved.IsExpanded = false;
                Candidates.SelectedIndex = -1;
                return T("BaseReady");
            }
            if (action == "publish") Defaults.IsExpanded = true;
            else
            {
                Candidates.SelectedIndex = -1;
                Saved.IsExpanded = false;
            }
            return action == "publish" ? T("PublishDone") : string.Format(T("DefaultDone"), Display(_current));
        });
    }
}
