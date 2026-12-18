using System.Text.Json;
using Avalonia;
using Mosaica.Core;
using Mosaica.Core.Sources;
using Mosaica.Style;
using Mosaica.UI.Avalonia;

namespace Mosaica.UI.Avalonia.Tests;

[Collection("AvaloniaHeadless")]
public sealed class SourceStyleDiagnosticTests
{
    [Fact]
    public void N1_MatchingLayerSuppressesDiagnosticEvenWithoutTileFeatures()
    {
        var style = CreateStyle(["japan"], ["japan"]);

        Assert.Null(GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void N2_MatchingLayerOutsideZoomRangeSuppressesDiagnostic()
    {
        var style = CreateStyle(["japan"], ["japan"], minZoom: 10);

        Assert.Null(GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void N3_MatchingLayerWithOtherSourcesSuppressesDiagnostic()
    {
        var style = CreateStyle(["japan", "omt"], ["japan", "omt"]);

        Assert.Null(GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public async Task N4_StyleOnlyLeavesDiagnosticUnset()
    {
        var controller = new MapController(TestViewport());
        try
        {
            controller.SetStyle(CreateStyle(["omt"], ["omt"]));

            Assert.Null(controller.SourceStyleDiagnostic);
        }
        finally
        {
            await controller.DisposeAsync();
        }
    }

    [Fact]
    public async Task N5_SourceOnlyLeavesDiagnosticUnset()
    {
        var controller = new MapController(TestViewport());
        try
        {
            controller.SetSource(new TestSource("japan"));

            Assert.Null(controller.SourceStyleDiagnostic);
        }
        finally
        {
            await controller.DisposeAsync();
        }
    }

    [Fact]
    public void P1_MismatchedSourceReportsLayerAndDeclarationIds()
    {
        var style = CreateStyle(["omt"], ["omt"]);

        Assert.Equal(
            "Source \"japan\" has no matching style layers. Layer source ids: \"omt\". Declared source ids: \"omt\".",
            GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void P2_DeclaredButUnreferencedSourceStillReportsLayerIds()
    {
        var style = CreateStyle(["japan", "omt"], ["omt"]);

        Assert.Equal(
            "Source \"japan\" has no matching style layers. Layer source ids: \"omt\". Declared source ids: \"japan\", \"omt\".",
            GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void P2_OrderPreservesFirstAppearanceForLayerAndDeclarationIds()
    {
        var style = CreateStyle(
            ["zeta", "alpha", "japan"],
            ["zeta", "alpha", "zeta", "alpha"]);

        Assert.Equal(
            "Source \"japan\" has no matching style layers. Layer source ids: \"zeta\", \"alpha\". Declared source ids: \"zeta\", \"alpha\", \"japan\".",
            GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void P3a_StyleWithoutLayersReportsDeclarations()
    {
        var style = CreateStyle(["japan", "omt"], []);

        Assert.Equal(
            "Source \"japan\" has no matching style layers. The style has no layers. Declared source ids: \"japan\", \"omt\".",
            GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void P3b_EmptyStyleReportsEmptyLayersAndDeclarations()
    {
        var style = CreateStyle([], []);

        Assert.Equal(
            "Source \"japan\" has no matching style layers. The style has no layers. The style declares no sources.",
            GetControllerDiagnostic("japan", style));
    }

    [Fact]
    public void P4_SourceComparisonIsOrdinal()
    {
        var style = CreateStyle(["Japan"], ["Japan"]);

        Assert.Equal(
            "Source \"japan\" has no matching style layers. Layer source ids: \"Japan\". Declared source ids: \"Japan\".",
            GetControllerDiagnostic("japan", style));
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T1_SourceThenStyleComputesFinalDiagnostic()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);

            Assert.Contains("Source \"japan\"", control.SourceStyleDiagnostic);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T2_StyleThenSourceComputesFinalDiagnostic()
    {
        RunWithControl(control =>
        {
            control.Style = CreateStyle(["omt"], ["omt"]);
            control.Source = new TestSource("japan");

            Assert.Contains("Source \"japan\"", control.SourceStyleDiagnostic);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T3_MismatchToMatchingStyleRaisesOneClearNotification()
    {
        RunWithControl(control =>
        {
            control.Style = CreateStyle(["omt"], ["omt"]);
            control.Source = new TestSource("japan");
            Assert.NotNull(control.SourceStyleDiagnostic);
            var notifications = ObserveDiagnostic(control);

            control.Style = CreateStyle(["japan"], ["japan"]);

            Assert.Null(control.SourceStyleDiagnostic);
            Assert.Equal(new string?[] { null }, notifications);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T4_MatchingToMismatchedSourceRaisesOneEnterNotification()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["japan"], ["japan"]);
            var notifications = ObserveDiagnostic(control);

            control.Source = new TestSource("omt");

            Assert.NotNull(control.SourceStyleDiagnostic);
            Assert.Single(notifications);
            Assert.Equal(control.SourceStyleDiagnostic, notifications[0]);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T5_MismatchToNullStyleRaisesOneClearNotification()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);
            var notifications = ObserveDiagnostic(control);

            control.Style = null;

            Assert.Null(control.SourceStyleDiagnostic);
            Assert.Equal(new string?[] { null }, notifications);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T6_MismatchToNullSourceRaisesOneClearNotification()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);
            var notifications = ObserveDiagnostic(control);

            control.Source = null;

            Assert.Null(control.SourceStyleDiagnostic);
            Assert.Equal(new string?[] { null }, notifications);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T7_MismatchToDifferentMismatchRaisesChangedMessage()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);
            var notifications = ObserveDiagnostic(control);

            control.Source = new TestSource("other");

            Assert.Single(notifications);
            Assert.Equal(control.SourceStyleDiagnostic, notifications[0]);
            Assert.Contains("Source \"other\"", notifications[0]);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T8_DifferentStyleInstanceWithSameMessageDoesNotNotify()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);
            var notifications = ObserveDiagnostic(control);
            var before = control.SourceStyleDiagnostic;

            control.Style = CreateStyle(["omt"], ["omt"]);

            Assert.Empty(notifications);
            Assert.Equal(before, control.SourceStyleDiagnostic);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T9_BothAssignmentOrdersRaiseOneEnterNotification()
    {
        RunWithControl(control =>
        {
            var notifications = ObserveDiagnostic(control);
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);
            Assert.Single(notifications);
        });

        RunWithControl(control =>
        {
            var notifications = ObserveDiagnostic(control);
            control.Style = CreateStyle(["omt"], ["omt"]);
            control.Source = new TestSource("japan");
            Assert.Single(notifications);
        });
    }

    [Trait("Category", "E2E")]
    [Fact]
    public void T11_SetValueOnGetterOnlyDiagnosticThrowsAndPreservesValue()
    {
        RunWithControl(control =>
        {
            control.Source = new TestSource("japan");
            control.Style = CreateStyle(["omt"], ["omt"]);
            var before = control.SourceStyleDiagnostic;

            var exception = Assert.Throws<ArgumentException>(() =>
                control.SetValue(MapControl.SourceStyleDiagnosticProperty, "x"));

            Assert.Equal(before, control.SourceStyleDiagnostic);
        });
    }

    [Fact]
    public void T12_IdsUseRelaxedJsonEscapingWithExactMessage()
    {
        const string sourceId = "a'b\r\n\t\\\"日本語";
        var style = CreateStyle([sourceId, "other"], ["other"]);

        Assert.Equal(
            """Source "a'b\r\n\t\\\"日本語" has no matching style layers. Layer source ids: "other". Declared source ids: "a'b\r\n\t\\\"日本語", "other".""",
            GetControllerDiagnostic(sourceId, style));
    }

    private static string? GetControllerDiagnostic(string sourceId, CompiledStyle style)
    {
        var controller = new MapController(TestViewport());
        try
        {
            controller.SetSource(new TestSource(sourceId));
            controller.SetStyle(style);
            return controller.SourceStyleDiagnostic;
        }
        finally
        {
            controller.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static List<string?> ObserveDiagnostic(MapControl control)
    {
        var values = new List<string?>();
        control.PropertyChanged += (_, args) =>
        {
            if (args.Property == MapControl.SourceStyleDiagnosticProperty)
            {
                values.Add(control.SourceStyleDiagnostic);
            }
        };
        return values;
    }

    private static void RunWithControl(Action<MapControl> action) =>
        Stage1AcceptanceTests.RunOnHeadlessUi(() =>
        {
            var control = new MapControl();
            try
            {
                action(control);
            }
            finally
            {
                control.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });

    private static CompiledStyle CreateStyle(
        IReadOnlyList<string> sourceIds,
        IReadOnlyList<string> layerSourceIds,
        double? minZoom = null)
    {
        var sources = string.Join(",", sourceIds.Select(id =>
            $"{Json(id)}:{{\"type\":\"vector\",\"tiles\":[\"https://example.com/{{z}}/{{x}}/{{y}}.pbf\"]}}"));
        var layers = string.Join(",", layerSourceIds.Select((sourceId, index) =>
            $"{{\"id\":{Json($"layer-{index}")},\"type\":\"line\",\"source\":{Json(sourceId)},\"source-layer\":\"water\""
            + (minZoom is { } zoom ? $",\"minzoom\":{zoom.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : string.Empty)
            + "}"));

        return StyleCompiler.Compile(
            $"{{\"version\":8,\"sources\":{{{sources}}},\"layers\":[{layers}]}}");
    }

    private static string Json(string value) => JsonSerializer.Serialize(value);

    private static ViewportSnapshot TestViewport() => new(
        new CameraState(WebMercator.Project(new LngLat(0, 0)), 0, 0, Insets.Zero),
        new ViewportMetrics(new SizeD(100, 100), 1));

    private sealed class TestSource : IMvtTileSource
    {
        public TestSource(string id)
        {
            Descriptor = new MvtTileSourceDescriptor(id, new TilePyramidSpec(0, 4, wrapX: true));
        }

        public MvtTileSourceDescriptor Descriptor { get; }

        public ValueTask<MvtFetchResult> FetchAsync(
            TileId tile,
            CancellationToken cancellationToken) =>
            new(MvtFetchResult.FromNoData(tile, NoDataReason.Empty));
    }
}
