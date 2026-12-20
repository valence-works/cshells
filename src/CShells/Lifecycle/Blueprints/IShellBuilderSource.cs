using CShells.Configuration;

namespace CShells.Lifecycle.Blueprints;

/// <summary>Lets the defaults decorator merge the raw inputs before resolving any references.</summary>
internal interface IShellBuilderSource
{
    Task<ShellBuilder> CreateBuilderAsync(bool hasDefaultValues, CancellationToken cancellationToken);
}
