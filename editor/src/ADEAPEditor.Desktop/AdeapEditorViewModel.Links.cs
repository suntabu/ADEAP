using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdeapEditor.Core;

namespace AdeapEditor.Desktop;

public sealed partial class AdeapEditorViewModel
{
    private static readonly StringComparer ReferencePathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private IReadOnlyList<EditorReferenceLink> _sourceReferenceLinks = [];

    public IReadOnlyList<EditorReferenceLink> SourceReferenceLinks => _sourceReferenceLinks;
    public IReadOnlyList<EditorReferenceLink> EffectiveReferenceLinks => _preview?.Links ?? [];
    public IReadOnlyList<EditorReferenceLink> ReferenceLinks => _activeTab switch
    {
        0 or 3 => SourceReferenceLinks,
        1 => EffectiveReferenceLinks,
        _ => [],
    };
    public bool HasReferenceLinks => ReferenceLinks.Count > 0;

    private void NotifyReferenceLinks()
    {
        OnPropertyChanged(nameof(SourceReferenceLinks));
        OnPropertyChanged(nameof(EffectiveReferenceLinks));
        OnPropertyChanged(nameof(ReferenceLinks));
        OnPropertyChanged(nameof(HasReferenceLinks));
    }

    private static IReadOnlyList<EditorReferenceLink> BuildLinks(string source, string filePath, AdeapAgentPackage? package,
        CancellationToken token, string sourcePointer = "")
    {
        if (filePath.Length == 0) return [];
        return AdeapEditorLinks.Build(source, filePath, package?.References ?? [], token, sourcePointer)
            .Select(link =>
            {
                string title = link.TargetPointer is { } pointer ? pointer : link.TargetPath is { } path && package is not null
                    ? Path.GetRelativePath(package.RootPath, path).Replace(Path.DirectorySeparatorChar, '/') : link.Uri;
                bool canFollow = link.TargetPath is { } target && (ReferencePathComparer.Equals(target, filePath) ||
                    package?.Documents.Any(document => ReferencePathComparer.Equals(document.Snapshot.FilePath, target)) == true);
                return new EditorReferenceLink(link, title, canFollow);
            }).ToArray();
    }

    internal async Task<bool> FollowReferenceAsync(EditorReferenceLink link)
    {
        if (_disposed || IsBusy || _movingInHistory || !ReferenceLinks.Contains(link) ||
            !link.CanFollow || link.Link.TargetPath is not { } target) return false;

        bool effective = _activeTab == 1 && ReferencePathComparer.Equals(_preview?.ConfigurationFilePath, target);
        bool changeFile = !effective && !ReferencePathComparer.Equals(target, DocumentPath);
        if (HasStructuredChanges || (changeFile && !CanOpen))
        {
            SetNotice(Notice.Failed, failureKey: MessagePrefix + "ReferenceDirtyBlocked");
            return false;
        }

        EditorVisit? previous = CurrentVisit();
        if (_activeTab is 0 or 1 && previous is { Anchor: null })
            previous = previous with { Anchor = link.Pointer };
        if (changeFile)
        {
            if (PackageFiles.FirstOrDefault(file => ReferencePathComparer.Equals(file.Document.Snapshot.FilePath, target)) is not { } file)
            {
                SetNotice(Notice.Failed, failureKey: MessagePrefix + "ReferenceUnavailable");
                return false;
            }
            SelectPackageFile(file);
        }
        if (!effective && _activeTab == 1) RequestTab(0);

        if (link.Link.TargetPointer is { } pointer && !await RevealReferenceAsync(pointer))
        {
            SetNotice(Notice.Failed, failureKey: MessagePrefix + "ReferenceJumpError");
            return false;
        }
        _activeAnchor = link.Link.TargetPointer;
        SetNotice(Notice.None);
        StoreVisit(previous);
        return true;
    }

    private async Task<bool> RevealReferenceAsync(string pointer)
    {
        int tab = _activeTab;
        string path = DocumentPath;
        string text = tab == 1 ? EffectiveConfigurationText : Source;
        CancellationToken token = _lifetime.Token;
        try
        {
            var span = await Task.Run(() => AdeapEditorLinks.FindTarget(text, pointer, token), token);
            if (span is not { } location || _disposed || tab != _activeTab || path != DocumentPath ||
                text != (tab == 1 ? EffectiveConfigurationText : Source)) return false;

            if (tab == 3 && text[location.Offset] == '"')
            {
                await OutlineTask;
                if (_disposed || path != DocumentPath || Source != text || _activeTab != 3 || !CanSelectModule) return false;
                var module = SourceSections.FirstOrDefault(item => item.Pointer == pointer);
                if (module is null)
                {
                    var section = new ProtocolSection(pointer, "ReferenceModuleName", ProtocolSectionCategory.Capability,
                        location.Offset, location.Length, location.EndOffset, 0);
                    module = new EditorOutlineItem(section, _localize);
                    SourceSections = [..SourceSections, module];
                }
                SelectedStructuredSection = module;
                await StructuredTask;
            }
            else
            {
                if (tab == 3) RequestTab(0);
                ReferenceJumpRequested?.Invoke(location.Offset, location.Length);
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }
}

public sealed class EditorReferenceLink
{
    internal EditorReferenceLink(AdeapEditorLink link, string title, bool canFollow)
    {
        Link = link;
        Title = title.Length > 0 ? title : link.Uri;
        CanFollow = canFollow;
    }

    internal AdeapEditorLink Link { get; }
    public string Title { get; }
    public string Pointer => Link.Pointer;
    public int Offset => Link.Offset;
    public int Length => Link.Length;
    public bool CanFollow { get; }
}
