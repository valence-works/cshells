# Shell Lifecycle

CShells builds one isolated service provider per shell generation. Lifecycle APIs let features run startup work after the provider is built and cooperative shutdown work while an old generation drains.

## Initializer Ordering

Feature dependencies and initializer order are intentionally separate:

- `[ShellFeature(DependsOn = ...)]` configures dependencies first.
- `IShellInitializer` lifecycle metadata controls startup execution after the shell provider is built.
- Existing direct `IShellInitializer` registrations remain valid and run in `LifecyclePhase.Default`.
- Existing unordered registrations keep DI registration order.

Use `AddShellInitializer<TInitializer>()` when startup side effects need a deterministic phase:

```csharp
[ShellFeature("StorageProvider")]
public sealed class StorageProviderFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddShellInitializer<ApplyStorageMigrations>(
            LifecyclePhase.Prepare,
            order: 100);
    }
}

[ShellFeature("Runtime")]
public sealed class RuntimeFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddShellInitializer<StartRuntime>(
            LifecyclePhase.Start,
            order: 100);
    }
}
```

Execution order is `Prepare`, then `Default`, then `Start`. Within a phase, lower numeric order runs first; equal phase/order ties use DI registration order as the deterministic tie-break.

## Compatibility

Legacy registrations continue to work:

```csharp
services.AddTransient<IShellInitializer, FirstInitializer>();
services.AddTransient<IShellInitializer, SecondInitializer>();
```

Both run in `LifecyclePhase.Default`, with `FirstInitializer` before `SecondInitializer`.

## Lifetime and disposal

`AddShellInitializer<T>()` and `AddShellTerminator<T>()` preserve an existing registration for `T`. Otherwise they register it as transient. Both helpers invoke the instance resolved from the shell's service provider.

- A DI-created singleton stays alive across requests until its shell generation is disposed. During a normal reload, outstanding scopes keep the old generation alive while the replacement serves new requests.
- Scoped and transient components are disposed with their respective initialization or termination scope.
- If you supply an existing instance with `AddSingleton(instance)`, you retain responsibility for disposing it.

For disposable components, resolving `IShellInitializer` or `IShellTerminator` returns a non-disposable forwarder. Resolve `T` directly when you need the concrete service. Direct registrations of the lifecycle interfaces keep their existing DI behavior.

When upgrading to 0.0.36, update the host's `CShells` package along with `CShells.Abstractions`. An older runtime can report the forwarder name in drain results. The 0.0.36 runtime reports the underlying terminator type.

## Provider/Base Feature Pairs

Provider features should keep depending on the base feature for service configuration, then use lifecycle phases to run provider preparation before base startup.

```csharp
[ShellFeature("Quartz")]
public sealed class QuartzFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddShellInitializer<StartQuartzScheduler>(
            LifecyclePhase.Start,
            order: 100);
    }
}

[ShellFeature("QuartzPostgreSql", DependsOn = [typeof(QuartzFeature)])]
public sealed class QuartzPostgreSqlFeature : IShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddShellInitializer<RunQuartzPostgreSqlMigrations>(
            LifecyclePhase.Prepare,
            order: 100);
    }
}
```

Quartz services configure first because the provider depends on the base feature. PostgreSQL migrations initialize first because they are in `Prepare`; the scheduler starts later in `Start`.

## Drain

`IDrainHandler` behavior is unchanged. Handlers are resolved from the shell provider and invoked in parallel during `Draining`.

Ordered or phased drain execution is deferred to a future design. Existing deadline, force-drain, grace-period, and result-reporting behavior remains the compatibility baseline.

## Diagnostics

Invalid explicit lifecycle metadata fails activation before initializer side effects. Exception messages include the shell descriptor and affected initializer type names.

Equal phase/order ties are allowed for compatibility and deterministic execution, but CShells emits non-fatal diagnostics so authors can choose clearer order values when desired.
