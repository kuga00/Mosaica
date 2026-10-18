using Mosaica.Core;
using Mosaica.Rendering;

namespace Mosaica.Rendering.Tests;

public sealed class LabelCandidateResolverTests
{
    [Fact]
    public void Diagnostic_FixedOverlappingCandidatesKeepTheSameWinner()
    {
        var first = Candidate("first", stable: 1);
        var second = Candidate("second", stable: 2);
        foreach (var input in new[] { new[] { first, second }, new[] { second, first }, new[] { first, second } })
        {
            var result = LabelCandidateResolver.Resolve(input, new LabelCollisionIndex());
            var winner = Assert.Single(result);
            Assert.Equal("first", winner.Candidate.GroupId);
            Assert.Equal(first.ScreenAnchor, winner.ScreenPosition);
        }
    }

    [Fact]
    public void Diagnostic_NewHigherPriorityCandidateReplacesEarlierVisibleLabel()
    {
        // No camera motion, pixels, glyphs, icons or IO. Only candidate
        // availability changes; the resolver starts afresh for each frame.
        var first = Candidate("first", stable: 1);
        var second = Candidate("second", stable: 2);
        var before = LabelCandidateResolver.Resolve(new[] { second }, new LabelCollisionIndex());
        var after = LabelCandidateResolver.Resolve(new[] { second, first }, new LabelCollisionIndex());
        var repeated = LabelCandidateResolver.Resolve(new[] { first, second }, new LabelCollisionIndex());
        Assert.Equal("second", Assert.Single(before).Candidate.GroupId);
        Assert.Equal("first", Assert.Single(after).Candidate.GroupId);
        Assert.Equal("first", Assert.Single(repeated).Candidate.GroupId);
    }

    [Fact]
    public void P94c_A6_CollisionDiagnosticsPreserveWinnerOrderAndDropLoserPayload()
    {
        var diagnostics = new LabelFrameDiagnostics();
        var required = Candidate("required", stable: 1, screenX: 0, left: 0, right: 2);
        var optional = Candidate("optional", stable: 2, optional: true, screenX: 0.5, left: 0.5, right: 1.5);
        var allowOverlap = Candidate("allow", stable: 3, allowOverlap: true, screenX: 0.5, left: 0.5, right: 1.5);
        var ignorePlacement = Candidate(
            "ignore",
            stable: 4,
            ignorePlacement: true,
            screenX: 3,
            left: 3,
            right: 4);
        var later = Candidate("later", stable: 5, screenX: 3.2, left: 3.2, right: 4.2);
        var result = LabelCandidateResolver.Resolve(
            new[] { required, optional, allowOverlap, ignorePlacement, later },
            new LabelCollisionIndex(),
            diagnostics: diagnostics);

        Assert.Equal(
            new[] { "required", "allow", "ignore", "later" },
            result.Select(static placement => placement.Candidate.GroupId));
        Assert.Equal(
            new[]
            {
                required.ScreenAnchor,
                allowOverlap.ScreenAnchor,
                ignorePlacement.ScreenAnchor,
                later.ScreenAnchor,
            },
            result.Select(static placement => placement.ScreenPosition));
        Assert.DoesNotContain(result, static placement => placement.Candidate.GroupId == "optional");
        var snapshot = diagnostics.GetSnapshot();
        Assert.Equal(1, snapshot.CollisionPasses);
        Assert.Equal(5, snapshot.CollisionEvaluations);
        Assert.Equal(4, snapshot.CollisionWinners);
    }

    [Fact]
    public void A1_OverlappingCandidatesKeepTheEarlierGroup()
    {
        var index = new LabelCollisionIndex();
        var candidates = new[]
        {
            Candidate("first", stable: 1, screenX: 1),
            Candidate("second", stable: 2, screenX: 2),
        };

        var result = LabelCandidateResolver.Resolve(candidates, index);

        Assert.Equal(new[] { "first" }, result.Select(placement => placement.Candidate.GroupId));
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void A2_NonOverlappingCandidatesBothSurvive()
    {
        var index = new LabelCollisionIndex();
        var candidates = new[]
        {
            Candidate("left", stable: 1, left: 0, right: 1),
            Candidate("right", stable: 2, left: 1, right: 2),
        };

        var result = LabelCandidateResolver.Resolve(candidates, index);

        Assert.Equal(new[] { "left", "right" }, result.Select(placement => placement.Candidate.GroupId));
        Assert.Equal(2, index.Count);
    }

    [Fact]
    public void A3_SharedEdgesAndCornersDoNotCollide()
    {
        var cases = new[]
        {
            (new CollisionBounds(0, 0, 1, 1), new CollisionBounds(1, 0, 2, 1)),
            (new CollisionBounds(0, 0, 1, 1), new CollisionBounds(0, 1, 1, 2)),
            (new CollisionBounds(0, 0, 1, 1), new CollisionBounds(1, 1, 2, 2)),
        };

        foreach (var (firstBounds, secondBounds) in cases)
        {
            var index = new LabelCollisionIndex();
            var result = LabelCandidateResolver.Resolve(
                new[]
                {
                    Candidate("first", stable: 1, bounds: firstBounds),
                    Candidate("second", stable: 2, bounds: secondBounds),
                },
                index);

            Assert.Equal(2, result.Count);
            Assert.Equal(2, index.Count);
        }
    }

    [Fact]
    public void A4_AllowOverlapAndIgnorePlacementAreIndependent()
    {
        foreach (var allowOverlap in new[] { false, true })
        {
            foreach (var ignorePlacement in new[] { false, true })
            {
                var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 2, 2) });
                var result = LabelCandidateResolver.Resolve(
                    new[]
                    {
                        Candidate(
                            "candidate",
                            stable: 1,
                            allowOverlap: allowOverlap,
                            ignorePlacement: ignorePlacement),
                    },
                    index);

                Assert.Equal(allowOverlap, result.Count == 1);
                Assert.Equal(allowOverlap && !ignorePlacement ? 2 : 1, index.Count);
            }
        }
    }

    [Fact]
    public void A5_AllowOverlapSurvivorsStillOccupy()
    {
        var index = new LabelCollisionIndex();
        var candidates = new[]
        {
            Candidate("overlapping", stable: 1, allowOverlap: true),
            Candidate("later", stable: 2),
        };

        var result = LabelCandidateResolver.Resolve(candidates, index);

        Assert.Equal(new[] { "overlapping" }, result.Select(placement => placement.Candidate.GroupId));
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void A6_IgnorePlacementSurvivorsDoNotOccupy()
    {
        var index = new LabelCollisionIndex();
        var candidates = new[]
        {
            Candidate("ignored", stable: 1, ignorePlacement: true),
            Candidate("later", stable: 2),
        };

        var result = LabelCandidateResolver.Resolve(candidates, index);

        Assert.Equal(new[] { "ignored", "later" }, result.Select(placement => placement.Candidate.GroupId));
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void A6_DiagnosticCollisionObservationNamesTheFirstBlockingWinner()
    {
        var observations = new List<LabelCollisionObservation>();
        var first = Candidate("first", stable: 1);
        var second = Candidate("second", stable: 2);

        var result = LabelCandidateResolver.Resolve(
            new[] { first, second },
            new LabelCollisionIndex(trackOwners: true),
            observations.Add);

        Assert.Single(result);
        var blocked = Assert.Single(observations, observation =>
            observation.GroupId == "second" && !observation.Placeable);
        Assert.NotNull(blocked.BlockingCandidate);
        Assert.Equal("first", blocked.BlockingCandidate!.Value.GroupId);
    }

    [Fact]
    public void A6_DiagnosticObserverCannotChangeCollisionDecisionWhenItThrows()
    {
        var result = LabelCandidateResolver.Resolve(
            new[] { Candidate("first", stable: 1), Candidate("second", stable: 2) },
            new LabelCollisionIndex(trackOwners: true),
            static _ => throw new InvalidOperationException("observer fault"));

        Assert.Single(result);
        Assert.Equal("first", result[0].Candidate.GroupId);
    }

    [Fact]
    public void CollisionBounds_NormalizeCoordinatesAndRejectNonFiniteValues()
    {
        var bounds = new CollisionBounds(3, 4, 1, 2);

        Assert.Equal(new CollisionBounds(1, 2, 3, 4), bounds);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CollisionBounds(double.NaN, 0, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CollisionBounds(0, 0, double.PositiveInfinity, 1));
    }

    [Fact]
    public void A3b_DegenerateBoundsAreEmptyAndNeverCollide()
    {
        var occupied = new CollisionBounds(0, 0, 1, 1);
        var degenerateBounds = new[]
        {
            new CollisionBounds(0.5, 0, 0.5, 1),
            new CollisionBounds(0, 0.5, 1, 0.5),
            new CollisionBounds(0.5, 0.5, 0.5, 0.5),
        };

        foreach (var degenerate in degenerateBounds)
        {
            Assert.False(occupied.Intersects(degenerate));
            Assert.False(degenerate.Intersects(occupied));
        }

        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("degenerate", stable: 1, bounds: degenerateBounds[0]),
                Candidate("occupied", stable: 2, bounds: occupied),
            },
            new LabelCollisionIndex());

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void B1_LaterLayerWinsBeforeAnyOtherOrderingKey()
    {
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("lower", layer: 1, sortKey: 0, stable: 1),
                Candidate("higher", layer: 2, sortKey: 100, stable: 2),
            },
            new LabelCollisionIndex());

        Assert.Equal(new[] { "higher" }, result.Select(placement => placement.Candidate.GroupId));
    }

    [Fact]
    public void B2_SortKeyOrdersOnlyCandidatesInTheSameLayerAndMissingComesLast()
    {
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("missing", layer: 2, sortKey: null, stable: 3),
                Candidate("two", layer: 2, sortKey: 2, stable: 2, left: 2, right: 3),
                Candidate("one", layer: 2, sortKey: 1, stable: 1, left: 4, right: 5),
            },
            new LabelCollisionIndex());

        Assert.Equal(new[] { "one", "two", "missing" }, result.Select(placement => placement.Candidate.GroupId));
    }

    [Fact]
    public void B2b_SortKeyFromAnotherLayerCannotOverrideLayerOrder()
    {
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("lower", layer: 1, sortKey: double.MinValue, stable: 1),
                Candidate("higher", layer: 2, sortKey: double.MaxValue, stable: 2),
            },
            new LabelCollisionIndex());

        Assert.Equal(new[] { "higher" }, result.Select(placement => placement.Candidate.GroupId));
    }

    [Fact]
    public void B3_DuplicateStableGroupOrderKeyIsRejectedWithoutStateMutation()
    {
        var index = new LabelCollisionIndex();
        var initial = new CollisionBounds(20, 20, 21, 21);
        index.Insert(initial);

        Assert.Throws<ArgumentException>(() => LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("first", stable: 7),
                Candidate("second", stable: 7, left: 2, right: 3),
            },
            index));
        Assert.Equal(1, index.Count);
        Assert.Equal(initial, index.Occupied[0]);
    }

    [Fact]
    public void B4_ResultIsPermutationInvariantAndUsesPassedStableKeys()
    {
        var candidates = new[]
        {
            Candidate("third", stable: 30, left: 4, right: 5),
            Candidate("first", stable: 10, left: 0, right: 1),
            Candidate("second", stable: 20, left: 2, right: 3),
        };
        var expected = new[] { "first", "second", "third" };

        foreach (var permutation in new[]
        {
            candidates,
            candidates.Reverse().ToArray(),
            new[] { candidates[1], candidates[2], candidates[0] },
            new[] { candidates[2], candidates[0], candidates[1] },
        })
        {
            var result = LabelCandidateResolver.Resolve(permutation, new LabelCollisionIndex());
            Assert.Equal(expected, result.Select(placement => placement.Candidate.GroupId));
        }
    }

    [Fact]
    public void StableGroupOrderKey_ComparesAllFourStableIdentityComponents()
    {
        var key = new StableGroupOrderKey(
            "source",
            "layer",
            new TilePlacement(new TileId(2, 1, 2), 0),
            10,
            3);

        Assert.NotEqual(key, key with
        {
            SourceLayerIdentity = new StableSourceLayerIdentity("zz", "layer"),
        });
        Assert.NotEqual(key, key with
        {
            TilePlacement = new TilePlacement(new TileId(2, 1, 2), 1),
        });
        Assert.NotEqual(key, key with { FeatureStableOrdinal = 11 });
        Assert.NotEqual(key, key with { LabelInstanceOrdinal = 4 });
        Assert.True(key.CompareTo(key with
        {
            SourceLayerIdentity = new StableSourceLayerIdentity("zz", "layer"),
        }) < 0);
        Assert.True(key.CompareTo(key with
        {
            SourceLayerIdentity = new StableSourceLayerIdentity("source", "zz"),
        }) < 0);
        Assert.True(key.CompareTo(key with
        {
            TilePlacement = new TilePlacement(new TileId(2, 1, 2), 1),
        }) < 0);
        Assert.True(key.CompareTo(key with { FeatureStableOrdinal = 11 }) < 0);
        Assert.True(key.CompareTo(key with { LabelInstanceOrdinal = 4 }) < 0);
    }

    [Fact]
    public void B6_AllInputShapeValidationFailuresLeaveCollisionStateUnchanged()
    {
        var invalidInputs = new IReadOnlyList<FrameLabelCandidate>[]
        {
            new[]
            {
                Candidate("group", stable: 1),
                Candidate("group", stable: 1),
            },
            new[]
            {
                Candidate("group", variant: 0, stable: 1, optional: false),
                Candidate("group", variant: 1, stable: 1, optional: true),
            },
            new[]
            {
                Candidate("group", variant: 0, stable: 1, allowOverlap: false),
                Candidate("group", variant: 1, stable: 1, allowOverlap: true),
            },
            new[]
            {
                Candidate("group", variant: 0, stable: 1, ignorePlacement: false),
                Candidate("group", variant: 1, stable: 1, ignorePlacement: true),
            },
            new[]
            {
                Candidate("group", variant: 0, role: LabelRole.Text, stable: 1),
                Candidate("group", variant: 0, role: LabelRole.Icon, stable: 1),
                Candidate("group", variant: 1, role: LabelRole.Text, stable: 1),
            },
            new[]
            {
                Candidate("first", stable: 1),
                Candidate("second", stable: 1, left: 2, right: 3),
            },
            new[]
            {
                Candidate("group", role: LabelRole.Text, layer: 1, stable: 1),
                Candidate("group", role: LabelRole.Icon, layer: 2, stable: 1),
            },
            new[]
            {
                Candidate("group", role: LabelRole.Text, sortKey: 1, stable: 1),
                Candidate("group", role: LabelRole.Icon, sortKey: 2, stable: 1),
            },
            new[]
            {
                Candidate(
                    "group",
                    role: LabelRole.Text,
                    stable: 1,
                    orderKey: TestOrderKey(1)),
                Candidate(
                    "group",
                    role: LabelRole.Icon,
                    stable: 1,
                    orderKey: TestOrderKey(2)),
            },
        };

        foreach (var invalid in invalidInputs)
        {
            var index = new LabelCollisionIndex(new[] { new CollisionBounds(50, 50, 51, 51) });

            Assert.Throws<ArgumentException>(() => LabelCandidateResolver.Resolve(invalid, index));
            Assert.Equal(1, index.Count);
        }
    }

    [Fact]
    public void C1_AGroupCommitsBothPlaceableRolesTogether()
    {
        var index = new LabelCollisionIndex();
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1, left: 0, right: 1),
                Candidate("group", role: LabelRole.Icon, stable: 1, left: 0, top: 1, right: 1, bottom: 2),
            },
            index);

        Assert.Equal(new[] { LabelRole.Text, LabelRole.Icon }, result.Select(placement => placement.Candidate.Role));
        Assert.Equal(2, index.Count);
    }

    [Fact]
    public void C2_OptionalTextFailureKeepsThePlaceableIcon()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1, optional: true),
                Candidate("group", role: LabelRole.Icon, stable: 1, left: 2, right: 3),
            },
            index);

        Assert.Equal(new[] { LabelRole.Icon }, result.Select(placement => placement.Candidate.Role));
        Assert.Equal(2, index.Count);
    }

    [Fact]
    public void C3_RequiredTextFailureDiscardsTheWholeGroup()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1),
                Candidate("group", role: LabelRole.Icon, stable: 1, left: 2, right: 3),
            },
            index);

        Assert.Empty(result);
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void C4_OptionalIconFailureKeepsThePlaceableText()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1, left: 2, right: 3),
                Candidate("group", role: LabelRole.Icon, stable: 1, optional: true),
            },
            index);

        Assert.Equal(new[] { LabelRole.Text }, result.Select(placement => placement.Candidate.Role));
        Assert.Equal(2, index.Count);
    }

    [Fact]
    public void C5_RequiredIconFailureDiscardsTheWholeGroup()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1, left: 2, right: 3),
                Candidate("group", role: LabelRole.Icon, stable: 1),
            },
            index);

        Assert.Empty(result);
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void C6_RequiredAllowOverlapIconDoesNotRescueRequiredTextFailure()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1),
                Candidate("group", role: LabelRole.Icon, stable: 1, allowOverlap: true),
            },
            index);

        Assert.Empty(result);
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void C7_TextOnlyAndIconOnlyGroupsAreLegal()
    {
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("text-only", role: LabelRole.Text, stable: 1),
                Candidate("icon-only", role: LabelRole.Icon, stable: 2, left: 2, right: 3),
            },
            new LabelCollisionIndex());

        Assert.Equal(new[] { "text-only", "icon-only" }, result.Select(placement => placement.Candidate.GroupId));
    }

    [Fact]
    public void C8_DiscardedGroupDoesNotLeaveStaleOccupancy()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("discarded", role: LabelRole.Text, stable: 1),
                Candidate("discarded", role: LabelRole.Icon, stable: 1, left: 2, right: 3),
                Candidate("later", role: LabelRole.Text, stable: 2, left: 2, right: 3),
            },
            index);

        Assert.Equal(new[] { "later" }, result.Select(placement => placement.Candidate.GroupId));
        Assert.Equal(2, index.Count);
    }

    [Fact]
    public void C9_RolesInTheSameGroupDoNotCollideWithEachOther()
    {
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", role: LabelRole.Text, stable: 1),
                Candidate("group", role: LabelRole.Icon, stable: 1),
            },
            new LabelCollisionIndex());

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void C10_OptionalSurvivorOccupiesUnlessIgnorePlacementIsSet()
    {
        var index = new LabelCollisionIndex();
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("optional", stable: 1, optional: true),
                Candidate("later", stable: 2),
            },
            index);

        Assert.Equal(new[] { "optional" }, result.Select(placement => placement.Candidate.GroupId));
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void C11_FirstCompleteVariantWins()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", variant: 0, role: LabelRole.Text, stable: 1, optional: true),
                Candidate("group", variant: 0, role: LabelRole.Icon, stable: 1, left: 2, right: 3),
                Candidate("group", variant: 1, role: LabelRole.Text, stable: 1, left: 4, right: 5, optional: true),
                Candidate("group", variant: 1, role: LabelRole.Icon, stable: 1, left: 6, right: 7),
            },
            index);

        Assert.All(result, placement => Assert.Equal(1, placement.Candidate.VariantId));
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void C11b_VariantsNeverMixRoles()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(10, 0, 11, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", variant: 0, role: LabelRole.Text, stable: 1, optional: true),
                Candidate("group", variant: 0, role: LabelRole.Icon, stable: 1, left: 10, right: 11, optional: true),
                Candidate("group", variant: 1, role: LabelRole.Text, stable: 1, left: 10, right: 11, optional: true),
                Candidate("group", variant: 1, role: LabelRole.Icon, stable: 1, left: 2, right: 3, optional: true),
            },
            index);

        Assert.Single(result);
        Assert.Equal(0, result[0].Candidate.VariantId);
        Assert.Equal(LabelRole.Text, result[0].Candidate.Role);
    }

    [Fact]
    public void C11c_LaterCompleteVariantBeatsEarlierPartialVariant()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", variant: 0, role: LabelRole.Text, stable: 1, optional: true),
                Candidate("group", variant: 0, role: LabelRole.Icon, stable: 1, left: 2, right: 3),
                Candidate("group", variant: 1, role: LabelRole.Text, stable: 1, left: 4, right: 5, optional: true),
                Candidate("group", variant: 1, role: LabelRole.Icon, stable: 1, left: 6, right: 7),
            },
            index);

        Assert.Equal(2, result.Count);
        Assert.All(result, placement => Assert.Equal(1, placement.Candidate.VariantId));
    }

    [Fact]
    public void C11d_WhenAllVariantsArePartialTheLowestVariantWins()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(10, 0, 11, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", variant: 0, role: LabelRole.Text, stable: 1, optional: true),
                Candidate("group", variant: 0, role: LabelRole.Icon, stable: 1, left: 10, right: 11, optional: true),
                Candidate("group", variant: 1, role: LabelRole.Text, stable: 1, left: 10, right: 11, optional: true),
                Candidate("group", variant: 1, role: LabelRole.Icon, stable: 1, left: 2, right: 3, optional: true),
            },
            index);

        Assert.Single(result);
        Assert.Equal(0, result[0].Candidate.VariantId);
        Assert.Equal(LabelRole.Text, result[0].Candidate.Role);
    }

    [Fact]
    public void C12_WhenNoVariantIsValidTheWholeGroupFails()
    {
        var index = new LabelCollisionIndex(new[] { new CollisionBounds(0, 0, 1, 1) });
        var result = LabelCandidateResolver.Resolve(
            new[]
            {
                Candidate("group", variant: 0, role: LabelRole.Text, stable: 1),
                Candidate("group", variant: 0, role: LabelRole.Icon, stable: 1, left: 2, right: 3),
                Candidate("group", variant: 1, role: LabelRole.Text, stable: 1),
                Candidate("group", variant: 1, role: LabelRole.Icon, stable: 1, left: 4, right: 5),
            },
            index);

        Assert.Empty(result);
        Assert.Equal(1, index.Count);
    }

    private static FrameLabelCandidate Candidate(
        string groupId,
        int layer = 0,
        double? sortKey = null,
        long stable = 0,
        StableGroupOrderKey? orderKey = null,
        int variant = 0,
        LabelRole role = LabelRole.Text,
        double left = 0,
        double top = 0,
        double right = 1,
        double bottom = 1,
        bool optional = false,
        bool allowOverlap = false,
        bool ignorePlacement = false,
        double screenX = 0,
        double screenY = 0,
        CollisionBounds? bounds = null) =>
        new(
            groupId,
            variant,
            role,
            new WorldXY(screenX, screenY),
            new ScreenPoint(screenX, screenY),
            bounds ?? new CollisionBounds(left, top, right, bottom),
            sortKey,
            layer,
            orderKey ?? TestOrderKey(stable),
            optional,
            allowOverlap,
            ignorePlacement);

    private static StableGroupOrderKey TestOrderKey(long ordinal) =>
        new(
            new StableSourceLayerIdentity(string.Empty, string.Empty),
            new TilePlacement(new TileId(0, 0, 0), 0),
            ordinal,
            0);
}
