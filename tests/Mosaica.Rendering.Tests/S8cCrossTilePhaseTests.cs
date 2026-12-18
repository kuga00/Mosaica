using Mosaica.Core;

namespace Mosaica.Rendering.Tests;

public sealed class S8cCrossTilePhaseTests
{
    [Fact]
    public void A1_SameWrapSeamDuplicatesDedupeCanonicallyAcrossInputOrder()
    {
        var first = Resolve([Descriptor(0, tileX: 4, anchorX: 100, interior: 2), Descriptor(1, tileX: 5, anchorX: 100.5, interior: 8)]);
        var second = Resolve([Descriptor(1, tileX: 5, anchorX: 100.5, interior: 8), Descriptor(0, tileX: 4, anchorX: 100, interior: 2)]);

        Assert.Single(first.Descriptors);
        Assert.Single(second.Descriptors);
        Assert.Equal(5, first.Descriptors[0].Descriptor.Placement.Tile.X);
        Assert.Equal(first.Descriptors[0].DisplayIdentity, second.Descriptors[0].DisplayIdentity);
        Assert.Equal(1, first.DuplicateCount);
    }

    [Fact]
    public void A1_DifferentWorldCopiesRemainDistinct()
    {
        using var result = Resolve([
            Descriptor(0, tileX: 4, anchorX: 100, wrap: 0),
            Descriptor(1, tileX: 5, anchorX: 100, wrap: 1),
        ]);

        Assert.Equal(2, result.Descriptors.Count);
        Assert.NotEqual(result.Descriptors[0].DisplayIdentity, result.Descriptors[1].DisplayIdentity);
    }

    [Theory]
    [InlineData(40, 0, 0)]
    [InlineData(100.5, 90, 0)]
    [InlineData(100.5, 0, 30)]
    public void A2_FalsePositiveGeometryMatchesRemainDistinct(double anchorX, double tangent, double supportOffset)
    {
        using var result = Resolve([
            Descriptor(0, tileX: 4, anchorX: 100),
            Descriptor(1, tileX: 5, anchorX: anchorX, tangent: tangent, supportOffset: supportOffset),
        ]);

        Assert.Equal(2, result.Descriptors.Count);
    }

    [Fact]
    public void A2_DifferentFeatureDiscriminatorsNeverMergeEvenWithIdenticalSupport()
    {
        using var result = Resolve([
            Descriptor(0, 4, 100, stable: Stable(featureId: 7)),
            Descriptor(1, 5, 100, stable: Stable(featureId: 8)),
        ]);

        Assert.Equal(2, result.Descriptors.Count);
    }

    [Fact]
    public void A3_StableAndPresentationKeysHaveIndependentValueSemanticsAndSnapshots()
    {
        var fonts = new[] { "A", "B" };
        var stable = Stable(fonts: fonts);
        fonts[0] = "changed";
        var equal = Stable(fonts: new[] { "A", "B" });
        var differentText = Stable(text: "other", fonts: new[] { "A", "B" });
        var presentationA = Presentation(textSize: 12, spacing: 250);
        var presentationB = Presentation(textSize: 18, spacing: 250);

        Assert.Equal(equal, stable);
        Assert.Equal(stable.GetHashCode(), equal.GetHashCode());
        Assert.NotEqual(differentText, stable);
        Assert.NotEqual(Stable(text: " road "), Stable(text: "road"));
        Assert.NotEqual(Stable(fonts: new[] { "B", "A" }), stable);
        Assert.NotEqual(Stable(featureId: 8), stable);
        Assert.Equal("A", stable.FontStack[0]);
        Assert.NotEqual(presentationA, presentationB);
        Assert.Equal(stable, Stable(fonts: new[] { "A", "B" }));
    }

    [Fact]
    public void A4_CameraPresentationChangesKeepRegisteredIdentity()
    {
        using var registry = new LineRepeatPhaseRegistry(7);
        using var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100, presentation: Presentation(12, 250))]);
        var identity = Assert.Single(first.Descriptors).DisplayIdentity;
        using var second = registry.Resolve(Key(2), [Descriptor(0, 5, 101, presentation: Presentation(18, 300))]);

        Assert.Equal(LineRepeatDisplayIdentityKind.Registered, identity.Kind);
        Assert.Equal(identity, Assert.Single(second.Descriptors).DisplayIdentity);
    }

    [Fact]
    public void A4_ContentChangeAllocatesNewIdentity()
    {
        using var registry = new LineRepeatPhaseRegistry(7);
        using var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        using var second = registry.Resolve(Key(2), [Descriptor(0, 4, 100, stable: Stable(text: "changed"))]);

        Assert.NotEqual(first.Descriptors[0].DisplayIdentity, second.Descriptors[0].DisplayIdentity);
    }

    [Fact]
    public void A4_TtlRetainsEightCommittedAbsencesAndExpiresOnNinth()
    {
        using var registry = new LineRepeatPhaseRegistry(9);
        using var initial = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        var identity = initial.Descriptors[0].DisplayIdentity;
        initial.Dispose();
        for (ulong revision = 2; revision <= 9; revision++)
        {
            registry.Resolve(Key(revision), []).Dispose();
        }

        using var withinRetention = registry.Resolve(Key(10), [Descriptor(0, 4, 100)]);
        Assert.Equal(identity, withinRetention.Descriptors[0].DisplayIdentity);
        withinRetention.Dispose();
        for (ulong revision = 11; revision <= 19; revision++)
        {
            registry.Resolve(Key(revision), []).Dispose();
        }

        using var expired = registry.Resolve(Key(20), [Descriptor(0, 4, 100)]);
        Assert.NotEqual(identity, expired.Descriptors[0].DisplayIdentity);
    }

    [Fact]
    public void A5_AmbiguousPriorMatchDoesNotReuseIdentity()
    {
        using var registry = new LineRepeatPhaseRegistry(12);
        using var first = registry.Resolve(Key(1), [
            Descriptor(0, 4, 98, stable: Stable(text: "same"), presentation: Presentation(12, 250)),
            Descriptor(1, 5, 102, stable: Stable(text: "same"), presentation: Presentation(13, 250)),
        ]);
        using var second = registry.Resolve(Key(2), [Descriptor(2, 4, 100, stable: Stable(text: "same"))]);

        Assert.DoesNotContain(
            second.Descriptors[0].DisplayIdentity,
            first.Descriptors.Select(static item => item.DisplayIdentity));
    }

    [Fact]
    public void A5_UniquePriorWorldAnchorIsReusedOnlyWhenCurrentSupportContainsIt()
    {
        using var registry = new LineRepeatPhaseRegistry(13);
        using var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        var identity = first.Descriptors[0].DisplayIdentity;
        using var second = registry.Resolve(Key(2), [Descriptor(0, 5, 102)]);

        Assert.Equal(identity, second.Descriptors[0].DisplayIdentity);
        Assert.Equal(new WorldXY(100, 10), second.Descriptors[0].CanonicalWorldAnchor);
        Assert.Equal(new ScreenPoint(100, 10), second.Descriptors[0].ScreenAnchor);

        using var outside = registry.Resolve(Key(3), [Descriptor(0, 6, 500)]);
        Assert.NotEqual(identity, outside.Descriptors[0].DisplayIdentity);
        Assert.Equal(new WorldXY(500, 10), outside.Descriptors[0].CanonicalWorldAnchor);
    }

    [Fact]
    public void A5_PriorAnchorOutsideCurrentSupportIsNotForcedOntoThePath()
    {
        using var registry = new LineRepeatPhaseRegistry(13);
        using var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        using var second = registry.Resolve(Key(2), [Descriptor(
            0,
            5,
            104,
            beforeDelta: -1,
            afterDelta: 1)]);

        Assert.Equal(new WorldXY(104, 10), second.Descriptors[0].CanonicalWorldAnchor);
        Assert.Equal(new ScreenPoint(104, 10), second.Descriptors[0].ScreenAnchor);
    }

    [Fact]
    public void A6_ExactFrameReplayReturnsSameMappingAndDoesNotAdvanceEpoch()
    {
        using var registry = new LineRepeatPhaseRegistry(14);
        var key = Key(1);
        using var first = registry.Resolve(key, [Descriptor(0, 4, 100)]);
        var epoch = registry.CommitEpoch;
        using var replay = registry.Resolve(key, [Descriptor(0, 4, 100)]);

        Assert.True(replay.Replayed);
        Assert.Equal(epoch, registry.CommitEpoch);
        Assert.Equal(first.Descriptors[0].DisplayIdentity, replay.Descriptors[0].DisplayIdentity);
        Assert.Equal(1, registry.ActiveFrameKeyCount);
    }

    [Fact]
    public void A6_ProvisionalReadsPriorButDoesNotCommitOrAge()
    {
        using var registry = new LineRepeatPhaseRegistry(15);
        using var committed = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        var epoch = registry.CommitEpoch;
        var provisionalKey = Key(2) with { State = LineRepeatPhaseInputState.Provisional };
        using var provisional = registry.Resolve(provisionalKey, [Descriptor(0, 5, 101)]);

        Assert.Equal(epoch, registry.CommitEpoch);
        Assert.Equal(committed.Descriptors[0].DisplayIdentity, provisional.Descriptors[0].DisplayIdentity);
        Assert.Null(provisional.Permit);
    }

    [Fact]
    public void A6_SameExactKeyDifferentDigestIsRejected()
    {
        using var registry = new LineRepeatPhaseRegistry(15);
        var key = Key(1);
        using var first = registry.Resolve(key, [Descriptor(0, 4, 100)]);

        Assert.Throws<InvalidOperationException>(() =>
            registry.Resolve(key with { InputDigest = key.InputDigest + 1 }, [Descriptor(0, 4, 100)]));
    }

    [Fact]
    public void A6_DifferentHostingSubmissionIsANewCommitKey()
    {
        using var registry = new LineRepeatPhaseRegistry(15);
        var firstKey = Key(1) with { SubmissionRevision = 10, PhaseInputRevision = 1, InputDigest = 55 };
        var secondKey = firstKey with { SubmissionRevision = 11 };
        using var first = registry.Resolve(firstKey, [Descriptor(0, 4, 100)]);
        using var second = registry.Resolve(secondKey, [Descriptor(0, 4, 100)]);

        Assert.False(second.Replayed);
        Assert.Equal(2UL, registry.CommitEpoch);
        Assert.Equal(first.Descriptors[0].DisplayIdentity, second.Descriptors[0].DisplayIdentity);
    }

    [Fact]
    public void A9_ContentReferenceCountsDistinctActiveKeysNotPermits()
    {
        using var registry = new LineRepeatPhaseRegistry(15);
        var stable = Stable();
        var firstKey = Key(1);
        var secondKey = Key(2);
        using var first = registry.Resolve(firstKey, [Descriptor(0, 4, 100, stable: stable)]);
        using var firstReplay = registry.Resolve(firstKey, [Descriptor(0, 4, 100, stable: stable)]);
        Assert.Equal(1, registry.ActiveContentReferenceCount(stable));
        using var second = registry.Resolve(secondKey, [Descriptor(0, 5, 101, stable: stable)]);
        Assert.Equal(2, registry.ActiveContentReferenceCount(stable));
        firstReplay.Dispose();
        Assert.Equal(2, registry.ActiveContentReferenceCount(stable));
        first.Dispose();
        Assert.Equal(1, registry.ActiveContentReferenceCount(stable));
        second.Dispose();
        Assert.Equal(0, registry.ActiveContentReferenceCount(stable));
    }

    [Fact]
    public void A9_RuntimeGenerationKeepsRegisteredNamespacesDisjoint()
    {
        using var firstRegistry = new LineRepeatPhaseRegistry(100);
        using var secondRegistry = new LineRepeatPhaseRegistry(101);
        using var first = firstRegistry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        using var second = secondRegistry.Resolve(Key(1) with { RuntimeGeneration = 101 }, [Descriptor(0, 4, 100)]);

        Assert.NotEqual(first.Descriptors[0].DisplayIdentity, second.Descriptors[0].DisplayIdentity);
        Assert.NotEqual(first.Descriptors[0].DisplayIdentity.ToGroupId(), second.Descriptors[0].DisplayIdentity.ToGroupId());
    }

    [Fact]
    public void A8_StableCapacityFallsBackWithoutClearingRegisteredEntries()
    {
        var options = new LineRepeatPhaseRegistryOptions(maxContentKeys: 1, maxStableInstances: 2);
        using var registry = new LineRepeatPhaseRegistry(16, options);
        using var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        using var second = registry.Resolve(Key(2), [Descriptor(1, 5, 500, stable: Stable(text: "other"))]);

        Assert.Equal(LineRepeatDisplayIdentityKind.Registered, first.Descriptors[0].DisplayIdentity.Kind);
        Assert.Equal(LineRepeatDisplayIdentityKind.FrameLocal, second.Descriptors[0].DisplayIdentity.Kind);
        Assert.Equal(1, registry.StableInstanceCount);
    }

    [Fact]
    public void A8_ActiveFrameKeyCapacityUsesDetachedFallbackWithoutRegistryMutation()
    {
        var options = new LineRepeatPhaseRegistryOptions(maxActivePhaseFrameKeys: 1);
        using var registry = new LineRepeatPhaseRegistry(17, options);
        using var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        var epoch = registry.CommitEpoch;
        using var second = registry.Resolve(Key(2), [Descriptor(1, 5, 500, stable: Stable(text: "other"))]);

        Assert.Equal(LineRepeatDisplayIdentityKind.FrameLocal, second.Descriptors[0].DisplayIdentity.Kind);
        Assert.Null(second.Permit);
        Assert.Equal(epoch, registry.CommitEpoch);
        Assert.Equal(1, registry.ActiveFrameKeyCount);
    }

    [Fact]
    public void A8_PermitCapacityFallsBackWithoutChangingLiveCount()
    {
        var options = new LineRepeatPhaseRegistryOptions(maxPermitsPerPhaseFrameKey: 1);
        using var registry = new LineRepeatPhaseRegistry(18, options);
        var key = Key(1);
        using var first = registry.Resolve(key, [Descriptor(0, 4, 100)]);
        using var second = registry.Resolve(key, [Descriptor(0, 4, 100)]);

        Assert.NotNull(first.Permit);
        Assert.Null(second.Permit);
        Assert.Equal(LineRepeatDisplayIdentityKind.FrameLocal, second.Descriptors[0].DisplayIdentity.Kind);
    }

    [Fact]
    public void A8_DeterministicLruEvictsOnlyTheOldestInactiveContent()
    {
        var options = new LineRepeatPhaseRegistryOptions(maxContentKeys: 2, maxStableInstances: 3);
        using var registry = new LineRepeatPhaseRegistry(18, options);
        var a = Stable(text: "A");
        var b = Stable(text: "B");
        var c = Stable(text: "C");
        LineRepeatDisplayIdentity identityA;
        LineRepeatDisplayIdentity identityB;
        using (var first = registry.Resolve(Key(1), [Descriptor(0, 4, 100, stable: a)]))
            identityA = first.Descriptors[0].DisplayIdentity;
        using (var second = registry.Resolve(Key(2), [Descriptor(0, 5, 300, stable: b)]))
            identityB = second.Descriptors[0].DisplayIdentity;
        using (var touchA = registry.Resolve(Key(3), [Descriptor(0, 4, 100, stable: a)]))
            Assert.Equal(identityA, touchA.Descriptors[0].DisplayIdentity);
        using (var admitC = registry.Resolve(Key(4), [Descriptor(0, 6, 500, stable: c)])) { }
        using var returnA = registry.Resolve(Key(5), [Descriptor(0, 4, 100, stable: a)]);
        using var returnB = registry.Resolve(Key(6), [Descriptor(0, 5, 300, stable: b)]);

        Assert.Equal(identityA, returnA.Descriptors[0].DisplayIdentity);
        Assert.NotEqual(identityB, returnB.Descriptors[0].DisplayIdentity);
    }

    [Fact]
    public void A8_StableInstanceCapEvictsDeterministicInactiveVictimAndAdmitsCandidate()
    {
        static (bool A, bool B, bool C, LineRepeatDisplayIdentityKind NewKind) Resolve(bool reverse)
        {
            var options = new LineRepeatPhaseRegistryOptions(maxContentKeys: 4, maxStableInstances: 2);
            using var registry = new LineRepeatPhaseRegistry(24, options);
            var aKey = Stable(text: "A");
            var bKey = Stable(text: "B");
            var cKey = Stable(text: "C");
            var a = Descriptor(0, 4, 100, stable: aKey);
            var b = Descriptor(1, 5, 300, stable: bKey);
            using (registry.Resolve(Key(1), reverse ? [b, a] : [a, b])) { }
            using var next = registry.Resolve(
                Key(2),
                [Descriptor(0, 6, 500, stable: cKey)]);
            return (
                registry.ContainsStableContentForTesting(aKey),
                registry.ContainsStableContentForTesting(bKey),
                registry.ContainsStableContentForTesting(cKey),
                next.Descriptors[0].DisplayIdentity.Kind);
        }

        var forward = Resolve(reverse: false);
        var reverse = Resolve(reverse: true);
        Assert.Equal(forward, reverse);
        Assert.False(forward.A);
        Assert.True(forward.B);
        Assert.True(forward.C);
        Assert.Equal(LineRepeatDisplayIdentityKind.Registered, forward.NewKind);
    }

    [Fact]
    public void A8_StableInstanceCapNeverEvictsPinnedVictim()
    {
        var options = new LineRepeatPhaseRegistryOptions(maxContentKeys: 2, maxStableInstances: 1);
        using var registry = new LineRepeatPhaseRegistry(25, options);
        using var pinned = registry.Resolve(Key(1), [Descriptor(0, 4, 100, stable: Stable(text: "A"))]);
        using var rejected = registry.Resolve(Key(2), [Descriptor(0, 5, 300, stable: Stable(text: "B"))]);

        Assert.Equal(LineRepeatDisplayIdentityKind.Registered, pinned.Descriptors[0].DisplayIdentity.Kind);
        Assert.Equal(LineRepeatDisplayIdentityKind.FrameLocal, rejected.Descriptors[0].DisplayIdentity.Kind);
        Assert.Equal(1, registry.StableInstanceCount);
    }

    [Fact]
    public void A8_MixedCommitProtectsFutureReusedPriorBeforeNewAdmission()
    {
        static (LineRepeatDisplayIdentity A, LineRepeatDisplayIdentity C, bool BPresent) Run(bool reverse)
        {
            var options = new LineRepeatPhaseRegistryOptions(maxContentKeys: 2, maxStableInstances: 2);
            using var registry = new LineRepeatPhaseRegistry(26, options);
            var a = Stable(text: "A");
            var b = Stable(text: "B");
            var c = Stable(text: "C");
            LineRepeatDisplayIdentity originalA;
            using (var seed = registry.Resolve(
                       Key(1),
                       [
                           Descriptor(0, 4, 100, stable: a),
                           Descriptor(1, 5, 300, stable: b),
                       ]))
            {
                originalA = seed.Descriptors.Single(item =>
                    item.Descriptor.StableContentKey.Equals(a)).DisplayIdentity;
            }

            var newC = Descriptor(0, 6, 500, stable: c, interior: 100);
            var reusedA = Descriptor(1, 4, 101, stable: a, interior: 1);
            using (var mixed = registry.Resolve(
                       Key(2),
                       reverse ? [reusedA, newC] : [newC, reusedA]))
            {
                var mappedA = mixed.Descriptors.Single(item =>
                    item.Descriptor.StableContentKey.Equals(a)).DisplayIdentity;
                var mappedC = mixed.Descriptors.Single(item =>
                    item.Descriptor.StableContentKey.Equals(c)).DisplayIdentity;
                Assert.Equal(originalA, mappedA);
                Assert.Equal(LineRepeatDisplayIdentityKind.Registered, mappedC.Kind);
                Assert.True(registry.ContainsStableContentForTesting(a));
                Assert.True(registry.ContainsStableContentForTesting(c));
                Assert.False(registry.ContainsStableContentForTesting(b));
                Assert.True(registry.ActiveContentReferenceCount(a) > 0);
                Assert.True(registry.ActiveContentReferenceCount(c) > 0);
            }

            Assert.Equal(0, registry.ActiveContentReferenceCount(a));
            Assert.Equal(0, registry.ActiveContentReferenceCount(c));
            using var next = registry.Resolve(
                Key(3),
                [
                    Descriptor(0, 4, 102, stable: a),
                    Descriptor(1, 6, 501, stable: c),
                ]);
            return (
                next.Descriptors.Single(item => item.Descriptor.StableContentKey.Equals(a)).DisplayIdentity,
                next.Descriptors.Single(item => item.Descriptor.StableContentKey.Equals(c)).DisplayIdentity,
                registry.ContainsStableContentForTesting(b));
        }

        var forward = Run(reverse: false);
        var reverse = Run(reverse: true);
        Assert.Equal(forward, reverse);
        Assert.False(forward.BPresent);
    }

    [Fact]
    public void A8_CapacityAdmissionIsCanonicalAcrossInputPermutation()
    {
        static (string[] Registered, string[] FrameLocal) ResolveOrder(params LineRepeatPhaseDescriptor[] descriptors)
        {
            var options = new LineRepeatPhaseRegistryOptions(maxContentKeys: 1, maxStableInstances: 1);
            using var registry = new LineRepeatPhaseRegistry(22, options);
            using var result = registry.Resolve(Key(1), descriptors);
            return (
                result.Descriptors
                    .Where(static item => item.DisplayIdentity.Kind == LineRepeatDisplayIdentityKind.Registered)
                    .Select(static item => item.Descriptor.StableContentKey.ResolvedText)
                    .ToArray(),
                result.Descriptors
                    .Where(static item => item.DisplayIdentity.Kind == LineRepeatDisplayIdentityKind.FrameLocal)
                    .Select(static item => item.Descriptor.StableContentKey.ResolvedText)
                    .ToArray());
        }

        var a = Descriptor(0, 4, 100, stable: Stable(text: "A"), interior: 10);
        var b = Descriptor(1, 5, 500, stable: Stable(text: "B"), interior: 1);
        var forward = ResolveOrder(a, b);
        var reverse = ResolveOrder(b, a);
        Assert.Equal(forward.Registered, reverse.Registered);
        Assert.Equal(forward.FrameLocal, reverse.FrameLocal);
        Assert.Single(forward.Registered);
        Assert.Single(forward.FrameLocal);
    }

    [Fact]
    public void A6_ProvisionalStaleUsesDedicatedNonCollidingIdentityAndNeverCommits()
    {
        using var registry = new LineRepeatPhaseRegistry(23);
        using var result = registry.ResolveProvisionalStale([Descriptor(0, 4, 100)], 9, 10, 11);

        var identity = Assert.Single(result.Descriptors).DisplayIdentity;
        Assert.Equal(LineRepeatDisplayIdentityKind.ProvisionalStale, identity.Kind);
        Assert.Equal(9UL, identity.PresentationTokenIdentity);
        Assert.Equal(10UL, identity.BuildAttemptSequence);
        Assert.Equal(0UL, registry.CommitEpoch);
        Assert.Null(result.Permit);
    }

    [Fact]
    public void A9_DisposeClearsRegistryAndPermitReleaseIsIdempotent()
    {
        var registry = new LineRepeatPhaseRegistry(19);
        var result = registry.Resolve(Key(1), [Descriptor(0, 4, 100)]);
        var permit = result.DetachPermit();
        registry.Dispose();
        permit?.Dispose();
        permit?.Dispose();

        Assert.Equal(0, registry.ContentKeyCount);
        Assert.Equal(0, registry.ActiveFrameKeyCount);
        result.Dispose();
    }

    [Fact]
    public void A10_DisplayIdentityClosedTagsAreLosslessAndDisjoint()
    {
        var key = Key(3);
        var registered = LineRepeatDisplayIdentity.Registered(4, ulong.MaxValue);
        var frame = LineRepeatDisplayIdentity.FrameLocal(key, int.MaxValue);
        var stale = LineRepeatDisplayIdentity.ProvisionalStale(4, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, int.MaxValue);

        Assert.Equal(3, new[] { registered, frame, stale }.Distinct().Count());
        Assert.Equal(LineRepeatDisplayIdentityKind.Registered, registered.Kind);
        Assert.Equal(ulong.MaxValue, registered.Sequence);
        Assert.Equal(key, frame.FrameKey);
        Assert.Equal(ulong.MaxValue, stale.BuildAttemptSequence);
        Assert.DoesNotContain(registered.ToGroupId(), new[] { frame.ToGroupId(), stale.ToGroupId() });
        Assert.StartsWith("lr:r:", registered.ToGroupId(), StringComparison.Ordinal);
        Assert.StartsWith("lr:f:", frame.ToGroupId(), StringComparison.Ordinal);
        Assert.StartsWith("lr:s:", stale.ToGroupId(), StringComparison.Ordinal);
    }

    [Fact]
    public void A10_DefaultDisplayIdentityCannotBecomeAGroupId()
    {
        var identity = default(LineRepeatDisplayIdentity);
        Assert.Throws<InvalidOperationException>(() => identity.ToGroupId());
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_PackedAttemptSequenceUsesOneCasAndExhaustsWithoutCarry()
    {
        var maximum = LinePhasePresentationTokenOptions.MaxBuildAttemptSequence;
        var token = new LinePhasePresentationToken(
            1,
            2,
            3,
            new LinePhasePresentationTokenOptions(initialBuildAttemptSequence: maximum - 1));

        Assert.True(token.TryAcquireBuildAttempt(out var owner, out var sequence));
        Assert.Equal(maximum - 1, sequence);
        Assert.Equal(maximum, token.NextBuildAttemptSequence);
        Assert.Equal(1, token.BuildPermitCount);
        var word = token.PackedWord;
        Assert.False(token.TryAcquireBuildAttempt(out var rejected, out _));
        Assert.Null(rejected);
        Assert.Equal(word, token.PackedWord);
        owner!.Dispose();
        token.RequestRetire();
        await token.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_RetireBeforePackedClaimRejectsClaimAndReleasesPermitOnce()
    {
        var token = new LinePhasePresentationToken(1, 2, 3);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
        using var reserved = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        owner!.AfterClaimReservedForTesting = () =>
        {
            reserved.Set();
            proceed.Wait(TimeSpan.FromSeconds(2));
        };
        var claimTask = Task.Run(() => owner.TryAcquireCommitClaim(out var claim) ? claim : null);
        Assert.True(reserved.Wait(TimeSpan.FromSeconds(2)));
        token.RequestRetire();
        owner.Dispose();
        proceed.Set();
        Assert.Null(await claimTask.WaitAsync(TimeSpan.FromSeconds(2)));
        await token.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(token.IsDrained);
        Assert.Equal(0, token.BuildPermitCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A6_PackedClaimBeforeRetireKeepsRetireBitUntilClaimAndPermitDrain()
    {
        var token = new LinePhasePresentationToken(1, 2, 3);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
        using var packed = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        owner!.AfterPackedClaimForTesting = () =>
        {
            packed.Set();
            proceed.Wait(TimeSpan.FromSeconds(2));
        };
        var claimTask = Task.Run(() => owner.TryAcquireCommitClaim(out var claim) ? claim : null);
        Assert.True(packed.Wait(TimeSpan.FromSeconds(2)));
        token.RequestRetire();
        owner.Dispose();
        proceed.Set();
        var claim = Assert.IsType<LinePhaseCommitClaimOwner>(await claimTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(token.RetireRequested);
        Assert.Equal(1, token.CommitClaimCount);
        Assert.False(token.DrainCompletion.IsCompleted);
        claim.Dispose();
        await token.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(token.RetireRequested);
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_DoubleOwnerAndClaimReleaseAreNoOps()
    {
        var token = new LinePhasePresentationToken(1, 2, 3);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
        Assert.True(owner!.TryAcquireCommitClaim(out var claim));
        Assert.False(owner.TryAcquireCommitClaim(out var duplicate));
        Assert.Null(duplicate);
        owner.Dispose();
        owner.Dispose();
        claim!.Dispose();
        claim.Dispose();
        token.RequestRetire();
        await token.DrainCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A9_ConcurrentDoubleClaimHasExactlyOneWinner()
    {
        var token = new LinePhasePresentationToken(1, 2, 3);
        Assert.True(token.TryAcquireBuildAttempt(out var owner, out _));
        using var start = new ManualResetEventSlim();
        var claims = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return owner!.TryAcquireCommitClaim(out var claim) ? claim : null;
        })).ToArray();
        start.Set();
        await Task.WhenAll(claims).WaitAsync(TimeSpan.FromSeconds(2));

        var winner = Assert.Single(claims.Select(static task => task.Result).OfType<LinePhaseCommitClaimOwner>());
        winner.Dispose();
        owner!.Dispose();
        Assert.Equal(0, token.BuildPermitCount);
        Assert.Equal(0, token.CommitClaimCount);
    }

    [Fact]
    public void A9_BuildPermitExactCapacityRejectsWithoutStateMutation()
    {
        var token = new LinePhasePresentationToken(
            1,
            2,
            3,
            new LinePhasePresentationTokenOptions(maxBuildPermits: 2));
        Assert.True(token.TryAcquireBuildAttempt(out var first, out _));
        Assert.True(token.TryAcquireBuildAttempt(out var second, out _));
        var word = token.PackedWord;
        Assert.False(token.TryAcquireBuildAttempt(out var third, out _));
        Assert.Null(third);
        Assert.Equal(word, token.PackedWord);
        first!.Dispose();
        second!.Dispose();
    }

    private static LineRepeatPhaseResolveResult Resolve(IReadOnlyList<LineRepeatPhaseDescriptor> descriptors)
    {
        var registry = new LineRepeatPhaseRegistry(1);
        var result = registry.Resolve(Key(1), descriptors);
        result.Permit?.Dispose();
        return result;
    }

    private static LineRepeatPhaseFrameKey Key(ulong revision) =>
        new(1, 1, 1, 0x1234, revision, LineRepeatPhaseInputState.Committed, 0x1000 + revision);

    private static LineRepeatStableContentKey Stable(
        string text = "road",
        IReadOnlyList<string>? fonts = null,
        ulong featureId = 7) =>
        new(
            "source",
            "roads",
            "road-label",
            4,
            text,
            fonts ?? new[] { "A", "B" },
            LineRepeatFeatureDiscriminator.FromFeatureId(featureId));

    private static LineRepeatPresentationKey Presentation(double textSize = 12, double spacing = 250) =>
        new(textSize, 0, 0, 0, 0, 0, 2, false, false, false, null, spacing);

    private static LineRepeatPhaseDescriptor Descriptor(
        int ordinal,
        int tileX,
        double anchorX,
        int wrap = 0,
        double tangent = 0,
        double supportOffset = 0,
        double interior = 1,
        LineRepeatStableContentKey? stable = null,
        LineRepeatPresentationKey? presentation = null,
        double beforeDelta = -10,
        double afterDelta = 10)
    {
        var placement = new TilePlacement(new TileId(4, tileX, 3), wrap);
        var anchor = new WorldXY(anchorX, 10);
        var before = new WorldXY(anchorX + beforeDelta, 10 + supportOffset);
        var after = new WorldXY(anchorX + afterDelta, 10 + supportOffset);
        var support = new LineSupportFingerprint(
            anchor,
            before,
            after,
            new ScreenPoint(anchorX, 10),
            new ScreenPoint(anchorX + beforeDelta, 10 + supportOffset),
            new ScreenPoint(anchorX + afterDelta, 10 + supportOffset),
            tangent,
            wrap);
        var identity = new PreparedLabelIdentity(
            "source",
            placement.Tile,
            new TileContentRevision(1),
            1,
            "road-label",
            4,
            "roads",
            ordinal,
            ordinal);
        return new LineRepeatPhaseDescriptor(
            ordinal,
            identity,
            placement,
            MapPresentationOrigin.Target,
            stable ?? Stable(),
            presentation ?? Presentation(),
            support,
            interior,
            0,
            ordinal,
            new StableGroupOrderKey("source", "road-label", placement, ordinal, ordinal));
    }
}
