using System.Text;
using System.Text.Json;
using CShells.Configuration;
using CShells.Features;
using Microsoft.Extensions.Configuration;

namespace CShells.Tests.Unit.Configuration;

public class ShellConfigurationInspectorTests
{
    [Fact]
    public void SharedLimits_AreReadableByAValidator_WithoutLosingExplicitOverrides()
    {
        var section = Read("""
            {
              "Values": { "RetryLimit": 5 },
              "Features": {
                "Orders": { "MaxRetries": "$value:RetryLimit" },
                "Inventory": { "MaxRetries": "$value:retrylimit" },
                "Customers": { "MaxRetries": 5 }
              }
            }
            """);
        var shell = new ShellBuilder(section.Key).FromConfiguration(section);
        var inspection = ShellConfigurationInspector.Inspect(shell,
            [new("Orders"), new("Inventory"), new("Customers")], catalogIsComplete: true);

        Assert.Equal("shop", inspection.ShellName);
        Assert.True(inspection.CatalogIsComplete);
        Assert.False(inspection.HostConfigurationSupplied);
        Assert.Empty(inspection.Diagnostics);
        Assert.Equal(["Inventory:MaxRetries", "Orders:MaxRetries"], inspection.GetConsumers("RETRYLIMIT").Order());
        Assert.Null(inspection.Settings["Customers:MaxRetries"].Reference);
        Assert.Equal("$value:RetryLimit", inspection.Settings["orders:maxretries"].GetAuthoredValue());
        Assert.Equal(3, inspection.BindingPreview.Count);
        Assert.All(inspection.BindingPreview.Values, setting =>
        {
            Assert.Equal(ShellSettingSource.Feature, setting.Source);
            Assert.True(int.TryParse(setting.GetValue(), out var limit));
            Assert.Equal(5, limit);
            Assert.False(setting.IsConditional);
        });
    }

    [Fact]
    public void IncompleteCatalog_DistinguishesConditionalFromDefiniteMissingReferences()
    {
        var shell = new ShellBuilder("shop").WithValue("Limit", 3)
            .WithConfiguration("WebRouting:Host", "$value:Host")
            .WithFeature("Orders", f => f.WithSetting("Count", "$value:Missing"))
            .WithFeature("Inventory", f => f.WithSetting("Count", "$value:Missing")
                .WithSetting("Limit", "$value:Limit"));

        var preliminary = ShellConfigurationInspector.Inspect(shell);
        Assert.False(preliminary.CatalogIsComplete);
        Assert.Equal(["Orders", "Inventory"], preliminary.UnknownFeatures);
        Assert.Equal("3", preliminary.BindingPreview["Inventory:Limit"].GetValue());
        Assert.True(preliminary.BindingPreview["Inventory:Limit"].IsConditional);
        Assert.Equal(2, preliminary.Diagnostics.Count(d => d.IsConditional));
        Assert.Equal(new("MissingValue", "WebRouting:Host", "Host", false),
            Assert.Single(preliminary.Diagnostics, d => !d.IsConditional));

        var partial = ShellConfigurationInspector.Inspect(shell, [new("orders")]);
        Assert.Contains(new("MissingValue", "Orders:Count", "Missing", false), partial.Diagnostics);
        Assert.Contains(new("MissingValue", "Inventory:Count", "Missing", true), partial.Diagnostics);
        Assert.Null(partial.Settings["Orders:Count"].GetValue());

        var complete = ShellConfigurationInspector.Inspect(shell, [new("orders")], catalogIsComplete: true);
        Assert.Equal(["Inventory"], complete.UnknownFeatures);
        Assert.Equal(2, complete.Diagnostics.Count);
        Assert.DoesNotContain(complete.Diagnostics, d => d.IsConditional);
        Assert.Equal("$value:Limit", complete.Settings["Inventory:Limit"].GetValue());
        Assert.DoesNotContain("Inventory:Limit", complete.BindingPreview.Keys);
    }

    [Fact]
    public void MissingDependenciesAndCycles_DoNotMaskIndependentFeatures()
    {
        var shell = new ShellBuilder("shop")
            .WithFeature("Orders", f => f.WithSetting("Limit", 2))
            .WithFeature("Inventory", f => f.WithSetting("Limit", 3))
            .WithFeature("Customers");
        ShellFeatureDescriptor[] features =
        [
            new("Orders") { Dependencies = ["Absent"] },
            new("Inventory") { Dependencies = ["Cycle"] },
            new("Cycle") { Dependencies = ["Inventory"] },
            new("Customers") { Dependencies = ["Common"] },
            new("Common")
        ];

        var partial = ShellConfigurationInspector.Inspect(shell, features);
        Assert.Contains(new("MissingDependency", "Orders", "Absent", true), partial.Diagnostics);
        Assert.True(partial.BindingPreview["Orders:Limit"].IsConditional);
        Assert.DoesNotContain("Inventory:Limit", partial.BindingPreview.Keys);
        var result = ShellConfigurationInspector.Inspect(shell, features, catalogIsComplete: true);
        Assert.Contains(new("MissingDependency", "Orders", "Absent", false), result.Diagnostics);
        Assert.Contains(new("DependencyCycle", "Inventory", null, false), result.Diagnostics);
        Assert.Equal(["Common", "Customers"], result.EnabledFeatures);
        Assert.Equal(["Common"], result.ImplicitFeatures);
        Assert.Empty(result.BindingPreview);
    }

    [Fact]
    public void PartialCatalog_RetainsKnownDependencies_AndRecognizesAnIndependentPath()
    {
        var shell = new ShellBuilder("shop").WithFeature("Orders")
            .WithConfiguration("Common:Limit", "5");
        ShellFeatureDescriptor[] catalog =
        [
            new("Orders") { Dependencies = ["Absent", "Common"] },
            new("Common")
        ];

        var result = ShellConfigurationInspector.Inspect(shell, catalog);
        Assert.Equal(["Common", "Orders"], result.EnabledFeatures);
        Assert.Equal(["Common"], result.ImplicitFeatures);
        Assert.True(result.BindingPreview["Common:Limit"].IsConditional);
        Assert.Equal("5", result.BindingPreview["Common:Limit"].GetValue());
        Assert.Equal(new("MissingDependency", "Orders", "Absent", true), Assert.Single(result.Diagnostics));

        shell.WithFeature("Common");
        var independent = ShellConfigurationInspector.Inspect(shell, catalog);
        Assert.False(independent.BindingPreview["Common:Limit"].IsConditional);
    }

    [Theory]
    [InlineData("Absent", "Orders")]
    [InlineData("Orders", "Absent")]
    public void PartialCatalog_MissingEdgeCannotHideAKnownCycle(string first, string second)
    {
        var shell = new ShellBuilder("shop").WithFeature("Orders", f => f.WithSetting("Limit", 5));
        var result = ShellConfigurationInspector.Inspect(shell, [new("Orders") { Dependencies = [first, second] }]);

        Assert.Equal(new("DependencyCycle", "Orders", null, false), Assert.Single(result.Diagnostics));
        Assert.Empty(result.EnabledFeatures);
        Assert.Empty(result.BindingPreview);
    }

    [Fact]
    public void StoredDefinition_HonorsNestedEscapesLiteralAliasesAndLegacyOptIn()
    {
        var definition = JsonSerializer.Deserialize<ShellConfig>("""
            {
              "Name": "shop",
              "Configuration": { "Orders": { "Mode": "$value:Old" } },
              "Features": [ { "Name": "Orders", "Settings": {
                "Mode": "$value:Mode", "Regions": [ "$value:Region", "$$value:Region" ]
              } } ]
            }
            """)!;
        var shell = new ShellBuilder(definition.Name).FromConfiguration(definition);
        var literal = ShellConfigurationInspector.Inspect(shell);
        Assert.Null(literal.Settings["Orders:Mode"].Reference);
        Assert.Equal("$$value:Region", literal.Settings["Orders:Regions:1"].GetValue());

        var defaults = new ShellBuilder("shop").WithValue("Mode", "$value:Region").WithValue("region", "west");
        var result = ShellConfigurationInspector.Inspect(shell, defaults: defaults);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.GetConsumers("Old"));
        Assert.Equal("$value:Region", result.Settings["Orders:Mode"].GetValue());
        Assert.Equal("west", result.Settings["Orders:Regions:0"].GetValue());
        Assert.Equal("$value:Region", result.Settings["Orders:Regions:1"].GetValue());
        Assert.Equal(["Orders:Regions:0"], result.GetConsumers("Region"));
    }

    [Fact]
    public void ReloadDuringInspection_RefusesMixedHostSettings()
    {
        var host = new ConfigurationBuilder().Build();
        IEnumerable<ShellFeatureDescriptor> ReadCatalog()
        {
            host.Reload();
            yield return new("Orders");
        }

        var shell = new ShellBuilder("shop").WithFeature("Orders");
        var error = Assert.Throws<InvalidOperationException>(() =>
            ShellConfigurationInspector.Inspect(shell, ReadCatalog(), hostConfiguration: host));
        Assert.Contains("Host configuration changed", error.Message);
    }

    [Fact]
    public void Results_AreDetachedAndValueAccessIsExplicit()
    {
        const string secret = "sentinel-sensitive-text";
        var shell = new ShellBuilder("shop").WithValue("Token", secret)
            .WithConfiguration("Other", secret)
            .WithFeature("Orders", f => f.WithSetting("ApiKey", "$value:Token").WithSetting("Count", "$value:Missing"))
            .WithFeature("Inventory");
        var host = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Inventory:Key"] = secret, ["Unrelated:Key"] = secret
        }).Build();

        var result = ShellConfigurationInspector.Inspect(shell, hostConfiguration: host);
        host["Inventory:Key"] = "new";
        shell.WithValue("Token", "new").WithConfiguration("Other", "new").WithFeature("New");
        Assert.DoesNotContain("New", result.RequestedFeatures);
        Assert.Equal(secret, result.Settings["Orders:ApiKey"].GetValue());
        Assert.Equal(secret, result.Settings["Other"].GetAuthoredValue());
        Assert.Equal(secret, result.BindingPreview["Inventory:Key"].GetValue());
        Assert.DoesNotContain("Unrelated:Key", result.BindingPreview.Keys);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(result, new JsonSerializerOptions { IncludeFields = true }));
        Assert.DoesNotContain(secret, result.ToString());
        Assert.DoesNotContain(secret, Assert.Single(result.Diagnostics).ToString());
        Assert.All(result.Settings.Values.Concat(result.BindingPreview.Values), entry => Assert.DoesNotContain(secret, entry.ToString()));
    }

    private static IConfigurationSection Read(string shell) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes("""{"shop":""" + shell + "}")))
            .Build().GetSection("shop");
}
