using System;
using System.IO;
using System.Linq;
using T3.Editor.ControlSurfaces;
using Xunit;

namespace Lib.Tests.ControlSurfaces;

public sealed class ControlSurfaceAppWindowTests
{
    [Fact]
    public void AppArgumentsWrapTheUrlInQuotes()
    {
        var arguments = ControlSurfaceAppWindow.FormatAppArguments("http://127.0.0.1:51080/");
        Assert.Equal("--app=\"http://127.0.0.1:51080/\"", arguments);
    }

    [Fact]
    public void CandidateExecutablesAreUnique()
    {
        var candidates = ControlSurfaceAppWindow.GetCandidateExecutables();

        Assert.NotEmpty(candidates);
        Assert.Equal(candidates.Count, candidates.Distinct().Count());
    }

    [Fact]
    public void WindowsCandidatesAreChromiumBrowserExecutables()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var candidates = ControlSurfaceAppWindow.GetCandidateExecutables();

        Assert.All(candidates, candidate =>
                               {
                                   Assert.True(Path.IsPathRooted(candidate), candidate);
                                   var name = Path.GetFileName(candidate);
                                   Assert.True(name is "msedge.exe" or "chrome.exe", candidate);
                               });
    }
}
