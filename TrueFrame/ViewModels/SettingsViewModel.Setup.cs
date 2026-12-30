using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Settings page: the first-run setup. Saves TrueFrame's own preferences only.</summary>
public sealed partial class SettingsViewModel
{
    private RelayCommand? _runSetup;

    /// <summary>Set at startup. Read when the setup opens, so detection is current.</summary>
    public Func<SetupContext>? SetupContextSource { get; set; }

    public string SetupOpenText => _text["ui.setup.open"];

    public IRelayCommand RunSetupCommand => _runSetup ??= new RelayCommand(ShowSetup);

    /// <summary>Closing the window counts as Skip.</summary>
    public void ShowSetup()
    {
        if (SetupContextSource is not { } source) return;
        try
        {
            var context = source();
            var viewModel = new SetupViewModel(context, _settings, key => _text[key]);
            var window = new Views.SetupWindow(viewModel) { Owner = System.Windows.Application.Current.MainWindow };
            if (window.ShowDialog() != true)
            {
                Update(SetupAnswers.Skip(_settings));
                return;
            }
            Update(viewModel.Answers.ApplyTo(_settings, context));
            AntiCheatGuardService.UserDefault = _settings.AntiCheatSafeMode;
            OnPropertyChanged(nameof(SimpleMode));
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
    }
}
