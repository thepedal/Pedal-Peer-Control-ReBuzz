// Pedal Peer Control – ReBuzz Managed Machine
// Based on BTDSys PeerCtrl, original C++ © 2002-2008 Ed Powley (BTDSys)
// C# ReBuzz port by The Pedal
//
// Build:  dotnet build -c Release   (set ReBuzzDir in Directory.Build.props first)
// Deploy: DLL is written directly to $(ReBuzzDir)\Gear\Generators\

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Buzz.MachineInterface;   // IBuzzMachine, IBuzzMachineHost, MachineDecl, ParameterDecl, Sample, WorkModes
using BuzzGUI.Interfaces;      // IMenuItem, IMachine, IParameter, IParameterGroup, IBuzz, etc.
using NAudio.Midi;             // MidiOut — in NAudio.WinMM.dll from ReBuzz 1841+

namespace Pedal.PeerControl
{
    // =========================================================================
    // Mapping envelope (piecewise-linear curve, identical to original)
    // =========================================================================

    [Serializable]
    public class EnvPoint
    {
        public int X { get; set; }   // 0-65535
        public int Y { get; set; }   // 0-65535
    }

    [Serializable]
    public class EnvData
    {
        // null by default: XmlSerializer replaces a null list cleanly.
        // If it were initialised to a non-null list, XmlSerializer would ADD
        // the deserialized items to it, causing duplicate/crossed points.
        public List<EnvPoint> Points { get; set; } = null;

        public static List<EnvPoint> DefaultPoints() => new List<EnvPoint>
        {
            new EnvPoint { X = 0,     Y = 0      },   // input 0%   → param 0%
            new EnvPoint { X = 65535, Y = 65535  }    // input 100% → param 100%
        };

        // A curve needs at least two points. Points can be null (never set) or
        // an EMPTY list – a mapping that was never edited round-trips through
        // XML as an empty list, not null – and both mean "the default straight
        // line". Use GetPoints() everywhere instead of Points directly.
        // (A method, not a property: XmlSerializer would serialise a get-only
        // list property.)
        public bool IsDefaulted => Points == null || Points.Count < 2;

        public List<EnvPoint> GetPoints() => IsDefaulted ? DefaultPoints() : Points;

        /// <summary>
        /// For editing: make Points a real, valid list (materialising the
        /// default line if needed) and return it.
        /// </summary>
        public List<EnvPoint> EnsurePoints()
        {
            if (IsDefaulted) Points = DefaultPoints();
            return Points;
        }

        public float Evaluate(float pos)
        {
            var pts = GetPoints();
            if (pts.Count < 2) return pos;

            int p = 0;
            while (p < pts.Count - 2 && pts[p + 1].X <= pos) p++;

            var p0 = pts[p];
            var p1 = pts[p + 1];
            if (p1.X == p0.X) return p0.Y;

            float t = (pos - p0.X) / (float)(p1.X - p0.X);
            return p0.Y + t * (p1.Y - p0.Y);
        }

        public void Reset() => Points = DefaultPoints();
    }

    // =========================================================================
    // One assignment on a track  (a track may have many of these)
    // =========================================================================

    [Serializable]
    public class TrackAssignment : INotifyPropertyChanged
    {
        string _machineName    = "";
        int    _paramIndex     = -1;   // flat index into GetAllParams() list
        int    _targetTrack    = -1;   // -1 = all tracks on the target machine

        int    _midiChannel    = 0;    // 0=off, 1-16, 17=all
        int    _midiController = -1;   // -1=off, 0-127
        bool   _midiFeedback   = false;
        bool   _midiIncDec     = false;
        bool   _midiIncDecWrap = false;

        public string MachineName    { get => _machineName;    set { _machineName    = value ?? ""; N(); } }
        public int    ParamIndex     { get => _paramIndex;     set { _paramIndex     = value;        N(); } }
        public int    TargetTrack    { get => _targetTrack;    set { _targetTrack    = value;        N(); } }
        public int    MidiChannel    { get => _midiChannel;    set { _midiChannel    = value;        N(); } }
        public int    MidiController { get => _midiController; set { _midiController = value;        N(); } }
        public bool   MidiFeedback   { get => _midiFeedback;   set { _midiFeedback   = value;        N(); } }
        public bool   MidiIncDec     { get => _midiIncDec;     set { _midiIncDec     = value;        N(); } }
        public bool   MidiIncDecWrap { get => _midiIncDecWrap; set { _midiIncDecWrap = value;        N(); } }

        public EnvData Mapping { get; set; } = new EnvData();

        // Recording (v1.6.0). Not public, so not serialised.
        internal volatile int Applied       = int.MinValue;   // last value given to the target
        internal volatile int LoggedApplied = int.MinValue;

        // Runtime – not serialised
        [System.Xml.Serialization.XmlIgnore]
        public IMachine   ResolvedMachine { get; set; }
        [System.Xml.Serialization.XmlIgnore]
        public IParameter ResolvedParam   { get; set; }

        [System.Xml.Serialization.XmlIgnore]
        public string Label =>
            ResolvedMachine == null
                ? $"[{_machineName}] (not found)"
                : ResolvedParam == null
                    ? $"{_machineName} / (no param)"
                    : _targetTrack < 0
                        ? $"{_machineName} / {ResolvedParam.Name}"
                        : $"{_machineName} / {ResolvedParam.Name} [tr {_targetTrack}]";

        // ── MIDI feedback state (runtime only, v1.5.5) ────────────────────────
        // Written by the threads that apply values (audio, MIDI, UI) and read by
        // the feedback timer; each field is a single atomic read or write.

        volatile int     _lastCc     = -1;   // position the controller shows, -1 = unknown
        long             _lastMidiIn = long.MinValue / 2;
        long             _lastSentAt = long.MinValue / 2;
        bool             _mismatch;          // feedback timer only

        // While a knob is being turned, nothing is sent to it: an echo of a
        // slightly older position would pull the knob back.
        const int MidiHoldMs = 250;
        // A port that loops back into ReBuzz returns what was just sent.
        const int LoopbackMs = 150;

        /// <summary>Map a 0..1 position through the curve to a value of the target parameter.</summary>
        int MapToParam(float value01, IParameter param)
        {
            float mappedY = Mapping != null ? Mapping.Evaluate(value01 * 65535f) : value01 * 65535f;
            // mappedY is in [0,65535]: 0 = param min, 65535 = param max
            float f = mappedY / 65535f;

            int min  = param.MinValue;
            int max  = param.MaxValue + 1;
            int pval = (int)(f * (max - min) + min);
            return Math.Max(min, Math.Min(max - 1, pval));
        }

        /// <summary>
        /// Map value01 through the curve and set the target parameter.
        /// Mirrors CTrack::FloatToPVal + UpdateInertia send path from the original.
        /// MIDI feedback is not sent here: see Poll. Returns the target machine.
        /// </summary>
        public IMachine ApplyValue(float value01, BuzzGUI.Interfaces.IBuzz buzz)
        {
            // Re-resolve fresh every call – IParameter/IMachine references become
            // stale after song reload when ReBuzz recreates these objects.
            if (!TryGetTarget(buzz, out var machine, out var param)) return null;

            int pval = MapToParam(value01, param);

            if (_targetTrack < 0 && IsTrackParam(param))
                for (int tr = 0; tr < machine.TrackCount; tr++)
                    param.SetValue(tr, pval);
            else
                param.SetValue(_targetTrack < 0 ? 0 : _targetTrack, pval);
            Applied = pval;
            return machine;
        }

        /// <summary>The target as it is now, for a recording. False if there is none.</summary>
        internal bool Describe(IBuzz buzz, ControlInfo c)
        {
            if (!TryGetTarget(buzz, out var machine, out var param)) return false;
            c.Assignment   = this;
            c.Machine      = machine.Name;
            c.Parameter    = param.Name;
            c.TargetTrack  = IsTrackParam(param) ? _targetTrack : -1;
            c.Channel      = _midiChannel;
            c.Controller   = _midiController;
            c.IncDec       = _midiIncDec;
            c.Min          = param.MinValue;
            c.Max          = param.MaxValue;
            c.ValueAtStart = param.GetValue(_targetTrack < 0 ? 0 : _targetTrack);
            try { c.TextAtStart = param.DescribeValue(c.ValueAtStart) ?? ""; } catch { }
            var pts = (Mapping ?? new EnvData()).GetPoints();
            if (pts.Any(p => p.X != p.Y))
                c.Curve = pts.Select(p => new EnvPoint { X = p.X, Y = p.Y }).ToList();
            return true;
        }

        static bool IsTrackParam(IParameter p) =>
            p.Group != null && p.Group.Type == ParameterGroupType.Track;

        bool TryGetTarget(IBuzz buzz, out IMachine machine, out IParameter param)
        {
            machine = null;
            param   = null;
            if (string.IsNullOrEmpty(_machineName) || _paramIndex < 0 || buzz == null) return false;
            machine = PeerCtrlMachine.FindMachine(buzz, _machineName);
            if (machine == null) return false;
            var allp = PeerCtrlMachine.GetAllParams(machine);
            if (_paramIndex >= allp.Count) return false;
            param = allp[_paramIndex];
            return true;
        }

        /// <summary>The controller moved to this position (absolute CC).</summary>
        public void NoteMidiIn(int cc)
        {
            _lastCc = cc;
            System.Threading.Volatile.Write(ref _lastMidiIn, Environment.TickCount64);
        }

        /// <summary>True if this CC is only our own feedback coming back in.</summary>
        public bool IsLoopback(int cc) =>
            _midiFeedback && cc == _lastCc &&
            Environment.TickCount64 - System.Threading.Volatile.Read(ref _lastSentAt) < LoopbackMs;

        /// <summary>True if this assignment has a target parameter chosen.</summary>
        [System.Xml.Serialization.XmlIgnore]
        public bool HasTarget => !string.IsNullOrEmpty(_machineName) && _paramIndex >= 0;

        /// <summary>
        /// Called by the feedback timer. Looks at the target parameter as it is
        /// now, whoever changed it (this machine, the target's own slider, a
        /// pattern, a preset).
        /// If something else moved it and 'follow' is given, that is called with
        /// the Value (0-65534) that matches. Then, with Feedback on, a CC is sent
        /// if the controller shows another position.
        /// </summary>
        public void Poll(IBuzz buzz, TrackState ts, Action<int> follow)
        {
            int  ctrl = _midiController, chan = _midiChannel;
            bool feedback = _midiFeedback && ctrl >= 0 && chan != 0;
            if (!feedback) _lastCc = -1;   // send the position again when it is switched on
            if (!feedback && follow == null) return;

            // A knob is being turned, or a glide it started is still running
            if (!_midiIncDec &&
                ((ts.Sliding && ts.SlidingFromMidi) ||
                 Environment.TickCount64 - System.Threading.Volatile.Read(ref _lastMidiIn) < MidiHoldMs))
                return;

            if (!TryGetTarget(buzz, out _, out var param)) return;
            int pval = param.GetValue(_targetTrack < 0 ? 0 : _targetTrack);
            if (pval < param.MinValue || pval > param.MaxValue) return;

            bool matches = MapToParam(ts.ValueCurrent, param) == pval;
            if (matches)
                _mismatch = false;
            else
            {
                // Something else moved the parameter. Wait for a second look, so a
                // value caught halfway through ApplyValue isn't taken for one.
                if (!_mismatch) { _mismatch = true; return; }
                if (follow != null)
                {
                    follow(FindValue(pval, param, (int)(ts.ValueCurrent * 65534f + 0.5f)));
                    matches = MapToParam(ts.ValueCurrent, param) == pval;
                }
            }

            if (!feedback) return;

            // Where Value matches, show it exactly (a coarse parameter covers
            // several CC values).
            int cc = matches
                ? Math.Max(0, Math.Min(127, (int)(ts.ValueCurrent * 127f + 0.5f)))
                : FindCc(pval, param, _lastCc);

            if (cc == _lastCc) return;
            _lastCc = cc;
            System.Threading.Volatile.Write(ref _lastSentAt, Environment.TickCount64);
            MidiOutputHelper.Send(buzz, ctrl, chan, cc);
        }

        /// <summary>
        /// The Value (0-65534) that the curve maps to pval, or comes closest.
        /// An end stop is preferred, then the middle of the range that gives
        /// pval; if the curve reaches it in several places, the one nearest to
        /// 'current'.
        /// </summary>
        int FindValue(int pval, IParameter param, int current)
        {
            int best = current, bestErr = int.MaxValue, bestDist = int.MaxValue;
            void Try(int raw)
            {
                raw = Math.Max(0, Math.Min(65534, raw));
                int err  = Math.Abs(MapToParam(raw / 65534f, param) - pval);
                int dist = Math.Abs(raw - current);
                if (err < bestErr || (err == bestErr && dist < bestDist))
                { best = raw; bestErr = err; bestDist = dist; }
            }

            Try(0);
            Try(65534);
            if (bestErr == 0) return best;

            // Solve each straight piece of the curve for the middle of pval's step
            double y = (pval - param.MinValue + 0.5) * 65535.0 / (param.MaxValue + 1.0 - param.MinValue);
            var pts = (Mapping ?? new EnvData()).GetPoints();
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double x0 = pts[i].X, y0 = pts[i].Y, x1 = pts[i + 1].X, y1 = pts[i + 1].Y;
                double t  = y1 == y0 ? 0.5 : Math.Max(0.0, Math.Min(1.0, (y - y0) / (y1 - y0)));
                int raw   = (int)Math.Round((x0 + t * (x1 - x0)) * 65534.0 / 65535.0);
                Try(raw);
                if (bestErr != 0) { Try(raw - 1); Try(raw + 1); }
            }
            return best;
        }

        /// <summary>
        /// The controller position (0-127) whose mapped value is pval, or comes
        /// closest. Tries all 128, so it works for any curve. If a curve reaches
        /// the value in several places, the one nearest to 'current' is used.
        /// </summary>
        int FindCc(int pval, IParameter param, int current)
        {
            int best = 0, bestErr = int.MaxValue, bestDist = int.MaxValue;
            for (int cc = 0; cc < 128; cc++)
            {
                int err  = Math.Abs(MapToParam(cc / 127f, param) - pval);
                int dist = current < 0 ? 0 : Math.Abs(cc - current);
                if (err < bestErr || (err == bestErr && dist < bestDist))
                { best = cc; bestErr = err; bestDist = dist; }
            }

            // Several neighbouring positions can give the same value. Use the
            // middle one, or the end stop if they include it.
            int v = MapToParam(best / 127f, param), lo = best, hi = best;
            while (lo > 0   && MapToParam((lo - 1) / 127f, param) == v) lo--;
            while (hi < 127 && MapToParam((hi + 1) / 127f, param) == v) hi++;
            if (lo == 0 && hi == 127) return best;
            return lo == 0 ? 0 : hi == 127 ? 127 : (lo + hi) / 2;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        void N() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    // =========================================================================
    // Runtime per-track state (not serialised – rebuilt from parameters each session)
    // =========================================================================

    public class TrackState
    {
        public float ValueCurrent  = 0f;
        public float ValueTarget   = 0f;
        public float ValueStep     = 0f;
        public bool  Sliding       = false;
        public bool  SlidingFromMidi = false;
        public bool  PendingSend   = false;   // a glide was cut short, send its end
        public float LastSent      = -1f;
        public bool  Slaved        = false;

        // Values written to our own Value slider to follow the target (v1.5.6).
        // ReBuzz hands them back through SetValue up to a tick later; applying
        // them then would pull the target back to where it was.
        int  _own0 = -1, _own1 = -1;
        long _ownAt;
        const int OwnWriteMs = 1000;

        public void NoteOwnWrite(int raw)
        {
            lock (this) { _own1 = _own0; _own0 = raw; _ownAt = Environment.TickCount64; }
        }

        /// <summary>True (once) if this value is only our own write coming back.</summary>
        public bool TakeOwnWrite(int raw)
        {
            lock (this)
            {
                bool recent = Environment.TickCount64 - _ownAt < OwnWriteMs;
                if (recent && raw == _own1 && raw != _own0) { _own1 = -1; return true; }
                bool own = recent && raw == _own0;
                _own0 = _own1 = -1;
                return own;
            }
        }

        public List<TrackAssignment> Assignments = new List<TrackAssignment>();

        // User-entered name for this track, shown in the settings dialog's
        // Track dropdown. Empty = automatic (first assignment's label).
        // Only read/written by the dialog and MachineState – never on the
        // audio or MIDI threads.
        public string CustomLabel = "";

        /// <summary>
        /// The descriptive part of the track's dropdown label: the custom
        /// label if one is set, otherwise the first assignment that has a
        /// target, otherwise empty.
        /// </summary>
        public string DisplayDetail
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(CustomLabel)) return CustomLabel.Trim();
                return AutoDetail;
            }
        }

        /// <summary>Label of the first assignment with a target ("" if none).</summary>
        public string AutoDetail
        {
            get
            {
                // Indexed loop + try/catch: the dialog thread reads this while
                // ImportFinished / MachineState could be replacing the list.
                try
                {
                    for (int i = 0; i < Assignments.Count; i++)
                    {
                        var a = Assignments[i];
                        if (a != null && !string.IsNullOrEmpty(a.MachineName))
                            return a.Label;
                    }
                }
                catch (ArgumentOutOfRangeException) { }
                catch (InvalidOperationException)   { }
                return "";
            }
        }
    }

    // =========================================================================
    // Serialisable machine state  (assignments + configuration)
    // =========================================================================

    [Serializable]
    public class PeerCtrlState
    {
        public List<List<TrackAssignment>> TrackAssignments { get; set; }
            = new List<List<TrackAssignment>>();

        public int MidiIncDecAmount { get; set; } = 1024;
        public int SendFreq         { get; set; } = 2;
        public int StopOnMute       { get; set; } = 0;

        // Saved Value parameter for each track (0-65534), for feedback restoration
        // -1 means not saved
        public List<int> SavedTrackValues { get; set; } = new List<int>();

        // Custom track labels (v1.5.2). One entry per track; "" = automatic.
        // Absent in songs saved by earlier versions, which deserialise to an
        // empty list – every track then falls back to the automatic label.
        public List<string> TrackLabels { get; set; } = new List<string>();

        // Record CC Moves is on (v1.6.0). Only written when it is, so a song that
        // doesn't use it is saved exactly as by v1.5.7; earlier versions skip it.
        public bool RecordCCs { get; set; } = false;
        public bool ShouldSerializeRecordCCs() => RecordCCs;
    }

    // =========================================================================
    // The machine
    // =========================================================================

    [MachineDecl(
        Name        = "Pedal Peer Control",
        ShortName   = "PeerCtrl",
        Author      = "Ed Powley / ReBuzz port",
        MaxTracks   = PeerCtrlMachine.MAX_TRACKS,
        InputCount  = 0,
        OutputCount = 0)]
    public class PeerCtrlMachine : IBuzzMachine, INotifyPropertyChanged, IDisposable
    {
        public const int MAX_TRACKS = 64;
        internal const string Version = "1.6.0";

        IBuzzMachineHost host;

        // ── Global parameter: Inertia ─────────────────────────────────────────
        [ParameterDecl(
            Name        = "Inertia",
            Description = "Glide time in ticks/10 (0 = off, 10 = 1 tick, 1280 = 128 ticks)",
            MinValue    = 0,
            MaxValue    = 1280,
            DefValue    = 0)]
        public int Inertia
        {
            get => _inertia;
            set
            {
                _inertia      = value;
                InertiaOn     = value > 0;
                InertiaLength = value / 10.0f;
                if (!InertiaOn)
                    for (int i = 0; i < MAX_TRACKS; i++)
                        StopInertia(_tracks[i]);
                N(nameof(Inertia));
            }
        }
        int   _inertia;
        public bool  InertiaOn     { get; private set; }
        public float InertiaLength { get; private set; }  // in ticks

        // ── Track parameter: Slaved ───────────────────────────────────────────
        // Method form: void MethodName(int value, int track)
        [ParameterDecl(
            Name        = "Slaved",
            Description = "Mirror the previous track's value (switch: 0=no, 1=yes)",
            MinValue    = 0,
            MaxValue    = 1,
            DefValue    = 0)]
        public void SetSlaved(int value, int track)
        {
            if ((uint)track >= MAX_TRACKS) return;
            // Track 0 can never be slaved (original behaviour)
            _tracks[track].Slaved = (track > 0) && (value == 1);
        }

        // ── Track parameter: Value ────────────────────────────────────────────
        [ParameterDecl(
            Name        = "Value",
            Description = "Control value (0 = 0%, 65534 = 100%) passed through the mapping curve",
            MinValue    = 0,
            MaxValue    = 65534,
            DefValue    = 32767)]
        public void SetValue(int value, int track)
        {
            if ((uint)track >= MAX_TRACKS) return;
            if (_tracks[track].Slaved) return;
            if (_initialising)
            {
                _initialising = false;
                ResolveAllMachines();
            }
            if (_tracks[track].TakeOwnWrite(value)) return;
            ValueChange(_tracks[track], track, value / 65534.0f);
        }

        // ── "Attribute-equivalent" configuration ─────────────────────────────
        // The original used Buzz CMachineAttribute for these.  In the managed
        // API there is no AttributeDecl equivalent, so they live in
        // PeerCtrlState and are edited through the Settings dialog.

        /// <summary>Step size for MIDI CC 96/97 inc/dec encoders (0-65534).</summary>
        public int MidiIncDecAmount { get; set; } = 1024;

        /// <summary>
        /// How many Work() calls between inertia pushes.
        /// 0 = tick only (no sub-tick updates).
        /// Mirrors the original "Ctrl Rate" / "Send Freq" attribute.
        /// </summary>
        public int SendFreq { get; set; } = 2;

        /// <summary>When 1, no control changes are sent while the machine is muted.</summary>
        public int StopOnMute { get; set; } = 0;

        // ── Internal runtime state ────────────────────────────────────────────
        readonly TrackState[] _tracks = new TrackState[MAX_TRACKS];
        int  _updateCounter;
        int  _samplesAccum;
        int  _lastPos = -1;
        int  _lastTickLength;
        bool _initialising = true;

        IBuzz Buzz => host?.Machine?.Graph?.Buzz;

        // =====================================================================
        // Constructor
        // =====================================================================

        public PeerCtrlMachine(IBuzzMachineHost host)
        {
            this.host = host;
            for (int i = 0; i < MAX_TRACKS; i++)
                _tracks[i] = new TrackState();

            // A timer, not Work(): ReBuzz only calls Work() on machines that are
            // connected to the Master, and a control machine normally isn't.
            // The weak reference lets an abandoned machine be collected.
            var self = new WeakReference<PeerCtrlMachine>(this);
            System.Threading.Timer timer = null;
            timer = new System.Threading.Timer(_ =>
            {
                if (self.TryGetTarget(out var m)) m.PollFeedback();
                else timer?.Dispose();
            });
            _feedbackTimer = timer;
            timer.Change(FeedbackPollMs, FeedbackPollMs);
            CcLog.Register(this);
        }

        // =====================================================================
        // MIDI feedback (v1.5.5)
        // =====================================================================

        const int FeedbackPollMs = 30;
        readonly System.Threading.Timer _feedbackTimer;
        int           _polling;
        volatile bool _disposed;

        void PollFeedback()
        {
            // Skip a turn if the previous one is still busy (slow MIDI port)
            if (_disposed || System.Threading.Interlocked.Exchange(ref _polling, 1) != 0) return;
            try
            {
                var buzz    = Buzz;
                var machine = host?.Machine;
                if (buzz == null || machine == null) return;

                int numTracks = machine.TrackCount;
                for (int t = 0; t < numTracks && t < MAX_TRACKS; t++)
                {
                    var ts = _tracks[t];

                    // Value can follow the target only if there is exactly one, and
                    // not while it is gliding, mirrored by the next track, or being
                    // edited in the settings dialog.
                    int targets = 0;
                    for (int i = 0; i < ts.Assignments.Count; i++)
                        if (ts.Assignments[i]?.HasTarget == true) targets++;
                    bool canFollow = targets == 1 && !ts.Sliding && !ts.Slaved
                                  && !(t + 1 < MAX_TRACKS && _tracks[t + 1].Slaved)
                                  && _settingsWindow == null;

                    int track = t;
                    for (int i = 0; i < ts.Assignments.Count && !_disposed; i++)
                    {
                        var a = ts.Assignments[i];
                        if (a == null) continue;
                        a.Poll(buzz, ts, canFollow && a.HasTarget
                            ? raw => FollowTarget(ts, track, raw) : (Action<int>)null);
                    }
                }
            }
            // The song or the assignment list changed underneath: try again next time
            catch (Exception) { }
            finally { System.Threading.Volatile.Write(ref _polling, 0); }
        }

        /// <summary>
        /// Move this track's Value to match its target, without applying it to
        /// the target again. The song then reloads as it was left (v1.5.6).
        /// </summary>
        void FollowTarget(TrackState ts, int track, int raw)
        {
            float v = raw / 65534.0f;
            if (ts.ValueCurrent == v) return;
            ts.ValueCurrent = ts.ValueTarget = ts.LastSent = v;
            ts.NoteOwnWrite(raw);

            // Bit 16 tells ReBuzz not to record this as a slider move
            var groups = host?.Machine?.ParameterGroups;
            if (groups != null && groups.Count > 2)
                groups[2].Parameters.LastOrDefault()?.SetValue(track | (1 << 16), raw);
        }

        /// <summary>Called by ReBuzz when the machine is deleted or the song closes.</summary>
        public void Dispose()
        {
            _disposed = true;
            _feedbackTimer?.Dispose();
            try { CcLog.Unregister(this); } catch { }
        }

        // =====================================================================
        // IBuzzMachine – host binding
        // =====================================================================

        public IBuzzMachineHost Host
        {
            get => host;
            set => host = value;   // kept for interface compliance; set via constructor in practice
        }

        // =====================================================================
        // State serialisation
        // MachineState property name must match the class name used by ReBuzz
        // to know which type to (de)serialise.
        // =====================================================================

        public PeerCtrlState MachineState
        {
            get
            {
                var st = new PeerCtrlState
                {
                    MidiIncDecAmount = MidiIncDecAmount,
                    SendFreq         = SendFreq,
                    StopOnMute       = StopOnMute,
                    RecordCCs        = CcLog.Armed,
                };
                for (int t = 0; t < MAX_TRACKS; t++)
                {
                    st.TrackAssignments.Add(
                        new List<TrackAssignment>(_tracks[t].Assignments));
                    // Save the value as a raw int (0-65534); during a glide, its end
                    st.SavedTrackValues.Add((int)(_tracks[t].ValueTarget * 65534f + 0.5f));
                    st.TrackLabels.Add(_tracks[t].CustomLabel ?? "");
                }
                return st;
            }
            set
            {
                if (value == null) return;
                MidiIncDecAmount = value.MidiIncDecAmount;
                SendFreq         = value.SendFreq;
                StopOnMute       = value.StopOnMute;
                for (int t = 0; t < MAX_TRACKS; t++)
                {
                    _tracks[t].Assignments.Clear();
                    if (t < value.TrackAssignments.Count)
                        _tracks[t].Assignments.AddRange(value.TrackAssignments[t]);

                    _tracks[t].CustomLabel =
                        (value.TrackLabels != null && t < value.TrackLabels.Count)
                            ? (value.TrackLabels[t] ?? "")
                            : "";

                    // Restore saved value so feedback sends the correct position
                    if (t < value.SavedTrackValues.Count && value.SavedTrackValues[t] >= 0)
                    {
                        float v = Clamp01(value.SavedTrackValues[t] / 65534.0f);
                        _tracks[t].ValueCurrent = _tracks[t].ValueTarget = v;
                    }
                }
                _initialising = false;
                ResolveAllMachines();
                if (value.RecordCCs) CcLog.SetArmed(true);
            }
        }

        // ReBuzz calls this after template import so machine renames are applied
        public void ImportFinished(IDictionary<string, string> nameMap)
        {
            foreach (var ts in _tracks)
                foreach (var a in ts.Assignments)
                    if (nameMap.TryGetValue(a.MachineName, out var n))
                        a.MachineName = n;
            ResolveAllMachines();
        }

        // =====================================================================
        // Machine-graph resolution
        // =====================================================================

        public void ResolveAssignment(TrackAssignment a)
        {
            a.ResolvedMachine = null;
            a.ResolvedParam   = null;
            if (Buzz == null || string.IsNullOrEmpty(a.MachineName)) return;

            a.ResolvedMachine = FindMachine(Buzz, a.MachineName);

            if (a.ResolvedMachine == null || a.ParamIndex < 0) return;

            var allp = GetAllParams(a.ResolvedMachine);
            if (a.ParamIndex < allp.Count)
                a.ResolvedParam = allp[a.ParamIndex];
        }

        public void ResolveAllMachines()
        {
            if (Buzz == null) return;
            foreach (var ts in _tracks)
            {
                bool anyNewlyResolved = false;
                foreach (var a in ts.Assignments)
                {
                    bool wasMissing = a.ResolvedParam == null;
                    ResolveAssignment(a);
                    if (wasMissing && a.ResolvedParam != null)
                        anyNewlyResolved = true;
                }
                // Push the current value to any newly resolved targets immediately
                if (anyNewlyResolved && !_initialising)
                    SendNow(ts);
            }
        }

        /// <summary>
        /// Look up a machine in the song by name, safe to call from the MIDI and
        /// audio threads. ReBuzz builds Song.Machines by enumerating its live
        /// machine list without a lock, so if the song loader (UI thread) adds a
        /// machine at the same moment, the enumeration throws
        /// InvalidOperationException (Collection was modified). Retry a few times;
        /// if the list is still changing, return null and let the caller skip
        /// this one update (the next CC or Tick will apply it).
        /// </summary>
        public static IMachine FindMachine(IBuzz buzz, string name)
        {
            if (buzz == null || string.IsNullOrEmpty(name)) return null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    return buzz.Song?.Machines?.FirstOrDefault(m => m.Name == name);
                }
                catch (InvalidOperationException)
                {
                    System.Threading.Thread.Yield();
                }
            }
            return null;
        }

        /// <summary>
        /// Flat list of controllable parameters for a machine:
        /// global params first, then track params – skipping group 0 (internal).
        /// The list index is used as ParamIndex in TrackAssignment.
        /// </summary>
        public static List<IParameter> GetAllParams(IMachine m)
        {
            var list = new List<IParameter>();
            if (m?.ParameterGroups == null) return list;
            for (int g = 1; g < m.ParameterGroups.Count; g++)
            {
                var grp = m.ParameterGroups[g];
                if (grp?.Parameters != null)
                    list.AddRange(grp.Parameters);
            }
            return list;
        }

        // =====================================================================
        // Value-change + inertia engine
        // (mirrors CTrack::ValueChange + CTrack::UpdateInertia from original)
        // =====================================================================

        void ValueChange(TrackState ts, int trackIdx, float v01, bool fromMidi = false)
        {
            bool sendNow = true;
            lock (ts)   // Work() may be moving this track's glide on
            {
                ts.ValueTarget = Clamp01(v01);
                ts.PendingSend = false;

                float steps = InertiaOn ? InertiaLength * (host?.MasterInfo?.SamplesPerTick ?? 256) : 0f;
                if (steps > 0f)
                {
                    ts.ValueStep       = (ts.ValueTarget - ts.ValueCurrent) / steps;
                    ts.SlidingFromMidi = fromMidi;
                    ts.Sliding         = true;
                    sendNow            = false;
                }
                else
                {
                    ts.ValueCurrent = ts.ValueTarget;
                    ts.Sliding      = false;
                }
            }
            if (sendNow) SendNow(ts);

            int next = trackIdx + 1;
            if (next < MAX_TRACKS && _tracks[next].Slaved)
                ValueChange(_tracks[next], next, v01, fromMidi);
        }

        void SendNow(TrackState ts)
        {
            ts.ValueCurrent = Clamp01(ts.ValueCurrent);
            var buzz = Buzz;
            foreach (var a in ts.Assignments)
                a.ApplyValue(ts.ValueCurrent, buzz);
            ts.LastSent = ts.ValueCurrent;
        }

        void StopInertia(TrackState ts)
        {
            lock (ts)
            {
                if (!ts.Sliding) return;
                ts.Sliding      = false;
                ts.ValueCurrent = ts.ValueTarget;
                ts.PendingSend  = true;   // the end position still has to go out
            }
        }

        void UpdateInertia(TrackState ts, int numSamples)
        {
            float v;
            bool  fromMidi;
            lock (ts)
            {
                fromMidi = ts.SlidingFromMidi;
                if (ts.Sliding)
                {
                    ts.ValueCurrent = Clamp01(ts.ValueCurrent + ts.ValueStep * numSamples);
                    if (ts.ValueStep == 0f
                        || (ts.ValueStep > 0f && ts.ValueCurrent >= ts.ValueTarget)
                        || (ts.ValueStep < 0f && ts.ValueCurrent <= ts.ValueTarget))
                        StopInertia(ts);
                }
                else if (!ts.PendingSend) return;

                ts.PendingSend = false;
                ts.LastSent    = v = ts.ValueCurrent;
            }

            // SendControlChanges makes the target take the value in this block.
            // Without it a glide would move in steps of a whole tick.
            var buzz = Buzz;
            try
            {
                for (int i = 0; i < ts.Assignments.Count; i++)
                    ts.Assignments[i]?.ApplyValue(v, buzz)?.SendControlChanges();

                if (fromMidi && CcLog.Armed)
                    for (int i = 0; i < ts.Assignments.Count; i++)
                        if (ts.Assignments[i]?.HasTarget == true)
                            CcLog.Glide(host?.Machine?.Name, Array.IndexOf(_tracks, ts), v, ts.Assignments[i]);
            }
            // The dialog removed an assignment just now
            catch (ArgumentOutOfRangeException) { }
        }

        static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;

        // =====================================================================
        // IBuzzMachine – Tick / Work
        // =====================================================================

        public void Tick()
        {
            if (_initialising)
            {
                _initialising = false;
                ResolveAllMachines();
            }
            else
            {
                bool anyUnresolved = _tracks.Any(ts =>
                    ts.Assignments.Any(a => a.ResolvedParam == null && !string.IsNullOrEmpty(a.MachineName)));
                if (anyUnresolved)
                    ResolveAllMachines();
            }

            SyncFromParamValues();

            _samplesAccum  = 0;
            _updateCounter = 0;
        }

        void SyncFromParamValues()
        {
            try
            {
                var machine = host?.Machine;
                if (machine?.ParameterGroups == null) return;

                IParameterGroup trackGroup = null;
                foreach (var g in machine.ParameterGroups)
                    if (g?.Type == ParameterGroupType.Track) { trackGroup = g; break; }
                if (trackGroup == null) return;

                IParameter valueParam = null;
                foreach (var p in trackGroup.Parameters)
                    if (p.Name == "Value") { valueParam = p; break; }
                if (valueParam == null) return;

                int numTracks = machine.TrackCount;
                for (int t = 0; t < numTracks && t < MAX_TRACKS; t++)
                {
                    int raw = valueParam.GetValue(t);
                    if (raw == valueParam.NoValue) continue;
                    float v = Clamp01(raw / 65534.0f);
                    var ts = _tracks[t];
                    if (Math.Abs(v - ts.ValueCurrent) > 0.00001f || ts.LastSent < 0f)
                    {
                        ts.ValueCurrent = ts.ValueTarget = v;
                        SendNow(ts);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// The void, no-argument form makes this a control machine: ReBuzz runs
        /// it for every block of audio, before the other machines, whether or not
        /// it is connected to anything. (Until v1.5.7 it used the generator form,
        /// which only runs when connected to the Master, so Inertia did nothing.)
        /// </summary>
        public void Work()
        {
            var mi = host?.MasterInfo;
            if (mi == null) return;
            CcLog.Block(this, mi, Buzz);

            // This form isn't told the block size: work out the time since the
            // previous block from the position in the tick.
            int pos     = mi.PosInTick;
            int elapsed = 0;
            bool newTick = false;
            if (_lastPos >= 0)
            {
                elapsed = pos - _lastPos;
                newTick = elapsed <= 0;
                if (newTick) elapsed += _lastTickLength;
            }
            _lastPos        = pos;
            _lastTickLength = mi.SamplesPerTick;

            _samplesAccum += Math.Max(0, elapsed);
            _updateCounter++;

            // SendFreq: every so many blocks, 0 = once per tick
            if (SendFreq > 0 ? _updateCounter >= SendFreq : newTick)
            {
                int numTracks = host.Machine?.TrackCount ?? 0;
                for (int t = 0; t < numTracks && t < MAX_TRACKS; t++)
                    UpdateInertia(_tracks[t], _samplesAccum);

                _samplesAccum  = 0;
                _updateCounter = 0;
            }
        }

        // =====================================================================
        // MIDI CC input  (mirrors miex::MidiControlChange from original)
        // =====================================================================

        // Fired on every incoming MIDI CC – the settings dialog uses this for MIDI learn.
        // All controllers are reported, including 96/97: those are ordinary
        // CCs for an absolute assignment, and the Inc/Dec protocol's
        // controller number is in the value byte (the dialog decides which).
        public event Action<int, int, int> MidiCCReceived;  // ctrl (0-127), channel (0-based), value

        public void MidiControlChange(int ctrl, int channel, int value)
        {
            long arrived = System.Diagnostics.Stopwatch.GetTimestamp();
            MidiCCReceived?.Invoke(ctrl, channel, value);

            int numTracks = host?.Machine?.TrackCount ?? 0;
            for (int t = 0; t < numTracks && t < MAX_TRACKS; t++)
            {
                var ts = _tracks[t];
                bool handled = false;
                foreach (var a in ts.Assignments)
                {
                    if (a.MidiChannel == 0)   continue;
                    if (a.MidiController < 0) continue;

                    bool chanOk = a.MidiChannel == 17
                               || a.MidiChannel == channel + 1;
                    if (!chanOk) continue;

                    if (a.MidiIncDec && (ctrl == 96 || ctrl == 97))
                    {
                        if (value != a.MidiController) continue;

                        float step = MidiIncDecAmount / 65534.0f;
                        float newT = ts.ValueTarget + (ctrl == 96 ? step : -step);

                        if (newT > 1.0f)
                            newT = a.MidiIncDecWrap ? newT - 1.0f : 1.0f;
                        else if (newT < 0.0f)
                            newT = a.MidiIncDecWrap ? newT + 1.0f : 0.0f;

                        ValueChange(ts, t, newT, fromMidi: true);
                        handled = true;
                    }
                    else if (ctrl == a.MidiController)
                    {
                        if (a.IsLoopback(value)) continue;
                        a.NoteMidiIn(value);
                        ValueChange(ts, t, value / 127.0f, fromMidi: true);
                        handled = true;
                    }
                }

                // Feed the new value back into the pattern editor's Value parameter
                // so the slider follows MIDI input visually
                if (handled)
                {
                    try
                    {
                        int pval = (int)(ts.ValueTarget * 65534.0f + 0.5f);
                        pval = Math.Max(0, Math.Min(65534, pval));
                        // Group 2 = track params; Value is the last param in track group
                        var machine = host?.Machine;
                        if (machine?.ParameterGroups?.Count > 2)
                        {
                            var trackGroup = machine.ParameterGroups[2];
                            var valueParam = trackGroup?.Parameters?.LastOrDefault();
                            // It is applied already (or gliding there): don't
                            // start again when ReBuzz hands it back
                            ts.NoteOwnWrite(pval);
                            valueParam?.SetValue(t, pval);
                        }
                    }
                    catch { }

                    if (CcLog.Armed) LogMove(arrived, ctrl, channel, value, t);
                }
            }
        }

        // =====================================================================
        // Recording of controller moves (v1.6.0, see CcLog.cs)
        // =====================================================================

        /// <summary>One row per target that the move reaches: this track's, and those of
        /// the slaved tracks after it.</summary>
        void LogMove(long arrived, int ctrl, int channel, int value, int track)
        {
            try
            {
                string name = host?.Machine?.Name;
                int t = track;
                bool any = false;
                do
                {
                    var ts = _tracks[t];
                    for (int i = 0; i < ts.Assignments.Count; i++)
                    {
                        var a = ts.Assignments[i];
                        if (a?.HasTarget != true) continue;
                        CcLog.Move(arrived, ctrl, channel, value, name, t, ts.ValueTarget, a);
                        any = true;
                    }
                } while (++t < MAX_TRACKS && _tracks[t].Slaved);
                if (!any) CcLog.Move(arrived, ctrl, channel, value, name, track, _tracks[track].ValueTarget, null);
            }
            // The dialog changed the list just now
            catch (ArgumentOutOfRangeException) { }
        }

        /// <summary>Add every assignment that has a target, with its values now. GUI thread.</summary>
        internal void DescribeControls(List<ControlInfo> list)
        {
            var buzz = Buzz;
            var machine = host?.Machine;
            if (buzz == null || machine == null) return;
            int numTracks = machine.TrackCount;
            for (int t = 0; t < numTracks && t < MAX_TRACKS; t++)
            {
                var ts = _tracks[t];
                foreach (var a in ts.Assignments.ToArray())
                {
                    if (a == null) continue;
                    var c = new ControlInfo
                    {
                        Peer = machine.Name, PeerTrack = t, TrackLabel = ts.CustomLabel ?? "",
                        PeerValue = ts.ValueCurrent, Slaved = ts.Slaved, Inertia = _inertia
                    };
                    if (a.Describe(buzz, c)) list.Add(c);
                }
            }
        }

        void ToggleRecording()
        {
            CcLog.SetArmed(!CcLog.Armed);
            try { Buzz?.SetModifiedFlag(); } catch { }
        }

        void ShowLastRecording()
        {
            string f = CcLog.LastFile;
            if (System.IO.File.Exists(f))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + f + "\"");
        }

        // =====================================================================
        // Context-menu commands
        // =====================================================================

        // IDs 0 and 1 are as in earlier versions
        public IEnumerable<IMenuItem> Commands
        {
            get
            {
                yield return new MenuEntry(0, "Assignment Settings...", OpenSettings);
                yield return new MenuEntry(10, "Record CC Moves", ToggleRecording) { IsCheckable = true, IsChecked = CcLog.Armed };
                if (CcLog.LastFile.Length > 0)
                    yield return new MenuEntry(11, "Show Last CC Recording...", ShowLastRecording);
                yield return new MenuEntry(1, "About...", ShowAbout);
            }
        }

        /// <summary>
        /// Called by ReBuzz when the user clicks a context-menu item,
        /// matching the original C++ CMachineInterface::Command(int i) pattern.
        /// </summary>
        public void Command(int id)
        {
            switch (id)
            {
                case 0: OpenSettings(); break;
                case 1: ShowAbout();    break;
                case 10: ToggleRecording();   break;
                case 11: ShowLastRecording(); break;
            }
        }

        SettingsWindow _settingsWindow;

        void OpenSettings()
        {
            // If already open, bring it to the front on its own thread
            if (_settingsWindow != null)
            {
                _settingsWindow.Dispatcher.Invoke(() => _settingsWindow.Activate());
                return;
            }

            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    _settingsWindow = new SettingsWindow(this);
                    _settingsWindow.Closed += (s, e) => _settingsWindow = null;
                    _settingsWindow.ShowDialog();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        $"{ex.GetType().Name}\n{ex.Message}",
                        "Pedal Peer Control",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                finally
                {
                    _settingsWindow = null;
                }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
        }

        void ShowAbout()
        {
            MessageBox.Show(
                $"Pedal Peer Control v{Version}\n" +
                "Based on BTDSys PeerCtrl © 2002–2008 Ed Powley (BTDSys)\n\n" +
                "ReBuzz C# managed machine port.",
                "Pedal Peer Control",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        // =====================================================================
        // Helpers exposed to the settings dialog
        // =====================================================================

        public TrackState GetTrack(int i)    => _tracks[i];
        public int        ActiveTrackCount   => host?.Machine?.TrackCount ?? 1;
        public IBuzz      BuzzHost           => Buzz;

        // =====================================================================
        // INotifyPropertyChanged
        // =====================================================================

        public event PropertyChangedEventHandler PropertyChanged;
        void N(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    // =========================================================================
    // MenuEntry – derives from DependencyObject so WPF TwoWay bindings on
    // IsChecked etc. work without TypeDescriptor/interface read-only issues.
    // =========================================================================

    sealed class MenuEntry : System.Windows.DependencyObject, IMenuItem,
                             System.ComponentModel.INotifyPropertyChanged
    {
        // --- DependencyProperties (WPF can always bind TwoWay to these) ---

        public static readonly System.Windows.DependencyProperty IsCheckedProperty =
            System.Windows.DependencyProperty.Register(
                "IsChecked", typeof(bool), typeof(MenuEntry),
                new System.Windows.PropertyMetadata(false));

        public static readonly System.Windows.DependencyProperty IsEnabledProperty =
            System.Windows.DependencyProperty.Register(
                "IsEnabled", typeof(bool), typeof(MenuEntry),
                new System.Windows.PropertyMetadata(true));

        // --- Constructor ---

        public MenuEntry(int id, string text, Action action)
        {
            ID      = id;
            Text    = text;
            _action = action;
        }
        readonly Action _action;

        // --- IMenuItem ---

        public int    ID           { get; }
        public string Text         { get; }
        public string GestureText  => null;
        public object CommandParameter => null;

        public bool IsChecked
        {
            get => (bool)GetValue(IsCheckedProperty);
            set => SetValue(IsCheckedProperty, value);
        }
        public bool IsEnabled
        {
            get => (bool)GetValue(IsEnabledProperty);
            set => SetValue(IsEnabledProperty, value);
        }

        public bool IsCheckable      { get; set; } = false;
        public bool IsDefault        { get; set; } = false;
        public bool IsSeparator      { get; set; } = false;
        public bool IsLabel          { get; set; } = false;
        public bool StaysOpenOnClick { get; set; } = false;

        public IEnumerable<IMenuItem> Children => null;

        // ICommand – ReBuzz may call Execute; we also implement Command(int id)
        public System.Windows.Input.ICommand Command =>
            new RelayCommand(() => _action?.Invoke());

        // INotifyPropertyChanged
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged
        { add { } remove { } }
    }

    sealed class RelayCommand : System.Windows.Input.ICommand
    {
        readonly Action _execute;
        public RelayCommand(Action execute) { _execute = execute; }
        public bool CanExecute(object parameter) => true;
        public void Execute(object parameter)    => _execute?.Invoke();
        public event EventHandler CanExecuteChanged { add { } remove { } }
    }

    // =========================================================================
    // MIDI output helper — uses NAudio.WinMM (ships with ReBuzz 1841+).
    // MidiOut moved from NAudio.Midi to NAudio.WinMM in NAudio 3.x.
    // =========================================================================

    static class MidiOutputHelper
    {
        static readonly object _lock = new object();
        static readonly Dictionary<int, MidiOut> _outs = new Dictionary<int, MidiOut>();
        static readonly HashSet<int> _failed = new HashSet<int>();   // already reported

        /// <summary>
        /// Send a CC to every MIDI output. Outputs that are ticked in ReBuzz's
        /// preferences go through ReBuzz, which already has them open: many
        /// drivers refuse a second open. The others are opened here.
        /// </summary>
        public static void Send(IBuzz buzz, int controller, int channel, int ccVal)
        {
            if (controller < 0 || controller > 127 || channel == 0) return;
            ccVal = Math.Max(0, Math.Min(127, ccVal));

            lock (_lock)
            {
                var hostDevs = new HashSet<int>();
                try
                {
                    var outs = buzz?.GetMidiOuts();
                    if (outs != null)
                        foreach (var o in outs) hostDevs.Add(o.Item1);
                }
                catch { }

                foreach (int dev in hostDevs)
                {
                    // Release our own handle if the output was ticked later on
                    Close(dev);
                    ForEachChannel(channel, ch =>
                        buzz.SendMIDIOutput(dev, MakeCC(controller, ccVal, ch)));
                }

                int numDevices = 0;
                try { numDevices = MidiOut.NumberOfDevices; }
                catch (Exception ex) { Report(buzz, -1, ex); }

                for (int dev = 0; dev < numDevices; dev++)
                {
                    if (hostDevs.Contains(dev)) continue;
                    try
                    {
                        if (!_outs.TryGetValue(dev, out var midiOut))
                            _outs[dev] = midiOut = new MidiOut(dev);
                        ForEachChannel(channel, ch =>
                            midiOut.Send(MakeCC(controller, ccVal, ch)));
                        _failed.Remove(dev);
                    }
                    catch (Exception ex)
                    {
                        Close(dev);
                        Report(buzz, dev, ex);
                    }
                }
            }
        }

        static void ForEachChannel(int channel, Action<int> send)
        {
            if (channel == 17)
                for (int ch = 1; ch <= 16; ch++) send(ch);
            else
                send(channel);
        }

        static void Close(int dev)
        {
            if (!_outs.TryGetValue(dev, out var m)) return;
            try { m.Dispose(); } catch { }
            _outs.Remove(dev);
        }

        // One line in ReBuzz's debug console per output, until it works again
        static void Report(IBuzz buzz, int dev, Exception ex)
        {
            if (!_failed.Add(dev)) return;
            string name = "MIDI output";
            try { if (dev >= 0) name = MidiOut.DeviceInfo(dev).ProductName; } catch { }
            try { buzz?.DCWriteLine($"Pedal Peer Control: can't send MIDI feedback to {name}: {ex.Message}"); }
            catch { }
        }

        static int MakeCC(int ctrl, int val, int ch) =>
            (0xB0 | ((ch - 1) & 0x0F)) | (ctrl << 8) | (val << 16);

        public static void DisposeAll()
        {
            lock (_lock)
            {
                foreach (var m in _outs.Values) try { m.Dispose(); } catch { }
                _outs.Clear();
            }
        }
    }
}
