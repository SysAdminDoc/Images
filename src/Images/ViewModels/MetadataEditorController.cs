using System.Collections.ObjectModel;
using System.Windows.Input;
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
        Raise(nameof(Value));
    }
}

/// <summary>
/// The metadata templates of the details panel: pick or fill in a template, save it, and apply it
/// to the open photo or to every photo of the folder. Writes run off the UI thread and each apply
/// is one Undo step.
/// </summary>
public sealed class MetadataEditorController : ObservableObject
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(MetadataEditorController));

    private readonly MetadataTemplateService _templates;
    private readonly MetadataWriteService _writer;
    private readonly Func<string?> _currentPath;
    private readonly Func<IReadOnlyList<string>> _folderPaths;
    private readonly Action<string, Action?> _toast;
    private readonly Action<IReadOnlyCollection<string>> _beforeWrite;
    private readonly Action<IReadOnlyCollection<string>> _afterWrite;
    private MetadataTemplate? _selectedTemplate;
    private string _templateName = "";
    private bool _templateReplaceExisting;
    private bool _isWriting;

    /// <param name="beforeWrite">Runs on the UI thread before files change.</param>
    /// <param name="afterWrite">Runs on the UI thread after files changed or were put back.</param>
    public MetadataEditorController(
        MetadataTemplateService templates,
        MetadataWriteService writer,
        Func<string?> currentPath,
        Func<IReadOnlyList<string>> folderPaths,
        Action<string, Action?> toast,
        Action<IReadOnlyCollection<string>>? beforeWrite = null,
        Action<IReadOnlyCollection<string>>? afterWrite = null)
    {
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _currentPath = currentPath ?? throw new ArgumentNullException(nameof(currentPath));
        _folderPaths = folderPaths ?? throw new ArgumentNullException(nameof(folderPaths));
        _toast = toast ?? throw new ArgumentNullException(nameof(toast));
        _beforeWrite = beforeWrite ?? (_ => { });
        _afterWrite = afterWrite ?? (_ => { });

        foreach (var template in _templates.Templates)
            Templates.Add(template);
        foreach (var field in MetadataTemplateService.TemplateFields)
            TemplateRows.Add(new MetadataFieldRow(field));

        SaveTemplateCommand = new RelayCommand(SaveTemplate);
        DeleteTemplateCommand = new RelayCommand(DeleteTemplate, () => SelectedTemplate is not null);
        ApplyTemplateToPhotoCommand = new AsyncRelayCommand(
            () => ApplyTemplateAsync(_currentPath() is { } path ? [path] : []),
            () => !IsWriting && _currentPath() is not null);
        ApplyTemplateToFolderCommand = new AsyncRelayCommand(
            () => ApplyTemplateAsync(_folderPaths()),
            () => !IsWriting && _currentPath() is not null);
    }

    public ObservableCollection<MetadataTemplate> Templates { get; } = new();

    public ObservableCollection<MetadataFieldRow> TemplateRows { get; } = new();

    public ICommand SaveTemplateCommand { get; }

    public ICommand DeleteTemplateCommand { get; }

    public ICommand ApplyTemplateToPhotoCommand { get; }

    public ICommand ApplyTemplateToFolderCommand { get; }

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
        _toast(Strings.Format(nameof(Strings.MetadataTemplateSavedFormat), saved.Name), null);
    }

    private void DeleteTemplate()
    {
        if (SelectedTemplate is not { } template || !_templates.Remove(template.Name))
            return;

        ShowTemplates(null);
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
            IsWriting = false;
            _afterWrite(paths);
        }

        if (result is not null)
            ReportApplied(template, result);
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
                : Strings.Format(nameof(Strings.MetadataTemplateAppliedPartialFormat), template.Name, changed, Plural(changed), result.Failed.Count, reason), undo);
        }
        else if (changed == 0)
        {
            _toast(Strings.MetadataTemplateNothingChanged, null);
        }
        else
        {
            _toast(Strings.Format(nameof(Strings.MetadataTemplateAppliedFormat), template.Name, changed, Plural(changed)), undo);
        }
    }

    /// <summary>Puts back every file of one write.</summary>
    internal async Task UndoAsync(string batchId, IReadOnlyCollection<string> paths)
    {
        IsWriting = true;
        _beforeWrite(paths);
        (int Restored, int Failed) result;
        try
        {
            result = await Task.Run(() => _writer.Undo(batchId));
        }
        finally
        {
            IsWriting = false;
            _afterWrite(paths);
        }

        _toast(result.Failed == 0
            ? Strings.Format(nameof(Strings.MetadataWriteUndoneFormat), result.Restored, Plural(result.Restored))
            : Strings.Format(nameof(Strings.MetadataWriteUndoFailedFormat), result.Failed, Plural(result.Failed)), null);
    }

    private static string Plural(int count) => count == 1 ? "" : "s";
}
