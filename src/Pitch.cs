using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VocalTrace
{
    internal sealed class MelodyNote
    {
        public readonly double Start, End;
        public readonly int Midi;
        public MelodyNote(double start,double end,int midi) { Start=start; End=end; Midi=midi; }
    }

    internal sealed class PitchMap
    {
        public const double Step = .010;
        public readonly double Duration;
        public bool Neural { get; internal set; }
        public readonly float[] Pitches; // Fractional MIDI, NaN for unvoiced frames.
        public readonly List<MelodyNote> Notes = new List<MelodyNote>();
        public readonly int Low, High;
        static readonly string[] Names={"C","C♯","D","D♯","E","F","F♯","G","G♯","A","A♯","B"};
        static readonly string[] JianpuDegrees={"1","♯1","2","♯2","3","4","♯4","5","♯5","6","♯6","7"};

        public static string Name(int midi)
        {
            int n=((midi%12)+12)%12;
            int oct=(int)Math.Floor(midi/12.0)-1;
            return Names[n]+oct;
        }
        public static string Jianpu(int midi,int keyRoot)
        {
            int rel=midi-(60+((keyRoot%12)+12)%12);
            int deg=((rel%12)+12)%12;
            int oct=(int)Math.Floor(rel/12.0);
            string baseName=JianpuDegrees[deg];
            if(oct>0) return baseName+new string('\'',oct);
            if(oct<0) return baseName+new string(',',-oct);
            return baseName;
        }
        public static double Hz(double midi) { return 440*Math.Pow(2,(midi-69)/12); }

        PitchMap(float[] pitches,double duration,List<MelodyNote> notes,int low,int high)
        {
            Pitches=pitches; Duration=duration; Low=low; High=high;
            if(notes!=null) Notes.AddRange(notes);
        }

        public void Save(string path)
        {
            using(var fs=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None))
            using(var bw=new BinaryWriter(fs))
            {
                bw.Write(0x4D505456); // "VTPM"
                bw.Write(2);
                bw.Write(Neural);
                bw.Write(Duration);
                bw.Write(Low);
                bw.Write(High);
                bw.Write(Pitches.Length);
                for(int i=0;i<Pitches.Length;i++) bw.Write(Pitches[i]);
                bw.Write(Notes.Count);
                for(int i=0;i<Notes.Count;i++) {
                    bw.Write(Notes[i].Start);
                    bw.Write(Notes[i].End);
                    bw.Write(Notes[i].Midi);
                }
            }
        }

        public static PitchMap Load(string path)
        {
            using(var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            using(var br=new BinaryReader(fs))
            {
                if(br.ReadInt32()!=0x4D505456) throw new InvalidDataException("Invalid pitch cache header.");
                int version=br.ReadInt32();
                if(version!=1 && version!=2) throw new InvalidDataException("Unsupported pitch cache version.");
                bool neural = version >= 2 && br.ReadBoolean();
                double duration=br.ReadDouble();
                int low=br.ReadInt32(), high=br.ReadInt32();
                int pCount=br.ReadInt32();
                if(pCount<=0 || pCount>10000000) throw new InvalidDataException("Invalid pitch frame count.");
                float[] pitches=new float[pCount];
                for(int i=0;i<pCount;i++) pitches[i]=br.ReadSingle();
                int nCount=br.ReadInt32();
                if(nCount<0 || nCount>1000000) throw new InvalidDataException("Invalid note count.");
                var notes=new List<MelodyNote>(nCount);
                for(int i=0;i<nCount;i++) notes.Add(new MelodyNote(br.ReadDouble(),br.ReadDouble(),br.ReadInt32()));
                return new PitchMap(pitches,duration,notes,low,high) { Neural = neural };
            }
        }

        public PitchMap(float[] pitches,double duration)
        {
            Pitches=pitches; Duration=duration;
            // Bridge very brief 1..3 frame dips inside a continuous vocal phrase
            for(int i=1;i<pitches.Length-1;i++)
            {
                if(!float.IsNaN(pitches[i])) continue;
                if(float.IsNaN(pitches[i-1])) continue;
                int gapEnd=i;
                while(gapEnd<pitches.Length && gapEnd-i<3 && float.IsNaN(pitches[gapEnd])) gapEnd++;
                if(gapEnd<pitches.Length && !float.IsNaN(pitches[gapEnd]) && Math.Abs(pitches[gapEnd]-pitches[i-1])<=2.0f)
                {
                    float a=pitches[i-1], b=pitches[gapEnd];
                    int span=gapEnd-(i-1);
                    for(int k=i;k<gapEnd;k++) pitches[k]=a+(b-a)*(k-(i-1))/(float)span;
                }
                i=gapEnd;
            }
            // Reject very short isolated islands far from neighbours (consonants / harmonic glitches)
            for(int s=0;s<pitches.Length;)
            {
                if(float.IsNaN(pitches[s])) { s++; continue; }
                int e=s+1;
                while(e<pitches.Length && !float.IsNaN(pitches[e]) && Math.Abs(pitches[e]-pitches[e-1])<=3.5) e++;
                bool reject=e-s<4;
                if(!reject && e-s<9)
                {
                    // A jump to a rapidly drifting harmonic at the edge of a phrase
                    // is common on consonants. Keep short stable notes and smooth slides.
                    bool atRelease = s>0 && Math.Abs(pitches[s]-pitches[s-1])>7 &&
                                     (e==pitches.Length || float.IsNaN(pitches[e]));
                    bool atAttack = e<pitches.Length && Math.Abs(pitches[e-1]-pitches[e])>7 &&
                                    (s==0 || float.IsNaN(pitches[s-1]));
                    if ((atRelease || atAttack) && Math.Abs(pitches[e-1]-pitches[s])>3) reject=true;
                    int before=s-1, after=e;
                    while(before>=0 && s-before<=10 && float.IsNaN(pitches[before])) before--;
                    while(after<pitches.Length && after-e<10 && float.IsNaN(pitches[after])) after++;
                    if(before>=0 && after<pitches.Length && s-before<=10 && after-e<10 &&
                        Math.Abs(pitches[before]-pitches[after])<3 &&
                        Math.Abs(pitches[s]-(pitches[before]+pitches[after])*.5)>7) reject=true;
                }
                if(reject) for(int j=s;j<e;j++) pitches[j]=float.NaN;
                s=e;
            }
            int first=0; double lo=128, hi=0;
            while (first<pitches.Length)
            {
                if(float.IsNaN(pitches[first])) { first++; continue; }
                int end=first+1;
                while(end<pitches.Length && !float.IsNaN(pitches[end])) end++;
                if(end-first>=5)
                {
                    Segment(first,end);
                    for(int i=first;i<end;i++) { lo=Math.Min(lo,pitches[i]); hi=Math.Max(hi,pitches[i]); }
                }
                else for(int i=first;i<end;i++) pitches[i]=float.NaN;
                first=end;
            }
            if(hi<lo) { lo=53; hi=69; }
            double middle=(lo+hi)/2;
            Low=Math.Max(0,(int)Math.Floor(Math.Min(lo-1,middle-7)));
            High=(int)Math.Ceiling(Math.Max(hi+1,middle+7));
        }

        void Segment(int first,int end)
        {
            int initial=Math.Min(5,end-first);
            var opening=new float[initial];
            Array.Copy(Pitches,first,opening,0,initial); Array.Sort(opening);
            int midi=(int)Math.Round(opening[initial/2]);
            int segment=first, pending=-1, from=first;
            for(int i=first;i<end;i++)
            {
                int nearest=(int)Math.Round(Pitches[i]);
                if(Math.Abs(Pitches[i]-midi)<.72 || nearest==midi) { pending=-1; continue; }
                if(nearest!=pending) { pending=nearest; from=i; }
                if(i-from+1<6) continue;
                AddNote(segment,from,midi);
                segment=from; midi=pending; pending=-1;
            }
            AddNote(segment,end,midi);
        }

        void AddNote(int start,int end,int midi)
        {
            if(end-start<5) return;
            double on=Math.Max(0,(start-.5)*Step), off=Math.Min(Duration,(end-.5)*Step);
            if(Notes.Count>0)
            {
                MelodyNote previous=Notes[Notes.Count-1];
                if(previous.Midi==midi && on-previous.End<=.030001)
                {
                    Notes[Notes.Count-1]=new MelodyNote(previous.Start,off,midi);
                    return;
                }
            }
            Notes.Add(new MelodyNote(on,off,midi));
        }

        public float At(double seconds)
        {
            int i=(int)Math.Round(seconds/Step);
            return seconds<0 || seconds>=Duration || i<0 || i>=Pitches.Length ? float.NaN : Pitches[i];
        }

        public int FirstVisibleNote(double seconds)
        {
            int lo=0,hi=Notes.Count;
            while(lo<hi) { int m=lo+(hi-lo)/2; if(Notes[m].End<seconds) lo=m+1; else hi=m; }
            return lo;
        }

        public MelodyNote FindNoteAt(double seconds, double tolerance = 0.12)
        {
            if (Notes.Count == 0) return null;
            int idx = FirstVisibleNote(Math.Max(0, seconds - tolerance));
            MelodyNote best = null;
            double bestDist = double.MaxValue;
            for (int i = idx; i < Notes.Count; i++)
            {
                MelodyNote n = Notes[i];
                if (n.Start > seconds + tolerance) break;
                if (seconds >= n.Start && seconds <= n.End) return n;
                double d = seconds < n.Start ? (n.Start - seconds) : (seconds - n.End);
                if (d < bestDist) { bestDist = d; best = n; }
            }
            return bestDist <= tolerance ? best : null;
        }

        public PitchMap WithShiftedRange(double start, double end, int semitones)
        {
            if (semitones == 0 || end <= start) return this;
            float[] copy = (float[])Pitches.Clone();
            int i0 = Math.Max(0, (int)Math.Floor(start / Step));
            int i1 = Math.Min(copy.Length - 1, (int)Math.Ceiling(end / Step));
            for (int i = i0; i <= i1; i++)
            {
                if (!float.IsNaN(copy[i]))
                {
                    float shifted = copy[i] + semitones;
                    if (shifted >= 24f && shifted <= 108f) copy[i] = shifted;
                }
            }
            return RebuildFromEdited(copy, Duration, Neural);
        }

        public PitchMap WithClearedRange(double start, double end)
        {
            if (end <= start) return this;
            float[] copy = (float[])Pitches.Clone();
            int i0 = Math.Max(0, (int)Math.Floor(start / Step));
            int i1 = Math.Min(copy.Length - 1, (int)Math.Ceiling(end / Step));
            for (int i = i0; i <= i1; i++) copy[i] = float.NaN;
            return RebuildFromEdited(copy, Duration, Neural);
        }

        static PitchMap RebuildFromEdited(float[] pitches, double duration, bool neural)
        {
            double lo = 128, hi = 0;
            for (int i = 0; i < pitches.Length; i++)
            {
                if (float.IsNaN(pitches[i])) continue;
                if (pitches[i] < lo) lo = pitches[i];
                if (pitches[i] > hi) hi = pitches[i];
            }
            if (hi < lo) { lo = 53; hi = 69; }
            double middle = (lo + hi) / 2;
            int low = Math.Max(0, (int)Math.Floor(Math.Min(lo - 1, middle - 7)));
            int high = (int)Math.Ceiling(Math.Max(hi + 1, middle + 7));
            var rebuilt = new PitchMap(pitches, duration, null, low, high) { Neural = neural };
            int first = 0;
            while (first < pitches.Length)
            {
                if (float.IsNaN(pitches[first])) { first++; continue; }
                int end = first + 1;
                while (end < pitches.Length && !float.IsNaN(pitches[end]) && Math.Abs(pitches[end] - pitches[end - 1]) <= 6.0f)
                    end++;
                if (end - first >= 5) rebuilt.Segment(first, end);
                first = end;
            }
            return rebuilt;
        }
    }

    internal static class PitchTracker
    {
        internal const int Rate=12000, Hop=120, Window=684, Compare=480, MinLag=9, MaxLag=202;
        const int MaxCandidates = 6;

        /// <summary>
        /// 2nd-order Butterworth biquad filter used to build an 85 Hz - 3000 Hz vocal band-pass
        /// that strips kick/bass sub-rumble and hi-hat/guitar-fizz noise prior to YIN pitch tracking.
        /// </summary>
        internal struct Biquad
        {
            readonly double b0, b1, b2, a1, a2;
            double z1, z2;

            Biquad(double b0, double b1, double b2, double a1, double a2)
            {
                this.b0 = b0; this.b1 = b1; this.b2 = b2; this.a1 = a1; this.a2 = a2;
                z1 = z2 = 0;
            }

            public static Biquad HighPass(double sampleRate, double cutoffHz)
            {
                double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
                double c = Math.Cos(w0), s = Math.Sin(w0);
                double alpha = s / Math.Sqrt(2.0);
                double a0 = 1.0 + alpha;
                return new Biquad((1.0 + c) / (2.0 * a0), -(1.0 + c) / a0, (1.0 + c) / (2.0 * a0), (-2.0 * c) / a0, (1.0 - alpha) / a0);
            }

            public static Biquad LowPass(double sampleRate, double cutoffHz)
            {
                double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
                double c = Math.Cos(w0), s = Math.Sin(w0);
                double alpha = s / Math.Sqrt(2.0);
                double a0 = 1.0 + alpha;
                return new Biquad((1.0 - c) / (2.0 * a0), (1.0 - c) / a0, (1.0 - c) / (2.0 * a0), (-2.0 * c) / a0, (1.0 - alpha) / a0);
            }

            public float Process(float x)
            {
                double y = b0 * x + z1;
                z1 = b1 * x - a1 * y + z2;
                z2 = b2 * x - a2 * y;
                return (float)y;
            }
        }

        sealed class StereoVocalSampler
        {
            readonly ISampleProvider source;
            readonly int channels;
            readonly float[] block = new float[4096];
            int offset, available;
            Biquad hpMid = Biquad.HighPass(Rate, 85.0);
            Biquad lpMid = Biquad.LowPass(Rate, 3000.0);
            Biquad hpSide = Biquad.HighPass(Rate, 120.0);
            Biquad lpSide = Biquad.LowPass(Rate, 3000.0);

            public readonly float[] Frame = new float[Window];     // Band-passed Mid (for YIN pitch tracking)
            public readonly float[] SideFrame = new float[Window]; // Band-passed Side (for stereo center check)
            public readonly bool IsStereo;

            public StereoVocalSampler(WaveFileReader reader)
            {
                ISampleProvider sp = reader.ToSampleProvider();
                channels = sp.WaveFormat.Channels;
                IsStereo = channels == 2;
                source = sp.WaveFormat.SampleRate == Rate ? sp : new WdlResamplingSampleProvider(sp, Rate);
                Fill(Window / 2, Window - Window / 2);
            }

            void Fill(int start, int count)
            {
                int stop = start + count;
                while (start < stop)
                {
                    if (offset >= available)
                    {
                        available = source.Read(block, 0, block.Length);
                        offset = 0;
                        if (available == 0)
                        {
                            Array.Clear(Frame, start, stop - start);
                            Array.Clear(SideFrame, start, stop - start);
                            return;
                        }
                    }
                    int framesAvail = (available - offset) / channels;
                    int take = Math.Min(framesAvail, stop - start);
                    if (take <= 0) { offset = available; continue; }

                    if (channels == 2)
                    {
                        for (int i = 0; i < take; i++)
                        {
                            float l = block[offset++];
                            float r = block[offset++];
                            float mid = 0.5f * (l + r);
                            float side = 0.5f * (l - r);
                            Frame[start + i] = lpMid.Process(hpMid.Process(mid));
                            SideFrame[start + i] = lpSide.Process(hpSide.Process(side));
                        }
                    }
                    else
                    {
                        for (int i = 0; i < take; i++)
                        {
                            float m = block[offset];
                            offset += channels;
                            Frame[start + i] = lpMid.Process(hpMid.Process(m));
                            SideFrame[start + i] = 0f;
                        }
                    }
                    start += take;
                }
            }

            public void Advance()
            {
                Array.Copy(Frame, Hop, Frame, 0, Window - Hop);
                Array.Copy(SideFrame, Hop, SideFrame, 0, Window - Hop);
                Fill(Window - Hop, Hop);
            }

            public void MeasureEnergy(out float midRms, out float sideRms, out float totalRms, out float zcr)
            {
                double sumM = 0, sqM = 0, sqS = 0;
                int count = Hop * 2, start = (Window - count) / 2;
                int crossings = 0;
                float prev = Frame[start];
                for (int i = start; i < start + count; i++)
                {
                    float m = Frame[i], s = SideFrame[i];
                    sumM += m; sqM += m * m; sqS += s * s;
                    if ((prev >= 0 && m < 0) || (prev < 0 && m >= 0)) crossings++;
                    prev = m;
                }
                double meanM = sumM / count;
                midRms = (float)Math.Sqrt(Math.Max(0, sqM / count - meanM * meanM));
                sideRms = (float)Math.Sqrt(Math.Max(0, sqS / count));
                totalRms = (float)Math.Sqrt(midRms * midRms + sideRms * sideRms);
                zcr = crossings / (float)count;
            }
        }

        public static PitchMap Read(string voicePath, string mixPath, CancellationToken cancel, Action<double> report)
        {
            return Read(voicePath, mixPath, null, cancel, report);
        }

        public static PitchMap Read(string voicePath, string mixPath, string accPath, CancellationToken cancel, Action<double> report, bool useNeural = true)
        {
            // The mix is a fallback reference only. Avoid decoding and filtering
            // it a second time when an aligned accompaniment is available.
            bool hasAccompaniment = File.Exists(accPath);
            string referencePath = hasAccompaniment ? accPath : mixPath;
            using (var voice = new WaveFileReader(voicePath))
            using (var backing = referencePath == null ? null : new WaveFileReader(referencePath))
            {
                double duration = voice.Length / (double)voice.WaveFormat.AverageBytesPerSecond;
                int count = checked((int)Math.Ceiling(duration / PitchMap.Step));
                if (count == 0) throw new InvalidDataException("音频为空。");

                var neural = useNeural ? NeuralPitch.TryRead(voicePath, NeuralPitch.Model, count, cancel,
                    f => { if (report != null) report(.68 * f); }, hasAccompaniment ? accPath : null) : null;
                bool seqNeural = neural != null && neural.IsSequenceModel;

                var vocal = new StereoVocalSampler(voice);
                var reference = backing == null ? null : new StereoVocalSampler(backing);
                var residual = hasAccompaniment ? new float[Window] : null;
                bool separated = reference != null;

                float[] vMidRms = new float[count];
                float[] vSideRms = new float[count];
                float[] vTotalRms = new float[count];
                float[] referenceRms = separated ? new float[count] : null;
                float[] zcrs = new float[count];
                float[] bestYinCost = seqNeural ? new float[count] : null;

                var candMidi = new float[count * MaxCandidates];
                var candCost = new float[count * MaxCandidates];
                var candCount = new byte[count];

                double[] difference = new double[MaxLag + 1];
                double[] normalized = new double[MaxLag + 1];

                for (int i = 0; i < count; i++)
                {
                    if ((i % 48) == 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (report != null) report(.68 + (double)i / count * .22);
                    }

                    float vm, vs, vt, zcr;
                    vocal.MeasureEnergy(out vm, out vs, out vt, out zcr);
                    vMidRms[i] = vm;
                    vSideRms[i] = vs;
                    vTotalRms[i] = vt;
                    zcrs[i] = zcr;

                    if (separated)
                    {
                        float mid, side, crossings;
                        reference.MeasureEnergy(out mid, out side, out referenceRms[i], out crossings);
                    }

                    float yinMin = 1f;
                    if (vt > 0.00025f)
                    {
                        var frame = hasAccompaniment ? ReduceBleed(vocal.Frame, reference.Frame, residual) : vocal.Frame;
                        int nCands = ExtractCandidates(frame, difference, normalized, candMidi, candCost, i * MaxCandidates);
                        if (seqNeural)
                        {
                            for (int k = 0; k < nCands; k++)
                                if (candCost[i * MaxCandidates + k] < yinMin) yinMin = candCost[i * MaxCandidates + k];
                        }
                        if (neural != null)
                            nCands = neural.Fuse(i, candMidi, candCost, i * MaxCandidates, nCands, MaxCandidates);
                        candCount[i] = (byte)nCands;
                    }
                    if (seqNeural) bestYinCost[i] = yinMin;

                    vocal.Advance();
                    if (separated) reference.Advance();
                }

                // Keep the stricter floor on separated stems. Dry recordings may
                // contain very quiet passages after a much louder chorus.
                float[] sorted = (float[])vMidRms.Clone();
                Array.Sort(sorted);
                float p90 = sorted[(int)((count - 1) * 0.90)];
                float absFloor = seqNeural
                    ? Math.Max(0.00018f, p90 * (separated ? 0.015f : 0.005f))
                    : Math.Max(0.0003f, p90 * (separated ? 0.032f : 0.007f));

                // Compute smooth per-frame vocal probability (suppresses electric guitar bleed in solo/instrumental passages
                // while keeping breathy/soft/raspy singing alive during actual vocal phrases!)
                float[] rawVocalProb = new float[count];
                for (int i = 0; i < count; i++)
                {
                    float vm = vMidRms[i], vs = vSideRms[i], vt = vTotalRms[i];
                    if (vm < absFloor || candCount[i] == 0)
                    {
                        rawVocalProb[i] = 0f;
                        continue;
                    }

                    // 1. Level score (smooth ramp from 1x floor to 4x floor)
                    float levelScore = Clamp01((vm - absFloor) / (absFloor * 3.0f + 1e-6f));

                    // 4. Reject pure unvoiced sibilant/cymbal bursts (very high zero-crossing rate at 12 kHz)
                    float zcrScore = zcrs[i] > 0.38f ? Clamp01((0.52f - zcrs[i]) / 0.14f) : 1f;

                    if (seqNeural)
                    {
                        float nc = neural.Confidence[i];
                        float neuralProb = Clamp01((nc - 0.14f) / 0.34f);
                        if (separated)
                        {
                            float ratio = vm / (referenceRms[i] + 1e-6f);
                            float sepScore = hasAccompaniment
                                ? Clamp01((ratio - 0.125f) / 0.14f)
                                : Clamp01((ratio - 0.09f) / 0.14f);
                            float centerScore = 1f;
                            if (vocal.IsStereo && vt > 1e-5f)
                            {
                                float centerRatio = vm / (vm + vs + 1e-6f);
                                centerScore = 0.55f + 0.45f * Clamp01((centerRatio - 0.30f) / 0.25f);
                            }
                            rawVocalProb[i] = levelScore * sepScore * centerScore * zcrScore * neuralProb;
                        }
                        else
                        {
                            if (nc < 0.08f && bestYinCost[i] > 0.18f)
                                rawVocalProb[i] = 0f;
                            else
                            {
                                float voiceCue = Math.Max(neuralProb, bestYinCost[i] < 0.16f ? 0.85f : 0f);
                                rawVocalProb[i] = levelScore * zcrScore * voiceCue;
                            }
                        }
                        continue;
                    }

                    // 2. Vocal-vs-Accompaniment ratio in the 85-3000 Hz vocal band
                    // Electric guitar solo bleed into voice.wav usually has voice/acc < 0.22,
                    // whereas real lead vocals even in dense rock choruses have voice/acc >= 0.30..2.0+
                    float legSepScore = 1f;
                    if (separated)
                    {
                        float ratio = vm / (referenceRms[i] + 1e-6f);
                        legSepScore = hasAccompaniment ? Clamp01((ratio - 0.16f) / 0.24f)
                                                       : Clamp01((ratio - 0.10f) / 0.18f);
                    }

                    // 3. Stereo Center Panning score: lead vocals sit in Mid; panned electric guitars have strong Side
                    float legCenterScore = 1f;
                    if (separated && vocal.IsStereo && vt > 1e-5f)
                    {
                        float centerRatio = vm / (vm + vs + 1e-6f);
                        legCenterScore = Clamp01((centerRatio - 0.44f) / 0.22f);
                    }

                    rawVocalProb[i] = levelScore * legSepScore * legCenterScore * zcrScore;
                }

                // Short 5-frame (50ms) moving average on vocalProb so brief consonant dips inside a phrase don't drop out
                float[] vocalProb = new float[count];
                for (int i = 0; i < count; i++)
                {
                    float sum = 0; int n = 0;
                    for (int d = -2; d <= 2; d++)
                    {
                        int k = i + d;
                        if (k >= 0 && k < count) { sum += rawVocalProb[k]; n++; }
                    }
                    vocalProb[i] = Math.Max(rawVocalProb[i] * 0.7f, sum / n);
                }

                if (report != null) report(0.93);

                // Sparse Viterbi HMM decoding across (up to 6 YIN pitch candidates + 1 Unvoiced state) per frame!
                // Eliminates brittle single-frame dropouts on breathy/raspy/vibrato singing AND prevents octave glitches.
                const int States = MaxCandidates + 1;
                const int UnvoicedState = MaxCandidates;
                double[] prevScore = new double[States];
                double[] currScore = new double[States];
                float[] prevMidi = new float[MaxCandidates];
                int prevCandCount = 0;
                byte[,] backPtr = new byte[count, States];

                for (int s = 0; s < States; s++) prevScore[s] = double.NegativeInfinity;
                prevScore[UnvoicedState] = 0.0;

                for (int i = 0; i < count; i++)
                {
                    int cBase = i * MaxCandidates;
                    int nCands = candCount[i];
                    float vp = vocalProb[i];
                    float bestCost = float.PositiveInfinity;
                    for (int st = 0; st < nCands; st++) bestCost = Math.Min(bestCost, candCost[cBase + st]);

                    // Score for staying/entering Unvoiced state
                    double unvoicedEmit = (1.0 - vp) * 1.15 - 0.18;
                    if (nCands == 0 || vp < 0.08f) unvoicedEmit = 1.60;

                    for (int st = 0; st < States; st++)
                    {
                        if (st < MaxCandidates && st >= nCands)
                        {
                            currScore[st] = double.NegativeInfinity;
                            backPtr[i, st] = (byte)UnvoicedState;
                            continue;
                        }

                        double emit;
                        float curM = float.NaN;
                        if (st == UnvoicedState)
                        {
                            emit = unvoicedEmit;
                        }
                        else
                        {
                            curM = candMidi[cBase + st];
                            // Absolute quality competes with silence. Relative quality
                            // lets a real octave jump overcome the continuity penalty.
                            float cost = candCost[cBase + st];
                            double periodicScore = 1.05 - cost * 1.85;
                            double relWeight = seqNeural ? 1.2 : 3.0;
                            emit = vp * 1.05 + periodicScore * 0.72 - 0.49 - relWeight * (cost - bestCost);
                            if (vp < 0.12f) emit -= 1.2; // Hard guard against electric guitar bleed in instrumental gaps
                        }

                        if (i == 0)
                        {
                            currScore[st] = emit;
                            backPtr[0, st] = (byte)UnvoicedState;
                        }
                        else
                        {
                            double bestPrev = double.NegativeInfinity;
                            int argBest = UnvoicedState;
                            for (int pst = 0; pst < States; pst++)
                            {
                                if (pst < MaxCandidates && pst >= prevCandCount) continue;
                                double ps = prevScore[pst];
                                if (double.IsNegativeInfinity(ps)) continue;

                                double trans;
                                if (st == UnvoicedState && pst == UnvoicedState)
                                    trans = 0.0;
                                else if (st == UnvoicedState || pst == UnvoicedState)
                                    trans = -0.34; // Hysteresis prevents choppy 1-frame voiced/unvoiced chatter
                                else
                                {
                                    float dm = Math.Abs(curM - prevMidi[pst]);
                                    if (dm <= 1.2f) trans = 0.04 - 0.05 * dm;         // Vibrato & smooth glide
                                    else if (dm <= 4.5f) trans = -0.06 - 0.09 * dm;   // Normal melodic leap
                                    else if (dm <= 8.5f) trans = -0.35 - 0.10 * dm;   // Large interval
                                    else trans = -1.35;                               // Heavy penalty on octave jumps
                                }

                                double cand = ps + trans;
                                if (cand > bestPrev) { bestPrev = cand; argBest = pst; }
                            }
                            currScore[st] = bestPrev + emit;
                            backPtr[i, st] = (byte)argBest;
                        }
                    }

                    var swap = prevScore; prevScore = currScore; currScore = swap;
                    prevCandCount = nCands;
                    for (int k = 0; k < nCands; k++) prevMidi[k] = candMidi[cBase + k];
                }

                // Backtrack optimal pitch trajectory
                float[] pitch = new float[count];
                int curState = UnvoicedState;
                double bestEnd = double.NegativeInfinity;
                for (int st = 0; st < States; st++)
                {
                    if (prevScore[st] > bestEnd) { bestEnd = prevScore[st]; curState = st; }
                }
                for (int i = count - 1; i >= 0; i--)
                {
                    pitch[i] = (curState < candCount[i]) ? candMidi[i * MaxCandidates + curState] : float.NaN;
                    curState = backPtr[i, curState];
                }

                // 3-point median polish removes single-frame micro-spikes while preserving vibrato
                var raw = (float[])pitch.Clone();
                for (int i = 1; i < count - 1; i++)
                {
                    float a = raw[i - 1], b = raw[i], c = raw[i + 1];
                    if (!float.IsNaN(a) && !float.IsNaN(b) && !float.IsNaN(c))
                        pitch[i] = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
                }

                if (report != null) report(1.0);
                return new PitchMap(pitch, duration) { Neural = neural != null };
            }
        }

        // Subtract the component shared with the time-aligned accompaniment before
        // pitch analysis. This is local to the analysis window, never the audio we play.
        static float[] ReduceBleed(float[] voice, float[] acc, float[] residual)
        {
            double dot = 0, energy = 0;
            for (int j = 0; j < Window; j++)
            {
                dot += voice[j] * acc[j];
                energy += acc[j] * acc[j];
            }
            if (dot <= 0 || energy < 1e-8) return voice;
            // Bound the least-squares gain in case the singer doubles a backing note.
            float gain = (float)Math.Min(.30, dot / energy);
            for (int j = 0; j < Window; j++) residual[j] = voice[j] - gain * acc[j];
            return residual;
        }

        static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }

        static void ComputeYinCmndf(float[] signal, double[] diff, double[] norm)
        {
            double sum = 0;
            for (int lag = 1; lag <= MaxLag; lag++)
            {
                double d = 0;
                int start = (Window - Compare - lag) / 2, end = start + Compare;
                for (int j = start; j < end; j += 2)
                {
                    double delta = signal[j] - signal[j + lag];
                    d += delta * delta;
                }
                diff[lag] = d;
                sum += d;
                norm[lag] = sum > 1e-14 ? d * lag / sum : 1.0;
            }
        }

        // Refine both the period and its error. At high pitches a half-sample error
        // can make a multiple of the period look much cleaner than the true one.
        static double RefinePeriod(float[] signal, double[] diff, double[] norm, int lag, out double dip)
        {
            double a = diff[lag - 1], b = diff[lag], c = diff[lag + 1];
            double curvature = a - 2 * b + c;
            double offset = curvature <= 0 ? 0 : Math.Max(-0.5, Math.Min(0.5, (a - c) / (2 * curvature)));
            dip = b > 0 ? Math.Max(0, norm[lag] * (1 + offset * (c - a) / (4 * b))) : 0;
            // Only re-evaluate strong, off-grid minima. A four-point Lagrange
            // interpolator avoids a bias towards integer delays for bright voices.
            if (dip < .12 && b > 0 && Math.Abs(offset) > .08)
            {
                int start = (Window - Compare - lag) / 2, end = start + Compare;
                int s = offset > 0 ? 1 : -1;
                double x = Math.Abs(offset);
                double w0 = -x * (1 - x) * (2 - x) / 6;
                double w1 = (1 + x) * (1 - x) * (2 - x) / 2;
                double w2 = (1 + x) * x * (2 - x) / 2;
                double w3 = -(1 + x) * x * (1 - x) / 6;
                double residual = 0;
                for (int j = start; j < end; j += 2)
                {
                    int k = j + lag;
                    double y = w0 * signal[k - s] + w1 * signal[k] + w2 * signal[k + s] + w3 * signal[k + 2 * s];
                    double error = signal[j] - y;
                    residual += error * error;
                }
                dip = norm[lag] * residual / b;
            }
            return lag + offset;
        }

        // Use the same candidate score before pruning and while tracking.
        // The square root separates small errors due to weak odd harmonics.
        // Longer periods need to improve the error to beat the shortest one.
        static double PeriodCost(float[] signal, double[] diff, double[] norm, int lag,
            double threshold, ref double first, out double hz)
        {
            double dip;
            double period = RefinePeriod(signal, diff, norm, lag, out dip);
            hz = Rate / period;
            if (dip > threshold || hz < 62 || hz > 1280) return double.PositiveInfinity;
            if (first == 0) first = period;
            double error = Math.Sqrt(dip);
            // Limit the influence of a poor short-period candidate. At vowel
            // onsets the first dip can be caused by a pair of strong high partials.
            return .65 * error + (.045 + .12 * error) * Math.Log(period / first, 2);
        }

        static int ExtractCandidates(float[] signal, double[] diff, double[] norm, float[] outMidi, float[] outCost, int outOffset)
        {
            ComputeYinCmndf(signal, diff, norm);
            int found = 0;
            double first = 0;
            for (int lag = MinLag; lag < MaxLag; lag++)
            {
                if (norm[lag] > norm[lag - 1] || norm[lag] >= norm[lag + 1]) continue;

                double hz;
                float cost = (float)PeriodCost(signal, diff, norm, lag, 0.45, ref first, out hz);
                if (float.IsPositiveInfinity(cost)) continue;
                int pos = found;
                if (found == MaxCandidates)
                {
                    pos = 0;
                    for (int k = 1; k < found; k++)
                        if (outCost[outOffset + k] > outCost[outOffset + pos]) pos = k;
                    if (cost >= outCost[outOffset + pos]) continue;
                }
                else found++;

                outMidi[outOffset + pos] = (float)(69 + 12 * Math.Log(hz / 440, 2));
                outCost[outOffset + pos] = cost;
            }
            return found;
        }

        // Fast single-frame estimator retained for real-time low-latency MicrophoneMonitor
        internal static float Estimate(float[] signal, double[] diff, double[] norm)
        {
            ComputeYinCmndf(signal, diff, norm);
            double bestHz = 0, first = 0;
            double bestCost = double.PositiveInfinity;
            for (int lag = MinLag; lag < MaxLag; lag++)
            {
                if (norm[lag] > norm[lag - 1] || norm[lag] >= norm[lag + 1]) continue;
                double hz;
                double cost = PeriodCost(signal, diff, norm, lag, 0.29, ref first, out hz);
                if (cost < bestCost) { bestHz = hz; bestCost = cost; }
            }
            return bestHz == 0 ? float.NaN : (float)(69 + 12 * Math.Log(bestHz / 440, 2));
        }
    }
}
