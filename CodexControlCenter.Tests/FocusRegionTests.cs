using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class FocusRegionTests
{
    [Fact]
    public void ReverseDragClipsToOriginalPixelsAndKeepsNoteWhenMoved()
    {
        var r = FocusRegion.FromCorners(100, 50, 110, 34.1, 15.9, -5);
        Assert.Equal(new FocusRegion(15, 0, 85, 35), r);
        Assert.Equal(new FocusRegion(0, 15, 85, 35, "Read"), (r! with { Note = "Read" }).Move(-60, 30, 100, 50));
        Assert.Null(FocusRegion.FromCorners(10, 10, 11, 1, 15, 2));
        Assert.Null(FocusRegion.FromCorners(10, 10, 2.5, 1, 2.5, 7));
    }

    [Fact]
    public void PromptIncludesFileBoundsAndEscapedNote()
    {
        var region = new FocusRegion(20, 30, 60, 20, "line\n2");
        using var json = JsonDocument.Parse(FocusRegion.Describe("a.png", 200, 100, [region]));
        Assert.Equal("a.png", json.RootElement.GetProperty("filename").GetString());
        var box = json.RootElement.GetProperty("regions")[0];
        Assert.Equal(.1, box.GetProperty("normalized")[0].GetDouble());
        Assert.Equal(.2, box.GetProperty("normalized")[3].GetDouble());
        Assert.Equal(region.Note, box.GetProperty("note").GetString());
        Assert.Throws<ArgumentException>(() => FocusRegion.Describe("a", 79, 100, [region]));
        Assert.Equal("", FocusRegion.Describe("a", 1, 1, []));
    }
}
