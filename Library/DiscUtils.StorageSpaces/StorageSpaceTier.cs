using DiscUtils.StorageSpaces.Enums;
using DiscUtils.StorageSpaces.Records;

namespace DiscUtils.StorageSpaces;

/// <summary>A storage tier of a <see cref="StorageSpace" />: a part of the space kept on one kind of media.</summary>
public sealed class StorageSpaceTier
{
    internal StorageSpaceTier(TierRecord tier)
    {
        var layout = tier.Layout;
        Id = layout.TierId;
        Name = layout.Name;
        MediaType = layout.MediaType;
        Length = layout.Regions.Aggregate(0UL, (sum, region) => checked(sum + region.Length));
    }

    /// <summary>Gets the tier's id.</summary>
    public Guid Id { get; }

    /// <summary>Gets the tier's friendly name.</summary>
    public string Name { get; }

    /// <summary>Gets the media the tier is kept on.</summary>
    public MediaType MediaType { get; }

    /// <summary>Gets the bytes of the space the tier holds (the sum of its regions).</summary>
    public ulong Length { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Name} ({Id})";
}