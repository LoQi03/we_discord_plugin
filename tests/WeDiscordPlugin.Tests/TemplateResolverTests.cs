using System.Text.Json;

namespace WeDiscordPlugin.Tests;

public class TemplateResolverTests
{
    private static readonly Dictionary<string, object?> Variables = new()
    {
        ["env"] = new Dictionary<string, object?> { ["Secret"] = "s3cr3t" },
        ["properties"] = new Dictionary<string, object?> { ["scope"] = "prod" },
        ["node-1"] = new Dictionary<string, object?> { ["result"] = "from node" },
        ["items"] = new List<object?> { "a", "b" },
        ["flag"] = true,
        ["price"] = 1.5,
        ["doc"] = JsonDocument.Parse("""{"user":{"tags":["x","y"]}}""").RootElement,
    };

    private static readonly Dictionary<string, object?> Inputs = new() { ["name"] = "Anna" };

    [Theory]
    [InlineData("{{env.Secret}}", "s3cr3t")]
    [InlineData("{{properties.scope}}", "prod")]
    [InlineData("{{nodes.node-1.result}}", "from node")]
    [InlineData("{{variables.items[1]}}", "b")]
    [InlineData("{{inputs.name}} / {{prev.name}} / {{name}}", "Anna / Anna / Anna")]
    [InlineData("{{flag}} {{price}}", "true 1.5")]
    [InlineData("{{doc.user.tags[0]}}", "x")]
    [InlineData("{{missing}}|{{env.Missing}}", "|")]
    [InlineData("no placeholders", "no placeholders")]
    public void Resolves(string template, string expected) =>
        Assert.Equal(expected, TemplateResolver.Resolve(template, Variables, Inputs));
}
