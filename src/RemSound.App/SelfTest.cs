using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using RemSound.Core;
using RemSound.Receiver;

namespace RemSound.App;

/// <summary>
/// The in-app self-test, run by <c>--selftest</c>. Modelled on Andre's Sensor Readout: a list of
/// named steps, each timed and reported PASS / FAIL / SKIP, a one-line summary, and an exit code
/// (0 = every step passed or skipped, 1 = at least one failed) so a build-and-publish script can
/// gate on it.
///
/// The steps run INSIDE a real RemSound process on purpose — that's the only way to exercise the
/// genuine audio path, encryption, wire format and config/profile code rather than a stand-in.
/// Settings, profiles and logs live in a throwaway folder for the whole run: the one given with
/// --config-dir, or a temporary one made in <see cref="Run"/> when none is (run-tests.ps1 passes none).
/// A self-test never makes a sound. Until 2026-09-13 a run without --config-dir wrote the real settings
/// next to the exe and relied on each step putting them back.
/// </summary>
internal static partial class SelfTest
{
    private sealed class Result
    {
        public string Name = "";
        public string Status = "";   // PASS | FAIL | SKIP
        public string Message = "";
        public long Ms;
    }

    /// <summary>A step asserts with <see cref="Check"/> (failure) or bails with <see cref="Skip"/>
    /// (not applicable on this machine, e.g. no audio device). Both are signalled by exception so a
    /// step body reads as straight-line code.</summary>
    private sealed class CheckFailed : Exception { public CheckFailed(string m) : base(m) { } }
    private sealed class StepSkipped : Exception { public StepSkipped(string m) : base(m) { } }

    /// <summary>How many assertions have been executed, ever, in this process. Snapshotted around
    /// each <see cref="RunStep"/> so a step that finishes having asserted NOTHING can be failed
    /// rather than counted as proof. A step that returns a cheerful summary having checked nothing
    /// is indistinguishable, from outside, from one that verified everything — this is what makes
    /// them distinguishable. 2026-08-24.</summary>
    private static int assertionsRun;

    private static void Check(bool condition, string failMessage)
    {
        assertionsRun++;
        if (!condition) throw new CheckFailed(failMessage);
    }

    /// <summary>Assert that something a test needs is actually present, and hand it back non-null.
    ///
    /// <para>Exists because <c>x ?? throw new CheckFailed(…)</c> reads as an assertion but was
    /// invisible to the assertion counter, so a step whose only checks were of that shape looked
    /// like a step that checked nothing. Routing them through here makes them count.</para></summary>
    private static T Require<T>(T? value, string failMessage) where T : class
    {
        assertionsRun++;
        return value ?? throw new CheckFailed(failMessage);
    }

    private static string Skip(string why) => throw new StepSkipped(why);

    /// <summary>The first failure to build the main window, once one has happened, so the steps after it can point back
    /// at it rather than repeat it forty times.</summary>
    private static string? mainWindowBuildFailure;

    /// <summary>
    /// What a step does when it cannot build the main window: the FIRST such step fails with the real error, and every
    /// one after it skips, pointing back at that failure.
    ///
    /// <para>It used to be a skip in all forty places. On 2026-09-23 the constructor was broken on purpose so that it
    /// threw on Windows 10 and 11 only, and the self-test said "PASS - 223 passed, 45 skipped". With RemSound open, the
    /// gate's one real launch check skips as well, so the whole gate would have called a window that could not open
    /// "safe to publish". A window that cannot be built is the loudest failure there is, never a gap in coverage.</para>
    /// </summary>
    private static string MainWindowCouldNotBeBuilt(Exception ex)
    {
        var what = $"{ex.GetType().Name}: {ex.Message}";
        if (mainWindowBuildFailure is not null)
        {
            return Skip($"the main window could not be built, which has already failed above ({mainWindowBuildFailure})");
        }
        mainWindowBuildFailure = what;
        throw new CheckFailed($"the main window could not be built: {what}");
    }

    /// <summary>Non-overlapping count of <paramref name="needle"/> in <paramref name="haystack"/> —
    /// used by the log-rotation integrity checks to prove each line survives exactly once.</summary>
    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return 0;
        var count = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    public static int Run(string[] args)
    {
        // Every step works in a throwaway settings folder — see the class summary.
        using var throwawaySettings = CommandLine.TryGetConfigDir(args, out _)
            ? null
            : AppConfig.UseThrowawayUserDataDirectory(Path.Combine(Path.GetTempPath(), "remsound-selftest-" + Guid.NewGuid().ToString("N")));
        // One second: the checks are met well inside it (the review, 2026-09-28); what the sound is like is the simulator's job.
        var seconds = int.TryParse(ValueAfter(args, "--seconds"), out var s) && s is > 0 and <= 30 ? s : 1;
        // Before any step can write it: the file every DAW's plugin reads. The last step proves it untouched.
        realPluginPointerAtStart = ReadRealPluginPointer();
        // --only <words>: run just the steps whose names contain them, to iterate on a few. Never a pass: the result
        // says PARTIAL and the exit code is 3, so a partial run can't be taken for the gate.
        onlyStepsContaining = ValueAfter(args, "--only");
        // --pack feature | full (the default), and --areas: which of the two packs to run (SelfTest.Packs.cs).
        ConfigurePack(args);
        // --layout-scale, --layout-theme and --ui-pictures: the layout checks' own processes, and pictures (SelfTest.Layout.cs).
        ConfigureLayout(args);

        // Not a word out loud for the whole run. Driving the window drives the code that speaks, and a gate run
        // must never make a noise on the machine it is running on — Ed, 2026-09-20, hearing it through NVDA.
        var restoreSpeech = ScreenReader.Suppressed;
        ScreenReader.Suppressed = true;
        // Nor an accessibility event: a tick box toggled by a step tells the screen reader its new state, and focus moved by
        // a step says where it went (2026-09-27, the review of every step). Held for the whole run - see QuietForRun.
        var restoreEvents = WinEventNotifier.Quiet;
        Windowless.QuietForRun = true;
        WinEventNotifier.Quiet = true;
        // And not a sound: the cues are muted for the whole run, not step by step. A step that forgot to mute them
        // played them at whoever was at the screen (2026-09-24). Steps that change it put it back.
        var restoreCues = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        CuePlayer.NoDeviceForTest = true;
        RemSound.Plugin.PluginHelpSounds.NoDeviceForTest = true;
        // A run of the gate is not a start of the app: no step's first window plays the startup cue (the startup step
        // asks for it), and no window opens a key-click player on a real device as it puts its profile's cues in force
        // (2026-10-08, every cue the profile's).
        MainForm.StartupCuePlayedForTest = true;
        ActiveCues.ClicksAllowed = false;
        // The gate is started --silent, which marks the whole PROCESS a silent launch; the steps are the app's, not a
        // silent launch's, and several check exactly what a silent launch turns off (the update timer). The run's own
        // silence is the cue mute and the speech switch above (2026-09-25).
        var restoreSilentLaunch = Windowless.SilentLaunch;
        Windowless.SilentLaunch = false;
        PerformanceMode.NoEffectForTest = true;
        // Every plugin instance in the run talks to a listener of the run's own unless a step points it at a host of its
        // own - never at 47831, where the person's RemSound is usually listening. The last steps prove none did.
        using var pluginSink = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        RemSound.Plugin.RemSoundPlugin.BridgePortForTest = ((System.Net.IPEndPoint)pluginSink.Client.LocalEndPoint!).Port;
        RemSound.Plugin.RemSoundPlugin.RealPortInitialisationsForTest = 0;
        // And the installed service's settings (ProgramData\RemSound\service) are the service's, not the run's: a step
        // wrote them three times and put them back on a best-effort basis until 2026-09-24. The whole run gets its own.
        var serviceStoreBefore = ServiceStore.TestDirectoryOverride;
        var runServiceStore = Path.Combine(Path.GetTempPath(), "remsound-selftest-service-" + Guid.NewGuid().ToString("N"));
        ServiceStore.TestDirectoryOverride = runServiceStore;
        // Nothing in the run announces this computer on the network as a sender: the service's presence broadcast its
        // discovery announcement to the LAN from two steps until 2026-09-24.
        PeerDiscoveryService.NoNetworkForTest = true;
        PeerDiscoveryService.RealStartsForTest = 0;
        RemSound.Sender.AudioSender.CountOffMachineForTest = true;
        // Nor does anything in it ask the real router to open a port: a Preferences tick reaching the live mapper would.
        RouterPortMapper.NoNetworkForTest = true;
        // Nor ask GitHub for the newest server, nor stop on the out-of-date warning, on every step that joins a server.
        ServerVersionCheck.ForGateRun = true;
        // Nor open a browser: the help window's manual button, pressed by the dialog suite, would (2026-09-25). And the
        // help window gets the app's sounds and log, as it does at startup.
        HelpLauncher.BrowserForTest = RunBrowsed.Enqueue;
        HelpLauncher.WireContextHelp();
        try
        {
        Console.WriteLine($"RemSound self-test {CommandLine.AppVersion}  ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        Console.WriteLine();

        var results = new List<Result>();
        RunStep(results, "Audio round-trip (PCM)", () => AudioRoundTrip(opus: false, seconds));
        RunStep(results, "Audio round-trip (Opus)", () => AudioRoundTrip(opus: true, seconds));
        // MUST run before anything service-shaped: it asks whether the MAIN WINDOW pulls in
        // System.ServiceProcess, and once any other step has loaded that assembly the question can no
        // longer be answered in this process. It used to sit after the whole service suite, where it
        // silently checked nothing on every run.
        RunStep(results, "Main window builds without loading the service assembly (Win7-safe)", MainWindowServiceAssemblyFree);
        RunStep(results, "The main window can be built (the ordinary Windows 10 and 11 path)", TheMainWindowCanBeBuilt);
        RunStep(results, "GATE GUARD: a step that cannot build the main window fails, it never quietly skips", NoStepSkipsAWindowThatCannotBeBuilt);
        RunStep(results, "Encryption round-trip", Encryption);
        RunStep(results, "Packet framing and rejection (unknown types and cut-short payloads too)", PacketFraming);
        RunStep(results, "Audio ring buffer integrity (wrap, drop-oldest, underrun fill)", RingBufferIntegrity);
        RunStep(results, "24-bit PCM pack/unpack (sign, clamp, 1-LSB accuracy)", Pcm24RoundTrip);
        RunStep(results, "Updater tag filtering (client vs server releases, version order)", UpdaterTagFiltering);
        RunStep(results, "CGNAT range detection (RFC 6598)", CgnatDetection);
        RunStep(results, "Network QoS attach (traffic still flows, and attach reports honestly)", NetworkPrioritySmoke);
        RunStep(results, "PCM frame reassembly (order, loss, discard counters)", PcmReassembly);
        RunStep(results, "Receiver allow-list gate (stranger rejected, no session)", ReceiverAllowGate);
        RunStep(results, "Receiver decryptor: wrong key yields silence, not noise", DecryptorWrongKey);
        RunStep(results, "Heartbeat wire round-trip + ping→pong echo", HeartbeatEcho);
        RunStep(results, "Profile persistence tripwire (every field wired or declared)", ProfileDriftTripwire);
        RunStep(results, "Cue variant resolution (dedupe, order, chosen-default fallback)", CueVariantResolution);
        RunStep(results, "Updater swap + rollback (a failed update restores exactly)", UpdaterSwapRollback);
        RunStep(results, "ASIO per-driver tick memory (snapshot/restore round-trip)", AsioTickMemory);
        RunStep(results, "Encoder-boundary sample clamp (shared rule, exact count)", SampleClampRule);
        RunStep(results, "App settings save and reload", SettingsRoundTrip);
        RunStep(results, "Volume and pan actually move the sound (measured)", ShapingVolumeAndPan);
        RunStep(results, "All three EQ modes actually change the sound (measured, every band)", ShapingEqModes);
        RunStep(results, "The pan and EQ tab's real controls reach the live sound (measured through the window)", ShapingControlsReachTheLiveSound);
        RunStep(results, "Multi-output fan-out (both lanes)", FanOutToBothOutputs);
        RunStep(results, "Per-application send enumeration", AppSendEnumeration);
        RunStep(results, "Per-application capture lifecycle", AppSendCaptureLifecycle);
        RunStep(results, "Lifecycle churn (WASAPI and ASIO modes - a stand-in ASIO driver unless one is named - sources, pan/EQ, send/receive)", LifecycleChurn);
        RunStep(results, "Service app-yield token", ServiceInteractivePresence);
        RunStep(results, "Service sender parity (crypto, Opus frame, Small packets, lock to clock - whatever the profile says)", ServiceSenderParity);
        RunStep(results, "Elevated helper: no pipe deadlock on flooded output", ServiceProcessCaptureNoDeadlock);
        RunStep(results, "No-admin service restart fails safe (missing service)", ServiceRestartNoAdminFailsSafe);
        RunStep(results, "Default-output follower (service follows Windows default)", DefaultOutputFollower);
        RunStep(results, "Default follower exclusivity (locks out specific cards, in the window's three device lists)", DefaultFollowerExclusivity);
        RunStep(results, "Service profile isolation (location + hidden from pickers)", ServiceProfileIsolation);
        RunStep(results, "A send source that failed is tried again until it opens", AFailedSendSourceIsTriedAgain);
        RunStep(results, "A send source that dies is re-opened alone; the rest, and ASIO, carry on", ADeadSendSourceIsReopenedAlone);
        RunStep(results, "Service send host (headless stream + yield)", ServiceSendHostStream);
        RunStep(results, "The service sends only to the people ticked: nobody ticked is nobody", ServiceSendsOnlyToThePeopleTicked);
        RunStep(results, "The service looks a name up again until it answers", ServiceLooksNamesUpAgainUntilTheyAnswer);
        RunStep(results, "The service follows a server by name that moves to a new address", ServiceFollowsAServerThatMoves);
        RunStep(results, "Service network presence (reachable + shell teardown)", ServiceNetworkPresenceReachable);
        RunStep(results, "MAIN WINDOW CONNECTIVITY TAB: Add peer by IP straight after Remembered peers, then the lock, Connect to server, Web listener and the status, in the order Tab meets them", ConnectivityTabOrder);
        RunStep(results, "SERVER HAND-OVER: a goodbye goes three times, even before the list, and stops at a new hello; nothing reaches a server just left outside the group; the service sends to nobody before its goodbye", TheServerHandOver);
        RunStep(results, "Service reachability-gated sending (drop dead peers, re-arm recovered)", ServiceReachabilityGating);
        RunStep(results, "The service stops sending to a peer that stops answering, and starts again when it answers", TheServiceDropsAndRearmsAPeer);
        RunStep(results, "Service silent-capture self-heal (issue #23 boot re-open ladder, driven through the real host)", ServiceSilentCaptureSelfHeal);
        RunStep(results, "SERVICE BOOT EAR: before anyone signs in, the service listens to every program but itself; back to the chosen output at sign-in, after five minutes, or at once if that is deaf too", ServiceBootEar);
        RunStep(results, "Send-app capture change-detection (catch an app the instant it opens)", SendAppCaptureChangeDetection);
        RunStep(results, "Remembered applications list is global + clearable", RememberedApplicationsGlobal);
        RunStep(results, "Remembered peers migrate once (cleared list not resurrected)", RememberedPeersMigrationOnce);
        RunStep(results, "Session-start watcher lifecycle (construct/rehook/dispose)", SessionStartWatcher);
        RunStep(results, "ASIO apartment thread (single STA home for driver calls)", AsioApartmentThread);
        RunStep(results, "Send-app lists semantics (ticked → Active, out of Remembered)", SendAppListSemantics);
        RunStep(results, "Service registration args", ServiceRegistrationArgs);
        RunStep(results, "Service self-contained install (own bin + user stop rights)", ServiceSelfContainedInstall);
        RunStep(results, "Recording engine (every file format writes real content, and nothing leaks)", RecordingEngine);
        RunStep(results, "Recording: two peers, each track holds its OWN audio", RecordingMultiPeerSplit);
        RunStep(results, "Recording reports its own death (never silently stops)", RecordingReportsItsOwnDeath);
        RunStep(results, "RECORDING DIES: the window stops it, puts Start back and tells the person once, with the reason", ARecordingThatDiesTellsThePerson);
        RunStep(results, "Recording: every source and channel mode, judged by the file contents", RecordingModesByContent);
        RunStep(results, "v5 settings and shaping round-trip", V5ConfigRoundTrip);
        RunStep(results, "Profile save and reload", ProfileRoundTrip);
        RunStep(results, "What's-new update marker", WhatsNewMarkerRoundTrip);
        RunStep(results, "Diagnostics report privacy", DiagnosticsPrivacy);
        RunStep(results, "Bundled resources present", ResourcesPresent);
        RunStep(results, "GATE COPIES: a copy the gate starts keeps off the real ports and leaves the lock-screen service sending", GateCopiesLeaveTheServiceAlone);
        RunStep(results, "INSTALLED APPS ENTRY: an installed copy puts its publisher and version right at every start, and leaves a right one alone", InstalledAppsEntryKeptUpToDate);
        RunStep(results, "WHO MADE IT: Ed Pourtahmasbi in the About box, every program file's details, installed apps, the plugin's vendor, the licence and the readme", AuthorIsNamedEverywhere);
        RunStep(results, "Tick boxes: a spacebar toggle fires the state change, then focus, so NVDA reads the new state", AccessibilityAudit);
        RunStep(results, "Main window coverage (all tabs + controls)", MainWindowCoverage);
        RunStep(results, "Main window profile round-trip (controls load + save)", MainWindowProfileRoundTrip);
        RunStep(results, "Auto-save non-read-only profiles (options, guard, timer - and no cue, counted)", AutoSaveNonReadOnlyProfiles);
        RunStep(results, "A global hotkey's send/receive switch survives the auto-save", HotkeySwitchesSurviveTheAutoSave);
        RunStep(results, "Service verb gate (normal launch stays load-safe)", ServiceVerbGate);
        RunStep(results, "Main window builds where process-loopback is unsupported (Win7 launch, issue #22)", Win7SendModeConstruction);
        RunStep(results, "Service log discovery (newest activity log)", ServiceLogDiscovery);
        RunStep(results, "Sealed remote control (auth + replay + skew) + nonce discipline", SealedRemoteControl);
        RunStep(results, "Service folder lockdown args (cross-user LPE hardening)", ServiceDirHardeningArgs);
        RunStep(results, "Service folder repair (reproduce wrong-owner lockout → detect → repair → verify)", ServiceAccessRepairLoop);
        RunStep(results, "Elevated verbs carry the real user (SID pass-through) + logs stay readable", ElevatedIdentityPassThrough);
        RunStep(results, "About box shows only the newest releases (screen-reader-safe size, the rest kept in the repository)", AboutBoxNotesTrimmed);
        RunStep(results, "Latency slider reaches the streams it governs (one slider = one value)", LatencySliderReachesSessions);
        RunStep(results, "Auto-tune descends on evidence (never below the measured need)", AutoTuneDescentPolicy);
        RunStep(results, "Every control is specified (no control escapes the suite)", EveryControlIsSpecified);
        RunStep(results, "MAIN WINDOW ALT KEYS: no Alt key that opens a menu is also a control's, on any tab", MainWindowAltKeys);
        RunStep(results, "POP-UPS AND MENUS: a pop-up that comes by itself closes any open menu first, and gives the keyboard back to the window that had it", PopUpsCloseMenusAndGiveTheKeyboardBack);
        RunStep(results, "LISTS: Ctrl+A selects every row where several can be chosen; Manage named peers deletes every selected name at once", ListsSelectAllAndDeleteSeveral);
        RunStep(results, "PREFERENCES LOG: a save that changes nothing logs nothing, and a changed hotkey is logged by its keys", PreferencesLogOnlyWhatChanged);
        RunStep(results, "LOGS PER PROFILE: each profile logs by its own choice, this computer's setting following; never chosen follows the computer; new profiles off", LogsPerProfile);
        RunStep(results, "Every window is reachable by the audits (no unaudited dialog)", EveryDialogIsAudited);
        RunStep(results, "Dialog control suite (every dialog: names, mnemonics, tab order, theme, driven)", DialogControlSuite);
        // LAYOUT FOR SIGHTED PEOPLE (2026-09-28, SelfTest.Layout.cs): every window measured, at 100 % here and at 150 % and
        // 200 % in a process each (E), in both colour themes (I). Each check proves it can fail on a canary first.
        RunStep(results, "LAYOUT A: nothing is clipped by its container, in any window, tab or the plugin frame", LayoutNothingClipped);
        RunStep(results, "LAYOUT B: every window fits the screen - 1366 x 768 at 100 %, 1920 x 1080 at 150 and 200 %", LayoutWindowsFitTheScreen);
        RunStep(results, "LAYOUT C: no two controls overlap", LayoutNoOverlaps);
        RunStep(results, "LAYOUT D: text fits its control - labels, buttons, tick boxes, menus, tabs, lists with long device names, drop-downs, number and read-only boxes", LayoutTextFits);
        RunStep(results, "LAYOUT E: A to D, F, G, H and J hold at 150 % and 200 % (emulated, a process each)", LayoutAtLargerScaling);
        RunStep(results, "LAYOUT F: the plugin asks its host for the frame its panel needs, and the frame scrolls if a host gives less", LayoutPluginFrameFitsItsPanel);
        RunStep(results, "LAYOUT G: every label is shown or hidden with its control", LayoutLabelsHaveTheirControls);
        RunStep(results, "LAYOUT H: a label beside a tall control is level with its top", LayoutLabelsLevelWithTallControls);
        RunStep(results, "LAYOUT I: text contrast in both colour themes, a greyed out list's selected row included", LayoutContrastInBothThemes);
        RunStep(results, "LAYOUT J: every resizable window is usable at its minimum size", LayoutUsableAtMinimumSize);
        RunStep(results, "LAYOUT K: a dialog's commit buttons share one row at the bottom right, OK before Cancel (margins advisory)", LayoutCommitButtons);
        RunStep(results, "LAYOUT L: pictures of every window for a sighted reviewer (only with --ui-pictures, only on a hidden desktop)", LayoutPicturesForAReviewer);
        RunStep(results, "LAYOUT M: the help page's stylesheet - line length, contents in reach, option names whole, code font, dark theme, contrast", LayoutHelpPageStylesheet);
        RunStep(results, "NOTICES: About, the server notice, the plugin updates notice, context help and press a key open with nothing selected, on the same box with the same name", NoticesOpenWithNothingSelected);
        RunStep(results, "MAIN WINDOW PLACE: remembered only when asked - off opens as always, on is kept and restored, pulled onto a screen there is, never below its minimum", MainWindowRemembersItsPlaceWhenAsked);
        RunStep(results, "SHOWN TEXT: nothing is shown that only the screen reader needs - a checklist's line only when it is empty - and NVDA keeps every word", ShownTextIsForSightedPeople);
        RunStep(results, "COLONS: a label for a box, list, drop-down, number or slider ends with a colon after its Alt key; tick boxes, buttons, headings and tabs have none", LabelsEndWithAColon);
        RunStep(results, "EQ MODE LIST: greyed out it is drawn readably by RemSound, enabled by Windows, and read the same by a screen reader", EqModeListReadableWhileGreyedOut);
        RunStep(results, "Every sound is pinned (registry, custom paths, muting, checkbox suppression)", CueCoverage);
        RunStep(results, "CUES: a profile's own sound plays, an older profile's as it did; a cue switched off plays nothing", CuesPlayTheChosenSoundOrNothing);
        RunStep(results, "CUES UPDATED: an older profile sounds as it did, every cue carried into it, and saved it carries them all", CuesCarryIntoEveryProfileOnUpdate);
        RunStep(results, "CUES PER PROFILE: two profiles, two sets of sounds, in the window and outside it; a new profile and the startup sound follow the profile", EachProfileHasItsOwnCues);
        RunStep(results, "WEB LISTENER: a browser with the password hears every sending lane in numbered 5 ms Opus or exact PCM frames, fast; wrong passwords, mute and no password refused or silent; its window saves it in the profile, logged without the password", WebListenerStep);
        RunStep(results, "WEB LISTENER NEEDS A PASSWORD: OK with it on and no password says so and stays at the password box; with one, or with it off, OK closes", WebListenerNeedsAPassword);
        RunStep(results, "MUTE ALL AUDIO CUES: every cue, the key clicks and the plugin's help sounds silent in every profile, through the control channel, saved and logged; the profile untouched", MuteAllCuesSilencesEveryProfile);
        RunStep(results, "SHIPPED SOUNDS: every default sound is 16-bit stereo 44.1 kHz and credits Ed Pourtahmasbi and the RemSound default sound pack, nothing else", ShippedSoundsCreditEd);
        RunStep(results, "Latency estimate counts every stage (no silently-missing term)", LatencyEstimateComplete);
        RunStep(results, "Auto-tune: each lane learns only from itself, and never acts on state from while it was not running", AutoTuneStaleStateGuards);
        RunStep(results, "Auto-tune interval: every offered value survives a save", AutoTuneIntervalRoundTrips);
        RunStep(results, "Auto-tune climbs out of trouble (underruns raise, never freeze)", AutoTuneClimbsOutOfTrouble);
        RunStep(results, "Measured-latency readout keeps WASAPI and ASIO separate", MeasuredLatencyReadout);
        RunStep(results, "Plugin double-audio guard (a claimed peer leaves the speakers)", PluginDoubleAudioGuard);
        RunStep(results, "Plugin install/remove is per-user and exact (other plugins untouched)", PluginInstallRoundTrip);
        RunStep(results, "DAW plugin menu (install, remove, and both ticks - clicked, they change what they govern)", DawPluginMenu);
        RunStep(results, "App-plugin link: framing, loopback-only, and its measured latency cost", PluginBridgeLinkTest);
        RunStep(results, "Plugin end to end (peer reaches the DAW track and leaves the speakers)", PluginBridgeEndToEnd);
        RunStep(results, "Plugin survives the peer's session being pruned and reopened", PluginSurvivesSessionChurn);
        RunStep(results, "Several plugin instances at once (same peer, and different peers)", SeveralPluginInstancesAtOnce);
        RunStep(results, "A claimed peer who changes network path", AClaimedPeerWhoChangesPath);
        RunStep(results, "Three concurrent streams from one sender", ThreeConcurrentStreamsFromOneSender);
        RunStep(results, "Plugin lane never collides with a live capture lane", PluginLaneNeverCollides);
        RunStep(results, "An idle plugin lane is completely silent", IdlePluginLaneIsSilent);
        RunStep(results, "Format changes reach the plugin lane (and repeats do not)", PluginLaneFollowsFormatChanges);
        RunStep(results, "Plugin send end to end (a DAW track reaches every peer)", PluginSendEndToEnd);
        RunStep(results, "Plugin sends with no capture device ticked", PluginSendsWithNoCaptureDevice);
        RunStep(results, "Plugin lane obeys mute, recording and mandatory encryption", PluginLaneObeysTheHouseRules);
        RunStep(results, "Plugin instances in one DAW sum exactly", PluginInstancesSumExactly);
        RunStep(results, "Plugin lane ownership (last one out releases it, a crash times out)", PluginLaneOwnershipAndTimeout);
        RunStep(results, "Two DAWs at once (summed, and hand-over when one goes)", TwoDawsAtOnce);
        RunStep(results, "Plugin drift corrector (both directions, and idle when matched)", PluginDriftCorrector);
        RunStep(results, "Plugin window (peer list, job, bypass - screen-reader safe)", PluginWindowWiring);
        RunStep(results, "A DAW buffer of 4096 or more reaches the track whole, both ways", ABigDawBufferReachesTheTrackWhole);
        RunStep(results, "The plugin plays every block, whatever size the host hands it", ThePluginPlaysEveryBlockWhateverItsSize);
        RunStep(results, "The plugin keeps its choices when Active or Receive is switched off", ThePluginKeepsItsChoicesWhenSwitchedOff);
        RunStep(results, "A plugin removed from its track stops taking part", APluginRemovedFromItsTrackStopsTakingPart);
        RunStep(results, "The parameter watch never calls the host from its own thread", TheParameterWatchNeverCallsTheHostFromItsThread);
        RunStep(results, "Plugin rate conversion (a 44.1, 88.2 or 96 kHz DAW must not transpose anyone - to the cent, no gap, no click)", PluginRateConversion);
        RunStep(results, "PLUGIN RATE CHANGE: a DAW that moves from 44.1 to 96 kHz mid-session still sends its track in tune", PluginSurvivesAHostRateChange);
        RunStep(results, "The plugin actually ships in this build (and installs from it)", PluginPayloadPresent);
        RunStep(results, "The shipped plugin folder loads on its own (as a DAW loads it)", PluginFolderLoadsOnItsOwn);
        RunStep(results, "Plugin host contract (the properties without which no DAW loads it)", PluginHostContract);
        RunStep(results, "Plugin send passthrough and saved state", PluginSendPassthroughAndState);
        RunStep(results, "Plugin parameters (the screen-reader route that needs no window)", PluginParameters);
        RunStep(results, "Plugin: one instance sending AND receiving (the input goes out, never the output)", PluginBothDirectionsAtOnce);
        RunStep(results, "Plugin: several peers on one track (the app mixes the set)", PluginSeveralPeersOnOneTrack);
        RunStep(results, "Plugin: two tracks on one peer stay sample-aligned", PluginTwoTracksOnOnePeerStayAligned);
        RunStep(results, "Plugin: a slow start leaves no lasting lag between two tracks", PluginSlowStartLeavesNoLastingLag);
        RunStep(results, "Connected list holds still for a peer on two networks", ConnectedListHoldsStillForAMultiHomedPeer);
        RunStep(results, "A remembered peer the DNS got wrong still follows discovery", RememberedPeerFollowsDiscovery);
        RunStep(results, "One stream from a peer’s two addresses is one session", OneStreamFromTwoAddressesIsOneSession);
        RunStep(results, "ASIO: one driver instance carries both directions (real hardware, when named)", AsioOneDriverBothDirections);
        RunStep(results, "SHARED ASIO DEVICE: one per driver, shared by every holder, let go by the last - without hardware", SharedAsioDeviceIsSharedAndLetGoByTheLast);
        RunStep(results, "Plugin: levels in decibels, and a nudge that costs no audio", PluginLevelsInDecibels);
        RunStep(results, "Plugin: who is on the track survives the peer list changing", PluginPeerSetSurvivesTheListChanging);
        RunStep(results, "Plugin: a track saved by a test build opens with nobody chosen", PluginTestBuildTrackOpensWithNobodyChosen);
        RunStep(results, "Plugin link: the test builds' message types are refused", PluginLinkRefusesRetiredMessageTypes);
        RunStep(results, "Plugin link: a request without an ask number gets no audio", PluginLinkRequestNeedsAnAskNumber);
        RunStep(results, "Plugin link: a hello without a process id gets no reply", PluginLinkIgnoresAHelloWithoutAProcessId);
        RunStep(results, "Plugin logging (silent when off, honest when on)", PluginLogging);
        RunStep(results, "Plugin logging reaches the app's own log file (the wiring, not just the events)", PluginLoggingInTheApp);
        RunStep(results, "Every wired event is claimed (no handler escapes the suites)", EveryWiredEventIsClaimed);
        RunStep(results, "GATE GUARD: no reflection lookup in this suite can miss silently", GateHasNoSilentReflection);
        RunStep(results, "Every audio-axis test covers all THREE configurations (or says why not)", AudioConfigurationCoverage);
        foreach (var cfg in SuiteConfigs)
            RunStep(results, $"Control suite - {cfg.Name} (UI + accessibility + theme + effect)", () => RunControlSuite(cfg));
        RunStep(results, "Long-run hygiene (log rotation, crash-report cap, the fast timer only while streaming)", LongRunHygiene);
        RunStep(results, "PRIORITY MODE ON WINDOWS 10: a Windows that refuses the timer flag still gets full speed", PriorityModeOnWindows10);
        RunStep(results, "Service startup volume (boot-once decision + settings round-trip)", ServiceStartupVolume);
        RunStep(results, "Update install window (same-day, wraparound, retry timing)", UpdateInstallWindow);
        RunStep(results, "Each update frequency, chosen in Preferences, sets its interval - and a tick of the timer really checks", AuditUpdateCheckFrequencies);
        RunStep(results, "Release signing (verify, tamper, key-embed match)", ReleaseSigning);
        RunStep(results, "No copy of RemSound carries the signing key's folder", AuditNoCopyCarriesTheSigningKeyFolder);
        RunStep(results, "The release script hands RemSound the signing key", AuditReleaseScriptHandsOverTheSigningKey);
        RunStep(results, "Updater refuses an unsigned or badly-signed release (enforcement flow)", UpdaterRefusesUnsignedRelease);
        RunStep(results, "A failed update keeps what it could not put back, and says so", AFailedUpdateKeepsWhatItCouldNotPutBack);
        RunStep(results, "A download that stops arriving is given up; a slow one is not", AStalledDownloadIsGivenUpASlowOneIsNot);
        RunStep(results, "After a stalled download, Install now works again", InstallNowWorksAgainAfterAStalledDownload);
        RunStep(results, "The relay updater installs only a release signed by the release key", AuditRelayUpdaterInstallsOnlySignedReleases);
        RunStep(results, "The relay updater reads a long release list, and finds the server release in it", AuditRelayUpdaterReadsALongReleaseList);
        RunStep(results, "The relay updater refuses an old release put up under a new name", AuditRelayUpdaterRefusesAnOldReleaseUnderANewName);
        RunStep(results, "Server releases are signed the way the relay checks", AuditServerReleasesAreSignedTheWayTheRelayChecks);
        RunStep(results, "The relay runs as its own user, with a private log", AuditRelayRunsAsItsOwnUserWithAPrivateLog);
        RunStep(results, "Relay groups: framing, member addresses and the member list", AuditRelayGroupFramingAndMembers);
        RunStep(results, "Several people share one relay, each heard as themselves", AuditSeveralPeopleShareOneRelay);
        RunStep(results, "Connecting to a relay, remembering it and ticking who is on it", AuditConnectingToARelayFromTheWindow);
        RunStep(results, "A server joined before the password's key is ready keeps its ticks", AServerJoinedBeforeTheKeyKeepsItsTicks);
        RunStep(results, "A save that fails keeps you where you are, with your changes", AFailedSaveKeepsYouWhereYouAre);
        RunStep(results, "Switching profile asks about unsaved changes, as New profile and Exit do", SwitchingProfileAsksAboutUnsavedChanges);
        RunStep(results, "Everybody on a server is there, and counted, while they answer - each with cues of their own", EverybodyOnAServerIsThereWhileItAnswers);
        RunStep(results, "A volume hotkey is a change to save, and is logged", AVolumeHotkeyIsAChangeToSave);
        RunStep(results, "The start-up update question is asked once a run, not at every profile switch", TheStartupUpdateQuestionIsAskedOnceARun);
        RunStep(results, "Remote system volume follows the default output when it moves", RemoteSystemVolumeFollowsTheDefaultOutput);
        RunStep(results, "Questions that can come from the tray open in front", QuestionsFromTheTrayOpenInFront);
        RunStep(results, "Context help: F1 on every control in every window opens its own help, in the right place", ContextHelpOnEveryControl);
        RunStep(results, "Shift+F1 opens the whole manual; F1 no longer does", ShiftF1OpensTheWholeManual);
        RunStep(results, "F1 help through the control channel", F1HelpThroughTheControlChannel);
        RunStep(results, "The help window reads the manual's own words", TheHelpWindowReadsTheManualsOwnWords);
        RunStep(results, "The context help message at start-up: once a run until hidden; Preferences brings it back", TheF1HelpMessageAtStartUp);
        RunStep(results, "GATE GUARD: every control, menu item and tab has context help, each in the manual once", EveryControlHasContextHelp);
        RunStep(results, "The update notice's countdown waits while context help is open", TheUpdateCountdownWaitsForContextHelp);
        RunStep(results, "The router mapping is asked for again before it runs out", RouterMappingIsAskedForAgainBeforeItRunsOut);
        RunStep(results, "With both output types, a peer playing on ASIO keeps its session", AnAsioCopyPlayingKeepsItsSessionAlive);
        RunStep(results, "Two receive threads each decrypt their own audio", TwoReceiveThreadsEachDecryptTheirOwnAudio);
        RunStep(results, "A session is never freed while it decodes", ASessionIsNeverFreedWhileItDecodes);
        RunStep(results, "GATE GUARD: a run makes no noise, including out loud", AGateRunMakesNoNoise);
        RunStep(results, "What happens when somebody else ticks you", WhatHappensWhenSomebodyTicksYou);
        RunStep(results, "ACCEPT ASK: answered Yes, that person is connected; answered No, left alone and not asked again", AcceptAskAnsweredYesAndNo);
        RunStep(results, "The send-only service, and somebody ticking it on a relay", TheServiceAndSomebodyTickingItOnARelay);
        RunStep(results, "One computer is one person on a server: the app, the service and every copy", OneComputerIsOnePersonOnAServer);
        RunStep(results, "Removing a peer while you are on a relay", RemovingAPeerWhileOnARelay);
        RunStep(results, "A peer list changing under you keeps the cursor on the person", TheCursorStaysOnThePerson);
        RunStep(results, "Unticking somebody keeps them unticked", UntickingSomebodyKeepsThemUnticked);
        RunStep(results, "Somebody on a server is in one list at a time, and the same machine twice says so", ServerPeopleAreInOneListAtATime);
        RunStep(results, "Somebody who goes away leaves the list (issue #31)", SomebodyWhoGoesAwayLeavesTheList);
        RunStep(results, "A server that stops listing its people loses them", AServerThatStopsListingItsPeopleLosesThem);
        RunStep(results, "The server line tells the truth: who is there, no password, not answering", TheServerLineTellsTheTruth);
        RunStep(results, "A server found at an address keeps its port, and the plugin says which row is the server one", AServerKeepsItsPortAndThePluginSaysWhichRowIsWhich);
        RunStep(results, "Heartbeats through a relay group", AuditRelayGroupHeartbeats);
        RunStep(results, "The app and the send-only service both take part in relay groups", AuditAppAndServiceTakePartInRelayGroups);
        RunStep(results, "A standard uncompressed frame goes out as one packet", PcmStandardFrameIsOnePacket);
        RunStep(results, "A lock-to-clock piece of uncompressed audio goes out as one packet", PcmLockToClockPieceIsOnePacket);
        RunStep(results, "A receiver gives a one-packet uncompressed frame the trim room of a 5 ms frame", ReceiverGivesAOnePacketFrameTheTrimRoomOfA5MsFrame);
        RunStep(results, "The per-person timing correction settles on the sender's clock", AuditPerPersonTimingSettlesOnTheSendersClock);
        RunStep(results, "The per-person timing correction ignores a wildly wrong reading", AuditPerPersonTimingIgnoresAWildReading);
        RunStep(results, "The per-person timing correction starts after one reading, used as it is", AuditPerPersonTimingStartsAfterOneReading);
        RunStep(results, "The per-person timing correction brings a lowered target down at the descent pace, and arrives", AuditPerPersonTimingBringsALoweredTargetDownNoFasterThanToday);
        RunStep(results, "The per-person timing correction never brings a backlog down faster than today", AuditPerPersonTimingBringsABacklogDownNoFasterThanToday);
        RunStep(results, "CROSS-PORT CONTRACT (the values other RemSounds depend on)", CrossPortContract);
        RunStep(results, "CROSS-PORT CONTRACT: the relay server and the app agree", CrossPortServerAgreesWithTheApp);
        RunStep(results, "Password derivation (any password derives a key; cached; 100k for cross-port compat)", PasswordDerivation);
        RunStep(results, "Relay address-proof echo (AddrCheck round-trip)", RelayAddrCheckEcho);
        // 2026-08-23 send/receive-path audit — one step per finding that can be pinned headlessly.
        // See AUDIT-FINDINGS.md; each was written to fail against the code as it was.
        RunStep(results, "AUDIT S1: sending off parks the ASIO lane (no delivery)", AuditAsioParkStopsDelivery);
        RunStep(results, "AUDIT S5: the audio loops are not async (they keep their Pro Audio thread)", AuditAudioLoopsAreNotAsync);
        RunStep(results, "AUDIT R4: Format packets fail closed, and every real sender format still passes", AuditFormatValidation);
        RunStep(results, "AUDIT R5: a malformed Format packet doesn't cost a working peer its session", AuditBadFormatKeepsTheExistingSession);
        RunStep(results, "AUDIT R3: a throwing recorder tap or per-peer filter can't be reported as a lost output device", AuditRecorderCannotKillTheOutput);
        RunStep(results, "AUDIT: a read-only readout holds still while a screen reader reads it", AuditReadoutHoldsStillWhileRead);
        RunStep(results, "AUDIT: the latency readout doesn't redraw (and speak) for wobble", AuditLatencyReadoutIgnoresWobble);
        RunStep(results, "AUDIT: the total-latency readout sits with the jitter-buffer controls in tab order", AuditLatencyReadoutSitsWithItsControls);
        RunStep(results, "AUDIT: the latency estimate uses the DEVICE'S figures, not constants", AuditLatencyUsesDeviceReportedFigures);
        RunStep(results, "AUDIT: output latency is reported PER LANE (both run at once)", AuditOutputLatencyIsReportedPerLane);
        RunStep(results, "AUDIT: jitter-buffer wording, in all THREE audio configurations", AuditJitterBufferWordingInEveryMode);
        RunStep(results, "AUDIT: the render log names the CONFIGURATION, not just the mode", AuditRenderLogNamesTheConfiguration);
        RunStep(results, "AUDIT: the sender's capture figure on the wire (both compatibility directions)", AuditCaptureLatencyOnTheWire);
        RunStep(results, "AUDIT: a dialog's change reaches the log, stamped with the configuration", AuditDialogLoggingIsStamped);
        RunStep(results, "AUDIT: logging OFF means nothing is written (including mid-session)", AuditLoggingIsGated);
        RunStep(results, "Logging: the readings file sums up every minute, and keeps every second only around a problem", LogReadingsFileFollowsTheRule);
        RunStep(results, "Logging: the plugin's log and readings follow the same rules", PluginLogFollowsTheRules);
        RunStep(results, "Logging: log files are named by when they started, and never share a file", LogFilesNamedByWhenTheyStarted);
        RunStep(results, "Logging: a run of audible gaps is one capture and one summary line", GapRunsAreOneCaptureAndOneLine);
        RunStep(results, "Logging: Preferences opens the current log and the logs folder (through the control channel)", PreferencesOpensTheCurrentLogAndFolder);
        RunStep(results, "Logging: every line starts with a severity word, the time and a category", LogLinesSaySeverityAndCategory);
        RunStep(results, "Logging: each reading is written only while what it measures is in use (all three configurations)", ReadingsOnlyWhileInUse);
        RunStep(results, "Logging: a disconnect says why, and a change in this computer's network is a line of its own", DisconnectsSayWhy);
        RunStep(results, "SIMULATOR LOGS: on a good or bad connection the log stays in time order and within the rule's bounds", SimulatorLogStaysWithinTheRule);
        RunStep(results, "AUDIT: the render period is read ONCE per tick and shared (auto-tune starvation)", AuditRenderPeriodIsReadOncePerTick);
        RunStep(results, "AUDIT: render time is attributed to the lane that spent it", AuditRenderWorkIsAttributedPerLane);
        RunStep(results, "AUDIT: the readout says NOT RECEIVING once the last stream goes", AuditReadoutSaysNotReceivingWhenStreamsGo);
        RunStep(results, "AUDIT: the faulted-output heal actually runs in the per-second tick", AuditFaultedOutputHealRunsInTheTick);
        RunStep(results, "AUDIT: the tuner's learned floor is not self-justifying (and relaxes)", AuditTunerFloorIsNotSelfJustifying);
        RunStep(results, "AUDIT: buffer depth is the deepest LANE, not primaries plus mirrors", AuditBufferDepthIsNotDoubleCounted);
        RunStep(results, "AUDIT: the plugin pan/EQ switch actually changes the audio (measured)", AuditPluginShapingSwitchActuallySwitches);
        RunStep(results, "AUDIT: two capture sources in one stream stay aligned (drift corrected)", AuditCaptureSourcesStayAligned);
        RunStep(results, "AUDIT: the one shared drift loop keeps its four hard-won safety rules", AuditSharedDriftLoopRules);
        RunStep(results, "AUDIT: switching an output lane off leaves no ring written-but-never-read, and a stalled one plays and records each peer once", AuditUntickedLaneIsNotFedForever);
        RunStep(results, "AUDIT: every peer is heard once, in all three configurations and through the all-sessions read", AuditEachPeerIsHeardOnceInEveryConfiguration);
        RunStep(results, "AUDIT: adding a capture source cannot freeze sending (a mix read never waits on the engine's lock)", AuditMixerNeverWaitsOnItsLockFromTheAudioThread);
        RunStep(results, "AUDIT: a 44.1 kHz mono 16-bit capture source is drift-corrected (fed audio counted in the mixer's units)", AuditCaptureDriftCountsInTheMixersUnits);
        RunStep(results, "Recording: every sending lane keeps its own ring, the DAW plugin's included (all three configurations)", RecordingKeepsEverySendingLaneApart);
        RunStep(results, "Keyboard: every Alt key goes where it says, and none takes a menu's, in every tab, dialog and configuration", KeyboardShortcutsGoWhereTheySay);
        RunStep(results, "Keyboard: a recording that cannot start says so in front, not behind", AuditRecordingStartFailureComesToTheFront);
        RunStep(results, "Keyboard: Additional service options can be cancelled and saves nothing until the service dialog's OK", AuditServiceAdditionalOptionsCanBeCancelled);
        RunStep(results, "Screen reader: choosing a sound changes what you hear, and your own file can be chosen back", AuditChoosingASoundIsWhatYouHear);
        RunStep(results, "AUDIT: changing a hotkey does not claim the profile has unsaved changes", AuditHotkeyChangeLeavesTheProfileClean);
        RunStep(results, "AUDIT: \"connected\" means the same in the connect cue, the status readout and the peer list", AuditConnectedMeansTheSameEverywhere);
        RunStep(results, "AUDIT: a missing password fingerprint names both causes, the likelier first", AuditMissingFingerprintNamesBothCauses);
        RunStep(results, "AUDIT: the long-run report says what could creep, in every configuration", AuditLongRunReportSaysWhatCreeps);
        RunStep(results, "AUDIT: the long-run report is actually WRITTEN when the old line goes silent", AuditLongRunReportIsActuallyWritten);
        RunStep(results, "SOAK: nothing creeps over twelve simulated hours", AuditNothingCreepsOverHours);
        RunStep(results, "SOAK: a disturbed cushion comes back to where it was, and a deep buffer walks back inside the cap", AuditResumeReturnsToWhereItWas);
        RunStep(results, "AUDIT: capture survives a sound card whose event never fires", AuditCaptureSurvivesADeadDeviceEvent);
        RunStep(results, "AUDIT: an output that comes back re-earns its learned floor", AuditReturningOutputForgetsItsOldFloor);
        RunStep(results, "AUDIT: a wake holds every lane and discards the readings across the gap, keeping what the tuner learned", AuditWakeHoldsTheTunerAndKeepsWhatItLearned);
        RunStep(results, "AUDIT: a wake puts back the tune the tuner had settled on, not its last moment", AuditWakePutsBackTheSettledTuneNotTheLastMoment);
        RunStep(results, "AUDIT: waking stops all the audio, starts it again and puts back the tune from before the sleep (all three configurations)", AuditWakeRestartsTheAudioWithTheTuneFromBeforeSleep);
        RunStep(results, "AUDIT: a wake puts back the tune with logging and auto-tune switched off (all three configurations)", AuditWakeRestoresTheTuneWithLogsOff);
        RunStep(results, "AUDIT: a deselected or switched ASIO driver gets the full interactive close time", AuditAsioDriverReleaseIsNotRushed);
        RunStep(results, "AUDIT: a stream coming back late after a wake cannot undo a raise (all three configurations)", AuditLateStreamAfterWakeKeepsARaise);
        RunStep(results, "AUDIT: a peer or source change forgets every tuner reading and keeps what it learned", AuditPeerOrSourceChangeForgetsEveryReading);
        RunStep(results, "AUDIT: every tuned route notices its output stopping and returning, the Mixed route included", AuditEveryTunedRouteNoticesItsOutputStopping);
        RunStep(results, "AUDIT: the Total latency box is true with logging and auto-tune off (all three configurations)", AuditTotalLatencyBoxIsTrueWithLoggingOff);
        RunStep(results, "AUDIT: the audio set-up is not redone every second, and the check asks what the set-up asks", AuditAudioSetupIsNotRedoneEverySecond);
        RunStep(results, "AUDIT: the service takes an app update only once it has finished landing, and its restart retries", AuditServiceUpdateWaitsForTheWholeSwap);
        RunStep(results, "AUDIT: the service handles a wake once and tidies its own logs", AuditServiceHandlesAWakeOnceAndTidiesItsLogs);
        RunStep(results, "AUDIT: the service sends a chosen application that starts after it does", AuditServiceSendsAnApplicationStartedLater);
        RunStep(results, "AUDIT: installing RemSound points the service at the installed copy", AuditServiceFollowsTheInstalledCopy);
        RunStep(results, "AUDIT: uninstalling offers to remove the DAW plugin and the service", AuditUninstallOffersThePluginAndTheService);
        RunStep(results, "AUDIT: the installed DAW plugin follows the app, and removing it stays inside its own folder", AuditInstalledPluginFollowsTheApp);
        RunStep(results, "AUDIT: --close asks the running copy to close before ending it", AuditCloseFromTheCommandLineAsksFirst);
        RunStep(results, "AUDIT: --list-profiles finds the profiles the app saved", AuditListProfilesFindsSavedProfiles);
        RunStep(results, "AUDIT: a profile holding a retired concealment tone loads as noise burst", AuditRetiredConcealmentTonesLoadAsNoiseBurst);
        RunStep(results, "AUDIT: keeping the machine awake belongs to the process, not one thread", AuditKeepAwakeBelongsToTheProcess);
        RunStep(results, "AUDIT: the plugin files are gathered after the plugin builds, and --help is current", AuditPluginFilesAreGatheredAfterThePluginBuilds);
        RunStep(results, "AUDIT: settings changed in a dialog are all recorded, and the checks never touch this PC's start-up entry", AuditDialogChangesAreRecorded);
        RunStep(results, "AUDIT: the long-run report counts frames sent on a send-only machine", AuditLongRunCountsSendOnlyFrames);
        RunStep(results, "AUDIT: the plugin log line has one writer", AuditPluginLogLineHasOneWriter);
        RunStep(results, "AUDIT: the status line gives no shared buffer figure", AuditStatusLineHasNoSharedBuffer);
        RunStep(results, "AUDIT: a failed service query reads as not installed only when it is not", AuditServiceQueryFailureMapping);
        RunStep(results, "AUDIT: profile and service files are written crash-safely", AuditProfileWritesAreCrashSafe);
        RunStep(results, "AUDIT: heartbeats log failures, not every ping", AuditHeartbeatLogsOnlyWhatMatters);
        RunStep(results, "AUDIT: the plugin link forgets a DAW once its last plugin goes", AuditPluginBridgeForgetsFinishedDaws);
        RunStep(results, "AUDIT: the post-decode step probe is fed for Opus streams", AuditOpusStepProbeIsFed);
        RunStep(results, "AUDIT: tight-latency capture reads integer PCM", AuditPushModeReadsIntegerCapture);
        RunStep(results, "AUDIT: a gate run touches no real settings and opens no real output", AuditGateRunTouchesNoRealSettingsOrOutputs);
        RunStep(results, "AUDIT: the About box's newest notes cover the whole release", AuditAboutNewestNotesCoverTheRelease);
        RunStep(results, "AUDIT: the colour theme's next-launch hint reaches a screen reader", AuditThemeHintReachesAScreenReader);
        RunStep(results, "AUDIT: the missing-manual message speaks to users, not builders", AuditHelpMessageSpeaksToUsers);
        RunStep(results, "AUDIT: Preferences messages name controls that exist", AuditPreferencesMessagesNameRealControls);
        RunStep(results, "AUDIT: the jitter buffer box has one name, whatever it starts as", AuditJitterBufferHasOneName);
        RunStep(results, "AUDIT: an old profile with retired settings still opens, and saving drops them", AuditOldProfileWithRetiredSettingsStillOpens);
        RunStep(results, "AUDIT: an old global config with retired settings still opens", AuditOldConfigWithRetiredSettingsStillOpens);
        RunStep(results, "OLD FILES: a profile and a global config saved by v5.9 and by v6.0 open field for field as they were saved", OldFilesOpenFieldForField);
        RunStep(results, "AUDIT: re-opening an output is not network jitter (both output kinds)", AuditOutputReopenIsNotJitter);
        RunStep(results, "AUDIT: a settling WASAPI endpoint is not taken as a clock", AuditSettlingEndpointIsNotTakenAsAClock);
        RunStep(results, "AUDIT: after a wake the report bursts and splits network gaps from render gaps", AuditPostWakeBurstSplitsNetworkFromRender);
        RunStep(results, "AUDIT: the log identifies exactly which build wrote it", AuditLogIdentifiesTheBuild);
        // 2026-08-24 audit of the plugin bridge, the recorder and the service.
        RunStep(results, "AUDIT REC1: a peer heard on BOTH lanes keeps all of both blocks in its track", AuditPeerTrackKeepsBothLanes);
        RunStep(results, "AUDIT REC2: a WAV stops at the 4 GB its header can describe, and says so", AuditWavStopsAtTheFormatLimit);
        RunStep(results, "Recording captures a peer in ALL THREE audio configurations", RecordingCapturesInEveryConfiguration);
        RunStep(results, "A lane's hardware figure never contains the jitter buffer", LaneHardwareNeverCountsTheBuffer);
        RunStep(results, "AUDIT INST1: the uninstaller refuses to delete a drive root or a system folder", AuditUninstallerRefusesDangerousFolders);
        RunStep(results, "AUDIT TICK1: the always-on per-second work runs with logging OFF", AuditTickWorkIsNotBehindTheLogSwitch);
        RunStep(results, "AUDIT SI1: force-close never reaches for the Windows service", AuditForceCloseSparesTheService);
        RunStep(results, "AUDIT DISC1: a malformed discovery broadcast is dropped, not fatal", AuditDiscoveryRejectsMalformedAnnouncements);
        // 2026-09-24, Ed: "a way of driving remsound entirely without a window like I think you can with reaper."
        RunStep(results, "REMOTE CONTROL: the whole app is driven through the channel, by the names a screen reader reads", RemoteControlDrivesTheWholeApp);
        RunStep(results, "REMOTE CONTROL: a password is never read back or logged", RemoteControlNeverReadsAPasswordBack);
        RunStep(results, "PREFERENCES: a Connectivity tab after General, with who can reach you, in the order Tab meets it", PreferencesConnectivityTab);
        RunStep(results, "REMOTE CONTROL: the channel is this Windows account's alone, and never the network's", RemoteControlChannelIsThisAccountsAlone);
        RunStep(results, "HEADLESS: a window stays off-screen and out of focus until it is handed over", HeadlessWindowsStayOutOfSightUntilHandedOver);
        RunStep(results, "HEADLESS: the tray menu still opens for the person at the keyboard, and no update check at start-up", HeadlessTrayMenuOpensAndNoUpdateCheck);
        // 2026-09-25, Ed: a choice of where the plugin goes, remembered, and updated there.
        RunStep(results, "PLUGIN FOLDER: installed where chosen, remembered, moved, updated and removed there, Windows asked only when needed", PluginFolderIsRememberedMovedUpdatedAndRemoved);
        RunStep(results, "PLUGIN FOLDER: the menu asks where, and Ed's message says where updates go", PluginFolderMenuAsksWhereAndSaysWhereUpdatesGo);
        RunStep(results, "PLUGIN: the context help sounds play in a music program, and RemSound's own are left alone", PluginContextHelpSoundsAndItsOwnHost);
        RunStep(results, "PLUGIN LINK IN THE APP: the speakers honour a plugin's claim, a DAW track reaches the send lane, and off lets both go", PluginLinkIsWiredInTheApp);
        // 2026-09-25 sweep, Ed: "yes all 10" - the network faults, app side.
        RunStep(results, "NAMES: a server or peer not found at start is tried again and kept, and a server that moves is followed", NamesNotFoundAtStartAreTriedAgainAndKept);
        RunStep(results, "ECHO AND FLOODS: an address check answered only for somebody we talk to, and junk control packets stopped early", NoEchoLoopAndNoFloodReachesTheWindow);
        RunStep(results, "UPNP: unticking it holds, even while a renewal is waiting on the router", UnTickingUpnpHoldsEvenMidRenewal);
        RunStep(results, "NETWORK TIDY: discovery's list capped, server lists quiet, the tick list keeps who is there", NetworkTidyHolds);
        // 2026-10-23, a Tailscale session with an offline peer ticked: its ICMP resets stalled the live peers' pongs.
        RunStep(results, "OFFLINE PEER: its ICMP resets never stall the sender's receive loop, and real socket errors still back off", OfflinePeerResetsDoNotStallTheServerPath);
        RunStep(results, "WAITING: the password warning keeps the tick running, the quick switch waits, a silent copy asks nobody", WarningsAndQuestionsWaitProperly);
        RunStep(results, "PASSWORDS: auto-connecting and prompts only on the same password; a peer the profile ticked on another is held quietly, one you tick is warned about", PasswordsDecideConnecting);
        RunStep(results, "KEY CLICKS: the output open only while clicks are on, and opened again after its device goes", KeyClicksOpenOnlyWhileOnAndComeBack);
        RunStep(results, "SPLASH: the audio-driver splash never sticks on screen", TheAsioSplashNeverSticks);
        RunStep(results, "UPDATE NOTE: \"could not be put back fully\" can be answered", TheUpdateNoteCanBeAnswered);
        RunStep(results, "SERVICE UPDATE: no copy over an unsettled app folder, and a failed copy tried again and checked", TheServiceCopiesOnlyWhatItCanCheck);
        RunStep(results, "START AND TRAY: F1 in the uninstall window, the picker in front, the tray menu back after help", StartupWindowsAndTrayHelp);
        RunStep(results, "TIDY-UPS: a \"don't show again\" that cannot be saved is not a failed profile save", TidyDontShowAgainIsNotASaveFailure);
        RunStep(results, "TIDY-UPS: in \"press a key\", Tab moves on and Cancel can be pressed", TidyPressAKeyTabAndCancel);
        RunStep(results, "TIDY-UPS: the password manager names what it could not save", TidyPasswordManagerNamesWhatItCouldNotSave);
        RunStep(results, "TIDY-UPS: a claimed peer's stream ids go with their streams, in all three configurations", TidyClaimedStreamIdsGoWithTheirStreams);
        RunStep(results, "TIDY-UPS: the ASIO output gives the driver silence, never an exception", TidyTheAsioOutputNeverThrowsIntoTheDriver);
        RunStep(results, "TIDY-UPS: the \"someone ticked us\" table stays bounded", TidyTheTickedUsTableStaysBounded);
        RunStep(results, "INSTALL AND UNINSTALL: changes offered for saving first, then the window's normal close", InstallAndUninstallLeaveProperly);
        RunStep(results, "UPDATE LEFTOVERS: a cut-off update said and held, the note cleared once whole, old files removed", UpdateLeftoversArePutRight);
        RunStep(results, "UPDATER END TO END: a signed release found, fetched, verified, staged and swapped in; one byte changed and it is refused", TheUpdaterEndToEnd);
        RunStep(results, "PREFERENCES: closing it keeps the keyboard where it was", PreferencesClosingKeepsYourPlace);
        RunStep(results, "IDENTITY: one person on a server per Windows account, and the service is whoever set it up", OneServerIdentityPerWindowsAccount);
        RunStep(results, "SERVICE FOLDER: repaired only by the account it belongs to; another is told once", TheServiceFolderIsRepairedOnlyByItsAccount);
        RunStep(results, "AWAY DEVICES: a device not here when a profile is saved keeps its tick", ADeviceAwayKeepsItsTickInTheProfile);
        RunStep(results, "ASIO LATE: an interface switched on after RemSound started is tried once more and its ticks come back", AnAsioInterfaceSwitchedOnLateComesBack);
        RunStep(results, "TICKED BEFORE: a device you have ticked is let back in when it connects to listen", ADeviceTickedBeforeIsLetBackIn);
        RunStep(results, "DISCOVERY LOG: a peer appearing, moving and leaving the discovered list is logged once, with where it was heard", DiscoveryIsLogged);
        // The simulator (Ed, 2026-09-26): the real sender and receiver between fake sound cards and a fake network, LISTENED to.
        RunStep(results, "CROSS-PORT KNOWN ANSWERS: the exact bytes of the header, format, heartbeat and sealed payloads, both ways", CrossPortKnownAnswers);
        RunStep(results, "CROSS-PORT KNOWN ANSWERS: the plugin's identity, and a project saved by v6.0 opens as it was saved", PluginIdentityAndSavedStateHold);
        RunStep(results, "CROSS-PORT KNOWN ANSWERS: the plugin link's messages, 24-bit samples and the stored password, byte for byte", PluginLinkSamplesAndPasswordBytesHold);
        RunStep(results, "START-UP: the program's main thread is STA, as Windows' pickers and the clipboard need", StartUpThreadIsSta);
        RunStep(results, "OPUS: the native libopus is the one in use, beside the exe, and the log says so", NativeOpusIsInUse);
        RunStep(results, "START TO TRAY: never on screen or in front on the way, and whole again from the tray", StartToTrayIsQuiet);
        RunStep(results, "CODEC LIST: Opus live latency first and the default, then broadcast quality, then PCM; saved choices open as saved", CodecListOrderAndDefault);
        RunStep(results, "OPEN RECORDINGS FOLDER: Ctrl+Shift+O opens it from anywhere in the main window, as on the Mac", OpenRecordingsFolderShortcut);
        RunStep(results, "SILENT: a --silent or --headless start says nothing, and every word goes through the one switch", SilentStartsSayNothing);
        RunStep(results, "INVISIBLE: a hidden window stays off every screen and is never always-on-top, however it is moved", HiddenWindowsStayOutOfSight);
        RunStep(results, "SIMULATOR ANALYSER: a planted gap, click, pitch shift and noise are each heard", SimulatorAnalyserHearsPlantedFaults);
        RunStep(results, "SIMULATOR REPEATS ITSELF: the same scenario twice gives the same sound, sample for sample", SimulatorRepeatsItself);
        RunStep(results, "SIMULATOR REPLAY: a recorded network plays back packet for packet, and a hand-made minute's stall, loss, overtaking and doubling are each met where they were made", SimulatorReplaysARecordedNetwork);
        RunStep(results, "THE NETWORK RECORDER: the last minute of arrivals kept, and Record > Save the last minute of the network writes it to the logs folder with what a replay needs", TheNetworkRecorderKeepsTheLastMinute);
        RunStep(results, "SIMULATOR CALIBRATION: a recording replayed as it was made hears what its own receiver heard, and every kept recording agrees", SimulatorAgreesWithLiveRecordings);
        RunStep(results, "SIMULATOR BURSTS AND QUEUES: loss in bursts is heard where single losses are repaired, and a queue that builds and drains breaks a buffer below its peak", SimulatorBurstsAndQueues);
        RunStep(results, "SIMULATOR SERVER HOP: people playing to one listener through a server - each a stream of their own, whole; sound only between two who have ticked each other; two legs need a buffer for both", SimulatorServerHop);
        RunStep(results, "SIMULATOR WALL CLOCK: the same sender and receiver on real threads, the machine's clock and a loopback socket - heard whole, where virtual time says, and it sees Windows' timer", SimulatorWallClock);
        RunStep(results, "SIMULATOR MUSIC: a music-like signal beside the tone - each fault placed (a loud passage, a quiet one, a rest, a note's attack) and weighed (how deep, how audible)", SimulatorMusic);
        RunStep(results, "SIMULATOR GUARD: the simulator's main window still does what the app's own once-a-second tick and auto-tune tick do, in the same order", SimulatorFollowsTheMainWindow);
        RunStep(results, "SIMULATOR CAPTURE SIDE: the real capture code from simulated devices - push mode, the mixing engine, two clocks, lumps and a stall - each clean and in tune", SimulatorCaptureSide);
        RunStep(results, "SIMULATOR SAMPLE RATES: inputs from 22.05 to 192 kHz through the mixing engine, and 96 to 192 kHz through push mode, come through whole, clean and in tune", SimulatorSampleRates);
        RunStep(results, "SIMULATOR PUSH MODE RATES: a single input at 16, 22.05, 32, 44.1 or 88.2 kHz comes through push mode whole and in tune", SimulatorPushModeRates);
        RunStep(results, "SIMULATOR DRIFT AFTER A STALL: a sending card that stops for 150 ms near a drift window's end must not leave two cards at the same rate read as 2,500 ppm apart", SimulatorDriftAfterAStall);
        RunStep(results, "UNDERRUN NOISE BURST: each channel's gap-filling hiss at its own level - a silent channel stays silent, in ASIO only, WASAPI only and both", UnderrunNoiseBurstKeepsEachChannelsLevel);
        RunStep(results, "INPUT STOPS AND COMES BACK: after the sender's sound stops for 200 ms the receiver refills to its buffer before playing on, in WASAPI only, ASIO only and both; momentary empties play on as before", InputStopsAndComesBack);
        RunStep(results, "PCM IN EQUAL PIECES: a block too big for one packet goes out in equal pieces, so a lost one is made up at its own length - in tune with no dropout, WASAPI only, ASIO only and both", PcmBlocksGoOutInEqualPieces);
        RunStep(results, "SIMULATOR ASIO: two desktops on a wired network, every way of sending clean and in tune", SimulatorAsioLinkIsClean);
        RunStep(results, "SIMULATOR THREE CONFIGURATIONS: WASAPI only, ASIO only and both each play clean", SimulatorThreeConfigurationsPlayClean);
        RunStep(results, "SIMULATOR SERVICE STREAM: the service's untagged WASAPI stream plays clean into an ASIO, a both and a WASAPI listener, on a wired network and home wifi", SimulatorServiceStream);
        RunStep(results, "SIMULATOR TOO SMALL: a buffer below the network's need breaks up and is heard to", SimulatorHearsATooSmallBuffer);
        RunStep(results, "SIMULATOR LOSS: lost packets are repaired or concealed and the tone survives", SimulatorRepairsLostPackets);
        RunStep(results, "SIMULATOR DRIFT: two sound cards 200 ppm apart - clean, in tune, delay holding", SimulatorHoldsTwoDriftingCards);
        RunStep(results, "SIMULATOR EVERYDAY: WASAPI only, plain PCM and 10 ms Opus, over home wifi and the internet", SimulatorEverydaySetupHolds);
        RunStep(results, "RING BUFFER SKIP: a held note skipped without a jump or a dip, unrelated sounds blended equal-power, a plain drop when too little", RingBufferSkipsWithoutAClick);
        RunStep(results, "SIMULATOR SNAP AND DRAIN: from 500 and 200 ms one skip per stream then the descent pace, down within 50 s; from 100 drained; by hand at once", SimulatorSnapsDownAndDrains);
        RunStep(results, "SIMULATOR DESCENT: the auto-tune lowers the buffer, and it drains at the descent pace - no click, 0.4 % at most, down in 25 s", SimulatorDescentKeepsTheHousePace);
        RunStep(results, "SIMULATOR PER-STREAM: each stream's own buffer brings a smooth stream's delay down, clean", SimulatorPerStreamSwitchCutsTheDelay);
        RunStep(results, "SIMULATOR LATE PACKETS: overtaken and doubled packets are dropped - no click, no creeping delay", SimulatorLatePacketsAreDropped);
        RunStep(results, "RECEIVE RESTART: a sender that starts counting again on the same stream keeps playing", ASenderThatStartsCountingAgainKeepsPlaying);
        RunStep(results, "SIMULATOR REORDER WAIT: overtaken packets slot back in, and a thin buffer is never made worse", SimulatorReorderWaitSlotsPacketsBackIn);
        RunStep(results, "SIMULATOR DROPOUT TUNER: finds the edge on a lumpy laptop, climbs fast on a stalling machine", SimulatorDropoutTunerFindsTheEdge);
        // 2026-09-28, the review of every test: the everyday auto-tune in the loop, both outputs listened to, the readout
        // against the true delay, the step probe, a night and a stall, and the WASAPI output stage.
        RunStep(results, "SIMULATOR AUTO-TUNE FROM 500: the tuner everyone uses settles within 12 ticks, at or above the need, and comes down at the descent pace", SimulatorAutoTuneComesDownFrom500);
        RunStep(results, "SIMULATOR AUTO-TUNE FROM 5 ON HOME WIFI: reaches the need within two ticks, the break-ups stop, and it never climbs after", () => SimulatorAutoTuneClimbsFrom5(Simulator.SimNetwork.Wifi));
        RunStep(results, "SIMULATOR AUTO-TUNE FROM 5 ON THE ROUGH INTERNET: reaches the need within two ticks, the break-ups stop, and it never climbs after", () => SimulatorAutoTuneClimbsFrom5(Simulator.SimNetwork.Rough));
        RunStep(results, "SIMULATOR BOTH OUTPUTS: each output listened to at its own buffer, and a stalled WASAPI card leaves the ASIO one clean", SimulatorBothOutputsAreEachListenedTo);
        RunStep(results, "SIMULATOR LATENCY READOUT: the Total latency box against the true delay, every configuration and way of sending", SimulatorLatencyReadoutMatchesTheTrueDelay);
        RunStep(results, "SIMULATOR STEP PROBE: the post-decode probe is fed and flags a click planted at the sender", SimulatorStepProbeFlagsAPlantedClick);
        RunStep(results, "SIMULATOR OVERNIGHT: WASAPI only for an hour over the laptop's lumps and home wifi, with and without the output stage - no creep, gaps rare", SimulatorHoldsOvernight);
        RunStep(results, "SIMULATOR STALL RECOVERY: after a 4 s card stall or a 1.5 s network stall the delay comes back and the pitch holds on the way", SimulatorRecoversFromAStall);
        RunStep(results, "SIMULATOR WASAPI OUTPUT STAGE: the stage before a WASAPI card never breaks up, whatever the card's pulls do against the producer's feeds, and reads its clock true - WASAPI only and both", SimulatorWasapiOutputStageHoldsItsCushion);
        RunStep(results, "SIMULATOR LANES APART: with both kinds of output a slider moved on one lane leaves the other's output sample for sample, and every copy of a stream reads its own clock", SimulatorLanesStayApart);
        RunStep(results, "SIMULATOR OUTPUT HICCUP: an output that stops for a moment is not taken for a slow clock - ASIO hiccups of 20 to 450 ms and WASAPI card stalls of 50 to 200 ms, clean at once", SimulatorOutputHiccupIsNotAClock);
        // 2026-09-28, Ed: "this is supposed to be a very light weight program that runs for days sometimes weeks at a time with very
        // little load on the computer" - the performance, soak and stress suite (SelfTest.Performance.cs).
        RunStep(results, "PERFORMANCE CPU: what a second of sound costs, every configuration and way of sending, one to eight peers - within budget and this machine's baseline", PerformanceCpu);
        RunStep(results, "PERFORMANCE ALLOCATIONS: nothing allocated per audio packet or output read once a stream runs, every configuration and way of sending", PerformanceAllocations);
        RunStep(results, "PERFORMANCE SOAK: a simulated day in all three configurations - heap, handles, threads and every table hold, and the counters wrap cleanly", PerformanceSoak);
        RunStep(results, "PERFORMANCE STRESS MANY SENDERS: sixteen peers at once, then everything back where it was", PerformanceStressManySenders);
        RunStep(results, "PERFORMANCE STRESS CHURN: a thousand joins and leaves in each configuration, every session pruned, everything back where it was", PerformanceStressChurn);
        RunStep(results, "PERFORMANCE STRESS NETWORK FLAPS: drops, a stall and a rough spell, and the call back clean", PerformanceStressNetworkFlaps);
        RunStep(results, "PERFORMANCE STRESS FLOODS: doubled, overtaken, junk and wrong-password packets and a burst of format packets, and the call unharmed", PerformanceStressFloods);
        RunStep(results, "PERFORMANCE STRESS CARD STALLS: an output hiccup, an output stop, a late driver and a stopped capture, and the call back clean", PerformanceStressCardStalls);
        RunStep(results, "PUSH TO TALK KEYS: tap, hold, double tap and both, press by press", PushToTalkKeyLogic);
        RunStep(results, "PUSH TO TALK OFF: a profile with it off sends exactly what it always did, sample for sample", PushToTalkOffChangesNothing);
        RunStep(results, "PUSH TO TALK THE AIRLOCK: nothing before the key, the sound the ordinary delay after it, a 5 ms fade, and stopping as quickly", PushToTalkKeyOpensAndClosesAtOnce);
        RunStep(results, "PUSH TO TALK KEY BEHAVIOURS: a tap, a double tap and both, each heard exactly when it should be", PushToTalkKeyBehavioursReachTheWire);
        RunStep(results, "PUSH TO TALK PATH: only the chosen path is held, the other goes out as normal", PushToTalkHoldsOnlyItsPath);
        RunStep(results, "PUSH TO TALK DOUBLE TAP SPEED: slow, medium and fast, to the millisecond press by press and on the wire in every setup", PushToTalkDoubleTapSpeeds);
        RunStep(results, "PUSH TO TALK DOUBLE TAP PREVIEW: moving along the speed list taps a key twice exactly that far apart, and nothing else sounds it", PushToTalkDoubleTapPreview);
        RunStep(results, "PUSH TO TALK SOUND LEVEL: under the level never goes out, at it opens at once, shut half a second after, the slider honoured", PushToTalkOpensOnItsLevel);
        RunStep(results, "PUSH TO TALK RECORDING: silence while not talking, everything with the bypass", PushToTalkRecordsAsHeard);
        RunStep(results, "PUSH TO TALK DAW PLUGIN: the track waits for talking, and goes regardless with the bypass", PushToTalkHoldsTheDawTrack);
        RunStep(results, "PUSH TO TALK WINDOW: opened from its button, changed control by control, OK keeps it in the profile, Cancel changes nothing", PushToTalkWindowSavesToTheProfile);
        RunStep(results, "PUSH TO TALK KEY IN THE WINDOW: the key opens and shuts the gate, cues in key mode only, logged, in the status, and by the control channel", PushToTalkKeyThroughTheWindow);
        RunStep(results, "PUSH TO TALK KEY HOOK: Scroll Lock taken and nothing else, left alone while choosing a key, never hooked in a headless copy", PushToTalkKeyHookTakesOnlyItsKey);
        RunStep(results, "PUSH TO TALK PROFILE: off in a new profile, kept with it, v6.0 profiles load with it off, the key kept on this computer", PushToTalkInTheProfile);
        RunStep(results, "PUSH TO TALK SERVICE: not part of the send-only service", PushToTalkIsNotInTheService);
        // 2026-09-28, Ed: "the main thing is making the design rock solid so it all lines up" - the metronome (SelfTest.Metronome.cs).
        RunStep(results, "METRONOME TIMELINE: start 400 ms ahead, a change at the next bar line with the count carried on, a late joiner on the master's beat, 6/8 and 7/8 accents", MetronomeTimelineRules);
        RunStep(results, "METRONOME CLOCK ESTIMATE: 1234.567 ms apart and 50 ppm, jittery and lopsided - within half the asymmetry plus 0.2 ms, the rate within 5 ppm, a late burst ignored", MetronomeClockEstimate);
        RunStep(results, "METRONOME MESSAGES: type 12 sealed with the password, every kind opened exactly, replays and strangers refused", MetronomeMessagesSealed);
        RunStep(results, "METRONOME CLICK PLACEMENT: each onset on its exact sample from the output's ear time - ASIO, WASAPI and both", MetronomeClickPlacement);
        RunStep(results, "METRONOME SOUNDS: five shipped pairs starting on their first sample, and a person's own offered beside them", MetronomeSoundsLoad);
        RunStep(results, "SIMULATOR METRONOME: two machines, clocks and cards drifting, a jittery path 2 ms slower one way - every heard click within half the asymmetry plus 0.5 ms, WASAPI, ASIO and both; nothing ever sent", SimulatorMetronomeLinesUp);
        RunStep(results, "METRONOME SOLO: nothing connected and receiving off - the outputs open for the metronome alone, what arrives stays unplayed, and they close when it stops", MetronomeSoloHoldsTheOutputs);
        RunStep(results, "METRONOME OUTPUTS: through the real WASAPI stage and ASIO output, each click on its exact sample by that output's own delay - WASAPI, ASIO and both", MetronomeThroughTheRealOutputs);
        RunStep(results, "METRONOME NEVER SENT: an output this profile sends a loopback of never plays the click, the others do, and the window and the log say so", MetronomeNeverOnALoopbackSentOutput);
        RunStep(results, "METRONOME WINDOW: opened from the menu, changed control by control, OK keeps it in the profile and the log, Cancel changes nothing, the sound list previews", MetronomeWindowSavesToTheProfile);
        RunStep(results, "METRONOME LISTEN: the settings window's own Listen and Stop, every change heard at once, Cancel puts it all back", MetronomeListenInTheWindow);
        RunStep(results, "METRONOME MENU: Start and Stop from the menu, the hotkey and the control channel, logged with the configuration and in the status", MetronomeMenuHotkeyAndControl);
        RunStep(results, "METRONOME PROFILE: the defaults in a new profile, kept with it, v6.0 profiles load the defaults, the key kept on this computer", MetronomeInTheProfile);
        RunStep(results, "METRONOME TEMPO KEYS: up and down a beat a minute from anywhere, kept in the profile, held at 30 and 300, a follower's left alone", MetronomeTempoKeys);
        RunStep(results, "METRONOME VOLUME KEYS: 5 points a press from anywhere into the profile, the unmute-myself key, and the settings window's own list of the metronome's keys", MetronomeVolumeKeysAndShortcuts);
        RunStep(results, "METRONOME HANDOVER: leading, told who follows and who said no; asked when another would take over - no is sent, yes hands over", MetronomeHandoverBothWays);
        RunStep(results, "METRONOME THROUGH THE SERVER: the real relay and two windows - followed, the server's metronome claimed and started, each playing its own measured grid, the lead handed over", MetronomeThroughTheServer);
        RunStep(results, "METRONOME SERVER RULES: claim and setting at once and each second, each machine its own grid, silent until timed, the follower's timeout, giving way", MetronomeServerRules);
        RunStep(results, "METRONOME CAPTURE TIMES: each packet's time for the server - its own lane's input delay, its place in the block, its sequence, the instrument's lane first", MetronomeCaptureTimesForTheServer);
        RunStep(results, "METRONOME WITHOUT A SERVER: it clicks for you alone and says so until hidden; being the master needs a server", MetronomeWithoutAServer);
        RunStep(results, "METRONOME ASIO WARNING: starting it, becoming the master and opening its settings each warn first until hidden; stopping and handing back never", MetronomeAsioWarning);
        RunStep(results, "JAMULUS-STYLE THROUGH THE SERVER: the real relay - sent through it while everyone there can decode it, the ordinary stream for all when someone cannot", JamulusStyleThroughTheServer);
        RunStep(results, "HEAR MYSELF ON THE WIRE: unmuted, the hello names us and our own sound is let back in; leaving the server mutes us", HearMyselfOnTheWire);
        RunStep(results, "HEAR MYSELF THROUGH THE SERVER: the real relay sends our own sound back while unmuted, each lane on its own, and it is timed", HearMyselfThroughTheServer);
        RunStep(results, "HEAR MYSELF BUTTON: Unmute myself to test round trip, its loopback warning, and why it stays muted", HearMyselfButton);
        RunStep(results, "SERVER STATUS SIMULATED: your round trip, the server's size and how steadily your sound reaches it, over networks from the simulator", ServerStatusSimulated);
        RunStep(results, "SERVER STATUS THROUGH THE SERVER: the real relay sends each member its status and its pings back, its own sound counted", ServerStatusThroughTheServer);
        RunStep(results, "SERVER STATUS IN THE SERVER WINDOW: the lines in Ed's order, only on a server, held still while read; and the tray", ServerStatusInTheServerWindow);
        RunStep(results, "SERVER SOUNDS: one as you connect to a server, the other as you disconnect; not for groups; silent when switched off", ServerSoundsPlay);
        RunStep(results, "SERVER CHECK: before connecting, the real relay says its version within a second under a throwaway name; an older server and nothing there are told apart", ServerCheckBeforeConnecting);
        RunStep(results, "OUT-OF-DATE SERVERS: no version or an older one than GitHub's newest is warned about in Ed's words, every time, Connect anyway, Visit GitHub or Cancel", OutOfDateServers);
        RunStep(results, "JITTER BUFFER BOX: after Enter the whole number is selected, so the next one typed replaces it - WASAPI and ASIO boxes", JitterBoxSelectsAfterEnter);
        RunStep(results, "STREAMS LINE: the underruns this second are never below nought when a stream ends", UnderrunsNeverNegative);
        RunStep(results, "SAVE AS IN RECENT PROFILES: a profile made with Save as heads Recent profiles, there when RemSound next starts", SaveAsGoesInRecentProfiles);
        RunStep(results, "SERVERS ARE NEVER PEERS: a server met once is never ticked, accepted, remembered or reconnected as a person", ServersAreNeverPeers);
        RunStep(results, "METRONOME SERVICE: not part of the send-only service", MetronomeIsNotInTheService);
        RunStep(results, "METRONOME IN THE DAW: offered only with In the DAW and last, 0.0.0.1 refused as a peer, a track's clicks within one DAW block of the beat, RemSound's outputs silent of them", MetronomeInTheDaw);
        RunStep(results, "METRONOME RECORDING: ticked, the click on the exact sample it was heard - single file shaped or raw, a track of its own when split; off, none - WASAPI, ASIO and both", MetronomeInTheRecording);
        RunStep(results, "METRONOME PROTOCOL: offers every 2 s for 10 s, the timeline thrice then every second, clock readings at 250 ms then 1 s, beats within half the asymmetry plus 0.2 ms, mute, Leave, Release and a 5 s silence", MetronomeProtocolRules);
        RunStep(results, "METRONOME MASTER: two windows over loopback, one clock 1234.567 ms off and 50 ppm fast - offered, accepted, started, muted and stopped together, the clicks within 1 ms", MetronomeMasterOverLoopback);
        RunStep(results, "METRONOME ASKED: a master asked about by name, No sent and not asked again, Yes followed, a silent master left after 5 s, an old peer offered and sent nothing else", MetronomeAskedDeclinedAndOldPeers);
        RunStep(results, "METRONOME AT THE DOOR: type 12 handed up whole, runts and oversize dropped, only the window's own password opened, a replay refused", MetronomeReachesTheWindow);
        RunStep(results, "STREAM BUFFERS: on from the start, and a stream's own need by the auto-tune's formula", StreamBuffersStartOnAndSizeByFormula);
        RunStep(results, "STREAM BUFFERS PER STREAM: each sized from its own arrivals from the start, down 1 ms a second, leaner with the lowest-delay tune", PerStreamBuffersFollowTheirOwnArrivals);
        RunStep(results, "ASIO BUFFER SIZE: the size asked for is fitted to what the driver allows", AsioBufferSizeIsFittedToTheDriver);
        RunStep(results, "ASIO BUFFER SIZE PER PROFILE: beside the ASIO driver, saved with the profile, asked of the driver at its open, nothing for the driver's own", TheAsioBufferSizeIsAProfileSetting);
        RunStep(results, "JAMULUS-STYLE OPUS: 64 and 128-sample frames encode, decode and conceal", JamulusStyleOpusRoundTrips);
        RunStep(results, "JAMULUS-STYLE SENDING: PCM as picked is a packet per callback, and the 64-sample stream goes in place of Opus only to whoever plays through ASIO", TheAsioLaneSendsEachStreamToTheRightPeople);
        RunStep(results, "SERVER PATH: audio through a server is received at real-time priority from the first packet, gaps timed", TheServerPathIsAlwaysBoosted);
        RunStep(results, "SERVER WINDOW: remembered servers first, closes without a word on connecting, stays open when a server is not found; the server's list only while on one", ServerWindowAndList);
        RunStep(results, "SERVER WINDOW ENTER: Enter on a remembered server connects to it, or moves you there from another; on the one you are on it stays", EnterOnARememberedServerConnects);
        RunStep(results, "FAST TIMER: while streaming, a hidden RemSound's 10 ms tick keeps time (measured), and lets go when streaming stops", TheFastTimerHoldsWhileStreaming);
        RunStep(results, "CAPTURE DELAY PER LANE: each lane's format says its own capture, and the far end's readout counts the right one per output", EachLaneAnnouncesItsOwnCaptureDelay);
        RunStep(results, "JAMULUS-STYLE HEARTBEAT: a copy that only listens through ASIO still asks for the frames", TheHeartbeatCarriesTheJamulusFlag);
        RunStep(results, "LOWEST-DELAY TUNER: halving from far above until its first gap, then down 1 ms after 5 quiet seconds, up 2 (then doubling) when gaps come", TheDropoutTunerKeepsItsRules);
        RunStep(results, "LOWEST-DELAY AUTO-TUNE: one tick box beside the interval, kept with the profile; every lane with audio tuned by its gaps, the usual tune aside, in all three configurations", LowestDelayTuneOnEveryLane);
        RunStep(results, "PEER LATENCY: each connected peer's total latency beside its ping in the status, from its own stream, in all three configurations", PeerLatencyInTheStatus);
        RunStep(results, "JAMULUS-STYLE AUTOMATIC: no Latency lab in Preferences; asked for while receiving through ASIO, in all three configurations, and logged", JamulusStyleIsAutomatic);
        RunStep(results, "LATENCY LAB RETIRED SWITCHES: an old config naming them still opens, and nothing reads them", LatencyLabRetiredSwitchesStillLoad);
        // 2026-09-25 sweep, Ed: "yes all 7" - the audio and plugin faults.
        RunStep(results, "PLUGIN RECEIVE: every frame asked for is played, in order, at 44.1 kHz and with the block size changing", ThePluginPlaysEveryFrameItAskedFor);
        RunStep(results, "PEER EQ: a person's streams each have their own, so two streams are not distorted", APeersEqIsNotSharedBetweenTheirStreams);
        RunStep(results, "RECEIVE OFF: the ticked outputs stay closed until receiving is switched on", OutputsStayClosedWithReceiveOff);
        RunStep(results, "MUTE RECEIVED AUDIO: silence on every output, WASAPI, ASIO and both, the buffers still read and a plugin's peer still served; the box, its hotkey and a peer's remote toggle", MuteReceivedAudio);
        RunStep(results, "SLIDER KEYS: Up and Page Up mean more on the master volume, a person's volume, the EQ bands and push to talk's level, the master volume heard, kept and logged at once; pan as it was", SlidersUpMeansMore);
        RunStep(results, "SLIDER ENTER: Enter puts every slider back where it starts, as a move by hand - the master volume heard, kept and logged, a person's volume heard, pan, every EQ band, the metronome's volume and push to talk's level, their windows staying open while Enter elsewhere is still OK", EnterPutsEverySliderBack);
        RunStep(results, "RECORDING: every block moves a recording on, silent or not", ARecordingMovesOnWhileNoPeerPlays);
        RunStep(results, "PLUGIN RECEIVE: a DAW track keeps its peer when the WASAPI output stops being read", APluginTrackPlaysWhenTheWasapiOutputStops);
        RunStep(results, "PLUGIN STATUS: says plainly when Receive audio is off in RemSound", APluginSaysWhenReceiveIsOffInRemSound);
        RunStep(results, "ASIO: an input or output that failed to open is tried again", AFailedAsioOpenIsTriedAgain);
        // 2026-09-25 sweep, Ed: "fix them all please" - five small ones.
        RunStep(results, "SWEEP FIXES: Save as from a locked profile writes an editable copy", SaveAsFromALockedProfileIsEditable);
        RunStep(results, "SWEEP FIXES: choosing a sound with Browse switches it on", BrowseSwitchesASoundOn);
        RunStep(results, "SWEEP FIXES: speech finds a screen reader that starts after RemSound", SpeechFindsTheScreenReaderLater);
        RunStep(results, "SCREEN READER: Prism on Windows 10 and later, Tolk before; finds a screen reader that starts later or comes back", PrismFindsTheScreenReader);
        RunStep(results, "SWEEP FIXES: the Server window closes quietly on a connect, and says Connecting and a name it cannot find, once", TheServerWindowSaysWhatHappens);
        RunStep(results, "SWEEP FIXES: the start-up repair's answer opens in front of everything", TheRepairAnswerIsInFront);
        // 2026-09-25 sweep, Ed: "yes fix those 2" - a profile saved over, and one lost track of by renaming.
        RunStep(results, "PROFILES: one that can't be read is never saved over, and a renamed one is still found", AProfileIsNeverSavedOverOrLostByRenaming);
        // 2026-09-25, the live phone test: Ed's phone was accepted and his wife's phone got the stream.
        RunStep(results, "PEERS: two devices with one name are never mixed up - an accepted phone stays itself", TwoDevicesWithOneNameAreNeverMixedUp);
        // 2026-09-25, the live phone test, Ed: "a connection should be auto accepted regardless!"
        RunStep(results, "ACCEPT: anyone with the password is asked about or accepted, whatever they send - and nobody without it", AnyoneWithThePasswordIsOfferedOrAccepted);
        // 2026-09-25 sweep, Ed: "yes fix that". A sending DAW track started the microphone with "Send my audio" off.
        RunStep(results, "SEND: a DAW track sending never puts your own inputs on the wire with \"Send my audio\" off", SendOffKeepsYourOwnInputsOffWhileAPluginSends);
        // 2026-09-24, Ed: "will the update work for them properly? particularly considering the lockscreen service."
        RunStep(results, "UPGRADE FROM 5.9: a service watching a folder no update reaches follows the installed copy", UpgradeServiceFollowsTheInstalledCopy);
        RunStep(results, "UPGRADE FROM 5.9: the service's update waits for the app's to finish landing, and proves its copy", UpgradeServiceUpdateWaitsAndChecksItsCopy);
        RunStep(results, "SECURITY: nobody but SYSTEM and Administrators can move the service's folder - the folder above it is locked down too", ServiceParentFolderIsLockedDown);
        // 2026-09-24, Ed: scripts beside the exe for the plugin and the service, "the same way as if they had done it
        // from the application".
        RunStep(results, "SCRIPTS: every script calls a command RemSound answers, and does what its menu item does", ScriptsDoWhatTheirMenuItemsDo);
        // 2026-09-24, Ed's phone waiting on the server and his PC never pairing with it.
        RunStep(results, "A PC alone on a server still pings it, so a phone waiting there can be paired", APcAloneOnAServerStillPingsIt);
        // 2026-09-24, the first scripted plugin test in Reaper.
        RunStep(results, "PLUGIN: a change made in the host's parameter list is acted on, and switches say on and off", PluginActsOnTheHostsParameterChanges);
        // LAST, so every step before it has had its chance to write the real pointer, or reach the real RemSound.
        RunStep(results, "GATE GUARD: no plugin in the run talked to the RemSound you have open", NoPluginInTheRunReachedTheRealApp);
        RunStep(results, "GATE GUARD: nothing in the run announced this computer on the network", NothingInTheRunAnnouncedItself);
        RunStep(results, "GATE GUARD: no packet the run sent left this computer", NoPacketLeftThisComputer);
        RunStep(results, "GATE GUARD: no step leaves threads holding Windows' audio priority", NoStepLeftAudioThreadsBoosted);
        RunStep(results, "GATE GUARD: nothing in the run reached the screen reader - not a word, not an event", NothingInTheRunReachedTheScreenReader);
        RunStep(results, "GATE GUARD: the run never touches the real plugin pointer every DAW reads", TheGateLeavesTheRealPluginPointerAlone);
        RunStep(results, "SCRIPTS: the old scripts folder is tidied away, and nobody else's files go with it", OldScriptsFolderIsTidiedAway);
        // The very last: it needs every step's name, and every step has been asked about by now.
        RunStep(results, "PACKS: git's answer is read whole while it floods its warnings", PackGitAnswerUnderWarnings);
        RunStep(results, "GATE GUARD: every step says which pack it belongs in, and changed files map onto areas", EveryStepIsInAPack);

        var failed = results.Count(r => r.Status == "FAIL");
        var skipped = results.Count(r => r.Status == "SKIP");
        var passed = results.Count(r => r.Status == "PASS");
        if (onlyStepsContaining is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"RESULT: PARTIAL - only steps containing \"{onlyStepsContaining}\": {passed} passed, {failed} failed, {skipped} skipped of {results.Count}. Not a gate run.");
            return 3;
        }

        Console.WriteLine();
        if (featurePack)
        {
            // Never mistaken for the release gate: it says what it is, why it chose what it ran, and what it left.
            Console.WriteLine($"FEATURE PACK: the core steps, the areas {(packAreas.Count == 0 ? "(none changed)" : string.Join(", ", packAreas.OrderBy(a => a)))}, "
                + $"{packChangedTestFiles.Count} changed test file(s) and the steps new since the last release ({packWhy}).");
            Console.WriteLine($"LEFT FOR THE FULL RUN ({leftForFullRun.Count} steps): run --selftest without --pack feature before a release.");
            if (skipped > 0)
                Console.WriteLine($"SKIPPED STEPS ({skipped}): {string.Join(", ", results.Where(r => r.Status == "SKIP").Select(r => r.Name))}");
            if (failed == 0)
            {
                Console.WriteLine($"RESULT: FEATURE PACK PASS - {passed} passed{(skipped > 0 ? $", {skipped} skipped" : "")} of {results.Count}; "
                    + $"{leftForFullRun.Count} left for the full run. Not a release gate.");
                return 0;
            }
            Console.WriteLine($"RESULT: FEATURE PACK FAIL - {failed} failed, {passed} passed{(skipped > 0 ? $", {skipped} skipped" : "")} of {results.Count}.");
            Console.WriteLine($"        Failed: {string.Join(", ", results.Where(r => r.Status == "FAIL").Select(r => r.Name))}");
            return 1;
        }
        // Skips must be LOUD: a skipped step is coverage that did not run, and a gate that quietly
        // passes with steps skipped reads as "everything was checked" when it wasn't. Name them so
        // run-tests.ps1 (and a human reading the log) can see exactly what went unexercised.
        if (skipped > 0)
            Console.WriteLine($"SKIPPED STEPS ({skipped}): {string.Join(", ", results.Where(r => r.Status == "SKIP").Select(r => r.Name))}");
        if (failed == 0)
        {
            Console.WriteLine($"RESULT: PASS - {passed} passed{(skipped > 0 ? $", {skipped} skipped" : "")} of {results.Count}.");
            return 0;
        }
        var names = string.Join(", ", results.Where(r => r.Status == "FAIL").Select(r => r.Name));
        Console.WriteLine($"RESULT: FAIL - {failed} failed, {passed} passed{(skipped > 0 ? $", {skipped} skipped" : "")} of {results.Count}.");
        Console.WriteLine($"        Failed: {names}");
        return 1;
        }
        finally
        {
            Windowless.QuietForRun = false;
            WinEventNotifier.Quiet = restoreEvents;
            ScreenReader.Suppressed = restoreSpeech;
            CuePlayer.GloballyMuted = restoreCues;
            CuePlayer.NoDeviceForTest = false;
            Windowless.SilentLaunch = restoreSilentLaunch;
            PerformanceMode.NoEffectForTest = false;
            RemSound.Plugin.RemSoundPlugin.BridgePortForTest = 0;
            ServiceStore.TestDirectoryOverride = serviceStoreBefore;
            PeerDiscoveryService.NoNetworkForTest = false;
            RouterPortMapper.NoNetworkForTest = false;
            HelpLauncher.BrowserForTest = null;
            try { if (Directory.Exists(runServiceStore)) Directory.Delete(runServiceStore, recursive: true); } catch { /* throwaway */ }
        }
    }

    private static string? onlyStepsContaining;

    private static void RunStep(List<Result> results, string name, Func<string?> body)
    {
        var inPack = InPack(name);
        if (onlyStepsContaining is not null && !name.Contains(onlyStepsContaining, StringComparison.OrdinalIgnoreCase)) return;
        if (onlyStepsContaining is null && !inPack) return;
        // Every step starts with nobody asking for Jamulus-style frames, this copy included - how a fresh RemSound starts -
        // whatever the step before did (a window's tick says whether this copy plays through ASIO). A step that tests the
        // frames asks for them itself.
        JamulusStyle.Reset();
        CustomOpusPeers.Clear();
        var sw = Stopwatch.StartNew();
        var r = new Result { Name = name };
        // GUARD B: a step that asserts nothing cannot pass. Snapshot the assertion counter, and if a
        // step runs to completion having executed no Check/Require at all, fail it. Such a step is
        // reporting safety it never established, which is the exact disease this gate exists to
        // cure. A SKIP is exempt — it declares up front that it did not run. 2026-08-24.
        var assertionsBefore = assertionsRun;
        var boostedBefore = WindowsAudioThreadBoost.LiveRegistrations;
        var stuck = new StuckDialogWatch();
        try
        {
            r.Message = body() ?? "";
            var ran = assertionsRun - assertionsBefore;
            if (ran == 0)
            {
                r.Status = "FAIL";
                r.Message = "this step completed without executing a single assertion — it proves nothing. "
                          + "Give it a Check/Require, or delete it.";
            }
            else
            {
                r.Status = "PASS";
                if (r.Message.Length > 0) r.Message += $" [{ran} assertions]";
                else r.Message = $"{ran} assertions";
            }
        }
        catch (StepSkipped sk) { r.Status = "SKIP"; r.Message = sk.Message; }
        catch (CheckFailed cf) { r.Status = "FAIL"; r.Message = cf.Message; }
        catch (Exception ex)
        {
            r.Status = "FAIL";
            // Name the SITE, not just the type: "NullReferenceException" on its own has sent me
            // hunting more than once (2026-08-15).
            var frame = (ex.StackTrace ?? "").Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            r.Message = $"{ex.GetType().Name}: {ex.Message}{(frame.Length > 0 ? $" [{frame}]" : "")}";
        }
        finally { stuck.Dispose(); }
        if (stuck.Closed is { } dialog)
        {
            r.Status = "FAIL";
            r.Message = $"a dialog nobody could answer stayed open {StuckDialogLimit.TotalSeconds:0} s and the gate closed it: {dialog} - "
                      + $"on the hidden desktop it would have hung the run. What the step said after: {r.Message}";
        }
        sw.Stop();
        NoteBoostsLeftBy(name, boostedBefore);
        r.Ms = sw.ElapsedMilliseconds;
        results.Add(r);
        Console.WriteLine($"  [{r.Status}] {name}  ({r.Ms} ms){(r.Message.Length > 0 ? "  - " + r.Message : "")}");
    }

    // ---------------- steps ----------------

    /// <summary>Capture the default output as loopback → encode → send to 127.0.0.1 → receive →
    /// decode, for a few seconds, with the receiver rendering to nothing (no sound). PASS when
    /// packets flow both ways. SKIP on a machine with no usable output device (e.g. a headless CI
    /// box) so the suite stays green where there's simply nothing to capture.</summary>
    private static string? AudioRoundTrip(bool opus, int seconds)
    {
        var r = AudioLoopback.Run(opus, seconds);
        if (!r.Ran) return Skip(r.SkipReason ?? "audio loopback unavailable");
        Check(r.PacketsSent > 0 && r.PacketsReceived > 0, $"no packets crossed the loopback (sent={r.PacketsSent}, received={r.PacketsReceived})");
        Check(r.AudioDecoded, $"packets crossed (sent={r.PacketsSent}, received={r.PacketsReceived}) but the receiver decoded no audio - format packets alone, which is all a sender with no password sends");
        // And the codec it says: Opus squeezes a packet to a few dozen bytes, raw PCM is well over a thousand.
        var perPacket = r.BytesReceived / Math.Max(1, r.PacketsReceived);
        Check(opus ? perPacket < 400 : perPacket > 500,
            $"the {r.Codec} run must carry {r.Codec} - {perPacket} bytes a packet is {(perPacket < 400 ? "Opus-sized" : "PCM-sized")}");
        // And it keeps coming: 48,000 frames a second, give or take a tenth, once it has started.
        Check(r.DecodedFramesPerSecond is > 43_200 and < 52_800,
            $"once started, the {r.Codec} audio must keep being decoded at 48,000 frames a second, within a tenth (it was {r.DecodedFramesPerSecond:0})");
        return $"sent={r.PacketsSent}, received={r.PacketsReceived} ({r.BytesReceived / Math.Max(1, r.PacketsReceived)} bytes each), "
             + $"decoded at {r.DecodedFramesPerSecond:0} frames a second";
    }

    /// <summary>Audio encryption: the right password decrypts to the original, the wrong one fails
    /// (silence, never garbage), fingerprints match/differ correctly, and the on-disk password
    /// scramble round-trips without leaving the password in plain text.</summary>
    private static string? Encryption()
    {
        var message = Encoding.UTF8.GetBytes("RemSound self-test payload 0123456789 the quick brown fox");
        var keyA = RemSoundCrypto.DeriveKey("correct horse battery staple");
        var keyB = RemSoundCrypto.DeriveKey("a different password entirely");

        var cipher = RemSoundCrypto.Encrypt(keyA, message);
        Check(RemSoundCrypto.TryDecrypt(keyA, cipher, out var plain) && plain.AsSpan().SequenceEqual(message),
            "the right password must decrypt to the original bytes");
        Check(!RemSoundCrypto.TryDecrypt(keyB, cipher, out _),
            "the wrong password must fail to decrypt (silence, not garbage)");

        Check(RemSoundCrypto.FingerprintsEqual(RemSoundCrypto.Fingerprint("shared"), RemSoundCrypto.Fingerprint("shared")),
            "the same password must produce the same fingerprint");
        Check(!RemSoundCrypto.FingerprintsEqual(RemSoundCrypto.Fingerprint("shared"), RemSoundCrypto.Fingerprint("other")),
            "different passwords must produce different fingerprints");

        const string pw = "p@ss w0rd!";
        Check(RemSoundCrypto.Obfuscate(pw) != pw, "a stored password must not be plain text");
        Check(RemSoundCrypto.Deobfuscate(RemSoundCrypto.Obfuscate(pw)) == pw, "the stored-password scramble must round-trip");
        return "AES-256-GCM, PBKDF2 fingerprint, on-disk scramble";
    }

    /// <summary>The "what's new after a successful update" marker round-trips: present after Write,
    /// Consume removes it exactly once, and a second Consume is a no-op. This is the contract the bug
    /// fix rests on — a failed update writes no marker (no popup); a success writes one (shown once).</summary>
    private static string? WhatsNewMarkerRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rs-selftest-whatsnew-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Check(!WhatsNewMarker.Exists(dir), "a fresh folder must have no marker");
            WhatsNewMarker.Write(dir);
            Check(WhatsNewMarker.Exists(dir), "marker must exist after Write");
            Check(WhatsNewMarker.Consume(dir), "Consume must report it removed the marker");
            Check(!WhatsNewMarker.Exists(dir), "marker must be gone after Consume");
            Check(!WhatsNewMarker.Consume(dir), "a second Consume must be a no-op (shown exactly once)");
            return "write / exists / consume-once / idempotent";
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>The packet header writes and reads back for every type, and malformed packets
    /// (too short, bad magic, wrong version) are rejected rather than mis-parsed. Plus the PCM
    /// multi-part sub-header round-trips.</summary>
    private static string? PacketFraming()
    {
        Span<byte> header = stackalloc byte[RemPacket.HeaderSize];
        foreach (var type in new[] { RemPacketType.Format, RemPacketType.Audio, RemPacketType.Heartbeat, RemPacketType.Control })
        {
            RemPacket.WriteHeader(header, type, streamId: 7, sequence: 42);
            Check(RemPacket.TryReadHeader(header, out var t, out var sid, out var seq) && t == type && sid == 7 && seq == 42,
                $"header round-trip failed for {type}");
        }

        Check(!RemPacket.TryReadHeader(new byte[5], out _, out _, out _), "a too-short packet must be rejected");
        Check(!RemPacket.TryReadHeader(new byte[RemPacket.HeaderSize], out _, out _, out _), "a zero/bad-magic packet must be rejected");

        var wrongVersion = new byte[RemPacket.HeaderSize];
        RemPacket.WriteHeader(wrongVersion, RemPacketType.Audio, 1, 1);
        wrongVersion[4] = 99;
        Check(!RemPacket.TryReadHeader(wrongVersion, out _, out _, out _), "a wrong-version packet must be rejected");

        Span<byte> sub = stackalloc byte[RemPcmFrame.SubHeaderSize];
        RemPcmFrame.WriteSubHeader(sub, frameId: 12345, partIndex: 1, totalParts: 3);
        Check(RemPcmFrame.TryReadSubHeader(sub, out var fid, out var pi, out var tp) && fid == 12345 && pi == 1 && tp == 3,
            "PCM sub-header round-trip failed");

        // The header reader takes any type byte, so what a type this build does not speak meets is the RECEIVER: dropped,
        // counted, and no session - the relay's lobby types (6-9) included, which reach a peer only by mistake.
        var peer = new IPEndPoint(IPAddress.Parse("192.168.77.20"), 47830);
        using var receiver = new RemSound.Receiver.AudioReceiver();
        receiver.SetOutputDevices([]);
        receiver.SetAllowedSenders([peer]);
        receiver.SetPlaybackEnabled(true);
        var tickProofs = 0;
        var controls = 0;
        receiver.OnTickProofReceived += (_, _) => tickProofs++;
        receiver.OnRemoteControlReceived += (_, _) => controls++;
        void Inject(RemPacketType type, int payloadBytes)
        {
            var packet = new byte[RemPacket.HeaderSize + payloadBytes];
            RemPacket.WriteHeader(packet, type, streamId: 9, sequence: 1);
            receiver.InjectExternalPacket(packet, packet.Length, peer);
        }
        foreach (var unknown in new byte[] { 0, 6, 7, 8, 9, 13, 255 })
        {
            var dropped = receiver.PacketsRejectedMalformed;
            Inject((RemPacketType)unknown, 40);
            Check(receiver.PacketsRejectedMalformed == dropped + 1 && receiver.LiveSessionCountForTest == 0,
                $"a packet of type {unknown}, which this build does not speak, must be dropped and counted, opening nothing");
        }

        // Cut-short payloads, each one byte short of the least its reader takes.
        Check(!RemPacket.TryReadFormat(new byte[RemPacket.FormatPayloadSize - 1], out _, out _), "a 31-byte format announcement must be refused");
        Check(!RemPacket.TryReadHeartbeat(new byte[RemPacket.HeartbeatPayloadSize - 1], out _, out _), "an 8-byte heartbeat must be refused");
        var before = receiver.PacketsRejectedMalformed;
        Inject(RemPacketType.Format, RemPacket.FormatPayloadSize - 1);
        Check(receiver.PacketsRejectedMalformed == before + 1 && receiver.LiveSessionCountForTest == 0,
            "a cut-short format announcement must be dropped and counted, opening no session");
        Inject(RemPacketType.Control, 1);
        Inject(RemPacketType.Control, ControlSealing.SealedPayloadBytes - 1);
        Inject(RemPacketType.TickProof, TickProof.SealedPayloadBytes - 1);
        Check(controls == 0 && tickProofs == 0 && receiver.PacketsRejectedMalformed == before + 4,
            $"cut-short remote-control and tick-proof payloads must be dropped and counted, never handed up ({controls} controls, {tickProofs} proofs handed up)");
        Inject(RemPacketType.Control, ControlSealing.SealedPayloadBytes);
        Inject(RemPacketType.TickProof, TickProof.SealedPayloadBytes);
        Check(controls == 1 && tickProofs == 1, "the same packets at their full size must be handed up (a control and a proof)");

        // Audio shorter than its encryption tag, on a session that is open: dropped and counted, and the session lives.
        var (rawKey, fingerprint) = RemSoundCrypto.ForPlainPassword("framing-password");
        receiver.AudioKey = Require(rawKey, "the password must derive a key");
        receiver.AudioFingerprint = fingerprint;
        var format = new AudioFormatInfo(48000, 2, 24, 1, 6, 288_000, (int)AudioTransportCodec.Pcm, 240);
        var announce = new byte[RemPacket.HeaderSize + RemPacket.FormatPayloadWithFingerprintSize];
        RemPacket.WriteHeader(announce, RemPacketType.Format, 9, 2);
        var announced = RemPacket.WriteFormatPayload(announce.AsSpan(RemPacket.HeaderSize), format, fingerprint);
        receiver.InjectExternalPacket(announce, RemPacket.HeaderSize + announced, peer);
        Check(receiver.LiveSessionCountForTest == 1, "a good format announcement must open the session");
        var drops = receiver.Drops;
        var shortAudio = new byte[RemPacket.HeaderSize + RemPcmFrame.SubHeaderSize + RemSoundCrypto.EncryptionOverheadBytes - 1];
        RemPacket.WriteHeader(shortAudio, RemPacketType.Audio, 9, 3);
        RemPcmFrame.WriteSubHeader(shortAudio.AsSpan(RemPacket.HeaderSize), 1, 0, 1);
        receiver.InjectExternalPacket(shortAudio, shortAudio.Length, peer);
        Check(receiver.Drops > drops && receiver.LiveSessionCountForTest == 1 && receiver.AudioBytesDecodedForTest == 0,
            $"audio shorter than its encryption tag must be dropped and counted, and the session kept (drops {drops} -> {receiver.Drops})");
        return "header and PCM sub-header round-trip, malformed headers refused; seven unknown types dropped and counted with no session; "
             + "cut-short format, heartbeat, control, tick-proof and audio payloads refused, counted and never handed up";
    }

    /// <summary>Proves the "every received stream plays to EVERY active output" fan-out: with both output
    /// lanes active (BothIndependent), one incoming stream must produce audio on BOTH the WASAPI and the
    /// ASIO lane surface — the WASAPI lane from the primary session, the ASIO lane from its mirror
    /// replica. Before the fan-out, only the lane matching the sender's capture tag played and the other
    /// output was silent (the bug Ed hit: ASIO-sent audio never reached the WASAPI output).</summary>
    private static string? FanOutToBothOutputs()
    {
        // Driven inside RemSound.Receiver (PlayoutEngine/SessionPlayout are internal there).
        var err = ReceiverSelfChecks.FanOutToBothOutputs();
        Check(err is null, err ?? "");
        return "one stream played to both output lanes (WASAPI + ASIO fan-out)";
    }

    /// <summary>Per-application send plumbing: the enumerator returns a well-formed snapshot without
    /// throwing (it may be empty on a silent/headless box — that's fine), the "proc:PID" id round-trips,
    /// and the Windows-version support gate answers consistently. Does NOT open a real process-loopback
    /// capture — that needs a live playing app + hardware, validated separately.</summary>
    private static string? AppSendEnumeration()
    {
        var apps = RemSound.Sender.AudioAppEnumerator.Snapshot();
        Check(apps is not null, "enumerator returned null");
        foreach (var a in apps!)
            Check(!string.IsNullOrWhiteSpace(a.ProcessName), "an app had an empty process name");

        Check(ProcessLoopbackId.TryParse(ProcessLoopbackId.Format(1234), out var pid) && pid == 1234,
            "proc:PID id did not round-trip");
        Check(!ProcessLoopbackId.TryParse("asio:0", out _), "ASIO id wrongly parsed as a process id");

        var supported = RemSound.Sender.ProcessLoopbackCapture.IsSupported;
        Check(supported == OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041),
            "support gate disagrees with the OS build check");

        // NAME → PIDs, against a process that is certainly running: this one. Everything in
        // "send specific applications" hangs off this lookup — CaptureSpecBuilder turns each ticked
        // name into a capture spec through it — and making it return nothing left the whole gate
        // green (2026-08-24). A user ticks VLC, nothing streams, and no error appears anywhere.
        using var self = Process.GetCurrentProcess();
        var ownName = self.ProcessName;                     // no ".exe" — the stable identity
        var ownPids = RemSound.Sender.AudioAppEnumerator.PidsForProcessName(ownName);
        Check(ownPids.Contains(self.Id),
            $"looking up a RUNNING process by name must find it — asked for \"{ownName}\" and got "
            + $"[{string.Join(", ", ownPids)}], which does not include this process ({self.Id}). Every ticked "
            + "application is resolved to a capture through this lookup");
        Check(RemSound.Sender.AudioAppEnumerator.PidsForProcessName("zzremsound-no-such-process").Count == 0,
            "and a name nothing is running under must come back empty rather than matching something");

        // ...and the spec builder must turn that name into a real process-loopback capture. This is
        // the step between "ticked in the list" and "audio actually captured".
        var ownSpecs = CaptureSpecBuilder.BuildApplicationSpecs([ownName]);
        Check(ownSpecs.Count > 0 && ownSpecs.All(s => s.Kind == CaptureKind.ProcessLoopback),
            $"a ticked application must become at least one process-loopback capture spec (got {ownSpecs.Count})");
        Check(ownSpecs.Any(s => ProcessLoopbackId.TryParse(s.DeviceId, out var got) && got == self.Id),
            "and the spec must carry the process id the lookup found, or the capture opens against nobody");

        // Push-mode routing rule: a single whole-device loopback source IS push-eligible under tight
        // latency, but a single per-app process-loopback source must NEVER be — the push backend opens an
        // MMDevice by id and a synthetic "proc:<pid>" id makes GetDevice throw ArgumentException. This is
        // the regression guard for "I only heard foobar with 'all applications' ticked": switching from the
        // whole-device spec to a per-app spec used to keep the push backend and feed it the proc id.
        var oneLoopback = new[] { new CaptureSourceSpec("dev-x", CaptureKind.Loopback, "device") };
        var oneProc = new[] { new CaptureSourceSpec(ProcessLoopbackId.Format(1234), CaptureKind.ProcessLoopback, "app") };
        Check(RemSound.Sender.CompositeCaptureBackend.IsPushEligibleFor(oneLoopback, tightLatency: true),
            "a single whole-device loopback source should be push-eligible under tight latency");
        Check(!RemSound.Sender.CompositeCaptureBackend.IsPushEligibleFor(oneProc, tightLatency: true),
            "a per-app process-loopback source must never be routed to the push backend");
        Check(!RemSound.Sender.CompositeCaptureBackend.IsPushEligibleFor(oneLoopback, tightLatency: false),
            "nothing is push-eligible when tight latency is off");

        return $"enumerated {apps.Count} app(s); process-loopback supported={supported}";
    }

    /// <summary>Exercises the process-loopback capture's real start → run → teardown cycle several times
    /// against our OWN process, on hardware. This is the regression guard for the ASIO-toggle hard crash:
    /// a bad COM teardown (releasing objects from the wrong thread / mid-native-call) would take the whole
    /// test process down with an access violation, failing the gate. SKIP on Windows too old to support
    /// process loopback.</summary>
    private static string? AppSendCaptureLifecycle()
    {
        if (!RemSound.Sender.ProcessLoopbackCapture.IsSupported)
            return Skip("process loopback needs Windows 10 build 19041+");

        var pid = Process.GetCurrentProcess().Id;
        var cycles = 0;
        var disposeTimes = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var capture = new RemSound.Sender.ProcessLoopbackCapture(pid);
            var frames = 0L;
            Exception? stopError = null;
            capture.DataAvailable += (_, e) => Interlocked.Add(ref frames, e.BytesRecorded);
            capture.RecordingStopped += (_, e) => stopError = e.Exception;
            capture.StartRecording();
            Thread.Sleep(150);         // let activation + the capture loop run and then be torn down
            var sw = Stopwatch.StartNew();
            capture.Dispose();          // teardown while the capture thread is live — the crash scenario
            sw.Stop();
            disposeTimes.Add(sw.ElapsedMilliseconds);

            // Activation MUST have succeeded. This is the regression guard for the E_NOINTERFACE cast on
            // IActivateAudioInterfaceAsyncOperation that silently killed every per-app capture: it was
            // caught and reported via RecordingStopped, so "no crash" alone passed green while the feature
            // was completely dead. A clean process-loopback teardown carries no exception (a silent process
            // still activates fine — it just yields silence). Anything surfaced here is a real activation
            // failure, so fail the gate on it.
            // A Check, not a returned string: a returned message read as "no assertions" and the real COM error was
            // lost. 2026-09-13 review.
            Check(stopError is null, $"process-loopback activation failed: {stopError?.GetType().Name}: {stopError?.Message}");
            cycles++;
        }
        // Activation must also be FAST. A dispose that takes ~2s means the capture thread was still stuck
        // waiting on activation 150ms after start (StopRecording's thread-join times out at 2s) — per-app
        // capture "working" but starting seconds late is still broken from the user's chair, and this is
        // exactly how the completion-never-arrives regression looks when a retry happens to save it.
        var worst = disposeTimes.Max();
        Check(worst < 1000, $"activation too slow — a dispose took {worst}ms, meaning the capture thread was still activating long after start (dispose times: {string.Join(", ", disposeTimes)}ms)");
        return $"ran {cycles} start/stop/dispose cycles on pid {pid}; activation clean + prompt (dispose {string.Join("/", disposeTimes)}ms), no crash";
    }

    /// <summary>Soak test for runtime lifecycle transitions — the class of bug that hard-crashed when Ed
    /// toggled the ASIO driver mid-app-send. Drives a REAL sender+receiver pair over loopback through a
    /// matrix of transitions in every combination: audio mode, send sources (incl. process-loopback torn
    /// down and rebuilt), receive outputs, per-peer pan/EQ on and off, codec, and tight-latency — then a
    /// rapid reconfigure loop. Any unsafe teardown crashes the whole test process and fails the gate;
    /// otherwise it also checks handles don't run away across the churn. These transitions take an age to
    /// cover by hand and regress easily, so they live here.
    ///
    /// Real ASIO hardware cycling is OPT-IN via the REMSOUND_TEST_ASIO env var ("1" = first installed
    /// driver, or a driver name) so routine builds never open — and possibly hang or lock — a real audio
    /// interface. Without it the churn still covers the WASAPI + process-loopback teardown paths that
    /// actually crashed.</summary>
    private static string? LifecycleChurn()
    {
        const int port = 47844;
        var ownPid = Process.GetCurrentProcess().Id;
        var procOk = RemSound.Sender.ProcessLoopbackCapture.IsSupported;

        string? deviceId = null;
        try { deviceId = AudioDeviceCatalog.LoadOutputs().FirstOrDefault(o => o.DeviceId is not null)?.DeviceId; }
        catch { /* headless / no devices — still churn modes, proc capture and DSP */ }

        string? asioDriver = null;
        var asioEnv = Environment.GetEnvironmentVariable("REMSOUND_TEST_ASIO");
        if (!string.IsNullOrWhiteSpace(asioEnv))
        {
            try
            {
                var drivers = RemSound.Sender.AsioDeviceProbe.EnumerateDriverNames();
                asioDriver = string.Equals(asioEnv, "1", StringComparison.Ordinal)
                    ? drivers.FirstOrDefault()
                    : drivers.FirstOrDefault(d => string.Equals(d, asioEnv, StringComparison.OrdinalIgnoreCase));
            }
            catch { /* driver probe failed — fall back to WASAPI-only churn */ }
        }

        // DSP states: none, a plain volume cut, and a full pan + parametric-EQ chain.
        var panEq = new PeerShaping { Volume = 0.7f, Pan = -0.3f, EqMode = PeerEqMode.Parametric16Band };
        panEq.ParametricBands.Add(new ParametricBand { StartHz = 200, EndHz = 800, GainDb = 5 });
        var dspStates = new PeerDspChain?[]
        {
            null,
            PeerDspChain.Build(new PeerShaping { Volume = 0.5f }, enabled: true),
            PeerDspChain.Build(panEq, enabled: true),
        };

        // Send spec sets: empty, device loopback, process-loopback (own pid), and both together — so the
        // process-loopback capture is repeatedly torn down and rebuilt (the crash path).
        var loop = deviceId is null ? null : new CaptureSourceSpec(deviceId, CaptureKind.Loopback, "loopback");
        var proc = procOk ? new CaptureSourceSpec(ProcessLoopbackId.Format(ownPid), CaptureKind.ProcessLoopback, "self") : null;
        var specSets = new List<List<CaptureSourceSpec>> { new() };
        if (loop is not null) specSets.Add(new() { loop });
        if (proc is not null) specSets.Add(new() { proc });
        if (loop is not null && proc is not null) specSets.Add(new() { loop, proc });

        // Receive outputs stay EMPTY. Adding the first real output here opened it and played silence into it on every
        // loop, on the machine running the gate. The churn is about the send side and the decode path; opening outputs
        // has its own steps. 2026-09-13 review.
        var recvSets = new List<string[]> { Array.Empty<string>() };

        var handlesBefore = SafeHandleCount();
        var transitions = 0;
        var warmedUpGrowth = 0;
        Check(handlesBefore > 0, "the handle count could not be read, so a leak would read as growth of a negative number and pass");

        using (var receiver = new AudioReceiver())
        using (var sender = new RemSound.Sender.AudioSender())
        {
            try { receiver.Start(port); }
            catch (Exception ex) { return Skip($"could not bind test port {port}: {ex.Message}"); }
            receiver.SetOutputDevices(Array.Empty<string>());   // decode only — never make a sound
            // A password and the receiver switched on, as a real link has: with neither, only format packets crossed, no audio
            // was ever encoded or decoded, and the pan and EQ chains this churns never processed a sample (found 2026-09-24).
            var (churnKey, churnFingerprint) = RemSoundCrypto.ForPlainPassword("remsound-churn-check");
            sender.AudioKey = churnKey;
            sender.AudioFingerprint = churnFingerprint;
            receiver.AudioKey = churnKey;
            receiver.AudioFingerprint = churnFingerprint;
            receiver.SetPlaybackEnabled(true);
            sender.SetReceivers(new[] { new IPEndPoint(IPAddress.Loopback, port) });
            sender.Start();

            // Both modes every run: the ASIO lanes on a driver name that cannot exist when no real one is named, which builds
            // and tears down the lanes and their threads without touching hardware (as AUDIT S1 does). Until 2026-09-28 the
            // gate churned WASAPI only, as the real driver is opt-in.
            const string StandInDriver = "RemSound self-test — no such ASIO driver";
            var modes = new List<(AudioMode mode, string? driver)>
            {
                (AudioMode.WasapiOnly, null),
                (AudioMode.BothIndependent, asioDriver ?? StandInDriver),
            };
            var codecs = new[] { AudioTransportCodec.Pcm, AudioTransportCodec.Opus };

            // Soak: with REMSOUND_TEST_SOAK=<seconds> set, repeat the whole transition matrix until the
            // deadline (a real minutes-long soak); unset, it runs the matrix once in the normal gate.
            int.TryParse(Environment.GetEnvironmentVariable("REMSOUND_TEST_SOAK"), out var soakSeconds);
            var deadline = Environment.TickCount64 + Math.Max(0, soakSeconds) * 1000L;

            var i = 0;
            void Matrix()
            {
                foreach (var (mode, driver) in modes)
                {
                    sender.SetAudioMode(mode, driver);
                    receiver.SetAudioMode(mode, driver);
                    foreach (var specs in specSets)
                    {
                        sender.Configure(specs);
                        sender.Start();   // as the app's once-a-second re-apply does: a sender started with nothing to capture never runs, and until 2026-09-24 this churn sent nothing at all
                        foreach (var recv in recvSets) receiver.SetOutputDevices(recv);
                        foreach (var dsp in dspStates)
                        {
                            receiver.SetPeerDsp(IPAddress.Loopback, dsp);
                            sender.ConfigureCodec(codecs[i % codecs.Length]);
                            sender.SetTightLatency(i % 2 == 0);
                            Thread.Sleep(15);
                            transitions++;
                            i++;
                        }
                    }
                }
            }
            do Matrix();
            while (Environment.TickCount64 < deadline);

            // The first pass warms up what is made once and kept (device enumerators, audio threads, the stand-in driver's
            // apartment). From here on, every transition must leave the handle count where it found it: counted over the
            // second pass and the rapid loop below, under one handle a transition.
            SettleForLeakCheck();
            var handlesWarm = SafeHandleCount();
            var transitionsWarm = transitions;
            Matrix();

            // Rapid WASAPI-only reconfigure loop: hammer the process-loopback capture teardown/rebuild —
            // the mechanism that actually crashed. No mode changes here, so it never abuses real hardware.
            sender.SetAudioMode(AudioMode.WasapiOnly, null);
            receiver.SetAudioMode(AudioMode.WasapiOnly, null);
            for (var k = 0; k < 24; k++)
            {
                sender.Configure(specSets[k % specSets.Count]);
                sender.Start();
                receiver.SetPeerDsp(IPAddress.Loopback, dspStates[k % dspStates.Length]);
                Thread.Sleep(10);
                transitions++;
            }

            SettleForLeakCheck();
            var warmGrowth = SafeHandleCount() - handlesWarm;
            Check(warmGrowth < transitions - transitionsWarm,
                $"after the first pass, {transitions - transitionsWarm} more transitions grew the handle count by {warmGrowth} - "
                + "more than one a transition: a transition is leaking");
            warmedUpGrowth = warmGrowth;

            // Gentle ASIO on/off cycling (opt-in only), with a process-loopback source live across the
            // toggle — the exact Ed repro. Generous settle time between toggles: some ASIO drivers
            // (e.g. Audient) stall for seconds on a quick close+reopen, so we must NOT hammer them.
            if (asioDriver is not null)
            {
                for (var k = 0; k < 4; k++)
                {
                    var toBoth = k % 2 == 0;
                    var mode = toBoth ? AudioMode.BothIndependent : AudioMode.WasapiOnly;
                    var driver = toBoth ? asioDriver : null;
                    sender.SetAudioMode(mode, driver);
                    receiver.SetAudioMode(mode, driver);
                    if (proc is not null) sender.Configure(new List<CaptureSourceSpec> { proc });
                    Thread.Sleep(600);
                    transitions++;
                }
                sender.SetAudioMode(AudioMode.WasapiOnly, null);
                receiver.SetAudioMode(AudioMode.WasapiOnly, null);
            }

            // And after all of it, audio must still go through: a churn that left the link dead would pass a handle count.
            if (loop is not null)
            {
                sender.ConfigureCodec(AudioTransportCodec.Opus);
                sender.Configure(new List<CaptureSourceSpec> { loop });
                sender.Start();
                var flowing = false;
                var sentAtEnd = sender.PacketsSent; var gotAtEnd = receiver.PacketsReceived; var decodedBefore = receiver.AudioBytesDecodedForTest;
                var waited = 0;
                for (var w = 0; w < 200 && !flowing; w++) { Thread.Sleep(50); waited += 50; flowing = receiver.AudioBytesDecodedForTest > decodedBefore; }
                Check(flowing, $"after the churn, audio must still be encoded, sent and decoded - the link came out of it dead (waited {waited} ms; packets sent {sentAtEnd}->{sender.PacketsSent}, received {gotAtEnd}->{receiver.PacketsReceived}, sessions {receiver.LiveSessionCountForTest}, rejected-not-allowed {receiver.PacketsRejectedNotAllowed})");
            }

            sender.Stop();
            receiver.Stop();
        }

        SettleForLeakCheck();
        var handlesAfter = SafeHandleCount();
        Check(handlesAfter > 0, "the handle count could not be read after the churn");
        var handleGrowth = handlesAfter - handlesBefore;
        Check(handleGrowth < 400, $"handle growth across the churn is too high ({handleGrowth}) — a transition may be leaking");

        return $"{transitions} transitions across WASAPI only and WASAPI with ASIO; specSets={specSets.Count}, dsp={dspStates.Length}, "
             + $"asio={(asioDriver ?? "a stand-in driver (REMSOUND_TEST_ASIO names a real one)")}, proc={procOk}, handles+{handleGrowth} "
             + $"(+{warmedUpGrowth} once warmed up)"
             + (loop is null ? "; no output to capture, so audio after the churn was not checked" : "; audio still decoded after it");
    }

    private static int SafeHandleCount()
    {
        try { using var p = Process.GetCurrentProcess(); p.Refresh(); return p.HandleCount; }
        catch { return 0; }
    }

    /// <summary>Force pending finalizers/GC and give the OS a moment to release handles, so a leak check
    /// after a churn reflects genuine leaks rather than not-yet-collected disposables (which pile up
    /// under fast churn and would otherwise false-flag a long soak).</summary>
    private static void SettleForLeakCheck()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(60);
        }
    }

    /// <summary>Records a short synthetic tone to disk in every output format and checks each file is
    /// written with real content — the thing Ed can't face testing by ear on every change. Drives the
    /// real <see cref="AudioRecorder"/> writer (WAV / MP3 / OGG-Opus / FLAC encoders and their native
    /// bits) headlessly by feeding its audio-thread taps directly, then asserting the file exists and is
    /// non-trivial. What a recording CONTAINS — sources, split tracks, channel modes — is proven by content
    /// in SelfTest.Recording.cs; the two weaker checks that sat here, and a split-track step that only
    /// counted files, were removed 2026-09-13.</summary>
    private static string? RecordingEngine()
    {
        var temp = Path.Combine(Path.GetTempPath(), "remsound-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var summary = new List<string>();
            foreach (var (fmt, ext) in new[]
            {
                (RecordingFileFormat.Wav, "wav"), (RecordingFileFormat.Mp3, "mp3"),
                (RecordingFileFormat.Ogg, "ogg"), (RecordingFileFormat.Flac, "flac"),
            })
            {
                var path = Path.Combine(temp, $"both.{ext}");
                var len = RecordTone(temp, path,
                    new RecordingSettings { FileFormat = fmt, Source = RecordingSource.Both, ChannelMode = RecordingChannelMode.Stereo },
                    feedReceived: true, feedSent: true);
                Check(len > 200, $"{ext.ToUpperInvariant()} recording must have real content (got {len} bytes)");
                // And that content is the tone, read back through a decoder: a file of silence the right size passed "200 bytes".
                summary.Add($"{ext}={len}B ({CheckHoldsTheTestTone(path, ext.ToUpperInvariant())})");
            }
            // Then every format again, with the handles counted around it: the first round loaded the encoders, so what this
            // one adds is what a recording leaks (the old "Recording churn / soak" step, merged in 2026-09-28).
            // REMSOUND_TEST_SOAK=<seconds> keeps going for that long - a real soak, run by hand.
            SettleForLeakCheck();
            var handlesBefore = SafeHandleCount();
            int.TryParse(Environment.GetEnvironmentVariable("REMSOUND_TEST_SOAK"), out var soakSeconds);
            var deadline = Environment.TickCount64 + Math.Max(0, soakSeconds) * 1000L;
            var cycles = 0;
            do
                foreach (var fmt in new[] { RecordingFileFormat.Wav, RecordingFileFormat.Mp3, RecordingFileFormat.Ogg, RecordingFileFormat.Flac })
                {
                    var path = Path.Combine(temp, $"soak{cycles++}.{AudioRecorder.ExtensionFor(fmt)}");
                    RecordTone(temp, path, new RecordingSettings { FileFormat = fmt, Source = RecordingSource.Both }, feedReceived: true, feedSent: true);
                    try { File.Delete(path); } catch { /* best-effort */ }
                }
            while (Environment.TickCount64 < deadline || cycles < 8);   // two rounds at least, so one handle a recording shows
            SettleForLeakCheck();
            var growth = SafeHandleCount() - handlesBefore;
            Check(growth < cycles, $"handle growth across {cycles} more recordings is too high ({growth}; the bar is under one a recording) - a recorder may be leaking");
            summary.Add($"handles +{growth} over {cycles} recordings" + (soakSeconds > 0 ? $" (soak {soakSeconds}s)" : ""));
            return string.Join(", ", summary);
        }
        finally { try { Directory.Delete(temp, recursive: true); } catch { /* best-effort */ } }
    }

    // Records ~0.4s of a 440 Hz tone with the given settings to an explicit path and returns the file
    // size. Feeds the recorder's audio-thread taps directly, all at once: the recorder holds about five seconds for the
    // writer, and Stop drains it (the per-chunk pause this had cost ~0.6 s a recording - review 2026-09-28). rightOnly puts
    // the tone on the right channel alone, for the mono downmix.
    private static long RecordTone(string temp, string path, RecordingSettings settings, bool feedReceived, bool feedSent, bool rightOnly = false)
    {
        long finishedBytes = -1;
        using (var rec = new AudioRecorder(settings, null, (_, b) => finishedBytes = b, path))
        {
            const int rate = 48000;
            var totalFrames = (int)(rate * 0.4);
            var chunk = new float[480 * 2];
            var phase = 0.0;
            var done = 0;
            while (done < totalFrames)
            {
                var frames = Math.Min(chunk.Length / 2, totalFrames - done);
                for (var i = 0; i < frames; i++)
                {
                    var s = (float)(0.2 * Math.Sin(phase));
                    phase += 2 * Math.PI * 440 / rate;
                    chunk[i * 2] = rightOnly ? 0f : s; chunk[i * 2 + 1] = s;
                }
                var mem = chunk.AsMemory(0, frames * 2);
                if (feedReceived) rec.WriteReceived(mem, RenderRoute.Mixed);
                if (feedSent) rec.WriteSent(mem, RenderRoute.Mixed);
                done += frames;
            }
            rec.Stop();
        }
        for (var i = 0; i < 60 && !File.Exists(path); i++) Thread.Sleep(25);
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    /// <summary>The sc.exe "create" argument string quotes a spaced exe path correctly — a real footgun
    /// (a broken binPath silently installs a service that can't start). Pure/side-effect-free, so it
    /// never touches the SCM or needs admin.</summary>
    private static string? ServiceRegistrationArgs()
    {
        const string exe = @"C:\Program Files\RemSound\RemSound.exe";
        var args = ServiceControl.BuildCreateArgs(exe);
        Check(args.StartsWith($"create {ServiceControl.ServiceName} "), "must be a create for the named service");
        Check(args.Contains("start= auto"), "service must be auto-start");
        // The exe path must be wrapped in ESCAPED quotes inside the binPath value, followed by the run
        // verb, so a path with spaces survives sc.exe's parsing.
        Check(args.Contains("\\\"" + exe + "\\\" " + ServiceControl.RunVerb),
            $"exe path must be escaped-quoted with the run verb (got: {args})");
        Check(args.Contains($"DisplayName= \"{ServiceControl.DisplayName}\""), "must set the display name");
        Check(args.Contains("depend= Audiosrv"), "must depend on the audio service so it starts after audio is up");

        // Auto-restart-on-crash failure actions.
        //
        // The whole value of these args is the LADDER — restart after 5s, then 10s, then every 60s,
        // with the failure counter reset daily. Until 2026-08-24 this checked only that the string
        // contained "actions= restart/", which a single-restart ladder satisfies just as well:
        // collapsing three actions to one left this step green. A service that restarts once and
        // then stays dead is the worst case for this component specifically — it is the send-only
        // service, running where nobody is sitting, and it would simply stop streaming in silence.
        var fail = ServiceControl.BuildFailureArgs();
        Check(fail.StartsWith($"failure {ServiceControl.ServiceName} "), $"failure args must name the service (got: {fail})");
        Check(fail.Contains("reset= 86400"),
            $"the failure counter must reset daily, or a service that crashes once a month eventually exhausts its "
            + $"restart actions and never comes back (got: {fail})");
        Check(fail.Contains("actions= restart/5000/restart/10000/restart/60000"),
            $"all THREE restart actions must be present, in order — 5s, then 10s, then every 60s. Windows uses the "
            + $"LAST action for every subsequent failure, so a shorter ladder means the service gives up and stays "
            + $"dead on a machine nobody is watching (got: {fail})");

        // Self-update version comparison — the service restarts itself ONLY on a strictly-newer on-disk
        // version; any other case must be false so it can never loop.
        var v = new Version(5, 2, 0, 0);
        Check(ServiceUpdate.IsNewer(v, "5.3.0.0"), "a strictly-newer on-disk version must trigger a self-update");
        Check(!ServiceUpdate.IsNewer(v, "5.2.0.0"), "the same version must NOT trigger a restart (loop-safe)");
        Check(!ServiceUpdate.IsNewer(v, "5.1.0.0"), "an older on-disk version must NOT trigger a restart");
        Check(!ServiceUpdate.IsNewer(v, null) && !ServiceUpdate.IsNewer(v, "garbage") && !ServiceUpdate.IsNewer(null, "5.3"),
            "missing/unparseable versions must NOT trigger a restart");
        return "sc create + failure args well-formed; self-update comparison loop-safe";
    }

    /// <summary>The service installs and runs from its OWN copy of the program under ProgramData, never the
    /// folder it was installed from — so it can't lock the app's install folder / a dev working copy or
    /// block the auto-updater. And it grants authenticated users start/stop so it's stoppable without admin.
    /// Tests the pure pieces: the run-from path, the SDDL amendment, and the program-copy exclusions.</summary>
    /// <summary>Read a path the REAL service uses, with the run's throwaway service store set aside for the moment of the
    /// read. For reading only: nothing may be written inside it.</summary>
    private static T WithRealServiceStore<T>(Func<T> read)
    {
        var runStore = ServiceStore.TestDirectoryOverride;
        ServiceStore.TestDirectoryOverride = null;
        try { return read(); }
        finally { ServiceStore.TestDirectoryOverride = runStore; }
    }

    private static string? ServiceSelfContainedInstall()
    {
        // 1. The service runs from ProgramData\RemSound\service\bin\RemSound.exe, and BuildCreateArgs points there.
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        // The path the REAL service uses, read with the run's throwaway store set aside (reading only; nothing is written).
        var realBinExe = WithRealServiceStore(() => ServiceStore.BinExePath);
        Check(realBinExe.StartsWith(programData, StringComparison.OrdinalIgnoreCase)
              && realBinExe.EndsWith(@"\bin\RemSound.exe", StringComparison.OrdinalIgnoreCase),
            $"the service must run from its own ProgramData bin copy (got {realBinExe})");
        var createArgs = ServiceControl.BuildCreateArgs(ServiceStore.BinExePath);
        Check(createArgs.Contains("\\\"" + ServiceStore.BinExePath + "\\\" " + ServiceControl.RunVerb),
            "the create command must register the ProgramData bin exe as the service binary");

        // 2. AddUserStartStopAce inserts the user's start/stop ACE into the DACL, ahead of the SACL, idempotently.
        const string sample = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCLCSWLOCRRC;;;IU)S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)";
        const string sid = "S-1-5-21-111-222-333-1001"; // a specific user SID (the installing user, scoped grant)
        var ace = ServiceControl.UserStartStopAceFor(sid);
        var amended = ServiceControl.AddUserStartStopAce(sample, sid);
        Check(amended is not null && amended.Contains(ace), "the user's start/stop ACE must be added");
        Check(amended!.IndexOf(ace, StringComparison.Ordinal) < amended.IndexOf("S:", StringComparison.Ordinal),
            "the ACE must sit inside the DACL, before the SACL");
        Check(amended.StartsWith("D:", StringComparison.Ordinal), "the result must still be a valid DACL-first SDDL");
        Check(!amended.Contains(";;;AU)"), "the grant must be scoped to the specific user SID, not Authenticated Users");
        Check(ServiceControl.AddUserStartStopAce(amended, sid) == amended, "adding the ACE twice must be a no-op (idempotent)");
        Check(ServiceControl.AddUserStartStopAce("garbage", sid) is null, "a non-DACL SDDL must be rejected");

        // 2b. The app-source path (which the SYSTEM service watches for auto-updates) round-trips, and drives
        //     the update check: unknown/empty source => no update, so the service never acts on uncertainty.
        var savedOverride = ServiceStore.TestDirectoryOverride;
        var storeTmp = Path.Combine(Path.GetTempPath(), "remsound-appsrc-" + Guid.NewGuid().ToString("N"));
        try
        {
            ServiceStore.TestDirectoryOverride = storeTmp;
            Check(ServiceStore.LoadAppSourcePath() is null, "no app-source recorded yet must read back null");
            ServiceStore.SaveAppSourcePath(@"C:\Some\App\Folder");
            Check(ServiceStore.LoadAppSourcePath() == @"C:\Some\App\Folder", "the app-source path must round-trip");
            // Points at a folder with no RemSound.exe => version unreadable => no update landed (never act on uncertainty).
            Check(ServiceUpdate.OnDiskVersion() is null, "an app-source folder with no RemSound.exe must yield no version");
            Check(!ServiceUpdate.UpdateLanded(), "with no readable app version, no update must be detected");
        }
        finally { ServiceStore.TestDirectoryOverride = savedOverride; try { Directory.Delete(storeTmp, recursive: true); } catch { } }

        // 3. CopyProgramTo copies program files but NEVER the user-state folders.
        var root = Path.Combine(Path.GetTempPath(), "remsound-svccopy-" + Guid.NewGuid().ToString("N"));
        var src = Path.Combine(root, "src");
        var dst = Path.Combine(root, "dst");
        try
        {
            Directory.CreateDirectory(Path.Combine(src, "runtimes", "win-x64", "native"));
            Directory.CreateDirectory(Path.Combine(src, "default sounds"));
            Directory.CreateDirectory(Path.Combine(src, "user settings and logs", "logs"));
            Directory.CreateDirectory(Path.Combine(src, "logs"));
            File.WriteAllText(Path.Combine(src, "RemSound.exe"), "exe");
            File.WriteAllText(Path.Combine(src, "RemSound.Sender.dll"), "dll");
            File.WriteAllText(Path.Combine(src, "runtimes", "win-x64", "native", "opus.dll"), "opus");
            File.WriteAllText(Path.Combine(src, "default sounds", "connect.wav"), "wav");
            File.WriteAllText(Path.Combine(src, "user settings and logs", "logs", "secret.log"), "log");
            File.WriteAllText(Path.Combine(src, "logs", "stray.log"), "log");

            ServiceControl.CopyProgramTo(src, dst);

            Check(File.Exists(Path.Combine(dst, "RemSound.exe")), "the exe must be copied");
            Check(File.Exists(Path.Combine(dst, "RemSound.Sender.dll")), "sibling DLLs must be copied");
            Check(File.Exists(Path.Combine(dst, "runtimes", "win-x64", "native", "opus.dll")), "native runtimes must be copied");
            Check(File.Exists(Path.Combine(dst, "default sounds", "connect.wav")), "bundled default sounds must be copied");
            Check(!Directory.Exists(Path.Combine(dst, "user settings and logs")), "user settings/logs must NOT be copied");
            Check(!Directory.Exists(Path.Combine(dst, "logs")), "stray logs folder must NOT be copied");
            return "runs from own ProgramData bin; user-scoped start/stop ACE added idempotently; program copy excludes user state";
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { /* temp */ } }
    }

    /// <summary>The service profile is fully isolated from the normal profile machinery: it lives in a
    /// MACHINE-WIDE ProgramData location (readable by the SYSTEM service, outside the user's profiles
    /// folder), and the reserved title never shows up in the profile listing that backs the startup
    /// picker, File→Open, Recent profiles and the password manager. Also round-trips through the store.</summary>
    private static string? ServiceProfileIsolation()
    {
        // 1. The store lives under ProgramData, NOT the user's profiles folder.
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var realStore = WithRealServiceStore(() => ServiceStore.Directory);
        Check(realStore.StartsWith(programData, StringComparison.OrdinalIgnoreCase),
            $"the service profile must live under ProgramData (got {realStore})");

        // 2. The reserved title is filtered out of ListProfileTitles (the picker / recents / password
        //    manager all read that), even if a stray file were present in the profiles folder.
        var temp = Path.Combine(Path.GetTempPath(), "remsound-svciso-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(temp);
            store.Save(new Profile { Title = "My normal profile" });
            store.Save(new Profile { Title = ProfileStore.ReservedServiceProfileTitle });
            var titles = store.ListProfileTitles();
            Check(titles.Contains("My normal profile"), "a normal profile must be listed");
            Check(!titles.Any(t => string.Equals(t, ProfileStore.ReservedServiceProfileTitle, StringComparison.OrdinalIgnoreCase)),
                "the service profile must NOT appear in the profile listing (picker / recents / password manager)");

            // 3. Round-trip through the machine-wide store (redirected to a temp folder for the test).
            var saved = ServiceStore.TestDirectoryOverride;
            ServiceStore.TestDirectoryOverride = Path.Combine(temp, "service");
            try
            {
                Check(ServiceStore.LoadProfile() is null, "no service profile before one is saved");
                var p = new Profile { Title = ProfileStore.ReservedServiceProfileTitle, WasapiSendMode = "applications" };
                p.SelectedConnectedPeers.Add("10.0.0.5");
                ServiceStore.SaveProfile(p);
                ServiceStore.SaveLoggingEnabled(true);
                var back = ServiceStore.LoadProfile();
                Check(back is not null && back.WasapiSendMode == "applications" && back.SelectedConnectedPeers.Contains("10.0.0.5"),
                    "the service profile must round-trip through the machine-wide store");
                Check(ServiceStore.LoadLoggingEnabled(), "service logging flag must round-trip");

                // Running status (version + start time) round-trips — this is what the Service menu shows.
                ServiceStore.SaveStatus(new ServiceStore.ServiceStatus { Version = "5.3", StartedUtc = DateTime.UtcNow });
                Check(ServiceStore.LoadStatus()?.Version == "5.3", "the service running-status version must round-trip");

                // Update log + pending marker: the always-on trail of a self-update.
                ServiceStore.AppendUpdateLog("update detected: test");
                Check(File.Exists(ServiceStore.UpdateLogPath) && File.ReadAllText(ServiceStore.UpdateLogPath).Contains("update detected: test"),
                    "the update log must be written");
                ServiceStore.SetUpdatePending();
                Check(ServiceStore.ConsumeUpdatePending(), "a set update-pending marker must be consumed once");
                Check(!ServiceStore.ConsumeUpdatePending(), "the update-pending marker must not be consumed twice");
            }
            finally { ServiceStore.TestDirectoryOverride = saved; }

            return "under ProgramData; hidden from the picker/recents/password-manager; round-trips";
        }
        finally { try { Directory.Delete(temp, recursive: true); } catch { /* best-effort */ } }
    }

    /// <summary>Ticking a "Use Windows default" follower must be EXCLUSIVE: it clears the specific cards in
    /// its list and locks them out (a check attempt is vetoed) until the follower is turned off. Unticking
    /// a card, and the follower entry itself, are never vetoed. (Ed, 2026-07-17.)</summary>
    private static string? DefaultFollowerExclusivity()
    {
        // Driven through the real window's three device lists and their own tick handlers (2026-09-28: this used to call
        // the veto helpers on a bare list, so a window that stopped calling them passed). Send and receive are off, so
        // nothing is opened; the cards are stand-ins, as the machine's own cards vary.
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        Windowless.InstallHook();
        Windowless.SetActiveForTest(true);
        var profile = Profile.NewBlank();
        profile.SendAudioOn = false;
        profile.ReceiveAudioOn = false;
        MainForm? form = null;
        var said = new List<string>();
        try
        {
            try { form = new MainForm(null, profile, null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
            _ = form.Handle;
            foreach (var (field, what, kind) in new[]
                     {
                         ("sendOutputDevicesList", "send outputs", CaptureKind.Loopback),
                         ("sendInputDevicesList", "send inputs", CaptureKind.Input),
                         ("receiveOutputDevicesList", "receive outputs", CaptureKind.Loopback),
                     })
            {
                var list = Require(FieldOf<CheckedListBox>(form, field), $"the main window has no {field} any more");
                list.Items.Clear();
                list.Items.Add(new AudioDeviceChoice("Use Windows default audio device", "__gate-follower__", kind) { IsDefaultFollower = true });
                list.Items.Add(new AudioDeviceChoice("Card A", "gate-card-a", kind));
                list.Items.Add(new AudioDeviceChoice("Card B", "gate-card-b", kind));
                void Settle() { for (var k = 0; k < 5; k++) Application.DoEvents(); }

                list.SetItemChecked(1, true);
                Settle();
                Check(list.GetItemChecked(1), $"{what}: with the follower off, a card must tick");
                list.SetItemChecked(0, true);
                Settle();
                Check(list.GetItemChecked(0) && !list.GetItemChecked(1) && !list.GetItemChecked(2),
                    $"{what}: ticking the follower must untick every card and keep itself ticked");
                list.SetItemChecked(2, true);
                Settle();
                Check(!list.GetItemChecked(2), $"{what}: THE VETO - with the follower on, a card must refuse its tick");
                list.SetItemChecked(0, false);
                Settle();
                list.SetItemChecked(2, true);
                Settle();
                Check(!list.GetItemChecked(0) && list.GetItemChecked(2), $"{what}: with the follower off again, the card must tick");
                list.SetItemChecked(2, false);
                Settle();
                Check(!list.GetItemChecked(2), $"{what}: and unticking a card is never refused");
                said.Add(what);
            }
            return $"through the window's own handlers, on {string.Join(", ", said)}: the follower on clears and locks every card, off frees them, "
                 + "and unticking is never refused";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            Windowless.SetActiveForTest(false);
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>The "Use Windows default output" follower (Christopher's request) must be the SAME shared
    /// sentinel + resolver the main app uses, and the service must resolve it to the LIVE default render
    /// endpoint — never pass the raw sentinel through as a device id.</summary>
    private static string? DefaultOutputFollower()
    {
        var choice = AudioDefaultFollower.LoopbackSendChoice();
        Check(choice.IsDefaultFollower, "the default-output follower must be flagged IsDefaultFollower");
        Check(AudioDefaultFollower.IsLoopbackSend(choice.DeviceId), "the follower's id must be the loopback-send sentinel");
        Check(!AudioDefaultFollower.IsLoopbackSend("{0.0.0.00000000}.{abc}"), "a real endpoint id must not be taken for the follower sentinel");

        var p = new Profile { WasapiSendMode = "devices" };
        p.SelectedWasapiSendOutputs.Add(AudioDefaultFollower.LoopbackSendId);
        var specs = ServiceSendHost.BuildSendSpecs(p);
        Check(!specs.Any(s => AudioDefaultFollower.IsLoopbackSend(s.DeviceId)),
            "the raw follower sentinel must never reach a capture spec — it must be resolved first");

        var expected = AudioDefaultFollower.ResolveDefaultRenderId();
        if (expected is null) return Skip("no Windows default output device on this box to resolve the follower against");
        Check(specs.Any(s => s.Kind == CaptureKind.Loopback && s.DeviceId == expected),
            "the follower must resolve to a loopback spec on the current Windows default output");

        // Shared-builder details: the resolved default reports via the out param (drives the app's
        // re-route detection), and a follower + the SAME device ticked explicitly collapse to one spec.
        var built = CaptureSpecBuilder.BuildOutputSpecs(
            new[] { (AudioDefaultFollower.LoopbackSendId, "follow"), (expected, "explicit") }, out var followed);
        Check(followed == expected, "the resolved default must be reported via the out param");
        Check(built.Count == 1, "the follower and the same explicit device must collapse to ONE spec");
        Check(CaptureSpecBuilder.BuildApplicationSpecs(new[] { "zzremsound_no_such_process" }).Count == 0,
            "an app that isn't running must contribute no specs (it's caught on open by the watcher)");
        return "sentinel shared + resolved to the live default; builder dedups and reports the followed id";
    }

    /// <summary>The encoder-boundary clamp is now ONE shared rule (SampleClamp) used by all three
    /// capture paths — mix engine, ASIO backend, push-mode backend. A clamp bug here means encoder
    /// overflow when loud sources sum past unity, while packets still flow. Pins: over-range clamps to
    /// exactly ±1, in-range (including exactly ±1) is untouched and uncounted, count is exact.</summary>
    private static string? SampleClampRule()
    {
        var buf = new[] { 0.5f, 1f, 1.5f, -1f, -2.5f, 0f, -0.999f };
        var clipped = SampleClamp.ClampBuffer(buf);
        Check(clipped == 2, $"exactly the two over-range samples must count as clipped (got {clipped})");
        Check(buf[2] == 1f && buf[4] == -1f, "over-range samples must clamp to exactly ±1");
        Check(buf[0] == 0.5f && buf[1] == 1f && buf[3] == -1f && buf[5] == 0f && buf[6] == -0.999f,
            "in-range samples — including exactly ±1 — must pass through untouched");
        Check(SampleClamp.ClampBuffer(buf) == 0, "a clean buffer must count zero");
        return "over-range → ±1 and counted; ±1 exactly and below untouched; count exact";
    }

    /// <summary>Per-driver ASIO tick memory (Ed's EVO→ReaRoute→EVO silence): switching drivers clears
    /// the pair ticks by design (pair N is a different physical channel on a different card), and the
    /// memory restores each driver's OWN ticks on return. Pins the snapshot/restore round-trip, that a
    /// smaller driver silently skips pairs it doesn't have, and that unticked lists snapshot empty.</summary>
    private static string? AsioTickMemory()
    {
        using var list = new CheckedListBox();
        list.Items.Add(new AudioDeviceChoice("Pair 1", AsioDeviceId.Format(0), CaptureKind.Loopback));
        list.Items.Add(new AudioDeviceChoice("Pair 2", AsioDeviceId.Format(1), CaptureKind.Loopback));
        list.Items.Add(new AudioDeviceChoice("Pair 3", AsioDeviceId.Format(2), CaptureKind.Loopback));
        list.SetItemChecked(2, true); // Ed's Loop-back pair

        var snap = MainForm.SnapshotAsioTicks(list);
        Check(snap.SequenceEqual(new[] { 2 }), $"the ticked pair index must snapshot exactly (got [{string.Join(",", snap)}])");

        // Simulate the swap: rebuild for a 16-channel driver (more pairs), nothing ticked, then return.
        list.Items.Clear();
        for (var i = 0; i < 8; i++) list.Items.Add(new AudioDeviceChoice($"RR Pair {i + 1}", AsioDeviceId.Format(i), CaptureKind.Loopback));
        Check(MainForm.SnapshotAsioTicks(list).Length == 0, "a freshly rebuilt, unticked list must snapshot empty");

        // Return to the original driver: rebuild its 3 pairs and restore — Pair 3 must come back ticked.
        list.Items.Clear();
        for (var i = 0; i < 3; i++) list.Items.Add(new AudioDeviceChoice($"Pair {i + 1}", AsioDeviceId.Format(i), CaptureKind.Loopback));
        MainForm.RestoreAsioTicks(list, snap);
        Check(!list.GetItemChecked(0) && !list.GetItemChecked(1) && list.GetItemChecked(2),
            "restore must re-tick exactly the remembered pair");

        // A remembered pair beyond a smaller driver's range is skipped, never thrown on.
        list.Items.Clear();
        list.Items.Add(new AudioDeviceChoice("Only pair", AsioDeviceId.Format(0), CaptureKind.Loopback));
        MainForm.RestoreAsioTicks(list, snap);
        Check(!list.GetItemChecked(0), "a pair the smaller driver doesn't have must be silently skipped");
        return "snapshot exact; restore re-ticks the remembered pair; out-of-range pairs skipped";
    }

    /// <summary>The updater's back-up-and-swap is the one piece of code that can BRICK an install: a bad
    /// rollback leaves a half-swapped folder that won't start. Pins, on real temp folders: the swap
    /// replaces + adds exactly the release's files (user files untouched), the backup holds the originals,
    /// and RollBack restores the target to its byte-exact pre-swap state including deleting new files.</summary>
    private static string? UpdaterSwapRollback()
    {
        var root = Path.Combine(Path.GetTempPath(), "remsound-selftest-swap-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var target = Path.Combine(root, "target");
        var backup = Path.Combine(target, "_update-backup");
        try
        {
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "a.dll"), "A-NEW");
            File.WriteAllText(Path.Combine(source, "b.dll"), "B-NEW");
            File.WriteAllText(Path.Combine(source, "sub", "c.dll"), "C-NEW");
            File.WriteAllText(Path.Combine(target, "a.dll"), "A-OLD");
            File.WriteAllText(Path.Combine(target, "user.json"), "USER"); // not in the release — must survive everything

            var moved = new List<(string backup, string dest)>();
            var created = new List<string>();
            UpdateApplier.SwapInNewFiles(source, target, backup, moved, created, _ => { });

            Check(File.ReadAllText(Path.Combine(target, "a.dll")) == "A-NEW"
                  && File.ReadAllText(Path.Combine(target, "b.dll")) == "B-NEW"
                  && File.ReadAllText(Path.Combine(target, "sub", "c.dll")) == "C-NEW",
                "the swap must land every release file, including subfolders");
            Check(File.ReadAllText(Path.Combine(target, "user.json")) == "USER", "files not in the release must be untouched");
            Check(moved.Count == 1 && created.Count == 2, $"bookkeeping must be exact (moved {moved.Count}, created {created.Count})");
            Check(File.ReadAllText(Path.Combine(backup, "a.dll")) == "A-OLD", "the backup must hold the original bytes");

            UpdateApplier.RollBack(moved, created, _ => { });
            Check(File.ReadAllText(Path.Combine(target, "a.dll")) == "A-OLD", "rollback must restore the original file bytes");
            Check(!File.Exists(Path.Combine(target, "b.dll")) && !File.Exists(Path.Combine(target, "sub", "c.dll")),
                "rollback must DELETE files the failed update newly created");
            Check(File.ReadAllText(Path.Combine(target, "user.json")) == "USER", "user files must survive the rollback too");
            return "swap exact + user files untouched; rollback restores byte-exact incl. deleting new files";
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* temp cleanup is best-effort */ }
        }
    }

    /// <summary>Cue variant resolution feeds the Preferences sound picker AND which WAV actually plays.
    /// Wrong resolution = the wrong sound (or a duplicate 'Sound 1' row NVDA can't disambiguate). Pins:
    /// numbered ordering, the drop-bare-when-numbered-exists dedupe, the 'Sound N' labels, and the
    /// chosen-default falling back to the first variant when the chosen file is gone.</summary>
    private static string? CueVariantResolution()
    {
        // Label mapping is pure string logic — pin it with literals first.
        Check(CueSounds.VariantLabel("connect.wav", "connect 2.wav") == "Sound 2", "'connect 2.wav' must label as Sound 2");
        Check(CueSounds.VariantLabel("connect.wav", "connect.wav") == "Sound 1", "the bare legacy name must label as Sound 1");
        Check(CueSounds.VariantLabel("connect.wav", "connect 11.wav") == "Sound 11", "double-digit variants must label correctly");

        // The SELECTION RULE, over a supplied list — the shipped folder contains only numbered files,
        // so the interesting half of this rule (dropping a bare legacy "connect.wav" when numbered
        // variants exist) had no input that could exercise it and deleting the rule left this test
        // green. Found 2026-08-24 by breaking the product and watching nothing happen. Feed it the
        // legacy case explicitly.
        var legacyMix = CueSounds.SelectVariants("connect",
            ["connect 2.wav", "unrelated.wav", "connect.wav", "connect 1.wav", "connect 10.wav", "connectors 1.wav"]);
        Check(legacyMix.SequenceEqual(new[] { "connect 1.wav", "connect 2.wav", "connect 10.wav" }),
            "with numbered variants present the bare legacy file must be DROPPED and the rest ordered numerically "
            + "(10 after 2, not after 1) — two rows both announced 'Sound 1' are indistinguishable to a screen reader. "
            + $"Got: {string.Join(", ", legacyMix)}");
        Check(CueSounds.SelectVariants("connect", ["connect.wav"]).SequenceEqual(new[] { "connect.wav" }),
            "a bare legacy file with NO numbered variants must still be offered — dropping it would leave the cue silent");
        Check(CueSounds.SelectVariants("connect", ["CONNECT 1.WAV"]).Count == 1,
            "matching must be case-insensitive (a stray capital still resolves)");
        Check(CueSounds.SelectVariants("connect", ["connectors 1.wav", "connect-1.wav", "connect x.wav"]).Count == 0,
            "a different cue whose name merely starts the same must not be collected");

        // And the same rule against the real shipped sounds folder.
        var variants = CueSounds.Variants("connect.wav");
        if (variants.Count == 0) return Skip("no connect cue variants on disk (sounds not seeded in this environment)");
        var hasNumbered = variants.Any(v => !v.Equals("connect.wav", StringComparison.OrdinalIgnoreCase));
        if (hasNumbered)
        {
            Check(!variants.Any(v => v.Equals("connect.wav", StringComparison.OrdinalIgnoreCase)),
                "when numbered variants exist the bare file must be dropped (it would duplicate 'Sound 1')");
        }
        var numbers = variants.Select(v => int.TryParse(
            Path.GetFileNameWithoutExtension(v).Split(' ').Last(), out var n) ? n : 0).ToList();
        Check(numbers.SequenceEqual(numbers.OrderBy(n => n)), "variants must be ordered by their number");

        var cues = new CueSettings(); // scratch: a profile's cue settings
        Check(CueSounds.ResolveDefaultFileName("connect", "connect.wav", cues) == variants[0],
            "with no pick in the profile, the FIRST variant must resolve");
        cues.Sounds["connect"] = variants[^1];
        Check(CueSounds.ResolveDefaultFileName("connect", "connect.wav", cues) == variants[^1],
            "a valid pick in the profile must be honoured");
        cues.Sounds["connect"] = "connect 999.wav";
        Check(CueSounds.ResolveDefaultFileName("connect", "connect.wav", cues) == variants[0],
            "a pick whose file is GONE must fall back to the first variant, not silence");
        return $"labels exact; {variants.Count} variants ordered + deduped; chosen-default honoured with fallback";
    }

    /// <summary>THE PERSISTENCE TRIPWIRE. A profile setting only survives save/load if it's wired through
    /// the settings cache (ApplyProfile + CopyTo) or read straight off a control by BuildCurrentProfile —
    /// three parallel lists that have silently drifted before. This test sets a distinctive value on EVERY
    /// public writable Profile property via reflection, pushes it through ApplyProfile → CopyTo, and
    /// requires each property to either round-trip or appear on the DECLARED list below with a reason.
    /// Add a Profile field without wiring it and this fails, naming the field. When that happens: wire it
    /// into RemSoundSettingsStore.ApplyProfile + CopyTo (and BuildCurrentProfile if control-driven), or
    /// consciously add it to the declared list with a reason. Do not just add it to the list to go green.</summary>
    private static string? ProfileDriftTripwire()
    {
        // Properties the STORE layer legitimately does not round-trip, each with why. Two kinds:
        // control-owned (BuildCurrentProfile reads the live control / form state instead — several of
        // those are pinned by the MainWindowProfileRoundTrip step) and legacy/vestigial (kept only so
        // old JSON deserialises; nothing should read them again).
        var declared = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Title"] = "profile identity — carried by ProfileStore/BuildCurrentProfile(title), not the cache",
            ["ReadOnly"] = "control-owned: File → Lock profile state, applied outside the settings cache",
            ["Password"] = "control-owned: held as plain text in the form, re-obfuscated on save",
            ["ReceiveAudioOn"] = "control-owned: main-window checkbox (pinned by MainWindowProfileRoundTrip)",
            ["SendAudioOn"] = "control-owned: main-window checkbox (pinned by MainWindowProfileRoundTrip)",
            ["Volume"] = "control-owned: volume slider (pinned by MainWindowProfileRoundTrip)",
            ["Muted"] = "control-owned: mute state (pinned by MainWindowProfileRoundTrip)",
            ["SelectedWasapiReceiveOutputs"] = "control-owned: device tick list",
            ["SelectedAsioReceiveOutputs"] = "control-owned: device tick list",
            ["SelectedWasapiSendOutputs"] = "control-owned: device tick list",
            ["SelectedWasapiSendInputs"] = "control-owned: device tick list",
            ["SelectedAsioSendInputs"] = "control-owned: device tick list",
            ["WasapiSendMode"] = "control-owned: send-mode listbox (pinned by MainWindowProfileRoundTrip)",
            ["SelectedSendApplications"] = "control-owned: app tick list (pinned by MainWindowProfileRoundTrip)",
            ["RememberedPeers"] = "control-owned: peers lists (global remembered store + ticks)",
            ["SelectedConnectedPeers"] = "control-owned: peers lists",
            ["RelayServer"] = "control-owned: the relay box (GatherRelayProfile / ApplyRelayProfile)",
            ["RelayConnectOnStart"] = "control-owned: whether the relay box is connected when the profile is saved",
            ["RelayTickedIds"] = "control-owned: the ticks in the relay's own peer list",
            ["RelayPairPartnerTicked"] = "control-owned: the phone-or-older-app row's tick in the relay's peer list (pinned by MainWindowProfileRoundTrip)",
            ["PeerShaping"] = "control-owned: pan/EQ editor state (pinned by MainWindowProfileRoundTrip)",
            ["EnableAllPeerShaping"] = "control-owned: shaping master switch (pinned by MainWindowProfileRoundTrip)",
            ["AudioPort"] = "DEAD FIELD: nothing reads it (the live port is the RemPacket constant). Wiring a custom-port UI to it requires adding real persistence first",
            ["SendAllApplications"] = "vestigial (send-all removed 2026-07-17); kept for old JSON only",
        };

        var store = new RemSoundSettingsStore("RemSound");
        var backup = new Profile();
        store.CopyTo(backup); // the cache is process-wide — snapshot it so this test doesn't pollute later steps
        try
        {
            var input = new Profile();
            var defaults = new Profile();
            var props = typeof(Profile).GetProperties()
                .Where(p => p.CanRead && p.CanWrite && p.GetSetMethod() is not null)
                .Where(p => !p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false).Any())
                .ToArray();

            foreach (var p in props) SetDistinctive(input, p);

            store.ApplyProfile(input);
            var output = new Profile();
            store.CopyTo(output);

            var opts = new System.Text.Json.JsonSerializerOptions();
            var failures = new List<string>();
            var roundTripped = 0;
            foreach (var p in props)
            {
                var inJson = System.Text.Json.JsonSerializer.Serialize(p.GetValue(input), p.PropertyType, opts);
                var outJson = System.Text.Json.JsonSerializer.Serialize(p.GetValue(output), p.PropertyType, opts);
                var survives = string.Equals(inJson, outJson, StringComparison.Ordinal);
                if (survives && p.GetValue(input) is not null
                    && string.Equals(inJson, System.Text.Json.JsonSerializer.Serialize(p.GetValue(defaults), p.PropertyType, opts), StringComparison.Ordinal))
                {
                    // The distinctive setter failed to move it off the default — the comparison proves
                    // nothing. Treat as a test bug, not coverage.
                    failures.Add($"{p.Name} (test could not set a distinctive value)");
                    continue;
                }
                if (survives) { roundTripped++; continue; }
                if (!declared.ContainsKey(p.Name))
                    failures.Add($"{p.Name} does NOT survive ApplyProfile→CopyTo and is not declared — wire it or declare it");
            }
            // The declared list must not rot either: every entry must name a real property.
            foreach (var name in declared.Keys)
                if (props.All(p => p.Name != name))
                    failures.Add($"declared entry '{name}' no longer matches any Profile property — remove it");

            Check(failures.Count == 0, string.Join("; ", failures));
            return $"{roundTripped} fields round-trip the settings cache; {declared.Count} declared control-owned/legacy; none undeclared";
        }
        finally { store.ApplyProfile(backup); }

        static void SetDistinctive(Profile target, System.Reflection.PropertyInfo p)
        {
            var t = p.PropertyType;
            object? v =
                p.Name == "WasapiSendMode" ? "applications" :
                p.Name == "CodecRaw" ? (int)AudioTransportCodec.Pcm : // a new profile is Opus since 2026-09-28
                p.Name == "OpusFrameSamplesPerChannel" ? 960 :
                p.Name == "SendRateRaw" ? (int)SendRate.Tight :
                t == typeof(bool) ? !(bool)p.GetValue(target)! :
                t == typeof(bool?) ? ((bool?)p.GetValue(target) is true ? false : true) :
                t == typeof(int) ? (int)p.GetValue(target)! + 3 :
                t == typeof(string) ? ((string?)p.GetValue(target) ?? "") + "-drift" :
                t == typeof(List<string>) ? new List<string> { "drift-a", "drift-b" } :
                t == typeof(Dictionary<string, string>) ? new Dictionary<string, string> { ["connect"] = @"C:\drift.wav" } :
                t == typeof(Dictionary<string, PeerShaping>) ? new Dictionary<string, PeerShaping> { ["drift-peer"] = new PeerShaping() } :
                t == typeof(RecordingSettings) ? new RecordingSettings { Source = RecordingSource.SentOnly } :
                t == typeof(PushToTalkSettings) ? new PushToTalkSettings { Enabled = true, Path = PushToTalkPath.Asio, LevelDb = -55,
                    DoubleTapSpeed = PushToTalkDoubleTapSpeed.Slow } :
                t == typeof(MetronomeSettings) ? new MetronomeSettings { Bpm = 97, BeatsPerBar = 7, BeatUnit = 8, Sound = "Rim", Volume = 33,
                    HearIn = MetronomeHearIn.Daw, IncludeInRecordings = true, WhenAsked = MetronomeMasterAnswer.AcceptAutomatically } :
                t == typeof(HotkeyRecord) ? new HotkeyRecord { Key = "F9", Control = true } :
                t == typeof(CueSettings) ? new CueSettings { KeyboardClicks = false, Enabled = { ["tab-switch"] = false },
                    CustomPaths = { ["startup"] = @"C:\drift.wav" }, Sounds = { ["connect"] = "connect 2.wav" } } :
                null;
            if (v is not null) p.SetValue(target, v);
            // A type with no rule here leaves the default in place; the caller then flags the
            // property as "test could not set a distinctive value" so the gap is visible, not silent.
        }
    }

    /// <summary>Multi-part PCM reassembly: on a lossy network a mis-assembly means audible corruption
    /// while packets still flow. Pins byte-exact in-order assembly, rejection of out-of-order/oversize/
    /// zero-part input, discard-counting of half-finished frames, and recovery after every failure.</summary>
    private static string? PcmReassembly()
    {
        var asm = new RemSound.Receiver.PcmFrameAssembler();
        var part0 = new byte[1440]; for (var i = 0; i < part0.Length; i++) part0[i] = (byte)i;
        var part1 = new byte[1440]; for (var i = 0; i < part1.Length; i++) part1[i] = (byte)(i + 7);

        Check(!asm.TryAssemble(part0, frameId: 1, partIndex: 0, totalParts: 2, out _), "part 0 alone must not complete a 2-part frame");
        Check(asm.TryAssemble(part1, 1, 1, 2, out var assembled), "part 1 must complete it");
        Check(assembled.Length == 2880 && assembled[..1440].SequenceEqual(part0) && assembled[1440..].SequenceEqual(part1),
            "the assembled frame must be both parts, byte-exact, in order");

        Check(!asm.TryAssemble(part1, 2, 1, 2, out _), "a part 1 whose part 0 was lost must be rejected");
        Check(asm.RejectionCount == 1, $"the lost-start rejection must be counted (got {asm.RejectionCount})");

        Check(!asm.TryAssemble(part0, 3, 0, 2, out _), "start frame 3");
        Check(!asm.TryAssemble(part0, 4, 0, 2, out _), "frame 4 starting before frame 3 finished must begin fresh");
        Check(asm.DiscardedPartialCount == 1, $"the half-finished frame 3 must be counted as discarded (got {asm.DiscardedPartialCount})");
        Check(asm.TryAssemble(part1, 4, 1, 2, out var after) && after.Length == 2880, "frame 4 must still assemble cleanly after the discard");

        Check(!asm.TryAssemble(part0, 5, 0, 0, out _), "totalParts=0 must be rejected");
        var huge = new byte[5000];
        Check(!asm.TryAssemble(huge, 6, 0, 2, out _), "start an oversize frame");
        Check(!asm.TryAssemble(huge, 6, 1, 2, out _), "a frame overflowing the assembly buffer must be rejected, not overrun");
        Check(asm.RejectionCount == 3, $"zero-part + overflow must be counted (got {asm.RejectionCount})");
        return "in-order byte-exact; loss/oversize/zero-part rejected + counted; recovers after every failure";
    }

    /// <summary>The receiver's allow-list is a SECURITY gate: a Format packet from a sender the user
    /// hasn't ticked must never open a session. Nothing previously asserted the gate end-to-end.</summary>
    private static string? ReceiverAllowGate()
    {
        using var receiver = new RemSound.Receiver.AudioReceiver();
        try { receiver.Start(FreeUdpPort()); }
        catch (Exception ex) { return Skip($"could not start receiver: {ex.Message}"); }
        receiver.SetOutputDevices(Array.Empty<string>()); // decode only — never render
        receiver.SetPlaybackEnabled(true); // the gate sits behind the playback switch; enable it so the gate is what's tested
        receiver.SetAllowedSenders(new[] { new IPEndPoint(IPAddress.Parse("10.9.8.7"), 47830) });

        var fmt = new AudioFormatInfo(48000, 2, 24, 1, 6, 48000 * 6);
        var packet = new byte[RemPacket.HeaderSize + 64];
        RemPacket.WriteHeader(packet, RemPacketType.Format, 1, 1);
        var payloadLen = RemPacket.WriteFormatPayload(packet.AsSpan(RemPacket.HeaderSize), fmt);
        var len = RemPacket.HeaderSize + payloadLen;

        receiver.InjectExternalPacket(packet, len, new IPEndPoint(IPAddress.Parse("10.1.2.3"), 5555));
        Check(receiver.PacketsRejectedNotAllowed == 1,
            "a Format packet from a non-allowed sender must be rejected and counted — never open a session");
        Check(receiver.LiveSessionCountForTest == 0, "and no session may exist for the stranger - the name of this step is \"no session\", so count them");

        // The allow-list matches by ADDRESS (source ports vary); an allowed sender must pass.
        receiver.InjectExternalPacket(packet, len, new IPEndPoint(IPAddress.Parse("10.9.8.7"), 61234));
        Check(receiver.PacketsRejectedNotAllowed == 1, "the allowed sender must not be counted as rejected");
        Check(receiver.LiveSessionCountForTest == 1, $"and the allowed sender must get a session - a gate that refused everyone would pass the counts above (sessions: {receiver.LiveSessionCountForTest})");
        return "stranger rejected + counted before any session; allowed address passes at any source port";
    }

    /// <summary>The receiver-side decrypt gate: audio encrypted with the WRONG password must come out as
    /// nothing (empty span → silence), never as garbage bytes that would play as noise. Also pins the
    /// no-key case (encryption is mandatory — keyless means everything drops).</summary>
    private static string? DecryptorWrongKey()
    {
        var keyA = RemSoundCrypto.DeriveKey("password-a");
        var keyB = RemSoundCrypto.DeriveKey("password-b");
        var clear = new byte[480];
        new Random(42).NextBytes(clear);
        var cipher = RemSoundCrypto.Encrypt(keyA, clear);

        using var dec = new RemSound.Receiver.AudioDecryptor();
        Check(!dec.HasKey && dec.TryDecrypt(cipher).IsEmpty, "with no key set, everything must drop (encryption is mandatory)");
        dec.EnsureKey(keyB);
        Check(dec.TryDecrypt(cipher).IsEmpty, "wrong-password ciphertext must yield EMPTY (silence), never garbage");
        dec.EnsureKey(keyA);
        Check(dec.TryDecrypt(cipher).SequenceEqual(clear), "the right key must round-trip the audio exactly");
        return "no key → drop; wrong key → silence not noise; right key → byte-exact";
    }

    /// <summary>The heartbeat is what decides Healthy/Unreachable for every peer — app AND service stop
    /// sending to peers it calls dead. Pins the payload wire format and the ping→pong echo: the pong must
    /// return to the SOURCE endpoint carrying the originator's tick unchanged (RTT is computed from it).</summary>
    private static string? HeartbeatEcho()
    {
        Span<byte> pay = stackalloc byte[RemPacket.HeartbeatPayloadSize];
        RemPacket.WriteHeartbeatPayload(pay, HeartbeatKind.Ping, 123_456_789L);
        Check(RemPacket.TryReadHeartbeat(pay, out var k, out var t) && k == HeartbeatKind.Ping && t == 123_456_789L,
            "the heartbeat payload must round-trip kind + originator tick");

        using var hb = new HeartbeatService();
        byte[]? sent = null;
        IPEndPoint? sentTo = null;
        hb.SendTransport = (buf, len, ep) => { sent = buf.AsSpan(0, len).ToArray(); sentTo = ep; return true; };

        var ping = new byte[RemPacket.HeaderSize + RemPacket.HeartbeatPayloadSize];
        RemPacket.WriteHeader(ping, RemPacketType.Heartbeat, 0xFFFF, 9);
        RemPacket.WriteHeartbeatPayload(ping.AsSpan(RemPacket.HeaderSize), HeartbeatKind.Ping, 42_000L);
        var from = new IPEndPoint(IPAddress.Loopback, 51515);
        hb.HandleInjectedPacket(ping, ping.Length, from);

        Check(sent is not null && Equals(sentTo, from), "a ping must produce a pong back to the SOURCE endpoint");
        Check(RemPacket.TryReadHeader(sent, out var ht, out _, out _) && ht == RemPacketType.Heartbeat, "the reply must be a heartbeat packet");
        Check(RemPacket.TryReadHeartbeat(sent.AsSpan(RemPacket.HeaderSize), out var hk, out var ot)
              && hk == HeartbeatKind.Pong && ot == 42_000L,
            "the pong must echo the originator's tick UNCHANGED — RTT (and so peer health) is computed from it");

        // The Healthy → Stale → Unreachable windows, against a CONTROLLED clock (the real derivation via
        // the seam). These are the numbers every peer's armed/pruned state hangs off — app and service.
        var ep = new IPEndPoint(IPAddress.Parse("10.5.5.5"), 47830);
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        PeerHealthState At(double secondsSincePong) =>
            HeartbeatService.SnapshotHealthForTest(ep, now.AddSeconds(-secondsSincePong), now.AddSeconds(-60), 5, now).State;
        // The three numbers only mean anything TOGETHER. A ping every second against a 2-second
        // healthy window leaves one whole missed reply of slack; stretch the interval past the
        // window and every peer alive flaps Healthy → Stale → Healthy forever, because the next
        // ping simply has not been sent yet. Each constant was pinned on its own; the relationship
        // between them was not, and raising the interval to 30 seconds left the gate green
        // (2026-08-24).
        Check(HeartbeatService.PingInterval == TimeSpan.FromSeconds(1),
            $"peers are pinged once a second (got {HeartbeatService.PingInterval.TotalSeconds}s)");
        Check(HeartbeatService.PingInterval * 2 <= HeartbeatService.HealthyWindow,
            $"the ping interval ({HeartbeatService.PingInterval.TotalSeconds}s) must leave room for a missed reply inside "
            + $"the healthy window ({HeartbeatService.HealthyWindow.TotalSeconds}s) — any wider and a perfectly healthy "
            + "peer reads Stale simply because the next ping has not gone out yet");
        Check(HeartbeatService.HealthyWindow < HeartbeatService.UnreachableWindow,
            "healthy must be a shorter window than unreachable, or a peer can never be merely stale");

        Check(At(1) == PeerHealthState.Healthy, "a pong 1s ago must read Healthy (window 2s)");
        Check(At(3) == PeerHealthState.Stale, "a pong 3s ago must read Stale (2s–5s)");
        Check(At(6) == PeerHealthState.Unreachable, "a pong 6s ago must read Unreachable (>5s)");
        Check(HeartbeatService.SnapshotHealthForTest(ep, null, now.AddSeconds(-1), null, now).State == PeerHealthState.Unknown,
            "never-answered but only just pinged must read Unknown (pending), not dead");
        Check(HeartbeatService.SnapshotHealthForTest(ep, null, now.AddSeconds(-10), null, now).State == PeerHealthState.Unreachable,
            "never-answered after sustained pinging must read Unreachable");

        // The WORDS, not just the states. This string goes into the main status label — which is read
        // aloud — and into the diagnostics report. A healthy peer formatted as "pending" tells Ed his
        // link is broken when it is fine, and nothing on screen would contradict it. Only the states
        // were pinned until 2026-08-24; the formatting could say anything.
        string Summary(double secondsSincePong, int? rtt) =>
            HeartbeatService.FormatPeer(HeartbeatService.SnapshotHealthForTest(ep, now.AddSeconds(-secondsSincePong), now.AddSeconds(-60), rtt, now));
        Check(Summary(1, 24) == "10.5.5.5: 24ms",
            $"a healthy peer must read as its address and its round-trip time — got \"{Summary(1, 24)}\"");
        Check(Summary(3, 24) == "10.5.5.5: stale 3.0s",
            $"a stale peer must SAY stale, with how long it has been quiet — got \"{Summary(3, 24)}\"");
        Check(Summary(6, 24) == "10.5.5.5: unreachable 6.0s",
            $"an unreachable peer must SAY unreachable, with how long — got \"{Summary(6, 24)}\"");
        Check(HeartbeatService.FormatPeer(HeartbeatService.SnapshotHealthForTest(ep, null, now.AddSeconds(-1), null, now)) == "10.5.5.5: pending",
            "a peer that has not answered yet must read pending, not a number it does not have");

        return "payload round-trips; pong echoes tick to source; health windows exact (2s/5s, pending honoured); "
             + "and the summary the status line reads aloud names the state and the figure for each";
    }

    /// <summary>The SPSC ring buffer is the heart of every audio path (capture mix + playout), and until
    /// now nothing asserted its BYTES were right — only that packets flowed. Pins: wrap-around
    /// correctness, overflow dropping the OLDEST bytes, trim/drop semantics, silence-fill on underrun,
    /// and exact drop/underrun counters.</summary>
    private static string? RingBufferIntegrity()
    {
        var ring = new AudioRingBuffer(100);
        Check(ring.CapacityBytes == 128, $"capacity must round up to a power of two (got {ring.CapacityBytes})");

        // Two passes: the second crosses the physical wrap point of the 128-byte ring.
        var src = new byte[100];
        for (var i = 0; i < src.Length; i++) src[i] = (byte)i;
        var dst = new byte[100];
        for (var pass = 0; pass < 2; pass++)
        {
            ring.Write(src);
            Check(ring.BufferedBytes == 100, "buffered count must match what was written");
            var got = ring.Read(dst);
            Check(got == 100 && dst.AsSpan().SequenceEqual(src), $"pass {pass}: bytes must read back exact and in order across the wrap");
        }
        Check(ring.DropCount == 0 && ring.UnderrunCount == 0, "clean traffic must not count drops or underruns");

        // Overflow drops the OLDEST: fill with A, push 64 B — read must be the surviving A then the B.
        var a = new byte[128]; Array.Fill(a, (byte)'A');
        var b = new byte[64]; Array.Fill(b, (byte)'B');
        ring.Write(a);
        ring.Write(b);
        var full = new byte[128];
        ring.Read(full);
        Check(full.AsSpan(0, 64).IndexOfAnyExcept((byte)'A') < 0 && full.AsSpan(64).IndexOfAnyExcept((byte)'B') < 0,
            "overflow must drop the oldest bytes and keep arrival order");
        Check(ring.DropCount == 64, $"the 64 displaced bytes must count as drops (got {ring.DropCount})");

        // Underrun: shortfall is silence-filled and counted once; return value is only the real bytes.
        var few = new byte[10]; Array.Fill(few, (byte)7);
        ring.Write(few);
        var want20 = new byte[20]; Array.Fill(want20, (byte)0xEE);
        var read = ring.Read(want20);
        Check(read == 10, "the return value must be only the real bytes");
        Check(want20.AsSpan(0, 10).IndexOfAnyExcept((byte)7) < 0 && want20.AsSpan(10).IndexOfAnyExcept((byte)0) < 0,
            "the shortfall must be filled with silence (zeros)");
        Check(ring.UnderrunCount == 1, $"the shortfall must count exactly one underrun (got {ring.UnderrunCount})");

        // DropOldest (consumer side) and TrimFromProducer (producer side) both discard the OLDEST bytes.
        ring.Write(src);
        // COUNT as well as content. Only the content was checked until 2026-08-24, so deleting the
        // counter from DropOldest left this test green — and DropOldest is the click-trim and
        // drain-on-slider-move path, whose drops roll up through SessionPlayout.DropCount into
        // AggregateDrops and the diagnostics log. An uncounted drop there means audio is thrown
        // away and the log reports none: Ed hears a dropout, the log says the buffer is fine, and
        // the log wins the argument it should have lost.
        var dropsBeforeDropOldest = ring.DropCount;
        ring.DropOldest(5);
        Check(ring.DropCount == dropsBeforeDropOldest + 5,
            $"DropOldest must COUNT what it discarded (expected {dropsBeforeDropOldest + 5}, got {ring.DropCount})");
        var after = new byte[95];
        ring.Read(after);
        Check(after[0] == 5 && after[94] == 99, "DropOldest must discard from the head (oldest)");

        // Asked for more than it holds, it drops what it has and counts exactly that — over-counting
        // would inflate the diagnostics just as badly as under-counting hides them.
        ring.Write(src);
        var dropsBeforeOverAsk = ring.DropCount;
        ring.DropOldest(1000);
        Check(ring.BufferedBytes == 0, "DropOldest asked for more than is buffered must empty the ring");
        Check(ring.DropCount == dropsBeforeOverAsk + 100,
            $"it must count only the {100} bytes actually there, not the {1000} asked for (got {ring.DropCount - dropsBeforeOverAsk})");
        ring.DropOldest(10);
        Check(ring.DropCount == dropsBeforeOverAsk + 100, "dropping from an empty ring must count nothing");
        ring.Write(src);
        var trimmed = ring.TrimFromProducer(30);
        Check(trimmed == 70 && ring.BufferedBytes == 30, "TrimFromProducer must report and keep exact counts");
        var last30 = new byte[30];
        ring.Read(last30);
        Check(last30[0] == 70 && last30[29] == 99, "the trim must keep the NEWEST bytes");

        // A write bigger than the whole ring keeps only the newest capacity's worth (documented degrade).
        var big = new byte[300];
        for (var i = 0; i < big.Length; i++) big[i] = (byte)(i & 0xFF);
        ring.Write(big);
        Check(ring.BufferedBytes == 128, "an oversized write must degrade to the newest capacity's worth");
        var tail128 = new byte[128];
        ring.Read(tail128);
        Check(tail128.AsSpan().SequenceEqual(big.AsSpan(300 - 128)), "the oversized write must keep the NEWEST bytes");
        return "wrap-correct; overflow/trim drop oldest; underrun silence-fills; counters exact";
    }

    /// <summary>The 24-bit wire codec: a sign-extension bug here distorts every PCM stream while packets
    /// still flow, so the flow tests can't see it. Pins ±1-LSB round-trip accuracy including negatives,
    /// sign preservation, and clamping (never wrapping) of over-range samples.</summary>
    private static string? Pcm24RoundTrip()
    {
        var lsb = 1f / 8388607f;
        var src = new[] { -1f, -0.5f, -0.001f, -2 * lsb, 0f, 2 * lsb, 0.001f, 0.25f, 0.5f, 0.99999f, 1f };
        var bytes = new byte[src.Length * 3];
        PcmPack.FloatToInt24LE(src, bytes);
        var back = new float[src.Length];
        PcmPack.Int24LEToFloat(bytes, back);
        for (var i = 0; i < src.Length; i++)
        {
            var err = Math.Abs(back[i] - src[i]);
            Check(err <= 1.5f * lsb, $"sample {src[i]} must round-trip within ~1 LSB (error {err})");
            Check(Math.Sign(back[i]) == Math.Sign(src[i]) || Math.Abs(src[i]) <= lsb,
                $"the SIGN of {src[i]} must survive the pack/unpack");
        }
        var loud = new[] { 2f, -2f };
        var loudBytes = new byte[6];
        PcmPack.FloatToInt24LE(loud, loudBytes);
        var loudBack = new float[2];
        PcmPack.Int24LEToFloat(loudBytes, loudBack);
        Check(Math.Abs(loudBack[0] - 1f) < 1e-6f && Math.Abs(loudBack[1] + 1f) < 1e-6f,
            "over-range samples must CLAMP to ±1, never wrap");
        return "±1-LSB accuracy incl. negatives; sign preserved; over-range clamps";
    }

    /// <summary>The updater lists ALL GitHub releases in a repo that also hosts the relay's server-v*
    /// releases. Tag filtering and NUMERIC version ordering are what stop a wrong-version (or downgrade)
    /// auto-update; neither had a test.</summary>
    private static string? UpdaterTagFiltering()
    {
        Check(!RemSoundUpdater.IsClientReleaseTag("server-v2.4"), "relay tags must be rejected (same repo)");
        Check(!RemSoundUpdater.IsClientReleaseTag(null) && !RemSoundUpdater.IsClientReleaseTag("")
              && !RemSoundUpdater.IsClientReleaseTag("latest"), "junk tags must be rejected");
        Check(RemSoundUpdater.IsClientReleaseTag("v1.6") && RemSoundUpdater.IsClientReleaseTag("5.4")
              && RemSoundUpdater.IsClientReleaseTag("V5.10.2"), "client tags must be accepted");
        Check(RemSoundUpdater.ParseTag("v5.10") > RemSoundUpdater.ParseTag("v5.9"),
            "v5.10 must order ABOVE v5.9 (numeric, not string, comparison)");
        Check(RemSoundUpdater.ParseTag("v5.4") == new Version(5, 4, 0), "two-part tags must fill the third part with 0");
        Check(RemSoundUpdater.ParseTag("v5.4.1-beta+x") == new Version(5, 4, 1), "suffixes must not break parsing");
        Check(RemSoundUpdater.ParseTag("server-v2.3") == new Version(0, 0, 3),
            "a relay tag mis-parses as 0.0.3 — pinned as documentation of WHY IsClientReleaseTag must filter first");
        return "server-v* rejected, client tags accepted, v5.10 > v5.9, suffixes tolerated";
    }

    /// <summary>The CGNAT check decides whether UPnP success is reported as 'mapped' or 'mapped but
    /// unreachable from the internet'. Pins the RFC 6598 boundaries exactly.</summary>
    private static string? CgnatDetection()
    {
        Check(RouterPortMapper.IsCgnatAddress(IPAddress.Parse("100.64.0.1")), "bottom of 100.64.0.0/10 must detect");
        Check(RouterPortMapper.IsCgnatAddress(IPAddress.Parse("100.127.255.254")), "top of the range must detect");
        Check(!RouterPortMapper.IsCgnatAddress(IPAddress.Parse("100.63.255.255")), "just below the range must not");
        Check(!RouterPortMapper.IsCgnatAddress(IPAddress.Parse("100.128.0.1")), "just above the range must not");
        Check(!RouterPortMapper.IsCgnatAddress(IPAddress.Parse("192.168.1.1")), "private LAN space must not");
        Check(!RouterPortMapper.IsCgnatAddress(IPAddress.Parse("2001:db8::1")), "IPv6 is out of scope");
        return "RFC 6598 boundaries exact; private/IPv6 excluded";
    }

    /// <summary>
    /// QoS attach runs on every sender start. Whether prioritisation is actually GRANTED varies by
    /// machine — qwave.dll can be absent, the QoS service disabled — so the grant itself cannot be
    /// asserted. Everything around it can, and that is where the damage would be.
    ///
    /// <para>This used to be a pure smoke test: call TryAttach, accept true or false, return. Both
    /// answers passed, so it could not fail for any reason short of a throw, and it executed no
    /// assertion at all (found 2026-08-24 by the assertion-counter guard). What it now pins is the
    /// promise the class actually makes: <em>the socket keeps working either way</em>.</para>
    ///
    /// <list type="bullet">
    ///   <item>The socket still carries datagrams AFTER attach — the failure path claims to leave it
    ///         untouched, so prove it does.</item>
    ///   <item>And after Dispose — detaching a flow must not take our socket down with it.</item>
    ///   <item>Attach always SAYS what it did. A silent attach means a user's log can never answer
    ///         "is QoS on for me?", which is the only reason the diagnostic callback exists.</item>
    ///   <item>Dispose really resets it: a second attach re-runs rather than short-circuiting on
    ///         stale state. Drop the reset in Dispose and the second call returns a cheerful true
    ///         with no flow behind it — unprioritised audio, reported as prioritised.</item>
    /// </list>
    /// </summary>
    private static string? NetworkPrioritySmoke()
    {
        using var sender = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.ReceiveTimeout = 2000;
        var to = (IPEndPoint)listener.LocalEndPoint!;

        // Does a datagram still get through? This is the whole promise of the failure path.
        bool Carries(byte marker)
        {
            var payload = new byte[] { 0x52, 0x53, 0x51, 0x6F, 0x53, marker };
            sender.SendTo(payload, to);
            var buf = new byte[64];
            System.Net.EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                var n = listener.ReceiveFrom(buf, ref from);
                return n == payload.Length && buf.AsSpan(0, n).SequenceEqual(payload);
            }
            catch (System.Net.Sockets.SocketException) { return false; }
        }

        Check(Carries(0), "the test's own socket pair must carry a datagram before QoS is involved, or nothing below means anything");

        var np = new NetworkPriority();
        try
        {
            var first = new List<string>();
            var attached = np.TryAttach(sender, first.Add);
            Check(first.Count > 0,
                "attach must report what it did through its diagnostic callback — a silent attach leaves a user's log "
                + "unable to answer 'is QoS on for me?', which is the only reason that callback exists");
            Check(first.TrueForAll(m => m.Contains("qwave", StringComparison.OrdinalIgnoreCase)),
                $"every QoS diagnostic must name qwave so it is findable in a log: {string.Join(" | ", first)}");
            Check(Carries(1),
                $"the socket must still carry audio after a QoS attach reported {attached} — the failure path promises "
                + "the socket is left untouched, and the success path must not disturb it either");

            // Attaching twice must not double up: the second call short-circuits on the already-attached
            // socket, so it says nothing new.
            var second = new List<string>();
            np.TryAttach(sender, second.Add);
            if (attached) Check(second.Count == 0, "a repeat attach on an already-attached socket must be a silent no-op, not a second flow");

            np.Dispose();
            Check(Carries(2), "Dispose detaches the QoS flow — it must not take the socket down with it");

            // Dispose must really reset. If it left attachedSocket set, this call returns true
            // immediately and says nothing, and the audio would run unprioritised while the code
            // believed otherwise.
            var third = new List<string>();
            np.TryAttach(sender, third.Add);
            Check(third.Count > 0,
                "after Dispose, attaching again must genuinely re-run (and so report) — a Dispose that fails to clear "
                + "its state makes the next attach a silent no-op that claims success with no flow behind it");

            np.Dispose();
            np.Dispose();   // idempotent: shutdown runs this on a path that may already have run
            Check(Carries(3), "a double Dispose must still leave the socket working");

            return $"attach reported {attached} (qWave availability varies, so the grant itself is not asserted); "
                 + "the socket carries audio before, during and after; attach always reports; Dispose resets and is idempotent";
        }
        finally { np.Dispose(); }
    }

    /// <summary>The no-UAC restart used after a service-profile save (TryRestartNoAdmin) must FAIL SAFE:
    /// against a service that doesn't exist it returns false, promptly, and never throws — that false is
    /// what routes the caller onto the elevated fallback. (The success path needs the real installed
    /// service + granted rights, so it's covered by hand-testing, not the gate.)</summary>
    private static string? ServiceRestartNoAdminFailsSafe()
    {
        var sw = Stopwatch.StartNew();
        var ok = ServiceControl.TryRestartNoAdmin("RemSoundSelfTestNoSuchService");
        sw.Stop();
        Check(!ok, "restarting a non-existent service must report false, not throw");
        Check(sw.ElapsedMilliseconds < 5000, $"the failure must be prompt (took {sw.ElapsedMilliseconds} ms)");
        return $"missing service → false in {sw.ElapsedMilliseconds} ms, no throw";
    }

    /// <summary>Reproduces the install-hang condition and proves it's fixed: a child that floods BOTH
    /// stdout and stderr far past the ~4 KB pipe buffer (a big directory listing plus a failing dir). The
    /// old "read stderr to end, then stdout" order deadlocked exactly here (icacls /T over the 100-file
    /// service bin); RunProcessCaptured drains both pipes concurrently and must return promptly, in full.</summary>
    private static string? ServiceProcessCaptureNoDeadlock()
    {
        var r = ServiceControl.RunProcessCaptured("cmd.exe",
            "/c dir \"%SystemRoot%\\System32\" & dir \"%SystemRoot%\\__no_such_dir_remsound_test__\"", 20000);
        Check(r.Started, "the test child process must launch");
        Check(r.Exited, "RunProcessCaptured must NOT hang on a child whose output overflows the pipe buffer");
        Check(r.StdOut.Length > 4096, $"the full flooded stdout must be captured, past the pipe buffer (got {r.StdOut.Length} bytes)");
        return $"drained {r.StdOut.Length} bytes stdout + {r.StdErr.Length} stderr concurrently, no deadlock";
    }

    /// <summary>The service must configure the sender EXACTLY like the main app: derive both the audio key
    /// AND the fingerprint from the password (a missing fingerprint gets the encrypted stream rejected at
    /// the peer), and apply the send-rate-adjusted Opus frame (the "Small" rate halves it). Guards the
    /// divergences found auditing the service against the main app.</summary>
    private static string? ServiceSenderParity()
    {
        // The profile deliberately carries the WRONG audio transport (raw PCM, broadcast frame, Standard
        // rate) to prove the service IGNORES it and forces its known-good live config (Opus, 2.5 ms frame,
        // Small packets, lock-to-clock) — the fix for the crackly-service report (Ed, 2026-07-17).
        var profile = new Profile
        {
            Title = "parity",
            Codec = AudioTransportCodec.Pcm,
            OpusFrameSamplesPerChannel = 960,
            SendRate = SendRate.Standard,
            TightLatencyMode = false,
            WasapiSendMode = "devices",
        };
        profile.SelectedWasapiSendOutputs.Add("fake-device-id");     // a source so ApplyProfile proceeds
        profile.SelectedConnectedPeers.Add("127.0.0.1:47999");
        const string pw = "hunter2horse42stable"; // must pass the 5.6 strength rule or ForPlainPassword refuses it
        profile.Password = RemSoundCrypto.Obfuscate(pw);

        // A spare port for the service's network presence: RemSound's own (47830) may be the real service's, on this machine.
        var restorePresencePort = ServiceSendHost.PresencePortForTest;
        ServiceSendHost.PresencePortForTest = FreeUdpPort();
        using var restorePort = new Disposer(() => ServiceSendHost.PresencePortForTest = restorePresencePort);
        using var host = new ServiceSendHost(() => profile);
        // ApplyProfile sets the sender's crypto + codec BEFORE it opens the (fake) device; a device-open
        // failure is now swallowed inside ApplyProfile, so this returns and the config is readable.
        host.ApplyProfile(profile);
        var cfg = host.SenderConfigForTest;

        Check(cfg.Key is { Length: > 0 } && cfg.Key.SequenceEqual(RemSoundCrypto.DeriveKey(pw)),
            "the service must set the audio key = DeriveKey(password)");
        Check(cfg.Fingerprint is { Length: > 0 } && cfg.Fingerprint.SequenceEqual(RemSoundCrypto.Fingerprint(pw)),
            "the service must set the audio FINGERPRINT = Fingerprint(password), or the peer rejects the stream");
        Check(cfg.Codec == AudioTransportCodec.Opus,
            $"the service must FORCE Opus regardless of the profile codec (got {cfg.Codec})");
        Check(cfg.Frame == 120,
            $"the service must force the 2.5 ms live Opus frame (120 samples), regardless of the profile (got {cfg.Frame})");
        Check(cfg.PcmFrame == 120,
            $"the service must force Small packets (the Tight send rate), regardless of the profile's Standard (PCM frame {cfg.PcmFrame})");
        Check(cfg.TightLatency, "the service must lock to the audio clock, though the profile says not to");
        // Whatever the profile holds for lock-to-clock: the service dialog stores no such choice (absorbed from the old
        // "service dialog stores nothing for lock to audio clock" source check, 2026-09-28) and the service ignores it.
        profile.TightLatencyMode = true;
        host.ApplyProfile(profile);
        Check(host.SenderConfigForTest.TightLatency && host.SenderConfigForTest.PcmFrame == 120,
            "and with the profile saying yes to lock-to-clock, the same: the service decides, not the profile");

        // Applications-mode parity with the main app: specific apps only. Even with the legacy
        // SendAllApplications flag set true, the service must NOT emit a whole-system "all applications"
        // loopback spec — it must build one process-loopback spec per ticked app. (Guards the drift where
        // the service kept the removed "send all applications" checkbox + code path — Ed, 2026-07-17.)
        if (RemSound.Sender.ProcessLoopbackCapture.IsSupported)
        {
            var appsProfile = new Profile { WasapiSendMode = "applications", SendAllApplications = true };
            appsProfile.SelectedSendApplications.Add("nonexistent-proc-for-test");
            appsProfile.SelectedWasapiSendInputs.Add("some-mic-id");   // legacy input selection must be ignored
            var appSpecs = ServiceSendHost.BuildSendSpecs(appsProfile);
            Check(!appSpecs.Any(s => s.Kind == CaptureKind.Loopback),
                "applications mode must NOT produce a whole-system loopback spec, even with SendAllApplications=true");
            Check(appSpecs.All(s => s.Kind == CaptureKind.ProcessLoopback),
                "the service builds only per-application specs — no whole-system loopback, and no WASAPI inputs");
            Check(!appSpecs.Any(s => s.Kind == CaptureKind.Input),
                "the service must never send WASAPI inputs, even if a legacy profile still lists one");
        }
        return "service forces Opus, the 2.5 ms frame, Small packets and lock-to-clock whatever the profile says; apps mode is specific-apps-only; crypto matches";
    }

    /// <summary>The lock-screen service's app-yield token: while a hold is active the service must see an
    /// interactive app present; once released (or on crash — the OS frees the mutex) it must see none.
    /// Uses a unique token name so the test is immune to a real RemSound running alongside the gate.</summary>
    private static string? ServiceInteractivePresence()
    {
        var name = @"Global\RemSound.Interactive.selftest." + Guid.NewGuid().ToString("N");
        Check(!InteractivePresence.IsInteractiveAppRunning(name), "no app should be seen before any hold");
        using (var hold = InteractivePresence.AcquireHold(name))
        {
            Check(hold is not null, "AcquireHold should succeed");
            Check(InteractivePresence.IsInteractiveAppRunning(name), "an app must be seen while the hold is active");
            // A second, independent check must also see it (the service polls repeatedly).
            Check(InteractivePresence.IsInteractiveAppRunning(name), "repeated checks must stay consistent while held");
        }
        var released = false;
        for (var i = 0; i < 40 && !released; i++)
        {
            if (!InteractivePresence.IsInteractiveAppRunning(name)) released = true; else Thread.Sleep(25);
        }
        Check(released, "no app should be seen after the hold is released");

        // ---- The half this test was missing until 2026-08-24 ------------------------------------
        // Everything above runs against a GUID token, which proves the MECHANISM and nothing about
        // the PRODUCTION token. Breaking the real IsInteractiveAppRunning() left this step green.
        // The app holds one name and the service watches another; if those two ever drift apart the
        // service simply never yields — it keeps streaming while Ed's app is open, with no error
        // anywhere to say so.
        //
        // The production token is deliberately NOT acquired here: a real app may be holding it, and
        // taking it would suspend a live service mid-stream. Instead read the name the production
        // path uses and prove the no-argument entry point answers for exactly that name.
        var mutexNameField = Require(
            typeof(InteractivePresence).GetField("MutexName",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static),
            "InteractivePresence.MutexName not found — the app/service name agreement cannot be checked");
        var production = Require(mutexNameField.GetValue(null) as string, "the production token name must be a string");

        Check(production.StartsWith(@"Global\", StringComparison.Ordinal),
            $"the token must live in the Global namespace or the service (session 0) can never see the app's hold — got \"{production}\"");

        // The comparison has to be made in the state where it DISCRIMINATES. Comparing the two entry
        // points while nothing holds the token compares false against false, which a drifted name
        // passes just as happily — the two-zeroes trap, caught here on the first attempt at this
        // check. So the agreement is asserted while the token is genuinely HELD.
        string agreement;
        if (InteractivePresence.IsInteractiveAppRunning(production))
        {
            // A real RemSound is running on this machine and holding it. That is the live handshake,
            // and it is a stronger witness than anything this test could stage.
            Check(InteractivePresence.IsInteractiveAppRunning(),
                "a real RemSound is holding the production token, but the no-argument IsInteractiveAppRunning — the one "
                + "the SERVICE calls — cannot see it. The names have drifted, so the service will never yield and will "
                + "keep streaming over the running app");
            agreement = $"a live app is holding {production} and the service's own entry point sees it";
        }
        else
        {
            // NOT the production token: taking it, even for a moment, pauses an installed service's stream (found
            // 2026-09-24). Both no-argument entry points read one overridable name instead, so pointing that at a token
            // of the test's own proves they agree - an entry point that hard-coded another name would ignore it.
            var own = @"Global\RemSound.Interactive.selftest.entry." + Guid.NewGuid().ToString("N");
            InteractivePresence.NameOverrideForTest = own;
            try
            {
                using (var appHold = InteractivePresence.AcquireHold())       // the APP's entry point
                {
                    Check(appHold is not null, "AcquireHold() must take its token when nothing else holds it");
                    Check(InteractivePresence.IsInteractiveAppRunning(),         // the SERVICE's entry point
                        "a hold taken through AcquireHold() (what the APP calls) must be visible to IsInteractiveAppRunning() "
                        + "(what the SERVICE calls). If those two names drift the service never yields and keeps streaming over "
                        + "a running app — with nothing anywhere to say so");
                    Check(InteractivePresence.IsInteractiveAppRunning(own), "and it must be that one token that is held");
                }
            }
            finally { InteractivePresence.NameOverrideForTest = null; }
            agreement = $"AcquireHold() and IsInteractiveAppRunning() both reach the one name {production} is read from, proved on a token of the test's own";
        }

        return $"held → present; released → absent; {agreement}";
    }

    /// <summary>End-to-end proof of the send-only service host, headless (no window, no message pump):
    /// a temp send-only profile streams a captured device to a local receiver over loopback. Drives the
    /// real yield mechanism — ApplyProfile streams, Suspend stops, Resume re-reads and streams again —
    /// and then the RunLoop against the presence token: holding the token suspends the host, releasing it
    /// resumes. SKIPs on a box with no capturable output device.</summary>
    private static string? ServiceSendHostStream()
    {
        const int port = 47846;
        string? deviceId;
        try { deviceId = AudioDeviceCatalog.LoadOutputs().FirstOrDefault(o => o.DeviceId is not null)?.DeviceId; }
        catch (Exception ex) { return Skip("could not enumerate outputs: " + ex.Message); }
        if (deviceId is null) return Skip("no usable output device to capture from");

        // Unit-level checks first (no hardware): spec + endpoint building from a profile.
        var probe = new Profile { WasapiSendMode = "devices" };
        probe.SelectedWasapiSendOutputs.Add("dev-a");
        probe.SelectedConnectedPeers.Add("127.0.0.1:47846");
        probe.SelectedConnectedPeers.Add("10.0.0.9");          // no explicit port → the standard peer port
        probe.SelectedConnectedPeers.Add("bad::garbage::host");
        Check(ServiceSendHost.BuildSendSpecs(probe).Any(s => s.DeviceId == "dev-a" && s.Kind == CaptureKind.Loopback),
            "a WASAPI send output must become a loopback spec");
        var eps = ServiceSendHost.BuildEndpoints(probe);
        Check(eps.Any(e => e.Address.ToString() == "127.0.0.1" && e.Port == 47846), "a host:port peer must resolve to an endpoint");
        Check(eps.Any(e => e.Address.ToString() == "10.0.0.9" && e.Port == RemPacket.DefaultPeerDialPort),
            "a peer with no port must use the standard peer port (not the local audio port) — same as the main app");

        using var receiver = new AudioReceiver();
        try { receiver.Start(port); }
        catch (Exception ex) { return Skip($"could not bind test port {port}: {ex.Message}"); }
        receiver.SetOutputDevices(Array.Empty<string>()); // decode only — never make a sound
        receiver.SetPlaybackEnabled(true);
        // A password, as every real service profile has: with none, the host sent format packets only and "packets must
        // flow" passed on those while not one sample of audio crossed (found 2026-09-24).
        const string servicePassword = "selftest-service-password";
        var (serviceKey, serviceFingerprint) = RemSoundCrypto.ForPlainPassword(servicePassword);
        receiver.AudioKey = serviceKey;
        receiver.AudioFingerprint = serviceFingerprint;

        var profile = new Profile
        {
            Title = "selftest-service",
            WasapiSendMode = "devices",
            Codec = AudioTransportCodec.Pcm,
            Password = RemSoundCrypto.Obfuscate(servicePassword),
        };
        profile.SelectedWasapiSendOutputs.Add(deviceId);
        profile.SelectedConnectedPeers.Add($"127.0.0.1:{port}");

        // Never the real well-known port: with RemSound open that bind failed silently and the step still passed; with it
        // closed, the test's service sat on 47830.
        var previousPresencePort = ServiceSendHost.PresencePortForTest;
        var ownPresencePort = FreeUdpPort();
        ServiceSendHost.PresencePortForTest = ownPresencePort;
        try
        {
        using var host = new ServiceSendHost(() => profile);

        Check(host.ApplyProfile(profile), "ApplyProfile should start streaming");
        Check(host.IsSending, "host should report sending after ApplyProfile");
        Check(host.IsNetworkPresenceUpForTest, "the network presence must come up with streaming (discoverable + reachable)");
        Check(host.IsNetworkListenerBoundForTest,
            "and its listener must really be bound - 'up' alone is only 'Start ran', true even when the port was taken");
        bool PortFree(int p) { try { using var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Any, p)); return true; } catch { return false; } }
        Check(!PortFree(ownPresencePort), $"and bound on the test's own port {ownPresencePort}, never the well-known one");
        // Waiting for the audio itself, not a fixed half second (the review, 2026-09-28).
        WaitFor(() => receiver.AudioBytesDecodedForTest > 0, TimeSpan.FromSeconds(3));
        var afterStart = receiver.PacketsReceived;
        Check(afterStart > 0, $"packets must flow from the service host (got {afterStart})");
        Check(receiver.AudioBytesDecodedForTest > 0,
            $"and they must carry AUDIO the receiver decodes, not format packets alone ({afterStart} packets, nothing decoded)");

        host.Suspend();
        Check(!host.IsSending, "host should report not sending after Suspend");
        Check(!host.IsNetworkPresenceUpForTest, "the network presence must drop to a shell on Suspend (nothing left on the network for the app to fight)");
        Thread.Sleep(100);   // anything already on its way lands
        var atSuspend = receiver.PacketsReceived;
        Thread.Sleep(250);   // a window in which nothing may arrive: a sender still running sends ~50 packets in it
        Check(receiver.PacketsReceived == atSuspend, "no packets must flow while suspended");

        var decodedAtSuspend = receiver.AudioBytesDecodedForTest;
        Check(host.Resume(), "Resume should restart streaming");
        Check(WaitFor(() => receiver.PacketsReceived > atSuspend, TimeSpan.FromSeconds(3)), "packets must flow again after Resume");
        var decodedAgain = false;
        for (var w = 0; w < 60 && !decodedAgain; w++) { decodedAgain = receiver.AudioBytesDecodedForTest > decodedAtSuspend; if (!decodedAgain) Thread.Sleep(50); }
        Check(decodedAgain, $"and audio must decode again after Resume (packets {atSuspend} -> {receiver.PacketsReceived}, sessions {receiver.LiveSessionCountForTest})");

        // Now the full RunLoop + presence token, with a unique token so a real app can't interfere.
        host.Suspend();
        var tokenName = @"Global\RemSound.Interactive.selftest." + Guid.NewGuid().ToString("N");
        var loopResult = RunLoopYieldCheck(host, receiver, tokenName);
        Check(loopResult is null, loopResult ?? "");

        // WASAPI only, by design: the service has no ASIO path (it runs as SYSTEM with nobody signed in, where ASIO drivers do not).
        return $"streamed headless on a port of its own; audio decoded, not just packets; start/suspend/resume verified; {afterStart} pkts; "
             + "yield loop ok; WASAPI only - the service has no ASIO path by design";
        }
        finally { ServiceSendHost.PresencePortForTest = previousPresencePort; }
    }

    // Drives ServiceSendHost.RunLoop against a presence token (unique name via a tiny shim): with the
    // token held the host must stay suspended; released, it must resume and packets must flow.
    private static string? RunLoopYieldCheck(ServiceSendHost host, AudioReceiver receiver, string tokenName)
    {
        using var cts = new CancellationTokenSource();
        // Hold the token BEFORE the loop starts so the host yields from the outset.
        var hold = InteractivePresence.AcquireHold(tokenName);
        if (hold is null) return "could not acquire the presence token for the yield check";
        var loop = new Thread(() => host.RunLoopWithToken(cts.Token, tokenName, pollMs: 100, resumeSettleMs: 200)) { IsBackground = true };
        loop.Start();
        try
        {
            Thread.Sleep(300);   // three of the loop's 100 ms looks at the token, any of which would have started it
            if (host.IsSending) return "host must stay suspended while the interactive token is held";
            var held = receiver.PacketsReceived;
            Thread.Sleep(200);
            if (receiver.PacketsReceived != held) return "no packets must flow while the token is held";

            hold.Dispose(); hold = null; // app "closes" — host should resume after the settle
            var resumed = false;
            for (var i = 0; i < 40 && !resumed; i++) { Thread.Sleep(50); if (host.IsSending) resumed = true; }
            if (!resumed) return "host must resume after the token is released";
            var before = receiver.PacketsReceived;
            if (!WaitFor(() => receiver.PacketsReceived > before, TimeSpan.FromSeconds(3))) return "packets must flow after the host resumes";
            return null;
        }
        finally
        {
            cts.Cancel();
            loop.Join(2000);
            hold?.Dispose();
        }
    }

    /// <summary>The v5 machine-wide settings and per-peer shaping survive a JSON save/reload: new
    /// AppConfig defaults, the named-peers book, the main tab order, per-peer shaping with parametric
    /// bands, and the new recording default. Through the real Save and Load, in the run's throwaway settings folder.</summary>
    private static string? V5ConfigRoundTrip()
    {
        var fresh = new AppConfig();
        Check(fresh.ShowPanEqTab, "ShowPanEqTab must default to true");
        Check(fresh.ThemeMode == "system", "ThemeMode must default to 'system'");
        Check(fresh.ShowDiscoveredPeers && fresh.ShowRememberedPeers, "the peer lists must default to shown");

        // A BLANK PROFILE's audio defaults — what somebody gets on their very first launch, before
        // they have touched a control. Only AppConfig's defaults were pinned; the profile's were not,
        // and moving the smoothness default left the gate green (2026-08-24). These are audible: a
        // different smoothness trims the buffer differently on every stream a new user ever starts,
        // and they would have no idea a default had moved under them.
        var blank = new Profile();
        Check(blank.MaxLatencyMs == 80, $"a new profile's WASAPI jitter buffer starts at 80 ms (got {blank.MaxLatencyMs})");
        Check(blank.MaxLatencyMsAsio == 10, $"and its ASIO jitter buffer at 10 ms (got {blank.MaxLatencyMsAsio})");
        Check(blank.Smoothness == 3, $"and buffer smoothness at 3 (got {blank.Smoothness})");
        Check(blank.ContinuousAutoTuneIntervalSec == 5, $"and the auto-tune interval at 5 seconds (got {blank.ContinuousAutoTuneIntervalSec})");
        Check(!blank.ContinuousAutoTuneEnabled && !blank.ContinuousAutoTuneAsioEnabled,
            "auto-tune starts OFF on both lanes — a behaviour-changing option defaults to off, and it must not begin "
            + "moving somebody's buffer before they have asked it to");

        var cfg = new AppConfig
        {
            ThemeMode = "dark",
            MainTabOrder = ["audioio", "connectivity", "paneq", "audioprofile"],
            ShowDiscoveredPeers = false,
        };
        cfg.NamedPeers["ANDRE-PC"] = new NamedPeer
        {
            MachineName = "ANDRE-PC",
            FriendlyName = "Andre's desktop",
            LastAddress = "100.72.4.13",
            LastSeenUtc = new DateTime(2026, 7, 8, 12, 0, 0, DateTimeKind.Utc),
        };
        // Through the real Save and Load (the run's settings are throwaway), not a serialiser of the test's own: those
        // are what a person's settings go through, and a Save or Load that dropped something would pass a bare round-trip.
        cfg.Save();
        var back = AppConfig.Load();
        Check(back.ThemeMode == "dark" && !back.ShowDiscoveredPeers, "theme and list toggles must round-trip");
        Check(back.MainTabOrder is { Count: 4 } && back.MainTabOrder[0] == "audioio", "tab order must round-trip");
        Check(back.NamedPeers.TryGetValue("ANDRE-PC", out var np)
              && np.FriendlyName == "Andre's desktop" && np.LastAddress == "100.72.4.13",
            "named peers must round-trip");

        var shaping = new PeerShaping { Volume = 0.7f, Pan = -0.5f, EqMode = PeerEqMode.Parametric16Band };
        shaping.ParametricBands.Add(new ParametricBand { StartHz = 100, EndHz = 500, GainDb = 3.5f });
        var sback = JsonSerializer.Deserialize<PeerShaping>(JsonSerializer.Serialize(shaping));
        Check(sback is not null && sback.EqMode == PeerEqMode.Parametric16Band
              && sback.ParametricBands.Count == 1 && Math.Abs(sback.ParametricBands[0].GainDb - 3.5f) < 0.001f,
            "peer shaping (with parametric bands) must round-trip");

        Check(new RecordingSettings().Source == RecordingSource.Both, "recording source must default to Both");
        return "config defaults, named peers, tab order, parametric shaping, recording default";
    }

    /// <summary>App settings survive a save-and-reload (the same JSON serialisation
    /// <see cref="AppConfig.Save"/> / <see cref="AppConfig.Load"/> use) without touching the real
    /// config on disk.</summary>
    private static string? SettingsRoundTrip()
    {
        var original = new AppConfig
        {
            LoggingEnabled = true,
            StartMinimised = true,
            EnableStartupCue = false,
            UpdateCheckFrequency = UpdateCheckFrequency.EveryHour,
            StartWithProfileTitle = "Studio link",
            ProfilesDirectory = @"X:\some\profiles\folder",
        };
        // The real Save and Load, in the run's throwaway settings folder - the docstring always said so; the code used a
        // serialiser of its own until 2026-09-24.
        original.Save();
        var loaded = AppConfig.Load();
        Check(loaded.LoggingEnabled == original.LoggingEnabled
              && loaded.StartMinimised == original.StartMinimised
              && loaded.EnableStartupCue == original.EnableStartupCue
              && loaded.UpdateCheckFrequency == original.UpdateCheckFrequency
              && loaded.StartWithProfileTitle == original.StartWithProfileTitle
              && loaded.ProfilesDirectory == original.ProfilesDirectory,
            "settings must survive a save/reload unchanged");

        // --- CLAMP SYMMETRY: what is stored must be what takes effect --------------------------
        //
        // Four settings are range-clamped on the way in AND filtered on the way out. The two limits
        // are written separately, so they can drift — and when they do, nothing complains: the save
        // stores a value the load quietly refuses, and the app runs on the DEFAULT while the profile
        // on disk says something else. That is the dead-slider bug wearing a different hat, and the
        // existing tests could not see it because they only ever asserted that the loaded value was
        // in range, which the fallback to the default satisfies. Found 2026-08-24 by widening a save
        // clamp and watching the gate stay green.
        //
        // The check that discriminates is stored == effective, for values off both ends.
        var clampScratch = Path.Combine(Path.GetTempPath(), "remsound-clamp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (AppConfig.UseThrowawayUserDataDirectory(clampScratch))
            {
                var store = new RemSoundSettingsStore("RemSound");
                // Stored is read through CopyTo, which is the path that writes the profile to disk —
                // so "stored" here means literally what a user's profile file would contain. Reading
                // the effective value back through Load() and comparing the two is the only form that
                // discriminates: comparing an effective value against a RANGE passes happily when the
                // load filter has silently fallen back to the default.
                (string Name, Action<int> Save, Func<int> Effective, Func<Profile, int> Stored)[] clamped =
                [
                    ("jitter buffer (WASAPI)", v => store.SaveMaxLatencyMs(v), () => store.LoadMaxLatencyMs(50), p => p.MaxLatencyMs),
                    ("jitter buffer (ASIO)", v => store.SaveMaxLatencyMsAsio(v), () => store.LoadMaxLatencyMsAsio(50), p => p.MaxLatencyMsAsio),
                    ("auto-tune interval", v => store.SaveContinuousAutoTuneIntervalSec(v), () => store.LoadContinuousAutoTuneIntervalSec(10), p => p.ContinuousAutoTuneIntervalSec),
                    ("buffer smoothness", v => store.SaveSmoothness(v), () => store.LoadSmoothness(5), p => p.Smoothness),
                ];

                foreach (var (name, save, effectiveOf, storedOf) in clamped)
                {
                    foreach (var nonsense in new[] { -9999, 0, 99999 })
                    {
                        save(nonsense);
                        var written = new Profile();
                        store.CopyTo(written);
                        var stored = storedOf(written);
                        var effective = effectiveOf();
                        Check(stored == effective,
                            $"{name}: saving {nonsense} put {stored} in the profile but the app runs on {effective}. "
                            + "The save clamp and the load filter disagree, so a user's profile on disk says one thing "
                            + "while the app does another — and nothing anywhere reports it");
                    }
                }

                // The other direction: a profile that ALREADY holds an out-of-range value. The save
                // clamp never sees it — the value arrives from a file. Ed's profiles sync between
                // machines over Dropbox and have been written by several builds, so "a profile
                // containing a number this build does not offer" is a real state, not a hypothetical.
                // Loosening the load filter left the gate green until this was added (2026-08-24),
                // because every earlier case reached the store through Save.
                foreach (var (name, _, effectiveOf, _) in clamped)
                {
                    var (min, max) = name.StartsWith("jitter", StringComparison.Ordinal) ? (5, 500)
                                   : name.StartsWith("auto-tune", StringComparison.Ordinal) ? (RemSoundSettingsStore.MinAutoTuneIntervalSec, 60)
                                   : (1, 10);
                    foreach (var rogue in new[] { -1, 0, 99999 })
                    {
                        store.ApplyProfile(new Profile
                        {
                            MaxLatencyMs = rogue,
                            MaxLatencyMsAsio = rogue,
                            ContinuousAutoTuneIntervalSec = rogue,
                            Smoothness = rogue,
                        });
                        var effective = effectiveOf();
                        Check(effective >= min && effective <= max,
                            $"{name}: a profile holding {rogue} must be brought into [{min}, {max}] on load — this build "
                            + $"cannot show or honour {rogue}, so accepting it means the control reads one thing and the "
                            + $"engine runs on another (got {effective})");
                    }
                }
            }
        }
        finally { try { if (Directory.Exists(clampScratch)) Directory.Delete(clampScratch, recursive: true); } catch { } }

        return "config round-trips; all four clamped settings agree between save and load at both ends of their range";
    }

    /// <summary>A profile saved through <see cref="ProfileStore"/> reloads with its fields intact.
    /// Runs entirely inside a throwaway temp folder — the user's real profiles are never touched.</summary>
    private static string? ProfileRoundTrip()
    {
        var temp = Path.Combine(Path.GetTempPath(), "remsound-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(temp);
            var p = Profile.NewBlank();
            p.Title = "selftest roundtrip";
            p.ReceiveAudioOn = true;
            p.SendAudioOn = false;
            p.Volume = 73;
            p.AudioPort = 47830;
            p.AsioDriverName = "Some ASIO Driver";
            p.SelectedWasapiSendInputs.Add("device-id-abc");
            // Per-application send mode (issue #20) is per-profile — round-trip it too.
            p.WasapiSendMode = "applications";
            p.SendAllApplications = false;
            p.SelectedSendApplications.Add("vlc");
            p.SelectedSendApplications.Add("firefox");
            store.Save(p);

            var back = store.Load("selftest roundtrip");
            Check(back is not null, "the profile must load back from disk");
            Check(back!.Title == p.Title
                  && back.Volume == 73
                  && back.ReceiveAudioOn && !back.SendAudioOn
                  && back.AudioPort == 47830
                  && back.AsioDriverName == "Some ASIO Driver"
                  && back.SelectedWasapiSendInputs.Contains("device-id-abc"),
                "profile fields must survive a save/reload");
            Check(back.WasapiSendMode == "applications"
                  && !back.SendAllApplications
                  && back.SelectedSendApplications.Contains("vlc")
                  && back.SelectedSendApplications.Contains("firefox"),
                "per-application send settings must survive a save/reload");

            // A profile whose JSON carries no title. Loading it must fall back to the FILENAME, or
            // the picker shows a blank row a screen-reader user cannot identify or select. Ed's
            // profiles sync over Dropbox and have been renamed by hand before, so this is a real
            // state — and deleting the fallback left the gate green (2026-08-24).
            var untitledPath = Path.Combine(temp, "renamed by hand.json");
            File.WriteAllText(untitledPath, "{\"Title\":\"\",\"Volume\":42}");
            var recovered = store.Load("renamed by hand");
            Check(recovered is not null, "a profile file with no title in its JSON must still load");
            Check(recovered!.Title == "renamed by hand",
                $"a profile with a blank title in its JSON must take its title from the FILENAME — otherwise it appears "
                + $"in the picker as an empty row that cannot be identified or chosen (got \"{recovered.Title}\")");
            Check(recovered.Volume == 42, "and the rest of the file must still be read");

            return null;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>The diagnostics report lists a profile's title but never its password (plain or
    /// scrambled). Guards against a future change accidentally dumping profile contents into a
    /// support bundle. Uses a throwaway temp profiles folder with a known canary password.</summary>
    private static string? DiagnosticsPrivacy()
    {
        var temp = Path.Combine(Path.GetTempPath(), "remsound-selftest-priv-" + Guid.NewGuid().ToString("N"));
        const string canaryTitle = "PrivacyCanaryProfile";
        const string canaryPassword = "SENTINEL-PW-DO-NOT-LEAK-7f3a91";
        try
        {
            Directory.CreateDirectory(temp);
            var store = new ProfileStore(temp);
            var p = Profile.NewBlank();
            p.Title = canaryTitle;
            p.Password = canaryPassword;
            store.Save(p);

            var report = CommandLine.BuildDiagnosticsReport(new AppConfig { ProfilesDirectory = temp }, runLiveAudioProbe: false);
            Check(report.Contains("RemSound diagnostics") && report.Contains(Environment.MachineName),
                "the diagnostics report must contain its basic header");
            Check(report.Contains(canaryTitle), "the diagnostics report should list the profile title");
            Check(!report.Contains(canaryPassword), "the diagnostics report must NOT contain a profile password (plain text)");
            Check(!report.Contains(RemSoundCrypto.Obfuscate(canaryPassword)),
                "the diagnostics report must NOT contain a profile password (scrambled form)");
            return "title listed, password withheld";
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best-effort temp cleanup */ }
        }
    }

    /// <summary>The files a shipped RemSound needs at runtime are actually next to the exe: the
    /// bundled manual, the cue sounds, and the native Opus library.</summary>
    private static string? ResourcesPresent()
    {
        var root = AppContext.BaseDirectory;
        Check(File.Exists(Path.Combine(root, "readme.html")), "readme.html (the F1 manual) must ship next to the exe");

        // The shipped DEFAULT cues live install-side in "default sounds\" next to the exe
        // (AppConfig.SoundsDirectory). An empty/absent folder means the shipped build had no sounds -
        // exactly the bug that shipped the v3.9 zip with no cue sounds.
        var soundsDir = AppConfig.SoundsDirectory;
        Check(Directory.Exists(soundsDir), "the shipped 'default sounds' folder must exist next to the exe");
        // Cues ship as numbered variants ("connect 1.wav", ...); each required cue must have at
        // least one variant present.
        foreach (var cue in new[]
        {
            "connect.wav", "disconnect.wav", "start up.wav",
            "send on.wav", "send off.wav", "recieve on.wav", "recieve off.wav", "minimise.wav", "maximise.wav",
            "check.wav", "uncheck.wav", "push talk on.wav", "push talk off.wav", "server connect.wav", "server disconnect.wav",
        })
        {
            Check(CueSounds.Variants(cue).Count > 0,
                $"no sound variant present for the '{Path.GetFileNameWithoutExtension(cue)}' cue (was the shipped 'default sounds' folder empty?)");
        }
        // Keyboard-click typing sounds + the password passkey sound.
        Check(File.Exists(Path.Combine(soundsDir, "key 1.wav")), "keyboard-click sound 'key 1.wav' must be present");
        Check(File.Exists(Path.Combine(soundsDir, "passkey.wav")), "password 'passkey.wav' must be present");

        // Native Opus (Concentus.Native) keeps the encoder off the allocation-heavy managed fallback.
        var nativeOpus = Path.Combine(root, "runtimes", "win-x64", "native", "opus.dll");
        Check(File.Exists(nativeOpus), "native opus.dll must ship under runtimes\\win-x64\\native\\");
        // The custom-modes Opus for Jamulus-style frames (2026-09-26), with its licence, beside the exe.
        Check(File.Exists(Path.Combine(root, "remsound-opus.dll")), "remsound-opus.dll (the Jamulus-style Opus library) must ship beside the exe");
        Check(File.Exists(Path.Combine(root, "LICENSE-remsound-opus.txt")), "and its licence, LICENSE-remsound-opus.txt");
        // The screen-reader libraries: Prism on Windows 10 and later, Tolk on Windows 7 and 8.
        Check(File.Exists(Path.Combine(root, "prism.dll")), "prism.dll (screen-reader output on Windows 10 and later) must ship beside the exe");
        Check(File.Exists(Path.Combine(root, "LICENSE-Prism.txt")) && File.Exists(Path.Combine(root, "NOTICE-Prism.txt")),
            "and its licence and notice, LICENSE-Prism.txt and NOTICE-Prism.txt");
        Check(File.Exists(Path.Combine(root, "Tolk.dll")), "Tolk.dll (screen-reader output on Windows 7 and 8) must ship beside the exe");
        return "manual, cue sounds, native Opus, the Jamulus-style Opus library and its licence, Prism and Tolk";
    }

    /// <summary>A checkbox that reports itself focused, so the gate can drive the focus half of the
    /// WinEvent recipe. A headless form has never been shown, so nothing on it ever reports Focused —
    /// which is why that half went untested.</summary>
    private sealed class FocusedCheckBoxForTest : AccessibleCheckBox
    {
        internal override bool HasKeyboardFocus => true;
    }

    /// <summary>Headless accessibility audit of every dialog the gate can build: every actionable control announces a
    /// name to a screen reader, and the Alt-key mnemonic letters are unique within a container so keyboard navigation is
    /// never ambiguous. (The main window has its own audit, MainWindowCoverage.) A dialog that will not even construct
    /// FAILS: until 2026-09-24 it was quietly skipped, so a dialog that crashed on opening passed its own audit.</summary>
    private static string? AccessibilityAudit()
    {
        // ---- THE LOAD-BEARING NVDA FIX ---------------------------------------------------------
        // A plain WinForms CheckBox on .NET 10 is SILENT when it is toggled with the spacebar while
        // it already has focus. The cure is two MSAA events: STATECHANGE, and — when the box is
        // focused — a re-fire of FOCUS, which is what makes NVDA re-announce the control with its
        // new state. That second call is the single most load-bearing accessibility line in this
        // workspace, and nothing watched it: deleting it left the entire gate green while every
        // checkbox in the app went silent for Ed (2026-08-24).
        //
        // The events are observed through a shim rather than a real WinEvent hook: an out-of-context
        // hook needs a message pump the gate does not have, and showing a window to get one would
        // steal focus from whoever is at the machine.
        var raised = new List<uint>();
        AccessibleCheckBox.RaisedWinEventsForTest = raised;
        try
        {
            using var host = new Form();
            var focused = new FocusedCheckBoxForTest { Text = "Focused probe" };
            var unfocused = new AccessibleCheckBox { Text = "Unfocused probe" };
            host.Controls.Add(focused);
            host.Controls.Add(unfocused);
            _ = host.Handle;
            _ = focused.Handle;
            _ = unfocused.Handle;

            raised.Clear();
            focused.Checked = !focused.Checked;
            Check(raised.Contains(AccessibleCheckBox.StateChangeEventForTest),
                "toggling a checkbox must fire EVENT_OBJECT_STATECHANGE");
            Check(raised.Contains(AccessibleCheckBox.FocusEventForTest),
                "toggling a FOCUSED checkbox must ALSO re-fire EVENT_OBJECT_FOCUS. That re-fire is the whole reason this "
                + "control exists: without it NVDA stays silent on a spacebar toggle, so every checkbox in the app "
                + "becomes unusable — and nothing on screen looks any different");
            Check(raised.IndexOf(AccessibleCheckBox.StateChangeEventForTest) < raised.IndexOf(AccessibleCheckBox.FocusEventForTest),
                "the state change must be raised BEFORE the focus re-fire, or the re-announcement carries the old state");

            // The other half of the rule: a checkbox that is NOT focused must raise the state change
            // and nothing else. Bulk programmatic ticking on profile load goes through here, and a
            // focus re-fire per control would yank a screen reader around the window.
            raised.Clear();
            unfocused.Checked = !unfocused.Checked;
            Check(raised.Contains(AccessibleCheckBox.StateChangeEventForTest),
                "an unfocused toggle must still report the state change");
            Check(!raised.Contains(AccessibleCheckBox.FocusEventForTest),
                "an UNFOCUSED checkbox must not re-fire focus — a profile load ticks dozens of boxes, and a focus event "
                + "for each would drag a screen reader around the window");
        }
        finally { AccessibleCheckBox.RaisedWinEventsForTest = null; }
        // Every dialog's names, mnemonics and tab order: audited by the Dialog control suite, as it builds each one.
        return "a focused tick box fires the state change and then focus, so NVDA reads the new state; an unfocused one fires only the state change";
    }

    /// <summary>Constructs the ENTIRE main window in headless mode (no audio backend, no hotkeys, no
    /// timers, no sockets — see MainForm's `headless` flag) and audits every tab and control: accessible
    /// names present, Alt mnemonics unique per group, and the tab order forms no cycle. This is the
    /// "check all the tabs" coverage — the whole main-window surface, proven on every build.</summary>
    private static string? MainWindowCoverage()
    {
        Form? form;
        try { form = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
        catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

        try
        {
            var violations = new List<string>();
            AuditForm("Main window", form, violations);
            Check(violations.Count == 0, string.Join("; ", violations));

            var tabs = CountControls(form, c => c is TabPage);
            var interactive = CountControls(form, c => c is CheckBox or Button or ComboBox or ListBox or TrackBar or TextBox);
            Check(tabs >= 3, $"the main window's tabs should be present (found {tabs})");
            Check(interactive >= 15, $"the main window's interactive controls should be present (found {interactive})");
            return $"audited the whole main window: {tabs} tabs, {interactive} interactive controls — names, mnemonics and tab order clean";
        }
        finally { try { form.Dispose(); } catch { /* ignore */ } }
    }

    /// <summary>Functional round-trip through the REAL main-window controls: apply a profile to the
    /// controls, read it back, and assert every persisted value survived — proving each control's load
    /// AND save logic, not just that it exists. Uses the headless form with no peers (so nothing tries
    /// to connect). Device ticks need real hardware ids so they're covered by the profile-store
    /// round-trip test instead; this covers the hardware-independent controls.</summary>
    private static string? MainWindowProfileRoundTrip()
    {
        MainForm mf;
        try { mf = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
        catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

        using (mf)
        {
            // The server is a listener of this step's own on this computer: a documentation address sent real packets out
            // through the router (found 2026-09-24).
            using var serverSink = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            var serverAt = $"127.0.0.1:{((System.Net.IPEndPoint)serverSink.Client.LocalEndPoint!).Port}";
            var input = new Profile
            {
                Title = "roundtrip",
                Volume = 42,
                Muted = true,
                ReceiveAudioOn = true,
                SendAudioOn = true,
                EnableAllPeerShaping = true,
                WasapiSendMode = "applications",
            };
            input.SelectedSendApplications.Add("vlc");
            input.SelectedSendApplications.Add("firefox");
            // The server half of a profile: where it was, that it was connected, and who was ticked there. An address
            // rather than a name, so no lookup is needed and the connect happens here rather than on another thread.
            var tickedThere = Guid.NewGuid();
            input.RelayServer = serverAt;
            input.RelayConnectOnStart = true;
            input.RelayTickedIds = [tickedThere.ToString("D")];
            input.RelayPairPartnerTicked = true;

            var back = mf.ApplyThenCaptureForTest(input);

            Check(back.Volume == 42, $"volume must round-trip through the controls (got {back.Volume})");
            Check(back.Muted, "mute must round-trip through the controls");
            Check(back.ReceiveAudioOn && back.SendAudioOn, "send/receive toggles must round-trip");
            Check(back.EnableAllPeerShaping, "the peer-shaping master switch must round-trip");

            Check(back.RelayServer == serverAt, $"the server a profile uses must round-trip ({back.RelayServer ?? "nothing"})");
            Check(back.RelayConnectOnStart,
                "a profile saved while on a server must say so, or it would load without going back to it");
            Check(back.RelayTickedIds.Contains(tickedThere.ToString("D")),
                $"and who was ticked there must round-trip ({back.RelayTickedIds.Count} ticked)");
            Check(back.RelayPairPartnerTicked,
                "and the phone-or-older-app row's tick must round-trip too - until 2026-09-24 it didn't, and that person was cut off after every restart");
            Check(mf.RelayPairTickedForTest, "and be ticked in the window once the profile is loaded, not merely carried through");
            Check(mf.RelayGroupForTest.ConnectedRelay is not null,
                "applying it must actually put us back on that server, not merely remember the address");

            var covered = "volume, mute, send/receive, shaping, the server and its ticks";
            if (RemSound.Sender.ProcessLoopbackCapture.IsSupported)
            {
                Check(back.WasapiSendMode == "applications", $"send mode must round-trip (got {back.WasapiSendMode})");
                // No send-all check: the main window has no "send all applications" concept any more
                // (removed 2026-07-16) — Profile.SendAllApplications is service-only and untouched here.
                Check(back.SelectedSendApplications.Contains("vlc") && back.SelectedSendApplications.Contains("firefox"),
                    "the selected applications must round-trip through the app list");
                covered += ", send-mode, apps";
            }
            return $"round-tripped through the real controls: {covered}";
        }
    }

    /// <summary>
    /// A GLOBAL HOTKEY'S SEND / RECEIVE SWITCH, THROUGH THE AUTO-SAVE, TO THE FILE ON DISK.
    ///
    /// <para>Andre, 2026-09-20: "I swapped the send and receive using global hotkeys specifically and rebooted much
    /// later, and it went back to the old way. Maybe those keys aren't getting registered as profile changes." This
    /// runs the whole chain on a real profile store: the very switch the hotkey presses, the change being noticed, the
    /// periodic auto-save, and the file afterwards. Then the same again on a LOCKED profile, which is the one case
    /// where nothing is written — and the reason the app now gives for it, because a log that says nothing is how this
    /// question went unanswerable in the first place.</para>
    /// </summary>
    private static string? HotkeySwitchesSurviveTheAutoSave()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        var dir = Path.Combine(Path.GetTempPath(), "remsound-autosave-" + Guid.NewGuid().ToString("N"));
        MainForm? form = null;
        try
        {
            var store = new ProfileStore(dir);
            var profile = Profile.NewBlank();
            profile.Title = "Hotkey profile";
            // A password, so flipping a switch on never stops to ask for one — that gate is its own test.
            profile.Password = RemSoundCrypto.Obfuscate("a password for the gate");
            profile.SendAudioOn = false;
            profile.ReceiveAudioOn = true;
            store.Save(profile);

            try { form = new MainForm(store, profile, profile.Title, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            Check(!form.UnsavedChangesForTest, "a profile just loaded has nothing waiting to be saved");

            // The switch the global hotkey presses. Both of them, because Andre swapped the pair. Read what they were
            // first: a headless window has not had the profile pushed onto its controls, and the point here is the
            // SWAP reaching the file, not what it started as.
            var wasSending = form.SendEnabledForTest;
            var wasReceiving = form.ReceiveEnabledForTest;
            form.ToggleSendFromHotkey();
            form.ToggleReceiveFromHotkey();
            Check(form.SendEnabledForTest == !wasSending && form.ReceiveEnabledForTest == !wasReceiving,
                "the hotkey must actually flip both switches");
            Check(form.UnsavedChangesForTest,
                "a global hotkey's send/receive switch must count as a change to the profile — this is the thing that was doubted");

            form.RunAutoSaveTickForTest();
            Check(!form.UnsavedChangesForTest, "the periodic auto-save must then write it and leave nothing outstanding");
            var saved = store.Load(profile.Title);
            Check(saved is not null && saved.SendAudioOn == !wasSending && saved.ReceiveAudioOn == !wasReceiving,
                $"the file on disk must carry what the hotkey did (send={saved?.SendAudioOn} wanted {!wasSending}, "
                + $"receive={saved?.ReceiveAudioOn} wanted {!wasReceiving})");

            // Locked. The switch still registers — but a locked profile is never written, which is the whole point of
            // locking it, and is the one way this can look like the setting being ignored.
            form.SetProfileReadOnlyForTest(true);
            form.ToggleSendFromHotkey();
            Check(form.UnsavedChangesForTest, "the hotkey must still register the change on a locked profile");
            form.RunAutoSaveTickForTest();
            var afterLock = store.Load(profile.Title);
            Check(afterLock is not null && afterLock.SendAudioOn == !wasSending,
                $"a locked profile must not be auto-saved over (send on disk is {afterLock?.SendAudioOn}, should still be {!wasSending})");
            Check(form.UnsavedChangesForTest, "and the change must stay outstanding rather than being quietly dropped");

            // And the app must be able to SAY which of those it did. Silence here is what made this unanswerable.
            var lockedReason = MainForm.AutoSaveSkipReason(true, "Hotkey profile", readOnly: true, dirty: true);
            Check(lockedReason is not null && lockedReason.Contains("read-only", StringComparison.OrdinalIgnoreCase),
                $"the auto-save must say a locked profile is why it did nothing (said: {lockedReason ?? "nothing"})");
            Check(MainForm.AutoSaveSkipReason(true, "Hotkey profile", readOnly: false, dirty: false)?.Contains("no unsaved changes") == true,
                "and must say when there was simply nothing to save");
            Check(MainForm.AutoSaveSkipReason(true, "Hotkey profile", readOnly: false, dirty: true) is null,
                "and must say nothing at all when it is about to save");

            // Unlock and it saves again, so the lock is a pause and not a dead end.
            form.SetProfileReadOnlyForTest(false);
            form.RunAutoSaveTickForTest();
            var afterUnlock = store.Load(profile.Title);
            Check(afterUnlock is not null && afterUnlock.SendAudioOn == wasSending && !form.UnsavedChangesForTest,
                $"unlocking must let the waiting change be saved on the next tick (send on disk is {afterUnlock?.SendAudioOn})");

            return "a global hotkey's send and receive switches are registered as profile changes and reach the file "
                + "through the auto-save; a locked profile is not written over, keeps the change waiting, and says why";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>The "auto save non-read only profiles" preference (2026-07-13): the exact option list Ed
    /// asked for, the guard that only auto-saves a real non-read-only dirty profile, the AppConfig
    /// persistence, and that the timer turns on/off from the interval. And that it is SILENT: an auto-save through the real
    /// tick plays no cue, counted, where the same save by hand plays the save cue (2026-09-28 - this used to be claimed
    /// from the code, not measured).</summary>
    private static string? AutoSaveNonReadOnlyProfiles()
    {
        // 1. The option rows are exactly Never / 2 / 5 / 10 / 15 / 20 / 30 minutes, in order.
        var opts = PreferencesDialog.AutoSaveMinuteOptionsForTest;
        var expected = new[] { 0, 2, 5, 10, 15, 20, 30 };
        Check(opts.Count == expected.Length, $"auto-save must offer {expected.Length} options (got {opts.Count})");
        for (var i = 0; i < expected.Length; i++)
            Check(opts[i] == expected[i], $"auto-save option {i} must be {expected[i]} minutes (got {opts[i]})");

        // 2. AppConfig persists the chosen interval across a save/load. Done in place — the whole run uses a
        //    throwaway settings folder (see Run) — and restored in a finally anyway.
        var original = AppConfig.Load().AutoSaveNonReadOnlyMinutes;
        try
        {
            var cfg = AppConfig.Load();
            cfg.AutoSaveNonReadOnlyMinutes = 15;
            cfg.Save();
            Check(AppConfig.Load().AutoSaveNonReadOnlyMinutes == 15, "the auto-save interval must persist through AppConfig");
        }
        finally
        {
            var restore = AppConfig.Load();
            restore.AutoSaveNonReadOnlyMinutes = original;
            try { restore.Save(); } catch { /* best effort */ }
        }

        // 3. The guard: only a real, saved, non-read-only, dirty profile may be auto-saved.
        Check(MainForm.ShouldAutoSave(true, "mine", readOnly: false, dirty: true), "a dirty non-read-only profile must auto-save");
        Check(!MainForm.ShouldAutoSave(true, "mine", readOnly: true, dirty: true), "a read-only profile must never auto-save");
        Check(!MainForm.ShouldAutoSave(true, "mine", readOnly: false, dirty: false), "an unchanged profile must not auto-save");
        Check(!MainForm.ShouldAutoSave(true, "", readOnly: false, dirty: true), "a blank template (no title) must not auto-save");
        Check(!MainForm.ShouldAutoSave(false, "mine", readOnly: false, dirty: true), "with no store there is nothing to auto-save");

        // 4. The timer turns on with the right interval, and off when set to Never.
        MainForm mf;
        try { mf = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
        catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
        using (mf)
        {
            mf.ApplyAutoSaveTimer(5);
            Check(mf.AutoSaveTimerEnabledForTest, "a 5-minute setting must start the auto-save timer");
            Check(mf.AutoSaveTimerIntervalForTest == 5 * 60 * 1000, $"5 minutes must be 300000 ms (got {mf.AutoSaveTimerIntervalForTest})");
            mf.ApplyAutoSaveTimer(0);
            Check(!mf.AutoSaveTimerEnabledForTest, "Never (0) must stop the auto-save timer");
        }

        // 5. SILENT, counted: cues unmuted (and kept off every device), an auto-save plays nothing; a save by hand plays one.
        var dir = Path.Combine(Path.GetTempPath(), "remsound-autosave-cue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var restoreMuted = CuePlayer.GloballyMuted;
        var restoreNoDevice = CuePlayer.NoDeviceForTest;
        MainForm? form = null;
        try
        {
            var store = new ProfileStore(dir);
            var profile = Profile.NewBlank();
            profile.Title = "Auto-save cue";
            profile.Password = RemSoundCrypto.Obfuscate("a password for the gate");
            profile.EnableSaveCue = true;
            store.Save(profile);
            try { form = new MainForm(store, profile, profile.Title, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
            form.RememberSaveConfirmationSuppressedForTest();
            CuePlayer.NoDeviceForTest = true;
            CuePlayer.GloballyMuted = false;

            form.MarkProfileDirtyForTest();
            var before = CuePlayer.PlaysStartedForTest;
            form.RunAutoSaveTickForTest();
            Check(!form.UnsavedChangesForTest, "the auto-save must have saved - or its silence proves nothing");
            Check(CuePlayer.PlaysStartedForTest == before,
                $"SILENT: an auto-save must play no cue - it happens while somebody is playing ({CuePlayer.PlaysStartedForTest - before} played)");

            form.MarkProfileDirtyForTest();
            before = CuePlayer.PlaysStartedForTest;
            var save = Require(form.MainMenuStrip?.Items.OfType<ToolStripMenuItem>().SelectMany(m => m.DropDownItems.OfType<ToolStripMenuItem>())
                .FirstOrDefault(i => i.AccessibleName == "Save profile"), "the File menu's Save item");
            save.PerformClick();
            Check(!form.UnsavedChangesForTest && CuePlayer.PlaysStartedForTest == before + 1,
                $"the same save by hand must play the save cue once, or the count above could never have seen one ({CuePlayer.PlaysStartedForTest - before} played)");
        }
        finally
        {
            CuePlayer.GloballyMuted = restoreMuted;
            CuePlayer.NoDeviceForTest = restoreNoDevice;
            try { form?.Dispose(); } catch { /* teardown */ }
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
        return "options, persistence, guard (read-only/blank/unchanged skipped), the timer; and an auto-save plays no cue where a save by hand plays one";
    }

    /// <summary>Guards the fix for the 2026-07-14 Win7 launch crash: RemSoundService derives from ServiceBase,
    /// so if Program.Main reached the service dispatch on a normal launch, the JIT would load the
    /// System.ServiceProcess assembly at startup — which won't load on Win7 under .NET 10 and crashed the app
    /// before it could open. A normal launch must therefore NOT be treated as a service invocation (so the
    /// dispatch — the only place that names the service types — is never JIT-compiled), while every real
    /// service verb must be recognised.</summary>
    private static string? ServiceVerbGate()
    {
        // Real launches that must NOT route to the service dispatch.
        string[][] normal =
        {
            Array.Empty<string>(),
            new[] { "--silent" },
            new[] { "--profile", "My Profile" },
            new[] { "--connect", "10.0.0.5" },
            new[] { "--minimized" },
            new[] { "--config-dir", @"C:\temp\x" },
            // The no-window start and the channel's client are ordinary launches too, never a service one (2026-09-24).
            new[] { "--headless" },
            new[] { "--headless", "--profile", "My Profile" },
            new[] { "--control", "windows" },
        };
        foreach (var args in normal)
            Check(!Program.IsServiceInvocation(args),
                $"a normal launch ({(args.Length == 0 ? "no args" : string.Join(' ', args))}) must not be treated as a service invocation");

        // The verb STRINGS themselves, absolutely. The loop below iterates the constants, so renaming
        // one renamed both sides of every assertion and the step stayed green (2026-08-24) — and these
        // are not internal names. BuildCreateArgs writes RunVerb into the service's registered binPath,
        // which lives in the Windows service database on the user's machine and survives every app
        // update. Rename it and an already-installed service still launches with the OLD verb, which
        // the new build no longer recognises: the process starts as a normal app launch, as SYSTEM, in
        // session 0, and simply stops streaming with nobody there to notice.
        (string Verb, string Name)[] registered =
        [
            ("--run-service", nameof(ServiceControl.RunVerb)),
            ("--install-service", nameof(ServiceControl.InstallVerb)),
            ("--uninstall-service", nameof(ServiceControl.UninstallVerb)),
            ("--start-service", nameof(ServiceControl.StartVerb)),
            ("--stop-service", nameof(ServiceControl.StopVerb)),
        ];
        foreach (var (expected, name) in registered)
        {
            var actual = name switch
            {
                nameof(ServiceControl.RunVerb) => ServiceControl.RunVerb,
                nameof(ServiceControl.InstallVerb) => ServiceControl.InstallVerb,
                nameof(ServiceControl.UninstallVerb) => ServiceControl.UninstallVerb,
                nameof(ServiceControl.StartVerb) => ServiceControl.StartVerb,
                _ => ServiceControl.StopVerb,
            };
            Check(actual == expected,
                $"{name} is \"{actual}\", was \"{expected}\". A service already registered on somebody's machine still "
                + "launches with the old verb — it survives app updates — so renaming this stops that service working "
                + "with no error anywhere. Ask Ed before changing it");
        }
        Check(ServiceControl.BuildCreateArgs(@"C:\x\RemSound.exe").Contains("--run-service"),
            "the registered binPath must carry the run verb — that string is what Windows stores and replays on every boot");

        // Every service verb must be recognised, case-insensitively (so it DOES route to the dispatch).
        foreach (var verb in new[]
                 {
                     ServiceControl.RunVerb, ServiceControl.InstallVerb, ServiceControl.UninstallVerb,
                     ServiceControl.StartVerb, ServiceControl.StopVerb, ServiceControl.SelfUpdateVerb,
                 })
        {
            Check(Program.IsServiceInvocation(new[] { verb }), $"'{verb}' must be recognised as a service invocation");
            Check(Program.IsServiceInvocation(new[] { verb.ToUpperInvariant() }), $"'{verb}' must be recognised case-insensitively");
            // A service verb mixed in with other args still counts.
            Check(Program.IsServiceInvocation(new[] { "--silent", verb }), $"'{verb}' must be recognised even alongside other args");
        }

        // Whether deciding a launch loads the service assembly is MainWindowServiceAssemblyFree's question: it runs first,
        // before any step can have loaded that assembly. A second copy here could never run. 2026-09-13 review.
        const string loadSafety = "load-safety is checked by the main-window step that runs first";

        return $"normal launches stay load-safe; the five registered verb strings are pinned; all six recognised "
             + $"case-insensitively; {loadSafety}";
    }

    /// <summary>The Service menu's "View service log" opens the newest diagnostic log — the log that says
    /// why the service is or isn't sending (what the tester actually needed; the update log only records
    /// self-updates). Verifies the log folder resolves under the service data dir and that the newest .log
    /// is picked, with a clean "nothing yet" answer when logging never ran.</summary>
    private static string? ServiceLogDiscovery()
    {
        var dir = Path.Combine(Path.GetTempPath(), "remsound-svclog-" + Guid.NewGuid().ToString("N"));
        var prev = ServiceStore.TestDirectoryOverride;
        try
        {
            ServiceStore.TestDirectoryOverride = dir;
            Check(ServiceStore.LogsDirectory == Path.Combine(dir, "logs"), "the service log folder must sit under the service data dir");
            Check(ServiceStore.NewestLogFile() is null, "with no logs folder there must be no newest log file");

            Directory.CreateDirectory(ServiceStore.LogsDirectory);
            var older = Path.Combine(ServiceStore.LogsDirectory, "RemSound-old.log");
            var newer = Path.Combine(ServiceStore.LogsDirectory, "RemSound-new.log");
            File.WriteAllText(older, "old");
            File.WriteAllText(newer, "new");
            File.SetLastWriteTimeUtc(older, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(newer, new DateTime(2020, 1, 2, 0, 0, 0, DateTimeKind.Utc));
            Check(ServiceStore.NewestLogFile() == newer, "NewestLogFile must return the most recently written .log");

            // Always-on service events log: writes without any toggle, and is where a Win7 failure reason lands.
            ServiceStore.AppendServiceEvent("selftest: install THREW FileLoadException: could not load System.ServiceProcess");
            Check(File.Exists(ServiceStore.ServiceEventsLogPath), "AppendServiceEvent must write even with no logging enabled");
            Check(File.ReadAllText(ServiceStore.ServiceEventsLogPath).Contains("install THREW"), "the service events log must contain the recorded event");
            return "log folder resolves; newest .log found; empty case handled; always-on events log records without a toggle";
        }
        finally
        {
            ServiceStore.TestDirectoryOverride = prev;
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    private static bool IsAssemblyLoaded(string simpleName) =>
        AppDomain.CurrentDomain.GetAssemblies().Any(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The Win7 launch guarantee, directly: building the main window (which builds the menu bar)
    /// must NOT load System.ServiceProcess. The Service menu's visibility is decided by a Windows-VERSION
    /// check, which touches no service type — so the service assembly is only ever loaded later, if a
    /// Windows-10+ user opens the Service menu. On Windows 7 that decision hides the menu and the assembly
    /// (which won't load there) is never referenced at launch, which is what keeps the app starting.</summary>
    private static string? MainWindowServiceAssemblyFree()
    {
        const string svcAsm = "System.ServiceProcess.ServiceController";
        bool loadedBefore = IsAssemblyLoaded(svcAsm);

        Form form;
        try { form = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
        catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
        using (form) { }

        // Order-dependent, and it used to hide that: any earlier step that touched the service code
        // loaded System.ServiceProcess into this process, and this step then returned a cheerful
        // sentence having checked nothing. It ran in that state on every gate run for months, because
        // it sat AFTER the whole service suite (found 2026-08-24 by the assertion-counter guard).
        // It now runs before anything service-shaped, and if it is ever polluted again it SKIPs —
        // loudly, and named in the skip summary — rather than passing.
        if (loadedBefore)
            return Skip("System.ServiceProcess was already loaded by an earlier step, so this run cannot tell whether the "
                      + "main window loads it — move this step before every service step again");
        Check(!IsAssemblyLoaded(svcAsm),
            "constructing the main window must NOT load System.ServiceProcess (Service menu is version-gated, not probed) — this is what keeps the app launching on Windows 7");
        return "the main window builds without loading the Windows-service assembly (Win7 launch-safe)";
    }

    /// <summary>The service's network presence (what makes it discoverable + connectable, not just a blind
    /// push): Start binds the well-known-port listener and comes up; Stop tears it ALL the way down to a
    /// shell (listener unbound) so the interactive app can own the network; and it's re-startable (the
    /// service resuming after the app closes). Uses a free port so it never fights a real RemSound.</summary>
    private static string? ServiceNetworkPresenceReachable()
    {
        var sender = new RemSound.Sender.AudioSender();
        var presence = new ServiceNetworkPresence(sender, null);
        try
        {
            var peers = new List<IPEndPoint> { new(IPAddress.Loopback, RemPacket.DefaultPeerDialPort) };

            presence.Start(FreeUdpPort(), peers);
            Check(presence.IsUp, "presence must report up after Start");
            Check(presence.ListenerBound, "the well-known-port listener must be bound so a peer can reach the service");

            presence.Stop();
            Check(!presence.IsUp, "presence must report down after Stop");
            Check(!presence.ListenerBound, "Stop must unbind the listener — no footprint left for the interactive app to fight over");

            presence.Start(FreeUdpPort(), peers);
            Check(presence.IsUp && presence.ListenerBound, "presence must come back up after a stop/start cycle (resume after the app closes)");
            return "presence binds the listener on Start, tears fully down (shell) on Stop, and is re-startable";
        }
        finally
        {
            try { presence.Dispose(); } catch { /* ignore */ }
            try { sender.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>Issue #22: on Windows 7 process-loopback is unsupported, so ApplySendModeVisibility — called
    /// early in the constructor (via ApplyAsioMode), BEFORE the Input/Output tab populates the send-mode
    /// list — set SelectedIndex on an EMPTY ListBox and threw ArgumentOutOfRangeException, crashing the app
    /// at launch. On Windows 10/11 the branch is skipped (process-loopback IS supported), which hid the bug
    /// from the gate. This forces the unsupported path so the crash is reproduced (and now prevented) on a
    /// Win10/11 test box.</summary>
    /// <summary>
    /// THE MAIN WINDOW CAN BE BUILT, on the path almost every machine takes. A step with a plain name for the loudest
    /// failure there is: forty other steps build the window for their own reasons, and until 2026-09-23 every one of them
    /// turned a failure to build it into a skip. The Windows 7 step beside this one builds it too, but deliberately on
    /// the OTHER path, so a window that broke only on Windows 10 and 11 got past it (proven that day).
    /// </summary>
    private static string? TheMainWindowCanBeBuilt()
    {
        var restoreMuted = CuePlayer.GloballyMuted;
        CuePlayer.GloballyMuted = true;
        MainForm? form = null;
        Exception? failure = null;
        try
        {
            Check(RemSound.Sender.ProcessLoopbackCapture.ForceSupportedForTest is null,
                "this must build the window on the machine's own path, not one a previous step left forced");
            try { form = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { failure = ex; }
            if (failure is not null) mainWindowBuildFailure ??= $"{failure.GetType().Name}: {failure.Message}";
            Check(failure is null,
                $"the main window must build on this machine — every step that uses it depends on it (got {failure?.GetType().Name}: {failure?.Message})");
            return "the main window builds on the ordinary path, with a blank profile";
        }
        finally
        {
            try { form?.Dispose(); } catch { /* teardown */ }
            CuePlayer.GloballyMuted = restoreMuted;
        }
    }

    /// <summary>
    /// GATE GUARD: nothing may go back to turning a failure to build the main window into a skip. Every place a step
    /// builds one must hand a failure to <see cref="MainWindowCouldNotBeBuilt"/>, or check it outright as the Windows 7
    /// step does. Reads the suite's own source, so a new step written the old way fails here the day it is added.
    /// </summary>
    private static string? NoStepSkipsAWindowThatCannotBeBuilt()
    {
        var root = FindSourceRoot();
        if (root is null) return Skip("the source tree is not reachable (set REMSOUND_SOURCE_ROOT, as run-tests.ps1 does)");
        var needle = "new " + "MainForm(";
        var offenders = new List<string>();
        var sites = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", "RemSound.App"), "SelfTest*.cs"))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var at = lines[i].IndexOf(needle, StringComparison.Ordinal);
                if (at < 0 || lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                sites++;
                var window = string.Join("\n", lines.Skip(i).Take(4));
                var handled = window.Contains(nameof(MainWindowCouldNotBeBuilt), StringComparison.Ordinal);
                var skips = window.Contains("Skip(", StringComparison.Ordinal) || window.Contains("StepSkipped(", StringComparison.Ordinal);
                if (skips && !handled) offenders.Add($"{Path.GetFileName(file)}:{i + 1}");
            }
        }
        Check(sites >= 30, $"the guard must actually find the places that build the main window ({sites} found) — or it is watching nothing");
        Check(offenders.Count == 0,
            $"these build the main window and SKIP when it fails, which hides the loudest failure there is: {string.Join(", ", offenders)}. "
            + $"Use {nameof(MainWindowCouldNotBeBuilt)}(ex).");
        return $"all {sites} places that build the main window fail properly when it cannot be built";
    }

    private static string? Win7SendModeConstruction()
    {
        var prev = RemSound.Sender.ProcessLoopbackCapture.ForceSupportedForTest;
        RemSound.Sender.ProcessLoopbackCapture.ForceSupportedForTest = false; // pretend we're on Windows 7
        try
        {
            MainForm? mf = null;
            Exception? ctorEx = null;
            try { mf = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { ctorEx = ex; }
            finally { mf?.Dispose(); }

            Check(ctorEx is null,
                $"constructing the main window with process-loopback unsupported (the Win7 path) must not throw — got {ctorEx?.GetType().Name}: {ctorEx?.Message}");
            return "the main window constructs cleanly with process-loopback unsupported (Win7 send-mode path)";
        }
        finally { RemSound.Sender.ProcessLoopbackCapture.ForceSupportedForTest = prev; }
    }

    /// <summary>The service must only stream to peers the heartbeat can reach and drop long-unreachable
    /// ones (never blast audio into a dead address — issue #8), re-arming a peer the moment it recovers
    /// (issue #15) — the same behaviour as the app's RefreshAudioReceivers. Tests the pure arming logic.</summary>
    private static string? ServiceReachabilityGating()
    {
        var a = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 47830);
        var b = new IPEndPoint(IPAddress.Parse("10.0.0.2"), 47830);
        var all = new[] { a, b };
        var prune = TimeSpan.FromSeconds(30);

        var bothHealthy = new List<PeerHealth>
        {
            new(a, PeerHealthState.Healthy, 10, TimeSpan.FromSeconds(1)),
            new(b, PeerHealthState.Healthy, 12, TimeSpan.FromSeconds(1)),
        };
        Check(ServiceSendHost.ComputeArmedEndpoints(all, bothHealthy, prune).Length == 2, "both reachable peers must be armed");

        var bDeadLong = new List<PeerHealth>
        {
            new(a, PeerHealthState.Healthy, 10, TimeSpan.FromSeconds(1)),
            new(b, PeerHealthState.Unreachable, null, TimeSpan.FromSeconds(60)),
        };
        var armed = ServiceSendHost.ComputeArmedEndpoints(all, bDeadLong, prune);
        Check(armed.Length == 1 && armed[0].Equals(a), "a peer unreachable past the grace window must be dropped (never stream into a dead address)");

        var bDeadGrace = new List<PeerHealth>
        {
            new(a, PeerHealthState.Healthy, 10, TimeSpan.FromSeconds(1)),
            new(b, PeerHealthState.Unreachable, null, TimeSpan.FromSeconds(10)),
        };
        Check(ServiceSendHost.ComputeArmedEndpoints(all, bDeadGrace, prune).Length == 2, "a briefly-unreachable peer stays armed during the grace window");

        Check(ServiceSendHost.ComputeArmedEndpoints(all, new List<PeerHealth>(), prune).Length == 2, "with no heartbeat data yet, arm the full set");

        // The app's receiving carve-out, now shared in PeerArming: a peer that's long-unreachable by
        // heartbeat but that we're actively RECEIVING audio from must STAY armed (asymmetric path —
        // a working stream is never cut). A false predicate must not save it.
        var keptByCarveOut = PeerArming.ComputeArmedEndpoints(all, bDeadLong, prune, keepAnyway: addr => addr.Equals(b.Address));
        Check(keptByCarveOut.Length == 2, "an unreachable peer we're receiving audio from must stay armed (carve-out)");
        var carveOutMiss = PeerArming.ComputeArmedEndpoints(all, bDeadLong, prune, keepAnyway: _ => false);
        Check(carveOutMiss.Length == 1, "a false carve-out predicate must not rescue a dead peer");

        // The shared signature: order-independent, so list-order churn never causes a pointless re-arm.
        Check(PeerArming.Signature(new[] { b, a }) == PeerArming.Signature(new[] { a, b }),
            "the armed-set signature must be order-independent");

        return "reachable armed; long-unreachable dropped; grace kept; carve-out honoured; signature order-free";
    }

    /// <summary>2026-07-26 security audit: remote-control commands are SEALED with the audio key —
    /// a forged source IP is no longer enough to drive a peer's system volume/mute (which, for our
    /// users, mutes the screen reader). Pins: seal/accept round-trip, wrong-key reject, tampered
    /// reject, legacy-plaintext reject, replay reject, stale reject — and the counter-based nonce
    /// discipline that removes the random-nonce birthday bound on long-lived audio keys.</summary>
    private static string? SealedRemoteControl()
    {
        var key = RemSoundCrypto.DeriveKey("test-password");
        var wrongKey = RemSoundCrypto.DeriveKey("other-password");
        var now = new DateTime(2026, 7, 26, 3, 0, 0, DateTimeKind.Utc);
        var nowSecs = new DateTimeOffset(now).ToUnixTimeSeconds();

        var guard = new ControlReceiveGuard();
        var sealedOk = ControlSealing.Seal(key, RemoteControlKind.SystemMuteToggle, 0, nowSecs);
        // An ABSOLUTE size. Comparing what Seal produced against SealedPayloadBytes compares the
        // constant with itself — Seal derives its length from it — so it could not notice the layout
        // moving. The cross-port contract pins 38 as well; this keeps the sealed-control test able to
        // stand on its own. (Same shape as the EQ clamp and the plugin claim timeout, 2026-08-24.)
        Check(sealedOk.Length == 38,
            $"a sealed control command is 38 bytes on the wire — kind, delta and a timestamp under AES-GCM. The receiver "
            + $"tells sealed from legacy 2-byte plaintext by that exact length (got {sealedOk.Length})");
        Check(guard.TryAccept(key, sealedOk, now, out var kind, out _, out _) && kind == RemoteControlKind.SystemMuteToggle,
            "a genuine sealed command must authenticate and round-trip its kind");
        Check(!guard.TryAccept(key, sealedOk, now, out _, out _, out var whyReplay) && whyReplay.StartsWith("replay"),
            "the SAME packet accepted twice is a replay and must be rejected");

        Check(!new ControlReceiveGuard().TryAccept(wrongKey, ControlSealing.Seal(key, RemoteControlKind.VolumeUp, 5, nowSecs), now, out _, out _, out _),
            "a command sealed with a different password must not authenticate");
        var tampered = ControlSealing.Seal(key, RemoteControlKind.VolumeUp, 5, nowSecs);
        tampered[^1] ^= 0x01;
        Check(!new ControlReceiveGuard().TryAccept(key, tampered, now, out _, out _, out _), "a tampered payload must fail the auth tag");

        Span<byte> legacy = stackalloc byte[RemPacket.ControlPayloadSize];
        RemPacket.WriteControlPayload(legacy, RemoteControlKind.SystemVolumeUp, 5);
        Check(!new ControlReceiveGuard().TryAccept(key, legacy, now, out _, out _, out _),
            "a legacy plaintext control payload must be rejected, never acted on");

        var stale = ControlSealing.Seal(key, RemoteControlKind.VolumeDown, 5, nowSecs - 3600);
        Check(!new ControlReceiveGuard().TryAccept(key, stale, now, out _, out _, out var whyStale) && whyStale.StartsWith("stale"),
            "a captured command replayed an hour later must be rejected as stale");
        var skewed = ControlSealing.Seal(key, RemoteControlKind.VolumeDown, 5, nowSecs - 300);
        Check(new ControlReceiveGuard().TryAccept(key, skewed, now, out _, out _, out _),
            "a command from a peer whose clock is 5 minutes off must still be accepted");
        // A FUTURE-dated command (sender clock ahead, or a crafted timestamp) beyond the skew window
        // must also be rejected — the guard bounds skew in BOTH directions, not just the past.
        var future = ControlSealing.Seal(key, RemoteControlKind.VolumeUp, 5, nowSecs + 3600);
        Check(!new ControlReceiveGuard().TryAccept(key, future, now, out _, out _, out var whyFuture) && whyFuture.StartsWith("stale"),
            "a command dated an hour in the FUTURE must be rejected (skew is bounded both ways)");
        // Replay cache under a sustained burst: 300 distinct genuine commands (> the 256 prune
        // threshold) must all be accepted once and the dict must not reject a fresh nonce as a
        // false replay — i.e. pruning must never evict an entry still inside the skew window.
        var burstGuard = new ControlReceiveGuard();
        var accepted = 0;
        for (var i = 0; i < 300; i++)
        {
            // Vary the timestamp by a second each so every packet has a distinct nonce+content.
            var cmd = ControlSealing.Seal(key, RemoteControlKind.VolumeUp, 1, nowSecs - (i % 60));
            if (burstGuard.TryAccept(key, cmd, now, out _, out _, out _)) accepted++;
        }
        Check(accepted == 300, $"every one of 300 distinct genuine commands must be accepted across the prune threshold (got {accepted})");

        // Nonce discipline: 48-bit random prefix (bytes 0-5) constant within a sequence, 48-bit
        // little-endian counter (bytes 6-11) advancing, and — the cross-session safety that matters
        // — two independent instances draw DIFFERENT prefixes so their counter-0 nonces can't collide
        // under the same long-lived key.
        var seqA = new RemSoundCrypto.NonceSequence();
        var n1 = new byte[12]; var n2 = new byte[12];
        seqA.FillNext(n1); seqA.FillNext(n2);
        Check(!n1.AsSpan().SequenceEqual(n2), "consecutive nonces from one sequence must differ");
        Check(n1.AsSpan(0, 6).SequenceEqual(n2.AsSpan(0, 6)), "the 6-byte prefix must stay constant within a sequence");
        Check(n1[6] == 0 && n2[6] == 1, "the counter (byte 6, little-endian) must advance arithmetically");
        var seqB = new RemSoundCrypto.NonceSequence();
        var m1 = new byte[12]; seqB.FillNext(m1);
        Check(!n1.AsSpan(0, 6).SequenceEqual(m1.AsSpan(0, 6)),
            "two independent NonceSequence instances must draw different prefixes (else same-key counter-0 nonces collide)");

        return "sealed + replay/stale/wrong-key/plaintext all rejected; skew tolerated; nonce prefix 48-bit + per-instance-distinct";
    }

    /// <summary>Release signing (2026-07-27): the updater refuses any release zip whose detached
    /// signature is missing or wrong. Mechanics proven with an ephemeral keypair (round-trip,
    /// tamper, wrong key); the embedded public key must parse; and when the REAL private key is
    /// present on this machine (the publisher's), a signature it produces must verify against the
    /// embedded key — the mismatch that would make every updater refuse a genuine release.</summary>
    private static string? ReleaseSigning()
    {
        var data = new byte[4096];
        new Random(42).NextBytes(data);

        using var ephemeral = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var ephemeralPriv = ephemeral.ExportECPrivateKeyPem();
        var ephemeralPub = ephemeral.ExportSubjectPublicKeyInfoPem();

        var sig = UpdateSignature.SignWithKey(data, ephemeralPriv);
        Check(UpdateSignature.VerifyWithKey(data, sig, ephemeralPub), "a genuine signature must verify");
        var tampered = (byte[])data.Clone();
        tampered[100] ^= 0x01;
        Check(!UpdateSignature.VerifyWithKey(tampered, sig, ephemeralPub), "one flipped byte in the zip must fail verification");
        Check(!UpdateSignature.Verify(data, sig), "a signature by a DIFFERENT key must fail against the embedded release key");
        Check(!UpdateSignature.VerifyWithKey(data, "not-base64!!", ephemeralPub), "garbage signature text must fail, not throw");

        using (var embedded = System.Security.Cryptography.ECDsa.Create())
        {
            embedded.ImportFromPem(UpdateSignature.PublicKeyPem); // throws (= test fails) if the constant is mangled
        }

        var realKeyPath = Environment.GetEnvironmentVariable("REMSOUND_SIGNING_KEY");   // run-tests.ps1 passes it when the key is on this machine
        if (!File.Exists(realKeyPath))
            // Honest SKIP, not a caveat-PASS: the crypto mechanics above passed, but this step's
            // headline job — proving the on-disk private key matches the EMBEDDED public key — did
            // not run without the publisher key, and must show in the SKIPPED line rather than read
            // as "verified". (The real safety net is build-release.ps1's --sign-update self-check,
            // which aborts the publish on a mismatch; this step is the early-warning on the dev box.)
            return Skip("publisher signing key not on this machine — embed-match check did not run (mechanics passed; publish pipeline self-checks regardless)");
        var realSig = UpdateSignature.SignWithKey(data, File.ReadAllText(realKeyPath));
        Check(UpdateSignature.Verify(data, realSig),
            "the on-disk private key MUST match the embedded public key — a mismatch ships a release every updater refuses");
        return "round-trip + tamper + wrong-key + garbage all correct; on-disk private key matches the embedded public key";
    }

    /// <summary>The updater's signature ENFORCEMENT control flow (2026-07-27) — the piece
    /// ReleaseSigning's crypto test can't see: that the updater actually REFUSES a release with no
    /// signature and one whose signature doesn't verify, and only proceeds on a genuine one. Guards
    /// the hijacked-release-stream threat the signing was built for.</summary>
    private static string? UpdaterRefusesUnsignedRelease()
    {
        var zip = new byte[8192];
        new Random(99).NextBytes(zip);

        // No signature asset at all → refused (a genuine 5.6+ release always ships one).
        Check(!RemSoundUpdater.VerifyStagedRelease(zip, signatureUrl: null, signatureBase64: null, log: null),
            "a release with NO signature asset must be refused");
        Check(!RemSoundUpdater.VerifyStagedRelease(zip, signatureUrl: "https://x/RemSound-v9.9.zip.sig", signatureBase64: null, log: null),
            "a signature URL that fetched nothing must be refused");

        // A signature by a DIFFERENT key (an attacker's, or a tampered download) → refused.
        using (var attacker = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
        {
            var forged = UpdateSignature.SignWithKey(zip, attacker.ExportECPrivateKeyPem());
            Check(!RemSoundUpdater.VerifyStagedRelease(zip, "https://x/z.sig", forged, null),
                "a release signed by a NON-release key must be refused (the hijack case)");
        }
        Check(!RemSoundUpdater.VerifyStagedRelease(zip, "https://x/z.sig", "not-valid-base64", null),
            "a garbage signature must be refused, not throw");

        // THE OTHER HALF, on every machine: the gate must ACCEPT a genuine signature, or an updater that refused every
        // release would pass all of the above. Until 2026-09-24 this half only ran where the publisher key was on disk,
        // and returned a pass without it. A throwaway key stands in for the release key through the same gate.
        using (var stand = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256))
        {
            var standPublic = stand.ExportSubjectPublicKeyInfoPem();
            bool StandVerifies(byte[] d, string s) => UpdateSignature.VerifyWithKey(d, s, standPublic);
            var signed = UpdateSignature.SignWithKey(zip, stand.ExportECPrivateKeyPem());
            Check(RemSoundUpdater.VerifyStagedRelease(zip, "https://x/RemSound-v9.9.zip.sig", signed, null, StandVerifies),
                "a release genuinely signed by the trusted key must be ACCEPTED - an updater that refuses everything installs nothing");
            var tampered = (byte[])zip.Clone();
            tampered[^1] ^= 0x5A;
            Check(!RemSoundUpdater.VerifyStagedRelease(tampered, "https://x/RemSound-v9.9.zip.sig", signed, null, StandVerifies),
                "and the same signature over changed bytes must be refused");
        }

        // The embedded release key itself. Only producible with the on-disk private key (Ed's box / this session).
        var realKeyPath = Environment.GetEnvironmentVariable("REMSOUND_SIGNING_KEY");   // run-tests.ps1 passes it when the key is on this machine
        if (!File.Exists(realKeyPath))
            return "no-sig + wrong-key + garbage refused; a genuine signature accepted and a tampered one refused through the same gate "
                 + "(proved with a stand-in key; the embedded release key itself needs the publisher key, not on this machine)";
        var good = UpdateSignature.SignWithKey(zip, File.ReadAllText(realKeyPath));
        Check(RemSoundUpdater.VerifyStagedRelease(zip, "https://x/RemSound-v9.9.zip.sig", good, null),
            "a release genuinely signed by the release key must be accepted");
        // And the SAME good signature over TAMPERED bytes must be refused (integrity, end to end).
        var tamperedZip = (byte[])zip.Clone();
        tamperedZip[0] ^= 0xFF;
        Check(!RemSoundUpdater.VerifyStagedRelease(tamperedZip, "https://x/z.sig", good, null),
            "a valid signature over DIFFERENT bytes must be refused (download tamper)");
        return "no-sig + wrong-key + garbage + tamper all refused; a genuine release accepted";
    }

    /// <summary>Password → key derivation after the v5.7 back-out. Encryption stays mandatory (a
    /// password is required — empty derives nothing), but strength is NOT enforced: ANY non-empty
    /// password derives its key + fingerprint, weak OR strong, so the other ports (iOS / older
    /// desktops on the same 100k derivation) can exchange audio again. The session cache still
    /// returns the same instances on a repeat derive. Pins the 100k iteration count via a known
    /// answer test, so a future accidental change (which would silently break cross-port compat)
    /// fails the gate.</summary>
    private static string? PasswordDerivation()
    {
        // Mandatory encryption: no password → no key. Any non-empty password → a full key + fingerprint.
        Check(RemSoundCrypto.ForPlainPassword("") is (null, null), "no password must derive no key (encryption is mandatory)");
        var (weakKey, weakFp) = RemSoundCrypto.ForPlainPassword("Games");
        Check(weakKey is { Length: 32 } && weakFp is { Length: 8 }, "a WEAK password must still derive a key now (strength is not enforced — v5.7 back-out)");
        var (strongKey, strongFp) = RemSoundCrypto.ForPlainPassword("kettle9tiger42moon");
        Check(strongKey is { Length: 32 } && strongFp is { Length: 8 }, "a strong password derives a key too");
        Check(!weakKey.AsSpan().SequenceEqual(strongKey), "different passwords must derive different keys");

        // Session cache: a repeat derive returns the SAME arrays (not recomputed).
        var again = RemSoundCrypto.ForPlainPassword("kettle9tiger42moon");
        Check(ReferenceEquals(again.Key, strongKey), "a cached derive must return the same key instance, not recompute it");
        var fresh = "melon42anchor";
        Check(!RemSoundCrypto.IsCached(fresh), "an unused password must read as a cache miss");
        RemSoundCrypto.Prewarm(fresh);
        Check(RemSoundCrypto.IsCached(fresh), "Prewarm must populate the cache");

        // The iteration count is part of the key recipe and MUST stay 100k or the other ports (iOS /
        // older desktops) derive a different key from the same password. Pin it directly so an
        // accidental change fails the gate loudly instead of silently breaking cross-port compat.
        Check(RemSoundCrypto.Pbkdf2Iterations == 100_000,
            $"PBKDF2 iterations must stay 100k for cross-port compatibility — got {RemSoundCrypto.Pbkdf2Iterations}");

        return "empty→no key; any non-empty (weak or strong)→key; cache reuses instances; 100k iteration count pinned";
    }

    /// <summary>The relay address-proof (2026-07-27): an AddrCheck cookie arriving at the receiver
    /// must be handed up VERBATIM for the app to echo — that echo is what proves our address to
    /// the relay once it enforces. Also pins the wire type value the relay and client agreed on.</summary>
    private static string? RelayAddrCheckEcho()
    {
        Check((byte)RemPacketType.AddrCheck == 10, "AddrCheck must stay type 10 — the relay builds this byte");

        using var receiver = new RemSound.Receiver.AudioReceiver();
        try { receiver.Start(FreeUdpPort()); }
        catch (Exception ex) { return Skip($"could not start receiver: {ex.Message}"); }
        receiver.SetOutputDevices(Array.Empty<string>());

        byte[]? echoed = null;
        IPEndPoint? echoedTo = null;
        receiver.OnAddrCheckReceived = (packet, length, remote) => { echoed = packet.AsSpan(0, length).ToArray(); echoedTo = remote; };

        // A relay-shaped challenge: v1 header, type AddrCheck, 16-byte cookie.
        var cookie = new byte[16];
        new Random(7).NextBytes(cookie);
        var challenge = new byte[RemPacket.HeaderSize + cookie.Length];
        RemPacket.WriteHeader(challenge, RemPacketType.AddrCheck, 1, 1);
        cookie.CopyTo(challenge, RemPacket.HeaderSize);
        var relayEp = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47830);
        receiver.InjectExternalPacket(challenge, challenge.Length, relayEp);

        Check(echoed is not null && echoed.AsSpan().SequenceEqual(challenge),
            "the challenge must reach the app hook VERBATIM (the echo must carry the exact cookie back)");
        Check(Equals(echoedTo, relayEp), "the hook must carry the source address (that's where the echo goes)");
        return "type pinned at 10; challenge handed up verbatim with its source, ready to echo";
    }

    /// <summary>The "only install updates within this time range" gate (2026-07-26 feature):
    /// same-day windows, past-midnight wraparound, boundary semantics (start in, end out),
    /// the empty-selection rule, the deferred-retry arithmetic, and the list text format.</summary>
    private static string? UpdateInstallWindow()
    {
        static TimeSpan At(int h, int m) => new(h, m, 0);
        const int t0100 = 60, t0600 = 360, t2200 = 1320;

        // Same-day window 01:00–06:00.
        Check(UpdateWindow.IsWithin(At(3, 0), t0100, t0600), "03:00 is inside 01:00-06:00");
        Check(UpdateWindow.IsWithin(At(1, 0), t0100, t0600), "the start minute is INSIDE (inclusive)");
        Check(!UpdateWindow.IsWithin(At(6, 0), t0100, t0600), "the end minute is OUTSIDE (exclusive)");
        Check(!UpdateWindow.IsWithin(At(14, 30), t0100, t0600), "mid-afternoon is outside an overnight window");

        // Wraparound 22:00–06:00 (end before start = spans midnight).
        Check(UpdateWindow.IsWithin(At(23, 30), t2200, t0600), "23:30 is inside 22:00-06:00 (wraps midnight)");
        Check(UpdateWindow.IsWithin(At(2, 0), t2200, t0600), "02:00 is inside 22:00-06:00 (the morning side)");
        Check(!UpdateWindow.IsWithin(At(12, 0), t2200, t0600), "noon is outside 22:00-06:00");

        // start == end → no restriction, never a silent 'updates can never install' trap.
        Check(UpdateWindow.IsWithin(At(12, 0), t0100, t0100), "an empty range must mean unrestricted, not never");

        // Deferred-retry arithmetic: at 14:30 the 01:00 window opens in 10.5 hours; at 00:30 in 30 min.
        Check(UpdateWindow.UntilNextStart(At(14, 30), t0100) == TimeSpan.FromMinutes(630), "14:30 → 01:00 is 10.5 h away");
        Check(UpdateWindow.UntilNextStart(At(0, 30), t0100) == TimeSpan.FromMinutes(30), "00:30 → 01:00 is 30 min away");
        // The boundary: asked AT the start minute, the answer is a whole day, not zero. Untested
        // until 2026-08-24, when changing `mins <= 0` to `mins < 0` left this step green. Zero would
        // arm the deferred-retry timer with no delay at all — a retry loop instead of a wait.
        Check(UpdateWindow.UntilNextStart(At(1, 0), t0100) == TimeSpan.FromHours(24),
            "asked exactly at the start minute, the next opening is a full day away — never zero, which would arm the "
            + "deferred-retry timer with no delay and spin");
        Check(UpdateWindow.UntilNextStart(At(1, 1), t0100) == TimeSpan.FromMinutes(24 * 60 - 1),
            "one minute past the start, the next opening is a day less a minute away");

        Check(UpdateWindow.FormatMinutes(0) == "00:00" && UpdateWindow.FormatMinutes(1425) == "23:45",
            "slot text runs 00:00 through 23:45");
        Check(UpdateWindow.SlotsPerDay == 96, "24 hours in 15-minute steps = 96 list entries");

        return "same-day + wraparound exact; start in, end out; empty = unrestricted; retry timing right";
    }

    /// <summary>The service's startup-volume option (2026-07-26 feature): the boot-once decision
    /// core (apply on the FIRST start after each boot, or every start), and the machine-wide
    /// settings round-trip — including that saving the volume option never clobbers the logging
    /// flag sharing its file (load-modify-save).</summary>
    private static string? ServiceStartupVolume()
    {
        // Decision core. Boot instants within the tolerance are the SAME boot. now is well past any
        // cooldown from lastApplied unless a test sets lastApplied recent.
        var boot = new DateTime(2026, 7, 26, 6, 0, 0, DateTimeKind.Utc);
        var now = new DateTime(2026, 7, 26, 12, 0, 0, DateTimeKind.Utc);
        DateTime? noLast = null;
        Check(!StartupVolume.ShouldApply(false, true, null, boot, noLast, now), "disabled → never applies");
        Check(StartupVolume.ShouldApply(true, true, null, boot, noLast, now), "boot-only with no marker yet → applies (first ever start)");
        Check(!StartupVolume.ShouldApply(true, true, boot.AddSeconds(-30), boot, noLast, now), "boot-only, marker from THIS boot → skipped (a same-boot service restart must not re-blast the volume)");
        Check(StartupVolume.ShouldApply(true, true, boot.AddHours(-9), boot, noLast, now), "boot-only, marker from a PREVIOUS boot → applies again");
        Check(StartupVolume.ShouldApply(true, false, boot.AddSeconds(-30), boot, noLast, now), "every-start mode past the cooldown ignores the boot marker");

        // Re-apply burst guard (the fix for the volume-machine-gunning). A fresh apply within the
        // cooldown of the last one is skipped in BOTH modes; past the cooldown it applies again.
        Check(!StartupVolume.ShouldApply(true, false, null, boot, now.AddMinutes(-1), now),
            "every-restart: a restart 1 min after the last apply must be SKIPPED (burst guard — self-update/deploy/handover churn)");
        Check(StartupVolume.ShouldApply(true, false, null, boot, now.AddMinutes(-10), now),
            "every-restart: a restart 10 min later (past the 5-min cooldown) applies again");
        Check(!StartupVolume.ShouldApply(true, true, boot.AddHours(-9), boot, now.AddMinutes(-1), now),
            "boot-only: even a genuine new boot is held off if the volume was applied seconds ago (double-apply guard — the 14s self-update case)");
        Check(StartupVolume.ShouldApply(true, false, null, boot, now.AddMinutes(5), now),
            "a last-applied stamp in the FUTURE (clock moved back) must not wedge — it still applies");

        // Settings round-trip in a throwaway store; the volume save must preserve the logging flag.
        var savedOverride = ServiceStore.TestDirectoryOverride;
        var tmp = Path.Combine(Path.GetTempPath(), "remsound-selftest-vol-" + Guid.NewGuid().ToString("N"));
        try
        {
            ServiceStore.TestDirectoryOverride = tmp;
            var defaults = ServiceStore.LoadStartupVolume();
            Check(!defaults.Enabled && defaults.BootOnly, "defaults: off (house rule) and boot-only");
            ServiceStore.SaveLoggingEnabled(true);
            ServiceStore.SaveStartupVolume(enabled: true, percent: 140, bootOnly: false);
            var v = ServiceStore.LoadStartupVolume();
            Check(v.Enabled && v.Percent == 100 && !v.BootOnly, "volume settings round-trip, percent clamped to 100");
            Check(ServiceStore.LoadLoggingEnabled(), "saving the volume option must NOT clobber the logging flag in the shared file");
            ServiceStore.SaveLoggingEnabled(false);
            Check(ServiceStore.LoadStartupVolume().Enabled, "saving the logging flag must NOT clobber the volume settings either");

            // Boot marker round-trip.
            Check(ServiceStore.LoadStartupVolumeBootMarker() is null, "no marker yet → null");
            ServiceStore.SaveStartupVolumeBootMarker(boot);
            Check(ServiceStore.LoadStartupVolumeBootMarker() == boot, "the boot marker must round-trip exactly");
        }
        finally { ServiceStore.TestDirectoryOverride = savedOverride; try { Directory.Delete(tmp, recursive: true); } catch { } }

        return "boot-once semantics exact; settings + marker round-trip; shared file never clobbered";
    }

    /// <summary>2026-07-26 resource audit trio: (1) the diagnostic log rolls to a fresh file at its
    /// size cap, so a multi-day always-logging session can never grow one unbounded file; (2) crash
    /// reports are capped at the newest N (nothing ever pruned crash-*.txt before); (3) the
    /// priority-mode scope decision — levers only while streaming, released after the hold-down.</summary>
    private static string? LongRunHygiene()
    {
        // 1. Log rotation at the cap. Tiny cap via the internal seam; verify multiple real files,
        //    that NO line is lost or duplicated across the rolls (integrity — a dropped last-buffered
        //    line would slip past a count-only check), and that concurrent writers can't interleave
        //    (the entire documented reason for writeGate — a single-threaded test never exercises it).
        var createdLogs = new List<string>();
        var log = new RemSoundLog { Enabled = true, RollAfterBytes = 400 };
        try
        {
            const int lineCount = 120;
            for (var i = 0; i < lineCount; i++)
            {
                log.Event($"ROTLINE#{i}# padding padding padding padding padding");
                if (log.Path is { } p && !createdLogs.Contains(p)) createdLogs.Add(p);
            }
            Check(log.RollCount >= 2, $"a 400-byte cap over {lineCount} writes must roll several times (rolled {log.RollCount})");
            Check(createdLogs.Count >= 3, "each roll must continue into a NEW timestamped file");
            Check(createdLogs.All(File.Exists), "every rolled file must exist on disk (the chain, not one giant)");
            // Integrity: read the whole chain back and confirm every ROTLINE#i# appears exactly once.
            log.Dispose(); // flush + close so the last file is fully readable
            var body = string.Concat(createdLogs.Where(File.Exists).Select(File.ReadAllText));
            var missing = Enumerable.Range(0, lineCount).Where(i => CountOccurrences(body, $"ROTLINE#{i}#") != 1).ToList();
            Check(missing.Count == 0, $"every logged line must survive rotation exactly once — {missing.Count} lost/duplicated across the roll");
        }
        finally
        {
            log.Dispose();
            foreach (var f in createdLogs) { try { File.Delete(f); } catch { } }
        }

        // 1b. Concurrency: many threads writing through ONE log must never interleave a line (the
        //     writeGate guarantee). Delete the lock and this is what fails — a count-only test wouldn't.
        var concLogs = new List<string>();
        // Cap high enough that 800 short lines never roll — this case is about the writeGate
        // interleave guarantee, not rotation, so keep it to one file and capture every path anyway.
        var clog = new RemSoundLog { Enabled = true, RollAfterBytes = 4 * 1024 * 1024 };
        try
        {
            const int threads = 4, perThread = 200;
            Parallel.For(0, threads, t =>
            {
                for (var i = 0; i < perThread; i++)
                {
                    clog.Event($"T{t}L{i}-nointerleave-nointerleave-nointerleave");
                    if (clog.Path is { } p && !concLogs.Contains(p)) concLogs.Add(p);
                }
            });
            clog.Dispose();
            var lines = concLogs.Where(File.Exists).SelectMany(File.ReadAllLines).ToList();
            var payload = lines.Where(l => l.Contains("-nointerleave")).ToList();
            Check(payload.Count == threads * perThread,
                $"every concurrent write must be its own intact line ({threads * perThread} expected, got {payload.Count} — interleave = torn lines)");
            Check(payload.All(l => CountOccurrences(l, "-nointerleave") == 3),
                "no line may contain a fragment of another (torn/interleaved write detector)");
        }
        finally
        {
            clog.Dispose();
            foreach (var f in concLogs) { try { File.Delete(f); } catch { } }
        }

        // 2. Crash-report cap: 14 fake reports → newest 10 survive.
        var tmp = Path.Combine(Path.GetTempPath(), "remsound-selftest-crash-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            for (var i = 0; i < 14; i++)
            {
                var f = Path.Combine(tmp, $"crash-2026072{i % 10}-{i:D6}.txt");
                File.WriteAllText(f, "fake");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-14 + i));
            }
            var deleted = LogMaintenance.PruneCrashReports(tmp, keep: 10);
            var left = Directory.GetFiles(tmp, "crash-*.txt");
            Check(deleted == 4 && left.Length == 10, $"14 crash files pruned to the newest 10 (deleted {deleted}, left {left.Length})");
            var oldest = left.Select(f => File.GetLastWriteTimeUtc(f)).Min();
            Check(oldest > DateTime.UtcNow.AddDays(-11), "the OLDEST files must be the ones pruned");
        }
        finally { try { Directory.Delete(tmp, recursive: true); } catch { } }

        // 3. The streaming scope (the pure core the 1 Hz tick drives): the fast timer only while audio moves. (The profile's
        // high-priority setting that shared it was removed 2026-09-29.)
        var now = new DateTime(2026, 7, 26, 4, 0, 0, DateTimeKind.Utc);
        Check(MainForm.FastTimerShouldHold(now.AddSeconds(-1), now), "streaming → held");
        Check(MainForm.FastTimerShouldHold(now.AddSeconds(-20), now), "a quiet spell inside the hold-down must NOT release (no flapping)");
        Check(!MainForm.FastTimerShouldHold(now.AddMinutes(-5), now), "idle past the hold-down → released (idle in the tray asks nothing of Windows)");
        Check(typeof(Profile).GetProperty(nameof(Profile.PriorityMode)) is { } retired
              && retired.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false).Length == 1,
            "the retired high-priority field is kept only to read old profiles, never written as false");
        Check(typeof(RemSoundSettingsStore).GetMethod("LoadPriorityMode") is null, "nothing may read the retired high-priority setting");

        return "log rolls at cap into a file chain; crash pile capped at newest 10; the fast timer scoped to streaming; high priority retired";
    }

    /// <summary>The icacls contract for the service-folder lockdown (cross-user LPE fix): inheritance
    /// stripped (kills the CREATOR OWNER hole), exactly SYSTEM + Administrators + the installing user
    /// granted, recursive. And the SID recording round-trips with garbage rejected.</summary>
    private static string? ServiceDirHardeningArgs()
    {
        var args = ServiceControl.BuildServiceDirAclArgs(@"C:\ProgramData\RemSound\service", "S-1-5-21-111-222-333-1001");
        Check(args.Contains("/inheritance:r"), "must strip inherited ACEs — the CREATOR OWNER grant is the hole");
        Check(args.Contains("*S-1-5-18:(OI)(CI)F"), "SYSTEM keeps Full (the service runs here)");
        Check(args.Contains("*S-1-5-32-544:(OI)(CI)F"), "Administrators keep Full");
        Check(args.Contains("*S-1-5-21-111-222-333-1001:(OI)(CI)(M)"), "the installing user keeps Modify (profile saves + test builds)");
        // REGRESSION PIN (the 5.6 file-wedging bug): the folder lockdown must NOT sweep /T — its
        // (OI)(CI) grants are inherit-only on files, so a /T sweep leaves every existing file with an
        // effectively EMPTY ACL (unreadable even by SYSTEM). Existing children are rebuilt by the
        // separate /reset pass instead.
        Check(!args.Contains("/T"), "the folder lockdown must NOT recurse — a /T sweep wedges every existing file (5.6 bug)");
        Check(args.Split("/grant").Length == 4, "exactly three grants — nobody else survives the reset");
        var reset = ServiceControl.BuildResetChildrenArgs(@"C:\ProgramData\RemSound\service");
        Check(reset.Contains(@"service\*""") && reset.Contains("/reset") && reset.Contains("/T") && reset.Contains("/C"),
            $"children must be rebuilt as purely-inherited, recursively, continuing past errors (got: {reset})");

        var savedOverride = ServiceStore.TestDirectoryOverride;
        var tmp = Path.Combine(Path.GetTempPath(), "remsound-selftest-sid-" + Guid.NewGuid().ToString("N"));
        try
        {
            ServiceStore.TestDirectoryOverride = tmp;
            Check(ServiceStore.LoadInstallingUserSid() is null, "no recorded SID must read back null");
            ServiceStore.SaveInstallingUserSid("S-1-5-21-111-222-333-1001");
            Check(ServiceStore.LoadInstallingUserSid() == "S-1-5-21-111-222-333-1001", "the recorded SID must round-trip");
            ServiceStore.SaveInstallingUserSid("not-a-sid \"quotes\"");
            Check(ServiceStore.LoadInstallingUserSid() is null, "garbage in the SID file must be ignored, never fed to icacls");
        }
        finally { ServiceStore.TestDirectoryOverride = savedOverride; try { Directory.Delete(tmp, recursive: true); } catch { } }

        return "inheritance stripped; SYSTEM/Admins/installing-user only; SID recorded + garbage-proofed";
    }

    /// <summary>The full life of the 5.6 wrong-owner bug, reproduced for real in a scratch folder and
    /// healed by the 5.8 repair — with the SAME icacls arguments the shipping code runs, just aimed at a
    /// throwaway directory. Proves: (1) a folder locked to somebody else genuinely denies this process's
    /// writes; (2) the app-side probe reports it broken; (3) re-applying the lockdown naming the REAL
    /// user (the repair core) restores access; (4) the probe then reports healthy. The lockout half needs
    /// a non-elevated run (elevated, the Administrators Full grant applies to us and nothing can lock us
    /// out) — under elevation those two assertions are skipped, the rest still prove the repair.</summary>
    private static string? ServiceAccessRepairLoop()
    {
        string? mySid = null;
        var elevated = false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            mySid = id.User?.Value;
            elevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }
        if (!ServiceControl.IsValidUserSid(mySid)) throw new StepSkipped("current identity has no user SID (unusual account) - cannot exercise the ACL loop");

        var dir = Path.Combine(Path.GetTempPath(), "remsound-selftest-repair-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(dir, "service-profile.json");
        var logFile = Path.Combine(dir, "logs", "service.log");
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(profile, "{}");
        File.WriteAllText(logFile, "hello");
        try
        {
            Check(ServiceControl.CanWriteDirectory(dir), "a fresh folder must probe healthy");

            // 1a. Reproduce the 5.6 FILE-WEDGING bug exactly: apply the lockdown spec to a FILE — which
            // is what the old /T sweep did to every existing file. The (OI)(CI) grants are inherit-only
            // on a file, so its effective ACL empties: unreadable by everyone (the Jonathan case,
            // 2026-08-06 — Notepad refusing his own logs, the app unable to rewrite its profile).
            var wedge = RunIcaclsForTest(ServiceControl.BuildServiceDirAclArgs(profile, "S-1-5-32-546"));
            Check(wedge == 0, $"the file-wedge reproduction icacls must apply (exit {wedge})");
            var wedged = false;
            try { File.ReadAllText(profile); } catch (UnauthorizedAccessException) { wedged = true; }
            Check(wedged, "the wedged file must genuinely deny reads — even to administrators (this IS the shipped 5.6 bug)");

            // 1b. Reproduce the wrong-owner lockdown on the folder (Guests stands in for the separate
            // admin account whose identity the 5.6 install recorded instead of the real user's).
            var brk = RunIcaclsForTest(ServiceControl.BuildServiceDirAclArgs(dir, "S-1-5-32-546"));
            Check(brk == 0, $"the wrong-owner lockdown icacls must apply (exit {brk})");

            // 2. Detect — the app's startup probe. (Skipped under elevation: the Administrators grant
            // means an elevated run can't be locked out of the folder.)
            if (!elevated)
                Check(!ServiceControl.CanWriteDirectory(dir), "the probe must report the wrong-owner folder as broken");

            // 3. Repair: the EXACT shipped sequence (DoRepairAccess minus the takeown — the test owns
            // the scratch folder, which carries the same right to rewrite its permissions).
            Check(ServiceControl.ApplyServiceDirAcl(dir, mySid!, _ => { }), "the repair sequence must apply cleanly");

            // 4. Verify: folder writable again, wedged profile readable again, log readable again.
            Check(ServiceControl.CanWriteDirectory(dir), "after repair the probe must report healthy");
            Check(File.ReadAllText(profile) == "{}", "the repair must heal the wedged profile file (children reset → real inherited access)");
            Check(File.ReadAllText(logFile) == "hello", "the log file must be readable after repair");
            return elevated
                ? "wedged file reproduced + healed; folder repair proven (elevated run: folder-lockout detection skipped)"
                : "wrong owner + wedged file reproduced → probe says broken → one repair heals both → probe says healthy";
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch
            {
                // A failed half-way state can leave us without delete rights; owner can always reset.
                try { RunIcaclsForTest($"\"{dir}\" /reset /T /C"); Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    private static int RunIcaclsForTest(string arguments)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "icacls.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        return p.WaitForExit(30000) ? p.ExitCode : -1;
    }

    /// <summary>The 5.8 wrong-owner fix's pure pieces. The elevated helper must be TOLD who the user is
    /// (its own token is whoever approved the UAC prompt — under over-the-shoulder elevation NOT the
    /// person at the keyboard), so: the non-elevated side appends --as-user with its SID; the parse
    /// accepts only genuine user SIDs (service identities and built-in groups rejected — granting those
    /// would defeat the lockdown); and the logs-read grants let every account read logs (read-only)
    /// while the profile stays locked.</summary>
    private static string? ElevatedIdentityPassThrough()
    {
        const string user = "S-1-5-21-111-222-333-1001";

        // SID validation: real users in, machine identities and groups out.
        Check(ServiceControl.IsValidUserSid(user), "a normal local/domain user SID must be accepted");
        Check(ServiceControl.IsValidUserSid("S-1-12-1-1-2-3-4"), "an Entra (Azure AD) user SID must be accepted");
        Check(!ServiceControl.IsValidUserSid("S-1-5-18") && !ServiceControl.IsValidUserSid("S-1-5-19") && !ServiceControl.IsValidUserSid("S-1-5-20"),
            "SYSTEM/LocalService/NetworkService must be rejected (granting the service's own identity defeats the lockdown)");
        Check(!ServiceControl.IsValidUserSid("S-1-5-32-544") && !ServiceControl.IsValidUserSid("S-1-5-32-545"),
            "built-in groups must be rejected (a group grant re-opens the every-account hole)");
        Check(!ServiceControl.IsValidUserSid(null) && !ServiceControl.IsValidUserSid("") && !ServiceControl.IsValidUserSid("garbage") && !ServiceControl.IsValidUserSid("S-1-"),
            "null/empty/garbage must be rejected");

        // Argument parse: the value after --as-user, validated; missing/valueless/invalid → null.
        Check(ServiceControl.ParseAsUserSid([ServiceControl.InstallVerb, ServiceControl.AsUserArg, user]) == user,
            "--as-user <sid> must parse");
        Check(ServiceControl.ParseAsUserSid([ServiceControl.InstallVerb]) is null, "absent --as-user must parse as null");
        Check(ServiceControl.ParseAsUserSid([ServiceControl.InstallVerb, ServiceControl.AsUserArg]) is null, "valueless --as-user must parse as null");
        Check(ServiceControl.ParseAsUserSid([ServiceControl.AsUserArg, "S-1-5-18"]) is null, "an invalid --as-user value must parse as null, not be trusted");

        // The non-elevated side builds "<verb> --as-user <own sid>" (when this process has a user SID).
        var built = ServiceControl.BuildElevatedArguments(ServiceControl.RepairVerb);
        Check(built.StartsWith(ServiceControl.RepairVerb, StringComparison.Ordinal), "the verb must come first");
        string? mySid = null;
        try { mySid = WindowsIdentity.GetCurrent().User?.Value; } catch { }
        if (ServiceControl.IsValidUserSid(mySid))
            Check(built == $"{ServiceControl.RepairVerb} {ServiceControl.AsUserArg} {mySid}", $"the built arguments must introduce this user (got: {built})");

        // Logs stay readable: read-only grant to all Users on logs\ (inherited) + the events file; no write.
        var logs = ServiceControl.BuildLogsReadAclArgs(@"C:\ProgramData\RemSound\service");
        Check(logs.Contains(@"service\logs""", StringComparison.Ordinal), "the grant must target the logs subfolder");
        Check(logs.Contains("*S-1-5-32-545:(OI)(CI)(RX)", StringComparison.Ordinal), "all Users get inherited read-and-traverse only");
        Check(!logs.Contains("/T"), "no /T — inheritable ACEs propagate to existing files on apply; a /T sweep would stamp files with useless inherit-only ACEs (5.6 lesson)");
        Check(!logs.Contains("(M)") && !logs.Contains("(F)") && !logs.Contains("(W)"), "the logs grant must carry no write");
        var events = ServiceControl.BuildEventsLogReadAclArgs(@"C:\ProgramData\RemSound\service");
        Check(events.Contains("service-events.log", StringComparison.Ordinal) && events.Contains("*S-1-5-32-545:(RX)", StringComparison.Ordinal),
            "the events file gets Users read");
        Check(!events.Contains("(M)") && !events.Contains("(F)"), "the events grant must carry no write");

        return "identity travels by argument and only real user SIDs are trusted; logs readable by every account, read-only";
    }

    /// <summary>Every control under <paramref name="root"/>, however deep.</summary>
    private static IEnumerable<Control> AllControls(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var inner in AllControls(c)) yield return inner;
        }
    }

    /// <summary>The About box's release-notes text must stay small: the full history reached ~70 KB in
    /// one TextBox and reading a control value that size CRASHES some screen readers (reported
    /// 2026-08-11). The box shows only the newest five version blocks, with a pointer to the full
    /// history; this pins both the trim logic and the real shipped text's size so the crash can't
    /// quietly come back as releases accumulate.</summary>
    private static string? AboutBoxNotesTrimmed()
    {
        // The trim logic on synthetic notes: 7 blocks in, 5 out, pointer appended; fewer than the
        // limit passes through untouched.
        var synthetic = string.Join("\r\n\r\n", Enumerable.Range(1, 7).Select(i => $"RemSound v9.{i}\r\n\r\nNotes for release {i}."));
        var trimmed = AboutDialog.TrimToLastVersions(synthetic, 5);
        Check(trimmed.Split('\n').Count(l => l.TrimEnd('\r').StartsWith("RemSound v", StringComparison.Ordinal)) == 5,
            "seven version blocks must trim to exactly five");
        Check(trimmed.Contains("RemSound v9.5") && !trimmed.Contains("RemSound v9.6"),
            "the fifth-newest block stays, the sixth is cut");
        Check(trimmed.Contains("releases page"), "the cut must end with a pointer to the full history");
        Check(AboutDialog.TrimToLastVersions("RemSound v1.0\r\nOnly one.", 5) == "RemSound v1.0\r\nOnly one.",
            "notes with fewer blocks than the limit pass through unchanged");

        // The REAL dialog's text box, as a screen reader reads it: exactly five versions shown, small enough to read safely.
        // Read off the built dialog, not recomputed here - a dialog that put the raw notes in its box, or changed how many
        // versions it shows, would pass a recomputation (found 2026-09-24).
        string shown;
        using (var about = new AboutDialog())
        {
            var box = AllControls(about).OfType<TextBox>().OrderByDescending(t => t.Text.Length).FirstOrDefault();
            Check(box is not null, "the About box must have its notes in a text box a screen reader can read");
            shown = box!.Text;
        }
        var versions = shown.Split('\n').Count(l => l.TrimEnd('\r').StartsWith("RemSound v", StringComparison.Ordinal));
        Check(versions == 5, $"the shipped About text must show exactly 5 versions (got {versions})");
        Check(shown.Length < 10_000, $"the shipped About text must stay well under screen-reader-crashing size (got {shown.Length} chars)");
        // What it shows calls the jitter buffer by its name: "latency control" was renamed on 2026-08-23, because Total latency
        // is a different number (merged here from its own step, 2026-09-28).
        Check(!shown.Contains("latency control", StringComparison.OrdinalIgnoreCase),
            "the About box must not call the jitter buffer the \"latency control\" - Total latency is a different number");
        // Only the newest releases are compiled in; the history lives in the repository (merged here, 2026-09-28).
        var compiled = AboutDialog.ReleaseNotesForTest.Split('\n').Count(l => l.TrimEnd('\r').StartsWith("RemSound v", StringComparison.Ordinal));
        Check(compiled <= 6, $"the app must carry only the newest releases' notes (it carries {compiled}); older ones belong in RELEASE_HISTORY.md");
        if (FindSourceRoot() is { } root)
            Check(File.Exists(Path.Combine(root, "RELEASE_HISTORY.md")) && File.ReadAllText(Path.Combine(root, "RELEASE_HISTORY.md")).Contains("RemSound v1.0", StringComparison.Ordinal),
                "the older release notes must be kept in the repository once they leave the exe");
        return $"shipped About text: 5 versions, {shown.Length} chars (was ~70,000 — the screen-reader crash); no \"latency control\"; "
             + $"{compiled} releases compiled in, the rest in RELEASE_HISTORY.md";
    }

    /// <summary>The auto-tune's descent policy. The safety property matters more than the speed one:
    /// it must NEVER take the target below the measured need, however inviting the low-water mark
    /// looks — that's the line between "converges quickly" and "sheds the cushion and clicks". Speed
    /// is pinned too, because the whole point was that a silly value used to take twenty-plus ticks
    /// to unwind (Ed, 2026-08-15). Scored end-to-end against the old crawl by the latency lab (removed 2026-09-13).</summary>
    private static string? AutoTuneDescentPolicy()
    {
        // SAFETY — the floor is the measurement, and nothing argues it down.
        Check(AutoTuneDescent.NextTarget(500, 40, lowWaterMs: 460, sampleCount: 15, consecutiveCleanTicks: 10) >= 40,
            "a descent must never go below the recommendation, however much cushion looks unused");
        Check(AutoTuneDescent.NextTarget(60, 55, lowWaterMs: 500, sampleCount: 60, consecutiveCleanTicks: 99) >= 55,
            "an absurd low-water reading must not punch through the floor either");
        Check(AutoTuneDescent.NextTarget(40, 40, lowWaterMs: 30, sampleCount: 15, consecutiveCleanTicks: 9) == 40,
            "at the recommendation, hold — no drift below it");
        Check(AutoTuneDescent.NextTarget(30, 90, lowWaterMs: 5, sampleCount: 15, consecutiveCleanTicks: 9) == 30,
            "a RAISE is not this function's job — it must hand back unchanged");

        // A SILLY SETTING — more than 100 ms over the need — goes straight to the need and its headroom, evidence or none
        // (Ed, 2026-09-28: "you want it to snap back down"; AutoTuneDescent.SillyAboveNeedMs).
        var silly = AutoTuneDescent.NextTarget(500, 20, lowWaterMs: -1, sampleCount: 0, consecutiveCleanTicks: 0);
        Check(silly == 20 + AutoTuneDescent.Default.HeadroomMs, $"500 ms against a need of 20 must go straight to the need and its headroom ({silly})");

        // EVIDENCE GATING — within 100 ms of the need, a big step needs history AND a clean run; otherwise step gently.
        var noHistory = AutoTuneDescent.NextTarget(110, 20, lowWaterMs: 90, sampleCount: 2, consecutiveCleanTicks: 9);
        var dirtyRun = AutoTuneDescent.NextTarget(110, 20, lowWaterMs: 90, sampleCount: 15, consecutiveCleanTicks: 0);
        var confident = AutoTuneDescent.NextTarget(110, 20, lowWaterMs: 90, sampleCount: 15, consecutiveCleanTicks: 9);
        Check(confident < dirtyRun && confident < noHistory,
            $"confident evidence must move further than thin evidence (confident={confident}, dirty={dirtyRun}, noHistory={noHistory})");
        Check(dirtyRun < 110 && noHistory < 110, "even without evidence it must still make progress, not stall");
        Check(AutoTuneDescent.NextTarget(110, 20, lowWaterMs: -1, sampleCount: 15, consecutiveCleanTicks: 9) < 110,
            "an unknown low-water mark must fall back to a gentle step, not a stall");

        // SPEED — from a silly value, a confident descent converges in a handful of ticks, not ~100.
        var current = 500;
        var ticks = 0;
        while (current > 25 && ticks < 200)
        {
            var next = AutoTuneDescent.NextTarget(current, 20, Math.Max(0, current - 20), 15, 10);
            if (Math.Abs(next - current) < 5) break;
            current = next;
            ticks++;
        }
        Check(ticks <= 12, $"500ms → ~20ms must converge in a handful of ticks (took {ticks}; the old fixed crawl took ~96)");
        Check(current >= 20, $"...and must land at or above the measured need (landed {current}ms)");

        // PHASE 2 — the creep. The fast phase deliberately stops a margin above the measured need;
        // the creep then keeps probing for that margin, each step validated by a quiet spell, so the
        // tuner ends where the hardware actually wants to be rather than where a constant guessed.
        // Ed, 2026-08-15: "that does feel wasteful... the old one would have continued shaving back".
        var creep = new AutoTuneDescent.CreepState();
        var cur = 60;   // already settled near the need
        var creepTicks = 0;
        var clean = 20; // a long quiet spell — the creep is earned, never automatic
        while (cur > 30 && creepTicks < 200)
        {
            var n = AutoTuneDescent.NextTarget(cur, 30, Math.Max(0, cur - 30), 15, clean, policy: null, creep: creep);
            creepTicks++;
            if (n == cur) continue;   // waiting out its validating interval
            cur = n;
        }
        Check(cur <= 32, $"the creep must keep shaving down to the measured need, not stop at the comfortable margin (stopped at {cur}ms)");
        Check(creepTicks > 10, "the creep must be SLOW — each step earned by a quiet spell, not a second fast descent");

        // A creep step that costs a shortfall must set a floor for THIS machine, and stick.
        var learned = new AutoTuneDescent.CreepState();
        learned.NoteShortfallAt(35, 35);
        Check(learned.DiscoveredFloorMs > 35, "a shortfall must raise the learned floor above where it happened");
        var held = AutoTuneDescent.NextTarget(60, 20, lowWaterMs: 40, sampleCount: 15, consecutiveCleanTicks: 30, policy: null, creep: learned);
        Check(held >= learned.DiscoveredFloorMs,
            $"after a shortfall the tuner must never descend back through the learned floor (went to {held}ms, floor {learned.DiscoveredFloorMs}ms)");
        Check(AutoTuneDescent.NextTarget(learned.DiscoveredFloorMs, 20, 30, 15, 30, policy: null, creep: learned) == learned.DiscoveredFloorMs,
            "...and must hold AT the learned floor rather than creeping under it");
        learned.Reset();
        Check(learned.DiscoveredFloorMs == 0, "a new stream is new conditions — the learned floor must not outlive them");

        // The old crawl for comparison, so the gate records what changed.
        var oldTicks = (500 - 20) / 5;
        return $"floor never breached; fast descent {ticks} ticks vs the old crawl's {oldTicks}; creep reaches the need and stops at a learned floor";
    }

    /// <summary>THE STALE-STATE FAULTS. Three of the six problems found in the 2026-08-22 audit were
    /// the same shape: state the tuner kept while it was NOT running, then acted on as if it had been
    /// watching all along.
    ///
    /// <para>The underrun counter is a lifetime total. Nothing moved a lane's baseline while auto-tune
    /// was off, or while that lane had no sessions, so the first tick afterwards saw the whole backlog
    /// as one tick's worth of trouble — Ed's log has a tick reporting 1772 of them. Under the old rules
    /// that wasted a tick; once underruns began to RAISE the buffer, it meant jacking the latency up on
    /// evidence from before the tuner existed. The same hole sat behind the user-move pause, which
    /// returned without banking the counters.</para>
    ///
    /// <para>And the two lanes shared one set of evidence windows, in the mode whose entire purpose is
    /// tuning them independently.</para></summary>
    private static string? AutoTuneStaleStateGuards()
    {
        MainForm? form = null;
        try
        {
            var profile = Profile.NewBlank();
            profile.Password = RemSoundCrypto.Obfuscate("autotune-state-test");
            try { form = new MainForm(null, profile, null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }

            // --- Each lane owns its evidence -----------------------------------------------------
            Check(form.LaneEvidenceIsSeparateForTest(),
                "each lane must own its render-period window, its buffer low-water window and its learned floor - "
              + "sharing them let ASIO be sized by WASAPI's much slower callback period, which is the opposite of "
              + "what independently-tuned lanes are for");

            // --- ...and what one lane learns stays on that lane, in the window's own memory (merged from the old "The two
            // auto-tunes stay independent", which compared two fresh objects and so could only fail if the type went static).
            form.CreepForTest(RenderRoute.AsioLane).NoteShortfallAt(60, 60);
            var asioFloor = form.CreepForTest(RenderRoute.AsioLane).DiscoveredFloorMs;
            Check(asioFloor > 60, $"the ASIO lane, short at 60 ms, must learn a floor above it ({asioFloor} ms)");
            Check(form.CreepForTest(RenderRoute.WasapiLane).DiscoveredFloorMs == 0,
                $"and the WASAPI lane must learn nothing from it (it has a floor of {form.CreepForTest(RenderRoute.WasapiLane).DiscoveredFloorMs} ms)");
            var asioNext = AutoTuneDescent.NextTarget(80, 20, lowWaterMs: 60, sampleCount: 15, consecutiveCleanTicks: 30, policy: null, creep: form.CreepForTest(RenderRoute.AsioLane));
            var wasapiNext = AutoTuneDescent.NextTarget(80, 20, lowWaterMs: 60, sampleCount: 15, consecutiveCleanTicks: 30, policy: null, creep: form.CreepForTest(RenderRoute.WasapiLane));
            Check(asioNext >= asioFloor && wasapiNext < asioNext,
                $"so the untroubled lane may still descend past the troubled one's floor (WASAPI {wasapiNext} ms, ASIO {asioNext} ms)");
            var probesBefore = form.CreepForTest(RenderRoute.AsioLane).TicksSinceProbe;
            for (var i = 0; i < 3; i++) AutoTuneDescent.NextTarget(45, 30, 15, 15, 30, policy: null, creep: form.CreepForTest(RenderRoute.WasapiLane));
            Check(form.CreepForTest(RenderRoute.AsioLane).TicksSinceProbe == probesBefore, "one lane's creep probes must not move the other's schedule");

            // --- A fresh lane owes a baseline before it may act ----------------------------------
            foreach (var route in new[] { RenderRoute.WasapiLane, RenderRoute.AsioLane, RenderRoute.Mixed })
            {
                form.ResetLaneForTest(route);
                Check(form.LaneNeedsBaselineForTest(route),
                    $"{route}: a lane whose conditions just changed must take a BASELINE reading before acting - "
                  + "the underrun counter is a lifetime total and everything on it predates these conditions");
            }

            // --- ...and switching the tuner ON re-arms every lane, however it was left ------------
            // Driven through the real enable path - the TICK BOX a person ticks - not a shortcut: arming hangs off that path, and
            // a test that armed them directly would not notice if the wiring came apart. Until 2026-09-24 this said so and
            // used a seam that set the field and started the timer itself, skipping the tick box's handler.
            var tuneBox = Require(FieldOf<CheckBox>(form, "continuousTuneBox"), "MainForm.continuousTuneBox not found - point this at the auto-tune tick box");
            tuneBox.Checked = false;
            foreach (var route in new[] { RenderRoute.WasapiLane, RenderRoute.AsioLane, RenderRoute.Mixed })
                form.ClearLaneBaselineForTest(route);
            tuneBox.Checked = true;
            foreach (var route in new[] { RenderRoute.WasapiLane, RenderRoute.AsioLane, RenderRoute.Mixed })
                Check(form.LaneNeedsBaselineForTest(route),
                    $"{route}: switching auto-tune on must re-arm the baseline - the counter has been climbing the "
                  + "whole time it was off, and that backlog is not this tick's evidence");

            tuneBox.Checked = false;   // leave the form as it was found
            return "each lane owns its evidence and its learned floor - a shortfall on ASIO teaches WASAPI nothing, in the window's "
                 + "own memory; a reset lane owes a baseline reading before it acts; switching the tuner on re-arms all three lanes "
                 + "through the real enable path";
        }
        finally { try { form?.Dispose(); } catch { } }
    }

    /// <summary>EVERY VALUE A CONTROL OFFERS MUST SURVIVE BEING SAVED.
    ///
    /// <para>The auto-tune interval dropdown offered "3 seconds", the app honoured it for the whole
    /// session, and it silently reverted to 5 on reload — the store clamped it to 5 going out and
    /// rejected anything under 5 coming back. Ed hit it on 2026-08-22: "why the hell can I not save
    /// the auto tune check delay as 3 seconds? I've saved the profile but it always jumps back."</para>
    ///
    /// <para>Written as a LOOP over the offered values rather than a check of the one that broke,
    /// because the fault was never really about 3 seconds — it was a control and a store disagreeing
    /// about what is allowed, and that can happen at either end of any list.</para></summary>
    private static string? AutoTuneIntervalRoundTrips()
    {
        var scratch = Path.Combine(Path.GetTempPath(), "remsound-interval-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (AppConfig.UseThrowawayUserDataDirectory(scratch))
            {
                var store = new RemSoundSettingsStore("RemSound");

                // Exactly what the dropdown lists, in MainForm's own order.
                foreach (var offered in new[] { 3, 5, 10, 15, 30 })
                {
                    store.SaveContinuousAutoTuneIntervalSec(offered);
                    var readBack = store.LoadContinuousAutoTuneIntervalSec();
                    Check(readBack == offered,
                        $"the dropdown offers {offered} seconds, so saving it must give {offered} back - got {readBack}. "
                      + "A control offering a value its store refuses is broken, whichever end disagrees");
                }

                // The floor the store enforces must BE the floor the dropdown offers, not a second
                // opinion about it. Pinned so the two can never drift apart again.
                Check(RemSoundSettingsStore.MinAutoTuneIntervalSec == 3,
                    $"the store's minimum must match the shortest interval the dropdown offers (store says {RemSoundSettingsStore.MinAutoTuneIntervalSec})");

                // Out of range in both directions still has to be handled, not stored blindly - a
                // hand-edited profile must not be able to set a zero-second tick.
                store.SaveContinuousAutoTuneIntervalSec(0);
                Check(store.LoadContinuousAutoTuneIntervalSec() >= RemSoundSettingsStore.MinAutoTuneIntervalSec,
                    "a nonsense value must be clamped, not accepted - a zero-second interval would spin the tuner");
                store.SaveContinuousAutoTuneIntervalSec(9999);
                Check(store.LoadContinuousAutoTuneIntervalSec() <= 60, "and the same at the top end");

                // THE REAL DROPDOWN, both ways. The list above is copied by hand; the dropdown's own row-to-seconds and
                // seconds-to-row switches, where Ed's "jumps back to 5" bug lived, were never run (found 2026-09-24). So
                // choose each row in a real main window, then build a fresh one from what was saved and read its row back.
                List<string> rows;
                MainForm first;
                try { first = new MainForm(null, Profile.NewBlank(), null, null, headless: true); }
                catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
                using (first)
                {
                    var box = Require(FieldOf<ComboBox>(first, "continuousIntervalBox"), "MainForm.continuousIntervalBox not found - point this test at the auto-tune interval dropdown");
                    rows = box.Items.Cast<object>().Select(o => o.ToString() ?? "").ToList();
                }
                Check(rows.Count >= 3, $"the dropdown must offer its intervals ({rows.Count} rows)");
                // The interval is saved WITH THE PROFILE, as Ed saves it: so choose the row, save the profile through the window's
                // own save body, and open that profile in a fresh window, as starting RemSound on it or switching to it does.
                foreach (var row in rows)
                {
                    Profile saved;
                    using (var chooser = new MainForm(null, Profile.NewBlank(), null, null, headless: true))
                    {
                        var box = FieldOf<ComboBox>(chooser, "continuousIntervalBox")!;
                        box.SelectedIndex = box.Items.Cast<object>().Select(o => o.ToString()).ToList().IndexOf(row);
                        saved = chooser.CaptureProfileForTest("interval " + row);
                    }
                    // Loading a profile builds a new main window with it - the same path as starting RemSound on that profile.
                    using var reloaded = new MainForm(null, saved, saved.Title, null, headless: true);
                    var shown = FieldOf<ComboBox>(reloaded, "continuousIntervalBox")!.SelectedItem?.ToString();
                    Check(shown == row, $"choosing \"{row}\" in the real dropdown must still read \"{row}\" when RemSound starts again (it reads \"{shown}\")");
                }
            }
            return "all five offered intervals (3, 5, 10, 15, 30 seconds) survive a save and reload; the store's floor matches the dropdown's; nonsense is clamped; "
                 + "and every row of the REAL dropdown, chosen in one main window, is the row a fresh one shows";
        }
        finally { try { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); } catch { } }
    }

    /// <summary>AUTO-TUNE MUST CLIMB OUT OF TROUBLE, NOT FREEZE IN IT.
    ///
    /// <para>Ed set the jitter buffer to 20 ms on 2026-08-22, switched auto-tune on, and it never
    /// moved — for six minutes, while the buffer underran hundreds of times a tick. Fifteen ticks,
    /// fourteen of them logged "skipping (N new underruns since last tick)". The fifteenth happened to
    /// be clean, and it went 20 to 37 immediately and settled.</para>
    ///
    /// <para>The guard that skipped is right for LOWERING: never shave the buffer on the back of a
    /// second where it already ran out. But it returned without doing anything, so it blocked raising
    /// too — and an underrun is the strongest evidence there is that the buffer is too thin. The one
    /// condition proving a raise was needed was the one preventing it.</para>
    ///
    /// <para>This drives the learned floor, which is what the raise now acts on, and pins the two
    /// directions apart: shortfalls must push the floor UP, and a descent must never cross it.</para></summary>
    private static string? AutoTuneClimbsOutOfTrouble()
    {
        // Every tick that runs short records where it ran short. That is the evidence the raise uses.
        var creep = new AutoTuneDescent.CreepState();
        Check(creep.DiscoveredFloorMs == 0, "nothing is known before anything has run short");

        creep.NoteShortfallAt(20, 20);
        Check(creep.DiscoveredFloorMs > 20,
            $"running short AT 20 ms must teach a floor ABOVE 20 - 20 is proven too thin, so it can never be the answer "
          + $"(learned {creep.DiscoveredFloorMs})");
        var floorAfter20 = creep.DiscoveredFloorMs;

        // Running short deeper raises it further; running short shallower must NOT lower it, or one
        // good second at a thin setting would undo everything learned the hard way.
        creep.NoteShortfallAt(30, 30);
        Check(creep.DiscoveredFloorMs > floorAfter20, "running short deeper must raise the floor further");
        var floorAfter30 = creep.DiscoveredFloorMs;
        creep.NoteShortfallAt(10, 10);
        Check(creep.DiscoveredFloorMs == floorAfter30,
            "a shortfall at a SHALLOWER setting must not lower a floor already learned deeper");

        // ...and the descent can never cross it. This is the other half: the floor is a hard stop
        // going down, which is why raising to it is safe rather than a fight between the two paths.
        var descended = AutoTuneDescent.NextTarget(
            currentMs: 80, recommendedMs: 10, lowWaterMs: 60, sampleCount: 30, consecutiveCleanTicks: 10, creep: creep);
        Check(descended >= floorAfter30,
            $"a descent must never go below the learned floor of {floorAfter30} ms (went to {descended})");

        // A value ABOVE the floor is not raised - that would ratchet the buffer up on one bad second.
        Check(AutoTuneDescent.NextTarget(currentMs: floorAfter30, recommendedMs: floorAfter30, lowWaterMs: -1,
                sampleCount: 0, consecutiveCleanTicks: 0, creep: creep) == floorAfter30,
            "sitting exactly on the floor must hold, not climb");

        // --- THE WAY UP MUST BE AS DECISIVE AS THE WAY DOWN --------------------------------------
        // Ed, 2026-08-22: "I wonder if I had set it to 5 ms whether it would have seen that as stupid
        // and jumped up, like it jumps down?" It would not have. The raise had only the learned floor
        // to aim at, which sits 3 ms above the last failure, so a silly setting crawled up 3 ms a
        // tick — fourteen ticks and most of a minute of broken audio to get from 5 to 47.
        var silly = AutoTuneDescent.NextRaiseTarget(currentMs: 5, recommendedMs: 47, learnedFloorMs: 8);
        Check(silly == 47,
            $"a wild setting must be corrected in ONE step using the measurement, not crawled up from the learned floor (got {silly})");

        // A single tick must be enough. Walking it proves there is no second step hiding.
        var walked = AutoTuneDescent.NextRaiseTarget(silly, recommendedMs: 47, learnedFloorMs: 8);
        Check(walked == 47, $"and it must then HOLD, not keep climbing on the next bad second (got {walked})");

        // The learned floor still wins when it is the higher of the two: a measurement taken during a
        // calm second can read lower than what this hardware has already proven it needs.
        Check(AutoTuneDescent.NextRaiseTarget(currentMs: 20, recommendedMs: 26, learnedFloorMs: 40) == 40,
            "experience must beat an optimistic measurement - the floor exists because that depth already failed here");

        // --- A RAISE MUST BE WORTH HEARING -------------------------------------------------------
        // Every latency change is audible: the buffer stretches slightly while it banks the extra.
        // The descent has always skipped moves under the hysteresis; the raise did not, so a learned
        // floor offering 3 ms at a time gave a 3 ms adjustment on EVERY tick of a rough patch - each
        // one heard, none of them worth it. At a 3-second tick that is a constant fidget.
        var small = AutoTuneDescent.NextRaiseTarget(currentMs: 20, recommendedMs: 23, learnedFloorMs: 23, minStepMs: 5);
        Check(small >= 25,
            $"a raise smaller than the hysteresis must be ROUNDED UP to it, so one audible change happens instead of a stream of them (got {small})");

        // ...but never SKIPPED. The buffer has just run short; doing nothing is the one answer that is
        // always wrong, and skipping sub-threshold raises would put the original freeze straight back.
        Check(AutoTuneDescent.NextRaiseTarget(currentMs: 20, recommendedMs: 21, learnedFloorMs: 21, minStepMs: 5) > 20,
            "a shortfall must ALWAYS move the buffer - skipping a small raise is how the freeze bug comes back");

        // A raise already bigger than the hysteresis is left exactly as measured, not inflated.
        Check(AutoTuneDescent.NextRaiseTarget(currentMs: 20, recommendedMs: 47, learnedFloorMs: 23, minStepMs: 5) == 47,
            "a raise that is already big enough must land on the measurement, not be padded");

        // --- The learned floor must respect the same ceiling the measurement does -----------------
        // It grows a few ms per shortfall with nothing to stop it, while the recommendation is capped
        // at 200. Taking the higher of the two without capping BOTH let a long rough patch walk the
        // buffer past the ceiling the measurement itself respects.
        var runaway = Math.Min(900, 200);   // what the caller now passes: the floor, capped
        Check(AutoTuneDescent.NextRaiseTarget(currentMs: 50, recommendedMs: 60, learnedFloorMs: runaway, minStepMs: 5) <= 200,
            "a learned floor that has run away must be capped like the recommendation, not allowed past it");

        // Neither pushes it up when it is already deep enough.
        Check(AutoTuneDescent.NextRaiseTarget(currentMs: 60, recommendedMs: 26, learnedFloorMs: 40) == 60,
            "sitting above both must hold - raising on every bad second would ratchet the buffer upward for ever");

        // Reset clears it: a new device or a new session has not proven anything yet.
        creep.Reset();
        Check(creep.DiscoveredFloorMs == 0, "resetting must forget the floor - a different setup has proven nothing");

        return $"a shortfall at 20 ms teaches a floor of {floorAfter20} ms and a shortfall at 30 teaches {floorAfter30}; "
             + "a shallower shortfall never lowers it; a descent never crosses it; "
             + "a wild setting is corrected in one step (5 -> 47) rather than crawling three at a time; "
             + "and a raise too small to be worth hearing is rounded up rather than repeated every tick";
    }

    /// <summary>
    /// THE HARDWARE FIGURE MUST NEVER CONTAIN THE JITTER BUFFER — in any configuration.
    ///
    /// <para>Ed, 2026-08-24, reading his own logs: "the total latency for asio looks very very high
    /// ... the hardware etc that looks high to then give me a 1way of 70 odd." He was right. The
    /// per-lane period accessor RESETS as it reads, the per-second probe read it first, so the
    /// readout's own read returned zero and fell through to the whole end-to-end total — which
    /// contains the LIVE buffer depth. The readout then added the buffer SETTING on top. His laptop:
    /// buffer set to 34, live depth 21 inside a 37 ms total, box reading ~70 when the truth was ~50.</para>
    ///
    /// <para>All three configurations were affected, because the probe consumes whichever lane is
    /// being listened to: ASIO-only and WASAPI-only each had their single lane inflated, and in
    /// both-lanes ONE line was wrong while the other looked perfectly reasonable — the hardest of the
    /// three to spot, because the two lines then disagree for no visible reason.</para>
    /// </summary>
    private static string? LaneHardwareNeverCountsTheBuffer()
    {
        // Ed's real laptop figures, 2026-08-24 20:25.
        const double sharedMs = 10.0 + 2.5 + 0.0;   // capture[est] + send-accum[est] + wire[meas]
        const double outputQueueMs = 0.0;
        const double reportedAsioMs = 3.6;          // what his ASIO driver states at open
        const int liveBufferDepthMs = 21;           // recv-queue — the live jitter buffer
        const int setBufferMs = 34;                 // what the control was set to
        const double oldWrongTotal = 37.1;          // the whole-machine estimate the old code fell back to

        foreach (var configuration in AudioConfigurations.All)
        {
            var where = configuration.Describe();

            // THE REGRESSION: this lane's period reads ZERO because the probe consumed it earlier in
            // the same tick. The device still stated its latency, so the answer must come from that —
            // and must never become the end-to-end total.
            var consumed = MainForm.LaneHardwareMs(
                laneHasSessions: true, reportedOutputMs: reportedAsioMs,
                lanePeriodMs: 0, fallbackPeriodMs: 0,
                sharedMs: sharedMs, outputQueueMs: outputQueueMs);
            Check(Math.Abs(consumed - (sharedMs + reportedAsioMs)) < 0.0001,
                $"in {where} a lane whose measured period was already consumed must still answer from the figure the "
                + $"DEVICE stated ({reportedAsioMs} ms), giving {sharedMs + reportedAsioMs} ms — got {consumed:0.0}. "
                + $"Falling back to the machine total here is what put {oldWrongTotal} ms of 'hardware' in Ed's box");
            Check(consumed < liveBufferDepthMs,
                $"in {where} the hardware figure came out at {consumed:0.0} ms, more than the live jitter-buffer depth "
                + $"({liveBufferDepthMs} ms) on its own — the buffer has leaked into a figure the readout then ADDS the "
                + "buffer setting to, so the buffer is counted twice");

            // And the number the user actually reads: set plus measured, nothing counted twice.
            var text = MainForm.FormatMeasuredLatency(configuration, setBufferMs, consumed, setBufferMs, consumed);
            Check(text.Contains($"approximately {setBufferMs + consumed:0} ms"),
                $"in {where} the box must read {setBufferMs + consumed:0} ms one way (a {setBufferMs} ms buffer plus "
                + $"{consumed:0} ms of hardware) — got: {text}");
            Check(!text.Contains($"approximately {setBufferMs + oldWrongTotal:0} ms"),
                $"in {where} the box is still reading {setBufferMs + oldWrongTotal:0} ms — the jitter buffer is counted "
                + "twice, once as the live depth inside the hardware figure and again as the setting added to it");

            // A lane carrying nothing must stay silent rather than borrow the machine's total.
            Check(MainForm.LaneHardwareMs(false, reportedAsioMs, 12, 10, sharedMs, outputQueueMs) == 0,
                $"in {where} a lane with no streams on it must report nothing at all");
            // Nothing stated and nothing timed: report nothing, never a plausible-looking number.
            Check(MainForm.LaneHardwareMs(true, 0, 0, 0, sharedMs, outputQueueMs) == 0,
                $"in {where} a lane with no stated latency and no timed period must report nothing rather than invent one");
            // A lane's own period wins over the machine-wide one once it has been timed.
            var timed = MainForm.LaneHardwareMs(true, 0, 4, 40, sharedMs, outputQueueMs);
            var fellBack = MainForm.LaneHardwareMs(true, 0, 0, 40, sharedMs, outputQueueMs);
            Check(timed < fellBack,
                $"in {where} a lane that HAS been timed (4 ms) must use its own period, not the machine-wide 40 ms "
                + $"(got {timed:0.0} vs {fellBack:0.0}) — one slow lane must never inflate the other");
        }

        return "a lane's hardware figure comes from what the device STATED even when the period was already consumed, "
             + "never contains the jitter buffer, and stays silent when nothing is known — all three configurations";
    }

    /// <summary>The measured-latency readout: what each lane is SET to, and what it is actually
    /// DELIVERING, reported SEPARATELY for WASAPI and ASIO.
    ///
    /// Ed, 2026-08-15: "it should report wasapi and asio latency as 2 totally separate things... and
    /// we can take it out of the status line, because people need to read both things and that will
    /// be too much clutter." The two lanes have their own queue depth and their own output period —
    /// an ASIO listener is NOT penalised by WASAPI's shared-mode buffering — so a blended figure
    /// would hide the very difference the user is reading it for.</summary>
    private static string? MeasuredLatencyReadout()
    {
        // TWO LANES: both reported, each with its own pair of numbers, and never merged.
        var both = MainForm.FormatMeasuredLatency(AudioConfiguration.Both, 26, 19.2, 10, 2.4);
        Check(both.Contains("WASAPI") && both.Contains("ASIO"), $"both lanes must be named (got: {both})");
        Check(both.Contains("jitter buffer 26 ms") && both.Contains("Total latency approximately 45 ms"), $"the WASAPI figures must be present (got: {both})");
        Check(both.Contains("jitter buffer 10 ms") && both.Contains("Total latency approximately 12 ms"), $"the ASIO figures must be present (got: {both})");
        // NEVER the old wording. "set to X, achieving Y" read as a target being missed, when the two
        // are different quantities entirely - which is what made auto-tune look broken.
        Check(!both.Contains("achieving") && !both.Contains("set to"),
            $"the box must not say 'set to'/'achieving' - those words implied one number was failing to reach the other (got: {both})");
        Check(both.Contains(Environment.NewLine), "one line per lane, so a screen reader can arrow between them");
        // The whole point: an ASIO lane running better than WASAPI must SHOW as better.
        Check(both.IndexOf("12 ms", StringComparison.Ordinal) > both.IndexOf("45 ms", StringComparison.Ordinal),
            "the two lanes' figures must stand apart, not be averaged into one");

        // ALL THREE CONFIGURATIONS. WASAPI-only and ASIO-only must read IDENTICALLY — one jitter
        // buffer is one jitter buffer, and naming the lane you have when you only have one is noise.
        // Only the both-lanes case names them. Enumerated rather than assumed, because ASIO-only is
        // exactly the case that keeps getting collapsed into the two-lane branch.
        foreach (var configuration in AudioConfigurations.All)
        {
            var text = MainForm.FormatMeasuredLatency(configuration, 30, 14.6, 10, 2.4);
            if (configuration.HasTwoLanes())
            {
                Check(text.Contains("WASAPI") && text.Contains("ASIO"),
                    $"in {configuration.Describe()} both lanes must be named (got: {text})");
            }
            else
            {
                Check(!text.Contains("WASAPI") && !text.Contains("ASIO"),
                    $"in {configuration.Describe()} there is ONE jitter buffer, so no lane may be named (got: {text})");
            }
        }
        // THE SAME SHAPE IS NOT THE SAME NUMBERS — and getting that wrong hid a live bug.
        //
        // This check used to assert the two single-lane configurations produced IDENTICAL text, on
        // the reasoning that "a single lane is a single lane whichever kind it is". The shape claim is
        // right; the equality claim was not, and it silently required the readout to show ASIO-only
        // users the WASAPI lane's figures. Those figures are hard ZERO on an ASIO-only rig, because
        // LaneLatencyMs returns 0 for a lane with no sessions — so the box read "not receiving" while
        // the ASIO driver was playing audio. The test passed the whole time, and it passed BECAUSE it
        // fed the same numbers to both lanes, so the wrong-slot read was invisible.
        //
        // So: different numbers per lane, and each single-lane configuration must show ITS OWN.
        // 2026-08-24, found by auditing the EXISTING tests against all three configurations.
        var wasapiOnly = MainForm.FormatMeasuredLatency(AudioConfiguration.WasapiOnly, 30, 14.6, 10, 2.4);
        var asioOnly = MainForm.FormatMeasuredLatency(AudioConfiguration.AsioOnly, 30, 14.6, 10, 2.4);
        Check(wasapiOnly.Contains("jitter buffer 30 ms") && wasapiOnly.Contains("add 15 ms"),
            $"WASAPI-only must report the WASAPI lane's own figures (got: {wasapiOnly})");
        Check(asioOnly.Contains("jitter buffer 10 ms") && asioOnly.Contains("add 2 ms"),
            $"ASIO-only must report the ASIO lane's own figures, not the WASAPI slots — those are zero on an "
            + $"ASIO-only rig, which is how the box came to say the sound card added nothing (got: {asioOnly})");
        Check(wasapiOnly != asioOnly,
            "the two single-lane configurations read the SAME SHAPE but not the same numbers — identical text here "
            + "means one of them is being shown the other lane's figures");
        // The exact field shape behind Ed's report: ASIO carrying audio, WASAPI slots empty.
        var asioLive = MainForm.FormatMeasuredLatency(AudioConfiguration.AsioOnly, 10, 5.5, 10, 5.5);
        var asioLiveWasapiEmpty = MainForm.FormatMeasuredLatency(AudioConfiguration.AsioOnly, 0, 0, 10, 5.5);
        Check(asioLive == asioLiveWasapiEmpty,
            $"on an ASIO-only rig the WASAPI slots are zero and must not change a thing — reading them is what made "
            + $"the box say \"not receiving\" with audio playing (got: \"{asioLiveWasapiEmpty}\" vs \"{asioLive}\")");
        Check(!asioLiveWasapiEmpty.Contains("not receiving"),
            $"ASIO-only with 5.5 ms of measured hardware must never read as not receiving (got: {asioLiveWasapiEmpty})");

        // ONE LANE: no point naming a lane the user hasn't got.
        var single = MainForm.FormatMeasuredLatency(AudioConfiguration.WasapiOnly, 30, 14.6, 0, 0);
        Check(!single.Contains("WASAPI") && !single.Contains("ASIO"), $"a single-slider setup shouldn't name lanes (got: {single})");
        Check(single.Contains("jitter buffer 30 ms") && single.Contains("Total latency approximately 45 ms"), $"it must still report the figures (got: {single})");
        // The middle figure is the whole point: it explains the gap instead of leaving it a mystery.
        Check(single.Contains("Sound card and hardware add 15 ms"),
            $"the box must show what the REST of the chain adds - 45 total minus a 30 ms buffer is 15 (got: {single})");
        // Only the jitter buffer is a straight measurement; capture is a constant, the packing is
        // derived, the network is a halved round trip and the output buffer is a doubled period. The
        // word "approximately" is the difference between an estimate and a claim.
        Check(single.Contains("approximately"),
            $"the total must be marked APPROXIMATE - most of it is estimated rather than measured (got: {single})");
        Check(single.Contains("one way"),
            $"'total' must say ONE WAY - an engineer could fairly read a bare total as round trip (got: {single})");
        Check(!single.Contains(Environment.NewLine), "one lane, one line");

        // NOT RECEIVING: say so rather than speak a zero, which a screen reader would read as fact.
        var idle = MainForm.FormatMeasuredLatency(AudioConfiguration.WasapiOnly, 30, 0, 0, 0);
        Check(idle.Contains("not receiving") && !idle.Contains("Total latency approximately 0"),
            $"with no audio it must say so, not claim 0 ms (got: {idle})");
        var oneIdle = MainForm.FormatMeasuredLatency(AudioConfiguration.Both, 26, 19.2, 10, 0);
        Check(oneIdle.Contains("Total latency approximately 45 ms") && oneIdle.Contains("not receiving"),
            $"one lane can be live while the other is idle, and both must be reported honestly (got: {oneIdle})");

        // Rounded for speech — NVDA must not read decimals.
        var rounded = MainForm.FormatMeasuredLatency(AudioConfiguration.WasapiOnly, 26, 15.678, 0, 0);
        Check(rounded.Contains("Total latency approximately 42 ms") && rounded.Contains("add 16 ms"),
            $"every figure must round for speech rather than read to three decimals (got: {rounded})");

        // ---- EVERY TERM MUST ARRIVE --------------------------------------------------------------
        //
        // Ed, 2026-08-24: "seems like you need to add more tests that when we're pulling from a thing
        // like that to measure, or for any readout it should actually be pulling correctly."
        //
        // He is right, and this is the gap. Everything else here checks the NEGATIVE — that no figure
        // is invented with nothing open — and the arithmetic in isolation. Nothing checked that a
        // number a device genuinely reported reaches the box he reads. His ASIO driver reported 3.6 ms
        // of playback latency, the log printed it at open, and the readout still said the sound card
        // added nothing. A term that quietly stopped contributing looks identical from outside.
        //
        // So: move each term ON ITS OWN and require the sum to move by exactly that much. A dropped
        // term fails here whichever one it is.
        var terms = new[] { "shared (capture + packing + wire)", "output queue", "output device period" };
        for (var i = 0; i < terms.Length; i++)
        {
            var moved = new double[3];
            moved[i] = 7.5;
            var before = MainForm.ComposeLaneLatencyMs(0, 0, 0);
            var after = MainForm.ComposeLaneLatencyMs(moved[0], moved[1], moved[2]);
            Check(Math.Abs((after - before) - 7.5) < 0.0001,
                $"the '{terms[i]}' term must reach the total. Adding 7.5 ms of it moved the answer by {after - before:0.###} ms, "
                + "so that stage of the journey is being dropped — and a dropped stage reads exactly like a fast machine");
        }
        Check(Math.Abs(MainForm.ComposeLaneLatencyMs(1.9, 0.0, 3.6) - 5.5) < 0.0001,
            "the terms must sum — Ed's desktop ASIO figures were 1.9 shared, 0 queued and the driver's own 3.6");
        // ---- AND IT MUST ASK THE RIGHT LANE -------------------------------------------------------
        //
        // The estimate reads its output figures from ONE lane. With audio arriving that is the live
        // lane; with nothing arriving it used to ask the neutral "Mixed" route — which is deliberately
        // answered with the WASAPI figure, and is therefore ZERO on an ASIO-only rig. So the output
        // period silently fell back to a 10 ms estimate while Ed's driver had reported its real
        // 3.6 ms at open — which is why his log read render=10.0[est] a minute after
        // "driver reports 171 samples of playback latency = 3.6 ms".
        Check(MainForm.PickListeningRoute(true, false, AudioConfiguration.Both) == RenderRoute.AsioLane,
            "a live ASIO session must be read from the ASIO lane");
        Check(MainForm.PickListeningRoute(false, true, AudioConfiguration.Both) == RenderRoute.WasapiLane,
            "a live WASAPI session must be read from the WASAPI lane");
        Check(MainForm.PickListeningRoute(false, false, AudioConfiguration.AsioOnly) == RenderRoute.AsioLane,
            "with nothing arriving on an ASIO-ONLY setup the figures must come from the ASIO lane. Asking the neutral "
            + "route answers with the WASAPI figure, which is zero here — so a driver that HAD reported its latency was "
            + "ignored and an estimate used instead");
        Check(MainForm.PickListeningRoute(false, false, AudioConfiguration.WasapiOnly) == RenderRoute.WasapiLane,
            "and on a WASAPI-only setup, from the WASAPI lane");
        foreach (var configuration in AudioConfigurations.All)
        {
            Check(MainForm.PickListeningRoute(false, false, configuration) != RenderRoute.Mixed,
                $"in {configuration.Describe()} the estimate must never read from the Mixed route — it is answered with "
                + "the WASAPI figure, so on an ASIO-only setup it silently returns nothing at all");
        }

        // The jitter buffer must NOT be inside the hardware sum: the readout ADDS the setting to it,
        // so counting a buffer term here as well would report the buffer twice.
        Check(Math.Abs(MainForm.ComposeLaneLatencyMs(10, 0, 0) - 10) < 0.0001,
            "the hardware sum carries no buffer term of its own — the readout supplies the buffer");

        // ---- THE BUFFER IS NOT ITS SETTING -------------------------------------------------------
        //
        // "Sound card and hardware add" was computed as the total MINUS THE SET jitter buffer, which
        // mixes a measurement with a setting. The target is a cap, not a fill level: on ASIO the live
        // depth routinely sits below it, so the subtraction went negative and the clamp turned it into
        // a flat ZERO — the box telling a user that the sound card and the network between two
        // machines added nothing at all.
        //
        // These are Ed's real numbers from 2026-08-24, ASIO lane on the desktop: 0.7 ms of capture
        // (the device's own figure), 1.2 send accumulation, 0.0 wire, 0.0 output queue and the ASIO
        // driver's reported 3.6 ms of playback latency — 5.5 ms of genuine hardware — against a jitter
        // buffer SET to 10 with a live depth of 0.
        // Ed's call on the arithmetic (2026-08-24): "we should add the jitter buffer that we set, plus
        // the remaining measurements or it becomes nonsensical. so if we set it to 10, it should say
        // 10." So the three numbers now ADD UP — nothing is derived by subtracting another, which is
        // what allowed one figure to be squeezed to zero by another.
        var edsCase = MainForm.FormatMeasuredLatency(AudioConfiguration.WasapiOnly, 10, 5.5, 0, 0);
        Check(!edsCase.Contains("add 0 ms"),
            $"with 5.5 ms of measured hardware the box must NOT claim the hardware adds nothing (got: {edsCase})");
        Check(edsCase.Contains("jitter buffer 10 ms"), $"the buffer must read as what it is SET to (got: {edsCase})");
        Check(edsCase.Contains("add 6 ms"), $"the hardware must read as what was MEASURED — 5.5 rounds to 6 (got: {edsCase})");
        Check(edsCase.Contains("Total latency approximately 16 ms"),
            $"and the total must be the two ADDED, not one derived from the other (got: {edsCase})");

        // IN ALL THREE CONFIGURATIONS, not just whichever shape the test happened to build.
        //
        // Ed asked the question directly (2026-08-24): "and you did part 1 for all 3 configs? asio,
        // wasapi and mixed?" The honest answer was no — the naming was checked in all three, but the
        // ARITHMETIC was only driven for the one-lane and two-lane shapes. WASAPI-only and ASIO-only
        // reach the same code path today, and that is exactly the assumption that has to be asserted
        // rather than relied on: ASIO-only is the configuration that keeps getting collapsed into
        // another branch, and it is the one this bug was found in.
        foreach (var configuration in AudioConfigurations.All)
        {
            // DIFFERENT figures per lane, deliberately. This loop used to pass the SAME pair into both
            // slots, so it could not tell whether ASIO-only was reading the ASIO lane or the WASAPI
            // one — and it was reading the wrong one. Feeding one pair to both lanes is the exact
            // shape that makes a per-lane bug invisible while the test looks thorough. 2026-08-24.
            const int wasapiSet = 20;
            const double wasapiHardware = 6.4;
            const int asioSet = 12;
            const double asioHardware = 3.6;   // the figure Ed's ASIO driver really reports at open
            var line = MainForm.FormatMeasuredLatency(configuration, wasapiSet, wasapiHardware, asioSet, asioHardware);

            // Which pair must THIS configuration show? Two lanes shows both (checked below); a single
            // lane must show its OWN, and an ASIO-only rig's WASAPI slots are zero.
            var singleLaneIsAsio = configuration.UsesAsio() && !configuration.UsesWasapi();
            var setMs = singleLaneIsAsio ? asioSet : wasapiSet;
            var hardwareMs = singleLaneIsAsio ? asioHardware : wasapiHardware;
            Check(line.Contains($"jitter buffer {setMs} ms"),
                $"in {configuration.Describe()} the buffer must read as what THIS configuration's lane is SET to (got: {line})");
            Check(line.Contains($"add {hardwareMs:0} ms"),
                $"in {configuration.Describe()} the hardware must read as what was MEASURED on this configuration's own "
                + $"lane — never squeezed to zero by the setting, and never taken from a lane that is not carrying "
                + $"audio (got: {line})");
            Check(line.Contains($"approximately {setMs + hardwareMs:0} ms"),
                $"in {configuration.Describe()} the total must be the setting plus the measurement (got: {line})");
            if (configuration.HasTwoLanes())
            {
                // Both lanes, each with its own three numbers that add up on their own.
                var twoLane = MainForm.FormatMeasuredLatency(AudioConfiguration.Both, 30, 5.0, 12, 4.0);
                Check(twoLane.Contains("jitter buffer 30 ms") && twoLane.Contains("approximately 35 ms"),
                    $"in {configuration.Describe()} the WASAPI line must add up on its own (got: {twoLane})");
                Check(twoLane.Contains("jitter buffer 12 ms") && twoLane.Contains("approximately 16 ms"),
                    $"in {configuration.Describe()} the ASIO line must add up on its own (got: {twoLane})");
            }
        }

        // The rule over a spread, including a tiny buffer with big hardware and the reverse.
        foreach (var (set, hardware) in new[] { (10, 5.5), (35, 16.2), (80, 2.0), (5, 40.0) })
        {
            var line = MainForm.FormatMeasuredLatency(AudioConfiguration.WasapiOnly, set, hardware, 0, 0);
            Check(line.Contains($"jitter buffer {set} ms") && line.Contains($"add {hardware:0} ms")
                  && line.Contains($"approximately {set + hardware:0} ms"),
                $"set {set} plus measured {hardware} must read as {set + hardware:0} (got: {line})");
        }

        return "two lanes reported apart; single-lane setups stay unlabelled; idle says so instead of claiming zero; "
             + "the three numbers ADD UP (the buffer you set, plus the measured hardware, is the total); and every "
             + "term of the hardware sum is proved to reach it";
    }

    /// <summary>The reported end-to-end latency must count EVERY stage of the journey.
    ///
    /// The failure this pins (2026-08-15): the estimate omitted the capture buffer entirely and used a
    /// hardcoded 10 ms for the output device. Ed's friend heard about 40 ms while the app reported 23,
    /// and HIS EARS WERE RIGHT — a constant dressed as a measurement is worse than no measurement,
    /// because it reads as authoritative in a log and I had been diagnosing from it all week.
    ///
    /// So: the render term must FOLLOW the measured callback period rather than sit still, and the
    /// capture stage must be present at all. A term that can't move is a term nobody is measuring.</summary>
    private static string? LatencyEstimateComplete()
    {
        // The render estimate must track the measured device period, not ignore it.
        var atTenMs = MainForm.RenderBufferEstimateMsForTest(10);
        var atTwentyMs = MainForm.RenderBufferEstimateMsForTest(20);
        Check(atTwentyMs > atTenMs,
            $"the render estimate must follow the measured callback period (10ms->{atTenMs}, 20ms->{atTwentyMs}) — a fixed number is a guess wearing a measurement's clothes");
        Check(atTenMs >= 20,
            $"WASAPI event-sync keeps roughly two periods in flight, so a 10ms period means ~20ms in the device (got {atTenMs})");
        Check(MainForm.RenderBufferEstimateMsForTest(0) > 0, "with nothing measured yet it must still return a sane fallback, not zero");

        // The capture stage must be counted at all — it was worth a full 10ms and was simply absent.
        Check(MainForm.CaptureBufferEstimateMsForTest() > 0,
            "the capture device's buffer must be part of the estimate — omitting a whole stage is how the app under-reported by ~20ms");
        Check(MainForm.CaptureBufferEstimateMsForTest() == RemSound.Sender.CaptureSource.CaptureBufferMs,
            "with nothing measured, it falls back to the buffer size the capture is opened with");

        // ...but a MEASUREMENT must win. Capture was a flat 10 ms for every device on every machine -
        // the size RemSound asks Windows for, not what the device delivers. A constant sitting inside
        // a total is how the whole figure comes to look measured when it isn't (Ed, 2026-08-22).
        Check(MainForm.CaptureBufferEstimateMsForTest(3) == 3,
            "a measured capture period must be used, not the 10 ms RemSound asked for");
        Check(MainForm.CaptureBufferEstimateMsForTest(32) == 32,
            "...at both ends of the range - a slow device must report its real cost, not a flattering constant");
        // Not doubled, unlike render: audio accumulates for one period before we see it, whereas the
        // output device holds a second buffer while playing the first.
        Check(MainForm.CaptureBufferEstimateMsForTest(10) < MainForm.RenderBufferEstimateMsForTest(10),
            "capture waits ONE period; the output device holds two, so the same period must not cost the same at both ends");

        // Sanity on a realistic set of numbers: a 10ms capture, 2.5ms Opus, 2ms wire, 11ms queue and an
        // 11ms device period should land near what a clap test actually shows (~45ms), not near 23.
        var realistic = MainForm.CaptureBufferEstimateMsForTest() + 1.3 + 1.0 + 11 + MainForm.RenderBufferEstimateMsForTest(11);
        Check(realistic > 35, $"a realistic WASAPI setup should estimate in the 40s, matching a clap test (got {realistic:0.0}ms)");

        // ASIO MUST NOT INHERIT WASAPI'S BUFFERING. The two lanes run separate backends and never mix,
        // so an ASIO listener's audio never passes through the WASAPI shared-mode buffer — quoting a
        // single global period would hand them a WASAPI-sized number for a path they don't use.
        // (Ed, 2026-08-15: "shared mode should add no latency to asio though — that's the thing we
        // wanted and I think it still holds." It does; this pins it.)
        var wasapiPeriod = MainForm.RenderBufferEstimateMsForTest(11); // shared mode, ~11ms granted
        var asioPeriod = MainForm.RenderBufferEstimateMsForTest(2);    // a small ASIO buffer
        Check(asioPeriod < wasapiPeriod,
            $"an ASIO lane's estimate must reflect ITS period, not WASAPI's (asio {asioPeriod}ms vs wasapi {wasapiPeriod}ms)");

        // ...and the per-lane periods must be tracked separately at source, or the estimate above has
        // nothing honest to read. Two lanes rendering must not pollute each other's measurement.
        using (var rx = new RemSound.Receiver.AudioReceiver())
        {
            var asioGap = rx.MaxRenderCallbackGapMsFor(RenderRoute.AsioLane);
            var wasapiGap = rx.MaxRenderCallbackGapMsFor(RenderRoute.WasapiLane);
            Check(asioGap == 0 && wasapiGap == 0, "a fresh receiver must report no measured period for either lane, not a shared value");
        }

        return $"capture {MainForm.CaptureBufferEstimateMsForTest():0}ms counted; render follows the measured period; "
             + $"a realistic WASAPI setup estimates {realistic:0.0}ms; ASIO reads its own period ({asioPeriod}ms vs WASAPI's {wasapiPeriod}ms)";
    }

    /// <summary>The latency slider must actually govern the streams that are playing. THE 2026-08-14
    /// FIELD BUG: incoming sessions are tagged with an output LANE (WasapiLane/AsioLane — never Mixed
    /// while a device is ticked), but the single slider writes RenderRoute.Mixed, and the render path
    /// resolved its target per-lane — so in every classic mode the slider (and the auto-tune) wrote a
    /// value nothing read, leaving the real target on the 30 ms default for the whole session. Raise
    /// and lower both inert; only BothIndependent worked. Measured end-to-end by the latency lab, since
    /// removed (stalled -0.15ms/s → +2.07ms/s after the fix); pinned here as the
    /// fast, deterministic invariant: what the slider sets IS what the session's route reads, and a
    /// lower reaches the session. Also checks the two-slider mode keeps its lanes genuinely separate.</summary>
    private static string? LatencySliderReachesSessions()
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, 47832);

        // ALL THREE CONFIGURATIONS, enumerated. A stream must land on a lane that is actually being
        // rendered, in every one of them — that relationship (the slider writes here, the audio reads
        // there) is exactly what the dead-slider bug broke. The rest of this test then goes deeper on
        // the single-slider and two-slider paths.
        //
        // Written as a loop over the canonical list rather than three hand-written cases because the
        // hand-written version is how ASIO-only kept getting missed: it looks complete until you count.
        foreach (var configuration in AudioConfigurations.All)
        {
            var probe = new RemSound.Receiver.PlayoutEngine(new RemSound.Receiver.ReceiverDiagnostics());
            probe.SetIndependentLaneLatency(configuration.HasTwoLanes());
            probe.SetLaneActive(RenderRoute.WasapiLane, configuration.UsesWasapi());
            probe.SetLaneActive(RenderRoute.AsioLane, configuration.UsesAsio());
            var landed = probe.GetOrCreateSession(new IPEndPoint(IPAddress.Loopback, 47899), 9, capacityBytes: 256 * 1024);
            var expected = configuration.SingleRoute() ?? RenderRoute.WasapiLane;   // both-lanes: primary is WASAPI, mirrored to ASIO
            Check(landed.Route == expected,
                $"in {configuration.Describe()} a stream must land on {expected} (got {landed.Route}) — a stream tagged for a "
                + "lane nobody is rendering is silent, which is the shape of the dead-slider bug");
            Check(probe.TargetLatencyMsFor(landed.Route) > 0,
                $"in {configuration.Describe()} the lane a stream landed on must have a real target to read");
        }

        // --- Single-slider mode: run for EVERY single-lane configuration, not just WASAPI ---
        // WasapiOnly and AsioOnly both present ONE slider (independent lane latency is only switched on
        // when two lanes are ticked). These claims look lane-agnostic, and "it's lane-agnostic" is
        // precisely the reasoning that kept missing ASIO-only. The hidden-write claim is sharper here
        // than it looks: on an ASIO-only rig the user's own stream sits ON the ASIO lane, so a
        // hidden-slider write that leaked through would overwrite the visible slider for exactly the
        // people who cannot see it happen.
        foreach (var configuration in AudioConfigurations.All)
        {
            var lane = configuration.SingleRoute();
            if (lane is null) continue;   // both-lanes has TWO sliders; its own deep block is below
            var where = configuration.Describe();

            var engine = new RemSound.Receiver.PlayoutEngine(new RemSound.Receiver.ReceiverDiagnostics());
            engine.SetIndependentLaneLatency(false);
            engine.SetLaneActive(RenderRoute.WasapiLane, configuration.UsesWasapi());
            engine.SetLaneActive(RenderRoute.AsioLane, configuration.UsesAsio());
            engine.SetMaxLatencyMs(RenderRoute.Mixed, 30);        // MainForm's call in single-slider modes
            var session = engine.GetOrCreateSession(endpoint, 1, capacityBytes: 1024 * 1024);
            Check(session.Route == lane.Value,
                $"in {where} a stream must land on the active output lane (got {session.Route}) — the mismatch the slider used to ignore");

            engine.SetMaxLatencyMs(RenderRoute.Mixed, 330);       // the user drags the slider up
            Check(engine.TargetLatencyMsFor(session.Route) == 330,
                $"in {where} the target the render path reads for this stream must BE the slider's value (got {engine.TargetLatencyMsFor(session.Route)}ms for a 330ms slider)");
            Check(engine.MaxLatencyMsFor(session.Route) == 330, $"in {where} the max must follow the slider too");

            // A LOWER must reach the session: straight down to the new target, the excess skipped with a crossfade, and still
            // playing (2026-09-28; it used to disarm, so the next read returned nothing - a moment's silence).
            var block = new byte[48000 * 8 / 2]; // 500ms stereo float — must exceed the 330ms target, or it never arms
            session.Write(block);
            session.NoteFramesQueued(engine.TargetLatencyMsFor(session.Route));
            var scratch = new float[960 * 2];
            Check(session.ReadFloats(scratch, 960, 330, 330) > 0,
                $"in {where} the session must be armed and producing before the lower");
            engine.SetMaxLatencyMs(RenderRoute.Mixed, 30);
            var drainedBefore = session.DrainDropBytes;
            Check(session.ReadFloats(scratch, 960, 30, 30) > 0 && session.DrainDropBytes > drainedBefore,
                $"in {where} lowering the slider must bring this stream down to it, still playing — matching on the slider's route is what made 'lower' inert");

            // The hidden ASIO slider must not touch the visible one. It only exists in BothIndependent,
            // but the app pushes its persisted value at startup in EVERY configuration (and its auto-tune
            // can tick) — now that all routes resolve to the shared value, an unguarded write would
            // overwrite the user's real slider with a hidden control's number.
            engine.SetMaxLatencyMs(RenderRoute.Mixed, 120);
            engine.SetMaxLatencyMs(RenderRoute.AsioLane, 8);
            Check(engine.TargetLatencyMsFor(session.Route) == 120,
                $"in {where} an ASIO-lane write must be ignored in single-slider mode (got {engine.TargetLatencyMsFor(session.Route)}ms, expected the visible slider's 120ms)");
        }

        // --- Two-slider mode (BothIndependent): lanes stay genuinely separate ---
        var indep = new RemSound.Receiver.PlayoutEngine(new RemSound.Receiver.ReceiverDiagnostics());
        indep.SetMaxLatencyMs(RenderRoute.Mixed, 250);        // whatever the single slider last held...
        indep.SetIndependentLaneLatency(true);                // ...seeds both lanes, so audio doesn't jump
        Check(indep.TargetLatencyMsFor(RenderRoute.WasapiLane) == 250 && indep.TargetLatencyMsFor(RenderRoute.AsioLane) == 250,
            "entering two-slider mode must seed both lanes from the shared value (no jump at the changeover)");
        indep.SetMaxLatencyMs(RenderRoute.WasapiLane, 40);
        indep.SetMaxLatencyMs(RenderRoute.AsioLane, 8);
        Check(indep.TargetLatencyMsFor(RenderRoute.WasapiLane) == 40 && indep.TargetLatencyMsFor(RenderRoute.AsioLane) == 8,
            "each lane must hold its own target in two-slider mode");

        // An ASIO-lane stream must read the ASIO slider — and moving one slider must not disturb the
        // other lane. This is the ASIO half of the wiring, provable without an ASIO device: the change
        // is about WHICH value a lane reads, not about the driver path (untouched).
        indep.SetLaneActive(RenderRoute.WasapiLane, false);
        indep.SetLaneActive(RenderRoute.AsioLane, true);
        var asioSession = indep.GetOrCreateSession(new IPEndPoint(IPAddress.Loopback, 47833), 2, capacityBytes: 1024 * 1024);
        Check(asioSession.Route == RenderRoute.AsioLane, $"with only ASIO ticked a stream must land on the ASIO lane (got {asioSession.Route})");
        Check(indep.TargetLatencyMsFor(asioSession.Route) == 8, "an ASIO-lane stream must read the ASIO slider's value");
        indep.SetMaxLatencyMs(RenderRoute.AsioLane, 60);
        Check(indep.TargetLatencyMsFor(asioSession.Route) == 60, "moving the ASIO slider must reach its own stream");
        Check(indep.TargetLatencyMsFor(RenderRoute.WasapiLane) == 40, "...without disturbing the WASAPI lane");

        return "one slider governs every stream (raise + lower reach it, hidden ASIO box ignored); two-slider mode keeps WASAPI and ASIO separate";
    }

    /// <summary>Issue #23 boot self-heal decision core. Scenario: at the boot lock screen the machine's
    /// speakers audibly play (Windows tune, NVDA) but a capture attached in the first seconds of boot
    /// taps an engine mix the logon-session audio was never wired into — the endpoint's own METER shows
    /// sound while the capture hears none, which proves the capture deaf, and a re-open re-attaches it
    /// to the live graph. Quiet machines read quiet on both sides, so healthy captures never re-open;
    /// frozen callbacks re-open regardless; the ladder is capped and ends once real audio is heard.</summary>
    private static string? ServiceSilentCaptureSelfHeal()
    {
        Check(ServiceSendHost.ShouldReopenCapture(captureDeaf: true, everHeardAudio: false, stalled: false, attemptsSoFar: 0),
            "a provably deaf capture (device audible, capture silent since open) must be re-opened");
        Check(ServiceSendHost.ShouldReopenCapture(captureDeaf: false, everHeardAudio: true, stalled: true, attemptsSoFar: 0),
            "a stalled capture must be re-opened even after audio has been heard");
        Check(!ServiceSendHost.ShouldReopenCapture(captureDeaf: false, everHeardAudio: false, stalled: false, attemptsSoFar: 0),
            "a quiet machine (silent on both sides) must never trigger a re-open");
        Check(!ServiceSendHost.ShouldReopenCapture(captureDeaf: true, everHeardAudio: true, stalled: false, attemptsSoFar: 0),
            "once real audio has been heard, later silence must not re-open a healthy capture");
        Check(!ServiceSendHost.ShouldReopenCapture(captureDeaf: true, everHeardAudio: false, stalled: false, attemptsSoFar: 3),
            "the re-open ladder must stop at the attempt cap");

        // And the real host, its watch driven tick by tick on a clock of the test's own (2026-09-28): the device's meter and
        // what the capture hears are stood in for; the re-opens are the host's own, counted from its log.
        var profile = new Profile { Title = "self-heal", WasapiSendMode = "devices" };
        profile.SelectedWasapiSendOutputs.Add("fake-device-id");
        profile.SelectedConnectedPeers.Add("127.0.0.1:47999");
        profile.Password = RemSoundCrypto.Obfuscate("hunter2horse42stable");
        var logged = new List<string>();
        var restorePresencePort = ServiceSendHost.PresencePortForTest;
        ServiceSendHost.PresencePortForTest = FreeUdpPort();
        try
        {
            using var host = new ServiceSendHost(() => profile, line => { lock (logged) logged.Add(line); });
            var clock = 10_000_000L;
            var meter = 0f;
            var heard = 0f;
            var callbacks = 0L;
            var frozen = false;
            host.NowForTest = () => clock;
            host.MeterForTest = () => meter;
            host.CapturePeakForTest = () => heard;
            host.CaptureCallbacksForTest = () => frozen ? callbacks : ++callbacks;
            Check(host.ApplyProfile(profile), "the service must come up (on a device that cannot open) for its watch to run");
            int Reopens(string kind) { lock (logged) return logged.Count(l => l.Contains("re-opening capture", StringComparison.Ordinal) && l.Contains(kind, StringComparison.Ordinal)); }
            void Ticks(int n) { for (var i = 0; i < n; i++) { host.WatchCaptureHealthForTest(); clock += 500; } }

            Ticks(20);   // ten seconds of a quiet machine: silent on both sides
            Check(Reopens("DEAF") + Reopens("STALLED") == 0, "a quiet machine - silent on both sides - must never re-open the capture");

            meter = 0.05f;   // the device plays; the capture hears nothing
            Ticks(2);
            Check(Reopens("DEAF") == 1, $"device audible and the capture silent for half a second: the host must re-open it (attempt 1) - it did {Reopens("DEAF")} times");
            Ticks(3);
            Check(Reopens("DEAF") == 1, "and not again within two seconds - no thrashing");
            Ticks(20);
            Check(Reopens("DEAF") == 3, $"it must keep trying, two seconds apart, up to three times, then stop ({Reopens("DEAF")} re-opens)");
            lock (logged) Check(logged.Any(l => l.Contains("attempt 3/3", StringComparison.Ordinal)), "each rung must be logged with its number");

            heard = 0.05f;   // the capture hears real audio: it works - the ladder is refilled, and later silence is just silence
            Ticks(1);
            heard = 0f;
            Ticks(20);
            Check(Reopens("DEAF") == 3, "once the capture has heard real audio, a later silence must not re-open it");

            frozen = true;   // its callbacks freeze: a broken stream, heard audio or not
            Ticks(6);
            Check(Reopens("STALLED") == 1, $"callbacks frozen for two seconds must re-open the capture, with a fresh ladder ({Reopens("STALLED")})");

            // The other way in: Windows says a new audio session started (at the lock screen, NVDA or the sign-in sound)
            // while a fresh capture has heard nothing. The same ladder: three re-opens at most, and never for our own.
            using var fresh = new ServiceSendHost(() => profile, line => { lock (logged) logged.Add(line); });
            fresh.NowForTest = () => clock;
            fresh.MeterForTest = () => 0f;
            fresh.CapturePeakForTest = () => 0f;
            Check(fresh.ApplyProfile(profile), "a second service must come up too");
            fresh.WantSendingForTest = true;
            int SessionReopens() { lock (logged) return logged.Count(l => l.Contains("new audio session", StringComparison.Ordinal) && l.Contains("re-opening capture", StringComparison.Ordinal)); }
            fresh.AudioSessionStartedForTest(Environment.ProcessId);
            Thread.Sleep(100);
            Check(SessionReopens() == 0, "our own silence keepalive's session must never set it off");
            for (var i = 0; i < 5; i++)
            {
                var before = SessionReopens();
                clock += 2_500;
                fresh.AudioSessionStartedForTest(4242);
                WaitFor(() => SessionReopens() > before, TimeSpan.FromMilliseconds(i < 3 ? 3_000 : 300));
            }
            Check(SessionReopens() == 3, $"a new audio session re-opens a deaf capture - three times at most ({SessionReopens()} for five sessions)");
        }
        finally { ServiceSendHost.PresencePortForTest = restorePresencePort; }
        return "deaf and stalled captures re-open; quiet or heard-audio captures don't; capped at 3 - and the real host, tick by tick: "
             + "quiet leaves it alone, deaf re-opens two seconds apart three times and stops, heard audio ends it, a stall re-opens again";
    }

    /// <summary>The fix for "a saved app that launches later never gets captured": the send engine
    /// re-applies capture whenever the ticked apps' running process ids change. This tests the pure
    /// change-detector that drives it — the signature is stable while nothing changes (so we don't churn),
    /// and changes the moment a ticked app opens or closes a process.</summary>
    private static string? SendAppCaptureChangeDetection()
    {
        var pids = new Dictionary<string, IReadOnlyList<int>>(StringComparer.OrdinalIgnoreCase)
        {
            ["vlc"] = new[] { 100 },
            ["firefox"] = Array.Empty<int>(),   // remembered but not running yet
        };
        IReadOnlyList<int> Lookup(string n) => pids.TryGetValue(n, out var v) ? v : Array.Empty<int>();
        var names = new[] { "vlc", "firefox" };

        var s1 = MainForm.ComputeSendAppPidSignature(names, Lookup);
        Check(MainForm.ComputeSendAppPidSignature(names, Lookup) == s1, "the signature must be stable while nothing changes (no needless re-apply)");

        // firefox launches → a new process id appears → the signature must change (triggers capture).
        pids["firefox"] = new[] { 200 };
        var s2 = MainForm.ComputeSendAppPidSignature(names, Lookup);
        Check(s2 != s1, "a ticked app opening must change the signature (so capture starts for it)");

        // firefox closes again → back to the original signature.
        pids["firefox"] = Array.Empty<int>();
        Check(MainForm.ComputeSendAppPidSignature(names, Lookup) == s1, "the app closing must return the signature (so its capture is dropped)");

        // A second instance of a ticked app (another PID) also changes it.
        pids["vlc"] = new[] { 100, 101 };
        Check(MainForm.ComputeSendAppPidSignature(names, Lookup) != s1, "a second process of a ticked app must change the signature too");

        // Through the window (2026-09-28, from the review of every step: the name promised capture, and only the signature
        // was checked). A remembered app, not running; then it opens - raised as the session-start watcher raises it - and
        // its capture must be handed to the sender at once; an app nobody ticked opening must not re-apply anything; and
        // it closing must drop the capture, on the three-second backstop timer. The "app" is this process, stood in by
        // name, so nothing else on the machine is captured. App capture is WASAPI's process loopback: there is no ASIO
        // form of it, so the one configuration is the whole of it.
        if (!RemSound.Sender.ProcessLoopbackCapture.IsSupported) return "signature checks only - this Windows has no process loopback";
        var running = new List<int>();
        RemSound.Sender.AudioAppEnumerator.PidsForTest = name =>
            string.Equals(name, "gate-remembered-app", StringComparison.OrdinalIgnoreCase) ? running.ToArray() : Array.Empty<int>();
        try
        {
            var profile = Profile.NewBlank();
            profile.WasapiSendMode = "applications";
            profile.SelectedSendApplications = ["gate-remembered-app"];
            profile.Password = RemSoundCrypto.Obfuscate("a password for the gate");   // or ticking "Send my audio" asks for one
            using var form = new MainForm(null, profile, null, null, headless: true);
            _ = form.Handle;
            _ = form.ApplyThenCaptureForTest(profile);   // what showing the window does with the profile: the send mode and apps
            Require(FieldOf<CheckBox>(form, "receiveAudioCheckbox"), "the main window has no receiveAudioCheckbox").Checked = false;
            Require(FieldOf<CheckBox>(form, "sendMyAudioCheckbox"), "the main window has no sendMyAudioCheckbox").Checked = true;
            var sender = Require(FieldOf<RemSound.Sender.AudioSender>(form, "sender"), "the main window has no sender");
            var logged = new List<string>();
            form.LogForTest.EventTapForTest = line => { lock (logged) logged.Add(line); };
            form.MarkConnectedForTest();
            void Pump() { for (var k = 0; k < 10; k++) Application.DoEvents(); }
            string Captured() => string.Join(",", sender.PendingSourcesForTest.Where(s => s.Kind == CaptureKind.ProcessLoopback).Select(s => s.DeviceId));

            var sendMode = Require(FieldOf<ListBox>(form, "sendModeList"), "the main window has no sendModeList");
            Check(sendMode.SelectedIndex == 1, $"premise: the profile's send mode must be applications ({sendMode.SelectedIndex})");
            form.AppSessionStartedForTest(4);
            Pump();
            Check(Captured() == "", $"premise: the remembered app is not running, so nothing is captured ({Captured()})");
            string Why() => $"sources handed over: {sender.PendingSourcesForTest.Count} [{string.Join(", ", sender.PendingSourcesForTest.Select(s => s.Kind + " " + s.DeviceId))}]; "
                + $"log: {string.Join(" | ", logged.TakeLast(6))}";

            var own = Environment.ProcessId;
            running.Add(own);
            form.AppSessionStartedForTest(own);
            Pump();
            Check(Captured() == ProcessLoopbackId.Format(own),
                $"the remembered app opening must be captured AT ONCE, from the session-start callback ({(Captured() == "" ? "nothing captured" : Captured())}; {Why()})");

            var handedOver = sender.PendingSourcesForTest;
            form.AppSessionStartedForTest(own + 1);
            Pump();
            Check(ReferenceEquals(sender.PendingSourcesForTest, handedOver), "an app nobody ticked opening must not re-apply the capture");

            running.Clear();
            var backstop = Require(FieldOf<System.Windows.Forms.Timer>(form, "sendAppsReconcileTimer"), "the main window has no sendAppsReconcileTimer");
            var onTick = Require(typeof(System.Windows.Forms.Timer).GetMethod("OnTick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
                "Timer.OnTick not found");
            onTick.Invoke(backstop, [EventArgs.Empty]);
            Pump();
            Check(Captured() == "", $"the app closing must drop its capture on the backstop timer ({Captured()})");
        }
        finally { RemSound.Sender.AudioAppEnumerator.PidsForTest = null; }
        return "signature stable when unchanged, changes when a ticked app opens or closes; through the window, the remembered app is "
             + "captured the moment it opens, an unticked app changes nothing, and closing drops it on the backstop timer";
    }

    /// <summary>Remembered applications are a GLOBAL, machine-wide list (like remembered peers), not
    /// per-profile — a shared "apps I send" address book — and can be cleared (the Preferences button).
    /// Verifies the store round-trips, dedupes case-insensitively to lower-case, and clears.</summary>
    private static string? RememberedApplicationsGlobal()
    {
        var store = new RemSoundSettingsStore("RemSound");
        var original = store.LoadRememberedApplications().ToList();
        try
        {
            store.SaveRememberedApplications(new[] { "VLC", "Firefox", "vlc" });
            var loaded = store.LoadRememberedApplications();
            Check(loaded.Count == 2, $"remembered apps must dedupe case-insensitively (got {loaded.Count})");
            Check(loaded.All(a => a == a.ToLowerInvariant()), "remembered app names must be stored lower-case");

            // Cross-instance read: the list must be MACHINE-WIDE (AppConfig-backed). The old backing was
            // the per-instance in-memory settings cache, so a second instance — or the next launch of the
            // app — saw an empty list and every remembered application was silently forgotten on exit.
            var second = new RemSoundSettingsStore("RemSound");
            Check(second.LoadRememberedApplications().Count == 2,
                "a separate store instance must see the same remembered applications (machine-wide persistence)");

            store.SaveRememberedApplications(Array.Empty<string>());
            Check(store.LoadRememberedApplications().Count == 0, "clearing must empty the remembered applications list");
            return "global remembered applications: round-trip, case-insensitive dedupe, cross-instance, and clear";
        }
        finally { store.SaveRememberedApplications(original); }
    }

    /// <summary>The peers list went machine-wide (AppConfig) with a ONE-TIME migration from each old
    /// profile's per-profile list. Regression guard for the bug where the migration re-ran every launch
    /// and RESURRECTED peers the user had just cleared: after a clear, re-loading the same profile (whose
    /// JSON still holds the old peers) must NOT bring them back. Works on the run's throwaway AppConfig, and saves/restores anyway.</summary>
    private static string? RememberedPeersMigrationOnce()
    {
        var store = new RemSoundSettingsStore("RemSound");
        var saved = AppConfig.Load();
        var savedPeers = saved.RememberedPeers;
        var savedMigrated = saved.RememberedPeersMigrated;
        try
        {
            // Clean slate: no global peers, migration not yet done.
            var c0 = AppConfig.Load(); c0.RememberedPeers = new(); c0.RememberedPeersMigrated = false; c0.Save();

            var p = new Profile { Title = "peers-migration-selftest" };
            p.RememberedPeers = new List<string> { "Alice", "Bob" };

            // First load of a profile that has legacy peers migrates them and sets the one-time flag.
            store.ApplyProfile(p);
            var migrated = store.LoadRememberedPeers();
            Check(migrated.Contains("Alice") && migrated.Contains("Bob"), "legacy per-profile peers must migrate into the global list");
            Check(AppConfig.Load().RememberedPeersMigrated, "the one-time migration flag must be set after migrating");

            // User clears the global peers list (the Preferences button).
            store.SaveRememberedPeers(Array.Empty<string>());
            Check(store.LoadRememberedPeers().Count == 0, "clearing must empty the global peers list");

            // Re-loading the SAME profile (its JSON still lists Alice/Bob) must NOT resurrect them.
            store.ApplyProfile(p);
            Check(store.LoadRememberedPeers().Count == 0,
                "a cleared peers list must NOT be resurrected by re-loading a profile (migration is one-time)");
            return "peers migrate once; a cleared list stays cleared across profile re-loads";
        }
        finally
        {
            var c = AppConfig.Load(); c.RememberedPeers = savedPeers; c.RememberedPeersMigrated = savedMigrated; c.Save();
        }
    }

    /// <summary>The dedicated ASIO control thread (AsioApartment) must run every work item on ONE STA
    /// thread (not the caller's), propagate exceptions back to the caller, and keep working after a work
    /// item throws — the guarantees that let the ASIO driver be opened AND closed from a single, pumped
    /// home thread (the fix for the native crash-on-close).</summary>
    private static string? AsioApartmentThread()
    {
        // Lives in Core since 2026-08-23 — BOTH ASIO backends use it now, capture and render (R1).
        using var apt = new RemSound.Core.AsioApartment("asio-selftest");
        var state = ApartmentState.Unknown;
        int workThread = 0, workThread2 = 0;
        apt.Invoke(() => { state = Thread.CurrentThread.GetApartmentState(); workThread = Environment.CurrentManagedThreadId; });
        apt.Invoke(() => workThread2 = Environment.CurrentManagedThreadId);
        Check(state == ApartmentState.STA, "the ASIO apartment must run work on an STA thread");
        Check(workThread == workThread2, "all work must run on the SAME dedicated thread");
        Check(workThread != Environment.CurrentManagedThreadId, "work must run on the apartment thread, not the caller's");

        var threw = false;
        try { apt.Invoke(() => throw new InvalidOperationException("boom")); }
        catch (InvalidOperationException ex) when (ex.Message == "boom") { threw = true; }
        Check(threw, "an exception on the apartment thread must propagate to the caller");

        var ranAfter = false;
        apt.Invoke(() => ranAfter = true);
        Check(ranAfter, "the apartment must keep working after a work item threw");

        // Bounded invoke: a wedged work item must return false promptly instead of hanging the caller
        // (this is what stops a wedged ASIO driver freezing a live driver-switch or the resume path).
        using var release = new ManualResetEventSlim(false);
        var sw = Stopwatch.StartNew();
        var completed = apt.Invoke(() => release.Wait(3000), timeoutMs: 150);
        sw.Stop();
        Check(!completed, "a work item that overruns the timeout must report false, not block");
        Check(sw.ElapsedMilliseconds < 1500, $"the bounded wait must return promptly (took {sw.ElapsedMilliseconds} ms)");
        release.Set(); // free the apartment thread so Dispose joins cleanly
        return "one dedicated STA thread; exceptions propagate; survives a throw; bounded invoke times out clean";
    }

    /// <summary>The instant capture-on-app-open watcher (AudioSessionStartWatcher) must construct, re-hook
    /// its default-device notification without throwing, and dispose idempotently — the plumbing behind
    /// "catch a per-app send from its very start" and the service's boot session-kick. (It hooks live
    /// WASAPI, so this proves lifecycle safety, not delivery of a real session event.)</summary>
    private static string? SessionStartWatcher()
    {
        // This used to construct, Rehook twice, Dispose twice and return a cheerful summary having
        // asserted NOTHING (found 2026-08-24 by the assertion-counter guard). "Did not throw" is not
        // the claim that matters here — an unhooked watcher never throws either, it just silently
        // stops catching apps at their first sound.
        RemSound.Sender.AudioSessionStartWatcher w;
        try { w = new RemSound.Sender.AudioSessionStartWatcher(_ => { }, _ => { }); }
        catch (Exception ex) { return Skip($"session watcher could not construct (no audio endpoint?): {ex.GetType().Name}: {ex.Message}"); }

        var managerField = Require(
            typeof(RemSound.Sender.AudioSessionStartWatcher).GetField("manager",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            "AudioSessionStartWatcher.manager not found — without reaching it this test can only prove nothing was thrown");
        bool Hooked() => managerField.GetValue(w) is not null;

        try
        {
            // Skip on INDEPENDENT evidence that there is nothing to hook. Deciding it from Hooked() itself meant a watcher that
            // silently failed to hook was reported as a skip, and the Check below it could never fail (found 2026-09-24).
            if (AudioDefaultFollower.ResolveDefaultRenderId() is null)
                return Skip("no default render endpoint on this machine, so there is nothing for the watcher to hook");

            // A silent hook failure is the whole failure mode: the app keeps running, and per-app
            // send just never catches anything at its start again.
            Check(Hooked(), "constructing the watcher must leave it hooked to the default render device");

            // Rehook runs on every default-device change, so it must re-establish the hook rather
            // than merely not throw, and it must not drip WASAPI handles while doing it.
            SettleForLeakCheck();
            var handlesBefore = SafeHandleCount();
            const int rehooks = 60;
            for (var i = 0; i < rehooks; i++)
            {
                w.Rehook();
                Check(Hooked(), $"Rehook must leave the watcher hooked (pass {i + 1}) — an unhooked watcher never fires and never complains");
            }
            SettleForLeakCheck();
            var growth = SafeHandleCount() - handlesBefore;
            // The bar is per-rehook, not a flat number: a real leak here is a DRIP that scales with
            // how often the default device changes over a long session, so the check has to scale
            // with the number of rehooks or a bigger sample would keep passing.
            Check(growth < rehooks / 2,
                $"{rehooks} rehooks grew the process by {growth} handles ({growth / (double)rehooks:0.00} per rehook) — Rehook "
                + "must dispose the previous session manager AND its device, or every default-device change leaks WASAPI "
                + "COM state for the life of the session");

            // Disposed means disposed: a stray Rehook after teardown would re-arm COM callbacks into
            // an object nothing owns any more.
            w.Dispose();
            Check(!Hooked(), "Dispose must unhook");
            w.Rehook();
            Check(!Hooked(), "Rehook after Dispose must do nothing — a disposed watcher must not re-arm COM callbacks into itself");
            w.Dispose();
            Check(!Hooked(), "a second Dispose must be a harmless no-op");

            return $"hooked on construction; {rehooks} rehooks each re-establish the hook and cost {growth} handles; "
                 + "Dispose unhooks, defeats a later Rehook, and is idempotent";
        }
        finally { w.Dispose(); }
    }

    /// <summary>Pins the two-list semantics Ed specified 2026-07-16 (no send-all option): a TICKED app
    /// must live in the Active list — even when it isn't running, marked "(not running)", so it can
    /// always be found and unticked — and must NOT appear in Remembered; an UNTICKED remembered app
    /// stays in Remembered. Runs the REAL reconcile against a headless main window, seeding the global
    /// remembered store with fake names (restored afterwards) so nothing on the machine can interfere.</summary>
    private static string? SendAppListSemantics()
    {
        if (!RemSound.Sender.ProcessLoopbackCapture.IsSupported)
            return Skip("process loopback needs Windows 10 build 19041+");

        const string ticked = "zzremsound_selftest_ticked";      // never a real process name
        const string unticked = "zzremsound_selftest_unticked";
        var store = new RemSoundSettingsStore("RemSound");
        var original = store.LoadRememberedApplications().ToList();
        try
        {
            store.SaveRememberedApplications(original.Concat(new[] { ticked, unticked }).ToList());

            MainForm mf;
            try { mf = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true); }
            catch (Exception ex) { return MainWindowCouldNotBeBuilt(ex); }
            using (mf)
            {
                var p = new Profile { Title = "app list semantics", WasapiSendMode = "applications" };
                p.SelectedSendApplications.Add(ticked);
                mf.ApplyThenCaptureForTest(p);

                var (activeRows, activeChecked, rememberedRows) = mf.SnapshotAppListsForTest();
                Check(activeRows.Contains(ticked, StringComparer.OrdinalIgnoreCase),
                    "a ticked app that isn't running must still appear in the Active list (so it can be unticked)");
                Check(activeChecked.Contains(ticked, StringComparer.OrdinalIgnoreCase),
                    "the ticked app must actually be ticked in the Active list");
                Check(!rememberedRows.Contains(ticked, StringComparer.OrdinalIgnoreCase),
                    "a ticked app must NOT appear in the Remembered list");
                Check(rememberedRows.Contains(unticked, StringComparer.OrdinalIgnoreCase),
                    "an unticked remembered app must stay in the Remembered list");

                // Delete on the Remembered list (issue #26): removing forgets the app machine-wide and
                // the list re-renders without it. Drives the real removal path the Delete key uses.
                mf.RemoveRememberedApplication(unticked);
                var (_, _, afterDelete) = mf.SnapshotAppListsForTest();
                Check(!afterDelete.Contains(unticked, StringComparer.OrdinalIgnoreCase),
                    "a deleted remembered app must leave the Remembered list");
                Check(!store.LoadRememberedApplications().Contains(unticked, StringComparer.OrdinalIgnoreCase),
                    "a deleted remembered app must leave the machine-wide remembered set");
            }
            return "ticked app: in Active + out of Remembered; unticked stays; Delete forgets machine-wide";
        }
        finally { store.SaveRememberedApplications(original); }
    }

    /// <summary>Puts something back when a using block ends, however it ends.</summary>
    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private static int FreeUdpPort()
    {
        using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint!).Port;
    }

    private static int CountControls(Control root, Func<Control, bool> predicate)
    {
        var n = 0;
        void Walk(Control p) { foreach (Control c in p.Controls) { if (predicate(c)) n++; Walk(c); } }
        Walk(root);
        return n;
    }

    private static void AuditForm(string formName, Form form, List<string> violations)
    {
        var all = new List<Control>();
        void Walk(Control parent) { foreach (Control c in parent.Controls) { all.Add(c); Walk(c); } }
        Walk(form);

        // Mnemonic uniqueness, per immediate container (the practical Alt-key scope).
        foreach (var group in all.Where(c => TryMnemonic(c.Text, out _)).GroupBy(c => c.Parent))
        {
            var counts = new Dictionary<char, int>();
            foreach (var c in group)
            {
                if (TryMnemonic(c.Text, out var letter))
                    counts[letter] = counts.TryGetValue(letter, out var n) ? n + 1 : 1;
            }
            foreach (var dup in counts.Where(kv => kv.Value > 1))
                violations.Add($"{formName}: Alt+{char.ToUpperInvariant(dup.Key)} is used by {dup.Value} controls in one group");
        }

        // Self-labelling controls (buttons, check boxes, radio buttons) must announce something.
        foreach (var c in all.Where(c => c is ButtonBase))
        {
            var name = !string.IsNullOrWhiteSpace(c.AccessibleName) ? c.AccessibleName : c.Text;
            if (string.IsNullOrWhiteSpace(name))
                violations.Add($"{formName}: a {c.GetType().Name} has no accessible name or text");
        }

        // NON-self-labelling controls must carry an AccessibleName of their own, and nothing checked
        // that until 2026-08-24 — blanking the master volume slider's name left the whole gate green.
        //
        // These are exactly the types that CANNOT fall back on anything: a TrackBar, ListBox,
        // ComboBox, NumericUpDown, CheckedListBox or TextBox has no Text a reader can use, and the
        // framework does not reliably derive a name from a neighbouring label — which is the whole
        // reason the working agreement says to set AccessibleName explicitly on them. Without one,
        // NVDA announces the role and the value and nothing about what the control IS: "slider, 40".
        foreach (var c in all.Where(c => c is TrackBar or ListBox or ComboBox or NumericUpDown or CheckedListBox or TextBox))
        {
            if (c is TextBox { ReadOnly: true, TabStop: false }) continue;   // a read-only readout nobody can reach
            // The edit box WinForms builds inside a NumericUpDown is a child nobody names: the
            // NumericUpDown itself carries the name and is what a screen reader announces.
            if (c.Parent is UpDownBase) continue;
            if (string.IsNullOrWhiteSpace(c.AccessibleName))
                violations.Add($"{formName}: a {c.GetType().Name} has no AccessibleName — it has no Text to fall back on, "
                             + "so a screen reader announces its role and value and nothing about what it governs");
        }

        // Tab-order sanity: the GetNextControl walk must TERMINATE — a cycle would trap a keyboard /
        // screen-reader user pressing Tab forever. Guards against a malformed tab order.
        var guard = 0;
        var seen = new HashSet<Control>();
        for (Control? cur = form.GetNextControl(form, true); cur is not null && guard < 10000; cur = form.GetNextControl(cur, true))
        {
            guard++;
            if (!seen.Add(cur)) { violations.Add($"{formName}: tab order forms a cycle at {cur.GetType().Name}"); break; }
        }
        if (guard >= 10000) violations.Add($"{formName}: tab-order walk did not terminate");
    }

    /// <summary>Extract the Alt mnemonic letter from a WinForms caption ('&amp;X' marks X; '&amp;&amp;'
    /// is a literal ampersand). Returns false when there is no mnemonic.</summary>
    private static bool TryMnemonic(string? text, out char letter)
    {
        letter = '\0';
        if (string.IsNullOrEmpty(text)) return false;
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] != '&') continue;
            if (text[i + 1] == '&') { i++; continue; } // escaped "&&" is a literal ampersand
            letter = char.ToLowerInvariant(text[i + 1]);
            return char.IsLetterOrDigit(letter);
        }
        return false;
    }

    // ---------------- helper ----------------

    private static string? ValueAfter(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && !args[i + 1].StartsWith('-'))
                return args[i + 1];
        }
        return null;
    }

    /// <summary>Every dialog the app can show, constructible headlessly. ONE list, shared by the
    /// presence audit and the control suite — two lists would drift and a dialog would fall out of
    /// one of them unnoticed.</summary>
    /// <param name="settings">The profile settings the Preferences dialog is given. The dialog suite passes its own, so it can
    /// see what the dialog changes in them; a fresh store when omitted.</param>
    internal static (string Name, Func<Form> Make)[] DialogFactories(RemSoundSettingsStore? settings = null) => new (string Name, Func<Form> Make)[]
        {
            ("Recording settings", () => new RecordingSettingsDialog(new RecordingSettings())),
            ("Push to talk settings", () => new PushToTalkDialog(new PushToTalkSettings(), RemSoundSettingsStore.PushToTalkDefaultKey, _ => null)),
            ("Metronome settings", () => new MetronomeSettingsDialog(new MetronomeSettings(), null, [])),
            // A REAL profile store with a saved profile: with an empty one, ticking "Start with a
            // specific profile" correctly shows "you have no saved profiles yet" — a modal that hangs
            // a headless run forever. The fix is an honest environment, not skipping the control.
            ("Preferences", () => new PreferencesDialog(
                settings ?? new RemSoundSettingsStore("RemSound"), StoreWithOneProfileForTest(),
                // Logging persists the way the main window's callback does, so the suite sees the box change something
                // and holds it to saying so.
                () => AppConfig.Load().LoggingEnabled,
                enabled => { var c = AppConfig.Load(); c.LoggingEnabled = enabled; c.Save(); },
                () => { }, () => 0, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, _ => { },
                () => (default(RouterMappingStatus), (IPEndPoint?)null, ""),
                _ => { }, _ => { })),
            ("Relay server notice", () => RelayNoticeDialog.Build()),
            // Where the DAW plugin goes, and Ed's message after a folder of the person's own (2026-09-25).
            ("Plugin install place", () => PluginInstallPlaceDialog.Build()),
            ("Plugin updates notice", () => PluginFolderNoticeDialog.Build()),
            // F1's context help window (2026-09-25), with a real entry from the manual.
            ("Context help window", () => ContextHelp.Build("Audio jitter buffer in milliseconds", "audio-profile.jitter-buffer")),
            ("Server", () => RelayConnectDialog.Build()),
            ("Service profile", () => new ServiceProfileDialog(RemSound.Core.Profile.NewBlank(), false)),
            ("About", () => new AboutDialog()),
            ("Add EQ band", () => new AddBandDialog()),
            ("Rename peer", () => new RenamePeerDialog("TestMachine", null)),
            ("Update install notice", () => new UpdateInstallNoticeDialog(
                new UpdateInfo("v9.9", new Version(9, 9, 0), "https://example.invalid/x.zip", "notes", "https://example.invalid/rel"))),
            // The inline-built dialogs, via their Build seams — previously invisible to this audit,
            // which is exactly how mnemonic-less buttons slipped through (single-instance, manual peer).
            ("Manual peer prompt", () => ManualPeerPrompt.Build().Dialog),
            ("Quick profile switch", QuickProfileSwitchDialog.BuildForAudit),
            ("Change profile password", () => ProfilePasswordDialog.Build("Audit", "pw").Dialog),
            ("Web listener", () => new WebListenerDialog(true, "kettle9tiger42moon", true, () => "On, on this computer's port 47840 for Tailscale Funnel. 1 browser is listening.", (_, _, _) => { })),
            ("Profile passwords manager", () => ProfilePasswordManagerDialog.Build(new ProfileStore(
                Path.Combine(AppConfig.UserDataDirectory, "selftest-pwmgr-" + Guid.NewGuid().ToString("N")))).Dialog),
            ("Profile name prompt", () => ProfileSaveAsPrompt.Build("Audit").Dialog),
            ("Service additional options", () => ServiceProfileDialog.BuildAdditionalOptions(false).Dialog),
            // The keyboard-shortcuts window: built inline and shown in one step until 2026-08-15, so
            // no audit could reach it. The "every window is reachable" guard caught it.
            ("Keyboard shortcuts", () => new MainFormHotkeyController(
                new RemSoundSettingsStore("RemSound"),
                () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { },
                () => { }, () => { }, () => { }, () => { }, () => { }, () => { }, () => { })
                .BuildKeyboardShortcutsDialogForAudit()),
            // The "press a key" window the Keyboard shortcuts window opens. In RemSound.Core, so the scan of window types
            // never saw it until 2026-09-24.
            ("Press a key", () => MainFormHotkeyController.NewHotkeyCaptureForm()),
            ("Profile selection", () => new ProfileSelectionDialog(new ProfileStore(
                Path.Combine(AppConfig.UserDataDirectory, "selftest-picker-" + Guid.NewGuid().ToString("N"))))),
            // The silent stand-in for a message box in a --headless copy (2026-09-24). Never in front of a person, but
            // a window like any other to the audits.
            ("Headless question", () => new HeadlessQuestionForm("Keep going?", "RemSound", MessageBoxButtons.YesNoCancel, MessageBoxDefaultButton.Button1)),
            // Plain windows built and shown in one step until 2026-09-24, so no audit could reach them. The guard that
            // every window is reachable only looked at window TYPES, and a plain Form is not a type of its own.
            ("Install options", () => AppInstaller.BuildInstallOptionsDialog(@"C:\Audit\RemSound", updating: false, out _)),
            ("Uninstall confirmation", () => AppInstaller.BuildUninstallConfirmDialog(null, @"C:\Audit\RemSound", pluginInstalled: true, serviceInstalled: true, out _)),
            ("Manage named peers", () =>
            {
                var window = new MainForm(null, RemSound.Core.Profile.NewBlank(), null, null, headless: true);
                var dialog = window.BuildManageNamedPeersDialog();
                dialog.Disposed += (_, _) => window.Dispose();
                return dialog;
            }),
        };

    /// <summary>A throwaway ProfileStore containing one saved profile, so dialogs that reasonably
    /// prompt when there are NO profiles ("Start with a specific profile") take their normal path
    /// instead of opening a modal at a test with nobody to answer it.</summary>
    internal static ProfileStore StoreWithOneProfileForTest()
    {
        var dir = Path.Combine(AppConfig.UserDataDirectory, "selftest-profiles-" + Guid.NewGuid().ToString("N"));
        var store = new ProfileStore(dir);
        try { var pr = RemSound.Core.Profile.NewBlank(); pr.Title = "Audit profile"; store.Save(pr); } catch { /* best-effort */ }
        return store;
    }
}
