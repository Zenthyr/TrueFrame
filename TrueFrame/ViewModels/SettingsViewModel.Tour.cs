using CommunityToolkit.Mvvm.Input;

namespace TrueFrame.ViewModels;

/// <summary>Settings page: replays the tour.</summary>
public sealed partial class SettingsViewModel
{
    private RelayCommand? _resetTour;

    /// <summary>Set at startup by the window that can show the tour.</summary>
    public Action? TourRequested { get; set; }

    public string TourResetText => _text["ui.tour.reset"];

    public IRelayCommand ResetTourCommand => _resetTour ??= new RelayCommand(() =>
    {
        if (_settings.SimpleMode) Status = _text["ui.tour.simple"];
        else TourRequested?.Invoke();
    });

    public string Text(string key) => _text[key];

    public void MarkTourSeen()
    {
        if (!_settings.TourSeen) Update(_settings with { TourSeen = true });
    }
}
