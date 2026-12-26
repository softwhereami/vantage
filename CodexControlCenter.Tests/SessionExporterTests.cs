using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class SessionExporterTests
{
    private static async IAsyncEnumerable<ActivityEvent> Events()
    {
        await Task.Yield();
        yield return new ActivityEvent("id", "session", "AgentMessage", "<script>alert(1)</script>",
            "password=exampleSecret https://user:pass@example.org Bearer abc.def", DateTimeOffset.UnixEpoch, null);
    }

    [Theory]
    [InlineData(ExportFormat.Markdown)]
    [InlineData(ExportFormat.Json)]
    [InlineData(ExportFormat.Html)]
    public async Task ExportRedactsByDefault(ExportFormat format)
    {
        using var stream = new MemoryStream();
        await SessionExporter.ExportAsync(stream, format, Events());
        var output = Encoding.UTF8.GetString(stream.ToArray());
        Assert.DoesNotContain("exampleSecret", output);
        Assert.DoesNotContain("user:pass", output);
        Assert.DoesNotContain("abc.def", output);
        if (format == ExportFormat.Json) using (JsonDocument.Parse(output)) { }
        if (format == ExportFormat.Html) Assert.DoesNotContain("<script>alert(1)</script>", output);
    }

    [Fact]
    public async Task ZipContainsThreeRedactedFormats()
    {
        using var stream = new MemoryStream();
        await SessionExporter.ExportAsync(stream, ExportFormat.Zip, _ => Events());
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        Assert.Equal(3, zip.Entries.Count);
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain("exampleSecret", await reader.ReadToEndAsync());
        }
    }

    [Fact]
    public void PreviewIsBoundedAndRedactionCanBeDisabled()
    {
        ActivityEvent[] events = [new("i", "s", "k", "title", "password=exampleSecret", DateTimeOffset.UnixEpoch, null)];
        Assert.DoesNotContain("exampleSecret", SessionExporter.Preview(events));
        Assert.Contains("exampleSecret", SessionExporter.Preview(events, redact: false));
        Assert.Equal(8, SessionExporter.Preview(events, maxCharacters: 8).Length);
    }
}
