using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class VideoFocusTests
{
    [Fact]
    public void FingerprintDetectsReplacementWithSameSizeAndTimestamp()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "clip.mp4");
            File.WriteAllText(path, "original");
            var info = new FileInfo(path);
            var stamp = info.LastWriteTimeUtc;
            var hash = VideoFocusSelection.Fingerprint(path, info.Length, stamp);
            File.WriteAllText(path, "replaced");
            File.SetLastWriteTimeUtc(path, stamp);
            Assert.NotEqual(hash, VideoFocusSelection.Fingerprint(path, info.Length, stamp));
            Assert.Throws<IOException>(() => VideoFocusSelection.Fingerprint(path, info.Length + 1, stamp));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ReferencePreservesExactRangeAndMakesTransportExplicit()
    {
        var video = new VideoFocusSelection(@"C:\work\sample.mp4", 100, DateTime.UnixEpoch, 7.25, .125, 5.75, "Watch \"this\"");
        var description = video.Describe();
        Assert.Contains("not attached or transmitted", description);
        using var json = JsonDocument.Parse(description[(description.IndexOf('{'))..]);
        Assert.Equal(.125, json.RootElement.GetProperty("start_seconds").GetDouble());
        Assert.Equal(5.75, json.RootElement.GetProperty("end_seconds").GetDouble());
        Assert.Equal(video.Note, json.RootElement.GetProperty("note").GetString());
        var entry = ContextEntry.Attach("video", description, "selected") with { Video = video };
        var roundtrip = JsonSerializer.Deserialize<ContextEntry>(JsonSerializer.Serialize(entry));
        Assert.Equal(video, roundtrip?.Video);
        Assert.Contains("not attached or transmitted", ContextEngine.Prepare("Look", [entry]).OutboundText);
    }

    [Fact]
    public void StaticBoxesUseOriginalPixelsAndOnlySendFilename()
    {
        var video = new VideoFocusSelection(@"C:\private\movie.mp4", 10,DateTime.UnixEpoch,10,0,10,"note",
            400,200,[new(100,50,100,50)]);
        var text = video.Describe();
        Assert.DoesNotContain("private",text);
        Assert.Contains("0.25",text);
        Assert.Contains("static rectangle",text);
        Assert.Contains("timestamp",(video with {StartSeconds = 10}).Describe());
        Assert.Throws<ArgumentException>(() => (video with {PixelHeight = 40}).Describe());
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(4, 3)]
    [InlineData(0, 8)]
    public void InvalidRangesAreRejected(double start, double end)
    {
        var video = new VideoFocusSelection("movie.mp4", 1, DateTime.UnixEpoch, 7, start, end, "");
        Assert.Throws<ArgumentException>(() => video.Describe());
    }
}
