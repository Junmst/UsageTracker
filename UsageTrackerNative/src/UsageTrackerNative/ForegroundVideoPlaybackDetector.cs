namespace UsageTrackerNative;

internal static class ForegroundVideoPlaybackDetector
{
    public static bool IsDetected(
        bool isShellOrSystemSurface,
        bool isMusicSurface,
        bool isBrowser,
        bool smtcQueried,
        bool smtcHasSession,
        bool smtcPlaying,
        bool foregroundAudioPlaying,
        bool activeTabMatchesMediaTitle)
    {
        if (isShellOrSystemSurface || isMusicSurface)
        {
            return false;
        }

        if (smtcQueried && smtcHasSession)
        {
            var mediaActive = smtcPlaying || foregroundAudioPlaying;
            if (!mediaActive)
            {
                return false;
            }

            if (!isBrowser)
            {
                return true;
            }

            // Browser: always require title match.
            // SMTC sessions and foreground audio sessions in a browser process can
            // originate from any tab — including background tabs.  Even when both
            // signals are active simultaneously that only proves *some* tab is
            // playing, not necessarily the foreground one.  Title matching is the
            // only reliable way to confirm the active tab is the source.
            return activeTabMatchesMediaTitle;
        }

        // No SMTC session: for non-browser apps rely on the Windows audio session.
        // Browsers are excluded here because any notification sound or background tab
        // would otherwise trigger a false positive.
        return !isBrowser && foregroundAudioPlaying;
    }
}
