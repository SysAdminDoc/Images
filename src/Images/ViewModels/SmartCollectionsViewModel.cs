using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

public sealed class SmartCollectionItem : ObservableObject
{
    private string _name = "";
    private string _summary = "";

    public string Name { get => _name; internal set => Set(ref _name, value); }

    public string Summary { get => _summary; internal set => Set(ref _summary, value); }

    /// <summary>Screenshots, Receipts and Documents: shown and opened, never edited or deleted.</summary>
    public bool IsBuiltIn { get; init; }
}

/// <summary>One rule in the editor. The value is stored as soon as it changes.</summary>
public sealed class SmartRuleRow : ObservableObject
{
    private readonly SmartRuleField _field;
    private readonly Action<SmartRuleRow> _changed;
    private string _value;

    internal SmartRuleRow(SmartRuleField field, SmartCollectionCriteria criteria, Action<SmartRuleRow> changed)
    {
        _field = field;
        _changed = changed;
        _value = field.Read(criteria);

        // A value from a hand-edited file stays selectable instead of silently turning into "Any".
        Choices = field.Input != SmartRuleInput.Choice || field.Choices.Any(choice => SmartCollectionRules.IsSame(choice.Value, _value))
            ? field.Choices
            : [.. field.Choices, new SmartRuleChoice(_value, _value)];
        _value = Choices.FirstOrDefault(choice => SmartCollectionRules.IsSame(choice.Value, _value))?.Value ?? _value;
    }

    public string Id => _field.Id;
    public string Label => _field.Label;
    public string Hint => _field.Hint;
    public bool HasHint => _field.Hint.Length > 0;
    public SmartRuleInput Input => _field.Input;
    public IReadOnlyList<SmartRuleChoice> Choices { get; }

    /// <summary>Null comes from a combo box that is being taken down, so it is not a choice.</summary>
    public string? Value
    {
        get => _value;
        set
        {
            if (value is null || !Set(ref _value, value)) return;

            Raise(nameof(IsOn));
            Raise(nameof(HasValue));
            _changed(this);
        }
    }

    public bool HasValue => _value.Length > 0;

    public bool IsOn
    {
        get => _value == SmartCollectionRules.FlagOn;
        set => Value = value ? SmartCollectionRules.FlagOn : "";
    }

    internal SmartCollectionCriteria WriteTo(SmartCollectionCriteria criteria) => _field.Write(criteria, _value);
}

/// <summary>
/// Creates, renames, deletes and opens smart collections. Every change is saved right away, so
/// there is nothing to lose by picking another collection or closing the window.
/// </summary>
public sealed class SmartCollectionsViewModel : ObservableObject
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(SmartCollectionsViewModel));

    private readonly SmartCollectionService _service;
    private readonly IReadOnlyList<SmartRuleField> _fields = SmartCollectionRules.CreateFields();
    private readonly string? _openFolder;
    private readonly Func<string, IReadOnlyList<string>, Task> _showPhotos;
    private readonly Func<string?> _pickFolder;
    private SmartCollectionCriteria _criteria = new();
    private SmartCollectionDefinition? _deleted;
    private SmartCollectionItem? _selected;
    private IReadOnlyList<SmartRuleRow> _rules = [];
    private CancellationTokenSource? _search;
    private string _statusText = "";
    private ToolStatusTone _statusTone;

    /// <param name="openFolder">Searched when a collection names no folder of its own.</param>
    /// <param name="showPhotos">Receives the collection's name and the photos that match it.</param>
    internal SmartCollectionsViewModel(
        SmartCollectionService service,
        string? openFolder,
        Func<string, IReadOnlyList<string>, Task> showPhotos,
        Func<string?> pickFolder)
    {
        _service = service;
        _openFolder = string.IsNullOrWhiteSpace(openFolder) ? null : openFolder;
        _showPhotos = showPhotos;
        _pickFolder = pickFolder;

        NewCommand = new RelayCommand(Create, () => IsIdle);
        DeleteCommand = new RelayCommand(Delete, () => IsIdle && IsSelectedEditable);
        UndoDeleteCommand = new RelayCommand(UndoDelete, () => IsIdle && CanUndoDelete);
        AddFolderCommand = new RelayCommand(row => AddFolder(row as SmartRuleRow), _ => IsIdle);
        ClearRuleCommand = new RelayCommand(row => ClearRule(row as SmartRuleRow), _ => IsIdle);
        ShowPhotosCommand = new AsyncRelayCommand(ShowPhotosAsync, () => IsIdle && HasSelection);
        CancelCommand = new RelayCommand(Cancel, () => !IsIdle);

        foreach (var collection in service.Collections)
            Collections.Add(ToItem(collection));
        foreach (var collection in service.BuiltInCollections)
            Collections.Add(ToItem(collection, isBuiltIn: true));

        Selected = Collections.FirstOrDefault(item => !item.IsBuiltIn);
        SetStatus(Strings.SmartCollectionsReady);
    }

    public ObservableCollection<SmartCollectionItem> Collections { get; } = [];

    public ICommand NewCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand UndoDeleteCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand ClearRuleCommand { get; }
    public ICommand ShowPhotosCommand { get; }
    public ICommand CancelCommand { get; }

    public SmartCollectionItem? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;

            _criteria = value is null ? new SmartCollectionCriteria() : Find(value.Name)?.Criteria ?? new SmartCollectionCriteria();
            Rules = value is null ? [] : _fields.Select(rule => new SmartRuleRow(rule, _criteria, SaveRule)).ToArray();
            Raise(nameof(HasSelection));
            Raise(nameof(IsSelectedEditable));
            Raise(nameof(Name));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool HasSelection => _selected is not null;

    public bool IsSelectedEditable => _selected is { IsBuiltIn: false };

    public string Name
    {
        get => _selected?.Name ?? "";
        set
        {
            Rename(value);
            Raise();
        }
    }

    public IReadOnlyList<SmartRuleRow> Rules
    {
        get => _rules;
        private set => Set(ref _rules, value);
    }

    public bool CanUndoDelete => _deleted is not null;

    public bool IsIdle => _search is null;

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public ToolStatusTone StatusTone
    {
        get => _statusTone;
        private set => Set(ref _statusTone, value);
    }

    public void Create()
        => AddAndSelect(
            new SmartCollectionDefinition(
                FreeName(Strings.SmartCollectionsNew),
                new SmartCollectionCriteria(FolderRoots: _openFolder is null ? null : [_openFolder])),
            nameof(Strings.SmartCollectionsCreatedFormat));

    public void Cancel() => _search?.Cancel();

    private void AddAndSelect(SmartCollectionDefinition collection, string statusFormat)
    {
        if (!_service.Add(collection.Name, collection.Criteria)) return;

        // Your own collections stay above the built-in ones.
        var item = ToItem(collection);
        var firstBuiltIn = Collections.TakeWhile(existing => !existing.IsBuiltIn).Count();
        Collections.Insert(firstBuiltIn, item);
        Selected = item;
        ReportSaved(Strings.Format(statusFormat, collection.Name));
    }

    private void Rename(string? value)
    {
        var name = value?.Trim() ?? "";
        if (_selected is not { IsBuiltIn: false } item || name == item.Name) return;

        if (name.Length == 0)
        {
            SetStatus(Strings.SmartCollectionsNameNeeded, ToolStatusTone.Warning);
            return;
        }

        if (!_service.Update(item.Name, name, _criteria))
        {
            SetStatus(Strings.Format(nameof(Strings.SmartCollectionsNameTakenFormat), name), ToolStatusTone.Warning);
            return;
        }

        item.Name = name;
        ReportSaved(Strings.Format(nameof(Strings.SmartCollectionsRenamedFormat), name));
    }

    private void SaveRule(SmartRuleRow row)
    {
        if (_selected is not { IsBuiltIn: false } item) return;

        _criteria = row.WriteTo(_criteria);
        _service.Update(item.Name, item.Name, _criteria);
        item.Summary = SmartCollectionRules.Describe(_criteria, _fields);
        ReportSaved(Strings.Format(nameof(Strings.SmartCollectionsRuleSavedFormat), item.Name));
    }

    private void Delete()
    {
        if (_selected is not { IsBuiltIn: false } item) return;

        _deleted = Find(item.Name);
        var index = Collections.IndexOf(item);
        _service.Remove(item.Name);
        var neighbours = new[] { Collections.ElementAtOrDefault(index + 1), Collections.ElementAtOrDefault(index - 1) };
        Selected = neighbours.FirstOrDefault(next => next is { IsBuiltIn: false }) ?? neighbours.FirstOrDefault(next => next is not null);
        Collections.Remove(item);
        Raise(nameof(CanUndoDelete));
        ReportSaved(Strings.Format(nameof(Strings.SmartCollectionsDeletedFormat), item.Name));
    }

    private void UndoDelete()
    {
        if (_deleted is not { } collection) return;

        _deleted = null;
        Raise(nameof(CanUndoDelete));
        AddAndSelect(collection with { Name = FreeName(collection.Name) }, nameof(Strings.SmartCollectionsRestoredFormat));
    }

    private void AddFolder(SmartRuleRow? row)
    {
        if (row is null || _pickFolder() is not { Length: > 0 } folder) return;

        var folders = (row.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            row.Value = string.Join('\n', folders.Append(folder));
    }

    private static void ClearRule(SmartRuleRow? row)
    {
        if (row is not null)
            row.Value = "";
    }

    internal async Task ShowPhotosAsync()
    {
        if (_selected is not { } item || !IsIdle) return;

        IReadOnlyList<string> folders = _criteria.FolderRoots is { Count: > 0 } roots ? roots
            : _openFolder is not null ? [_openFolder]
            : [];
        if (folders.Count == 0)
        {
            SetStatus(Strings.SmartCollectionsFolderNeeded, ToolStatusTone.Warning);
            return;
        }

        using var search = new CancellationTokenSource();
        SetSearch(search);
        SetStatus(Strings.SmartCollectionsLooking, ToolStatusTone.Busy);
        var progress = new Progress<int>(count =>
        {
            // Progress posts can land after the search ends; only the running search may write.
            if (ReferenceEquals(_search, search) && count % 50 == 0)
                SetStatus(Strings.Format(nameof(Strings.SmartCollectionsLookingFormat), count), ToolStatusTone.Busy);
        });

        SmartCollectionMatches matches;
        try
        {
            matches = await Task.Run(() => _service.Find(item.Name, folders, progress, search.Token));
            search.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            SetSearch(null);
            SetStatus(Strings.SmartCollectionsCanceled, ToolStatusTone.Warning);
            return;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Could not search for smart collection photos");
            SetSearch(null);
            SetStatus(Strings.Format(nameof(Strings.SmartCollectionsFailedFormat), ex.Message), ToolStatusTone.Error);
            return;
        }

        SetSearch(null);
        var unread = matches.UnreadFolders.Count == 0
            ? ""
            : " " + Strings.Format(nameof(Strings.SmartCollectionsUnreadFoldersFormat), string.Join(", ", matches.UnreadFolders));
        if (matches.Paths.Count == 0)
        {
            var empty = item.Name.Equals(Strings.SmartCollectionOnThisDay, StringComparison.OrdinalIgnoreCase)
                ? Strings.Format(nameof(Strings.SmartCollectionOnThisDayEmptyFormat), DateTime.Today.ToString("M", CultureInfo.CurrentCulture))
                : Strings.Format(nameof(Strings.SmartCollectionsNoMatchFormat), matches.SearchedCount, item.Name);
            SetStatus(empty + unread, ToolStatusTone.Warning);
            return;
        }

        SetStatus(
            Strings.Format(nameof(Strings.SmartCollectionsFoundFormat), matches.Paths.Count, matches.SearchedCount) + unread,
            unread.Length == 0 ? ToolStatusTone.Good : ToolStatusTone.Warning);
        await _showPhotos(item.Name, matches.Paths);
    }

    private void SetSearch(CancellationTokenSource? search)
    {
        _search = search;
        Raise(nameof(IsIdle));
        CommandManager.InvalidateRequerySuggested();
    }

    private SmartCollectionDefinition? Find(string name)
        => _service.Collections.Concat(_service.BuiltInCollections)
            .FirstOrDefault(collection => collection.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private string FreeName(string name)
    {
        var candidate = name;
        for (var number = 2; Find(candidate) is not null; number++)
            candidate = $"{name} {number}";
        return candidate;
    }

    private SmartCollectionItem ToItem(SmartCollectionDefinition collection, bool isBuiltIn = false)
        => new() { Name = collection.Name, Summary = SmartCollectionRules.Describe(collection.Criteria, _fields), IsBuiltIn = isBuiltIn };

    private void ReportSaved(string message)
    {
        if (_service.SaveFailed)
            SetStatus(Strings.SmartCollectionsNotSaved, ToolStatusTone.Error);
        else
            SetStatus(message);
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetStatus(string message, ToolStatusTone tone = ToolStatusTone.Good)
    {
        StatusTone = tone;
        StatusText = message;
    }
}
