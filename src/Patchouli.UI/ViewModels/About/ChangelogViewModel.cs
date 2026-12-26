using System.Windows.Input;
using LiveMarkdown.Avalonia;
using Patchouli.UI.Diagnostics;
using Patchouli.UI.Services;

namespace Patchouli.UI.ViewModels;

public sealed class ChangelogViewModel : ViewModelBase
{
    private readonly LinkNavigator _links;
    private readonly RelayCommand _openLinkCommand;

    public ChangelogViewModel(LinkNavigator links)
    {
        _links = links;
        _openLinkCommand = new RelayCommand(OpenLink);
        using Stream stream = typeof(ChangelogViewModel).Assembly
                                  .GetManifestResourceStream("Patchouli.UI.Changelog.md")
                              ?? throw new InvalidOperationException(UiText.Get("EmbeddedChangelogMissing"));
        using StreamReader reader = new(stream);
        Markdown = reader.ReadToEnd();
        MarkdownBuilder.Append(Markdown);
    }

    public string Markdown { get; }
    public ObservableStringBuilder MarkdownBuilder { get; } = new();

    public ICommand OpenLinkCommand => _openLinkCommand;

    private void OpenLink(object? parameter)
    {
        if (parameter is not LinkClickedEventArgs { HRef: { } href })
        {
            return;
        }

        string url = href.IsAbsoluteUri ? href.AbsoluteUri : href.OriginalString;
        _links.NavigateAsync(url).Observe(nameof(ChangelogViewModel), "open-changelog-link");
    }
}
