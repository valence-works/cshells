# Feature Configuration

CShells provides a convention-based configuration system that binds settings from `appsettings.json`, environment variables, or any `IConfiguration` source directly to feature instances.

---

## Configuration Sources

Shell features can receive configuration from three places, listed in order of precedence (highest first):

1. **Environment variables** — override everything
2. **Inline feature settings** — settings placed alongside the feature name in the `Features` section
3. **Shell `Configuration` section** — `CShells:Shells:<ShellName>:Configuration:<FeatureName>`

---

## Object-Map Feature Settings (Recommended)

Use an object-map where each property key is the feature name and the value supplies per-feature settings:

```json
{
  "CShells": {
    "Shells": {
      "Default": {
        "Features": {
          "Core": {},
          "Database": {
            "ConnectionString": "Server=prod;Database=App;Integrated Security=true",
            "CommandTimeout": 60
          },
          "Logging": {}
        }
      }
    }
  }
}
```

Features with no settings use an empty object `{}`. All properties within a feature's value are treated as settings — the property key is the feature name.

### Validation Rules

- **No duplicates**: Each feature name must appear exactly once per shell.
- **No mixing**: A shell must use either array syntax or object-map syntax exclusively. Mixing both is rejected.
- Each feature entry accepts a settings object, `true` for defaults, or `false` to disable it.

---

## Named values

Declare `Values` alongside `Configuration` and `Features` to reuse a scalar within one shell. A feature receives the same typed settings it would receive from inline literals.

```json
{
  "CShells": {
    "Shells": {
      "Default": {
        "Values": {
          "DatabaseProvider": "PostgreSql",
          "RetryLimit": 3,
          "TenantHost": "contoso.example.com",
          "Tracing": true
        },
        "Configuration": {
          "WebRouting": { "Host": "$value:TenantHost" }
        },
        "Features": {
          "Orders": {
            "DatabaseProvider": "$value:DatabaseProvider",
            "MaxRetries": "$value:RetryLimit",
            "EnableTracing": "$value:Tracing"
          },
          "Inventory": {
            "DatabaseProvider": "$value:DatabaseProvider",
            "MaxRetries": "$value:RetryLimit"
          },
          "Customers": { "DatabaseProvider": "$value:DatabaseProvider", "MaxRetries": 5 },
          "Email": { "RetryPolicy": { "MaxRetries": "$value:RetryLimit" } }
        }
      }
    }
  }
}
```

Changing `RetryLimit` updates Orders, Inventory and Email on the next activation or reload. Customers keeps its explicit limit of 5. A higher-priority provider can change just Orders by setting `CShells__Shells__Default__Features__Orders__MaxRetries` to a literal.

- Use a nonblank, flat name without `:`. Lookup uses `OrdinalIgnoreCase`. Values may be strings, numbers or booleans. CShells checks unused declarations too. Empty strings are valid. A JSON null is invalid, but older configuration providers such as `Microsoft.Extensions.Configuration.Json` 9.0.11 expose it through `IConfiguration` as an empty string. Use `ShellConfig` or FluentStorage when you need to distinguish these inputs.
- Write `$value:Name` as the entire setting, including inside arrays and nested objects. Keys and feature switches are never substituted. Embedded text such as `prefix $value:Name` stays literal.
- Write `$$value:Name` for the literal `$value:Name`. Named strings themselves are literal. A lookup never triggers another lookup.
- An empty `Values` object enables references. Without a declaration or inherited named values, both prefixes retain their original meaning.

### Code-first defaults

```csharp
using CShells.DependencyInjection;

static void ConfigureShops(CShellsBuilder builder)
{
    builder.ConfigureAllShells(shell => shell
        .WithValue("DatabaseProvider", "PostgreSql")
        .WithValue("RetryLimit", 3));

    builder.AddShell("Default", shell => shell
        .WithValue("RetryLimit", 5)
        .WithFeature("Orders", feature => feature
            .WithSetting("DatabaseProvider", "$value:DatabaseProvider")
            .WithSetting("MaxRetries", "$value:RetryLimit")));
}
```

Each shell inherits the host defaults and overrides individual aliases by name. Apply `ConfigureAllShells` with a configuration or storage provider in the same way. Choose one blueprint source for the host.

### Resolution and errors

CShells applies overrides, disablement and resets first. When both sections contribute the same key, the winning setting determines when it resolves.

1. Shell configuration resolves during composition, so routing can use the host name before activation.
2. Feature configuration resolves for available features after dependency expansion and before the host's optional `IShellSettingsPreparer`. Settings for unavailable features keep their original tokens. The existing preparer can still set or remove values before binding, and typed configurators run after binding.

Each stage reports missing aliases together with the shell name and setting paths. The error omits configured values. A failed reload keeps the previous active generation. If the stored definition fails to compose, the ASP.NET Core route index can still use that generation’s original routing settings until it drains. Conversion and validation follow the same rules as inline settings. The map of named values is absent from the shell's effective configuration.

### Editing a stored definition

FluentStorage registers `IShellConfigStore` in the host. Use `CreateConfigAsync`, `ReadConfigAsync` and `UpdateConfigAsync` with `ShellConfig` to preserve authored references. The stored JSON uses the standalone shell shape with a `Name`. Editing the shared declaration updates every remaining reference. Replacing a consumer's token with a literal overrides only that setting, even when the literal equals the old shared value.

```csharp
using CShells.Configuration;
using CShells.Lifecycle;

static async Task ChangeLimitsAsync(IShellConfigStore store, IShellRegistry registry)
{
    var definition = await store.ReadConfigAsync("Default")
        ?? throw new InvalidOperationException("Shell is missing.");
    definition.Values!["RetryLimit"] = 4;
    definition.Features.Single(f => f.Name == "Orders").Settings["MaxRetries"] = 7;
    await store.UpdateConfigAsync(definition);
    var result = await registry.ReloadAsync(definition.Name);
    if (result.Error is not null)
        throw result.Error;
}
```

A save replaces the stored definition. Reload is a separate operation. Runtime patches and inherited defaults stay out of the authored file. The legacy manager accepts plain settings. It rejects materialized named-value snapshots and refuses to replace a stored definition that declares `Values`, even if the caller supplies fresh settings. Providers sharing an `IBlobStorage` instance coordinate these writes. Separate storage clients or processes need their own coordination because the storage abstraction has no conditional write operation.

---

## Inspect a shell without activation

Use `ShellConfigurationInspector` from the CShells package to check one definition before starting an application. An editor can validate the resolved number and still preserve the original reference when saving.

```csharp
using CShells.Configuration;
using CShells.Features;

var shell = new ShellBuilder("shop")
    .WithValue("RetryLimit", 5)
    .WithFeature("Orders", f => f.WithSetting("MaxRetries", "$value:RetryLimit"))
    .WithFeature("Inventory", f => f.WithSetting("MaxRetries", "$value:RetryLimit"))
    .WithFeature("Customers", f => f.WithSetting("MaxRetries", 5));

ShellFeatureDescriptor[] catalog = [new("Orders"), new("Inventory"), new("Customers")];
var result = ShellConfigurationInspector.Inspect(shell, catalog, catalogIsComplete: true);
var orders = result.BindingPreview["Orders:MaxRetries"];
var valid = int.TryParse(orders.GetValue(), out var retries); // true, 5
var consumers = result.GetConsumers("RetryLimit"); // Orders and Inventory
```

For a configuration file, use `new ShellBuilder(section.Key).FromConfiguration(section)` with the section for a single shell. Pass a separate builder as `defaults` to include the data supplied by `ConfigureAllShells`. Supply stable inputs during the call. The result holds a snapshot and never invokes the application's callbacks.

For a stored definition, `new ShellBuilder(config.Name).FromConfiguration(config)` inspects the **authored tree**. Parsing errors belong to the existing loaders. Check how the target provider projects the tree before using the preview to validate a deployment. In particular, legacy FluentStorage shells with no local or inherited `Values` stringify nested settings. A path such as `Orders:Policy:Retries` in the authored tree then lives inside a single string at `Orders:Policy` at runtime. Use the provider's composed settings to check those legacy paths. FluentStorage preserves nested leaves when named values are enabled.

### What the catalog establishes

Omit the catalog or supply just the known descriptors for a preliminary inspection. Only feature names and dependencies are needed. `EnabledFeatures` lists the known dependency order, including `ImplicitFeatures`. Missing metadata for a requested feature leaves it in `UnknownFeatures`. The preview marks settings as `IsConditional` when their feature is unknown or reachable only via incomplete dependency graphs. A missing dependency leaves known siblings visible. A known cycle excludes the affected branch from the binding preview.

Pass `catalogIsComplete: true` only with the full target catalog. An explicitly empty catalog means no features are available. Unknown features then retain their original tokens in `Settings` and disappear from `BindingPreview`. Disabled and reset settings follow the same precedence rules as activation.

| Diagnostic code | Meaning |
|---|---|
| `MissingValue` | `Path` uses the undeclared alias in `RelatedName`. A missing feature reference is conditional when feature availability is uncertain. |
| `MissingDependency` | The feature in `Path` requires `RelatedName`. A partial catalog can leave this dependency unconfirmed. |
| `DependencyCycle` | The requested feature in `Path` reaches a cycle. |

### Reading the two views

- `Settings` uses colon-separated paths and shows the winning shell inputs before `IShellSettingsPreparer`. `Source` distinguishes `Configuration` from `Feature`. `Reference` identifies an alias even when a literal would yield exactly the same value.
- `BindingPreview` looks up each feature by name. If the shell has any part of the Orders section, the binder uses that section as a whole. Otherwise an optional `hostConfiguration` can supply Orders with source `Host`. When `HostConfigurationSupplied` is false, absent sections may still receive values at runtime.
- `GetAuthoredValue()` and `GetValue()` return scalar text. A missing reference under evaluation gives a null result. These methods can reveal secrets. Ordinary JSON serialization and string formatting expose metadata only. Treat feature names, paths and alias names as public identifiers.

**When inspecting untrusted definitions**, omit `hostConfiguration` or supply a filtered view containing only sections, keys and values the recipient may read. A requested feature name can select a host section even when that feature is absent from a partial catalog. Apply the same access checks to shell defaults and to any output you share.

Inspection stops before application code runs. Host patches, options-type-specific section lookup, typed binding, validation and code-first feature callbacks may change the outcome. A clean inspection alone cannot establish that the shell will activate.

---

## Array Feature Settings

Place settings in a mixed array of strings and objects (the original syntax, still fully supported):

```json
{
  "CShells": {
    "Shells": {
      "Default": {
        "Features": [
          "Core",
          {
            "Name": "Database",
            "ConnectionString": "Server=prod;Database=App;Integrated Security=true",
            "CommandTimeout": 60
          },
          "Logging"
        ]
      }
    }
  }
}
```

This is the recommended approach when settings are specific to one feature in one shell.

---

## Shell `Configuration` Section

Use the `Configuration` section for shell-level configuration that applies to multiple features or that you want separated from the feature list:

```json
{
  "CShells": {
    "Shells": {
      "Default": {
        "Features": {
          "Core": {},
          "Database": {},
          "Logging": {}
        },
        "Configuration": {
          "Database": {
            "ConnectionString": "Server=prod;Database=App;Integrated Security=true",
            "CommandTimeout": 60
          },
          "WebRouting": {
            "Path": "",
            "RoutePrefix": "api/v1"
          }
        }
      }
    }
  }
}
```

---

## `IConfigurableFeature<T>` — Strongly-Typed Binding

Implement `IConfigurableFeature<TOptions>` to receive an options instance automatically bound from configuration. The `Configure` method is called after binding and before `ConfigureServices`.

```csharp
public class DatabaseOptions
{
    public string ConnectionString { get; set; } = "";
    public int CommandTimeout { get; set; } = 30;
    public bool EnableRetryOnFailure { get; set; } = true;
}

[ShellFeature("Database")]
public class DatabaseFeature : IShellFeature, IConfigurableFeature<DatabaseOptions>
{
    private DatabaseOptions _options = new();

    public void Configure(DatabaseOptions options)
    {
        _options = options;
    }

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddDbContext<AppDbContext>(opts =>
        {
            opts.UseSqlServer(_options.ConnectionString,
                sql => { if (_options.EnableRetryOnFailure) sql.EnableRetryOnFailure(); });
        });
    }
}
```

The configuration section used for binding is determined by the feature name (from `[ShellFeature]` attribute or class name).

### Multiple Options Classes

A feature can implement `IConfigurableFeature<T>` multiple times:

```csharp
[ShellFeature("Messaging")]
public class MessagingFeature :
    IShellFeature,
    IConfigurableFeature<MessagingOptions>,
    IConfigurableFeature<CacheOptions>
{
    private MessagingOptions _messaging = new();
    private CacheOptions _cache = new();

    public void Configure(MessagingOptions options) => _messaging = options;
    public void Configure(CacheOptions options) => _cache = options;

    public void ConfigureServices(IServiceCollection services)
    {
        // Use both option sets
    }
}
```

---

## Manual Configuration via `IConfiguration`

Access the shell's `IConfiguration` directly inside `ConfigureServices` for maximum flexibility:

```csharp
public class WeatherFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IWeatherService>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var apiKey = config["Weather:ApiKey"];
            return new WeatherService(apiKey);
        });
    }
}
```

The `IConfiguration` resolved from the shell's `IServiceProvider` is built from the shell's own `Configuration` section.

---

## Accessing Shell Configuration via Constructor

Inject `ShellSettings` in the feature constructor to access `ConfigurationData` directly:

```csharp
public class TenantFeature(ShellSettings settings) : IShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        // Access raw configuration data stored as key:value pairs
        if (settings.ConfigurationData.TryGetValue("WebRouting:Path", out var path))
        {
            // use path
        }
    }
}
```

---

## Configuration Validation

### DataAnnotations (Built-in)

Decorate options properties with standard `System.ComponentModel.DataAnnotations` attributes:

```csharp
using System.ComponentModel.DataAnnotations;

public class DatabaseOptions
{
    [Required(ErrorMessage = "ConnectionString is required")]
    [MinLength(10)]
    public string ConnectionString { get; set; } = "";

    [Range(10, 300, ErrorMessage = "CommandTimeout must be between 10 and 300 seconds")]
    public int CommandTimeout { get; set; } = 30;
}
```

DataAnnotations validation runs automatically when the options are bound. The application fails fast at startup if validation fails.

---

## Secrets Management

Never store secrets in `appsettings.json`. Use environment variables or a secrets manager.

### Development (User Secrets)

```bash
dotnet user-secrets set "CShells:Shells:Default:Configuration:Database:ConnectionString" "Server=localhost;..."
```

### Production (Environment Variables)

Use double-underscore (`__`) as the hierarchy separator:

```bash
CSHELLS__SHELLS__DEFAULT__CONFIGURATION__DATABASE__CONNECTIONSTRING="Server=prod;..."
```

### Azure Key Vault / AWS Secrets Manager

CShells works with any standard `IConfiguration` provider:

```csharp
builder.Configuration.AddAzureKeyVault(
    new Uri("https://myvault.vault.azure.net/"),
    new DefaultAzureCredential());
```

Key Vault secret names use `--` as the hierarchy separator:

```
CShells--Shells--0--Configuration--Database--ConnectionString
```

---

## Best Practices

- Use `IConfigurableFeature<T>` for complex, multi-property configuration.
- Use `[Required]` and `[Range]` to fail fast at startup when required config is missing.
- Provide sensible defaults so features work with minimal configuration.
- Never store connection strings or API keys in source-controlled config files.
