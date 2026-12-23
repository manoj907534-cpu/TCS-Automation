using System;
using Tcs.Core.Workspace;
using Tcs.Ui.Mvvm;

namespace Tcs.Ui.ViewModels;

public sealed class SelectableAtcItem : ObservableObject
{
    private bool _isSelected;
    private readonly Action? _onChanged;

    public SelectableAtcItem(AtcRevisionOption atc, Action? onChanged = null)
    {
        Atc = atc ?? throw new ArgumentNullException(nameof(atc));
        _onChanged = onChanged;
    }

    public AtcRevisionOption Atc { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onChanged?.Invoke();
            }
        }
    }

    public string DisplayLabel => $"{Atc.AtcKey} r{Atc.RevisionNumber} — {Atc.Title} ({Atc.StepCount} step(s), {Atc.DatasetCount} dataset(s))";
}
