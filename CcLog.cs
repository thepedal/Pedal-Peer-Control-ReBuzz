// CcLog.cs – records CC moves to files that line up with the Hard Disk
// Recorder's WAV (v1.6.0).
//
// One log serves every Peer Control in the song: they all live in this
// assembly, so the class is static.
//
// Lining up with the WAV. The recorder saves whatever ReBuzz hands it through
// IBuzz.MasterTapMultiChannel, on the GUI thread, some time after the audio was
// made. So its file can't be timed with a clock. Instead:
//   1. Just before it starts, the recorder sets MasterTapChannelCount, which
//      raises PropertyChanged. OnBuzzChanged queues OnRecorderStarted ahead of
//      any waiting audio, so this class listens from the same block on as the
//      recorder and can count the frames in the WAV.
//   2. Now and then Work() posts a marker through the same GUI queue the audio
//      uses, before its own block's audio. When the marker comes out, the frames
//      counted so far are exactly the place of that block in the WAV.
// Between markers the position follows from the engine's position in the tick.
//
// Threads: Block and Glide on the audio threads, Move on the MIDI thread, the
// rest on the GUI thread, files on a pool thread. _gate is only ever held for a
// few list operations.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Buzz.MachineInterface;
using BuzzGUI.Common;
using BuzzGUI.Interfaces;

namespace Pedal.PeerControl
{
    enum CcKind : byte { Start, Play, Stop, Cc, Glide }

    /// <summary>Where the song was at one point of the engine's frame count.</summary>
    struct SongPoint
    {
        public long Abs;
        public int  Tick, PosInTick, SamplesPerTick, Bpm, Tpb;
        public bool Playing;
    }

    struct CcRow
    {
        public CcKind Kind;
        public long   Qpc;
        public SongPoint At;
        public byte   Status, D1, D2;      // the MIDI message (Cc and Start)
        public bool   HasCc;
        public string Peer;
        public int    Track;               // 0-based Peer Control track, -1 = none
        public float  Value;               // 0..1; for Cc the value asked for
        public TrackAssignment Assignment;
        public int    Applied;             // target parameter value, MinValue = unknown
    }

    /// <summary>One assignment as it was when the recording began.</summary>
    sealed class ControlInfo
    {
        public TrackAssignment Assignment;
        public string Peer, TrackLabel, Machine, Parameter, TextAtStart = "";
        public int    PeerTrack, TargetTrack, Channel, Controller, Min, Max, ValueAtStart, Inertia;
        public bool   IncDec, Slaved;
        public float  PeerValue;
        public List<EnvPoint> Curve;       // null = linear
        public string Target => TargetTrack < 0 ? $"{Machine} / {Parameter}" : $"{Machine} / {Parameter} [tr {TargetTrack}]";
    }

    sealed class CcTake
    {
        public bool     WithRecorder;
        public string   BasePath;          // null = choose one when saving
        public string   WavName = "", Song = "";
        public DateTime StartTime = DateTime.Now;
        public long     StartQpc = Stopwatch.GetTimestamp();
        public long     StartAbs = -1;
        public int      SampleRate, ReBuzzBuild;
        public long     WavFrames = -1;    // set when a recorder take ends
        public bool     Saved;
        public readonly List<CcRow>     Rows     = new List<CcRow>(1024);
        public readonly List<SongPoint> Points   = new List<SongPoint>(1024);
        public readonly List<(long abs, long wav)> Anchors = new List<(long, long)>();
        public List<ControlInfo> Controls = new List<ControlInfo>();

        /// <summary>Engine frame count to position in the WAV (or since Play, without one).</summary>
        public long ToWav(long abs)
        {
            if (Anchors.Count == 0) return Math.Max(0, abs - StartAbs);
            int i = Anchors.Count - 1;
            while (i > 0 && Anchors[i].abs > abs) i--;
            return Math.Max(0, abs - Anchors[i].abs + Anchors[i].wav);
        }

        public CcTake Copy()
        {
            var c = (CcTake)MemberwiseClone();
            return new CcTake
            {
                WithRecorder = c.WithRecorder, BasePath = c.BasePath, WavName = c.WavName, Song = c.Song, StartTime = c.StartTime,
                StartQpc = c.StartQpc, StartAbs = c.StartAbs, SampleRate = c.SampleRate, ReBuzzBuild = c.ReBuzzBuild,
                WavFrames = c.WavFrames, Controls = c.Controls
            }.With(Rows, Points, Anchors);
        }
        CcTake With(List<CcRow> r, List<SongPoint> p, List<(long, long)> a) { Rows.AddRange(r); Points.AddRange(p); Anchors.AddRange(a); return this; }
    }

    static class CcLog
    {
        const int AnchorEvery = 64;        // blocks
        const int AutosaveMs  = 10000;

        static readonly object _gate = new object(), _saveGate = new object();
        static readonly List<WeakReference<PeerCtrlMachine>> _machines = new List<WeakReference<PeerCtrlMachine>>();

        static volatile bool _armed;
        public static bool Armed => _armed;
        public static string LastFile { get; private set; } = "";

        // ── under _gate ──────────────────────────────────────────────────────
        static CcTake _take;
        static readonly List<CcRow> _pending = new List<CcRow>(256);   // arrived, not yet in a block
        static bool _have, _wasPlaying, _wantAnchor;
        static SongPoint _at;
        static PeerCtrlMachine _opener;
        static int _sinceAnchor;
        static SongPoint _lastPoint;

        // ── GUI thread ───────────────────────────────────────────────────────
        static IBuzz  _buzz;
        static object _recorder;           // the recorder's window, while it is recording
        static PropertyInfo _isRecording;
        static FieldInfo    _recState;
        static long   _wavFrames;
        static Timer  _autosave;

        // =====================================================================
        // Machines and arming (GUI thread)
        // =====================================================================

        public static void Register(PeerCtrlMachine m)
        {
            lock (_machines) _machines.Add(new WeakReference<PeerCtrlMachine>(m));
        }

        public static void Unregister(PeerCtrlMachine m)
        {
            bool last;
            lock (_machines)
            {
                _machines.RemoveAll(w => !w.TryGetTarget(out var x) || ReferenceEquals(x, m));
                last = _machines.Count == 0;
            }
            lock (_gate) if (ReferenceEquals(_opener, m)) _opener = null;
            if (last) SetArmed(false, wait: true);     // the song is closing
        }

        static List<PeerCtrlMachine> Machines()
        {
            lock (_machines)
            {
                var l = new List<PeerCtrlMachine>();
                foreach (var w in _machines) if (w.TryGetTarget(out var m)) l.Add(m);
                return l;
            }
        }

        public static void SetArmed(bool on, bool wait = false)
        {
            if (on == _armed) return;
            if (on)
            {
                _buzz = Global.Buzz;
                if (_buzz == null) return;
                lock (_gate) { _have = false; _pending.Clear(); _take = null; }
                _buzz.PropertyChanged += OnBuzzChanged;
                _autosave = new Timer(_ => Autosave(), null, AutosaveMs, AutosaveMs);
                _armed = true;
            }
            else
            {
                _armed = false;
                _buzz.PropertyChanged -= OnBuzzChanged;
                _autosave?.Dispose();
                StopListening();
                var t = Detach();
                if (t != null) Save(t, wait);
            }
        }

        /// <summary>End the current take, if any, and hand it over.</summary>
        static CcTake Detach()
        {
            lock (_gate)
            {
                var t = _take;
                _take = null;
                _pending.Clear();
                if (t != null && t.WithRecorder) t.WavFrames = _wavFrames;
                return t;
            }
        }

        // =====================================================================
        // Following the Hard Disk Recorder (GUI thread)
        // =====================================================================

        static void OnBuzzChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != "MasterTapChannelCount") return;
            // Send priority: after the recorder's own click handler has finished,
            // but before any audio that is waiting in the queue.
            Application.Current?.Dispatcher?.BeginInvoke(DispatcherPriority.Send, (Action)OnRecorderStarted);
        }

        static void OnRecorderStarted()
        {
            if (!_armed) return;
            try
            {
                if (_recorder != null) EndRecorderTake();       // stopped and started again at once
                if (_buzz.OverrideAudioDriver) return;          // rendering: nobody is performing

                object rec = null;
                foreach (Window w in Application.Current.Windows)
                    if (w.GetType().Name == "HDRecorderWindow") rec = w;
                var isRec = rec?.GetType().GetProperty("IsRecording");
                if (isRec == null || !(isRec.GetValue(rec) is bool on) || !on) return;

                _isRecording = isRec;
                _recState    = rec.GetType().GetField("state", BindingFlags.Instance | BindingFlags.NonPublic);
                string path  = rec.GetType().GetProperty("OutputPath")?.GetValue(rec) as string;

                var t = NewTake(withRecorder: true);
                if (!string.IsNullOrEmpty(path))
                {
                    t.WavName  = Path.GetFileName(path);
                    t.BasePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFileNameWithoutExtension(path));
                }
                t.Controls = Snapshot();

                _wavFrames = 0;
                _recorder  = rec;
                CcTake old;
                lock (_gate)
                {
                    old = _take;             // Play was pressed before Record
                    _take = t;
                    _pending.Clear();
                    _wantAnchor = true;
                    _lastPoint = default;
                }
                if (old != null) Save(old);
                _buzz.MasterTapMultiChannel += OnTap;
            }
            catch (Exception ex) { Report("can't follow the Hard Disk Recorder: " + ex.Message); }
        }

        /// <summary>One block of the recorder's audio. The recorder subscribed first, so it has
        /// already dealt with this block and its state is up to date.</summary>
        static void OnTap(float[] samples, int channels, SongTime time)
        {
            var rec = _recorder;
            if (rec == null) return;
            bool on;
            try { on = (bool)_isRecording.GetValue(rec); } catch { on = false; }
            if (!on) { EndRecorderTake(); return; }
            // Record Loop waits for the start of the loop before it saves anything
            if (_recState?.GetValue(rec)?.ToString() == "WaitingForStart") return;
            if (_wavFrames == 0) lock (_gate) _wantAnchor = true;
            _wavFrames += samples.Length / Math.Max(1, channels);
        }

        static void EndRecorderTake()
        {
            StopListening();
            var t = Detach();
            if (t != null) Save(t);
        }

        static void StopListening()
        {
            if (_recorder == null) return;
            _recorder = null;
            try { _buzz.MasterTapMultiChannel -= OnTap; } catch { }
        }

        static void OnMarker(CcTake t, long abs)
        {
            if (_recorder == null || _wavFrames == 0) { lock (_gate) if (ReferenceEquals(_take, t)) _wantAnchor = true; return; }
            lock (_gate) if (ReferenceEquals(_take, t)) t.Anchors.Add((abs, _wavFrames));
        }

        // =====================================================================
        // Audio threads
        // =====================================================================

        /// <summary>Called by every Peer Control at the start of its Work. The first one to
        /// arrive in a block moves the clock on; the others find it done.</summary>
        public static void Block(PeerCtrlMachine m, MasterInfo mi, IBuzz buzz)
        {
            if (!_armed || buzz == null) return;
            var song = buzz.Song;
            var now = new SongPoint
            {
                Tick = song?.PlayPosition ?? 0, PosInTick = mi.PosInTick, SamplesPerTick = mi.SamplesPerTick,
                Bpm = mi.BeatsPerMin, Tpb = mi.TicksPerBeat, Playing = buzz.Playing
            };
            bool offline = buzz.OverrideAudioDriver;
            CcTake started = null, ended = null, mark = null;

            lock (_gate)
            {
                if (_have && now.PosInTick == _at.PosInTick && !ReferenceEquals(m, _opener)) return;
                _opener = m;

                long gone = 0;
                if (_have)
                {
                    long pos = now.PosInTick;
                    if (now.Bpm != _at.Bpm || now.Tpb != _at.Tpb)
                    {
                        // ReBuzz rescales the position in the tick when the tempo changes.
                        // Undo that; the marker then settles the last sample.
                        if (now.SamplesPerTick > 0) pos = (long)Math.Round(pos * (double)_at.SamplesPerTick / now.SamplesPerTick);
                        _wantAnchor = true;
                    }
                    gone = pos - _at.PosInTick;
                    if (gone <= 0) gone += _at.SamplesPerTick;
                }
                else _wasPlaying = now.Playing;
                now.Abs = _at.Abs + gone;
                _at = now;
                _have = true;

                // Moves that arrived since the last block are heard from this one on
                if (_take != null)
                    for (int i = 0; i < _pending.Count; i++) { var r = _pending[i]; r.At = now; _take.Rows.Add(r); }
                _pending.Clear();

                bool pressed = now.Playing && !_wasPlaying, stopped = !now.Playing && _wasPlaying;
                _wasPlaying = now.Playing;

                if (pressed && _take == null && !offline)
                {
                    _take = started = NewTake(withRecorder: false);
                    _lastPoint = default;
                }
                if (_take != null)
                {
                    if (_take.StartAbs < 0) { _take.StartAbs = now.Abs; _take.SampleRate = mi.SamplesPerSec; }
                    var l = _lastPoint;
                    if (now.Tick != l.Tick || now.PosInTick <= l.PosInTick || now.SamplesPerTick != l.SamplesPerTick ||
                        now.Bpm != l.Bpm || now.Tpb != l.Tpb || now.Playing != l.Playing)
                        _take.Points.Add(now);
                    _lastPoint = now;

                    if (pressed || stopped)
                        _take.Rows.Add(new CcRow { Kind = pressed ? CcKind.Play : CcKind.Stop, Qpc = Stopwatch.GetTimestamp(), At = now, Track = -1, Applied = int.MinValue });

                    if (stopped && !_take.WithRecorder) { ended = _take; _take = null; }
                    else if (_take.WithRecorder && (_wantAnchor || ++_sinceAnchor >= AnchorEvery))
                    {
                        _wantAnchor = false;
                        _sinceAnchor = 0;
                        mark = _take;
                    }
                }
            }

            if (mark != null)    { long abs = now.Abs; Post(() => OnMarker(mark, abs)); }
            if (started != null) Post(() => { var c = Snapshot(); lock (_gate) started.Controls = c; });
            if (ended != null)   Post(() => Save(ended));
        }

        /// <summary>A step of a glide that a controller started: heard in this very block.</summary>
        public static void Glide(string peer, int track, float value, TrackAssignment a)
        {
            if (!_armed) return;
            int v = a.Applied;
            if (v == a.LoggedApplied) return;
            a.LoggedApplied = v;
            lock (_gate)
                _take?.Rows.Add(new CcRow { Kind = CcKind.Glide, Qpc = Stopwatch.GetTimestamp(), At = _at, Peer = peer, Track = track, Value = value, Assignment = a, Applied = v });
        }

        // =====================================================================
        // MIDI thread
        // =====================================================================

        public static void Move(long qpc, int ctrl, int channel, int value, string peer, int track, float asked, TrackAssignment a)
        {
            if (!_armed) return;
            if (a != null) a.LoggedApplied = a.Applied;
            lock (_gate)
                if (_take != null)
                    _pending.Add(new CcRow
                    {
                        Kind = CcKind.Cc, Qpc = qpc, HasCc = true, Status = (byte)(0xB0 | (channel & 15)), D1 = (byte)(ctrl & 127), D2 = (byte)(value & 127),
                        Peer = peer, Track = track, Value = asked, Assignment = a, Applied = a?.Applied ?? int.MinValue
                    });
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        static CcTake NewTake(bool withRecorder)
        {
            string song = "";
            int build = 0;
            try { song = _buzz.Song?.SongName ?? ""; build = _buzz.BuildNumber; } catch { }
            return new CcTake { WithRecorder = withRecorder, Song = song, ReBuzzBuild = build };
        }

        /// <summary>Every assigned control in the song as it is now. GUI thread.</summary>
        static List<ControlInfo> Snapshot()
        {
            var list = new List<ControlInfo>();
            foreach (var m in Machines())
                try { m.DescribeControls(list); } catch (Exception ex) { Report("starting values: " + ex.Message); }
            return list;
        }

        static void Post(Action a) => Application.Current?.Dispatcher?.BeginInvoke(DispatcherPriority.Normal, a);

        static void Report(string s)
        {
            // Queued: the GUI thread may be waiting for the thread that reports
            var buzz = _buzz;
            Post(() => { try { buzz?.DCWriteLine("Pedal Peer Control: " + s); } catch { } });
        }

        // =====================================================================
        // Saving
        // =====================================================================

        static void Save(CcTake t, bool wait = false)
        {
            var job = Task.Run(() =>
            {
                lock (_saveGate)
                {
                    t.Saved = true;
                    if (t.StartAbs < 0) { Report("nothing recorded: no audio was running"); return; }
                    if (TryWrite(t, true)) return;
                    if (t.BasePath != null) { t.BasePath = null; TryWrite(t, true); }     // that folder failed: use our own
                }
            });
            if (wait) job.Wait(10000);
        }

        /// <summary>Every 10 s, so that a crash doesn't lose the performance.</summary>
        static void Autosave()
        {
            try
            {
                CcTake live, copy;
                lock (_gate)
                {
                    live = _take;
                    if (live == null || live.StartAbs < 0 || (live.WithRecorder && live.Anchors.Count == 0)) return;
                    copy = live.Copy();
                }
                lock (_saveGate)
                {
                    if (live.Saved || !TryWrite(copy, false)) return;
                    live.BasePath = copy.BasePath;
                }
            }
            catch { }
        }

        static bool TryWrite(CcTake t, bool complete)
        {
            try
            {
                if (t.BasePath == null)
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "ReBuzz Recordings");
                    string name = Path.GetFileNameWithoutExtension(t.Song.Replace('\\', Path.DirectorySeparatorChar));
                    if (string.IsNullOrWhiteSpace(name)) name = "Untitled";
                    t.BasePath = Path.Combine(dir, name + " " + t.StartTime.ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture));
                }
                Directory.CreateDirectory(Path.GetDirectoryName(t.BasePath));
                int moves = CcFiles.Write(t, complete);
                if (complete)
                {
                    LastFile = t.BasePath + ".cc.csv";
                    Report($"{moves} controller moves saved to {LastFile}");
                }
                return true;
            }
            catch (Exception ex) { Report("can't save controller moves: " + ex.Message); return false; }
        }
    }
}
