using System;
using System.IO;

namespace VocalTrace
{
    internal static class RhythmCache
    {
        const int Header = 0x48525456; // VTRH

        internal static void Write(string path, RhythmMap map)
        {
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(Header);
                w.Write(1);
                w.Write(map.Duration);
                w.Write(map.Bpm);
                w.Write(map.Beats.Length);
                foreach (double time in map.Beats) w.Write(time);
                w.Write(map.Strums.Length);
                foreach (var e in map.Strums)
                {
                    w.Write(e.Time);
                    w.Write(e.Spread);
                    w.Write(e.Up);
                    w.Write((byte)e.Velocity);
                }
            }
        }

        static double ReadTime(BinaryReader r, double previous, double duration)
        {
            double t = r.ReadDouble();
            if (!(t >= 0 && t > previous && t <= duration))
                throw new InvalidDataException("节奏缓存中的时间无效。");
            return t;
        }

        internal static RhythmMap Read(string path)
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                if (r.ReadInt32() != Header || r.ReadInt32() != 1)
                    throw new InvalidDataException("节奏缓存版本不匹配。");
                double duration = r.ReadDouble(), bpm = r.ReadDouble();
                int n = r.ReadInt32();
                if (!(duration > 0 && duration < 86400 && bpm >= 0 && bpm < 500) ||
                    n < 0 || n > 10 * duration + 1 || n * 8L > r.BaseStream.Length - r.BaseStream.Position)
                    throw new InvalidDataException("拍点缓存无效。");
                var beats = new double[n];
                for (int i = 0; i < n; i++)
                    beats[i] = ReadTime(r, i == 0 ? -1 : beats[i-1], duration);
                int m = r.ReadInt32();
                if (m < 0 || m > 30 * duration + 1 || m * 18L != r.BaseStream.Length - r.BaseStream.Position)
                    throw new InvalidDataException("扫弦缓存无效。");
                var strums = new StrumEvent[m];
                for (int i = 0; i < m; i++)
                {
                    double time = ReadTime(r, i == 0 ? -1 : strums[i-1].Time, duration);
                    double spread = r.ReadDouble();
                    bool up = r.ReadBoolean();
                    int velocity = r.ReadByte();
                    if (!(spread >= 0 && spread < 1) || velocity < 1 || velocity > 127)
                        throw new InvalidDataException("扫弦力度或时长无效。");
                    strums[i] = new StrumEvent(time, spread, up, velocity);
                }
                return new RhythmMap(duration, bpm, beats, strums);
            }
        }
    }
}
