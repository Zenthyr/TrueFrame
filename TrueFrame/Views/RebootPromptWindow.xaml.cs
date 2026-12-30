using System.Windows;
using TrueFrame.Services;

namespace TrueFrame.Views;

public partial class RebootPromptWindow : Window
{
    private RebootChoice _choice = RebootChoice.Later; // Esc and the close button mean Later

    private RebootPromptWindow() => InitializeComponent();

    public static RebootChoice Ask(Window owner, string message, bool canWait, Func<string, string> text)
    {
        var window = new RebootPromptWindow { Title = text("ui.reboot.now") };
        if (owner.IsVisible) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Message.Text = message;
        window.NowButton.Content = text("ui.reboot.now");
        window.LaterButton.Content = text("ui.reboot.later");
        window.AfterButton.Content = text("ui.reboot.after_game");
        window.AfterButton.IsEnabled = canWait;
        window.Note.Text = text(canWait ? "ui.reboot.after_game.note" : "ui.reboot.after_game.unavailable");
        window.ShowDialog();
        return window._choice;
    }

    private void Now_Click(object sender, RoutedEventArgs e) => Choose(RebootChoice.Now);
    private void After_Click(object sender, RoutedEventArgs e) => Choose(RebootChoice.AfterGame);
    private void Later_Click(object sender, RoutedEventArgs e) => Choose(RebootChoice.Later);

    private void Choose(RebootChoice choice)
    {
        _choice = choice;
        Close();
    }
}
