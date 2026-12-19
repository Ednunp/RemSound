namespace RemSound.App;

/// <summary>
/// Abstraction over a screen-reader speech backend, so RemSound can speak text straight to whatever
/// screen reader is running (NVDA, JAWS, SAPI, ...). Needed for feedback the screen reader can't
/// otherwise observe — most importantly a GLOBAL hotkey firing while RemSound isn't focused, where
/// NVDA reads nothing on its own.
///
/// Two implementations, picked per OS in <see cref="ScreenReader"/>: <see cref="PrismScreenReaderOutput"/> on
/// Windows 10 and later, and <see cref="TolkScreenReaderOutput"/> on Windows 7 and 8, which Prism does not support.
/// </summary>
internal interface IScreenReaderOutput
{
    /// <summary>Speak <paramref name="text"/> through the active screen reader. <paramref name="interrupt"/>
    /// true cuts off whatever it's currently saying. Returns true if the text was handed to a screen
    /// reader, false if none is available. Best-effort — never throws.</summary>
    bool Speak(string text, bool interrupt = true);

    /// <summary>Release the backend. Safe to call more than once.</summary>
    void Shutdown();
}
