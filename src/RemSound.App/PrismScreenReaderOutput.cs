using System.Runtime.InteropServices;

namespace RemSound.App;

/// <summary>
/// Prism-backed <see cref="IScreenReaderOutput"/>, for Windows 10 and later. Prism (https://github.com/ethindp/prism,
/// MPL-2.0) is the successor to Tolk; its <c>prism.dll</c> ships next to the exe (third-party\prism\BUILD.md).
///
/// Only screen readers are used, never Prism's speech engines (SAPI, OneCore): Tolk was never asked to fall back on SAPI,
/// so with no screen reader running RemSound stays silent, as before. A screen reader is looked for on the first
/// <see cref="Speak"/> and again at most every <see cref="RetryAfter"/> while there is none. One that goes away (Prism's
/// NVDA connection never reconnects after NVDA restarts) fails the next output, which looks again at once. Prism's
/// backends are not thread-safe, so every call into one is under the lock.
/// </summary>
internal sealed class PrismScreenReaderOutput : IScreenReaderOutput
{
    private const int PrismOk = 0;
    private const ulong SupportedAtRuntime = 1UL << 0;
    private const ulong IsScreenReader = 1UL << 56;
    private const ulong RequiresExplicitSelection = 1UL << 58;

    private readonly object sync = new();
    private IntPtr context;
    private IntPtr backend;
    private bool hasContext;        // prism_init succeeded; kept for the session
    private bool hasBackend;        // a screen reader is there to speak
    private bool dllMissing;        // prism.dll would not load: nothing will ever speak, so stop looking
    private long lastAttemptMs = long.MinValue;

    /// <summary>How long after finding no screen reader RemSound looks again, the next time it has something to say.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    /// <summary>Gate seams: stand-ins for Prism's calls and for the clock. <see cref="FindForTest"/> says whether a screen
    /// reader was found; <see cref="OutputForTest"/> returns a PrismError.</summary>
    internal Func<bool>? InitForTest;
    internal Func<bool>? FindForTest;
    internal Func<string, int>? OutputForTest;
    internal Func<long>? ClockForTest;
    internal int AttemptsForTest;

    /// <summary>prism.dll could not be loaded, so this backend will never speak.</summary>
    internal bool LibraryMissing { get { lock (sync) return dllMissing; } }

    public bool Speak(string text, bool interrupt = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        lock (sync)
        {
            if (!EnsureBackend()) return false;
            if (Output(text, interrupt) == PrismOk) return true;
            DropBackend();
            lastAttemptMs = long.MinValue;
            return EnsureBackend() && Output(text, interrupt) == PrismOk;
        }
    }

    public void Shutdown()
    {
        lock (sync)
        {
            DropBackend();
            if (hasContext && InitForTest is null)
            {
                try { prism_shutdown(context); } catch { /* best-effort */ }
            }
            context = IntPtr.Zero;
            hasContext = false;
            lastAttemptMs = long.MinValue;
        }
    }

    private bool EnsureBackend()
    {
        if (hasBackend) return true;
        if (dllMissing) return false;
        var now = ClockForTest?.Invoke() ?? Environment.TickCount64;
        if (lastAttemptMs != long.MinValue && now - lastAttemptMs < (long)RetryAfter.TotalMilliseconds) return false;
        lastAttemptMs = now;
        AttemptsForTest++;
        try
        {
            if (!hasContext) hasContext = InitForTest?.Invoke() ?? CreateContext();
            if (hasContext) hasBackend = FindForTest?.Invoke() ?? FindScreenReader();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            dllMissing = true;
        }
        catch { hasBackend = false; }
        return hasBackend;
    }

    private bool CreateContext()
    {
        context = prism_init(IntPtr.Zero);
        return context != IntPtr.Zero;
    }

    /// <summary>The highest-priority screen reader that is running and initializes, as prism_registry_create_best picks,
    /// but skipping the speech engines it would fall back on.</summary>
    private bool FindScreenReader()
    {
        var ids = new List<(ulong Id, int Priority)>();
        var count = (int)prism_registry_count(context);
        for (var i = 0; i < count; i++)
        {
            var id = prism_registry_id_at(context, (nuint)i);
            if (id != 0) ids.Add((id, prism_registry_priority(context, id)));
        }
        foreach (var (id, _) in ids.OrderByDescending(p => p.Priority))
        {
            var candidate = prism_registry_create(context, id);
            if (candidate == IntPtr.Zero) continue;
            var features = prism_backend_get_features(candidate);
            if ((features & (IsScreenReader | SupportedAtRuntime | RequiresExplicitSelection)) == (IsScreenReader | SupportedAtRuntime)
                && prism_backend_initialize(candidate) == PrismOk)
            {
                backend = candidate;
                return true;
            }
            prism_backend_free(candidate);
        }
        return false;
    }

    private int Output(string text, bool interrupt)
    {
        try { return OutputForTest?.Invoke(text) ?? prism_backend_output(backend, text, interrupt); }
        catch { return -1; }
    }

    private void DropBackend()
    {
        if (backend != IntPtr.Zero)
        {
            try { prism_backend_free(backend); } catch { /* best-effort */ }
        }
        backend = IntPtr.Zero;
        hasBackend = false;
    }

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr prism_init(IntPtr cfg);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void prism_shutdown(IntPtr ctx);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint prism_registry_count(IntPtr ctx);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong prism_registry_id_at(IntPtr ctx, nuint index);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int prism_registry_priority(IntPtr ctx, ulong id);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr prism_registry_create(IntPtr ctx, ulong id);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void prism_backend_free(IntPtr backend);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong prism_backend_get_features(IntPtr backend);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int prism_backend_initialize(IntPtr backend);

    [DllImport("prism.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int prism_backend_output(IntPtr backend, [MarshalAs(UnmanagedType.LPUTF8Str)] string text,
        [MarshalAs(UnmanagedType.U1)] bool interrupt);
}
