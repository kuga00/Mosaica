namespace Mosaica.UI.Avalonia.Tests;

public sealed class PresentationLifetimeTests
{
    [Fact]
    public void AcquiredLeaseSurvivesCloseAndReleasesExactlyOnce()
    {
        var resource = new Resource();
        var box = new PresentationLifetime<Resource>(resource);
        var lease = box.TryAcquire();
        Assert.NotNull(lease);
        box.Close(); box.Close();
        Assert.Null(box.TryAcquire());
        Assert.Same(resource, lease.Value);
        Assert.Equal(0, resource.Releases);
        lease.Dispose(); lease.Dispose(); box.Close();
        Assert.Equal(1, resource.Releases);
    }

    [Fact]
    public void CloseWithoutLeaseReleasesExactlyOnce()
    {
        var resource = new Resource();
        var box = new PresentationLifetime<Resource>(resource);
        box.Close(); box.Close();
        Assert.Null(box.TryAcquire());
        Assert.Equal(1, resource.Releases);
    }

    [Fact]
    public void CloseWithoutLeaseReleasesImmediatelyEvenWhenCleanupThrows()
    {
        var resource = new Resource { Throw = true };
        var box = new PresentationLifetime<Resource>(resource);
        Assert.Throws<InvalidOperationException>(box.Close);
        box.Close();
        Assert.Null(box.TryAcquire());
        Assert.Equal(1, resource.Releases);
    }

    [Fact]
    public void FinallyReturnsLastLeaseAfterCleanupFailure()
    {
        var resource = new Resource { Throw = true };
        var box = new PresentationLifetime<Resource>(resource);
        var lease = box.TryAcquire()!;
        box.Close();
        Assert.Throws<InvalidOperationException>(lease.Dispose);
        lease.Dispose(); box.Close();
        Assert.Equal(1, resource.Releases);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void AcquireCheckAndIncrementCannotBeSplitByClose()
    {
        var resource = new Resource();
        var box = new PresentationLifetime<Resource>(resource);
        using var checkedOpen = new ManualResetEventSlim();
        using var resumeAcquire = new ManualResetEventSlim();
        using var closeStarted = new ManualResetEventSlim();
        using var closeFinished = new ManualResetEventSlim();
        PresentationLifetime<Resource>.Lease? lease = null;
        Exception? acquireError = null, closeError = null;
        box.AcquireCheckedForTesting = () =>
        {
            checkedOpen.Set();
            if (!resumeAcquire.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("resume acquire");
        };
        var acquire = new Thread(() =>
        {
            try { lease = box.TryAcquire(); }
            catch (Exception exception) { acquireError = exception; }
        });
        var close = new Thread(() =>
        {
            closeStarted.Set();
            try { box.Close(); }
            catch (Exception exception) { closeError = exception; }
            finally { closeFinished.Set(); }
        });
        acquire.Start();
        try
        {
            Assert.True(checkedOpen.Wait(TimeSpan.FromSeconds(10)));
            close.Start();
            Assert.True(closeStarted.Wait(TimeSpan.FromSeconds(10)));
            // In the correct version Close blocks on _gate; the split-count mutant
            // finishes Close here. Both versions then release the paused acquisition.
            Assert.True(SpinWait.SpinUntil(() => closeFinished.IsSet
                || (close.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(10)));
        }
        finally
        {
            resumeAcquire.Set();
            Assert.True(acquire.Join(TimeSpan.FromSeconds(10)));
            if (close.ThreadState != System.Threading.ThreadState.Unstarted)
                Assert.True(close.Join(TimeSpan.FromSeconds(10)));
        }
        try
        {
            Assert.Null(acquireError); Assert.Null(closeError);
            Assert.NotNull(lease);
            Assert.Same(resource, lease.Value);
            Assert.Equal(0, resource.Releases);
            Assert.Null(box.TryAcquire());
        }
        finally { lease?.Dispose(); box.Close(); }
        Assert.Equal(1, resource.Releases);
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void ReleaseRunsOutsideGateAndAllowsAnotherThreadToObserveClosed()
    {
        PresentationLifetime<ObserverResource>? box = null;
        var resource = new ObserverResource(() =>
        {
            var observed = Task.Run(() => box!.IsClosed);
            Assert.True(observed.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(observed.Result);
        });
        box = new(resource);
        box.Close();
    }

    private sealed class ObserverResource(Action cleanup) : IDisposable
    {
        public void Dispose() => cleanup();
    }

    private sealed class Resource : IDisposable
    {
        internal int Releases;
        internal bool Throw;
        public void Dispose()
        {
            Interlocked.Increment(ref Releases);
            if (Throw) throw new InvalidOperationException("cleanup");
        }
    }
}
