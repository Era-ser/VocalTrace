using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VocalTrace
{
    // Neural singing-pitch front-end producing 100 Hz MIDI + voicing confidence tracks.
    // Priority: RMVPE (int8 static DeepU-Net+BiGRU, + optional SwiftF0 135 KB ensemble)
    //           -> SwiftF0 -> CREPE-Tiny fallback. Never modifies playback audio.
    internal sealed class NeuralPitch
    {
        const int Rate = 16000, Window = 1024, Hop = 160, Bins = 360, Batch = 64;
        internal static readonly string RmvpeModel = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "rmvpe_int8_static.onnx");
        internal static readonly string SwiftModel = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "swift-f0.onnx");
        internal static readonly string CrepeModel = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", "crepe-tiny.onnx");

        internal static string Model
        {
            get
            {
                if (File.Exists(RmvpeModel)) return RmvpeModel;
                if (File.Exists(SwiftModel)) return SwiftModel;
                return CrepeModel;
            }
        }

        internal static string EngineName
        {
            get
            {
                if (File.Exists(RmvpeModel))
                    return File.Exists(SwiftModel) ? "RMVPE + SwiftF0" : "RMVPE";
                if (File.Exists(SwiftModel)) return "SwiftF0";
                return "CREPE";
            }
        }

        internal readonly float[] Midi, Confidence;
        internal readonly float[] Midi2, Confidence2;
        internal readonly bool IsSequenceModel;

        NeuralPitch(int count, bool isSequence)
        {
            Midi = new float[count];
            Confidence = new float[count];
            Midi2 = new float[count];
            Confidence2 = new float[count];
            IsSequenceModel = isSequence;
        }

        internal static NeuralPitch TryRead(string file, string model, int count, CancellationToken cancel, Action<double> report)
        {
            return TryRead(file, model, count, cancel, report, null);
        }

        internal static NeuralPitch TryRead(string file, string model, int count, CancellationToken cancel, Action<double> report, string accPath)
        {
            cancel.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(model) || !File.Exists(model)) return null;
            string name = Path.GetFileName(model).ToLowerInvariant();
            try
            {
                if (name.IndexOf("rmvpe", StringComparison.Ordinal) >= 0)
                {
                    var track = new NeuralPitch(count, true);
                    track.AnalyzeRmvpe(file, model, accPath, cancel, report);
                    return track;
                }
                if (name.IndexOf("swift", StringComparison.Ordinal) >= 0)
                {
                    var track = new NeuralPitch(count, true);
                    track.AnalyzeSwiftOnly(file, model, accPath, cancel, report);
                    return track;
                }
                using (var session = new CrepeSession(model))
                using (var reader = new WaveFileReader(file))
                {
                    ISampleProvider samples = reader.ToSampleProvider();
                    if (samples.WaveFormat.Channels == 2)
                        samples = new StereoToMonoSampleProvider(samples) { LeftVolume = .5f, RightVolume = .5f };
                    if (samples.WaveFormat.SampleRate != Rate) samples = new WdlResamplingSampleProvider(samples, Rate);
                    var track = new NeuralPitch(count, false);
                    track.AnalyzeCrepe(samples, session, cancel, report);
                    return track;
                }
            }
            catch (Exception e)
            {
                // A missing/incompatible optional runtime or model leaves the
                // original YIN candidates intact. Do not swallow cancellation.
                if (!(e is Win32Exception || e is InvalidOperationException || e is InvalidDataException ||
                      e is IOException || e is NotSupportedException || e is EntryPointNotFoundException ||
                      e is UnauthorizedAccessException)) throw;
                System.Diagnostics.Trace.WriteLine(e.Message);
                return null;
            }
        }

        static float[] ReadPreprocessed16k(string file, string accPath, CancellationToken cancel)
        {
            float[] audio = ReadMono16k(file, cancel);
            ApplyHpf(audio, 55.0);
            if (!string.IsNullOrEmpty(accPath) && File.Exists(accPath))
            {
                float[] acc = ReadMono16k(accPath, cancel);
                ApplyHpf(acc, 55.0);
                SubtractBleed(audio, acc);
            }
            return audio;
        }

        static float[] ReadMono16k(string path, CancellationToken cancel)
        {
            using (var reader = new WaveFileReader(path))
            {
                ISampleProvider sp = reader.ToSampleProvider();
                if (sp.WaveFormat.Channels == 2)
                    sp = new StereoToMonoSampleProvider(sp) { LeftVolume = .5f, RightVolume = .5f };
                if (sp.WaveFormat.SampleRate != Rate)
                    sp = new WdlResamplingSampleProvider(sp, Rate);
                int est = Math.Max(1024, (int)(reader.TotalTime.TotalSeconds * Rate) + 1024);
                var list = new List<float>(est);
                var buf = new float[16384];
                int n;
                while ((n = sp.Read(buf, 0, buf.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    for (int i = 0; i < n; i++) list.Add(buf[i]);
                }
                return list.ToArray();
            }
        }

        static void ApplyHpf(float[] x, double fc)
        {
            var hp = PitchTracker.Biquad.HighPass(Rate, fc);
            for (int i = 0; i < x.Length; i++) x[i] = hp.Process(x[i]);
        }

        static void SubtractBleed(float[] v, float[] a)
        {
            int len = Math.Min(v.Length, a.Length);
            if (len < 160) return;
            const int win = 640, hop = 160;
            var res = new float[len];
            var wsum = new float[len];
            for (int s = 0; s < len; s += hop)
            {
                int e = Math.Min(len, s + win);
                int wlen = e - s;
                if (wlen < 8) break;
                double dot = 0, eng = 0;
                for (int i = s; i < e; i++) { dot += v[i] * a[i]; eng += a[i] * a[i]; }
                float g = (dot > 0 && eng > 1e-8) ? (float)Math.Min(0.25, dot / eng) : 0f;
                for (int i = s; i < e; i++)
                {
                    float w = 0.5f * (1f - (float)Math.Cos(2.0 * Math.PI * (i - s) / wlen));
                    res[i] += (v[i] - g * a[i]) * w;
                    wsum[i] += w;
                }
            }
            for (int i = 0; i < len; i++)
                if (wsum[i] > 1e-5f) v[i] = res[i] / wsum[i];
        }

        void AnalyzeRmvpe(string file, string model, string accPath, CancellationToken cancel, Action<double> report)
        {
            using (var session = new RmvpeSession(model))
            {
                float[] audio = ReadPreprocessed16k(file, accPath, cancel);
                int count = Midi.Length;
                session.RunAudio(audio, count, cancel,
                    f => { if (report != null) report(0.92 * f); },
                    Midi, Confidence, Midi2, Confidence2);

                if (File.Exists(SwiftModel))
                {
                    cancel.ThrowIfCancellationRequested();
                    try
                    {
                        using (var swift = new SwiftF0Session(SwiftModel))
                        {
                            double[] pHz; float[] pConf;
                            swift.Run(audio, SwiftF0Session.DefaultFmin, SwiftF0Session.DefaultFmax, out pHz, out pConf);
                            var sMidi = new float[count];
                            var sConf = new float[count];
                            ResampleSwiftTo10ms(pHz, pConf, audio, count, sMidi, sConf);
                            for (int i = 0; i < count; i++)
                            {
                                float rc = Confidence[i], sc = sConf[i];
                                if (rc < 0.02f && sc >= 0.70f && sMidi[i] > 0f)
                                {
                                    Midi[i] = sMidi[i];
                                    Confidence[i] = 0.65f * sc;
                                }
                                else
                                {
                                    Confidence[i] = 0.70f * rc + 0.30f * sc;
                                    if (sc >= 0.65f && sMidi[i] > 0f && Midi[i] > 0f &&
                                        Math.Abs(sMidi[i] - Midi[i]) >= 3.0f && Confidence2[i] < 0.25f)
                                    {
                                        Midi2[i] = sMidi[i];
                                        Confidence2[i] = sc;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        if (!(e is Win32Exception || e is InvalidOperationException || e is InvalidDataException ||
                              e is IOException || e is NotSupportedException || e is EntryPointNotFoundException ||
                              e is UnauthorizedAccessException)) throw;
                        System.Diagnostics.Trace.WriteLine("SwiftF0 ensemble skipped: " + e.Message);
                    }
                }
                if (report != null) report(1.0);
                cancel.ThrowIfCancellationRequested();
            }
        }

        void AnalyzeSwiftOnly(string file, string model, string accPath, CancellationToken cancel, Action<double> report)
        {
            using (var swift = new SwiftF0Session(model))
            {
                float[] audio = ReadPreprocessed16k(file, accPath, cancel);
                double[] pHz; float[] pConf;
                swift.Run(audio, SwiftF0Session.DefaultFmin, SwiftF0Session.DefaultFmax, out pHz, out pConf);
                ResampleSwiftTo10ms(pHz, pConf, audio, Midi.Length, Midi, Confidence);
                if (report != null) report(1.0);
                cancel.ThrowIfCancellationRequested();
            }
        }

        static void ResampleSwiftTo10ms(double[] pitchHz, float[] conf, float[] audio16k, int count, float[] outM, float[] outC)
        {
            int n = conf.Length;
            if (n == 0 || pitchHz.Length == 0) return;
            // Silence peak guard prevents random voicing on digital silence floor
            for (int i = 0; i < n; i++)
            {
                float pk = 0f;
                int s0 = i * SwiftF0Session.Hop;
                int s1 = Math.Min(audio16k.Length, s0 + SwiftF0Session.Hop);
                for (int s = s0; s < s1; s++)
                {
                    float av = Math.Abs(audio16k[s]);
                    if (av > pk) pk = av;
                }
                if (pk < 5e-4f) conf[i] = 0f;
            }
            for (int f = 0; f < count; f++)
            {
                double t = f * PitchMap.Step;
                double pos = t / SwiftF0Session.FramePeriod;
                int i0 = (int)Math.Floor(pos);
                if (i0 < 0) i0 = 0;
                if (i0 >= n) i0 = n - 1;
                int i1 = Math.Min(n - 1, i0 + 1);
                double alpha = Math.Max(0.0, Math.Min(1.0, pos - i0));
                outC[f] = (float)(conf[i0] + (conf[i1] - conf[i0]) * alpha);
                double h0 = pitchHz[i0], h1 = pitchHz[i1];
                if (h0 > 20 && h1 > 20 && Math.Abs(Math.Log(h1 / h0, 2)) < 0.15)
                {
                    double m0 = 69.0 + 12.0 * Math.Log(h0 / 440.0, 2);
                    double m1 = 69.0 + 12.0 * Math.Log(h1 / 440.0, 2);
                    outM[f] = (float)(m0 + (m1 - m0) * alpha);
                }
                else
                {
                    double hz = alpha < 0.5 ? h0 : h1;
                    outM[f] = hz > 20 ? (float)(69.0 + 12.0 * Math.Log(hz / 440.0, 2)) : 0f;
                }
            }
        }

        void AnalyzeCrepe(ISampleProvider audio, CrepeSession session, CancellationToken cancel, Action<double> report)
        {
            var signal = new float[Window + (Batch - 1) * Hop];
            var frames = new float[Batch * Window];
            var indices = new int[Batch];
            int kept = Window / 2; // centre the first frame at t=0
            for (int start = 0; start < Midi.Length; start += Batch)
            {
                cancel.ThrowIfCancellationRequested();
                int size = Math.Min(Batch, Midi.Length - start);
                int end = Window + (size - 1) * Hop;
                while (kept < end)
                {
                    int n = audio.Read(signal, kept, end - kept);
                    if (n == 0) { Array.Clear(signal, kept, end - kept); break; }
                    kept += n;
                }
                int active = 0;
                for (int i = 0; i < size; i++)
                {
                    int offset = i * Hop;
                    double sum = 0, energy = 0;
                    for (int j = 0; j < Window; j++)
                    {
                        double v = signal[offset + j];
                        sum += v;
                        energy += v * v;
                    }
                    double mean = sum / Window, variance = energy / Window - mean * mean;
                    if (variance < 1e-8) continue;
                    double scale = 1 / Math.Sqrt(variance);
                    for (int j = 0; j < Window; j++)
                        frames[active * Window + j] = (float)((signal[offset + j] - mean) * scale);
                    indices[active++] = start + i;
                }
                if (active > 0)
                {
                    var output = session.Run(frames, active);
                    for (int i = 0; i < active; i++) DecodeCrepe(output, i * Bins, indices[i]);
                }
                kept = Window - Hop;
                Array.Copy(signal, size * Hop, signal, 0, kept);
                if (report != null) report((double)(start + size) / Midi.Length);
            }
        }

        void DecodeCrepe(float[] values, int offset, int frame)
        {
            int peak = 0;
            for (int k = 0; k < Bins; k++)
            {
                float v = values[offset + k];
                if (!(v >= 0 && v <= 1)) throw new InvalidDataException("CREPE 返回了无效的置信度。");
                if (v > values[offset + peak]) peak = k;
            }
            if (values[offset + peak] < .2f) return;
            double sum = 0, weighted = 0;
            for (int k = Math.Max(0, peak - 4); k <= Math.Min(Bins - 1, peak + 4); k++)
            {
                sum += values[offset + k];
                weighted += k * values[offset + k];
            }
            // CREPE's first bin is 1997.3794 cents above 10 Hz, with 20-cent spacing.
            float midi = (float)(23.46061466 + .2 * weighted / sum);
            if (midi < 35.07 || midi > 87.49) return;
            Midi[frame] = midi;
            Confidence[frame] = values[offset + peak];
        }

        static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }

        // Fuse neural pitch estimates into Viterbi candidate set before decoding.
        internal int Fuse(int frame, float[] pitches, float[] costs, int offset, int count, int capacity)
        {
            if (IsSequenceModel)
            {
                float m1 = Midi[frame], c1 = Confidence[frame];
                if (c1 >= 0.15f && m1 > 0f)
                {
                    float nCost = Math.Max(0.01f, 0.46f * (1f - c1));
                    int match = -1, worst = offset;
                    float distance = 0.85f;
                    for (int k = offset; k < offset + count; k++)
                    {
                        if (costs[k] > costs[worst]) worst = k;
                        float delta = Math.Abs(pitches[k] - m1);
                        if (delta < distance) { match = k; distance = delta; }
                    }
                    if (match >= 0)
                    {
                        float uncertainty = Clamp01((costs[match] - 0.06f) / 0.24f);
                        pitches[match] += (m1 - pitches[match]) * (0.35f + 0.55f * uncertainty) * Math.Min(1f, c1 * 1.15f);
                        costs[match] = Math.Min(costs[match], nCost) * (1f - 0.35f * c1);
                    }
                    else if (c1 >= 0.22f)
                    {
                        if (count < capacity)
                        {
                            pitches[offset + count] = m1;
                            costs[offset + count] = nCost;
                            count++;
                        }
                        else if (nCost < costs[worst])
                        {
                            pitches[worst] = m1;
                            costs[worst] = nCost;
                        }
                    }
                }

                float m2 = Midi2[frame], c2 = Confidence2[frame];
                if (c2 >= 0.20f && m2 > 0f)
                {
                    float nCost2 = Math.Max(0.04f, 0.52f * (1f - c2));
                    int match2 = -1, worst2 = offset;
                    float distance2 = 0.85f;
                    for (int k = offset; k < offset + count; k++)
                    {
                        if (costs[k] > costs[worst2]) worst2 = k;
                        float delta = Math.Abs(pitches[k] - m2);
                        if (delta < distance2) { match2 = k; distance2 = delta; }
                    }
                    if (match2 >= 0)
                    {
                        if (nCost2 < costs[match2]) costs[match2] = nCost2;
                    }
                    else if (count < capacity)
                    {
                        pitches[offset + count] = m2;
                        costs[offset + count] = nCost2;
                        count++;
                    }
                    else if (nCost2 < costs[worst2])
                    {
                        pitches[worst2] = m2;
                        costs[worst2] = nCost2;
                    }
                }
                return count;
            }

            // Legacy CREPE-Tiny fusion preserved as fallback when RMVPE/SwiftF0 are absent.
            float c = Confidence[frame], pitch = Midi[frame];
            if (c < .32f) return count;
            int agree = 0;
            for (int k = Math.Max(0, frame - 2); k <= Math.Min(Midi.Length - 1, frame + 2); k++)
                if (Confidence[k] >= .32f && Math.Abs(Midi[k] - pitch) < .85f) agree++;
            if (agree < 3) return count;

            int lMatch = -1, lWorst = offset;
            float best = 1, lDistance = .8f;
            for (int k = offset; k < offset + count; k++)
            {
                best = Math.Min(best, costs[k]);
                if (costs[k] > costs[lWorst]) lWorst = k;
                float delta = Math.Abs(pitches[k] - pitch);
                if (delta < lDistance) { lMatch = k; lDistance = delta; }
            }
            if (lMatch >= 0)
            {
                float uncertainty = Math.Min(1, Math.Max(0, (costs[lMatch] - .065f) / .27f));
                pitches[lMatch] += (pitch - pitches[lMatch]) * (.85f * c * uncertainty);
                if (best > .14f || costs[lMatch] == best)
                    costs[lMatch] *= 1 - .65f * c;
            }
            else if (c >= .55f && (best > .35f || (c > .85f && best > .22f)))
            {
                int k = count < capacity ? offset + count++ : lWorst;
                pitches[k] = pitch;
                costs[k] = .12f + .38f * (1 - c);
            }
            return count;
        }
    }
}
