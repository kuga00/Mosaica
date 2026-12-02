using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using SkiaSharp;

namespace Mosaica.UI.Avalonia.Tests;

// Deterministic delivery of the actual control's messages and actual successful
// draw Posts. Neither native image generation nor success is fabricated here.
internal sealed class CompositionCapture : IDisposable
{
    private readonly MapControl _control;
    private readonly PresentationHandler _handler;
    private readonly List<PresentationMessage> _messages = [];
    private readonly List<Action> _posts = [];
    private readonly PixelSize _size;
    internal int PostedCount { get; private set; }

    internal CompositionCapture(MapControl control, int width = 320, int height = 320)
    {
        _control = control;
        _size = new PixelSize(width, height);
        _handler = control.CompositionHandlerForTesting!;
        control.PresentationMessageSinkForTesting = _messages.Add;
        _handler.PostForTesting = callback => { PostedCount++; _posts.Add(callback); };
    }

    internal PresentationPacket Submit(bool deliver = true)
    {
        using var target = new RenderTargetBitmap(_size);
        using (var context = target.CreateDrawingContext()) _control.Render(context);
        if (deliver) DeliverMessages();
        return _control.CompositionPacketForTesting!;
    }

    internal void DeliverMessages()
    {
        foreach (var message in _messages) _handler.Apply(message);
        _messages.Clear();
    }

    internal bool Deliver(PresentationPacket packet) => _handler.Apply(new PresentationMessage(packet.Stamp, packet));

    internal bool Draw(ISkiaSharpApiLeaseFeature? feature)
    {
        var result = _handler.RenderWithFeature(feature);
        foreach (var post in _posts) post();
        _posts.Clear();
        return result;
    }

    public void Dispose()
    {
        _control.PresentationMessageSinkForTesting = null;
        _handler.PostForTesting = null;
    }
}
