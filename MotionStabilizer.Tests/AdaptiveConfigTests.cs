using System.Text.Json;
using System.Text.Json.Serialization;
using MotionStabilizer.Models;
using MotionStabilizer.Services;
using Xunit;

namespace MotionStabilizer.Tests;

public class AdaptiveConfigTests
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public void LegacyProfilesKeepTheirModeAndReceiveConservativeDefaults()
    {
        var profile = JsonSerializer.Deserialize<ProfileData>(
            """{"Overlay":{"Shape":"DotMatrix","Opacity":40,"IsVisible":true}}""", Options)!;
        var overlay = profile.Overlay;
        Assert.Equal(OverlayShape.DotMatrix, overlay.Shape);
        Assert.Equal(40, overlay.Opacity);
        Assert.True(overlay.IsVisible);
        Assert.Equal(20, overlay.AdaptiveMaxOpacity);
        Assert.Equal(10, overlay.AdaptiveEdgeWidth);
        Assert.Equal(1.0, overlay.AdaptiveSensitivity);
        Assert.False(overlay.AdaptiveEdgeDots);
    }

    [Fact]
    public void AdaptiveSettingsNotifyAndSurviveProfileRoundTrip()
    {
        var store = new ConfigStore();
        int changes = 0;
        store.Changed += () => changes++;
        var overlay = store.Overlay;
        overlay.Shape = OverlayShape.Adaptive;
        overlay.AdaptiveMaxOpacity = 12;
        overlay.AdaptiveEdgeWidth = 8;
        overlay.AdaptiveSensitivity = 1.4;
        overlay.AdaptiveEdgeDots = true;
        Assert.Equal(5, changes);

        string json = JsonSerializer.Serialize(new ProfileData { Overlay = overlay }, Options);
        var restored = JsonSerializer.Deserialize<ProfileData>(json, Options)!.Overlay;
        Assert.Equal(OverlayShape.Adaptive, restored.Shape);
        Assert.Equal(12, restored.AdaptiveMaxOpacity);
        Assert.Equal(8, restored.AdaptiveEdgeWidth);
        Assert.Equal(1.4, restored.AdaptiveSensitivity);
        Assert.True(restored.AdaptiveEdgeDots);
        Assert.Equal("Shape: Shape_Adaptive", OsdTextBuilder.Build(
            HotkeyNames.CycleOverlayShape, restored, new(), new(), false, key => key, ""));
    }

    [Theory]
    [InlineData(-10, 5, 5, 0.5)]
    [InlineData(100, 35, 25, 2.0)]
    public void AdaptiveSettingsStayWithinLimits(int input, int darkness, int width, double sensitivity)
    {
        var overlay = new OverlayConfig
        {
            AdaptiveMaxOpacity = input,
            AdaptiveEdgeWidth = input,
            AdaptiveSensitivity = input
        };
        Assert.Equal(darkness, overlay.AdaptiveMaxOpacity);
        Assert.Equal(width, overlay.AdaptiveEdgeWidth);
        Assert.Equal(sensitivity, overlay.AdaptiveSensitivity);
        overlay.AdaptiveSensitivity = double.NaN;
        Assert.Equal(1.0, overlay.AdaptiveSensitivity);
    }

    [Fact]
    public void StatusOnlyNotifiesWhenItsKeyChanges()
    {
        string original = AdaptiveStatus.Key;
        int notifications = 0;
        void OnChange() => notifications++;
        AdaptiveStatus.Set("Adaptive_Off");
        AdaptiveStatus.Changed += OnChange;
        try
        {
            AdaptiveStatus.Set("Adaptive_Waiting");
            AdaptiveStatus.Set("Adaptive_Waiting");
            AdaptiveStatus.Set("Adaptive_Active");
            Assert.Equal(2, notifications);
            Assert.Equal("Adaptive_Active", AdaptiveStatus.Key);
        }
        finally
        {
            AdaptiveStatus.Changed -= OnChange;
            AdaptiveStatus.Set(original);
        }
    }
}
