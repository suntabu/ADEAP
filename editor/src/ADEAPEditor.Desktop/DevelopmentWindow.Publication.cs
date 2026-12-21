using System;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AdeapEditor.Desktop;

public partial class DevelopmentWindow
{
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
        Ask("publish", id, string.Format(T("AskPublish"), Text(item, "candidate"), Text(item, "digest")[7..19]));
    }

    private void OnSwitch(object? sender, RoutedEventArgs args)
    {
        if (Published.SelectedItem is string name && name != _current)
            Ask("switch", name, string.Format(T("AskSwitch"), _current, name));
    }

    private void OnRollback(object? sender, RoutedEventArgs args)
    {
        if (_previousDefault is { } previous)
            Ask("rollback", previous, string.Format(T("AskRollback"), _current, previous));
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
        string? highlight = pending.Action == "publish" ? Text(_candidates[Candidates.SelectedIndex], "candidate") : null;
        await Perform("Writing", async () =>
        {
            try
            {
                await _service.InvokeAsync(pending.Action, request);
            }
            catch (InvalidOperationException conflict) when (conflict.Message == "manifest_conflict")
            {
                ManifestChanged = true;
                await Reload(CandidateId, BatchId);
                return T("Error.manifest_conflict");
            }
            ManifestChanged = true;
            await Reload(CandidateId, BatchId, highlight);
            return pending.Action == "publish" ? T("PublishDone") : string.Format(T("DefaultDone"), _current);
        });
    }
}
