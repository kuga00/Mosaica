using System.Reflection;
using Mosaica.Control;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

public sealed class PublicApiAllowlistTests
{
    [Fact]
    public void D1AttributionBindingsAndInternalEventRetainTheirShape()
    {
        Assert.Equal(0, (int)AttributionDisplayMode.Default);
        Assert.Equal(1, (int)AttributionDisplayMode.HostProvided);
        Assert.Equal(new[] { "Default", "HostProvided" }, Enum.GetNames<AttributionDisplayMode>());

        var mode = typeof(MapControl).GetProperty(nameof(MapControl.AttributionDisplayMode))!;
        Assert.Equal(typeof(AttributionDisplayMode), mode.PropertyType);
        Assert.True(mode.GetMethod!.IsPublic);
        Assert.True(mode.SetMethod!.IsPublic);

        var current = typeof(MapControl).GetProperty(nameof(MapControl.CurrentAttribution))!;
        Assert.Equal(typeof(AttributionSnapshot), current.PropertyType);
        Assert.True(current.GetMethod!.IsPublic);
        Assert.Null(current.SetMethod);

        var changed = typeof(MapControl).GetEvent(nameof(MapControl.AttributionSnapshotChanged), BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(typeof(EventHandler<AttributionSnapshotChangedEventArgs>), changed.EventHandlerType);
        Assert.True(changed.AddMethod!.IsAssembly);
        Assert.True(changed.RemoveMethod!.IsAssembly);

        var factory = typeof(MapControl).GetMethod(nameof(MapControl.CreatePresentationAdapter), BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.False(factory.IsStatic);
        Assert.True(factory.IsAssembly);
        Assert.Equal(typeof(IMapPresentationAdapter), factory.ReturnType);

        var argsType = typeof(AttributionSnapshotChangedEventArgs);
        Assert.True(argsType.IsSealed);
        Assert.Empty(argsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        var argsCurrent = argsType.GetProperty(nameof(AttributionSnapshotChangedEventArgs.Current))!;
        Assert.Equal(typeof(AttributionSnapshot), argsCurrent.PropertyType);
        Assert.True(argsCurrent.GetMethod!.IsPublic);
        Assert.Null(argsCurrent.SetMethod);

        var nullability = new NullabilityInfoContext();
        Assert.Equal(NullabilityState.Nullable, nullability.Create(current).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(argsCurrent).ReadState);
        Assert.Equal(NullabilityState.NotNull, nullability.Create(factory.ReturnParameter).ReadState);
    }

}
