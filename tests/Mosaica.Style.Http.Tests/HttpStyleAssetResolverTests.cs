using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Skia;
using Mosaica.Control;
using Mosaica.Core.Sources;
using Mosaica.Hosting.Skia;
using Mosaica.Style;
using Mosaica.Style.Http;
using Mosaica.UI.Avalonia;
using SkiaSharp;

[assembly: AvaloniaTestApplication(typeof(Mosaica.Style.Http.Tests.HttpStyleAssetResolverTests.TestApplication))]

namespace Mosaica.Style.Http.Tests;

public sealed class HttpStyleAssetResolverTests
{
    [Fact]
    public async Task A1_GlyphTemplatePreservesFontOrderRangeAndPathEncoding()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [1, 2, 3]));
        using var client = new HttpClient(handler);
        var context = LoadStyle(
            glyphs: "https://assets.example/fonts/{fontstack}/glyphs/{range}.pbf");
        var request = context.CreateGlyphAssetBindingRequest(["Noto Sans", "標準+Alt"], "10 20");
        var resolver = new HttpStyleAssetResolver(client);

        var result = await resolver.ResolveAsync(request, CancellationToken.None);

        var found = Assert.IsType<StyleAssetResult.Found>(result);
        Assert.Equal([1, 2, 3], found.Bytes.ToArray());
        Assert.Equal(
            "https://assets.example/fonts/Noto%20Sans%2C%E6%A8%99%E6%BA%96%2BAlt/glyphs/10%2020.pbf",
            handler.RequestUris.Single().AbsoluteUri);
        Assert.Equal("https://assets.example/fonts/{fontstack}/glyphs/{range}.pbf", request.OriginalReference);
        Assert.Equal("10 20", request.Range);
    }

    [Fact]
    public async Task A1_RelativeGlyphTemplateResolvesAgainstTheStyleDocumentBase()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [7]));
        using var client = new HttpClient(handler);
        var context = LoadStyle("../fonts/{fontstack}/{range}.pbf", "https://host.example/styles/map.json");

        var result = await new HttpStyleAssetResolver(client).ResolveAsync(
            context.CreateGlyphAssetBindingRequest(["A", "B"], "0-255"),
            CancellationToken.None);

        Assert.IsType<StyleAssetResult.Found>(result);
        Assert.Equal("https://host.example/fonts/A%2CB/0-255.pbf", handler.RequestUris.Single().AbsoluteUri);
    }

    [Theory]
    [InlineData(SpriteArtifactKind.Json, SpritePixelRatio.OneX, ".json")]
    [InlineData(SpriteArtifactKind.Png, SpritePixelRatio.OneX, ".png")]
    [InlineData(SpriteArtifactKind.Json, SpritePixelRatio.TwoX, "@2x.json")]
    [InlineData(SpriteArtifactKind.Png, SpritePixelRatio.TwoX, "@2x.png")]
    public async Task A2_SpriteSuffixesAreAppendedToEscapedPathBeforeQueryAndFragment(
        object artifactValue,
        object ratioValue,
        string suffix)
    {
        var artifact = (SpriteArtifactKind)artifactValue;
        var ratio = (SpritePixelRatio)ratioValue;
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [9]));
        using var client = new HttpClient(handler);
        var context = LoadStyle(
            "https://host/{fontstack}/{range}",
            "https://host.example/styles/map.json",
            "sprites/%2F space/地図?token=a%2Fb#frag");

        var result = await new HttpStyleAssetResolver(client).ResolveAsync(
            context.CreateSpriteAssetBindingRequest(artifact, ratio),
            CancellationToken.None);

        Assert.IsType<StyleAssetResult.Found>(result);
        Assert.Equal(
            $"https://host.example/styles/sprites/%2F%20space/%E5%9C%B0%E5%9B%B3{suffix}?token=a%2Fb#frag",
            handler.RequestUris.Single().AbsoluteUri);
    }

    [Fact]
    public async Task A2_TrailingSlashAndRelativeSpriteReferenceArePreserved()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, []));
        using var client = new HttpClient(handler);
        var context = LoadStyle(
            "https://host/{fontstack}/{range}",
            "https://host.example/style.json",
            "sprite/");

        await new HttpStyleAssetResolver(client).ResolveAsync(
            context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX),
            CancellationToken.None);

        Assert.Equal("https://host.example/sprite/.json", handler.RequestUris.Single().AbsoluteUri);
    }

    [Fact]
    public async Task A3_LocalValidationNeverCallsTheHandlerAndPreservesRequest()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [1]));
        using var client = new HttpClient(handler);
        var resolver = new HttpStyleAssetResolver(client);
        var badReferences = new[]
        {
            "https://host/{fontstack}/glyphs.pbf",
            "https://host/{fontstack}/{fontstack}/{range}",
            "https://host/{unknown}/{range}",
            "https://host/{fontstack}/{range",
            "https://host/{fontstack}/{range}}",
            "ftp://host/{fontstack}/{range}",
        };

        foreach (var reference in badReferences)
        {
            var context = LoadStyle(reference);
            var request = context.CreateGlyphAssetBindingRequest(["A"], "0-255");
            var result = await resolver.ResolveAsync(request, CancellationToken.None);
            var failure = Assert.IsType<StyleAssetResult.Failure>(result);
            Assert.Equal(StyleAssetRetryDisposition.Terminal, failure.RetryDisposition);
            Assert.Equal("HTTP asset reference is invalid.", failure.Reason.Message);
            Assert.Equal(reference, request.OriginalReference);
        }

        foreach (var (reference, baseLocation) in new[]
        {
            ("https://[malformed", "https://host.example/style.json"),
            ("relative/{fontstack}/{range}", "not an absolute base"),
            ("file:///local/{fontstack}/{range}", "https://host.example/style.json"),
        })
        {
            var request = LoadStyle(reference, baseLocation).CreateGlyphAssetBindingRequest(["A"], "r");
            var result = await resolver.ResolveAsync(request, CancellationToken.None);
            Assert.Equal(
                StyleAssetRetryDisposition.Terminal,
                Assert.IsType<StyleAssetResult.Failure>(result).RetryDisposition);
        }

        var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var malformed = LoadStyle("https://host/{fontstack}/{range").CreateGlyphAssetBindingRequest(["A"], "r");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.ResolveAsync(malformed, canceled.Token).AsTask());
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => resolver.ResolveAsync((GlyphAssetBindingRequest)null!, canceled.Token).AsTask());
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => resolver.ResolveAsync((SpriteAssetBindingRequest)null!, canceled.Token).AsTask());
        Assert.Equal(0, handler.CallCount);
    }

    [Theory]
    [InlineData(204, false, true)]
    [InlineData(404, false, true)]
    [InlineData(408, true, false)]
    [InlineData(429, true, false)]
    [InlineData(500, true, false)]
    [InlineData(300, false, false)]
    [InlineData(499, false, false)]
    public async Task A4_StatusResultsDoNotOpenNonFoundContent(int status, bool transient, bool notFound)
    {
        var statusStream = new ShortReadStream([1, 2], 1);
        var content = new TrackingContent(statusStream, declaredLength: 2);
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = content });
        using var client = new HttpClient(handler);
        var resolver = new HttpStyleAssetResolver(client);
        var result = await resolver.ResolveAsync(
            LoadStyle("https://host/{fontstack}/{range}").CreateGlyphAssetBindingRequest(["A"], "r"),
            CancellationToken.None);

        if (notFound)
        {
            Assert.IsType<StyleAssetResult.NotFound>(result);
        }
        else
        {
            var failure = Assert.IsType<StyleAssetResult.Failure>(result);
            Assert.Equal(
                transient ? StyleAssetRetryDisposition.Transient : StyleAssetRetryDisposition.Terminal,
                failure.RetryDisposition);
        }

        Assert.False(content.StreamOpened);
        Assert.True(content.IsDisposed);
        Assert.Equal(1, content.DisposeCount);
        Assert.Equal(0, statusStream.DisposeCount);
    }

    [Fact]
    public async Task A5_FoundBytesAreCopiedAndEmptyTwoHundredIsFound()
    {
        var source = new byte[] { 4, 5, 6 };
        var content = new TrackingContent(new ShortReadStream(source, 1), declaredLength: source.Length);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        using var client = new HttpClient(handler);
        var resolver = new HttpStyleAssetResolver(client);
        var request = LoadStyle("https://host/{fontstack}/{range}").CreateGlyphAssetBindingRequest(["A"], "r");

        var result = await resolver.ResolveAsync(request, CancellationToken.None);
        var found = Assert.IsType<StyleAssetResult.Found>(result);
        source[0] = 99;
        Assert.Equal([4, 5, 6], found.Bytes.ToArray());
        Assert.True(content.StreamOpened);
        Assert.True(content.IsDisposed);
        var foundStream = Assert.IsType<ShortReadStream>(content.CreatedStream);
        Assert.True(foundStream.IsDisposed);
        Assert.Equal(1, content.DisposeCount);
        Assert.Equal(1, foundStream.DisposeCount);

        var emptyHandler = new RecordingHandler(_ => Response(HttpStatusCode.OK, []));
        using var emptyClient = new HttpClient(emptyHandler);
        var empty = await new HttpStyleAssetResolver(emptyClient).ResolveAsync(request, CancellationToken.None);
        Assert.IsType<StyleAssetResult.Found>(empty);
        Assert.Empty(Assert.IsType<StyleAssetResult.Found>(empty).Bytes.ToArray());
    }

    [Fact]
    public async Task A6_ContentLengthAndStreamLimitsUseTheSelectedPurpose()
    {
        var options = new HttpStyleAssetResolverOptions(1, 2, 3);
        var tooLargeContent = new TrackingContent(new MemoryStream([1, 2]), declaredLength: 2);
        var preflightHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = tooLargeContent });
        using var preflightClient = new HttpClient(preflightHandler);
        var resolver = new HttpStyleAssetResolver(preflightClient, options);
        var glyph = LoadStyle("https://host/{fontstack}/{range}").CreateGlyphAssetBindingRequest(["A"], "r");
        var preflight = await resolver.ResolveAsync(glyph, CancellationToken.None);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, Assert.IsType<StyleAssetResult.Failure>(preflight).RetryDisposition);
        Assert.False(tooLargeContent.StreamOpened);

        var exactGlyph = new RecordingHandler(_ => Response(HttpStatusCode.OK, [1]));
        using var exactClient = new HttpClient(exactGlyph);
        var exact = await new HttpStyleAssetResolver(exactClient, options).ResolveAsync(glyph, CancellationToken.None);
        Assert.IsType<StyleAssetResult.Found>(exact);

        var overStream = new TrackingContent(new SentinelStream([1, 2, 3, 4, 5], 1), declaredLength: null);
        var overHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = overStream });
        using var overClient = new HttpClient(overHandler);
        var sprite = LoadStyle(
            "https://host/{fontstack}/{range}",
            sprite: "https://host/sprite").CreateSpriteAssetBindingRequest(
            SpriteArtifactKind.Png,
            SpritePixelRatio.OneX);
        var over = await new HttpStyleAssetResolver(overClient, options).ResolveAsync(sprite, CancellationToken.None);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, Assert.IsType<StyleAssetResult.Failure>(over).RetryDisposition);
        Assert.Equal(4, ((SentinelStream)overStream.CreatedStream!).BytesRead);
        Assert.False(((SentinelStream)overStream.CreatedStream!).TailReached);
        Assert.True(overStream.IsDisposed);
        Assert.True(((SentinelStream)overStream.CreatedStream!).IsDisposed);
        Assert.Equal(1, overStream.DisposeCount);
        Assert.Equal(1, ((SentinelStream)overStream.CreatedStream!).DisposeCount);

        var jsonContent = new TrackingContent(new MemoryStream([1, 2]), declaredLength: 2);
        var jsonHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = jsonContent });
        using var jsonClient = new HttpClient(jsonHandler);
        var json = LoadStyle(
            "https://host/{fontstack}/{range}",
            sprite: "https://host/sprite").CreateSpriteAssetBindingRequest(
                SpriteArtifactKind.Json,
                SpritePixelRatio.OneX);
        var jsonResult = await new HttpStyleAssetResolver(jsonClient, options).ResolveAsync(json, CancellationToken.None);
        Assert.IsType<StyleAssetResult.Found>(jsonResult);
        Assert.True(jsonContent.IsDisposed);
        Assert.Equal(1, jsonContent.DisposeCount);

        var jsonOverContent = new TrackingContent(new MemoryStream([1, 2, 3]), declaredLength: 3);
        var jsonOverHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = jsonOverContent });
        using var jsonOverClient = new HttpClient(jsonOverHandler);
        var jsonOver = await new HttpStyleAssetResolver(jsonOverClient, options).ResolveAsync(json, CancellationToken.None);
        Assert.Equal(StyleAssetRetryDisposition.Terminal, Assert.IsType<StyleAssetResult.Failure>(jsonOver).RetryDisposition);
        Assert.False(jsonOverContent.StreamOpened);
        Assert.Equal(1, jsonOverContent.DisposeCount);
    }

    [Fact]
    public async Task P2_UsageBoundaryMatrixUsesPurposeLimitsAndNeverReturnsPartialFound()
    {
        var options = new HttpStyleAssetResolverOptions(1, 2, 3);
        var context = LoadStyle(
            "https://host/{fontstack}/{range}",
            "https://host.example/style.json",
            "https://host.example/sprite");
        var purposes = new (string Name, int Limit, Func<StyleDocumentContext, object> RequestFactory)[]
        {
            ("glyph", options.MaxGlyphBytes, static style => style.CreateGlyphAssetBindingRequest(["A"], "r")),
            ("json", options.MaxSpriteJsonBytes, static style => style.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX)),
            ("png", options.MaxSpritePngBytes, static style => style.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, SpritePixelRatio.OneX)),
        };

        foreach (var purpose in purposes)
        {
            static ValueTask<StyleAssetResult> Resolve(
                HttpStyleAssetResolver resolver,
                object request) => request switch
                {
                    GlyphAssetBindingRequest glyph => resolver.ResolveAsync(glyph, CancellationToken.None),
                    SpriteAssetBindingRequest sprite => resolver.ResolveAsync(sprite, CancellationToken.None),
                    _ => throw new InvalidOperationException(),
                };

            var exactStream = new ShortReadStream(Enumerable.Repeat((byte)7, purpose.Limit).ToArray(), 1);
            var exactContent = new TrackingContent(exactStream, purpose.Limit);
            var exactHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = exactContent });
            using (var exactClient = new HttpClient(exactHandler))
            {
                var result = await Resolve(
                    new HttpStyleAssetResolver(exactClient, options),
                    purpose.RequestFactory(context));
                var found = Assert.IsType<StyleAssetResult.Found>(result);
                Assert.Equal(Enumerable.Repeat((byte)7, purpose.Limit), found.Bytes.ToArray());
            }

            Assert.True(exactContent.StreamOpened);
            Assert.Equal(1, exactContent.DisposeCount);
            Assert.Equal(1, exactStream.DisposeCount);

            var declaredOverStream = new ShortReadStream(Enumerable.Repeat((byte)8, purpose.Limit + 1).ToArray(), 1);
            var declaredOverContent = new TrackingContent(declaredOverStream, purpose.Limit + 1L);
            var declaredOverHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = declaredOverContent });
            using (var declaredOverClient = new HttpClient(declaredOverHandler))
            {
                var result = await Resolve(
                    new HttpStyleAssetResolver(declaredOverClient, options),
                    purpose.RequestFactory(context));
                Assert.Equal(
                    StyleAssetRetryDisposition.Terminal,
                    Assert.IsType<StyleAssetResult.Failure>(result).RetryDisposition);
            }

            Assert.False(declaredOverContent.StreamOpened);
            Assert.Equal(1, declaredOverContent.DisposeCount);
            Assert.Equal(0, declaredOverStream.DisposeCount);

            var unknownOverStream = new SentinelStream(
                Enumerable.Repeat((byte)9, purpose.Limit + 2).ToArray(),
                1);
            var unknownOverContent = new TrackingContent(unknownOverStream, declaredLength: null);
            var unknownOverHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = unknownOverContent });
            using (var unknownOverClient = new HttpClient(unknownOverHandler))
            {
                var result = await Resolve(
                    new HttpStyleAssetResolver(unknownOverClient, options),
                    purpose.RequestFactory(context));
                Assert.Equal(
                    StyleAssetRetryDisposition.Terminal,
                    Assert.IsType<StyleAssetResult.Failure>(result).RetryDisposition);
            }

            Assert.True(unknownOverContent.StreamOpened);
            Assert.Equal(purpose.Limit + 1, unknownOverStream.BytesRead);
            Assert.False(unknownOverStream.TailReached);
            Assert.Equal(1, unknownOverContent.DisposeCount);
            Assert.Equal(1, unknownOverStream.DisposeCount);

            var fakeSmallStream = new SentinelStream(
                Enumerable.Repeat((byte)10, purpose.Limit + 1).ToArray(),
                1);
            var fakeSmallContent = new TrackingContent(fakeSmallStream, purpose.Limit);
            var fakeSmallHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = fakeSmallContent });
            using (var fakeSmallClient = new HttpClient(fakeSmallHandler))
            {
                var result = await Resolve(
                    new HttpStyleAssetResolver(fakeSmallClient, options),
                    purpose.RequestFactory(context));
                Assert.Equal(
                    StyleAssetRetryDisposition.Terminal,
                    Assert.IsType<StyleAssetResult.Failure>(result).RetryDisposition);
            }

            Assert.True(fakeSmallContent.StreamOpened);
            Assert.Equal(purpose.Limit + 1, fakeSmallStream.BytesRead);
            Assert.True(fakeSmallStream.TailReached);
            Assert.Equal(1, fakeSmallContent.DisposeCount);
            Assert.Equal(1, fakeSmallStream.DisposeCount);
        }
    }

    [Fact]
    public async Task A7_CancellationAndTransportExceptionsUseTheApprovedMapping()
    {
        var canceled = new CancellationTokenSource();
        var handler = new RecordingHandler((_, _) =>
        {
            canceled.Cancel();
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("ignored"));
        });
        using var client = new HttpClient(handler);
        var request = LoadStyle("https://host/{fontstack}/{range}").CreateGlyphAssetBindingRequest(["A"], "r");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new HttpStyleAssetResolver(client).ResolveAsync(request, canceled.Token).AsTask());

        var exception = new InvalidOperationException("external");
        var timeoutHandler = new RecordingHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new OperationCanceledException("timeout")));
        using var timeoutClient = new HttpClient(timeoutHandler);
        var timeout = await new HttpStyleAssetResolver(timeoutClient).ResolveAsync(request, CancellationToken.None);
        var timeoutFailure = Assert.IsType<StyleAssetResult.Failure>(timeout);
        Assert.Equal(StyleAssetRetryDisposition.Transient, timeoutFailure.RetryDisposition);
        Assert.IsType<TimeoutException>(timeoutFailure.Reason.Exception);

        var transportHandler = new RecordingHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException(exception.Message, exception)));
        using var transportClient = new HttpClient(transportHandler);
        var transport = await new HttpStyleAssetResolver(transportClient).ResolveAsync(request, CancellationToken.None);
        var transportFailure = Assert.IsType<StyleAssetResult.Failure>(transport);
        Assert.Same(exception, transportFailure.Reason.Exception?.InnerException);
        Assert.Equal("HTTP asset request failed.", transportFailure.Reason.Message);

        var readContent = new TrackingContent(new ThrowingStream(), declaredLength: null);
        var readHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = readContent });
        using var readClient = new HttpClient(readHandler);
        var read = await new HttpStyleAssetResolver(readClient).ResolveAsync(request, CancellationToken.None);
        var readFailure = Assert.IsType<StyleAssetResult.Failure>(read);
        Assert.IsType<IOException>(readFailure.Reason.Exception);
        Assert.True(readContent.IsDisposed);
        Assert.True(((ThrowingStream)readContent.CreatedStream!).IsDisposed);
        Assert.Equal(1, readContent.DisposeCount);
        Assert.Equal(1, ((ThrowingStream)readContent.CreatedStream!).DisposeCount);

        var readCanceled = new CancellationTokenSource();
        var readRaceContent = new TrackingContent(
            new CancelThenThrowStream(readCanceled),
            declaredLength: null);
        var readRaceHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = readRaceContent });
        using var readRaceClient = new HttpClient(readRaceHandler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new HttpStyleAssetResolver(readRaceClient).ResolveAsync(request, readCanceled.Token).AsTask());
        Assert.Equal(1, readRaceContent.DisposeCount);
        Assert.Equal(1, ((CancelThenThrowStream)readRaceContent.CreatedStream!).DisposeCount);
    }

    [Fact]
    public async Task P2_SendAndReadTransportExceptionMatrixPreservesOriginalsAndCancellationWins()
    {
        var request = LoadStyle("https://host/{fontstack}/{range}")
            .CreateGlyphAssetBindingRequest(["A"], "r");

        var sendHttpException = new HttpRequestException("send http");
        await AssertSendFailure(sendHttpException, request);

        var sendIoException = new IOException("send io");
        await AssertSendFailure(sendIoException, request);

        var readHttpException = new HttpRequestException("read http");
        await AssertReadFailure(new ThrowingHttpRequestStream(readHttpException), readHttpException, request);

        var readIoException = new IOException("read io");
        await AssertReadFailure(new ThrowingStream(readIoException), readIoException, request);

        var sendCancelHttp = new CancellationTokenSource();
        var sendCancelHttpException = new HttpRequestException("send cancel http");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var handler = new RecordingHandler((_, _) =>
            {
                sendCancelHttp.Cancel();
                return Task.FromException<HttpResponseMessage>(sendCancelHttpException);
            });
            using var client = new HttpClient(handler);
            _ = await new HttpStyleAssetResolver(client).ResolveAsync(request, sendCancelHttp.Token);
        });

        var sendCancelIo = new CancellationTokenSource();
        var sendCancelIoException = new IOException("send cancel io");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            var handler = new RecordingHandler((_, _) =>
            {
                sendCancelIo.Cancel();
                return Task.FromException<HttpResponseMessage>(sendCancelIoException);
            });
            using var client = new HttpClient(handler);
            _ = await new HttpStyleAssetResolver(client).ResolveAsync(request, sendCancelIo.Token);
        });

        var readCancelHttp = new CancellationTokenSource();
        var readCancelHttpException = new HttpRequestException("read cancel http");
        var readCancelHttpStream = new CancelThenThrowHttpRequestStream(readCancelHttp, readCancelHttpException);
        var readCancelHttpContent = new TrackingContent(readCancelHttpStream, declaredLength: null);
        var readCancelHttpHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = readCancelHttpContent });
        using var readCancelHttpClient = new HttpClient(readCancelHttpHandler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            _ = await new HttpStyleAssetResolver(readCancelHttpClient).ResolveAsync(request, readCancelHttp.Token);
        });
        Assert.Equal(1, readCancelHttpContent.DisposeCount);
        Assert.Equal(1, readCancelHttpStream.DisposeCount);

        var readCancelIo = new CancellationTokenSource();
        var readCancelIoException = new IOException("read cancel io");
        var readCancelIoStream = new CancelThenThrowStream(readCancelIo, readCancelIoException);
        var readCancelIoContent = new TrackingContent(readCancelIoStream, declaredLength: null);
        var readCancelIoHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = readCancelIoContent });
        using var readCancelIoClient = new HttpClient(readCancelIoHandler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            _ = await new HttpStyleAssetResolver(readCancelIoClient).ResolveAsync(request, readCancelIo.Token);
        });
        Assert.Equal(1, readCancelIoContent.DisposeCount);
        Assert.Equal(1, readCancelIoStream.DisposeCount);

        var messageThrowing = new MessageThrowingException();
        var messageThrowingContent = new TrackingContent(new ThrowingStream(messageThrowing), declaredLength: null);
        var messageThrowingHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = messageThrowingContent });
        using (var messageThrowingClient = new HttpClient(messageThrowingHandler))
        {
            var result = await new HttpStyleAssetResolver(messageThrowingClient).ResolveAsync(request, CancellationToken.None);
            var failure = Assert.IsType<StyleAssetResult.Failure>(result);
            Assert.Equal("HTTP asset request failed.", failure.Reason.Message);
            Assert.Same(messageThrowing, failure.Reason.Exception);
            Assert.Equal(1, messageThrowingContent.DisposeCount);
            Assert.Equal(1, ((ShortReadStream)messageThrowingContent.CreatedStream!).DisposeCount);
        }

        var messageNull = new MessageNullException();
        var messageNullHandler = new RecordingHandler((_, _) => Task.FromException<HttpResponseMessage>(messageNull));
        using (var messageNullClient = new HttpClient(messageNullHandler))
        {
            var result = await new HttpStyleAssetResolver(messageNullClient).ResolveAsync(request, CancellationToken.None);
            var failure = Assert.IsType<StyleAssetResult.Failure>(result);
            Assert.Equal("HTTP asset request failed.", failure.Reason.Message);
            Assert.Same(messageNull, failure.Reason.Exception);
        }

        async Task AssertSendFailure(Exception exception, GlyphAssetBindingRequest glyphRequest)
        {
            var handler = new RecordingHandler((_, _) => Task.FromException<HttpResponseMessage>(exception));
            using var client = new HttpClient(handler);
            var result = await new HttpStyleAssetResolver(client).ResolveAsync(glyphRequest, CancellationToken.None);
            var failure = Assert.IsType<StyleAssetResult.Failure>(result);
            Assert.Equal(StyleAssetRetryDisposition.Transient, failure.RetryDisposition);
            Assert.Same(exception, failure.Reason.Exception);
            Assert.Equal("HTTP asset request failed.", failure.Reason.Message);
        }

        async Task AssertReadFailure(
            Stream stream,
            Exception exception,
            GlyphAssetBindingRequest glyphRequest)
        {
            var content = new TrackingContent(stream, declaredLength: null);
            var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            using var client = new HttpClient(handler);
            var result = await new HttpStyleAssetResolver(client).ResolveAsync(glyphRequest, CancellationToken.None);
            var failure = Assert.IsType<StyleAssetResult.Failure>(result);
            Assert.Equal(StyleAssetRetryDisposition.Transient, failure.RetryDisposition);
            Assert.Same(exception, failure.Reason.Exception);
            Assert.Equal("HTTP asset request failed.", failure.Reason.Message);
            Assert.Equal(1, content.DisposeCount);
            Assert.Equal(1, ((ShortReadStream)stream).DisposeCount);
        }
    }

    [Fact]
    public async Task P2_RequestResponseContentAndStreamDisposeExactlyOnceOnEachResponsePath()
    {
        var request = LoadStyle("https://host/{fontstack}/{range}")
            .CreateGlyphAssetBindingRequest(["A"], "r");
        var cases = new[] { "success", "status", "read", "cancel" };

        foreach (var path in cases)
        {
            using var cancellation = new CancellationTokenSource();
            var stream = path switch
            {
                "success" => new ShortReadStream([1], 1),
                "status" => new ShortReadStream([2], 1),
                "read" => new ThrowingStream(new IOException("read")),
                "cancel" => new CancelThenThrowStream(cancellation, new IOException("cancel")),
                _ => throw new InvalidOperationException(),
            };
            var content = new TrackingContent(stream, path is "status" or "success" ? 1 : null);
            var response = new TrackingResponse(path == "status" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
            {
                Content = content,
            };
            var handler = new RecordingHandler(_ => response);
            using var client = new HttpClient(handler);
            TrackingRequestMessage? requestMessage = null;
            var resolver = new HttpStyleAssetResolver(
                client,
                options: null,
                requestFactory: uri => requestMessage = new TrackingRequestMessage(uri));

            if (path == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => resolver.ResolveAsync(request, cancellation.Token).AsTask());
            }
            else
            {
                _ = await resolver.ResolveAsync(request, CancellationToken.None);
            }

            Assert.NotNull(requestMessage);
            Assert.Equal(1, requestMessage!.DisposeCount);
            Assert.Equal(1, response.DisposeCount);
            Assert.Equal(1, content.DisposeCount);
            if (path == "status")
            {
                Assert.False(content.StreamOpened);
                Assert.Equal(0, stream.DisposeCount);
            }
            else
            {
                Assert.True(content.StreamOpened);
                Assert.Equal(1, stream.DisposeCount);
            }
        }
    }

    [Fact]
    public async Task A8_ResolverHasNoCacheAndSupportsConcurrentCalls()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [8]));
        using var client = new HttpClient(handler);
        var resolver = new HttpStyleAssetResolver(client);
        var request = LoadStyle("https://host/{fontstack}/{range}").CreateGlyphAssetBindingRequest(["A"], "r");

        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            resolver.ResolveAsync(request, CancellationToken.None).AsTask()));

        Assert.Equal(32, handler.CallCount);
        Assert.All(results, result => Assert.Equal([8], Assert.IsType<StyleAssetResult.Found>(result).Bytes.ToArray()));
        _ = await resolver.ResolveAsync(request, CancellationToken.None);
        Assert.Equal(33, handler.CallCount);
    }

    [Fact]
    public void A10_RequestFactoriesRetainAllPublicRequestFields()
    {
        var context = LoadStyle(
            "https://host/{fontstack}/{range}",
            "https://host/base.json",
            "https://host/sprite");
        var glyph = context.CreateGlyphAssetBindingRequest(["first", "second"], "111-222");
        var json = context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX);
        var png = context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, SpritePixelRatio.TwoX);

        Assert.Equal("https://host/{fontstack}/{range}", glyph.OriginalReference);
        Assert.Same(context.Base, glyph.Base);
        Assert.Equal(["first", "second"], glyph.FontStack);
        Assert.Equal("111-222", glyph.Range);
        Assert.Same(context.Base, json.Base);
        Assert.Equal(SpriteArtifactKind.Json, json.ArtifactKind);
        Assert.Equal(SpritePixelRatio.OneX, json.PixelRatio);
        Assert.Equal(SpriteArtifactKind.Png, png.ArtifactKind);
        Assert.Equal(SpritePixelRatio.TwoX, png.PixelRatio);
    }

    [Fact]
    public async Task P2_A10_SameContextResolverExecutesGlyphAndAllSpriteVariants()
    {
        var context = LoadStyle(
            "https://assets.example/glyph/{fontstack}/{range}.pbf",
            "https://assets.example/style.json",
            "https://assets.example/sprite?token=t#frag");
        var payloads = new byte[][] { [1], [2], [3], [4], [5] };
        var responseIndex = 0;
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, payloads[responseIndex++]));
        using var client = new HttpClient(handler);
        var resolver = new HttpStyleAssetResolver(client);

        var glyph = await resolver.ResolveAsync(
            context.CreateGlyphAssetBindingRequest(["A", "B"], "0-255"),
            CancellationToken.None);
        var spriteJson = await resolver.ResolveAsync(
            context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.OneX),
            CancellationToken.None);
        var spritePng = await resolver.ResolveAsync(
            context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, SpritePixelRatio.OneX),
            CancellationToken.None);
        var spriteJson2x = await resolver.ResolveAsync(
            context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Json, SpritePixelRatio.TwoX),
            CancellationToken.None);
        var spritePng2x = await resolver.ResolveAsync(
            context.CreateSpriteAssetBindingRequest(SpriteArtifactKind.Png, SpritePixelRatio.TwoX),
            CancellationToken.None);

        Assert.Equal([1], Assert.IsType<StyleAssetResult.Found>(glyph).Bytes.ToArray());
        Assert.Equal([2], Assert.IsType<StyleAssetResult.Found>(spriteJson).Bytes.ToArray());
        Assert.Equal([3], Assert.IsType<StyleAssetResult.Found>(spritePng).Bytes.ToArray());
        Assert.Equal([4], Assert.IsType<StyleAssetResult.Found>(spriteJson2x).Bytes.ToArray());
        Assert.Equal([5], Assert.IsType<StyleAssetResult.Found>(spritePng2x).Bytes.ToArray());
        Assert.Equal(
            [
                "https://assets.example/glyph/A%2CB/0-255.pbf",
                "https://assets.example/sprite.json?token=t#frag",
                "https://assets.example/sprite.png?token=t#frag",
                "https://assets.example/sprite@2x.json?token=t#frag",
                "https://assets.example/sprite@2x.png?token=t#frag",
            ],
            handler.RequestUris.Select(static uri => uri.AbsoluteUri));
    }

    [Fact]
    public async Task P2_UriMatrixEscapesGlyphRangeAndAbsoluteSpritePathBeforeSuffix()
    {
        var glyphHandler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [1]));
        using var glyphClient = new HttpClient(glyphHandler);
        var glyphContext = LoadStyle("https://host/glyph/{fontstack}/{range}.pbf");
        await new HttpStyleAssetResolver(glyphClient).ResolveAsync(
            glyphContext.CreateGlyphAssetBindingRequest(["A", "B"], "a,b+c/地図"),
            CancellationToken.None);
        Assert.Equal(
            "https://host/glyph/A%2CB/a%2Cb%2Bc%2F%E5%9C%B0%E5%9B%B3.pbf",
            glyphHandler.RequestUris.Single().AbsoluteUri);

        foreach (var (artifact, ratio, suffix) in new[]
        {
            (SpriteArtifactKind.Json, SpritePixelRatio.OneX, ".json"),
            (SpriteArtifactKind.Png, SpritePixelRatio.OneX, ".png"),
            (SpriteArtifactKind.Json, SpritePixelRatio.TwoX, "@2x.json"),
            (SpriteArtifactKind.Png, SpritePixelRatio.TwoX, "@2x.png"),
        })
        {
            var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, [2]));
            using var client = new HttpClient(handler);
            var context = LoadStyle(
                "https://host/{fontstack}/{range}",
                "https://host.example/style.json",
                "https://assets.example/sprites/%2F space/地図?token=a%2Fb#frag");
            var result = await new HttpStyleAssetResolver(client).ResolveAsync(
                context.CreateSpriteAssetBindingRequest(artifact, ratio),
                CancellationToken.None);
            Assert.IsType<StyleAssetResult.Found>(result);
            Assert.Equal(
                $"https://assets.example/sprites/%2F%20space/%E5%9C%B0%E5%9B%B3{suffix}?token=a%2Fb#frag",
                handler.RequestUris.Single().AbsoluteUri);
        }
    }

    [Trait("Category", "E2E")]
    [Fact]
    public async Task A12_PublicCompositionConnectsContextResolverBindingAndMapControl()
    {
        await HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TestApplication).Assembly)
            .Dispatch<bool>(async () =>
            {
                // One point at the center of the z0 tile and a 2×2 glyph with three pixels of padding.
                byte[] tile = [26, 19, 120, 2, 10, 1, 118, 18, 9, 24, 1, 34, 5, 9, 128, 32, 128, 32, 40, 128, 32];
                byte[] glyph = [10, 84, 10, 4, 84, 101, 115, 116, 26, 76, 8, 65, 18, 64,
                    .. Enumerable.Repeat((byte)255, 64), 24, 2, 32, 2, 48, 2, 56, 2];
                const string glyphUri = "https://host/glyphs/Test/0-255.pbf";
                var handler = new RecordingHandler(request => request.RequestUri!.AbsoluteUri switch
                {
                    "https://host/tiles/0/0/0" => Response(HttpStatusCode.OK, tile),
                    glyphUri => Response(HttpStatusCode.OK, glyph),
                    _ => Response(HttpStatusCode.NotFound, []),
                });
                using var client = new HttpClient(handler);
                await using var control = new MapControl { AttributionDisplayMode = AttributionDisplayMode.HostProvided };
                var window = new Window { Width = 96, Height = 96, Content = control };
                try
                {
                    window.Show();
                    control.SetMapStyle(MapStyle.Parse("""
                        {"version":8,"glyphs":"https://host/glyphs/{fontstack}/{range}.pbf",
                         "sources":{"points":{"type":"vector","tiles":["https://host/tiles/{z}/{x}/{y}"]}},
                         "layers":[{"id":"label","type":"symbol","source":"points","source-layer":"v",
                           "layout":{"text-field":"A","text-font":["Test"],"text-size":32},
                           "paint":{"text-color":"#00cc00"}}]}
                        """, options: new() { HttpClient = client }));
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    while (control.Map.LoadState != MapLoadState.Loaded)
                    {
                        using var frame = window.CaptureRenderedFrame();
                        await Task.Delay(10, timeout.Token);
                    }
                    Assert.Contains(new Uri(glyphUri), handler.RequestUris);
                    using var drawn = window.CaptureRenderedFrame();
                    Assert.NotNull(drawn);
                    using var png = new MemoryStream();
                    drawn.Save(png, PngBitmapEncoderOptions.Default);
                    png.Position = 0;
                    using var pixels = SKBitmap.Decode(png);
                    Assert.Contains(pixels.Pixels, pixel => pixel.Green > pixel.Red + 100 && pixel.Green > pixel.Blue + 100);
                    return true;
                }
                finally { window.Close(); }
            }, CancellationToken.None);
    }

    private static StyleDocumentContext LoadStyle(
        string glyphs,
        string baseLocation = "https://host.example/styles/map.json",
        string? sprite = null)
    {
        var spriteJson = sprite is null ? string.Empty : $",\"sprite\":\"{sprite}\"";
        var json = $$"""
            {"version":8,"glyphs":"{{glyphs}}"{{spriteJson}},"sources":{},"layers":[]}
            """;
        return StyleDocumentContext.Load(
            Encoding.UTF8.GetBytes(json),
            new StyleBaseLocation(baseLocation));
    }

    private static HttpResponseMessage Response(HttpStatusCode status, byte[] bytes) =>
        new(status) { Content = new ByteArrayContent(bytes) };

    public sealed class TestApplication : Application
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<TestApplication>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false,
            });
    }
}

internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _callback;
    private int _calls;

    internal RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> callback)
        : this((request, _) => Task.FromResult(callback(request)))
    {
    }

    internal RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) =>
        _callback = callback;

    internal int CallCount => Volatile.Read(ref _calls);
    internal List<Uri> RequestUris { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        lock (RequestUris)
        {
            RequestUris.Add(request.RequestUri!);
        }

        return await _callback(request, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class TrackingRequestMessage : HttpRequestMessage
{
    internal TrackingRequestMessage(Uri uri)
        : base(HttpMethod.Get, uri)
    {
    }

    internal int DisposeCount { get; private set; }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCount++;
        }

        base.Dispose(disposing);
    }
}

internal sealed class TrackingResponse : HttpResponseMessage
{
    internal TrackingResponse(HttpStatusCode statusCode)
        : base(statusCode)
    {
    }

    internal int DisposeCount { get; private set; }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCount++;
        }

        base.Dispose(disposing);
    }
}

internal sealed class TrackingContent : HttpContent
{
    private readonly Stream _stream;
    private readonly long? _declaredLength;

    internal TrackingContent(Stream stream, long? declaredLength)
    {
        _stream = stream;
        _declaredLength = declaredLength;
        Headers.ContentLength = declaredLength;
    }

    internal bool StreamOpened { get; private set; }
    internal bool IsDisposed { get; private set; }
    internal Stream? CreatedStream => _stream;

    protected override Task<Stream> CreateContentReadStreamAsync()
    {
        StreamOpened = true;
        return Task.FromResult(_stream);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        StreamOpened = true;
        return _stream.CopyToAsync(stream);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _declaredLength ?? 0;
        return _declaredLength.HasValue;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCount++;
            if (!IsDisposed)
            {
                IsDisposed = true;
            }
        }

        base.Dispose(disposing);
    }

    internal int DisposeCount { get; private set; }
}

internal class ShortReadStream : MemoryStream
{
    private readonly int _maximumRead;

    internal ShortReadStream(byte[] bytes, int maximumRead)
        : base(bytes, writable: false)
    {
        _maximumRead = maximumRead;
    }

    internal int BytesRead { get; private set; }
    internal bool IsDisposed { get; private set; }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCount++;
            IsDisposed = true;
        }

        base.Dispose(disposing);
    }

    internal int DisposeCount { get; private set; }

    public override int Read(Span<byte> buffer)
    {
        var count = base.Read(buffer[..Math.Min(buffer.Length, _maximumRead)]);
        BytesRead += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        ReadAsyncCore(buffer, cancellationToken);

    private async ValueTask<int> ReadAsyncCore(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var count = await base.ReadAsync(
            buffer[..Math.Min(buffer.Length, _maximumRead)],
            cancellationToken);
        BytesRead += count;
        return count;
    }
}

internal sealed class SentinelStream : ShortReadStream
{
    private readonly int _sentinelTailStart;

    internal SentinelStream(byte[] bytes, int maximumRead)
        : base(bytes, maximumRead)
    {
        _sentinelTailStart = bytes.Length - 1;
    }

    internal bool TailReached => BytesRead > _sentinelTailStart;
}

internal class ThrowingStream : ShortReadStream
{
    private readonly Exception _exception;

    internal ThrowingStream()
        : this(new IOException("read failure"))
    {
    }

    internal ThrowingStream(Exception exception)
        : base([], 1)
    {
        _exception = exception;
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromException<int>(_exception);
}

internal class CancelThenThrowStream : ShortReadStream
{
    private readonly CancellationTokenSource _cancellation;
    private readonly Exception _exception;

    internal CancelThenThrowStream(CancellationTokenSource cancellation)
        : this(cancellation, new IOException("read race"))
    {
    }

    internal CancelThenThrowStream(CancellationTokenSource cancellation, Exception exception)
        : base([], 1)
    {
        _cancellation = cancellation;
        _exception = exception;
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        _cancellation.Cancel();
        return ValueTask.FromException<int>(_exception);
    }
}

internal sealed class ThrowingHttpRequestStream : ThrowingStream
{
    internal ThrowingHttpRequestStream(HttpRequestException exception)
        : base(exception)
    {
    }
}

internal sealed class CancelThenThrowHttpRequestStream : CancelThenThrowStream
{
    internal CancelThenThrowHttpRequestStream(
        CancellationTokenSource cancellation,
        HttpRequestException exception)
        : base(cancellation, exception)
    {
    }
}

internal sealed class MessageThrowingException : IOException
{
    public override string Message => throw new InvalidOperationException("message getter");
}

internal sealed class MessageNullException : IOException
{
    public override string Message => null!;
}
