using System;
using System.Diagnostics;
using System.IO;

namespace MeetingAudio
{
    // Both WASAPI endpoints use QPC for packet timing, but their hardware
    // clocks can drift. Mix on a common 48 kHz timeline, including periods
    // when an idle render endpoint supplies no packets at all.
    internal sealed class Timeline
    {
        public const int Rate = 48000;
        const int Capacity = 2 * Rate;
        readonly long origin;
        readonly Track output = new Track();
        readonly Track mic = new Track();
        readonly byte[] pcm = new byte[4096];

        public Timeline(long originStopwatchTicks) { origin = originStopwatchTicks; }
        public long Position { get; private set; }
        public long FrameAt(long ticks)
        {
            return (long)Math.Round((ticks - origin) * ((double)Rate / Stopwatch.Frequency));
        }

        sealed class Track
        {
            public readonly float[] Ring = new float[Capacity];
            public double Next;
            public bool Started;
            public float Peak;
        }

        public void AddOutput(float[] data, int rate, long ticks) { Add(output, data, rate, ticks); }
        public void AddMic(float[] data, int rate, long ticks) { Add(mic, data, rate, ticks); }

        public void ReadPeaks(out float speakers, out float microphone)
        {
            speakers = output.Peak;
            microphone = mic.Peak;
            output.Peak = mic.Peak = 0;
        }

        void Add(Track track, float[] data, int rate, long ticks)
        {
            if (data.Length == 0) return;
            double length = data.Length * (double)Rate / rate;
            double stamp = ticks > 0 ? FrameAt(ticks) : FrameAt(Stopwatch.GetTimestamp()) - length;
            // Some virtual drivers mark the timestamp reliable but return
            // a value from a different epoch. Estimate from arrival instead.
            if (stamp > Position + Capacity || stamp < Position - Capacity)
                stamp = Math.Max(Position, FrameAt(Stopwatch.GetTimestamp()) - length);
            double start = stamp;
            if (track.Started)
            {
                double error = stamp - track.Next;
                if (Math.Abs(error) <= Rate * 0.006 || (ticks == 0 && Math.Abs(error) < Rate * 0.05))
                {
                    start = track.Next;
                    // Correct slow drift by a fraction of a sample per packet.
                    // Preserve true gaps instead of stretching across them.
                    if (ticks > 0 && Math.Abs(error) > 12)
                        length += Math.Max(-length * .002, Math.Min(length * .002, error * .005));
                }
            }
            track.Next = start + length;
            track.Started = true;
            long first = (long)Math.Round(start);
            long end = (long)Math.Round(track.Next);
            if (end > Position + Capacity)
                throw new InvalidOperationException("Слишком большая задержка аудиоустройства. Проверьте нагрузку на компьютер.");

            double step = data.Length / length;
            for (long frame = Math.Max(Position, first); frame < end; ++frame)
            {
                double at = Math.Max(0, (frame - start) * step);
                int index = Math.Min((int)at, data.Length - 1);
                float v = data[index];
                if (index + 1 < data.Length)
                    v += (data[index + 1] - v) * (float)(at - index);
                if (float.IsNaN(v) || float.IsInfinity(v)) v = 0;
                track.Ring[(int)(frame % Capacity)] = v;
                track.Peak = Math.Max(track.Peak, Math.Abs(v));
            }
        }

        public void Render(long toFrame, WaveFile writer)
        {
            while (Position < toFrame)
            {
                int count = (int)Math.Min(pcm.Length / 2, toFrame - Position);
                int k = (int)(Position % Capacity);
                for (int i = 0; i < count; ++i)
                {
                    float sample = output.Ring[k] + mic.Ring[k];
                    output.Ring[k] = mic.Ring[k] = 0;
                    if (++k == Capacity) k = 0;
                    // Leave normal speech alone. Compress peaks where voices overlap.
                    float a = Math.Abs(sample);
                    if (a > .8f)
                    {
                        float limited = 1f - .04f / (a - .6f);
                        sample = sample < 0 ? -limited : limited;
                    }
                    int value = (int)Math.Round(sample * 32767);
                    pcm[2 * i] = (byte)value;
                    pcm[2 * i + 1] = (byte)(value >> 8);
                }
                writer.Write(pcm, count);
                Position += count;
            }
        }
    }

    // Write directly to disk. Keep RIFF lengths up to date so an interrupted
    // recording is playable up to the last completed checkpoint.
    internal sealed class WaveFile : IDisposable
    {
        readonly FileStream stream;
        readonly BinaryWriter writer;
        long saved;
        bool closed;
        public long Frames { get; private set; }

        public WaveFile(string path)
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 32768);
            try
            {
                writer = new BinaryWriter(stream);
                writer.Write(0x46464952); // RIFF
                writer.Write(36);
                writer.Write(0x45564157); // WAVE
                writer.Write(0x20746d66); // fmt
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(Timeline.Rate);
                writer.Write(Timeline.Rate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(0x61746164); // data
                writer.Write(0);
                writer.Flush();
            }
            catch { stream.Dispose(); throw; }
        }

        public void Write(byte[] data, int frames)
        {
            writer.Write(data, 0, frames * 2);
            Frames += frames;
            if (Frames - saved >= Timeline.Rate) Checkpoint();
        }

        public void Checkpoint()
        {
            uint size = checked((uint)(Frames * 2));
            stream.Position = 4;
            writer.Write(size + 36u);
            stream.Position = 40;
            writer.Write(size);
            stream.Position = 44L + size;
            writer.Flush();
            saved = Frames;
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            try { Checkpoint(); }
            finally { writer.Dispose(); }
        }
    }
}
