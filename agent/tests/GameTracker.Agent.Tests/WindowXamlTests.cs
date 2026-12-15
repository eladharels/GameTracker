using System.Xml.Linq;

namespace GameTracker.Agent.Tests;

/// <summary>
/// MainWindow.xaml read as a file (the WPF project does not run on Linux): every access key a
/// person can press at once must be unique, or Alt+key cycles between two controls instead of
/// pressing one. On a tab that is the tab's own controls, the tab headers, and everything
/// outside the tabs (UI/UX 2: "_Open save folder" collided with the "_Overview" tab).
/// </summary>
public class WindowXamlTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    // Access keys the view model supplies at run time, by tab header.
    private static readonly Dictionary<string, string[]> Dynamic = new()
    {
        // MainViewModel: "_" + StatusText.PairButton(false); the automatic-backup labels are
        // {x:Static} in the XAML (AG-6), so they are added here from the same constants.
        ["Se_ttings"] = ["_Pair", Presentation.StatusText.ScheduleLabel, Presentation.StatusText.AfterExitLabel],
    };

    internal static char? AccessKey(string? text)
    {
        if (text is null) return null;
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] != '_') continue;
            if (text[i + 1] == '_') { i++; continue; }   // "__" is a literal underscore
            return char.ToLowerInvariant(text[i + 1]);
        }
        return null;
    }

    private static IEnumerable<string> Labels(XElement scope, Func<XElement, bool>? skip = null) =>
        scope.DescendantsAndSelf()
            .Where(e => skip is null || !skip(e))
            .SelectMany(e => new[]
            {
                e.Name.LocalName is "TabItem" ? null : (string?)e.Attribute("Content"),
                // A Content set by a style (a button whose words change while it runs).
                e.Name.LocalName == "Setter" && (string?)e.Attribute("Property") == "Content" ? (string?)e.Attribute("Value") : null,
            })
            .Where(t => AccessKey(t) is not null)
            .Select(t => t!);

    [Fact]
    public void No_two_controls_a_person_can_reach_at_once_share_an_access_key()
    {
        var xaml = XDocument.Load(Path.Combine(ReviewFixTests.RepoRoot(), "agent", "src", "GameTracker.Agent.Window", "MainWindow.xaml"));
        var tabs = xaml.Descendants(Wpf + "TabItem").ToList();
        Assert.True(tabs.Count >= 4, "the tabs were not found");
        var headers = tabs.Select(t => (string)t.Attribute("Header")!).ToList();
        Assert.All(headers, h => Assert.NotNull(AccessKey(h)));

        bool InsideATab(XElement e) => e.Ancestors(Wpf + "TabItem").Any() || e.Name == Wpf + "TabItem";
        var outside = Labels(xaml.Root!, InsideATab).ToList();

        foreach (var tab in tabs)
        {
            var header = (string)tab.Attribute("Header")!;
            var all = headers.Concat(outside).Concat(Labels(tab))
                .Concat(Dynamic.GetValueOrDefault(header) ?? []).ToList();
            var clashes = all.GroupBy(t => AccessKey(t)).Where(g => g.Count() > 1)
                .Select(g => $"Alt+{g.Key}: {string.Join(", ", g)}").ToList();
            Assert.True(clashes.Count == 0, $"{header}: {string.Join("; ", clashes)}");
        }
    }

    [Fact]
    public void An_access_key_is_the_letter_after_a_single_underscore()
    {
        Assert.Equal('v', AccessKey("Open sa_ve folder"));
        Assert.Equal('b', AccessKey("a__b _Back"));
        Assert.Null(AccessKey("Backing up…"));
        Assert.Null(AccessKey("trailing_"));
    }
}
