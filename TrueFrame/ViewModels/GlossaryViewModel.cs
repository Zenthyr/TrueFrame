using CommunityToolkit.Mvvm.ComponentModel;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>State of the glossary window: a search box over <see cref="GlossaryService"/>. Read-only; no Windows state.</summary>
public sealed partial class GlossaryViewModel : ObservableObject
{
    private readonly Func<string, string> _lookup;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<GlossaryEntry> _entries = [];

    [ObservableProperty]
    private bool _isEmpty;

    public GlossaryViewModel(Func<string, string> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        _lookup = lookup;
        Refresh();
    }

    public string Title => _lookup("ui.glossary.window.title");
    public string SearchLabel => _lookup("ui.glossary.window.search");
    public string EmptyText => _lookup("ui.glossary.window.empty");
    public string CloseText => _lookup("ui.glossary.window.close");

    partial void OnQueryChanged(string value) => Refresh();

    private void Refresh()
    {
        Entries = GlossaryService.Search(Query, _lookup);
        IsEmpty = Entries.Count == 0;
    }
}
