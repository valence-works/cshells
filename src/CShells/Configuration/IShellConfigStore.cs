namespace CShells.Configuration;

/// <summary>
/// Optional authored-definition operations for mutable blueprint providers. Use these when editing
/// a shell to preserve named values, references and feature declarations across a round trip.
/// Changes take effect on the next activation or explicit reload.
/// </summary>
public interface IShellConfigStore
{
    /// <summary>Reads a detached authored definition, or null if the shell does not exist.</summary>
    Task<ShellConfig?> ReadConfigAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Persists a new authored definition. Throws if the shell already exists.</summary>
    Task CreateConfigAsync(ShellConfig config, CancellationToken cancellationToken = default);

    /// <summary>Replaces an existing authored definition, identified by its name.</summary>
    Task UpdateConfigAsync(ShellConfig config, CancellationToken cancellationToken = default);
}
