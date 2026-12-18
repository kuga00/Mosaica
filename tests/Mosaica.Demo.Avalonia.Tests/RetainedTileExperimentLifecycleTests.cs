using Mosaica.Demo.Avalonia;

namespace Mosaica.Demo.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class RetainedTileExperimentLifecycleTests
{
    [Fact]
    public Task CloseAfterRealStartBeforeFinalGuardNeverStartsTimer()
        => SampleLifecycleTests.RunOnUiThread(async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = new RetainedTileExperimentWindow(afterStartForTesting: async () =>
            {
                entered.TrySetResult();
                await release.Task;
            });
            try
            {
                window.Show();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, window.TimerStartCountForTesting);
                window.Close();
                var status = window.StatusForTesting;
                Assert.False(window.CloseCompletionForTesting.IsCompleted);
                release.TrySetResult();
                await window.CloseCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
                // Final IsEnabled alone would miss a restart followed by CloseCore's Stop.
                Assert.Equal(0, window.TimerStartCountForTesting);
                Assert.False(window.TimerRunningForTesting);
                Assert.Equal(status, window.StatusForTesting);
                Assert.Equal(1, window.ModelDisposeCountForTesting);
                Assert.Equal(1, window.MapDisposeCountForTesting);
                Assert.Null(window.LifecycleFaultForTesting);
            }
            finally
            {
                release.TrySetResult(); window.Close();
                await window.CloseCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CloseWhileStartupIsPendingDoesNotRestartTimerOrUpdateClosedWindow(bool startFault)
        => SampleLifecycleTests.RunOnUiThread(async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failure = new InvalidOperationException("startup fault");
            var window = new RetainedTileExperimentWindow(async () =>
            {
                entered.TrySetResult();
                await release.Task;
                if (startFault) throw failure;
            });
            try
            {
                window.Show();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                window.Close();
                var status = window.StatusForTesting;
                Assert.False(window.CloseCompletionForTesting.IsCompleted);
                Assert.False(window.TimerRunningForTesting);
                release.TrySetResult();
                await window.CloseCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(window.TimerRunningForTesting);
                Assert.Equal(status, window.StatusForTesting);
                Assert.Equal(1, window.ModelDisposeCountForTesting);
                Assert.Equal(1, window.MapDisposeCountForTesting);
                if (startFault) Assert.Same(failure, window.LifecycleFaultForTesting);
                else Assert.Null(window.LifecycleFaultForTesting);
            }
            finally
            {
                release.TrySetResult(); window.Close();
                await window.CloseCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(10));
            }
        });

    [Fact]
    public Task ModelCleanupFaultStillDisposesMapAndIsObserved()
        => SampleLifecycleTests.RunOnUiThread(async () =>
        {
            var failure = new InvalidOperationException("model cleanup fault");
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = new RetainedTileExperimentWindow(() => release.Task, () => throw failure);
            try
            {
                window.Show();
            }
            finally
            {
                window.Close();
                release.TrySetResult();
            }
            try
            {
                await window.CloseCompletionForTesting.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"Close did not complete within 30s: model disposals={window.ModelDisposeCountForTesting}, "
                    + $"map disposals={window.MapDisposeCountForTesting}, fault={window.LifecycleFaultForTesting?.ToString() ?? "none"}", error);
            }
            Assert.Same(failure, window.LifecycleFaultForTesting);
            Assert.Equal(1, window.ModelDisposeCountForTesting);
            Assert.Equal(1, window.MapDisposeCountForTesting);
            Assert.False(window.TimerRunningForTesting);
        });
}
