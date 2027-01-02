namespace Mosaica.Control.Tests;

public sealed class AttributionTextTests
{
    [Theory]
    [InlineData("Plain credit", "", "Plain credit")]
    [InlineData("Data by A and B.", "A|B", "Data by |[A]| and |[B]|.")]
    [InlineData("A and B", "B|A", "[A]| and |[B]")]
    [InlineData("Map Map", "Map|Map", "[Map]| |[Map]")]
    [InlineData("OpenMapTiles Open", "OpenMapTiles|Open", "[OpenMapTiles]| |[Open]")]
    [InlineData("Credit", "License|Credit|Terms", "[Credit]| · |[License]| · |[Terms]")]
    public void SplitKeepsTheTextAndEveryLink(string text, string labels, string expected)
    {
        var links = labels.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select((label, index) => new AttributionLink(AttributionLinkKind.Provider, label,
                new Uri($"https://example.test/{index}"))).ToArray();

        var parts = AttributionText.Split(new AttributionEntry("provider", text, links));

        Assert.Equal(expected, string.Join("|", parts.Select(part => part.Uri is null ? part.Text : $"[{part.Text}]")));
        Assert.Equal(links.Select(link => (link.Label, link.Uri)),
            parts.Where(part => part.Uri is not null).Select(part => (part.Text, part.Uri!))
                .OrderBy(part => part.Item2.AbsoluteUri, StringComparer.Ordinal));
    }
}
