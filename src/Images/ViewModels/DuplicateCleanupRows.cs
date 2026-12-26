using Images.Localization;
using Images.Services;

namespace Images.ViewModels;

public sealed record DuplicateKeepChoice(string DisplayName, string Value)
{
    // A list item's automation name comes from ToString, so screen readers hear the choice.
    public override string ToString() => DisplayName;
}

/// <summary>One keep rule as a row that can be turned on, changed and moved.</summary>
public sealed class DuplicateKeepRuleRow : ObservableObject
{
    private readonly DuplicateKeepRuleKind _kind;
    private bool _isEnabled;
    private string _choice;
    private bool _canMoveUp;
    private bool _canMoveDown;

    public DuplicateKeepRuleRow(DuplicateKeepRule rule)
    {
        _kind = rule.Kind;
        _isEnabled = rule.IsEnabled;
        _choice = rule.Choice;
        Choices = DuplicateKeepRules.ChoicesFor(rule.Kind)
            .Select(value => new DuplicateKeepChoice(DisplayChoice(value), value))
            .ToArray();
    }

    public string Name => DisplayName(_kind);
    public IReadOnlyList<DuplicateKeepChoice> Choices { get; }
    public string ChoiceAutomationName => Strings.Format(nameof(Strings.DuplicateCleanupRuleChoiceAutomationNameFormat), Name);
    public string MoveUpAutomationName => Strings.Format(nameof(Strings.DuplicateCleanupRuleUpAutomationNameFormat), Name);
    public string MoveDownAutomationName => Strings.Format(nameof(Strings.DuplicateCleanupRuleDownAutomationNameFormat), Name);

    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }

    public string Choice
    {
        get => _choice;
        set
        {
            // A combo box that is being taken down writes null back.
            if (value is not null)
                Set(ref _choice, value);
        }
    }

    public bool CanMoveUp { get => _canMoveUp; set => Set(ref _canMoveUp, value); }
    public bool CanMoveDown { get => _canMoveDown; set => Set(ref _canMoveDown, value); }

    public DuplicateKeepRule ToRule() => new(_kind, Choice, IsEnabled);

    /// <summary>Null stands for the file name, which decides when no rule does.</summary>
    public static string DisplayName(DuplicateKeepRuleKind? kind)
        => kind switch
        {
            DuplicateKeepRuleKind.Folder => Strings.DuplicateCleanupRuleFolder,
            DuplicateKeepRuleKind.FileSize => Strings.DuplicateCleanupRuleFileSize,
            DuplicateKeepRuleKind.Resolution => Strings.DuplicateCleanupRuleResolution,
            DuplicateKeepRuleKind.CaptureDate => Strings.DuplicateCleanupRuleCaptureDate,
            DuplicateKeepRuleKind.Format => Strings.DuplicateCleanupRuleFormat,
            _ => Strings.DuplicateCleanupRuleName
        };

    private static string DisplayChoice(string value)
        => value switch
        {
            DuplicateKeepRules.Reference => Strings.DuplicateCleanupChoiceReference,
            DuplicateKeepRules.Largest => Strings.DuplicateCleanupChoiceLargest,
            DuplicateKeepRules.Smallest => Strings.DuplicateCleanupChoiceSmallest,
            DuplicateKeepRules.Oldest => Strings.DuplicateCleanupChoiceOldest,
            DuplicateKeepRules.Newest => Strings.DuplicateCleanupChoiceNewest,
            _ => value
        };
}

/// <summary>An extra file of the selected group. One that holds something the kept file lacks starts unticked.</summary>
public sealed class DuplicateExtraRow : ObservableObject
{
    private readonly DuplicateCleanupCandidate _keep;
    private readonly DuplicateKeepRuleKind? _decidedBy;
    private readonly string? _loss;
    private bool _isSelected;

    public DuplicateExtraRow(DuplicateCleanupCandidate keep, DuplicateCleanupCandidate extra, IReadOnlyList<DuplicateKeepRule> rules)
    {
        _keep = keep;
        Candidate = extra;
        _decidedBy = DuplicateKeepRules.FindDecidingRule(keep, extra, rules);
        _loss = DuplicateCleanupService.DescribeLoss(keep, extra);
        _isSelected = _loss is null;
    }

    public DuplicateCleanupCandidate Candidate { get; }
    public string FileName => Candidate.FileName;
    public string Path => Candidate.Path;
    public string Detail => _loss ?? Strings.Format(
        nameof(Strings.DuplicateCleanupDecidedByFormat),
        DuplicateKeepRuleRow.DisplayName(_decidedBy));

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public DuplicateCleanupRemoval ToRemoval() => new(_keep, Candidate, _decidedBy, LossAccepted: _loss is not null);
}
