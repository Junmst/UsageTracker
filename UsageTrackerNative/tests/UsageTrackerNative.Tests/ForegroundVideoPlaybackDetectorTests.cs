using UsageTrackerNative;
using Xunit;

namespace UsageTrackerNative.Tests;

public sealed class ForegroundVideoPlaybackDetectorTests
{
    [Fact]
    public void MatchedMediaSessionCanUseForegroundAudioWhenSmtcStatusIsNotPlaying()
    {
        var detected = ForegroundVideoPlaybackDetector.IsDetected(
            isShellOrSystemSurface: false,
            isMusicSurface: false,
            isBrowser: false,
            smtcQueried: true,
            smtcHasSession: true,
            smtcPlaying: false,
            foregroundAudioPlaying: true,
            activeTabMatchesMediaTitle: true);

        Assert.True(detected);
    }

    [Fact]
    public void BrowserAudioDoesNotLightIndicatorForDifferentActiveTab()
    {
        var detected = ForegroundVideoPlaybackDetector.IsDetected(
            isShellOrSystemSurface: false,
            isMusicSurface: false,
            isBrowser: true,
            smtcQueried: true,
            smtcHasSession: true,
            smtcPlaying: true,
            foregroundAudioPlaying: true,
            activeTabMatchesMediaTitle: false);

        Assert.False(detected);
    }

    [Fact]
    public void BrowserAudioLightsIndicatorWhenActiveTabMatchesMedia()
    {
        var detected = ForegroundVideoPlaybackDetector.IsDetected(
            isShellOrSystemSurface: false,
            isMusicSurface: false,
            isBrowser: true,
            smtcQueried: true,
            smtcHasSession: true,
            smtcPlaying: false,
            foregroundAudioPlaying: true,
            activeTabMatchesMediaTitle: true);

        Assert.True(detected);
    }

    [Fact]
    public void MusicAndShellSurfacesNeverLightVideoIndicator()
    {
        Assert.False(ForegroundVideoPlaybackDetector.IsDetected(
            isShellOrSystemSurface: false,
            isMusicSurface: true,
            isBrowser: false,
            smtcQueried: true,
            smtcHasSession: true,
            smtcPlaying: true,
            foregroundAudioPlaying: true,
            activeTabMatchesMediaTitle: true));

        Assert.False(ForegroundVideoPlaybackDetector.IsDetected(
            isShellOrSystemSurface: true,
            isMusicSurface: false,
            isBrowser: false,
            smtcQueried: true,
            smtcHasSession: true,
            smtcPlaying: true,
            foregroundAudioPlaying: true,
            activeTabMatchesMediaTitle: true));
    }

    [Fact]
    public void NonBrowserForegroundAudioRemainsFallbackWithoutSmtc()
    {
        var detected = ForegroundVideoPlaybackDetector.IsDetected(
            isShellOrSystemSurface: false,
            isMusicSurface: false,
            isBrowser: false,
            smtcQueried: false,
            smtcHasSession: false,
            smtcPlaying: false,
            foregroundAudioPlaying: true,
            activeTabMatchesMediaTitle: true);

        Assert.True(detected);
    }
}
