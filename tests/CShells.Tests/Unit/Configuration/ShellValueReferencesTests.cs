using System.Text;
using System.Text.Json;
using CShells.Configuration;
using CShells.Lifecycle.Blueprints;
using Microsoft.Extensions.Configuration;

namespace CShells.Tests.Unit.Configuration;

public class ShellValueReferencesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothJsonPaths_ResolveScalarLeavesOnce_WithoutPublishingAliases(bool useSection)
    {
        const string json = """
            {
              "Values": { "Region": "west", "Count": 3, "Flag": true, "Literal": "$value:Region" },
              "Configuration": {
                "Locations": [ "$value:region", "east" ],
                "Policy": { "Retries": "$value:COUNT", "Enabled": "$value:Flag" },
                "Escaped": "$$value:Region", "Raw": "$value:Literal", "Text": "use $value:Region"
              }
            }
            """;

        var settings = useSection
            ? await new ConfigurationShellBlueprint("one", Read(json)).ComposeAsync()
            : new ShellBuilder("one").FromConfiguration(JsonSerializer.Deserialize<ShellConfig>(json)!).Build();

        var config = settings.GetConfigurationRoot();
        Assert.Equal("west", config["Locations:0"]);
        Assert.Equal("east", config["Locations:1"]);
        Assert.Equal(3, config.GetValue<int>("Policy:Retries"));
        Assert.True(config.GetValue<bool>("Policy:Enabled"));
        Assert.Equal("$value:Region", config["Escaped"]);
        Assert.Equal("$value:Region", config["Raw"]);
        Assert.Equal("use $value:Region", config["Text"]);
        Assert.False(config.GetSection("Values").Exists());
    }

    [Fact]
    public async Task AbsentValues_PreservesLegacyTokens_EmptyValuesOptsIn()
    {
        const string legacy = """{"Configuration":{"A":"$value:Missing","B":"$$value:Name"}}""";
        var settings = await new ConfigurationShellBlueprint("legacy", Read(legacy)).ComposeAsync();
        Assert.Equal("$value:Missing", settings.GetConfiguration("A"));
        Assert.Equal("$$value:Name", settings.GetConfiguration("B"));
        Assert.DoesNotContain("Values", JsonSerializer.Serialize(JsonSerializer.Deserialize<ShellConfig>(legacy)));

        var empty = Read("""{"Values":{},"Configuration":{"A":"$value:Missing"}}""");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ConfigurationShellBlueprint("empty", empty).ComposeAsync());
        Assert.Contains("Missing", error.Message);
    }

    [Theory]
    [InlineData("""{"Values":{"Bad":null}}""")]
    [InlineData("""{"Values":{"Bad":[1]}}""")]
    [InlineData("""{"Values":{"Bad":{"Nested":1}}}""")]
    [InlineData("""{"Values":{"Bad:Nested":1}}""")]
    [InlineData("""{"Values":{" ":1}}""")]
    public async Task BothJsonPaths_RejectInvalidUnusedDeclarations(string json)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ConfigurationShellBlueprint("example", Read(json)).ComposeAsync());
        Assert.Throws<InvalidOperationException>(() =>
            new ShellBuilder("example").FromConfiguration(JsonSerializer.Deserialize<ShellConfig>(json)!).Build());
    }

    [Fact]
    public void ReusedBuilder_ReevaluatesFromTheOriginalTokens()
    {
        var builder = new ShellBuilder("one").WithValue("Limit", 3)
            .WithConfiguration("Retries", "$value:Limit")
            .WithConfiguration("Text", "$$value:Limit");
        var first = builder.Build();
        var second = builder.WithValue("LIMIT", 7).Build();
        Assert.Equal(3, first.ConfigurationData["Retries"]);
        Assert.Equal(7, second.ConfigurationData["Retries"]);
        Assert.Equal("$value:Limit", second.GetConfiguration("Text"));
    }

    [Fact]
    public async Task Composition_AggregatesMissingConfigurationReferences_WithoutInspectingFeatures()
    {
        var section = Read("""
            {
              "Values": { "Private": "sensitive-value" },
              "Configuration": { "Nested": { "First": "$value:Absent" }, "Other": "$value:Missing" },
              "Features": { "Uninstalled": { "Name": "$value:Later" } }
            }
            """);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ConfigurationShellBlueprint("example", section).ComposeAsync());
        Assert.Contains("example", error.Message);
        Assert.Contains("Nested:First", error.Message);
        Assert.Contains("Absent", error.Message);
        Assert.Contains("Other", error.Message);
        Assert.Contains("Missing", error.Message);
        Assert.DoesNotContain("Later", error.Message);
        Assert.DoesNotContain("sensitive-value", error.Message);
    }

    private static IConfigurationRoot Read(string json) => new ConfigurationBuilder()
        .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
}
