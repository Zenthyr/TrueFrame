using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using TrueFrame.Services;
using TrueFrame.ViewModels;

namespace TrueFrame;

/// <summary>Ctrl+K command palette and the panic reset report.</summary>
public partial class App
{
    private void HookPaletteAndPanic(Views.MainWindow window, UiText text)
    {
        var shell = (ShellViewModel)window.DataContext;
        window.InputBindings.Add(new KeyBinding(
            new RelayCommand(() => _runtime.TryRun("Command palette", () => OpenPalette(window, shell, text))),
            Key.K, ModifierKeys.Control));
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() =>
        {
            // A focused text field keeps Ctrl+Z for its own text, even with nothing left to undo.
            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.PasswordBox || shell.IsBusy) return;
            shell.TweakList.UndoCommand.Execute(null);
        }), Key.Z, ModifierKeys.Control));
        window.InputBindings.Add(new KeyBinding(new RelayCommand(() =>
        {
            // A focused text field keeps Ctrl+Y for its own text.
            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.PasswordBox || shell.IsBusy) return;
            shell.TweakList.RedoCommand.Execute(null);
        }), Key.Y, ModifierKeys.Control));
        shell.TweakList.RunningGames = _runtime.RunningGames;
        shell.TweakList.AskReboot = (message, canWait) =>
            Views.RebootPromptWindow.Ask(window, message, canWait, key => text[key]);
        shell.TweakList.ProfilesImported = _runtime.ReloadProfiles;
        _runtime.RegisterPanicHotkey(problems => ReportPanic(problems, text));
    }

    private void ReportPanic(IReadOnlyList<string> problems, UiText text)
    {
        if (problems.Count > 0) // silent on success, so nothing pops up over a game
            MessageBox.Show(text["panic.failed"] + "\n" + string.Join("\n", problems), "TrueFrame");
    }

    private void OpenPalette(Views.MainWindow window, ShellViewModel shell, UiText text)
    {
        var tweaks = shell.TweakList;
        var pages = shell.Pages.SourceCollection.Cast<PageItem>().ToList();
        var commands = new List<PaletteCommand>();
        string Busy(bool enabled) => enabled ? "" : text["palette.unavailable"];
        void Add(string title, bool enabled, Action run, string hint = "") =>
            commands.Add(new(title, enabled ? hint : Busy(enabled), enabled, run));

        Add(text["palette.health"], shell.Overview.RunCommand.CanExecute(null), () =>
        {
            if (shell.IsProMode) shell.SelectedPage = pages.First(page => page.Id == "overview");
            shell.Overview.RunCommand.Execute(null);
        });
        Add(tweaks.ApplySafeText, !shell.IsBusy && tweaks.ApplySafeCommand.CanExecute(null),
            () => tweaks.ApplySafeCommand.Execute(null));
        Add(tweaks.ApplyRecommendedText, !shell.IsBusy && tweaks.ApplyRecommendedCommand.CanExecute(null),
            () => tweaks.ApplyRecommendedCommand.Execute(null));
        Add(tweaks.VerifyText, !shell.IsBusy && tweaks.VerifyCommand.CanExecute(null),
            () => tweaks.VerifyCommand.Execute(null));
        Add(text["ui.undo.palette"], !shell.IsBusy && tweaks.UndoCommand.CanExecute(null),
            () => tweaks.UndoCommand.Execute(null), "Ctrl+Z");
        Add(text["ui.redo.palette"], !shell.IsBusy && tweaks.RedoCommand.CanExecute(null),
            () => tweaks.RedoCommand.Execute(null), "Ctrl+Y");
        Add(tweaks.RestoreAllText, !shell.IsBusy && tweaks.RestoreAllCommand.CanExecute(null),
            () => tweaks.RestoreAllCommand.Execute(null));
        Add(text["palette.panic"], true, () => ReportPanic(_runtime.Panic(), text), "Ctrl+Shift+F12");
        Add(text[_runtime.BoostPaused ? "palette.boost.resume" : "palette.boost.pause"], !_runtime.BoostLocked,
            _runtime.ToggleBoost);
        Add(text[shell.IsSimpleMode ? "simple.pro" : "simple.switch"], true,
            () => shell.Settings.SimpleMode = !shell.Settings.SimpleMode);
        if (!shell.IsElevated)
            Add(shell.RelaunchText, !shell.IsBusy, () => shell.RelaunchCommand.Execute(null));
        for (int i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            Add($"{text["palette.goto"]}: {page.Title}", true, () => shell.SelectedPage = page,
                i < 9 ? $"Ctrl+{i + 1}" : "");
        }

        var dialog = new Views.CommandPaletteWindow(new CommandPaletteViewModel(commands, text["palette.search"]))
        {
            Owner = window,
        };
        if (dialog.ShowDialog() == true && dialog.Chosen is { } chosen) chosen.Run();
    }
}
