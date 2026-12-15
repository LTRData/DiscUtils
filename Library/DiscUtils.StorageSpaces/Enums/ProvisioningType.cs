namespace DiscUtils.StorageSpaces.Enums;

/// <summary>Provisioning of a space (a field of the space record).</summary>
public enum ProvisioningType : uint
{
    /// <summary>Thin: slabs are allocated on first write; a slab without extents reads as zeros.</summary>
    Thin = 1,

    /// <summary>Fixed: fully allocated.</summary>
    Fixed = 2
}