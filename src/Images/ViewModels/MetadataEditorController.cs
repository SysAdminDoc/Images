using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

/// <summary>One choice of a field that takes a fixed set of values.</summary>
public sealed record MetadataChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One editable field. The panel shows a text box, or a list for a field with fixed choices.</summary>
public sealed class MetadataFieldRow : ObservableObject
{
    private readonly Action<MetadataFieldRow>? _changed;
    private string _value = "";
    private string _error = "";

    public MetadataFieldRow(MetadataField field, Action<MetadataFieldRow>? changed = null)
    {
        Field = field;
        _changed = changed;
        Choices = field == MetadataField.CopyrightStatus
            ?
            [
                new MetadataChoice("", Strings.MetadataCopyrightUnknown),
                new MetadataChoice(MetadataFields.Copyrighted, Strings.MetadataCopyrightCopyrighted),
                new MetadataChoice(MetadataFields.PublicDomain, Strings.MetadataCopyrightPublicDomain)
            ]
            : [];
    }

    public MetadataField Field { get; }

    public string Label => MetadataFields.Label(Field);

    public IReadOnlyList<MetadataChoice> Choices { get; }

    public bool IsChoice => Choices.Count > 0;

    public bool IsText => !IsChoice;

    /// <summary>A description runs over several lines.</summary>
    public bool IsMultiline => Field == MetadataField.Description;

    public string Hint => MetadataFields.Hint(Field);

    /// <summary>Why the value can't be saved, or empty.</summary>
    public string Error
    {
        get => _error;
        internal set => Set(ref _error, value ?? "");
    }

    public string Value
    {
        get => _value;
        set
        {
            if (Set(ref _value, value ?? ""))
                _changed?.Invoke(this);
        }
    }

    /// <summary>Shows a value read from a file or a template without counting it as an edit.</summary>
    internal void Load(string value)
    {
        _value = value;
        Error = "";
        Raise(nameof(Value));
    }
}

/// <summary>
/// The metadata editors of the details panel. The details of the open photo save themselves a
/// moment after typing stops, as renaming does. A template is picked or filled in, saved, and
/// applied to the open photo or to every photo of the folder. Reads and writes run off the UI
/// thread, one at a time, and each save or apply is one Undo step.
/// </summary>
public sealed class MetadataEditorController : ObservableObject, IDisposable
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(MetadataEditorController));

    /// <summary>As long as the rename box waits.</summary>
    internal static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(600);

    private readonly MetadataTemplateService _templates;
    private readonly MetadataWriteService _writer;
    private readonly Func<string?> _currentPath;
    private readonly Func<IReadOnlyList<string>> _folderPaths;
    private readonly Action<string, Action?> _toast;
    private readonly Action<IReadOnlyCollection<string>> _beforeWrite;
    private readonly Action<IReadOnlyCollection<string>> _afterWrite;
    private readonly ReverseGeocodeService _places;
    private MetadataTemplate? _selectedTemplate;
    private string _templateName = "";
    private bool _templateReplaceExisting;
    private bool _isWriting;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly DispatcherTimer _saveTimer;
    private readonly Dictionary<MetadataField, string> _pending = [];
    private string? _pendingPath;
    private string? _detailsPath;
    private bool _isDetailsLoading;
    private int _detailsGeneration;
    private bool _disposed;

    /// <param name="beforeWrite">Runs on the UI thread before files change.</param>
    /// <param name="afterWrite">Runs on the UI thread after files changed or were put back.</param>
    /// <param name="places">The town list the place is filled in from; the bundled one by default.</param>
    public MetadataEditorController(
        MetadataTemplateService templates,
        MetadataWriteService writer,
        Func<string?> currentPath,
        Func<IReadOnlyList<string>> folderPaths,
        Action<string, Action?> toast,
        Action<IReadOnlyCollection<string>>? beforeWrite = null,
        Action<IReadOnlyCollection<string>>? afterWrite = null,
        TimeSpan? saveDelay = null,
        ReverseGeocodeService? places = null)
    {
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _currentPath = currentPath ?? throw new ArgumentNullException(nameof(currentPath));
        _folderPaths = folderPaths ?? throw new ArgumentNullException(nameof(folderPaths));
        _toast = toast ?? throw new ArgumentNullException(nameof(toast));
        _beforeWrite = beforeWrite ?? (_ => { });
        _afterWrite = afterWrite ?? (_ => { });
        _places = places ?? ReverseGeocodeService.Shared;

        foreach (var template in _templates.Templates)
            Templates.Add(template);
        foreach (var field in MetadataTemplateService.TemplateFields)
            TemplateRows.Add(new MetadataFieldRow(field));
        foreach (var field in MetadataFields.DetailFields)
            DetailRows.Add(new MetadataFieldRow(field, OnDetailEdited));

        _saveTimer = new DispatcherTimer { Interval = saveDelay ?? SaveDelay };
        _saveTimer.Tick += (_, _) => _ = SaveDetailsAsync();

        SaveTemplateCommand = new RelayCommand(SaveTemplate);
        DeleteTemplateCommand = new RelayCommand(DeleteTemplate, () => SelectedTemplate is not null);
        ApplyTemplateToPhotoCommand = new AsyncRelayCommand(
            () => ApplyTemplateAsync(_currentPath() is { } path ? [path] : []),
            () => !IsWriting && _currentPath() is not null);
        ApplyTemplateToFolderCommand = new AsyncRelayCommand(
            () => ApplyTemplateAsync(_folderPaths()),
            () => !IsWriting && _currentPath() is not null);
        FillPlaceCommand = new AsyncRelayCommand(
            FillPlaceAsync,
            () => !IsWriting && CanEditDetails && GpsText.TryParse(DetailRow(MetadataField.Location).Value, out _));
    }

    public ObservableCollection<MetadataTemplate> Templates { get; } = new();

    public ObservableCollection<MetadataFieldRow> TemplateRows { get; } = new();

    /// <summary>The fields of the open photo.</summary>
    public ObservableCollection<MetadataFieldRow> DetailRows { get; } = new();

    /// <summary>True while the open photo's fields are read. The fields can't be edited then.</summary>
    public bool IsDetailsLoading
    {
        get => _isDetailsLoading;
        private set
        {
            if (Set(ref _isDetailsLoading, value))
                Raise(nameof(CanEditDetails));
        }
    }

    public bool CanEditDetails => _detailsPath is not null && !IsDetailsLoading;

    public ICommand SaveTemplateCommand { get; }

    public ICommand DeleteTemplateCommand { get; }

    public ICommand ApplyTemplateToPhotoCommand { get; }

    public ICommand ApplyTemplateToFolderCommand { get; }

    /// <summary>Fills in the open photo's City, State and Country from its position.</summary>
    public ICommand FillPlaceCommand { get; }

    public MetadataTemplate? SelectedTemplate
    {
        get => _selectedTemplate;
        set
        {
            if (!Set(ref _selectedTemplate, value) || value is null)
                return;

            TemplateName = value.Name;
            TemplateReplaceExisting = value.ReplaceExisting;
            foreach (var row in TemplateRows)
                row.Load(value.Fields.GetValueOrDefault(row.Field, ""));
        }
    }

    public string TemplateName
    {
        get => _templateName;
        set => Set(ref _templateName, value ?? "");
    }

    public bool TemplateReplaceExisting
    {
        get => _templateReplaceExisting;
        set => Set(ref _templateReplaceExisting, value);
    }

    /// <summary>True while files are being written or put back.</summary>
    public bool IsWriting
    {
        get => _isWriting;
        private set
        {
            if (Set(ref _isWriting, value))
                RaiseCommands();
        }
    }

    /// <summary>The template as the editor shows it now, saved or not.</summary>
    internal MetadataTemplate EditedTemplate
        => new(
            TemplateName.Trim(),
            TemplateRows.Where(row => row.Value.Trim().Length > 0).ToDictionary(row => row.Field, row => row.Value),
            TemplateReplaceExisting);

    /// <summary>Call when the open photo changes, so the apply buttons follow it.</summary>
    public static void RaiseCommands() => CommandManager.InvalidateRequerySuggested();

    private void SaveTemplate()
    {
        var edited = EditedTemplate;
        if (edited.Name.Length == 0)
        {
            _toast(Strings.MetadataTemplateNeedsName, null);
            return;
        }

        if (_templates.Save(edited) is not { } saved)
        {
            _toast(Strings.MetadataTemplateNeedsValue, null);
            return;
        }

        ShowTemplates(saved);
        _toast(
            _templates.LastSaveFailed
                ? Strings.Format(nameof(Strings.MetadataTemplateNotWrittenFormat), saved.Name)
                : Strings.Format(nameof(Strings.MetadataTemplateSavedFormat), saved.Name),
            null);
    }

    private void DeleteTemplate()
    {
        if (SelectedTemplate is not { } template || !_templates.Remove(template.Name))
            return;

        ShowTemplates(null);
        if (_templates.LastSaveFailed)
        {
            _toast(Strings.Format(nameof(Strings.MetadataTemplateNotWrittenFormat), template.Name), null);
            return;
        }

        _toast(Strings.Format(nameof(Strings.MetadataTemplateDeletedFormat), template.Name), () =>
        {
            if (_templates.Save(template) is { } restored)
                ShowTemplates(restored);
        });
    }

    private void ShowTemplates(MetadataTemplate? selected)
    {
        Templates.Clear();
        foreach (var template in _templates.Templates)
            Templates.Add(template);
        _selectedTemplate = selected is null ? null : Templates.FirstOrDefault(template => template.Name == selected.Name);
        Raise(nameof(SelectedTemplate));
        RaiseCommands();
    }

    private async Task ApplyTemplateAsync(IReadOnlyList<string> paths)
    {
        var template = EditedTemplate;
        if (template.Fields.Count == 0)
        {
            _toast(Strings.MetadataTemplateNeedsValue, null);
            return;
        }

        if (paths.Count == 0 || IsWriting)
            return;

        if (template.Name.Length == 0)
            template = template with { Name = Strings.MetadataTemplatesHeader };

        IsWriting = true;
        await SaveDetailsAsync();
        await _gate.WaitAsync();
        _beforeWrite(paths);
        MetadataBatchResult? result = null;
        try
        {
            result = await Task.Run(() => MetadataTemplateService.Apply(template, paths, _writer));
        }
        catch (Exception ex) when (MetadataWriteService.IsWriteFailure(ex) || ex is InvalidOperationException)
        {
            Log.LogWarning(ex, "Applying the metadata template failed");
            _toast(Strings.Format(nameof(Strings.MetadataWriteFailedFormat), paths.Count, Plural(paths.Count), ex.Message), null);
        }
        finally
        {
            _gate.Release();
            IsWriting = false;
            _afterWrite(paths);
        }

        if (result is not null)
            ReportApplied(template, result);
        await ReloadDetailsOfAsync(paths);
    }

    private void ReportApplied(MetadataTemplate template, MetadataBatchResult result)
    {
        var changed = result.Changed.Count;
        Action? undo = changed == 0 ? null : () => _ = UndoAsync(result.BatchId, result.Changed);
        if (result.Failed.Count > 0)
        {
            var reason = result.Failed[0].Message;
            _toast(changed == 0
                ? Strings.Format(nameof(Strings.MetadataWriteFailedFormat), result.Failed.Count, Plural(result.Failed.Count), reason)
                : WithNote(Strings.Format(nameof(Strings.MetadataTemplateAppliedPartialFormat), template.Name, changed, Plural(changed), result.Failed.Count, reason), result), undo);
        }
        else if (changed == 0)
        {
            _toast(Strings.MetadataTemplateNothingChanged, null);
        }
        else
        {
            _toast(WithNote(Strings.Format(nameof(Strings.MetadataTemplateAppliedFormat), template.Name, changed, Plural(changed)), result), undo);
        }
    }

    private static string WithNote(string message, MetadataBatchResult result)
        => result.BackupNote is { } note ? message + " " + note : message;

    /// <summary>
    /// V40-33: writes the positions a GPX track gave each photo, as one group with one Undo.
    /// Returns false when nothing could be written, so the matching window stays open.
    /// </summary>
    internal async Task<bool> ApplyLocationsAsync(IReadOnlyList<GpxMatch> matches)
    {
        var paths = matches.Where(match => match.Status == GpxMatchStatus.Matched).Select(match => match.Path).ToList();
        if (paths.Count == 0 || IsWriting)
            return false;

        IsWriting = true;
        await SaveDetailsAsync();
        await _gate.WaitAsync();
        _beforeWrite(paths);
        MetadataBatchResult result;
        try
        {
            result = await Task.Run(() => GpxMatchService.Apply(_writer, matches, Strings.MetadataGpxWriteTitle));
        }
        finally
        {
            _gate.Release();
            IsWriting = false;
            _afterWrite(paths);
        }

        var changed = result.Changed.Count;
        Action? undo = changed == 0 ? null : () => _ = UndoAsync(result.BatchId, result.Changed);
        if (result.Failed.Count > 0)
        {
            var reason = result.Failed[0].Message;
            _toast(changed == 0
                ? Strings.Format(nameof(Strings.MetadataWriteFailedFormat), result.Failed.Count, Plural(result.Failed.Count), reason)
                : WithNote(Strings.Format(nameof(Strings.MetadataGpxAppliedPartialFormat), changed, Plural(changed), result.Failed.Count, reason), result), undo);
        }
        else
        {
            _toast(WithNote(Strings.Format(nameof(Strings.MetadataGpxAppliedFormat), changed, Plural(changed)), result), undo);
        }

        await ReloadDetailsOfAsync(paths);
        return changed > 0 || result.Failed.Count == 0;
    }

    /// <summary>V140-189: writes a planned capture time shift as one undoable group.</summary>
    internal async Task<bool> ShiftCaptureTimesAsync(IReadOnlyList<CaptureTimeShiftRow> rows, TimeSpan shift)
    {
        var paths = rows.Where(row => row.Status == CaptureTimeShiftStatus.Shifted).Select(row => row.Path).ToList();
        if (paths.Count == 0 || IsWriting)
            return false;

        IsWriting = true;
        await SaveDetailsAsync();
        await _gate.WaitAsync();
        _beforeWrite(paths);
        MetadataBatchResult result;
        try
        {
            result = await Task.Run(() => _writer.ShiftCaptureTimes(rows, shift, Strings.MetadataShiftWriteTitle));
        }
        finally
        {
            _gate.Release();
            IsWriting = false;
            _afterWrite(paths);
        }

        var changed = result.Changed.Count;
        Action? undo = changed == 0 ? null : () => _ = UndoAsync(result.BatchId, result.Changed);
        if (result.Failed.Count > 0)
        {
            var reason = result.Failed[0].Message;
            _toast(changed == 0
                ? Strings.Format(nameof(Strings.MetadataWriteFailedFormat), result.Failed.Count, Plural(result.Failed.Count), reason)
                : WithNote(Strings.Format(nameof(Strings.MetadataShiftAppliedPartialFormat), changed, Plural(changed), result.Failed.Count, reason), result), undo);
        }
        else
        {
            _toast(WithNote(Strings.Format(nameof(Strings.MetadataShiftAppliedFormat), changed, Plural(changed)), result), undo);
        }

        await ReloadDetailsOfAsync(paths);
        return changed > 0 || result.Failed.Count == 0;
    }

    /// <summary>
    /// V140-284: fills in City, State and Country from the open photo's position, looked up in the
    /// bundled town list off the UI thread, and saves them as one Undo step.
    /// </summary>
    internal async Task FillPlaceAsync()
    {
        if (_detailsPath is not { } path || IsDetailsLoading || IsWriting)
            return;

        if (!GpsText.TryParse(DetailRow(MetadataField.Location).Value, out var position))
        {
            _toast(Strings.MetadataFillPlaceNoPosition, null);
            return;
        }

        IsWriting = true;
        await SaveDetailsAsync();
        PlaceName? place = null;
        var listReadable = _places.IsAvailable;
        try
        {
            place = listReadable ? await Task.Run(() => _places.Lookup(position.Latitude, position.Longitude)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.LogWarning(ex, "Could not read the town list {Path}", _places.IndexPath);
            listReadable = false;
        }

        if (place is null)
        {
            IsWriting = false;
            _toast(listReadable ? Strings.MetadataFillPlaceNoTown : Strings.MetadataFillPlaceNoList, null);
            return;
        }

        // A part the list doesn't name is left as it is rather than emptied.
        var changes = new Dictionary<MetadataField, string>();
        foreach (var (field, value) in new[] { (MetadataField.City, place.City), (MetadataField.State, place.Region), (MetadataField.Country, place.Country) })
        {
            if (!string.IsNullOrWhiteSpace(value))
                changes[field] = value;
        }

        var batchId = Guid.NewGuid().ToString("N");
        IReadOnlyCollection<string> paths = [path];
        await _gate.WaitAsync();
        _beforeWrite(paths);
        MetadataWriteResult? result = null;
        try
        {
            result = await Task.Run(() => _writer.Write(path, changes, Strings.MetadataFillPlaceRecoveryTitle, batchId));
        }
        catch (Exception ex) when (MetadataWriteService.IsWriteFailure(ex) || ex is InvalidOperationException)
        {
            Log.LogWarning(ex, "Filling in the place of a {Extension} file failed", Path.GetExtension(path));
            _toast(Strings.Format(nameof(Strings.MetadataWriteFailedFormat), 1, Plural(1), ex.Message), null);
        }
        finally
        {
            _gate.Release();
            IsWriting = false;
            _afterWrite(paths);
        }

        if (result is { Changed: true })
            _toast(Strings.Format(nameof(Strings.MetadataFillPlaceDoneFormat), place.Display), () => _ = UndoAsync(batchId, paths));
        else if (result is not null)
            _toast(Strings.Format(nameof(Strings.MetadataFillPlaceUnchangedFormat), place.Display), null);
        await ReloadDetailsOfAsync(paths);
    }

    private MetadataFieldRow DetailRow(MetadataField field) => DetailRows.Single(row => row.Field == field);

    /// <summary>Puts back every file of one write.</summary>
    internal async Task UndoAsync(string batchId, IReadOnlyCollection<string> paths)
    {
        IsWriting = true;
        await SaveDetailsAsync();
        await _gate.WaitAsync();
        _beforeWrite(paths);
        (int Restored, int Failed) result;
        try
        {
            result = await Task.Run(() => _writer.Undo(batchId));
        }
        finally
        {
            _gate.Release();
            IsWriting = false;
            _afterWrite(paths);
        }

        _toast(result.Failed == 0
            ? Strings.Format(nameof(Strings.MetadataWriteUndoneFormat), result.Restored, Plural(result.Restored))
            : Strings.Format(nameof(Strings.MetadataWriteUndoFailedFormat), result.Failed, Plural(result.Failed)), null);
        await ReloadDetailsOfAsync(paths);
    }

    /// <summary>
    /// Shows the fields of the photo at <paramref name="path"/>. Edits not saved yet are saved
    /// first, to the photo they were made on.
    /// </summary>
    public async Task LoadDetailsAsync(string path)
    {
        var generation = ++_detailsGeneration;
        await SaveDetailsAsync();
        if (generation != _detailsGeneration || _disposed)
            return;

        _detailsPath = null;
        IsDetailsLoading = true;
        foreach (var row in DetailRows)
            row.Load("");

        Dictionary<MetadataField, string> values;
        await _gate.WaitAsync();
        try
        {
            values = await Task.Run(() => MetadataWriteService.Read(path));
        }
        catch (Exception ex) when (MetadataWriteService.IsWriteFailure(ex) || ex is InvalidOperationException)
        {
            Log.LogDebug(ex, "Could not read the details of a {Extension} file", Path.GetExtension(path));
            values = [];
        }
        finally
        {
            _gate.Release();
        }

        if (generation != _detailsGeneration || _disposed)
            return;

        foreach (var row in DetailRows)
            row.Load(MetadataFields.Display(row.Field, values.GetValueOrDefault(row.Field, "")));
        _detailsPath = path;
        IsDetailsLoading = false;
        Raise(nameof(CanEditDetails));
    }

    /// <summary>Empties the fields when no photo is open. Edits not saved yet are saved first.</summary>
    public void ClearDetails()
    {
        _ = SaveDetailsAsync();
        _detailsGeneration++;
        _detailsPath = null;
        IsDetailsLoading = false;
        foreach (var row in DetailRows)
            row.Load("");
        Raise(nameof(CanEditDetails));
    }

    private void OnDetailEdited(MetadataFieldRow row)
    {
        if (_detailsPath is null || IsDetailsLoading)
            return;

        if (!MetadataFields.IsValid(row.Field, row.Value))
        {
            row.Error = MetadataFields.Problem(row.Field);
            _pending.Remove(row.Field);
            return;
        }

        row.Error = "";
        if (_pending.Count == 0)
            _pendingPath = _detailsPath;
        _pending[row.Field] = row.Value;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Saves the edits made since the last save, as one Undo step.</summary>
    internal async Task SaveDetailsAsync()
    {
        _saveTimer.Stop();
        if (_pendingPath is not { } path || _pending.Count == 0)
            return;

        var changes = new Dictionary<MetadataField, string>(_pending);
        _pending.Clear();
        _pendingPath = null;
        var batchId = Guid.NewGuid().ToString("N");
        IReadOnlyCollection<string> paths = [path];

        await _gate.WaitAsync();
        _beforeWrite(paths);
        MetadataWriteResult? result = null;
        try
        {
            result = await Task.Run(() => _writer.Write(path, changes, Strings.MetadataDetailsRecoveryTitle, batchId));
        }
        catch (Exception ex) when (MetadataWriteService.IsWriteFailure(ex) || ex is InvalidOperationException)
        {
            Log.LogWarning(ex, "Saving the details of a {Extension} file failed", Path.GetExtension(path));
            _toast(Strings.Format(nameof(Strings.MetadataWriteFailedFormat), 1, Plural(1), ex.Message), null);
        }
        finally
        {
            _gate.Release();
            _afterWrite(paths);
        }

        if (result is { Changed: true })
            _toast(Strings.Format(nameof(Strings.MetadataDetailsSavedFormat), Path.GetFileName(path)), () => _ = UndoAsync(batchId, paths));
    }

    private async Task ReloadDetailsOfAsync(IReadOnlyCollection<string> paths)
    {
        if (_detailsPath is { } shown && paths.Contains(shown, StringComparer.OrdinalIgnoreCase))
            await LoadDetailsAsync(shown);
    }

    /// <summary>Saves edits not saved yet before the app closes.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _saveTimer.Stop();
        // A save still running finishes on the UI thread, so this can't wait for it.
        if (_pendingPath is { } path && _pending.Count > 0 && _gate.Wait(0))
        {
            try
            {
                _writer.Write(path, new Dictionary<MetadataField, string>(_pending), Strings.MetadataDetailsRecoveryTitle, Guid.NewGuid().ToString("N"));
            }
            catch (Exception ex) when (MetadataWriteService.IsWriteFailure(ex) || ex is InvalidOperationException)
            {
                Log.LogWarning(ex, "Saving the details on close failed");
            }
            finally
            {
                _gate.Release();
            }
        }

        _pending.Clear();
    }

    private static string Plural(int count) => count == 1 ? "" : "s";
}
