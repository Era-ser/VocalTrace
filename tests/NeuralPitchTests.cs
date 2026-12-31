using System;
using System.IO;
using System.Threading;
using NAudio.Wave;

namespace VocalTrace
{
    internal static class NeuralPitchTests
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        // Independent A/B on a noisy harmonic series. Missing frames and octave
        // errors both count as failures. Include noise alone at the end.
        public static void Run()
        {
            const int rate = 16000;
            var random = new Random(87);
            var file = Path.Combine(Path.GetTempPath(), "vt-fusion-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                using (var w = new WaveFileWriter(file, new WaveFormat(rate, 16, 1)))
                {
                    double phase = 0;
                    for (int n = 0; n < 32; n++)
                    {
                        double hz = PitchMap.Hz(44 + 3*(n % 10));
                        double noise = 1.65 + .45 * (n / 10);
                        for (int i = 0; i < rate/2; i++)
                        {
                            phase += 2 * Math.PI * hz / rate;
                            double y = n >= 30 ? 0 : Math.Sin(phase) + .48*Math.Sin(2*phase)
                                + .32*Math.Sin(3*phase) + .21*Math.Sin(4*phase);
                            w.WriteSample((float)(.15 * (y + noise*(2*random.NextDouble()-1))));
                        }
                    }
                }
                var yin = PitchTracker.Read(file, null, null, CancellationToken.None, null, false);
                var fusion = PitchTracker.Read(file, null, CancellationToken.None, null);
                Check(!yin.Neural && fusion.Neural, "Fusion test did not run both pitch estimators");
                int baseline = 0, correct = 0, total = 0, noiseFrames = 0;
                for (int n = 0; n < 30; n++)
                for (int i = 6; i < 44; i++)
                {
                    int frame = n*50 + i, target = 44 + 3*(n%10);
                    if (Math.Abs(yin.Pitches[frame]-target)<.5) baseline++;
                    if (Math.Abs(fusion.Pitches[frame]-target)<.5) correct++;
                    total++;
                }
                for (int i = 1510; i < 1590; i++)
                    if (!float.IsNaN(fusion.Pitches[i])) noiseFrames++;
                Console.WriteLine("Noisy synthetic F0 within 50 cents: YIN {0}/{2}, fusion {1}/{2}. Noise-only voiced frames {3}/80.",
                    baseline, correct, total, noiseFrames);
                Check(correct > total*.92 && correct > baseline + total*.2 && noiseFrames == 0, "Noisy pitch fusion regression");
                Check(NeuralPitch.TryRead(file, file+".missing", 1, CancellationToken.None, null)==null, "Missing model fallback");
                Check(NeuralPitch.TryRead(file, file, 1, CancellationToken.None, null)==null, "Invalid model fallback");
                using (var cancel = new CancellationTokenSource())
                {
                    bool cancelled = false;
                    try { NeuralPitch.TryRead(file, NeuralPitch.Model, 1600, cancel.Token, f => cancel.Cancel()); }
                    catch (OperationCanceledException) { cancelled = true; }
                    Check(cancelled, "Cancellation between CREPE batches");
                }
            }
            finally { if (File.Exists(file)) File.Delete(file); }
        }
    }
}
