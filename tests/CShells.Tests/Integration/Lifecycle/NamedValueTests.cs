using System.Globalization;
using System.Text;
using System.Text.Json;
using CShells.AspNetCore.Extensions;
using CShells.AspNetCore.Routing;
using CShells.Configuration;
using CShells.DependencyInjection;
using CShells.Features;
using CShells.Lifecycle;
using CShells.Providers.FluentStorage;
using FluentStorage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CShells.Tests.Integration.Lifecycle;

public class NamedValueTests
{
    [Fact]
    public async Task Inspection_MatchesThePreparationInput_WithoutInvokingTheHostOrChangingTheBuilder()
    {
        static void Defaults(ShellBuilder builder) => builder
            .WithValue("Limit", 2)
            .WithConfiguration("WebRouting:Path", "$value:Route")
            .WithFeature("CommonFeature", f => f.WithSetting("Reset", "$value:Missing"))
            .WithFeature("DisabledConsumer", f => f.WithSetting("Ignored", "$value:Missing"));

        var config = Read("""
            {
              "Values": { "Limit": 4, "Route": "/shop" },
              "Configuration": { "ValueConsumer": { "Count": "$value:Shadowed" } },
              "Features": {
                "CommonFeature": true, "DisabledConsumer": false,
                "ValueConsumer": { "Count": "$value:Limit", "Policy": { "Retries": "$value:Override" } },
                "Uninstalled": { "Text": "$value:Unknown" }
              }
            }
            """, new() { ["CShells:Shells:shop:Features:ValueConsumer:Policy:Retries"] = "9" });
        var defaults = new ShellBuilder("shop");
        Defaults(defaults);
        var input = new ShellBuilder("shop").FromConfiguration(config.GetSection("CShells:Shells:shop"));
        var probe = new Probe();
        await using var host = Build(b => b.ConfigureAllShells(Defaults).WithConfigurationProvider(config), probe);
        var catalog = await host.GetRequiredService<IRuntimeFeatureCatalog>().GetSnapshotAsync();
        var inspection = ShellConfigurationInspector.Inspect(input, catalog.FeatureDescriptors,
            catalogIsComplete: true, defaults: defaults);
        Assert.Empty(inspection.Diagnostics);
        Assert.Empty(probe.Calls);
        Assert.Equal(ShellSettingSource.Configuration, inspection.Settings["WebRouting:Path"].Source);
        Assert.Equal("9", inspection.Settings["ValueConsumer:Policy:Retries"].GetAuthoredValue());
        Assert.Equal("$value:Limit", input.Build().ConfigurationData["ValueConsumer:Count"]);

        var active = await host.GetRequiredService<IShellRegistry>().ActivateAsync("shop");
        var context = Assert.Single(probe.Calls);
        Assert.Equal(context.RequestedFeatureIds, inspection.RequestedFeatures);
        Assert.Equal(context.EnabledFeatureIds, inspection.EnabledFeatures);
        Assert.Equal(context.ImplicitFeatureIds, inspection.ImplicitFeatures);
        Assert.Equal(context.DisabledFeatureIds, inspection.DisabledFeatures);
        Assert.Equal(context.UnknownFeatureIds, inspection.UnknownFeatures);
        Assert.Equal(context.ConfigurationData.Count, inspection.Settings.Count);
        foreach (var (key, value) in context.ConfigurationData)
            Assert.Equal(value, inspection.Settings[key].GetValue());
        Assert.Equal("4", inspection.BindingPreview["ValueConsumer:Count"].GetValue());
        Assert.Equal(8, active.ServiceProvider.GetRequiredService<Observed>().Direct);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 7)]
    public async Task Inspection_PreviewsTheSameWholeSectionAsTheBinder(bool supplySection, int expected)
    {
        var root = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ValueConsumer:Count"] = "7",
            ["ValueConsumer:Policy:Retries"] = "3"
        }).Build();
        void Configure(ShellBuilder builder)
        {
            builder.WithFeature("ValueConsumer");
            if (supplySection)
                builder.WithConfiguration("ValueConsumer:Enabled", "true");
        }

        var input = new ShellBuilder("shop");
        Configure(input);
        await using var host = ShellRegistryActivateTests.BuildHost(
            b => b.WithAssemblyContaining<NamedValueTests>().AddShell("shop", Configure),
            services => services.AddSingleton<IConfiguration>(root));
        var catalog = await host.GetRequiredService<IRuntimeFeatureCatalog>().GetSnapshotAsync();
        var inspection = ShellConfigurationInspector.Inspect(input, catalog.FeatureDescriptors, true, root);
        Assert.True(inspection.HostConfigurationSupplied);
        Assert.DoesNotContain("ValueConsumer:Count", inspection.Settings.Keys);
        if (supplySection)
            Assert.DoesNotContain("ValueConsumer:Count", inspection.BindingPreview.Keys);
        else
        {
            Assert.Equal(ShellSettingSource.Host, inspection.BindingPreview["ValueConsumer:Count"].Source);
            Assert.Equal("7", inspection.BindingPreview["ValueConsumer:Count"].GetValue());
            Assert.Equal("3", inspection.BindingPreview["ValueConsumer:Policy:Retries"].GetValue());
        }

        var active = await host.GetRequiredService<IShellRegistry>().ActivateAsync("shop");
        Assert.Equal(expected, active.ServiceProvider.GetRequiredService<Observed>().Direct);
    }

    [Fact]
    public async Task LayeredSettings_RouteBeforeActivation_ThenPrepareEffectiveFeaturesOnly()
    {
        var config = Read("""
            {
              "Values": { "Limit": 3, "Flag": true, "Literal": "$value:Limit" },
              "Configuration": {
                "WebRouting": { "Host": "$value:Host" },
                "ValueConsumer": { "Count": "$value:Shadowed" }
              },
              "Features": {
                "ValueConsumer": {
                  "Count": "$value:Limit", "Enabled": "$value:Flag", "Text": "$value:Literal",
                  "Regions": ["$value:Host", "$$value:Host"],
                  "Policy": { "Retries": "$value:LIMIT" }, "Override": "$value:Missing"
                },
                "Uninstalled": { "Text": "$value:Unknown" },
                "DisabledConsumer": false, "CommonFeature": true
              }
            }
            """, new Dictionary<string, string?>
        {
            ["CShells:Shells:shop:Values:Limit"] = "6",
            ["CShells:Shells:shop:Features:ValueConsumer:Override"] = "11"
        });
        var preparer = new Probe();
        await using var host = Build(builder => builder
            .ConfigureAllShells(shell => shell
                .WithValue("Limit", 2).WithValue("Host", "shop.example.org")
                .WithConfiguration("DefaultLimit", "$value:Limit")
                .WithConfiguration("ValueConsumer:Count", "$value:AnotherShadowed")
                .WithFeature("CommonFeature", f => f.WithSetting("Reset", "$value:Missing"))
                .WithFeature("DisabledConsumer", f => f.WithSetting("Ignored", "$value:Missing")))
            .WithConfigurationProvider(config), preparer);
        var registry = host.GetRequiredService<IShellRegistry>();
        var routes = new DefaultShellRouteIndex(host.GetRequiredService<IShellBlueprintProvider>());
        var match = await routes.TryMatchAsync(new ShellRouteCriteria(null, false, "shop.example.org", null, null, null, null));
        Assert.Equal("shop", match?.ShellId.Name);
        Assert.Null(registry.GetActive("shop"));
        Assert.Empty(preparer.Calls);

        var shell = await registry.ActivateAsync("shop");
        var context = Assert.Single(preparer.Calls);
        Assert.Contains("ValueDependency", context.ImplicitFeatureIds);
        Assert.Contains("Uninstalled", context.UnknownFeatureIds);
        Assert.Equal("$value:Unknown", context.ConfigurationData["Uninstalled:Text"]);
        Assert.False(context.ConfigurationData.ContainsKey("CommonFeature:Reset"));
        Assert.False(context.ConfigurationData.ContainsKey("DisabledConsumer:Ignored"));
        Assert.Equal("6", context.ConfigurationData["DefaultLimit"]);
        Assert.Equal("6", context.ConfigurationData["ValueConsumer:Count"]);
        Assert.Equal("11", context.ConfigurationData["ValueConsumer:Override"]);
        Assert.DoesNotContain(context.ConfigurationData.Keys, key => key.StartsWith("Values:"));
        var result = shell.ServiceProvider.GetRequiredService<Observed>();
        Assert.Equal(8, result.Direct);
        Assert.Equal(8, result.Options.Count);
        Assert.True(result.Options.Enabled);
        Assert.Equal(6, result.Options.Policy.Retries);
        Assert.Equal(["shop.example.org", "$value:Host"], result.Options.Regions);
        Assert.Equal("$value:Limit", result.Options.Text);
    }

    [Fact]
    public async Task CodeFirst_MergesAliasesByName_IsolatesShells_AndHonorsConfigurators()
    {
        await using var host = Build(builder => builder.ConfigureAllShells(shell => shell
                .WithValue("Limit", 3).WithValue("Shared", "base")
                .WithConfiguration("Copy", "$value:Limit")
                .WithFeature("ValueConsumer", f => f.WithSetting("Count", "$value:Limit").WithSetting("Text", "$value:Shared")))
            .AddShell("a", shell => shell.WithValue("LIMIT", 7).WithFeature<ValueConsumer>(f => f.Count = 9))
            .AddShell("b", shell => shell.WithConfiguration("Copy", 10)));
        var registry = host.GetRequiredService<IShellRegistry>();
        var shells = await Task.WhenAll(registry.ActivateAsync("a"), registry.ActivateAsync("b"));
        var a = shells[0].ServiceProvider.GetRequiredService<Observed>();
        var b = shells[1].ServiceProvider.GetRequiredService<Observed>();
        Assert.Equal(9, a.Direct);
        Assert.Equal(7, a.Options.Count);
        Assert.Equal("base", a.Options.Text);
        Assert.Equal(3, b.Direct);
        Assert.Equal(3, b.Options.Count);
        Assert.Equal(7, shells[0].ServiceProvider.GetRequiredService<ShellSettings>().ConfigurationData["Copy"]);
        Assert.Equal(10, shells[1].ServiceProvider.GetRequiredService<ShellSettings>().ConfigurationData["Copy"]);
    }

    [Fact]
    public async Task CodeFirstCollections_AllowOverridingIndividualLeavesBeforeResolution()
    {
        await using var host = Build(builder => builder.ConfigureAllShells(shell => shell
                .WithValue("Region", "west")
                .WithFeature("ValueConsumer", f => f.WithSetting("Regions", new[] { "$value:Region", "$value:Discarded" })))
            .AddShell("shop", shell => shell
                .WithConfiguration("Routing", new Dictionary<string, object> { ["Regions"] = new[] { "$value:Region" } })
                .WithFeature("ValueConsumer", f => f.WithSetting("Regions:1", "east"))));
        var active = await host.GetRequiredService<IShellRegistry>().ActivateAsync("shop");
        Assert.Equal(["west", "east"], active.ServiceProvider.GetRequiredService<Observed>().Options.Regions);
        Assert.Equal("west", active.ServiceProvider.GetRequiredService<ShellSettings>().GetConfiguration("Routing:Regions:0"));
    }

    [Fact]
    public async Task ExplicitLeaves_KeepTheirValueAndResolutionStageWithinTheSameLayer()
    {
        await using var host = Build(b => b.AddShell("shop", shell => shell
            .WithValue("Region", "north")
            .WithConfiguration("Locations", new[] { "$value:Missing" })
            .WithConfiguration("locations:0", "east")
            .WithConfiguration("Uninstalled:Names", new[] { "$value:Missing" })
            .WithFeature("Uninstalled", f => f.WithSetting("Names:0", "$value:Deferred"))
            .WithFeature("ValueConsumer", f => f.WithSetting("Regions", new[] { "$value:Missing", "$value:Region" })
                .WithSetting("Regions:0", "west"))));
        var active = await host.GetRequiredService<IShellRegistry>().ActivateAsync("shop");
        var settings = active.ServiceProvider.GetRequiredService<ShellSettings>();
        Assert.Equal("east", settings.GetConfiguration("Locations:0"));
        Assert.Equal("$value:Deferred", settings.GetConfiguration("Uninstalled:Names:0"));
        Assert.Equal(["west", "north"], active.ServiceProvider.GetRequiredService<Observed>().Options.Regions);
    }

    [Fact]
    public async Task FractionalValues_UseInvariantTextForPreparationAndBinding()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var probe = new Probe();
            await using var host = Build(b => b.AddShell("shop", shell => shell
                .WithValue("Fraction", 1.5m)
                .WithConfiguration("Rate", "$value:Fraction")
                .WithFeature("ValueConsumer", f => f.WithSetting("Rate", "$value:Fraction"))), probe);
            var active = await host.GetRequiredService<IShellRegistry>().ActivateAsync("shop");
            Assert.Equal("1.5", Assert.Single(probe.Calls).ConfigurationData["ValueConsumer:Rate"]);
            Assert.Equal(1.5m, active.ServiceProvider.GetRequiredService<Observed>().Options.Rate);
            Assert.Equal(1.5m, active.ServiceProvider.GetRequiredService<ShellSettings>().GetConfigurationRoot().GetValue<decimal>("Rate"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task CustomBlueprint_CanReuseAComposedSnapshot_WithoutExpandingLiteralsTwice()
    {
        var settings = new ShellBuilder("shop").WithValue("Limit", 4)
            .WithConfiguration("Escaped", "$$value:Limit")
            .WithFeature("ValueConsumer", f => f.WithSetting("Count", "$value:Limit"))
            .Build();
        await using var host = Build(b => b.ConfigureAllShells(shell => shell.WithValue("Limit", 9))
            .AddBlueprint(new ExistingBlueprint(settings)));
        var registry = host.GetRequiredService<IShellRegistry>();
        var active = await registry.ActivateAsync("shop");
        Assert.Equal(4, active.ServiceProvider.GetRequiredService<Observed>().Direct);
        Assert.Equal("$value:Limit", active.ServiceProvider.GetRequiredService<ShellSettings>().GetConfiguration("Escaped"));
        var next = await registry.ReloadAsync("shop");
        Assert.Null(next.Error);
        Assert.Equal(4, next.NewShell!.ServiceProvider.GetRequiredService<Observed>().Direct);
        Assert.Equal("$value:Limit", settings.GetConfiguration("ValueConsumer:Count"));
    }

    private sealed class ExistingBlueprint(ShellSettings settings) : IShellBlueprint
    {
        public string Name => settings.Id.Name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();
        public Task<ShellSettings> ComposeAsync(CancellationToken cancellationToken = default) => Task.FromResult(settings);
    }

    [Fact]
    public async Task BrokenReload_AggregatesActiveReferencesBeforePreparation_AndRetainsActiveGeneration()
    {
        var config = Read("""
            { "Values": { "Limit": 3, "Other": "sensitive-value" },
              "Features": { "ValueConsumer": { "Count": "$value:Limit", "Text": "$value:Other" } } }
            """);
        var preparer = new Probe();
        await using var host = Build(b => b.WithConfigurationProvider(config), preparer);
        var registry = host.GetRequiredService<IShellRegistry>();
        var old = await registry.ActivateAsync("shop");
        config["CShells:Shells:shop:Features:ValueConsumer:Count"] = "$value:Absent";
        config["CShells:Shells:shop:Features:ValueConsumer:Text"] = "$value:Missing";
        var failed = await registry.ReloadAsync("shop");
        var error = Assert.IsType<InvalidOperationException>(failed.Error);
        Assert.Contains("shop", error.Message);
        Assert.Contains("ValueConsumer:Count", error.Message);
        Assert.Contains("Absent", error.Message);
        Assert.Contains("ValueConsumer:Text", error.Message);
        Assert.Contains("Missing", error.Message);
        Assert.DoesNotContain("sensitive-value", error.Message);
        Assert.Single(preparer.Calls);
        Assert.Same(old, registry.GetActive("shop"));
        config["CShells:Shells:shop:Values:Absent"] = "12";
        config["CShells:Shells:shop:Values:Missing"] = "updated";
        var reloaded = await registry.ReloadAsync("shop");
        Assert.Null(reloaded.Error);
        Assert.Equal("12", preparer.Calls.Last().ConfigurationData["ValueConsumer:Count"]);
        Assert.Equal("updated", reloaded.NewShell!.ServiceProvider.GetRequiredService<Observed>().Options.Text);
    }

    [Fact]
    public async Task FluentStorage_FailedCompositionKeepsOnlyTheActiveGenerationsRoutes()
    {
        using var storage = StorageFactory.Blobs.InMemory();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IShellSettingsPreparer>(new RoutePatch());
        services.AddCShellsAspNetCore(b => b.WithFluentStorageBlueprints(storage));
        await using var host = services.BuildServiceProvider();
        var registry = host.GetRequiredService<IShellRegistry>();
        var store = host.GetRequiredService<IShellConfigStore>();
        var routes = host.GetRequiredService<IShellRouteIndex>();
        var path = new ShellRouteCriteria("shop", false, null, null, null, null, null);
        var byHost = path with { PathFirstSegment = null, Host = "shop.example.org" };
        var definition = JsonSerializer.Deserialize<ShellConfig>("""
            { "Name":"shop", "Values":{"Path":"shop"},
              "Configuration":{"WebRouting":{"Path":"$value:Path","Host":"shop.example.org"}} }
            """)!;
        await store.CreateConfigAsync(definition);
        var active = await registry.ActivateAsync("shop");
        definition.Configuration["Unrelated"] = "$value:Missing";
        await store.UpdateConfigAsync(definition);
        Assert.NotNull((await registry.ReloadAsync("shop")).Error);
        Assert.Same(active, registry.GetActive("shop"));
        // Even a cold index must see the original composed route, before host preparation.
        Assert.Equal("shop", (await routes.TryMatchAsync(path))?.ShellId.Name);
        Assert.Equal("shop", (await routes.TryMatchAsync(byHost))?.ShellId.Name);

        await (await registry.DrainAsync(active)).WaitAsync();
        Assert.Null(registry.GetActive("shop"));
        Assert.Null(await routes.TryMatchAsync(path));
    }

    private sealed class RoutePatch : IShellSettingsPreparer
    {
        public Task<ShellSettingsPreparationResult> PrepareAsync(ShellSettingsPreparationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ShellSettingsPreparationResult(new Dictionary<string, string?> { ["WebRouting:Path"] = "patched" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FluentStorage_DisablesAndResetsFeaturesWithOrWithoutValues(bool declare)
    {
        using var storage = StorageFactory.Blobs.InMemory();
        var store = new FluentStorageShellBlueprintProvider(storage);
        var definition = JsonSerializer.Deserialize<ShellConfig>("""
            { "Name":"shop", "Features":{"Optional":false,"CommonFeature":true},
              "Configuration":{"Text":"$value:Region"} }
            """)!;
        if (declare)
            definition.Values = new() { ["Region"] = "north" };
        await store.CreateConfigAsync(definition);
        var settings = await (await store.GetAsync("shop"))!.Blueprint.ComposeAsync();
        Assert.Contains("Optional", settings.DisabledFeatures);
        Assert.DoesNotContain("Optional", settings.EnabledFeatures);
        Assert.Contains("CommonFeature", settings.FeatureSettingResets);
        Assert.Equal(declare ? "north" : "$value:Region", settings.GetConfiguration("Text"));
    }

    [Theory]
    [InlineData("""{"F":{"Big":18446744073709551615,"Fraction":0.1234567890123456789012345678}}""")]
    [InlineData("""[{"Name":"F","Big":18446744073709551615,"Fraction":0.1234567890123456789012345678}]""")]
    public async Task FluentStorage_UnrelatedEditsPreserveAuthoredNumbers(string features)
    {
        using var storage = StorageFactory.Blobs.InMemory();
        var store = new FluentStorageShellBlueprintProvider(storage);
        var definition = JsonSerializer.Deserialize<ShellConfig>($$"""
            { "Name":"shop", "Values":{"Amount":0.1234567890123456789012345678},
              "Configuration":{"Copy":"$value:Amount","Inline":0.1234567890123456789012345678},
              "Features":{{features}} }
            """)!;
        await store.CreateConfigAsync(definition);
        var edited = (await store.ReadConfigAsync("shop"))!;
        edited.Configuration["Other"] = "changed";
        await store.UpdateConfigAsync(edited);
        var saved = (await store.ReadConfigAsync("shop"))!;
        var feature = Assert.Single(saved.Features);
        Assert.Equal("18446744073709551615", JsonSerializer.Serialize(feature.Settings["Big"]));
        Assert.Equal("0.1234567890123456789012345678", JsonSerializer.Serialize(feature.Settings["Fraction"]));
        var settings = await (await store.GetAsync("shop"))!.Blueprint.ComposeAsync();
        Assert.Equal("0.1234567890123456789012345678", settings.GetConfiguration("Inline"));
        Assert.Equal(settings.GetConfiguration("Inline"), settings.GetConfiguration("Copy"));
    }

    [Fact]
    public async Task FluentStorage_RejectsStaleLegacyWritesAndNormalizedDuplicatesWithoutReplacingDefinition()
    {
        using var storage = StorageFactory.Blobs.InMemory();
        var manager = new FluentStorageShellBlueprintProvider(storage);
        var store = new FluentStorageShellBlueprintProvider(storage);
        var legacy = new ShellBuilder("shop").WithConfiguration("Count", 1).Build();
        await manager.CreateAsync(legacy);
        var named = JsonSerializer.Deserialize<ShellConfig>("""
            { "Name":"shop", "Values":{"Limit":3}, "Features":{"Orders":{"Count":"$value:Limit"}} }
            """)!;
        await store.UpdateConfigAsync(named);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UpdateAsync(legacy));
        Assert.Contains(nameof(IShellConfigStore), error.Message);
        named.Features.Add(FeatureEntry.FromName(" orders "));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateConfigAsync(named));
        var saved = (await store.ReadConfigAsync("shop"))!;
        Assert.Equal("3", saved.Values!["Limit"]?.ToString());
        Assert.Equal("$value:Limit", Assert.Single(saved.Features).Settings["Count"]);
    }

    [Fact]
    public async Task FluentStorage_LegacySettingsStayLiteral_AndHostValuesOptInWithoutALocalMap()
    {
        using var storage = StorageFactory.Blobs.InMemory();
        var provider = new FluentStorageShellBlueprintProvider(storage);
        var plain = new ShellBuilder("legacy").WithConfiguration("Literal", "$value:Limit").Build();
        await provider.CreateAsync(plain);
        var blueprint = (await provider.GetAsync("legacy"))!.Blueprint;
        Assert.Equal("$value:Limit", (await blueprint.ComposeAsync()).GetConfiguration("Literal"));
        plain.SetConfiguration("Other", 7);
        await provider.UpdateAsync(plain);
        Assert.Equal("7", (await blueprint.ComposeAsync()).ConfigurationData["Other"]);

        await provider.CreateConfigAsync(JsonSerializer.Deserialize<ShellConfig>("""
            { "Name":"shop", "Features":{"ValueConsumer":{"Policy":{"Retries":"$value:Limit"}}} }
            """)!);
        // Legacy blobs project nested settings as a single string. A ShellConfig describes the authored tree.
        var stored = (await provider.GetAsync("shop"))!.Blueprint;
        var legacy = await stored.ComposeAsync();
        Assert.Contains("ValueConsumer:Policy", legacy.ConfigurationData.Keys);
        Assert.DoesNotContain("ValueConsumer:Policy:Retries", legacy.ConfigurationData.Keys);
        var authored = new ShellBuilder("shop").FromConfiguration((await provider.ReadConfigAsync("shop"))!);
        var preview = ShellConfigurationInspector.Inspect(authored, defaults: new ShellBuilder("shop").WithValue("Limit", 6));
        Assert.Equal("6", preview.BindingPreview["ValueConsumer:Policy:Retries"].GetValue());

        await using var host = Build(b => b.ConfigureAllShells(s => s.WithValue("Limit", 6))
            .WithFluentStorageBlueprints(storage));
        var active = await host.GetRequiredService<IShellRegistry>().ActivateAsync("shop");
        Assert.Equal(6, active.ServiceProvider.GetRequiredService<Observed>().Options.Policy.Retries);
    }

    [Fact]
    public async Task FluentStorage_RoundTripsAuthoredReferencesAndExplicitOverrides_WithoutPersistingHostChanges()
    {
        using var storage = StorageFactory.Blobs.InMemory();
        var probe = new Probe();
        await using var host = Build(b => b
            .ConfigureAllShells(shell => shell.WithValue("Host", "store.example.org"))
            .WithFluentStorageBlueprints(storage), probe);
        var store = host.GetRequiredService<IShellConfigStore>();
        var registry = host.GetRequiredService<IShellRegistry>();
        var config = JsonSerializer.Deserialize<ShellConfig>("""
            {
              "Name": "shop", "Values": { "Limit": 3 },
              "Configuration": { "WebRouting": { "Host": "$value:Host" } },
              "Features": {
                "ValueConsumer": { "Count": "$value:Limit", "Policy": { "Retries": "$value:Limit" },
                                   "Regions": [ "$value:Host" ] },
                "DisabledConsumer": false, "CommonFeature": true
              }
            }
            """)!;
        Assert.Null(await store.ReadConfigAsync("shop"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateConfigAsync(config));
        await store.CreateConfigAsync(config);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateConfigAsync(config));
        var active = await registry.ActivateAsync("shop");
        var initial = active.ServiceProvider.GetRequiredService<Observed>();
        Assert.Equal(8, initial.Direct);
        Assert.Equal(3, initial.Options.Policy.Retries);
        Assert.Equal("store.example.org", Assert.Single(initial.Options.Regions));
        var manager = host.GetRequiredService<IShellBlueprintManager>();
        var prepared = active.ServiceProvider.GetRequiredService<ShellSettings>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UpdateAsync(prepared));
        Assert.Contains(nameof(IShellConfigStore), error.Message);

        var definition = (await store.ReadConfigAsync("shop"))!;
        var feature = definition.Features.Single(f => f.Name == "ValueConsumer");
        Assert.Equal("$value:Limit", feature.Settings["Count"]);
        Assert.True(definition.Features.Single(f => f.Name == "CommonFeature").ResetsSettings);
        Assert.False(definition.Features.Single(f => f.Name == "DisabledConsumer").IsEnabled);
        // Even a literal equal to the old effective value must break the reference.
        feature.Settings["Count"] = 3;
        definition.Values!["LIMIT"] = 9;
        Assert.Single(definition.Values);
        await store.UpdateConfigAsync(definition);
        var reloaded = await registry.ReloadAsync("shop");
        Assert.Null(reloaded.Error);
        Assert.Equal("3", probe.Calls.Last().ConfigurationData["ValueConsumer:Count"]);
        Assert.Equal(9, reloaded.NewShell!.ServiceProvider.GetRequiredService<Observed>().Options.Policy.Retries);
        var saved = (await store.ReadConfigAsync("shop"))!;
        Assert.Equal(3, saved.Features.Single(f => f.Name == "ValueConsumer").Settings["Count"]);
        Assert.Contains("$value:Limit", JsonSerializer.Serialize(saved));
        Assert.DoesNotContain("store.example.org", JsonSerializer.Serialize(saved));
    }

    [Theory]
    [InlineData("three")]
    [InlineData("13")]
    public async Task DirectAndOptionsBinding_MatchInlineConversionBehavior(string input)
    {
        await using var host = Build(b => b
            .AddShell("inline", shell => shell.WithFeature("ValueConsumer", f => f.WithSetting("Count", input)))
            .AddShell("alias", shell => shell.WithValue("Limit", input)
                .WithFeature("ValueConsumer", f => f.WithSetting("Count", "$value:Limit"))));
        var registry = host.GetRequiredService<IShellRegistry>();
        var inline = (await registry.ActivateAsync("inline")).ServiceProvider.GetRequiredService<Observed>();
        var alias = (await registry.ActivateAsync("alias")).ServiceProvider.GetRequiredService<Observed>();
        Assert.Equal(inline.Direct, alias.Direct);
        Assert.Equal(inline.Options.Count, alias.Options.Count);
    }

    private static ServiceProvider Build(Action<CShellsBuilder> configure, Probe? probe = null) =>
        ShellRegistryActivateTests.BuildHost(builder =>
        {
            builder.WithAssemblyContaining<NamedValueTests>();
            configure(builder);
        }, services =>
        {
            if (probe is not null)
                services.AddSingleton<IShellSettingsPreparer>(probe);
        });

    private static IConfigurationRoot Read(string shell, Dictionary<string, string?>? overrides = null)
    {
        var json = """{"CShells":{"Shells":{"shop":""" + shell + "}}}";
        return new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .AddInMemoryCollection(overrides).Build();
    }

    private sealed class Probe : IShellSettingsPreparer
    {
        public List<ShellSettingsPreparationContext> Calls { get; } = [];

        public Task<ShellSettingsPreparationResult> PrepareAsync(ShellSettingsPreparationContext context,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(context);
            return Task.FromResult(new ShellSettingsPreparationResult(
                new Dictionary<string, string?> { ["ValueConsumer:Count"] = "8" }));
        }
    }

    [ShellFeature("ValueDependency")]
    public sealed class Dependency : IShellFeature
    {
        public void ConfigureServices(IServiceCollection services) { }
    }

    [ShellFeature("ValueConsumer", DependsOn = ["ValueDependency"])]
    public sealed class ValueConsumer : IShellFeature, IConfigurableFeature<ConsumerOptions>
    {
        private ConsumerOptions options = new();
        public int Count { get; set; } = 1;
        public void Configure(ConsumerOptions value) => options = value;
        public void ConfigureServices(IServiceCollection services) => services.AddSingleton(new Observed(Count, options));
    }

    public sealed class ConsumerOptions
    {
        public int Count { get; set; } = 1;
        public bool Enabled { get; set; }
        public decimal Rate { get; set; }
        public string? Text { get; set; }
        public string[] Regions { get; set; } = [];
        public RetryPolicy Policy { get; set; } = new();
    }

    public sealed class RetryPolicy
    {
        public int Retries { get; set; }
    }

    private sealed record Observed(int Direct, ConsumerOptions Options);
}
