using CommunityToolkit.Mvvm.Input;

namespace TrueFrame.ViewModels;

/// <summary>Settings page: opens the glossary. Read-only, so it works without Administrator rights.</summary>
public sealed partial class SettingsViewModel
{
    private RelayCommand? _openGlossary;

    public string GlossaryOpenText => _text["ui.glossary.window.open"];

    public IRelayCommand OpenGlossaryCommand => _openGlossary ??= new RelayCommand(OpenGlossary);

    private void OpenGlossary()
    {
        var window = new Views.GlossaryWindow(new GlossaryViewModel(key => _text[key]))
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        window.ShowDialog();
    }
}
