using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MeetingAudio
{
    // Synthetic input only. These tests never open a microphone or playback device.
    internal static class AudioTests
    {
        private const int Hz = 48000;
        private const int Block = Hz / 100; // 10 ms
        private static readonly long Origin = 123456L * Stopwatch.Frequency;

        private static long Stamp(double seconds)
        {
            return Origin + (long)Math.Round(seconds * Stopwatch.Frequency);
        }

        private static void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidDataException(description);
        }

        private static string FourCC(BinaryReader reader)
        {
            return Encoding.ASCII.GetString(reader.ReadBytes(4));
        }

        // Check the file on disk after closing it, independently of WaveFile's counters.
        private static short[] ReadPcm(string path, int frames)
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                Check(r.BaseStream.Length == 44 + 2 * frames, "Incorrect WAV length");
                Check(FourCC(r) == "RIFF" && r.ReadInt32() == 36 + 2 * frames, "Incorrect RIFF header");
                Check(FourCC(r) == "WAVE" && FourCC(r) == "fmt " && r.ReadInt32() == 16, "Missing PCM header");
                Check(r.ReadInt16() == 1 && r.ReadInt16() == 1 && r.ReadInt32() == Hz, "Expected mono PCM at 48 kHz");
                Check(r.ReadInt32() == 2 * Hz && r.ReadInt16() == 2 && r.ReadInt16() == 16, "Incorrect PCM format");
                Check(FourCC(r) == "data" && r.ReadInt32() == 2 * frames, "Incorrect data length");
                var samples = new short[frames];
                var data = r.ReadBytes(2 * frames);
                Buffer.BlockCopy(data, 0, samples, 0, data.Length);
                return samples;
            }
        }

        private static short[] Record(int frames, Action<Timeline, WaveFile> feed)
        {
            string path = Path.Combine(Path.GetTempPath(), "MeetingAudio-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                var t = new Timeline(Origin);
                using (var writer = new WaveFile(path))
                {
                    Check(t.Position == 0, "Incorrect initial frame");
                    if (feed != null) feed(t, writer);
                    t.Render(frames, writer);
                    Check(t.Position == frames, "Incorrect final frame");
                }
                return ReadPcm(path, frames);
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static float[] Tone(int rate, int frequency, double amplitude, int blocks)
        {
            var data = new float[blocks * rate / 100];
            for (int i = 0; i < data.Length; ++i)
                data[i] = (float)(amplitude * Math.Sin(i * (2 * Math.PI * frequency / rate)));
            return data;
        }

        private static void Quiet(short[] data, int first, int end)
        {
            for (int i = first; i < end; ++i)
                if (Math.Abs((int)data[i]) > 1)
                    throw new InvalidDataException("Expected silence at frame " + i);
        }

        // Detect a frequency without assuming a specific phase or a fixed mixer gain.
        private static double Amplitude(short[] data, int first, int end, int frequency)
        {
            double sin = 0, cos = 0;
            for (int i = first; i < end; ++i)
            {
                double phase = i * (2 * Math.PI * frequency / Hz);
                sin += data[i] * Math.Sin(phase);
                cos += data[i] * Math.Cos(phase);
            }
            return 2 * Math.Sqrt(sin * sin + cos * cos) / ((end - first) * 32768.0);
        }

        private static void Silence()
        {
            // A silent output may produce no packets. Include a non-block-aligned tail.
            short[] pcm = Record(7 * Hz + 73, delegate(Timeline t, WaveFile w)
            {
                for (int n = 1; n <= 700; ++n) t.Render(n * Block, w);
            });
            Quiet(pcm, 0, pcm.Length);
        }

        private static void OutputGaps()
        {
            short[] pcm = Record(5 * Hz, delegate(Timeline t, WaveFile w)
            {
                var packet = Tone(48000, 800, .4, 1);
                for (int i = 0; i < 500; ++i)
                {
                    if ((i >= 20 && i < 40) || (i >= 410 && i < 430))
                        t.AddOutput(packet, 48000, Stamp(i * .01));
                    if (i >= 30) t.Render((i - 30) * Block, w);
                }
            });
            Quiet(pcm, 0, 19 * Block);
            Quiet(pcm, 41 * Block, 409 * Block);
            Quiet(pcm, 431 * Block, pcm.Length);
            Check(Amplitude(pcm, 22 * Block, 38 * Block, 800) > .05, "Initial output lost");
            Check(Amplitude(pcm, 412 * Block, 428 * Block, 800) > .05, "Output lost after long silence");
        }

        private static void TwoRates()
        {
            short[] pcm = Record(Hz, delegate(Timeline t, WaveFile w)
            {
                t.AddOutput(Tone(44100, 700, .3, 50), 44100, Stamp(.1));
                t.AddMic(Tone(16000, 1300, .3, 50), 16000, Stamp(.4));
            });
            Quiet(pcm, 0, 9 * Block);
            Quiet(pcm, 91 * Block, pcm.Length);
            Check(Amplitude(pcm, 15 * Block, 35 * Block, 700) > .04, "44.1 kHz output resampling");
            Check(Amplitude(pcm, 65 * Block, 85 * Block, 1300) > .04, "16 kHz microphone resampling");
            Check(Amplitude(pcm, 45 * Block, 55 * Block, 700) > .04, "Output missing in mix");
            Check(Amplitude(pcm, 45 * Block, 55 * Block, 1300) > .04, "Microphone missing in mix");
            Check(Amplitude(pcm, 15 * Block, 35 * Block, 1300) < .01, "Microphone starts too early");
            Check(Amplitude(pcm, 65 * Block, 85 * Block, 700) < .01, "Output ends too late");
        }

        private static void FullScale()
        {
            short[] pcm = Record(10 * Block, delegate(Timeline t, WaveFile w)
            {
                t.AddOutput(Tone(Hz, 500, 1, 10), Hz, Origin);
                t.AddMic(Tone(Hz, 500, 1, 10), Hz, Origin);
            });
            for (int i = Block + 24; i < 9 * Block; i += 96)
            {
                Check(pcm[i] > 8000 && pcm[i + 48] < -8000, "Mixed peaks lost or wrapped");
            }
        }

        private static void ClockSkew()
        {
            // Independent device clocks with opposite drift and sub-millisecond jitter.
            // Check both late markers, so blindly concatenating packets cannot pass.
            short[] pcm = Record(32 * Hz, delegate(Timeline t, WaveFile w)
            {
                float[] signal = Tone(Hz, 400, .35, 1);
                float[] zero = new float[Block];
                for (int i = 0; i < 3200; ++i)
                {
                    double time = .01 * i;
                    double skew = time * .0005 + .0004 * Math.Sin(i * .17);
                    t.AddOutput(i >= 3000 && i < 3020 ? signal : zero, Hz, Stamp(time + skew));
                    t.AddMic(i >= 3100 && i < 3120 ? signal : zero, Hz, Stamp(time - skew));
                    if (i >= 30) t.Render((i - 30) * Block, w);
                }
            });
            foreach (int block in new[] { 3000, 3100 })
            {
                int first = (block - 5) * Block;
                while (first < pcm.Length && Math.Abs((int)pcm[first]) < 500) ++first;
                double skew = block * .01 * .0005 + .0004 * Math.Sin(block * .17);
                double expected = block * Block + (block == 3000 ? skew : -skew) * Hz;
                Check(Math.Abs(first - expected) <= Block, "Clock drift exceeds 10 ms at block " + block);
            }
        }

        public static int Main()
        {
            try
            {
                foreach (Action test in new Action[] { Silence, OutputGaps, TwoRates, FullScale, ClockSkew })
                {
                    test();
                    Console.WriteLine("PASS " + test.Method.Name);
                }
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }
    }
}
