using System.IO;
using System.Text.RegularExpressions;

namespace DenoVideoPlayer.Tests;

// The test output holds the files the app project copies into its own build and publish output.
public sealed class PackagedReadmeTests
{
    private static readonly Regex ImageReference = new(
        @"(?:\]\(|src="")(?<target>[^)""\s]+\.(?:png|jpe?g|gif|svg|webp))", RegexOptions.IgnoreCase);

    [Fact]
    public void ThePackageHoldsExactlyTheImagesItsReadmesShow()
    {
        var package = AppContext.BaseDirectory;
        var docs = Path.Combine(package, "docs");
        var readmes = Directory.GetFiles(docs, "README.*.md").Append(Path.Combine(package, "README.md"));

        var shown = readmes
            .SelectMany(readme => ImageReference.Matches(File.ReadAllText(readme))
                .Select(match => match.Groups["target"].Value)
                .Where(target => !target.Contains("://"))
                .Select(target => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(readme)!, target))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var shipped = Directory.EnumerateFiles(docs, "*.png", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(package, "Assets"), "*.svg", SearchOption.AllDirectories));

        Assert.NotEmpty(shown);
        Assert.Equal([], shown.Where(image => !File.Exists(image)));
        Assert.Empty(shipped.Except(shown, StringComparer.OrdinalIgnoreCase));
    }
}
