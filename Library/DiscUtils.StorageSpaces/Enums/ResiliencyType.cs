namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Resiliency of a space or tier (a field of the space and of the tier record).</summary>
public enum ResiliencyType : uint
{
    /// <summary>Simple (striping).</summary>
    Simple = 1,

    /// <summary>Mirror.</summary>
    Mirror = 2,

    /// <summary>Parity.</summary>
    Parity = 3
}