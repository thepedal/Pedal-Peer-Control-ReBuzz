// CcFiles.cs – writes a recording of controller moves (v1.6.0):
//   .cc.csv   one row per move and target, starting values first
//   .cc.mid   the CC messages, with the song's tempo
//   .cc.json  what each controller does, and the song position over time
// Numbers always have a decimal point, whatever the Windows region.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Pedal.PeerControl
{
    static class CcFiles
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const int Ppq = 960;
        const string Header = "time_s,clock_s,sample,song_tick,bpm,tpb,event,channel,cc,cc_value,peer,track,value_pct,target,target_value,target_text";

        /// <summary>Returns the number of controller messages.</summary>
        public static int Write(CcTake t, bool complete)
        {
            var info = new Dictionary<TrackAssignment, ControlInfo>();
            foreach (var c in t.Controls) info[c.Assignment] = c;

            // What came after the recorder had stopped is not in the WAV
            var rows = t.Rows.Where(r => t.WavFrames < 0 || t.ToWav(r.At.Abs) <= t.WavFrames).ToList();
            var messages = Messages(rows);

            string csv = t.BasePath + ".cc.csv", tmp = csv + ".tmp";
            using (var w = new StreamWriter(tmp, false, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                w.WriteLine(Header);
                foreach (var c in t.Controls)
                {
                    bool cc = c.Channel > 0 && c.Controller >= 0;
                    w.WriteLine(string.Join(",", "0.000000", "0.000000", "0", "", "", "", "start",
                        !cc ? "" : c.Channel == 17 ? "any" : c.Channel.ToString(Inv), cc ? c.Controller.ToString(Inv) : "",
                        cc && !c.IncDec ? CcOf(c.PeerValue).ToString(Inv) : "",
                        Q(c.Peer), (c.PeerTrack + 1).ToString(Inv), Pct(c.PeerValue), Q(c.Target), c.ValueAtStart.ToString(Inv), Q(c.TextAtStart)));
                }
                foreach (var r in rows) w.WriteLine(Row(t, r, info));
            }
            File.Move(tmp, csv, true);
            if (complete)
            {
                WriteMidi(t.BasePath + ".cc.mid", t, messages);
                WriteJson(t.BasePath + ".cc.json", t, rows, messages.Count);
            }
            return messages.Count;
        }

        static int CcOf(float v) => Math.Max(0, Math.Min(127, (int)(v * 127f + 0.5f)));
        static string Pct(float v) => (v * 100.0).ToString("0.00", Inv);
        static string Q(string s) => string.IsNullOrEmpty(s) ? "" : s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";

        static string Row(CcTake t, in CcRow r, Dictionary<TrackAssignment, ControlInfo> info)
        {
            long s = t.ToWav(r.At.Abs);
            string target = "";
            if (r.Assignment != null)
                target = info.TryGetValue(r.Assignment, out var c) ? c.Target : r.Assignment.HasTarget ? r.Assignment.MachineName + " / #" + r.Assignment.ParamIndex.ToString(Inv) : "";
            return string.Join(",",
                (s / (double)Math.Max(1, t.SampleRate)).ToString("0.000000", Inv),
                Math.Max(0, (r.Qpc - t.StartQpc) / (double)Stopwatch.Frequency).ToString("0.000000", Inv),
                s.ToString(Inv),
                r.At.Playing && r.At.SamplesPerTick > 0 ? (r.At.Tick + r.At.PosInTick / (double)r.At.SamplesPerTick).ToString("0.000", Inv) : "",
                r.At.Bpm.ToString(Inv), r.At.Tpb.ToString(Inv), r.Kind.ToString().ToLowerInvariant(),
                r.HasCc ? ((r.Status & 15) + 1).ToString(Inv) : "", r.HasCc ? r.D1.ToString(Inv) : "", r.HasCc ? r.D2.ToString(Inv) : "",
                Q(r.Peer), r.Track < 0 ? "" : (r.Track + 1).ToString(Inv), r.Track < 0 ? "" : Pct(r.Value),
                Q(target), r.Applied == int.MinValue ? "" : r.Applied.ToString(Inv), "");
        }

        /// <summary>The MIDI messages behind the rows, each once. One message gives a row per
        /// target, and every Peer Control that uses it is sent its own copy.</summary>
        static List<CcRow> Messages(List<CcRow> rows)
        {
            var list = new List<(CcRow row, HashSet<string> peers)>();
            foreach (var r in rows.Where(r => r.Kind == CcKind.Cc).OrderBy(r => r.Qpc))
            {
                bool known = false;
                for (int i = list.Count - 1; i >= 0 && !known; i--)
                {
                    var (m, peers) = list[i];
                    if (r.Qpc - m.Qpc > Stopwatch.Frequency / 50) break;                 // 20 ms
                    if (m.Status != r.Status || m.D1 != r.D1 || m.D2 != r.D2) continue;
                    known = m.Qpc == r.Qpc || peers.Add(r.Peer);
                }
                if (!known) list.Add((r, new HashSet<string> { r.Peer }));
            }
            return list.Select(x => x.row).ToList();
        }

        // ── MIDI file ───────────────────────────────────────────────────────
        // Tempo events follow the engine's real tick lengths, so the file lines
        // up with the WAV when both are placed at the same start point.

        static void WriteMidi(string path, CcTake t, List<CcRow> messages)
        {
            var pts = t.Points.Select(p => (at: t.ToWav(p.Abs), len: Math.Max(1.0, (double)p.SamplesPerTick * Math.Max(1, p.Tpb)))).ToList();
            var beats = new double[pts.Count];
            var tempo = new List<(long, byte[])>();
            int lastUs = -1;
            for (int i = 0; i < pts.Count; i++)
            {
                beats[i] = i == 0 ? pts[0].at / pts[0].len : beats[i - 1] + (pts[i].at - pts[i - 1].at) / pts[i - 1].len;
                int us = (int)Math.Clamp(Math.Round(pts[i].len * 1e6 / Math.Max(1, t.SampleRate)), 1, 0xFFFFFF);
                if (us == lastUs) continue;
                lastUs = us;
                tempo.Add((i == 0 ? 0 : (long)Math.Round(beats[i] * Ppq), new byte[] { 0xFF, 0x51, 3, (byte)(us >> 16), (byte)(us >> 8), (byte)us }));
            }
            long Tick(long wav)
            {
                if (pts.Count == 0) return 0;
                int lo = 0, hi = pts.Count - 1;
                while (lo < hi) { int m = (lo + hi + 1) >> 1; if (pts[m].at <= wav) lo = m; else hi = m - 1; }
                return Math.Max(0, (long)Math.Round((beats[lo] + (wav - pts[lo].at) / pts[lo].len) * Ppq));
            }

            var ev = new List<(long, byte[])>();
            var set = new HashSet<(int, int)>();
            foreach (var c in t.Controls)            // starting positions first
            {
                if (c.Channel <= 0 || c.Controller < 0 || c.IncDec) continue;
                int ch = c.Channel == 17 ? 0 : c.Channel - 1;
                if (set.Add((ch, c.Controller))) ev.Add((0, new[] { (byte)(0xB0 | ch), (byte)c.Controller, (byte)CcOf(c.PeerValue) }));
            }
            foreach (var m in messages) ev.Add((Tick(t.ToWav(m.At.Abs)), new[] { m.Status, m.D1, m.D2 }));

            using var fs = File.Create(path);
            fs.Write(new byte[] { (byte)'M', (byte)'T', (byte)'h', (byte)'d', 0, 0, 0, 6, 0, 1, 0, 2, Ppq >> 8, Ppq & 255 });
            WriteTrack(fs, tempo, "Tempo");
            WriteTrack(fs, ev, "Controllers");
        }

        static void WriteTrack(Stream s, List<(long at, byte[] msg)> events, string name)
        {
            var m = new MemoryStream();
            m.Write(new byte[] { 0, 0xFF, 3, (byte)name.Length });
            m.Write(Encoding.ASCII.GetBytes(name));
            long at = 0;
            foreach (var e in events)
            {
                long now = Math.Max(at, e.at), v = Math.Min(now - at, 0x0FFFFFFF);
                at = now;
                for (int shift = 21; shift > 0; shift -= 7)
                    if (v >> shift != 0) m.WriteByte((byte)(((v >> shift) & 127) | 128));
                m.WriteByte((byte)(v & 127));
                m.Write(e.msg);
            }
            m.Write(new byte[] { 0, 0xFF, 0x2F, 0 });
            int n = (int)m.Length;
            s.Write(new byte[] { (byte)'M', (byte)'T', (byte)'r', (byte)'k', (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n });
            m.WriteTo(s);
        }

        // ── JSON ────────────────────────────────────────────────────────────

        static void WriteJson(string path, CcTake t, List<CcRow> rows, int messages)
        {
            using var fs = File.Create(path);
            using var j = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            j.WriteStartObject();
            j.WriteString("made_by", "Pedal Peer Control " + PeerCtrlMachine.Version);
            j.WriteNumber("format", 1);
            j.WriteString("song", t.Song);
            j.WriteNumber("rebuzz_build", t.ReBuzzBuild);
            j.WriteString("started", t.StartTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", Inv));
            j.WriteString("time_zero", t.Anchors.Count > 0 ? "start of the wav" : t.WithRecorder ? "Record pressed (not lined up with the wav)" : "Play pressed");
            if (t.WithRecorder) { j.WriteString("wav", t.WavName); j.WriteNumber("wav_frames", t.WavFrames); }
            j.WriteNumber("sample_rate", t.SampleRate);
            j.WriteNumber("messages", messages);
            j.WriteStartArray("play_samples");
            foreach (var r in rows) if (r.Kind == CcKind.Play) j.WriteNumberValue(t.ToWav(r.At.Abs));
            j.WriteEndArray();

            j.WriteStartArray("controls");
            foreach (var c in t.Controls)
            {
                j.WriteStartObject();
                j.WriteString("peer", c.Peer);
                j.WriteNumber("track", c.PeerTrack + 1);
                if (c.TrackLabel.Length > 0) j.WriteString("label", c.TrackLabel);
                if (c.Channel > 0 && c.Controller >= 0)
                {
                    if (c.Channel == 17) j.WriteString("channel", "any"); else j.WriteNumber("channel", c.Channel);
                    j.WriteNumber("cc", c.Controller);
                    if (c.IncDec) j.WriteBoolean("inc_dec", true);
                }
                if (c.Slaved) j.WriteBoolean("slaved", true);
                if (c.Inertia > 0) j.WriteNumber("inertia_ticks", c.Inertia / 10.0);
                j.WriteString("target", c.Target);
                j.WriteString("machine", c.Machine);
                j.WriteString("parameter", c.Parameter);
                if (c.TargetTrack >= 0) j.WriteNumber("target_track", c.TargetTrack);
                j.WriteNumber("min", c.Min);
                j.WriteNumber("max", c.Max);
                if (c.Curve != null)
                {
                    j.WriteStartArray("curve");
                    foreach (var p in c.Curve) j.WriteRawValue(string.Format(Inv, "[{0},{1}]", p.X, p.Y));
                    j.WriteEndArray();
                }
                j.WriteNumber("value_at_start", c.ValueAtStart);
                j.WriteString("text_at_start", c.TextAtStart);
                j.WriteEndObject();
            }
            j.WriteEndArray();

            j.WriteString("timeline_columns", "sample, song_tick, pos_in_tick, samples_per_tick, bpm, tpb, playing");
            j.WriteStartArray("timeline");
            foreach (var p in t.Points)
            {
                long s = t.ToWav(p.Abs);
                if (t.WavFrames >= 0 && s > t.WavFrames) break;
                j.WriteRawValue(string.Format(Inv, "[{0},{1},{2},{3},{4},{5},{6}]", s, p.Tick, p.PosInTick, p.SamplesPerTick, p.Bpm, p.Tpb, p.Playing ? 1 : 0));
            }
            j.WriteEndArray();
            j.WriteEndObject();
        }
    }
}
