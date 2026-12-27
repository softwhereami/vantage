using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class ImageInputTests
{
    [Fact]
    public void ModelListRequiresExplicitImageCapability()
    {
        using var json = JsonDocument.Parse("""
            {"data":[
                {"model":"image","inputModalities":["text","image"],"displayName":"Vision","supportedReasoningEfforts":[]},
                {"model":"text","inputModalities":["text"],"displayName":"Text","supportedReasoningEfforts":[]},
                {"model":"unknown","displayName":"Unknown","supportedReasoningEfforts":[]},
                {"model":"hidden","inputModalities":["image"],"hidden":true}
            ]}
            """);
        var models = CodexAppServerConnection.ParseModels(json.RootElement);
        Assert.Equal("Vision", models[0].DisplayLabel);
        Assert.Collection(models,
            model => Assert.True(model.SupportsImages),
            model => Assert.False(model.SupportsImages),
            model => Assert.False(model.SupportsImages));
    }

    [Fact]
    public void TurnInputUsesNativeLocalImageItemsAndSupportsImageOnly()
    {
        const string imagePath = @"C:\Fixture Project\draft.png";
        var mixed = JsonSerializer.SerializeToElement(CodexAppServerConnection.BuildTurnInput("Review this", null, [imagePath]));
        Assert.Equal("text", mixed[0].GetProperty("type").GetString());
        Assert.Equal("localImage", mixed[1].GetProperty("type").GetString());
        Assert.Equal(imagePath, mixed[1].GetProperty("path").GetString());
        var imageOnly = JsonSerializer.SerializeToElement(CodexAppServerConnection.BuildTurnInput("", null, [imagePath]));
        Assert.Equal(1, imageOnly.GetArrayLength());
        Assert.Equal("localImage", imageOnly[0].GetProperty("type").GetString());
        var textOnly = JsonSerializer.SerializeToElement(CodexAppServerConnection.BuildTurnInput("Review this", null));
        Assert.Equal(1, textOnly.GetArrayLength());
    }
}
