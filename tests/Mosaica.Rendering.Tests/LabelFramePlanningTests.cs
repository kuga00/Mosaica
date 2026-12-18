using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Mosaica.Core;
using Mosaica.Core.Mvt;
using Mosaica.Rendering;
using Mosaica.Style;

namespace Mosaica.Rendering.Tests;

[Collection("P0cD3Serial")]
public sealed class LabelFramePlanningTests
{
    [Fact]
    public void PublicFramePlanShapeIsClosedAndNullableAsSpecified()
    {
        Assert.True(typeof(LabelFrameItem<>).IsValueType);
        Assert.True(typeof(ILabelFramePlanner<>).IsInterface);
        Assert.True(typeof(ILabelRenderer<,>).IsInterface);
        Assert.True(typeof(ResolvedLabelFramePlan<>).IsSealed);
        Assert.True(typeof(LabelPlacementResult).IsSealed);
        Assert.True(typeof(LabelGlyphDrawCommand).IsSealed);

        Assert.Single(typeof(LabelFrameItem<>).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(ResolvedLabelFramePlan<>).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(LabelPlacementResult).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(LabelGlyphDrawCommand).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        Assert.Equal(
            new[] { "IsDisposed", "Placements" },
            typeof(ResolvedLabelFramePlan<>).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(
            new[] { "Color", "Glyphs", "GroupId", "HaloBlur", "HaloColor", "HaloWidth", "Opacity", "RotationDegreesScreen", "ScreenPosition", "TextSizeLogical" },
            typeof(LabelPlacementResult).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal(
            new[] { "Advance", "BaselineX", "BaselineY", "Bitmap", "BitmapHeight", "BitmapWidth", "CodePoint", "Height", "Left", "LineIndex", "Top", "Width" },
            typeof(LabelGlyphDrawCommand).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        var interfaceMethod = typeof(ILabelFramePlanner<>).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(new[] { "PrepareFrame" }, interfaceMethod.Select(method => method.Name));
        Assert.Equal(new[] { "DrawLabels" }, typeof(ILabelRenderer<,>).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(method => method.Name));

        var nullability = new NullabilityInfoContext();
        var plannerMethod = typeof(ILabelFramePlanner<>).GetMethod(nameof(ILabelFramePlanner<IPreparedTile>.PrepareFrame))!;
        Assert.All(plannerMethod.GetParameters(), parameter => Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState));
        Assert.Equal(NullabilityState.NotNull, nullability.Create(plannerMethod.ReturnParameter).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(typeof(ResolvedLabelFramePlan<>).GetProperty(nameof(ResolvedLabelFramePlan<IPreparedTile>.Placements))!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(typeof(LabelPlacementResult).GetProperty(nameof(LabelPlacementResult.GroupId))!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(typeof(LabelPlacementResult).GetProperty(nameof(LabelPlacementResult.Glyphs))!).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(typeof(LabelGlyphDrawCommand).GetProperty(nameof(LabelGlyphDrawCommand.Bitmap))!).ReadState);
    }

    [Fact]
    public void PublicFramePlanReflectionTableIncludesConstraintsMethodsPropertiesAndNullability()
    {
        var nullability = new NullabilityInfoContext();
        AssertGenericContract(typeof(LabelFrameItem<>), ("TPrepared", typeof(IPreparedTile)));
        AssertGenericContract(typeof(ILabelFramePlanner<>), ("TPrepared", typeof(IPreparedTile)));
        AssertGenericContract(typeof(ResolvedLabelFramePlan<>), ("TPrepared", typeof(IPreparedTile)));
        AssertGenericContract(
            typeof(ILabelRenderer<,>),
            ("TPrepared", typeof(IPreparedTile)),
            ("TFrame", typeof(IRenderFrame)));

        var itemType = typeof(LabelFrameItem<>);
        var itemParameter = itemType.GetGenericArguments().Single();
        Assert.True(itemType.IsValueType);
        Assert.Contains(itemType.GetCustomAttributesData(), attribute => attribute.AttributeType == typeof(IsReadOnlyAttribute));
        var itemProperties = itemType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.Equal(new[] { "Lease", "Placement" }, itemProperties.Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        var itemConstructor = Assert.Single(itemType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Equal(new[] { "Placement", "Lease" }, itemConstructor.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal(typeof(TilePlacement), itemConstructor.GetParameters()[0].ParameterType);
        var leaseParameterType = itemConstructor.GetParameters()[1].ParameterType;
        Assert.Equal(typeof(PreparedTileLease<>), leaseParameterType.GetGenericTypeDefinition());
        Assert.Same(itemParameter, leaseParameterType.GetGenericArguments()[0]);
        AssertGetterOnlyProperty(itemType, nameof(LabelFrameItem<IPreparedTile>.Placement), typeof(TilePlacement), nullability, false);
        var leaseProperty = itemType.GetProperty(nameof(LabelFrameItem<IPreparedTile>.Lease))!;
        Assert.True(leaseProperty.CanRead);
        Assert.False(leaseProperty.CanWrite);
        Assert.Null(leaseProperty.SetMethod);
        Assert.Equal(typeof(PreparedTileLease<>), leaseProperty.PropertyType.GetGenericTypeDefinition());
        Assert.Same(itemParameter, leaseProperty.PropertyType.GetGenericArguments()[0]);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(leaseProperty).ReadState);
        var itemAccessors = itemProperties.SelectMany(property => new[] { property.GetMethod, property.SetMethod }).Where(method => method is not null).Cast<MethodInfo>().ToHashSet();
        var itemMethods = itemType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => !itemAccessors.Contains(method))
            .Select(MethodShape)
            .OrderBy(shape => shape, StringComparer.Ordinal)
            .ToArray();
        var itemLeaseType = typeof(PreparedTileLease<>).MakeGenericType(itemParameter);
        var expectedItemMethods = new[]
        {
            MethodShape("Deconstruct", typeof(void), ("Placement", typeof(TilePlacement).MakeByRefType()), ("Lease", itemLeaseType.MakeByRefType())),
            MethodShape("Equals", typeof(bool), ("obj", typeof(object))),
            MethodShape("Equals", typeof(bool), ("other", itemType)),
            MethodShape("GetHashCode", typeof(int)),
            MethodShape("ToString", typeof(string)),
            MethodShape("op_Equality", typeof(bool), true, ("left", itemType), ("right", itemType)),
            MethodShape("op_Inequality", typeof(bool), true, ("left", itemType), ("right", itemType)),
        }.OrderBy(shape => shape, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedItemMethods, itemMethods);
        var deconstruct = itemType.GetMethod(
            nameof(LabelFrameItem<IPreparedTile>.Deconstruct),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        Assert.Equal(new[] { "Placement", "Lease" }, deconstruct.GetParameters().Select(parameter => parameter.Name));
        Assert.Equal(typeof(TilePlacement).MakeByRefType(), deconstruct.GetParameters()[0].ParameterType);
        Assert.Equal(typeof(PreparedTileLease<>).MakeGenericType(itemParameter).MakeByRefType(), deconstruct.GetParameters()[1].ParameterType);

        Assert.Empty(typeof(ILabelFramePlanner<>).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(ResolvedLabelFramePlan<>).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(LabelPlacementResult).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(LabelGlyphDrawCommand).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(ILabelRenderer<,>).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.True(typeof(ResolvedLabelFramePlan<>).IsClass);
        Assert.True(typeof(ResolvedLabelFramePlan<>).IsSealed);
        Assert.Contains(typeof(IDisposable), typeof(ResolvedLabelFramePlan<>).GetInterfaces());
        Assert.True(typeof(LabelPlacementResult).IsClass);
        Assert.True(typeof(LabelPlacementResult).IsSealed);
        Assert.True(typeof(LabelGlyphDrawCommand).IsClass);
        Assert.True(typeof(LabelGlyphDrawCommand).IsSealed);

        AssertProperties(
            typeof(ResolvedLabelFramePlan<>),
            nullability,
            (nameof(ResolvedLabelFramePlan<IPreparedTile>.IsDisposed), typeof(bool), false),
            (nameof(ResolvedLabelFramePlan<IPreparedTile>.Placements), typeof(IReadOnlyList<LabelPlacementResult>), true));
        AssertProperties(
            typeof(LabelPlacementResult),
            nullability,
            (nameof(LabelPlacementResult.Color), typeof(StyleColor), false),
            (nameof(LabelPlacementResult.Glyphs), typeof(IReadOnlyList<LabelGlyphDrawCommand>), true),
            (nameof(LabelPlacementResult.GroupId), typeof(string), true),
            (nameof(LabelPlacementResult.HaloBlur), typeof(double), false),
            (nameof(LabelPlacementResult.HaloColor), typeof(StyleColor), false),
            (nameof(LabelPlacementResult.HaloWidth), typeof(double), false),
            (nameof(LabelPlacementResult.Opacity), typeof(double), false),
            (nameof(LabelPlacementResult.RotationDegreesScreen), typeof(double), false),
            (nameof(LabelPlacementResult.ScreenPosition), typeof(ScreenPoint), false),
            (nameof(LabelPlacementResult.TextSizeLogical), typeof(double), false));
        AssertProperties(
            typeof(LabelGlyphDrawCommand),
            nullability,
            (nameof(LabelGlyphDrawCommand.Advance), typeof(uint), false),
            (nameof(LabelGlyphDrawCommand.BaselineX), typeof(double), false),
            (nameof(LabelGlyphDrawCommand.BaselineY), typeof(double), false),
            (nameof(LabelGlyphDrawCommand.Bitmap), typeof(ReadOnlyMemory<byte>), false),
            (nameof(LabelGlyphDrawCommand.BitmapHeight), typeof(int), false),
            (nameof(LabelGlyphDrawCommand.BitmapWidth), typeof(int), false),
            (nameof(LabelGlyphDrawCommand.CodePoint), typeof(int), false),
            (nameof(LabelGlyphDrawCommand.Height), typeof(uint), false),
            (nameof(LabelGlyphDrawCommand.Left), typeof(int), false),
            (nameof(LabelGlyphDrawCommand.LineIndex), typeof(int), false),
            (nameof(LabelGlyphDrawCommand.Top), typeof(int), false),
            (nameof(LabelGlyphDrawCommand.Width), typeof(uint), false));

        var plannerMethod = typeof(ILabelFramePlanner<>).GetMethod(
            nameof(ILabelFramePlanner<IPreparedTile>.PrepareFrame),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        Assert.False(plannerMethod.IsGenericMethod);
        Assert.Equal(typeof(ResolvedLabelFramePlan<>), plannerMethod.ReturnType.GetGenericTypeDefinition());
        Assert.Same(typeof(ILabelFramePlanner<>).GetGenericArguments().Single(), plannerMethod.ReturnType.GetGenericArguments()[0]);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(plannerMethod.ReturnParameter).ReadState);
        var plannerParameters = plannerMethod.GetParameters();
        Assert.Equal(new[] { "items", "viewport", "cancellationToken" }, plannerParameters.Select(parameter => parameter.Name));
        Assert.Equal(typeof(IReadOnlyList<>), plannerParameters[0].ParameterType.GetGenericTypeDefinition());
        Assert.Equal(typeof(LabelFrameItem<>), plannerParameters[0].ParameterType.GetGenericArguments()[0].GetGenericTypeDefinition());
        Assert.Same(typeof(ILabelFramePlanner<>).GetGenericArguments().Single(), plannerParameters[0].ParameterType.GetGenericArguments()[0].GetGenericArguments()[0]);
        Assert.Equal(typeof(ViewportSnapshot), plannerParameters[1].ParameterType);
        Assert.Equal(typeof(CancellationToken), plannerParameters[2].ParameterType);
        Assert.All(plannerParameters, parameter => Assert.Equal(NullabilityState.NotNull, nullability.Create(parameter).ReadState));
        Assert.Equal(NullabilityState.NotNull, nullability.Create(plannerParameters[0]).GenericTypeArguments[0].ReadState);

        var rendererMethod = typeof(ILabelRenderer<,>).GetMethod(
            nameof(ILabelRenderer<IPreparedTile, IRenderFrame>.DrawLabels),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        Assert.False(rendererMethod.IsGenericMethod);
        Assert.Equal(typeof(void), rendererMethod.ReturnType);
        var rendererParameters = rendererMethod.GetParameters();
        Assert.Equal(new[] { "frame", "plan" }, rendererParameters.Select(parameter => parameter.Name));
        Assert.Same(typeof(ILabelRenderer<,>).GetGenericArguments()[1], rendererParameters[0].ParameterType);
        Assert.Equal(typeof(ResolvedLabelFramePlan<>), rendererParameters[1].ParameterType.GetGenericTypeDefinition());
        Assert.Same(typeof(ILabelRenderer<,>).GetGenericArguments()[0], rendererParameters[1].ParameterType.GetGenericArguments()[0]);
        Assert.Equal(NullabilityState.Unknown, nullability.Create(rendererParameters[0]).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(rendererParameters[1]).ReadState);
        Assert.Equal(NullabilityState.Unknown, nullability.Create(rendererParameters[1]).GenericTypeArguments[0].ReadState);

        var dispose = typeof(ResolvedLabelFramePlan<>).GetMethod(
            nameof(ResolvedLabelFramePlan<IPreparedTile>.Dispose),
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        Assert.Empty(dispose.GetParameters());
        Assert.Equal(typeof(void), dispose.ReturnType);
    }

    [Fact]
    public async Task PrepareFrame_ValidatesCanonicalTileBeforePinAndRejectsDuplicatePlacement()
    {
        await using var runtime = CreateRuntime();
        var canonical = new TileId(0, 0, 0);
        var leaseData = CreateLease(canonical);
        var calls = 0;
        var planner = CreatePlanner(runtime, _ =>
        {
            calls++;
            return null;
        });

        var mismatch = new LabelFrameItem<FakePreparedTile>(
            new TilePlacement(new TileId(1, 1, 0), 0),
            leaseData.Lease);
        Assert.Throws<ArgumentException>(() => planner.PrepareFrame(
            new[] { mismatch },
            Viewport(0),
            CancellationToken.None));
        Assert.Equal(0, leaseData.PinCount);
        Assert.Equal(0, calls);

        var duplicate = new LabelFrameItem<FakePreparedTile>(new TilePlacement(canonical, 0), leaseData.Lease);
        Assert.Throws<ArgumentException>(() => planner.PrepareFrame(
            new[] { duplicate, duplicate },
            Viewport(0),
            CancellationToken.None));
        Assert.Equal(0, leaseData.PinCount);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PrepareFrame_DeduplicatesLeasePinsButKeepsAllWrapPlacements()
    {
        await using var runtime = CreateRuntime("A");
        using var prepared = Prepare(runtime, "A");
        var leaseData = CreateLease(prepared.Tile, prepared);
        var extractCalls = 0;
        var planner = CreatePlanner(runtime, _ =>
        {
            Assert.Equal(1, leaseData.PinCount);
            extractCalls++;
            return prepared;
        });

        var plan = planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, -1), leaseData.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), leaseData.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 1), leaseData.Lease),
            },
            Viewport(0),
            CancellationToken.None);

        Assert.Equal(1, leaseData.PinCount);
        Assert.Equal(1, extractCalls);
        Assert.Equal(3, plan.Placements.Count);
        Assert.Equal(3, plan.Placements.Select(placement => placement.GroupId).Distinct(StringComparer.Ordinal).Count());
        plan.Dispose();
        Assert.True(plan.IsDisposed);
        Assert.Equal(1, leaseData.ReleaseCount);
        Assert.Equal(0, leaseData.LeaseDisposeCount);
        Assert.False(leaseData.Raw.IsDisposed);
        leaseData.Lease.Dispose();
        Assert.Equal(1, leaseData.LeaseDisposeCount);
    }

    [Fact]
    public async Task PrepareFrame_PinsDistinctLeasesEvenWhenTileIdsMatch()
    {
        await using var runtime = CreateRuntime();
        var tile = new TileId(0, 0, 0);
        var first = CreateLease(tile);
        var second = CreateLease(tile);
        var planner = CreatePlanner(runtime, _ => null);

        using var plan = planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 1), second.Lease),
            },
            Viewport(0),
            CancellationToken.None);

        Assert.Equal(1, first.PinCount);
        Assert.Equal(1, second.PinCount);
        Assert.Empty(plan.Placements);
        plan.Dispose();
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task PrepareFrame_CallsPlannerAndResolverOnceAndNormalizesMixedDrawOrder()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var candidateCalls = 0;
        var resolverCalls = 0;
        var reverseInput = false;
        var candidates = new[]
        {
            ManualCandidate("viewport", PointLabelOrderMode.ViewportY, sortKey: -30, drawOrder: 30, stableOrdinal: 2),
            ManualCandidate("viewport-low", PointLabelOrderMode.ViewportY, sortKey: -10, drawOrder: 10, stableOrdinal: 4),
            ManualCandidate("source", PointLabelOrderMode.Source, sortKey: null, drawOrder: null, stableOrdinal: 3),
            ManualCandidate("explicit", PointLabelOrderMode.ExplicitSortKey, sortKey: 2, drawOrder: null, stableOrdinal: 1),
        };
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) =>
            {
                candidateCalls++;
                var ordered = reverseInput ? candidates.Reverse().ToArray() : candidates;
                reverseInput = true;
                return new PointLabelFrameResult(ordered, 0);
            },
            Resolver = (input, index) =>
            {
                resolverCalls++;
                return LabelCandidateResolver.Resolve(input, index);
            },
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        var leaseData = CreateLease(new TileId(0, 0, 0));
        var item = new[]
        {
            new LabelFrameItem<FakePreparedTile>(new TilePlacement(leaseData.Lease.Key.Tile, 0), leaseData.Lease),
        };
        using var firstPlan = planner.PrepareFrame(item, Viewport(0), CancellationToken.None);
        using var secondPlan = planner.PrepareFrame(item, Viewport(0), CancellationToken.None);

        Assert.Equal(2, candidateCalls);
        Assert.Equal(2, resolverCalls);
        var expected = new[] { "source", "explicit", "viewport-low", "viewport" };
        Assert.Equal(expected, firstPlan.Placements.Select(placement => placement.GroupId));
        Assert.Equal(expected, secondPlan.Placements.Select(placement => placement.GroupId));
    }

    [Fact]
    public async Task PrepareFrame_MultiTilePermutationsNormalizeCollisionAndLayerOrder()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var tiles = new[]
        {
            new TileId(0, 0, 0),
            new TileId(1, 0, 0),
            new TileId(2, 0, 0),
        };
        var overlapBounds = new CollisionBounds(0, 0, 10, 10);
        var highLayer = ManualCandidate(
            "overlap-high",
            PointLabelOrderMode.ViewportY,
            sortKey: -10,
            drawOrder: 10,
            stableOrdinal: 1,
            tile: tiles[0],
            layerIndex: 2,
            allowOverlap: false);
        highLayer = new PointTextCandidate(highLayer.FrameCandidate with { CollisionBounds = overlapBounds }, highLayer.Layout);
        var lowLayer = ManualCandidate(
            "overlap-low",
            PointLabelOrderMode.ViewportY,
            sortKey: -20,
            drawOrder: 20,
            stableOrdinal: 2,
            tile: tiles[1],
            layerIndex: 1,
            allowOverlap: false);
        lowLayer = new PointTextCandidate(lowLayer.FrameCandidate with { CollisionBounds = overlapBounds }, lowLayer.Layout);
        var isolated = ManualCandidate(
            "isolated",
            PointLabelOrderMode.ViewportY,
            sortKey: -20,
            drawOrder: 20,
            stableOrdinal: 3,
            tile: tiles[2],
            layerIndex: 0);
        var byTile = new Dictionary<TileId, PointTextCandidate>
        {
            [tiles[0]] = highLayer,
            [tiles[1]] = lowLayer,
            [tiles[2]] = isolated,
        };
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (visible, _) => new PointLabelFrameResult(
                visible.Select(item => byTile[item.Placement.Tile]).ToArray(),
                0),
            Resolver = (input, index) => LabelCandidateResolver.Resolve(input, index),
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        var leases = tiles.Select(tile => CreateLease(tile)).ToArray();
        var items = leases
            .Select(lease => new LabelFrameItem<FakePreparedTile>(
                new TilePlacement(lease.Lease.Key.Tile, 0),
                lease.Lease))
            .ToArray();
        var permutations = new[]
        {
            new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 },
            new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 },
        };
        string[]? expected = null;
        foreach (var permutation in permutations)
        {
            using var plan = planner.PrepareFrame(
                permutation.Select(index => items[index]).ToArray(),
                Viewport(0),
                CancellationToken.None);
            var actual = plan.Placements.Select(placement => placement.GroupId).ToArray();
            Assert.Equal(new[] { "isolated", "overlap-high" }, actual);
            expected ??= actual;
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task PrepareFrame_ProducesExactPayloadAndRetainsBitmapMemory()
    {
        var bitmap = new byte[] { 1, 2, 3, 4 };
        await using var runtime = CreateRuntime(
            "A",
            _ => new GlyphRecord(65, bitmap, 2, 2, 17, 19, -3, 5, 23),
            "{\"text-color\":\"#12345678\",\"text-opacity\":0.25,\"text-halo-color\":\"#90abcdef\",\"text-halo-width\":2,\"text-halo-blur\":3}");
        using var prepared = Prepare(runtime, "A");
        var leaseData = CreateLease(prepared.Tile, prepared);
        using var plan = CreatePlanner(runtime, _ => prepared).PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), leaseData.Lease) },
            Viewport(0),
            CancellationToken.None);

        var placement = Assert.Single(plan.Placements);
        Assert.Equal("src", prepared.SourceId);
        Assert.Equal(24, placement.TextSizeLogical);
        Assert.Equal((byte)0x12, placement.Color.R);
        Assert.Equal((byte)0x34, placement.Color.G);
        Assert.Equal((byte)0x56, placement.Color.B);
        Assert.Equal((byte)0x78, placement.Color.A);
        Assert.Equal(0.25, placement.Opacity);
        Assert.Equal((byte)0x90, placement.HaloColor.R);
        Assert.Equal((byte)0xab, placement.HaloColor.G);
        Assert.Equal((byte)0xcd, placement.HaloColor.B);
        Assert.Equal((byte)0xef, placement.HaloColor.A);
        Assert.Equal(2, placement.HaloWidth);
        Assert.Equal(3, placement.HaloBlur);
        var glyph = Assert.Single(placement.Glyphs);
        Assert.Equal(65, glyph.CodePoint);
        Assert.Equal(2, glyph.BitmapWidth);
        Assert.Equal(2, glyph.BitmapHeight);
        Assert.Equal((uint)17, glyph.Width);
        Assert.Equal((uint)19, glyph.Height);
        Assert.Equal(-3, glyph.Left);
        Assert.Equal(5, glyph.Top);
        Assert.Equal((uint)23, glyph.Advance);
        Assert.Equal(0, glyph.LineIndex);
        Assert.True(MemoryMarshal.TryGetArray(glyph.Bitmap, out var segment));
        Assert.Same(bitmap, segment.Array);
    }

    [Fact]
    public async Task PrepareFrame_RejectsForeignMissingAndDuplicateWinners()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var candidate = ManualCandidate("winner", PointLabelOrderMode.Source, null, null, 1);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate }, 0),
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        var leaseData = CreateLease(new TileId(0, 0, 0));
        var item = new[]
        {
            new LabelFrameItem<FakePreparedTile>(new TilePlacement(leaseData.Lease.Key.Tile, 0), leaseData.Lease),
        };
        var foreign = candidate.FrameCandidate with { GroupId = "foreign" };
        hooks.Resolver = (_, _) => new[] { new ResolvedLabelPlacement(foreign, foreign.ScreenAnchor) };
        Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            item, Viewport(0), CancellationToken.None));

        hooks.Resolver = (_, _) => Array.Empty<ResolvedLabelPlacement>();
        using (var empty = planner.PrepareFrame(item, Viewport(0), CancellationToken.None))
        {
            Assert.Empty(empty.Placements);
        }

        hooks.Resolver = (_, _) => new[]
        {
            new ResolvedLabelPlacement(candidate.FrameCandidate, candidate.FrameCandidate.ScreenAnchor),
            new ResolvedLabelPlacement(candidate.FrameCandidate, candidate.FrameCandidate.ScreenAnchor),
        };
        Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            item, Viewport(0), CancellationToken.None));
    }

    [Fact]
    public async Task PrepareFrame_JoinsByFullWinnerKeyAndDoesNotLeakLosers()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var variant0 = ManualCandidate("paired", PointLabelOrderMode.Source, null, null, 1, variantId: 0, textSize: 11);
        var variant1 = ManualCandidate("paired", PointLabelOrderMode.Source, null, null, 1, variantId: 1, textSize: 22);
        var loser = ManualCandidate("loser", PointLabelOrderMode.Source, null, null, 2, textSize: 33);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { variant0, variant1, loser }, 0),
            Resolver = (_, _) => new[]
            {
                new ResolvedLabelPlacement(variant1.FrameCandidate, variant1.FrameCandidate.ScreenAnchor),
            },
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        var lease = CreateLease(new TileId(0, 0, 0));
        using var plan = planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(lease.Lease.Key.Tile, 0), lease.Lease) },
            Viewport(0), CancellationToken.None);

        var placement = Assert.Single(plan.Placements);
        Assert.Equal("paired", placement.GroupId);
        Assert.Equal(22, placement.TextSizeLogical);
    }

    [Fact]
    public async Task PrepareFrame_DrawOrderUsesVariantThenRoleAfterStableKey()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var candidates = new[]
        {
            ManualCandidate("ordered", PointLabelOrderMode.Source, null, null, 1, variantId: 1, role: LabelRole.Icon, codePoint: 68),
            ManualCandidate("ordered", PointLabelOrderMode.Source, null, null, 1, variantId: 0, role: LabelRole.Text, codePoint: 65),
            ManualCandidate("ordered", PointLabelOrderMode.Source, null, null, 1, variantId: 1, role: LabelRole.Text, codePoint: 67),
            ManualCandidate("ordered", PointLabelOrderMode.Source, null, null, 1, variantId: 0, role: LabelRole.Icon, codePoint: 66),
        };
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(candidates, 0),
            Resolver = (input, _) => input.Select(candidate => new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor)).ToArray(),
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        var lease = CreateLease(new TileId(0, 0, 0));
        using var plan = planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(lease.Lease.Key.Tile, 0), lease.Lease) },
            Viewport(0), CancellationToken.None);

        Assert.Equal(new[] { 65, 66, 67, 68 }, plan.Placements.Select(placement => placement.Glyphs[0].CodePoint));
    }

    [Fact]
    public async Task PrepareFrame_DrawOrderUsesAllModeKeysAndStableTieBreakers()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var candidates = new[]
        {
            ManualCandidate("source-high", PointLabelOrderMode.Source, null, null, 2, codePoint: 65),
            ManualCandidate("source-low", PointLabelOrderMode.Source, null, null, 1, codePoint: 66),
            ManualCandidate("explicit-high", PointLabelOrderMode.ExplicitSortKey, 4, null, 4, codePoint: 67),
            ManualCandidate("explicit-low", PointLabelOrderMode.ExplicitSortKey, 4, null, 3, codePoint: 68),
            ManualCandidate("viewport-high", PointLabelOrderMode.ViewportY, -10, 10, 6, codePoint: 69),
            ManualCandidate("viewport-low", PointLabelOrderMode.ViewportY, -10, 10, 5, codePoint: 70),
        };
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(candidates, 0),
            Resolver = (input, _) => input.Select(candidate => new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor)).ToArray(),
        };
        var lease = CreateLease(prepared.Tile);

        using var plan = CreatePlanner(runtime, _ => prepared, hooks).PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), lease.Lease) },
            Viewport(0),
            CancellationToken.None);

        Assert.Equal(
            new[] { 66, 65, 68, 67, 69, 70 },
            plan.Placements.Select(placement => placement.Glyphs[0].CodePoint));
    }

    [Fact]
    public async Task PrepareFrame_ExplicitSortKeyOrdersFiniteKeysBeforeStableTieBreak()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var candidates = new[]
        {
            ManualCandidate("explicit-high", PointLabelOrderMode.ExplicitSortKey, 5, null, 1, codePoint: 65),
            ManualCandidate("explicit-tie-b", PointLabelOrderMode.ExplicitSortKey, 3, null, 4, codePoint: 66),
            ManualCandidate("explicit-low", PointLabelOrderMode.ExplicitSortKey, 1, null, 2, codePoint: 67),
            ManualCandidate("explicit-tie-a", PointLabelOrderMode.ExplicitSortKey, 3, null, 3, codePoint: 68),
        };
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(candidates.Reverse().ToArray(), 0),
            Resolver = (input, _) => input.Select(candidate => new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor)).ToArray(),
        };
        var lease = CreateLease(prepared.Tile);
        using var plan = CreatePlanner(runtime, _ => prepared, hooks).PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), lease.Lease) },
            Viewport(0),
            CancellationToken.None);

        Assert.Equal(
            new[] { 67, 68, 66, 65 },
            plan.Placements.Select(placement => placement.Glyphs[0].CodePoint));
    }

    [Fact]
    public async Task PrepareFrame_CancellationRollsBackPinsAndPreservesPrimaryException()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var tile = new TileId(0, 0, 0);
        var first = CreateLease(tile);
        var second = CreateLease(tile);
        using var cancellation = new CancellationTokenSource();
        var hooks = new LabelFramePlannerTestHooks
        {
            AfterPinAcquired = count =>
            {
                if (count == 1) cancellation.Cancel();
            },
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        Assert.Throws<OperationCanceledException>(() => planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 1), second.Lease),
            },
            Viewport(0),
            cancellation.Token));
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(0, second.PinCount);

        var primary = new InvalidOperationException("extractor primary");
        first = CreateLease(tile, throwOnRelease: true);
        second = CreateLease(tile, throwOnRelease: true);
        planner = CreatePlanner(runtime, _ => throw primary);
        var actual = Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 1), second.Lease),
            },
            Viewport(0),
            CancellationToken.None));
        Assert.Same(primary, actual);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task PrepareFrame_CancellationAtPlannerResolverAndCommandBoundariesRollsBack()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        foreach (var boundary in new[] { "planner", "resolver", "command" })
        {
            using var cancellation = new CancellationTokenSource();
            var candidate = ManualCandidate("cancel", PointLabelOrderMode.Source, null, null, 1);
            var secondCandidate = ManualCandidate("cancel-second", PointLabelOrderMode.Source, null, null, 2);
            var commandCalls = 0;
            var hooks = new LabelFramePlannerTestHooks
            {
                CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate, secondCandidate }, 0),
                BeforeCandidatePlanner = boundary == "planner" ? cancellation.Cancel : null,
                BeforeResolver = boundary == "resolver" ? cancellation.Cancel : null,
                BeforeCommand = _ =>
                {
                    commandCalls++;
                    if (boundary == "command" && commandCalls == 1) cancellation.Cancel();
                },
            };
            var planner = CreatePlanner(runtime, _ => prepared, hooks);
            var lease = CreateLease(new TileId(0, 0, 0));
            Assert.Throws<OperationCanceledException>(() => planner.PrepareFrame(
                new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(lease.Lease.Key.Tile, 0), lease.Lease) },
                Viewport(0), cancellation.Token));
            Assert.Equal(1, lease.ReleaseCount);
            if (boundary == "command") Assert.Equal(1, commandCalls);
        }
    }

    [Fact]
    public async Task PrepareFrame_SynchronousPlannerResolverAndCommandThrowsRollbackAllPins()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        foreach (var boundary in new[] { "planner", "resolver", "command" })
        {
            var primary = new InvalidOperationException(boundary);
            var candidate = ManualCandidate("throw", PointLabelOrderMode.Source, null, null, 1);
            var hooks = new LabelFramePlannerTestHooks
            {
                CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate }, 0),
                BeforeCandidatePlanner = boundary == "planner" ? () => throw primary : null,
                BeforeCommand = _ =>
                {
                    if (boundary == "command") throw primary;
                },
                Resolver = boundary == "resolver"
                    ? (_, _) => throw primary
                    : null,
            };
            var planner = CreatePlanner(runtime, _ => prepared, hooks);
            var lease = CreateLease(new TileId(0, 0, 0), throwOnRelease: true);
            var actual = Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
                new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(lease.Lease.Key.Tile, 0), lease.Lease) },
                Viewport(0), CancellationToken.None));
            Assert.Same(primary, actual);
            Assert.Equal(1, lease.ReleaseCount);
        }
    }

    [Fact]
    public async Task P94c_A8_ResolverThrowReleasesFrameDrawAndLinePhasePermits()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var tile = prepared.Tile;
        var placement = new TilePlacement(tile, 0);
        var labelIdentity = new PreparedLabelIdentity(
            "src",
            tile,
            new TileContentRevision(1),
            1,
            "label",
            0,
            "roads",
            1,
            0);
        var stableOrder = new StableGroupOrderKey("src", "label", placement, 1, 0);
        var stableContent = new LineRepeatStableContentKey(
            "src",
            "roads",
            "label",
            0,
            LineSymbolRoleSet.Text,
            "A",
            new[] { "A" },
            string.Empty,
            LineRepeatFeatureDiscriminator.FromFeatureId(1));
        var presentation = new LineRepeatPresentationKey(
            24,
            0,
            0,
            0,
            0,
            0,
            0,
            allowOverlap: true,
            ignorePlacement: false,
            optional: false,
            sortKey: null,
            spacing: 20);
        var support = new LineSupportFingerprint(
            new WorldXY(0, 0),
            new WorldXY(-1, 0),
            new WorldXY(1, 0),
            new ScreenPoint(0, 0),
            new ScreenPoint(-1, 0),
            new ScreenPoint(1, 0),
            0,
            0);
        var descriptor = new LineRepeatPhaseDescriptor(
            0,
            labelIdentity,
            placement,
            MapPresentationOrigin.Target,
            stableContent,
            presentation,
            support,
            InteriorDepth: 0,
            SourcePartOrdinal: 0,
            RawRepeatOrdinal: 0,
            stableOrder,
            PrerequisiteSnapshotDigest: 1);
        var phaseKey = new LineRepeatPhaseFrameKey(
            runtime.RuntimeGeneration,
            1,
            1,
            1,
            1,
            LineRepeatPhaseInputState.Committed,
            1);
        using var resolvedPhase = runtime.LineRepeatPhaseRegistry.Resolve(phaseKey, new[] { descriptor });
        var linePermit = resolvedPhase.DetachPermit();
        Assert.NotNull(linePermit);

        var primary = new InvalidOperationException("resolver primary");
        var candidate = ManualCandidate("line-throw", PointLabelOrderMode.Source, null, null, 1);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(
                new[] { candidate },
                retryAttempts: 0,
                lineRepeatPhasePermit: linePermit,
                linePhaseAttempt: new LinePhaseAttemptResult(1, LinePhaseAttemptOutcome.Committed)),
            Resolver = (_, _) => throw primary,
        };
        var lease = CreateLease(tile);
        var planner = CreatePlanner(runtime, _ => prepared, hooks);

        var actual = Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(placement, lease.Lease) },
            Viewport(0),
            CancellationToken.None));

        Assert.Same(primary, actual);
        Assert.Equal(1, lease.ReleaseCount);
        Assert.Equal(1, runtime.FramePermitGateAcquireCount);
        Assert.Equal(1, runtime.FramePermitGateReleaseCount);
        Assert.Equal(0, runtime.ActiveFramePermitCount);
        Assert.Equal(0, runtime.LineRepeatPhaseRegistry.ActiveFrameKeyCount);
        Assert.Equal(1, runtime.LineRepeatPhaseRegistry.InactiveReplayCount);
    }

    [Fact]
    public async Task PrepareFrame_DisposeIsIdempotentAndContinuesAfterReleaseFailure()
    {
        await using var runtime = CreateRuntime();
        var tile = new TileId(0, 0, 0);
        var first = CreateLease(tile, throwOnRelease: true);
        var second = CreateLease(tile);
        var planner = CreatePlanner(runtime, _ => null);
        var plan = planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 1), second.Lease),
            },
            Viewport(0),
            CancellationToken.None);

        var exception = Assert.Throws<InvalidOperationException>(() => plan.Dispose());
        Assert.Equal("pin release", exception.Message);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
        Assert.True(plan.IsDisposed);
        Assert.Empty(plan.Placements);
        plan.Dispose();
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task PrepareFrame_EmptyAndSymbollessInputsHaveNoPinsAndDisposedLeaseRollsBack()
    {
        await using var runtime = CreateRuntime();
        var candidateCalls = 0;
        var resolverCalls = 0;
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) =>
            {
                candidateCalls++;
                return new PointLabelFrameResult(Array.Empty<PointTextCandidate>(), 0);
            },
            Resolver = (input, index) =>
            {
                resolverCalls++;
                return LabelCandidateResolver.Resolve(input, index);
            },
        };
        var planner = CreatePlanner(runtime, _ => null, hooks);
        using (var empty = planner.PrepareFrame(Array.Empty<LabelFrameItem<FakePreparedTile>>(), Viewport(0), CancellationToken.None))
        {
            Assert.Empty(empty.Placements);
        }
        Assert.Equal(0, candidateCalls);
        Assert.Equal(0, resolverCalls);

        var tile = new TileId(0, 0, 0);
        var leaseData = CreateLease(tile);
        using var symbolless = planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 0), leaseData.Lease) },
            Viewport(0), CancellationToken.None);
        Assert.Empty(symbolless.Placements);
        Assert.Equal(1, leaseData.PinCount);
        Assert.Equal(0, candidateCalls);
        Assert.Equal(0, resolverCalls);
        symbolless.Dispose();
        Assert.Equal(1, leaseData.ReleaseCount);

        var disposed = CreateLease(tile);
        disposed.Lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(tile, 0), disposed.Lease) },
            Viewport(0), CancellationToken.None));
        Assert.Equal(0, disposed.PinCount);
    }

    [Fact]
    public async Task PrepareFrame_SnapshotsNonEmptyItemsAndRunsStagesOnceAcrossMultipleTiles()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var firstTile = new TileId(0, 0, 0);
        var secondTile = new TileId(1, 0, 0);
        var first = CreateLease(firstTile);
        var second = CreateLease(secondTile);
        var items = new List<LabelFrameItem<FakePreparedTile>>
        {
            new(new TilePlacement(firstTile, 0), first.Lease),
            new(new TilePlacement(secondTile, 0), second.Lease),
        };
        var candidateCalls = 0;
        var resolverCalls = 0;
        var firstCandidate = ManualCandidate("first-tile", PointLabelOrderMode.Source, null, null, 1, tile: firstTile);
        var secondCandidate = ManualCandidate("second-tile", PointLabelOrderMode.Source, null, null, 2, tile: secondTile);
        var hooks = new LabelFramePlannerTestHooks
        {
            AfterPinAcquired = _ => items.Clear(),
            CandidateFrameFactory = (visible, _) =>
            {
                candidateCalls++;
                Assert.Equal(2, visible.Count);
                return new PointLabelFrameResult(new[] { firstCandidate, secondCandidate }, 0);
            },
            Resolver = (input, _) =>
            {
                resolverCalls++;
                return input.Select(candidate => new ResolvedLabelPlacement(candidate, candidate.ScreenAnchor)).ToArray();
            },
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);

        using var plan = planner.PrepareFrame(items, Viewport(0), CancellationToken.None);

        Assert.Equal(1, candidateCalls);
        Assert.Equal(1, resolverCalls);
        Assert.Equal(2, plan.Placements.Count);
        Assert.Equal(1, first.PinCount);
        Assert.Equal(1, second.PinCount);
    }

    [Fact]
    public async Task PrepareFrame_UsesCollisionResolverAndDoesNotLeakLoserPayload()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var winner = ManualCandidate("winner", PointLabelOrderMode.ViewportY, -100, 100, 1, codePoint: 65, allowOverlap: false);
        var loser = ManualCandidate("loser", PointLabelOrderMode.ViewportY, -50, 50, 2, codePoint: 66, allowOverlap: false);
        loser = new PointTextCandidate(
            loser.FrameCandidate with { CollisionBounds = winner.FrameCandidate.CollisionBounds },
            loser.Layout);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { winner, loser }, 0),
        };
        var lease = CreateLease(prepared.Tile);
        var planner = CreatePlanner(runtime, _ => prepared, hooks);

        using var plan = planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), lease.Lease) },
            Viewport(0),
            CancellationToken.None);

        var placement = Assert.Single(plan.Placements);
        Assert.Equal("winner", placement.GroupId);
        Assert.Equal(65, Assert.Single(placement.Glyphs).CodePoint);
        Assert.DoesNotContain(plan.Placements, candidate => candidate.GroupId == "loser");
    }

    [Fact]
    public async Task PrepareFrame_CopiesAllNonDefaultCommandPayloadFields()
    {
        await using var runtime = CreateRuntime();
        var screenPosition = new ScreenPoint(123.5, -45.25);
        var repeatIdentity = LineRepeatDisplayIdentity.FrameLocal(
            new LineRepeatPhaseFrameKey(1, 2, 3, 4, 5, LineRepeatPhaseInputState.Provisional, 6),
            7);
        var candidate = ManualCandidate(
            "payload",
            PointLabelOrderMode.Source,
            null,
            null,
            1,
            textSize: 27,
            screenPosition: screenPosition,
            rotationDegreesScreen: 17.5,
            baselineX: 3.25,
            baselineY: -2.75,
            lineRepeatDisplayIdentity: repeatIdentity);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate }, 0),
            Resolver = (input, _) => input.Select(item => new ResolvedLabelPlacement(item, item.ScreenAnchor)).ToArray(),
        };
        using var prepared = Prepare(runtime, "A");
        var lease = CreateLease(prepared.Tile);
        var planner = CreatePlanner(runtime, _ => prepared, hooks);
        using var plan = planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), lease.Lease) },
            Viewport(0),
            CancellationToken.None);

        var placement = Assert.Single(plan.Placements);
        var glyph = Assert.Single(placement.Glyphs);
        Assert.Equal("payload", placement.GroupId);
        Assert.Equal(screenPosition, placement.ScreenPosition);
        Assert.Equal(17.5, placement.RotationDegreesScreen);
        Assert.Equal(27, placement.TextSizeLogical);
        Assert.Equal(3.25, glyph.BaselineX);
        Assert.Equal(-2.75, glyph.BaselineY);
        Assert.Equal(repeatIdentity, placement.LineRepeatDisplayIdentity);
    }

    [Fact]
    public async Task A13_CommandBuiltUsesExactLeaseAndNullLeaseRecordsNothing()
    {
        var collector = new LabelPathDiagnosticCollector();
        var sink = new Sink();
        Assert.True(LabelPathDiagnosticRegistry.TryAttach(sink, collector, out var token));
        int activeScopeCount;
        try
        {
            await using var runtime = CreateRuntime(sink: sink);
            using var prepared = Prepare(runtime, "A");
            var leaseData = CreateLease(prepared.Tile);
            var items = new[]
            {
                new LabelFrameItem<FakePreparedTile>(
                    new TilePlacement(prepared.Tile, 0),
                    leaseData.Lease),
            };
            var viewport = Viewport(0);
            var frame = HostingFrameId.Create(77, 5, 9, viewport);
            using var presentationA = collector.BeginPresentation(frame);
            using var presentationB = collector.BeginPresentation(frame);
            var leaseA = Assert.IsType<LabelPathPresentationLease>(presentationA.Lease);
            var leaseB = Assert.IsType<LabelPathPresentationLease>(presentationB.Lease);

            using (var permitA = AcquirePermit(runtime))
            using (var planA = CreateCommandPlanner(runtime, prepared, "command-A").PrepareFrame(
                       items,
                       viewport,
                       leaseA,
                       permitA,
                       CancellationToken.None))
            {
                Assert.Equal("command-A", Assert.Single(planA.Placements).GroupId);
            }

            using (var permitB = AcquirePermit(runtime))
            using (var planB = CreateCommandPlanner(runtime, prepared, "command-B").PrepareFrame(
                       items,
                       viewport,
                       leaseB,
                       permitB,
                       CancellationToken.None))
            {
                Assert.Equal("command-B", Assert.Single(planB.Placements).GroupId);
            }

            presentationA.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            Assert.False(leaseA.IsActive);
            Assert.True(leaseB.IsActive);
            var completedA = Assert.Single(
                collector.GetExport().PresentationFrameBundles,
                bundle => bundle.HostingFrame == frame);
            Assert.Single(
                completedA.PresentationSnapshot.Events,
                @event => @event.Reason == LabelDiagnosticReason.CommandBuilt
                    && @event.GroupId == "command-A");
            Assert.DoesNotContain(
                completedA.PresentationSnapshot.Events,
                @event => @event.GroupId == "command-B");

            presentationB.CompletePresentation(LabelPresentationTerminalReason.RenderCompleted);
            var bundles = collector.GetExport().PresentationFrameBundles
                .Where(bundle => bundle.HostingFrame == frame)
                .ToArray();
            Assert.Equal(2, bundles.Length);
            var bundleA = Assert.Single(
                bundles,
                bundle => bundle.PresentationSnapshot.Events.Any(@event => @event.GroupId == "command-A"));
            Assert.DoesNotContain(bundleA.PresentationSnapshot.Events, @event => @event.GroupId == "command-B");
            var bundleB = Assert.Single(
                bundles,
                bundle => bundle.PresentationSnapshot.Events.Any(@event => @event.GroupId == "command-B"));
            Assert.DoesNotContain(bundleB.PresentationSnapshot.Events, @event => @event.GroupId == "command-A");

            using var nullPermit = AcquirePermit(runtime);
            using var nullPlan = CreateCommandPlanner(runtime, prepared, "command-null").PrepareFrame(
                items,
                viewport,
                presentationLease: null,
                nullPermit,
                CancellationToken.None);
            Assert.Equal("command-null", Assert.Single(nullPlan.Placements).GroupId);
            Assert.DoesNotContain(
                collector.GetExport().PresentationFrameBundles
                    .SelectMany(static bundle => bundle.PresentationSnapshot.Events),
                @event => @event.GroupId == "command-null");
        }
        finally
        {
            activeScopeCount = collector.ActiveScopeCount;
            LabelPathDiagnosticRegistry.Detach(token);
            GC.KeepAlive(sink);
            collector.Retire();
        }
        Assert.Equal(0, activeScopeCount);

        static FrameBuildPermit AcquirePermit(SymbolPreparationRuntime runtime)
        {
            Assert.True(runtime.TryAcquireFrameBuildPermit(out var permit));
            return Assert.IsType<FrameBuildPermit>(permit);
        }

        static PointTextLabelFramePlanner<FakePreparedTile> CreateCommandPlanner(
            SymbolPreparationRuntime runtime,
            PreparedSymbolTileData prepared,
            string groupId)
        {
            var candidate = ManualCandidate(
                groupId,
                PointLabelOrderMode.Source,
                null,
                null,
                stableOrdinal: 1);
            return CreatePlanner(
                runtime,
                _ => prepared,
                new LabelFramePlannerTestHooks
                {
                    CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate }, 0),
                    Resolver = (input, _) => input
                        .Select(item => new ResolvedLabelPlacement(item, item.ScreenAnchor))
                        .ToArray(),
                });
        }
    }

    [Theory]
    [InlineData("source-sort")]
    [InlineData("source-viewport")]
    [InlineData("explicit-missing")]
    [InlineData("explicit-nonfinite")]
    [InlineData("explicit-viewport")]
    [InlineData("viewport-missing")]
    [InlineData("viewport-nonfinite")]
    public async Task PrepareFrame_ValidatesEveryOrderModeKeyBeforeSorting(string shape)
    {
        await using var runtime = CreateRuntime();
        var mode = shape.StartsWith("source", StringComparison.Ordinal)
            ? PointLabelOrderMode.Source
            : shape.StartsWith("explicit", StringComparison.Ordinal)
                ? PointLabelOrderMode.ExplicitSortKey
                : PointLabelOrderMode.ViewportY;
        double? sortKey;
        if (shape == "source-sort") sortKey = 1.0;
        else if (shape is "explicit-nonfinite" or "viewport-nonfinite") sortKey = double.NaN;
        else if (shape == "explicit-missing") sortKey = null;
        else if (shape == "viewport-missing") sortKey = -1.0;
        else sortKey = 1.0;

        double? drawOrder;
        if (shape is "source-viewport" or "explicit-viewport") drawOrder = 10.0;
        else if (shape == "viewport-missing") drawOrder = null;
        else if (mode == PointLabelOrderMode.ViewportY) drawOrder = 10.0;
        else drawOrder = null;
        var candidate = ManualCandidate("invalid-order", mode, sortKey, drawOrder, 1);
        var hooks = new LabelFramePlannerTestHooks
        {
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate }, 0),
            Resolver = (input, _) => input.Select(item => new ResolvedLabelPlacement(item, item.ScreenAnchor)).ToArray(),
        };
        using var prepared = Prepare(runtime, "A");
        var lease = CreateLease(prepared.Tile);
        var planner = CreatePlanner(runtime, _ => prepared, hooks);

        Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), lease.Lease) },
            Viewport(0),
            CancellationToken.None));
    }

    [Fact]
    public async Task PrepareFrame_CallerCancellationAndReleaseFailuresPreservePrimaryOce()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");

        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        var preCanceledLease = CreateLease(new TileId(8, 0, 0));
        var preCanceledPlanner = CreatePlanner(runtime, _ => prepared);
        var preCanceledFailure = Assert.Throws<OperationCanceledException>(() => preCanceledPlanner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(
                    new TilePlacement(preCanceledLease.Lease.Key.Tile, 0),
                    preCanceledLease.Lease),
            },
            Viewport(0),
            preCanceled.Token));
        Assert.Equal(preCanceled.Token, preCanceledFailure.CancellationToken);
        Assert.Equal(0, preCanceledLease.PinCount);
        Assert.Equal(0, preCanceledLease.ReleaseCount);

        using var cancellation = new CancellationTokenSource();
        var firstRelease = new InvalidOperationException("first release");
        var secondRelease = new InvalidOperationException("second release");
        var first = CreateLease(new TileId(0, 0, 0), releaseException: firstRelease);
        var second = CreateLease(new TileId(1, 0, 0), releaseException: secondRelease);
        var hooks = new LabelFramePlannerTestHooks
        {
            AfterPinAcquired = count =>
            {
                if (count == 2) cancellation.Cancel();
            },
        };
        var planner = CreatePlanner(runtime, _ => prepared, hooks);

        var actual = Assert.Throws<OperationCanceledException>(() => planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            cancellation.Token));

        Assert.Equal(cancellation.Token, actual.CancellationToken);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);

        var primary = new InvalidOperationException("extractor primary");
        first = CreateLease(new TileId(2, 0, 0), releaseException: firstRelease);
        second = CreateLease(new TileId(3, 0, 0), releaseException: secondRelease);
        planner = CreatePlanner(runtime, _ => throw primary);
        var rollbackFailure = Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            CancellationToken.None));
        Assert.Same(primary, rollbackFailure);
        Assert.Contains(nameof(PrepareFrame_CallerCancellationAndReleaseFailuresPreservePrimaryOce), rollbackFailure.StackTrace);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task PrepareFrame_ParallelDisposeReleasesEachPinOnce()
    {
        await using var runtime = CreateRuntime();
        var first = CreateLease(new TileId(0, 0, 0));
        var second = CreateLease(new TileId(1, 0, 0));
        var planner = CreatePlanner(runtime, _ => null);
        var plan = planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            CancellationToken.None);

        var failures = new ConcurrentBag<Exception>();
        Parallel.For(0, 64, _ =>
        {
            try { plan.Dispose(); }
            catch (Exception exception) { failures.Add(exception); }
        });

        Assert.Empty(failures);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
        Assert.True(plan.IsDisposed);
    }

    [Fact]
    public async Task PrepareFrame_NonEmptySnapshotSurvivesSourceListMutation()
    {
        await using var runtime = CreateRuntime();
        using var prepared = Prepare(runtime, "A");
        var lease = CreateLease(prepared.Tile);
        var source = new List<LabelFrameItem<FakePreparedTile>>
        {
            new(new TilePlacement(prepared.Tile, 0), lease.Lease),
        };
        var candidate = ManualCandidate(
            "snapshot",
            PointLabelOrderMode.Source,
            null,
            null,
            1,
            bitmap: new byte[] { 9, 8, 7 });
        var hooks = new LabelFramePlannerTestHooks
        {
            AfterPinAcquired = _ => source.Clear(),
            CandidateFrameFactory = (_, _) => new PointLabelFrameResult(new[] { candidate }, 0),
            Resolver = (input, _) => input.Select(item => new ResolvedLabelPlacement(item, item.ScreenAnchor)).ToArray(),
        };

        var plan = CreatePlanner(runtime, _ => prepared, hooks).PrepareFrame(
            source, Viewport(0), CancellationToken.None);

        Assert.Single(plan.Placements);
        Assert.Equal("snapshot", plan.Placements[0].GroupId);

        var placementsSnapshot = plan.Placements;
        var placementSnapshot = Assert.Single(placementsSnapshot);
        var glyphsSnapshot = placementSnapshot.Glyphs;
        var glyphSnapshot = Assert.Single(glyphsSnapshot);
        var bitmapSnapshot = glyphSnapshot.Bitmap.ToArray();
        Assert.NotEmpty(bitmapSnapshot);

        plan.Dispose();

        Assert.Same(placementsSnapshot, plan.Placements);
        Assert.Same(glyphsSnapshot, placementSnapshot.Glyphs);
        Assert.Equal("snapshot", plan.Placements[0].GroupId);
        Assert.Equal(bitmapSnapshot, plan.Placements[0].Glyphs[0].Bitmap.ToArray());
    }

    [Fact]
    public async Task PrepareFrame_DisposedSecondLeaseRollsBackEarlierPins()
    {
        await using var runtime = CreateRuntime();
        var first = CreateLease(new TileId(0, 0, 0));
        var second = CreateLease(new TileId(1, 0, 0));
        second.Lease.Dispose();
        var planner = CreatePlanner(runtime, _ => null);

        Assert.Throws<ObjectDisposedException>(() => planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            CancellationToken.None));
        Assert.Equal(1, first.PinCount);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(0, second.PinCount);
    }

    [Fact]
    public async Task PrepareFrame_ZeroViewportDoesNotRequireBackendFrame()
    {
        await using var runtime = CreateRuntime(minZoom: 1);
        using var prepared = Prepare(runtime, "A");
        var lease = CreateLease(prepared.Tile);

        using var plan = CreatePlanner(runtime, _ => prepared).PrepareFrame(
            new[] { new LabelFrameItem<FakePreparedTile>(new TilePlacement(prepared.Tile, 0), lease.Lease) },
            ZeroViewport(),
            CancellationToken.None);

        Assert.Empty(plan.Placements);
    }

    [Fact]
    public async Task DisposeAndRollbackSurviveThrowingDebugListener()
    {
        await using var runtime = CreateRuntime();
        var listener = new ThrowingTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            var first = CreateLease(new TileId(0, 0, 0), throwOnRelease: true);
            var second = CreateLease(new TileId(1, 0, 0), throwOnRelease: true);
            var planner = CreatePlanner(runtime, _ => null);
            var plan = planner.PrepareFrame(
                new[]
                {
                    new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                    new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
                },
                Viewport(0),
                CancellationToken.None);
            var disposeFailure = Assert.Throws<InvalidOperationException>(() => plan.Dispose());
            Assert.Equal("pin release", disposeFailure.Message);
            Assert.Equal(1, first.ReleaseCount);
            Assert.Equal(1, second.ReleaseCount);

            var primary = new InvalidOperationException("primary");
            first = CreateLease(new TileId(0, 0, 0), throwOnRelease: true);
            second = CreateLease(new TileId(1, 0, 0), throwOnRelease: true);
            planner = CreatePlanner(runtime, _ => throw primary);
            var rollbackFailure = Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
                new[]
                {
                    new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                    new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
                },
                Viewport(0),
                CancellationToken.None));
            Assert.Same(primary, rollbackFailure);
            Assert.Equal(1, first.ReleaseCount);
            Assert.Equal(1, second.ReleaseCount);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    [Fact]
    public async Task DisposeAndRollbackKeepPrimaryWhenExceptionToStringThrows()
    {
        await using var runtime = CreateRuntime();
        var release = new ToStringThrowingException("release");
        var first = CreateLease(new TileId(0, 0, 0), releaseException: release);
        var second = CreateLease(new TileId(1, 0, 0), releaseException: release);
        var planner = CreatePlanner(runtime, _ => null);
        var plan = planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            CancellationToken.None);

        var disposeFailure = Assert.Throws<ToStringThrowingException>(() => plan.Dispose());
        Assert.Same(release, disposeFailure);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);

        var primary = new InvalidOperationException("primary");
        first = CreateLease(new TileId(2, 0, 0), releaseException: release);
        second = CreateLease(new TileId(3, 0, 0), releaseException: release);
        planner = CreatePlanner(runtime, _ => throw primary);
        var rollbackFailure = Assert.Throws<InvalidOperationException>(() => planner.PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            CancellationToken.None));
        Assert.Same(primary, rollbackFailure);
        Assert.Contains(nameof(DisposeAndRollbackKeepPrimaryWhenExceptionToStringThrows), rollbackFailure.StackTrace);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task Dispose_RethrowsFirstExceptionEncounteredInReversePinOrder()
    {
        await using var runtime = CreateRuntime();
        var firstPinException = new InvalidOperationException("first pin release");
        var reverseFirstException = new InvalidOperationException("reverse-first pin release");
        var first = CreateLease(new TileId(0, 0, 0), releaseException: firstPinException);
        var second = CreateLease(new TileId(1, 0, 0), releaseException: reverseFirstException);
        var plan = CreatePlanner(runtime, _ => null).PrepareFrame(
            new[]
            {
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(first.Lease.Key.Tile, 0), first.Lease),
                new LabelFrameItem<FakePreparedTile>(new TilePlacement(second.Lease.Key.Tile, 0), second.Lease),
            },
            Viewport(0),
            CancellationToken.None);

        var actual = Assert.Throws<InvalidOperationException>(() => plan.Dispose());
        Assert.Same(reverseFirstException, actual);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task PlannerRecordsOnlyWinningAnchorAndKeepsItWhenNoSymbolsWereEvaluated()
    {
        await using var runtime = CreateRuntime(variableAnchors: true);
        using var prepared = Prepare(runtime, "A");
        using var lease = CreateLease(prepared.Tile).Lease;
        LabelFrameItem<FakePreparedTile>[] items = [new(new(prepared.Tile, 0), lease)];
        var planner = CreatePlanner(runtime, _ => prepared);
        using var frame = planner.PrepareFrame(items, Viewport(0), default);
        var winner = Assert.Single(frame.Placements);
        var saved = Assert.Single(runtime.AnchorHistory.Snapshot()!);
        Assert.Equal(winner.GroupId, saved.Key);
        Assert.Equal(SymbolAnchor.Left, saved.Value);

        // Neither input performs a placement pass; both preserve the last resolved position.
        using var empty = planner.PrepareFrame([], Viewport(0), default);
        using var absent = CreatePlanner(runtime, _ => null).PrepareFrame(items, Viewport(0), default);
        Assert.Equal(saved, Assert.Single(runtime.AnchorHistory.Snapshot()!));
    }

    private static PointTextLabelFramePlanner<FakePreparedTile> CreatePlanner(
        SymbolPreparationRuntime runtime,
        Func<FakePreparedTile, PreparedSymbolTileData?> extractor,
        LabelFramePlannerTestHooks? hooks = null) =>
        new(new PointLabelCandidatePlanner(runtime), extractor, hooks);

    private static SymbolPreparationRuntime CreateRuntime(
        string text = "A",
        Func<int, GlyphRecord?>? glyphFactory = null,
        string? paintJson = null,
        double? minZoom = null,
        IRuntimeDiagnosticSink? sink = null,
        bool variableAnchors = false)
    {
        var json = StyleJson(text, paintJson, minZoom);
        if (variableAnchors)
            json = json.Replace("\"text-field\":", "\"text-variable-anchor\":[\"left\",\"right\"],\"text-field\":");
        var context = StyleDocumentContext.Load(Encoding.UTF8.GetBytes(json), new StyleBaseLocation("base"));
        var hooks = new SymbolPreparationRuntimeTestHooks
        {
            EnsureRangeRequested = (_, _) => GlyphEnsureResult.Accepted,
            TryGetGlyph = (_, codePoint) => glyphFactory?.Invoke(codePoint)
                ?? new GlyphRecord((uint)codePoint, ReadOnlyMemory<byte>.Empty, 8, 12, 8, 12, 0, 10, 8),
        };
        return new SymbolPreparationRuntime(
            context,
            new NoopResolver(),
            GlyphBitmapLayout.Create(0, 0),
            static () => { },
            sink: sink,
            testHooks: hooks);
    }

    private static PreparedSymbolTileData Prepare(SymbolPreparationRuntime runtime, string text)
    {
        var feature = new DecodedFeature(
            null,
            new MvtPointGeometry(new[] { new TileLocalPoint(2048, 2048) }),
            new Dictionary<string, MvtValue>());
        return runtime.PrepareTile(
            "src",
            new TileId(0, 0, 0),
            new DecodedVectorTile(new[]
            {
                new DecodedLayer("roads", 2, 4096, new[] { feature }),
            }),
            new TileContentRevision(1));
    }

    private static string StyleJson(string text, string? paintJson = null, double? minZoom = null)
    {
        var paint = paintJson is null ? string.Empty : ",\"paint\":" + paintJson;
        var minZoomJson = minZoom is null ? string.Empty : ",\"minzoom\":" + minZoom.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return "{\"version\":8,\"glyphs\":\"glyphs\",\"sources\":{\"src\":{\"type\":\"vector\",\"tiles\":[\"x\"]}},\"layers\":[{\"id\":\"label\",\"type\":\"symbol\",\"source\":\"src\",\"source-layer\":\"roads\"" + minZoomJson + ",\"layout\":{\"text-field\":\"" + text + "\",\"text-font\":[\"A\"],\"text-size\":24,\"text-line-height\":1,\"text-max-width\":0,\"icon-image\":\"\"}" + paint + "}]}";
    }

    private static ViewportSnapshot Viewport(double zoom) => new(
        new CameraState(new WorldXY(0, 0), zoom, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(512, 512), 1));

    private static ViewportSnapshot ZeroViewport() => new(
        new CameraState(new WorldXY(0, 0), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(0, 0), 1));

    private static PointTextCandidate ManualCandidate(
        string groupId,
        PointLabelOrderMode orderMode,
        double? sortKey,
        double? drawOrder,
        long stableOrdinal,
        int variantId = 0,
        double textSize = 24,
        LabelRole role = LabelRole.Text,
        int codePoint = 65,
        TileId? tile = null,
        int layerIndex = 0,
        ScreenPoint? screenPosition = null,
        double rotationDegreesScreen = 0.0,
        double baselineX = 0.0,
        double baselineY = 1.0,
        bool optional = false,
        bool allowOverlap = true,
        bool ignorePlacement = false,
        ReadOnlyMemory<byte>? bitmap = null,
        LineRepeatDisplayIdentity? lineRepeatDisplayIdentity = null)
    {
        var canonicalTile = tile ?? new TileId(0, 0, 0);
        var placement = new TilePlacement(canonicalTile, 0);
        var identity = new PreparedLabelIdentity(
            "src", canonicalTile, new TileContentRevision(1), 1, "label", 0, "roads", checked((int)stableOrdinal), 0);
        var glyph = new GlyphRecord((uint)codePoint, bitmap ?? ReadOnlyMemory<byte>.Empty, 1, 1, 1, 1, 0, 1, 1);
        var layout = new PointTextLayout(
            identity,
            placement,
            groupId,
            groupId,
            new[] { "A" },
            new[] { new PositionedGlyph(codePoint, glyph, baselineX, baselineY, 0) },
            textSize,
            rotationDegreesScreen,
            default,
            default,
            1,
            0,
            0,
            orderMode,
            drawOrder);
        var stable = new StableGroupOrderKey("src", "label", placement, stableOrdinal, 0);
        var screen = screenPosition ?? new ScreenPoint(stableOrdinal * 100, drawOrder ?? 10);
        var candidate = new FrameLabelCandidate(
            groupId,
            variantId,
            role,
            new WorldXY(stableOrdinal * 100, 0),
            screen,
            new CollisionBounds(stableOrdinal * 100, 0, stableOrdinal * 100 + 1, 1),
            sortKey,
            layerIndex,
            stable,
            Optional: optional,
            AllowOverlap: allowOverlap,
            IgnorePlacement: ignorePlacement,
            LineRepeatDisplayIdentity: lineRepeatDisplayIdentity);
        return new PointTextCandidate(candidate, layout);
    }

    private static string MethodShape(string name, Type returnType, params (string Name, Type Type)[] parameters) =>
        $"method:{name}({string.Join(',', parameters.Select(parameter => $"{parameter.Name}:{TypeDisplay(parameter.Type)}"))}):{TypeDisplay(returnType)}:static=false:generic=0";

    private static string MethodShape(
        string name,
        Type returnType,
        bool isStatic,
        params (string Name, Type Type)[] parameters) =>
        $"method:{name}({string.Join(',', parameters.Select(parameter => $"{parameter.Name}:{TypeDisplay(parameter.Type)}"))}):{TypeDisplay(returnType)}:static={isStatic.ToString().ToLowerInvariant()}:generic=0";

    private static string MethodShape(MethodInfo method) =>
        $"method:{method.Name}({string.Join(',', method.GetParameters().Select(parameter => $"{parameter.Name}:{TypeDisplay(parameter.ParameterType)}"))}):{TypeDisplay(method.ReturnType)}:static={method.IsStatic.ToString().ToLowerInvariant()}:generic={method.GetGenericArguments().Length}";

    private static string TypeDisplay(Type type)
    {
        if (type.IsByRef)
        {
            return $"{TypeDisplay(type.GetElementType()!)}&";
        }

        if (type.IsArray)
        {
            return $"{TypeDisplay(type.GetElementType()!)}[]";
        }

        if (!type.IsGenericType)
        {
            return type.FullName ?? type.Name;
        }

        var name = type.GetGenericTypeDefinition().FullName ?? type.GetGenericTypeDefinition().Name;
        var tick = name.IndexOf('`');
        if (tick >= 0)
        {
            name = name[..tick];
        }

        return $"{name}<{string.Join(',', type.GetGenericArguments().Select(TypeDisplay))}>";
    }

    private static void AssertGenericContract(Type openType, params (string Name, Type Constraint)[] expected)
    {
        var parameters = openType.GetGenericArguments();
        Assert.Equal(expected.Length, parameters.Length);
        for (var index = 0; index < parameters.Length; index++)
        {
            Assert.Equal(expected[index].Name, parameters[index].Name);
            Assert.Equal(GenericParameterAttributes.None, parameters[index].GenericParameterAttributes);
            Assert.Equal(new[] { expected[index].Constraint }, parameters[index].GetGenericParameterConstraints());
        }
    }

    private static void AssertGetterOnlyProperty(
        Type type,
        string name,
        Type expectedType,
        NullabilityInfoContext nullability,
        bool requireNotNull)
    {
        var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.NotNull(property);
        Assert.Equal(expectedType, property!.PropertyType);
        Assert.True(property.CanRead);
        Assert.False(property.CanWrite);
        Assert.NotNull(property.GetMethod);
        Assert.True(property.GetMethod!.IsPublic);
        Assert.Null(property.SetMethod);
        Assert.Empty(property.GetIndexParameters());
        if (requireNotNull)
        {
            Assert.Equal(NullabilityState.NotNull, nullability.Create(property).ReadState);
        }
    }

    private static void AssertProperties(
        Type type,
        NullabilityInfoContext nullability,
        params (string Name, Type Type, bool RequireNotNull)[] expected)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(
            expected.Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal),
            properties.Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal));
        foreach (var item in expected)
        {
            AssertGetterOnlyProperty(type, item.Name, item.Type, nullability, item.RequireNotNull);
        }
    }

    private static LeaseData CreateLease(
        TileId tile,
        PreparedSymbolTileData? prepared = null,
        bool throwOnRelease = false,
        Exception? releaseException = null)
    {
        var key = new PreparedTileKey("src", tile, new TileContentRevision(1), 1, RenderBackendKind.Skia);
        var raw = new FakePreparedTile(key);
        var counters = new LeaseData(raw);
        counters.Lease = new PreparedTileLease<FakePreparedTile>(
            key,
            _ =>
            {
                counters.PinCount++;
                return new LeaseDrawPin<FakePreparedTile>(raw, () =>
                {
                    counters.ReleaseCount++;
                    if (throwOnRelease || releaseException is not null)
                    {
                        throw releaseException ?? new InvalidOperationException("pin release");
                    }
                });
            },
            _ => counters.LeaseDisposeCount++);
        return counters;
    }

    private sealed class LeaseData(FakePreparedTile raw)
    {
        internal readonly FakePreparedTile Raw = raw;
        internal PreparedTileLease<FakePreparedTile> Lease = null!;
        internal int PinCount;
        internal int ReleaseCount;
        internal int LeaseDisposeCount;
    }

    private sealed class ThrowingTraceListener : TraceListener
    {
        public override void Write(string? message) => throw new InvalidOperationException("listener write");

        public override void WriteLine(string? message) => throw new InvalidOperationException("listener write-line");
    }

    private sealed class ToStringThrowingException(string message) : Exception(message)
    {
        public override string ToString() => throw new InvalidOperationException("ToString failure");
    }

    private sealed class FakePreparedTile(PreparedTileKey key) : IPreparedTile
    {
        public PreparedTileKey Key { get; } = key;
        public IReadOnlyList<IPreparedDrawable> Drawables { get; } = Array.Empty<IPreparedDrawable>();
        internal bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class NoopResolver : IStyleAssetResolver
    {
        public ValueTask<StyleAssetResult> ResolveAsync(GlyphAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());

        public ValueTask<StyleAssetResult> ResolveAsync(SpriteAssetBindingRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StyleAssetResult>(StyleAssetResult.FromNotFound());
    }

    private sealed class Sink : IRuntimeDiagnosticSink
    {
        public void Report(RuntimeDiagnosticEvent @event) { }
    }
}
