namespace DiscUtils.StorageSpaces;

/// <summary>A top-level data space of a pool that could not be opened, and why.</summary>
public sealed class StorageSpaceFailure
{
    internal StorageSpaceFailure(string name, Guid id, Exception error)
    {
        Name = name;
        Id = id;
        Error = error;
    }

    /// <summary>Gets the space's friendly name.</summary>
    public string Name { get; }

    /// <summary>Gets the space's id (its <c>VirtualDiskId</c>).</summary>
    public Guid Id { get; }

    /// <summary>Gets the error that stopped the space from opening.</summary>
    public Exception Error { get; }

    /// <inheritdoc />
    public override string ToString()
    {
        return $"{Name} ({Id}): {Error.Message}";
    }
}
