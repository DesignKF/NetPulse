using System.Xml.Linq;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.Core.Tests;

public sealed class StartupTaskXmlBuilderTests
{
    [Fact]
    public void BuildLogonTaskXml_GeneratesValidElevatedTaskXmlAndEscapesSpecialCharacters()
    {
        const string exePath = @"C:\Apps\O'Brien & Co\<NetPulse>\NetPulse.exe";
        const string sid = "S-1-5-21-100-200-300-1001";

        var xml = StartupTaskXmlBuilder.BuildLogonTaskXml(exePath, sid);

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml);
        Assert.Contains($"<UserId>{sid}</UserId>", xml);

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var command = doc.Descendants(ns + "Command").Single().Value;
        var workingDir = doc.Descendants(ns + "WorkingDirectory").Single().Value;

        Assert.Equal(exePath, command);
        Assert.Equal(@"C:\Apps\O'Brien & Co\<NetPulse>", workingDir);
    }

    [Fact]
    public void BuildLogonTaskXml_WorksWithoutUserSidAndRejectsEmptyPath()
    {
        Assert.Throws<ArgumentException>(() => StartupTaskXmlBuilder.BuildLogonTaskXml(" "));

        var xml = StartupTaskXmlBuilder.BuildLogonTaskXml(@"C:\Program Files\NetPulse\NetPulse.exe");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Empty(doc.Descendants(ns + "UserId"));
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
    }

    [Fact]
    public void UserSettings_EnableAnimations_DefaultsToTrue()
    {
        var settings = new UserSettings();
        Assert.True(settings.EnableAnimations);
    }
}
