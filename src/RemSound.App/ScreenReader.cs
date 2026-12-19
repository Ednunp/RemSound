namespace RemSound.App;

/// <summary>
/// Process-wide screen-reader speech. Used for feedback the screen reader can't otherwise observe —
/// chiefly the "speak the status line" hotkey (GitHub issue #13), which must read aloud even when the
/// global hotkey fires while RemSound isn't the focused window.
///
/// Holds a single backend, created once on first use: Prism on Windows 10 and later, Tolk on Windows 7 and 8,
/// which Prism does not support.
/// </summary>
internal static class ScreenReader
{
    private static readonly object sync = new();
    private static IScreenReaderOutput? backend;

    /// <summary>
    /// Say nothing at all. The gate sets this for its whole run: a test that drives the window drives the code that
    /// speaks, and on 2026-09-20 Ed heard fragments of it — "password", "connected", "ticked us" — coming out of
    /// NVDA while a gate run was going on. A test that makes a noise on somebody's machine is a broken test, and
    /// speech is a noise like any other.
    /// </summary>
    internal static bool Suppressed { get; set; }

    /// <summary>Gate seam: how many times speech or a spoken notification really went out. The gate's end-of-run guard
    /// wants none.</summary>
    internal static long ReachedForTest;

    private static IScreenReaderOutput Backend
    {
        get { lock (sync) { return backend ??= CreateBackend(); } }
    }

    private static IScreenReaderOutput CreateBackend() =>
        UsesPrism(Environment.OSVersion.Version) ? new PrismScreenReaderOutput() : new TolkScreenReaderOutput();

    internal static bool UsesPrism(Version windows) => windows.Major >= 10;

    /// <summary>Speak text through the active screen reader (best-effort; silent if none is running).
    /// Returns true if it reached a screen reader.</summary>
    public static bool Speak(string text, bool interrupt = true)
    {
        // A headless copy says nothing, but whoever drives it can read what it would have said (the speech command).
        HeadlessRecords.Note(HeadlessRecords.Speech, text);
        if (Suppressed) return false;
        Interlocked.Increment(ref ReachedForTest);
        var speaker = Backend;
        if (speaker.Speak(text, interrupt)) return true;
        // prism.dll would not load: Tolk, which ships beside it for Windows 7, takes over.
        if (speaker is not PrismScreenReaderOutput { LibraryMissing: true }) return false;
        lock (sync) { if (backend == speaker) backend = new TolkScreenReaderOutput(); }
        return Backend.Speak(text, interrupt);
    }

    /// <summary>Have the screen reader read <paramref name="text"/> for a control, through Windows' own notification
    /// (NVDA reads it natively - not an extra speech layer). Behind the same switch as <see cref="Speak"/>: this was
    /// raised directly from the pan and EQ tab, where a run driving the window would have spoken it (2026-09-24).</summary>
    public static void Notify(System.Windows.Forms.Control control, string text)
    {
        HeadlessRecords.Note(HeadlessRecords.Speech, text);
        if (Suppressed || Windowless.Hiding) return;
        Interlocked.Increment(ref ReachedForTest);
        control.AccessibilityObject.RaiseAutomationNotification(
            System.Windows.Forms.Automation.AutomationNotificationKind.ActionCompleted,
            System.Windows.Forms.Automation.AutomationNotificationProcessing.MostRecent,
            text);
    }

    /// <summary>Release the backend on app shutdown. Safe to call when nothing was ever spoken.</summary>
    public static void Shutdown()
    {
        lock (sync)
        {
            backend?.Shutdown();
            backend = null;
        }
    }
}
