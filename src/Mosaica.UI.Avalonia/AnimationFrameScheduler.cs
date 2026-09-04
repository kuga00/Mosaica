using Avalonia.Controls;

namespace Mosaica.UI.Avalonia;

/// <summary>Schedules one callback on the next UI animation frame.</summary>
internal interface IAnimationFrameScheduler
{
    void RequestFrame(Action<TimeSpan> callback);
}

/// <summary>Production adapter for Avalonia's frame scheduler.</summary>
internal sealed class AvaloniaAnimationFrameScheduler : IAnimationFrameScheduler
{
    private readonly global::Avalonia.Controls.Control _owner;

    internal AvaloniaAnimationFrameScheduler(global::Avalonia.Controls.Control owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public void RequestFrame(Action<TimeSpan> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        TopLevel.GetTopLevel(_owner)?.RequestAnimationFrame(callback);
    }
}
