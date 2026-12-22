using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

[Collection("App language")]
public sealed class HelpGuideTests
{
    [Theory]
    [InlineData(LocalizationService.Korean)]
    [InlineData(LocalizationService.English)]
    public void TroubleshootingNamesTheRecentFilesMenuActionAsTheMenuShowsIt(string language)
    {
        LocalizationService.Apply(language);
        try
        {
            Assert.Contains(LocalizationService.T("RemoveThisItem"), LocalizationService.T("HelpTroubleshootingRecent"));
        }
        finally { LocalizationService.Apply(LocalizationService.Korean); }
    }
}
