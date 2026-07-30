using System.Reflection;
using Mosaica.Core;
using Mosaica.Core.Sources;

namespace Mosaica.Core.Tests.Sources;

/// <summary>
/// Verify that fetch results cannot represent invalid states.
/// </summary>
public class MvtFetchResultTests
{
    private static readonly TileId Tile = new(3, 2, 1);

    [Fact]
    public void FromData_RejectsEmptyPayload()
    {
        Assert.Throws<ArgumentException>(
            () => MvtFetchResult.FromData(Tile, ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void FromData_KeepsPayload()
    {
        var result = MvtFetchResult.FromData(Tile, [1, 2, 3]);

        Assert.Equal(new byte[] { 1, 2, 3 }, result.Payload.ToArray());
    }

    // The result owns a copy. Mutating the original buffer must not affect it.
    [Fact]
    public void FromData_SnapshotsPayload()
    {
        var buffer = new byte[] { 1, 2, 3 };

        var result = MvtFetchResult.FromData(Tile, buffer);
        buffer[0] = 99;

        Assert.Equal(new byte[] { 1, 2, 3 }, result.Payload.ToArray());
    }

    // The internal path avoids a second copy for performance.
    [Fact]
    public void FromOwnedData_DoesNotCopy()
    {
        var buffer = new byte[] { 1, 2, 3 };

        var result = MvtFetchResult.FromOwnedData(Tile, buffer);

        // Visible changes prove both references share one array.
        buffer[0] = 99;
        Assert.Equal(99, result.Payload.Span[0]);
    }

    [Fact]
    public void FromOwnedData_RejectsEmptyPayload()
    {
        Assert.Throws<ArgumentException>(() => MvtFetchResult.FromOwnedData(Tile, []));
    }

    [Fact]
    public void FromOwnedData_RejectsNull()
    {
        Assert.Throws<ArgumentNullException>(() => MvtFetchResult.FromOwnedData(Tile, null!));
    }

    // All four results retain the tile even without metadata.
    [Fact]
    public void EveryKind_KeepsRequestedTile()
    {
        var failure = new FailureInfo("boom");

        MvtFetchResult[] results =
        [
            MvtFetchResult.FromData(Tile, [1]),
            MvtFetchResult.FromNoData(Tile, NoDataReason.OutOfZoomRange),
            MvtFetchResult.FromTransientFailure(Tile, failure),
            MvtFetchResult.FromPermanentFailure(Tile, failure),
        ];

        foreach (var result in results)
        {
            Assert.Equal(Tile, result.Tile);
            Assert.Null(result.Metadata);
        }
    }

    [Fact]
    public void Kinds_AreDistinguishableByType()
    {
        var failure = new FailureInfo("boom");

        Assert.IsType<MvtFetchResult.Data>(MvtFetchResult.FromData(Tile, [1]));
        Assert.IsType<MvtFetchResult.NoData>(MvtFetchResult.FromNoData(Tile, NoDataReason.NotFound));
        Assert.IsType<MvtFetchResult.TransientFailure>(
            MvtFetchResult.FromTransientFailure(Tile, failure));
        Assert.IsType<MvtFetchResult.PermanentFailure>(
            MvtFetchResult.FromPermanentFailure(Tile, failure));
    }

    [Fact]
    public void NoData_RejectsUndefinedReason()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => MvtFetchResult.FromNoData(Tile, (NoDataReason)99));
    }

    [Fact]
    public void NoData_DistinguishesReasons()
    {
        Assert.Equal(
            NoDataReason.OutOfZoomRange,
            MvtFetchResult.FromNoData(Tile, NoDataReason.OutOfZoomRange).Reason);

        Assert.Equal(
            NoDataReason.OutOfBounds,
            MvtFetchResult.FromNoData(Tile, NoDataReason.OutOfBounds).Reason);
    }

    [Fact]
    public void Failures_RejectNullFailureInfo()
    {
        Assert.Throws<ArgumentNullException>(
            () => MvtFetchResult.FromTransientFailure(Tile, null!));

        Assert.Throws<ArgumentNullException>(
            () => MvtFetchResult.FromPermanentFailure(Tile, null!));
    }

    // --- Structural tests ---
    // Behavior tests alone cannot detect a switch to a struct plus enum.
    // Check the type shape directly.

    [Fact]
    public void Base_IsAbstract()
    {
        Assert.True(typeof(MvtFetchResult).IsAbstract);
        Assert.False(typeof(MvtFetchResult).IsValueType);
    }

    [Fact]
    public void AllKinds_AreSealed()
    {
        Assert.True(typeof(MvtFetchResult.Data).IsSealed);
        Assert.True(typeof(MvtFetchResult.NoData).IsSealed);
        Assert.True(typeof(MvtFetchResult.TransientFailure).IsSealed);
        Assert.True(typeof(MvtFetchResult.PermanentFailure).IsSealed);
    }

    // Discriminate by runtime type only, with no redundant enum.
    [Fact]
    public void Base_HasNoKindMember()
    {
        var kind = typeof(MvtFetchResult)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name.Equals("Kind", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(kind);
    }

    // Every construction path available to the Mosaica.Core.Http friend
    // must validate inputs. Even with private constructors, an unchecked
    // internal factory could create invalid states.
    [Fact]
    public void InternalCreationPaths_StillValidate()
    {
        // Data.Create is internal but still validates input.
        Assert.Throws<ArgumentException>(
            () => MvtFetchResult.Data.Create(Tile, [], null));

        Assert.Throws<ArgumentNullException>(
            () => MvtFetchResult.Data.Create(Tile, null!, null));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => MvtFetchResult.NoData.Create(Tile, (NoDataReason)99, null));

        Assert.Throws<ArgumentNullException>(
            () => MvtFetchResult.TransientFailure.Create(Tile, null!, null));

        Assert.Throws<ArgumentNullException>(
            () => MvtFetchResult.PermanentFailure.Create(Tile, null!, null));
    }

    // Only factories may construct results. Even internal constructors could
    // let Mosaica.Core.Http bypass factory validation.
    // Require private instance constructors throughout.
    [Fact]
    public void Kinds_HaveOnlyPrivateConstructors()
    {
        Type[] kinds =
        [
            typeof(MvtFetchResult.Data),
            typeof(MvtFetchResult.NoData),
            typeof(MvtFetchResult.TransientFailure),
            typeof(MvtFetchResult.PermanentFailure),
        ];

        foreach (var kind in kinds)
        {
            var constructors = kind.GetConstructors(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            Assert.NotEmpty(constructors);

            foreach (var constructor in constructors)
            {
                Assert.True(
                    constructor.IsPrivate,
                    $"{kind.Name} has a non-private constructor ({constructor}); "
                    + "friend assemblies could bypass the factory invariants.");
            }
        }
    }

    // Only Data carries a payload. Avoid nullable payloads on all outcomes.
    [Fact]
    public void OnlyDataHasPayload()
    {
        Assert.NotNull(typeof(MvtFetchResult.Data).GetProperty("Payload"));

        Type[] others =
        [
            typeof(MvtFetchResult.NoData),
            typeof(MvtFetchResult.TransientFailure),
            typeof(MvtFetchResult.PermanentFailure),
        ];

        foreach (var other in others)
        {
            Assert.Null(other.GetProperty("Payload"));
        }

        Assert.Null(typeof(MvtFetchResult).GetProperty("Payload"));
    }
}
