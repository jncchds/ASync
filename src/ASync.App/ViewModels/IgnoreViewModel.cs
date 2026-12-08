using System.Collections.ObjectModel;
using ASync.Contracts;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ASync.App.ViewModels;

/// <summary>An entry of a directory as the ignore tree reads it.</summary>
public sealed record LocalEntry(string Name, bool IsDirectory, bool IsLink = false);

/// <summary>
/// What this device ignores in a folder: a tree of the folder's files and folders, each ticked while it syncs (untick to
/// ignore it, with everything inside), and the patterns themselves (a preset's, typed ones like <c>*.tmp</c>). Entries a pattern
/// other than their own ignores (a wildcard, the folder's excludes for every device, an ignored folder above) are shown unticked and
/// cannot be ticked here. Directories are read when opened. <see cref="Save"/> hands the patterns to the caller (the agent's
/// <c>set-excludes</c>, or the New folder form).
/// </summary>
public sealed partial class IgnoreViewModel : ObservableObject, IOverlay
{
    /// <summary>Entries listed per directory; the rest is counted.</summary>
    public const int MaxEntries = 1000;

    private readonly string[] _folderExcludes;
    private readonly Func<string[], Task<bool>> _apply;
    private readonly Action _close;
    private readonly Func<string, IReadOnlyList<LocalEntry>> _read;
    private ExcludeRules _rules = new([]);

    /// <param name="root">The folder's real path on this device.</param>
    /// <param name="folderExcludes">What every device ignores (the folder's excludes): shown, not changed here.</param>
    /// <param name="deviceExcludes">What this device ignores now.</param>
    /// <param name="apply">Keeps the new patterns; false when that failed (the dialog stays).</param>
    /// <param name="read">Lists a directory (tests); by default the file system.</param>
    /// <param name="unlisted">Why the folder's files cannot be listed here (<see cref="IStorageAccess.UnlistedNote"/>), or null.</param>
    public IgnoreViewModel(string title, string root, IEnumerable<string> folderExcludes, IEnumerable<string> deviceExcludes,
        Func<string[], Task<bool>> apply, Action close, Func<string, IReadOnlyList<LocalEntry>>? read = null, string? unlisted = null)
    {
        Title = title;
        Root = root;
        _folderExcludes = ExcludeRules.Clean(folderExcludes);
        _apply = apply;
        _close = close;
        _read = read ?? ReadDirectory;
        foreach (var p in ExcludeRules.Clean(deviceExcludes)) Patterns.Add(new IgnorePattern(this, p));
        Rebuild();
        if (unlisted is not null) TreeNote = unlisted;
        else
        {
            var top = new IgnoreNode(this, "", "", root, isDirectory: true);
            Load(top);
            if (top.LoadError is { } error) TreeNote = error;
            else foreach (var child in top.Children) Nodes.Add(child);
        }
    }

    public string Title { get; }
    public string Root { get; }

    /// <summary>The folder's top-level entries.</summary>
    public ObservableCollection<IgnoreNode> Nodes { get; } = [];

    /// <summary>This device's patterns, in order.</summary>
    public ObservableCollection<IgnorePattern> Patterns { get; } = [];

    public bool HasPatterns => Patterns.Count > 0;

    /// <summary>Why the tree is empty or cut short (an unreadable folder, a document tree), or null.</summary>
    [ObservableProperty] public partial string? TreeNote { get; private set; }

    public string? FolderExcludesText => _folderExcludes.Length == 0 ? null
        : "Every device also ignores (the folder's settings, in the web UI): " + string.Join("  ", _folderExcludes);

    public bool HasFolderExcludes => _folderExcludes.Length > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddPatternCommand))]
    public partial string NewPattern { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>What Save hands over.</summary>
    public string[] Excludes => [.. Patterns.Select(p => p.Pattern)];

    public string Summary => Patterns.Count switch
    {
        0 => "Nothing is ignored on this device.",
        1 => "1 pattern ignored on this device.",
        var n => $"{n} patterns ignored on this device.",
    };

    private bool CanAdd() => NewPattern.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void AddPattern()
    {
        var pattern = NewPattern.Trim();
        NewPattern = "";
        if (Patterns.Any(p => p.Pattern == pattern)) return;
        if (Patterns.Count >= ExcludeRules.MaxPatterns)
        {
            Error = $"At most {ExcludeRules.MaxPatterns} patterns.";
            return;
        }
        Patterns.Add(new IgnorePattern(this, pattern));
        Changed();
    }

    internal void Remove(IgnorePattern pattern)
    {
        Patterns.Remove(pattern);
        Changed();
    }

    /// <summary>A tick changed on a node: ignore it (its own pattern, replacing those of entries inside it), or sync it again.</summary>
    internal void Toggle(IgnoreNode node, bool synced)
    {
        var own = ExcludeRules.ForPath(node.Relative);
        if (synced)
        {
            foreach (var p in Patterns.Where(p => string.Equals(p.Pattern, own, StringComparison.OrdinalIgnoreCase)).ToList()) Patterns.Remove(p);
        }
        else
        {
            foreach (var p in Patterns.Where(p => p.Pattern.StartsWith(own + "/", StringComparison.OrdinalIgnoreCase)).ToList()) Patterns.Remove(p);
            if (!Patterns.Any(p => string.Equals(p.Pattern, own, StringComparison.OrdinalIgnoreCase))) Patterns.Add(new IgnorePattern(this, own));
        }
        Changed();
    }

    private void Changed()
    {
        Error = null;
        Rebuild();
        foreach (var node in Nodes) Refresh(node, parentIgnored: false);
        OnPropertyChanged(nameof(HasPatterns));
        OnPropertyChanged(nameof(Summary));
    }

    private void Rebuild() => _rules = new ExcludeRules([.. _folderExcludes, .. Patterns.Select(p => p.Pattern)]);

    /// <summary>A node's tick and note from the patterns; its loaded children after it.</summary>
    internal void Refresh(IgnoreNode node, bool parentIgnored)
    {
        if (node.IsPlaceholder) return;
        bool synced, canToggle;
        string? note = null;
        if (parentIgnored)
        {
            (synced, canToggle) = (false, false);
            note = "inside an ignored folder";
        }
        else if (_rules.MatchedBy(node.Relative) is not { } by) (synced, canToggle) = (true, true);
        else
        {
            var own = ExcludeRules.ForPath(node.Relative);
            var mine = Patterns.Any(p => string.Equals(p.Pattern, own, StringComparison.OrdinalIgnoreCase));
            (synced, canToggle) = (false, mine);
            if (!mine)
                note = _folderExcludes.Contains(by) && !Patterns.Any(p => p.Pattern == by)
                    ? $"ignored on every device by {by}" : $"ignored by {by}";
        }
        node.SetState(synced, canToggle, note);
        foreach (var child in node.Children) Refresh(child, !synced);
    }

    /// <summary>Reads a directory's entries into the node (directories first, then by name), once.</summary>
    internal void Load(IgnoreNode node)
    {
        node.Children.Clear();
        node.Loaded = true;
        IReadOnlyList<LocalEntry> entries;
        try { entries = _read(node.FullPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            node.LoadError = $"{(node.Relative.Length == 0 ? "The folder" : node.Name)} cannot be read: {e.Message}";
            node.Children.Add(IgnoreNode.Placeholder(this, node.LoadError));
            return;
        }
        var sorted = entries.OrderByDescending(e => e.IsDirectory && !e.IsLink).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var e in sorted.Take(MaxEntries))
        {
            var relative = node.Relative.Length == 0 ? e.Name : node.Relative + "/" + e.Name;
            node.Children.Add(new IgnoreNode(this, e.Name, relative, Path.Combine(node.FullPath, e.Name), e.IsDirectory && !e.IsLink, e.IsLink));
        }
        if (sorted.Count > MaxEntries) node.Children.Add(IgnoreNode.Placeholder(this, $"… and {sorted.Count - MaxEntries} more (type a pattern for those)"));
        var parentIgnored = node.Relative.Length > 0 && !node.IsSynced;
        foreach (var child in node.Children) Refresh(child, parentIgnored);
    }

    /// <summary>The file system's listing: hidden entries too (dot-folders matter here), links not followed.</summary>
    public static IReadOnlyList<LocalEntry> ReadDirectory(string path)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };
        return [.. new DirectoryInfo(path).EnumerateFileSystemInfos("*", options)
            .Select(i => new LocalEntry(i.Name, i is DirectoryInfo, i.LinkTarget is not null || i.Attributes.HasFlag(FileAttributes.ReparsePoint)))];
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task Save()
    {
        Error = null;
        try
        {
            if (await BusyFlag.Run(b => IsBusy = b, () => _apply(Excludes))) _close();
            else Error ??= "Could not save.";
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            Error = e.Message;
        }
    }

    private bool NotBusy() => !IsBusy;

    [RelayCommand]
    public void Cancel() => _close();

    bool IOverlay.IsDialog => true;
}

/// <summary>One of this device's patterns, removable.</summary>
public sealed partial class IgnorePattern(IgnoreViewModel owner, string pattern) : ObservableObject
{
    public string Pattern { get; } = pattern;

    [RelayCommand]
    private void Remove() => owner.Remove(this);
}

/// <summary>A file or folder of the ignore tree. Ticked = synced. Folders read their entries when first opened.</summary>
public sealed partial class IgnoreNode : ObservableObject
{
    private readonly IgnoreViewModel _owner;
    private bool _setting;

    internal IgnoreNode(IgnoreViewModel owner, string name, string relative, string fullPath, bool isDirectory, bool isLink = false)
    {
        _owner = owner;
        Name = name;
        Relative = relative;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        IsLink = isLink;
        // Something to open: read when the folder is first expanded.
        if (isDirectory) Children.Add(Placeholder(owner, "Reading…"));
    }

    internal static IgnoreNode Placeholder(IgnoreViewModel owner, string text) =>
        new(owner, text, "", "", isDirectory: false) { IsPlaceholder = true };

    public string Name { get; }
    /// <summary>"/"-separated, from the folder root.</summary>
    public string Relative { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public bool IsLink { get; }
    public bool IsPlaceholder { get; private init; }
    public bool HasCheckBox => !IsPlaceholder;
    internal bool Loaded { get; set; }
    internal string? LoadError { get; set; }

    /// <summary>Which icon the row shows (none for a placeholder).</summary>
    public bool ShowsLinkIcon => !IsPlaceholder && IsLink;
    public bool ShowsFolderIcon => !IsPlaceholder && !IsLink && IsDirectory;
    public bool ShowsFileIcon => !IsPlaceholder && !IsLink && !IsDirectory;

    public ObservableCollection<IgnoreNode> Children { get; } = [];

    /// <summary>Ticked: synced. Unticking ignores it.</summary>
    [ObservableProperty] public partial bool IsSynced { get; set; } = true;

    /// <summary>False when another pattern ignores it (or a folder above): it cannot be ticked here.</summary>
    [ObservableProperty] public partial bool CanToggle { get; private set; } = true;

    /// <summary>Why it is ignored when not by its own tick.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    public partial string? Note { get; private set; }

    public bool HasNote => Note is not null;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && IsDirectory && !Loaded) _owner.Load(this);
    }

    partial void OnIsSyncedChanged(bool value)
    {
        if (!_setting && !IsPlaceholder) _owner.Toggle(this, value);
    }

    internal void SetState(bool synced, bool canToggle, string? note)
    {
        _setting = true;
        try { IsSynced = synced; }
        finally { _setting = false; }
        CanToggle = canToggle;
        Note = note;
    }
}
