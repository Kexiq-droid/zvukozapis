using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace MeetingAudio
{
#if UI_TEST
    internal sealed class Endpoint
    {
        public string Name, Id;
        public bool IsDefault;
        public bool IsCommunications { get { return IsDefault; } }
        public override string ToString() { return Name; }
    }
#endif

    // Compile with Audio.cs and Recorder.cs only. No native capture code is linked.
    internal sealed class Wasapi : IDisposable
    {
#if UI_TEST
        public static bool UseSilence { get; set; }
        public static byte[] TestVoice { get; set; }
        public static int VoiceOffset = 44;
        public static System.Collections.Generic.List<Endpoint> Devices(bool output)
        {
            return new System.Collections.Generic.List<Endpoint> {
                new Endpoint { Id = output ? "headphones" : "mic", IsDefault = true,
                    Name = output ? "Наушники (Bluetooth Audio)" : "Microphone Array (Audio Device)" }
            };
        }
#endif
        public static int Live, Microphones;
        readonly string id;
        readonly int rate;
        readonly float[] block;
        long start;
        int sent;

        public Wasapi(string id, bool loopback)
        {
            if (id == "missing") throw new InvalidOperationException("Missing device");
            if (loopback ? id != "headphones" && id != "unplug" : id != "mic")
                throw new InvalidOperationException("Wrong endpoint");
            this.id = id;
            rate = loopback ? 44100 : 16000;
#if UI_TEST
            if (TestVoice != null) rate = 48000;
#endif
            block = new float[rate / 100];
            for (int i = 0; i < block.Length; ++i) block[i] = loopback ? .25f : .125f;
#if UI_TEST
            if (UseSilence) Array.Clear(block, 0, block.Length);
#endif
            if (!loopback) ++Microphones;
            ++Live;
        }

        public void Start() { start = Stopwatch.GetTimestamp(); }

        public void Drain(Action<float[], int, long> accept)
        {
            if (start == 0) throw new InvalidOperationException("Device not started");
            if (id == "unplug" && sent >= 6) throw new InvalidOperationException("Device disconnected");
            long now = Stopwatch.GetTimestamp();
            while (start + (sent + 1) * Stopwatch.Frequency / 100 <= now)
            {
#if UI_TEST
                if (TestVoice != null)
                    for (int i = 0; i < block.Length; ++i, VoiceOffset += 2)
                        block[i] = VoiceOffset + 1 < TestVoice.Length ? BitConverter.ToInt16(TestVoice, VoiceOffset) / 32768f : 0;
#endif
                accept(block, rate, start + sent * Stopwatch.Frequency / 100);
                ++sent;
            }
        }

        public void Dispose() { --Live; }
    }

    internal static class RecorderTests
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }

        static void Finish(Take take)
        {
            Check(take.Wait(5000) && take.Done, "Capture worker did not finish");
            Check(Wasapi.Live == 0, "Audio device still held after stop");
        }

        static void Record(Recording recording, bool mic)
        {
            long before = recording.Frames;
            var take = new Take(recording, "headphones", mic ? "mic" : null);
            Check(!take.Started && !take.Done && take.Frames == before, "Wrong initial state");
            var timer = Stopwatch.StartNew();
            take.Start();
            try
            {
                Check(SpinWait.SpinUntil(() => take.Done || take.Frames >= before + Timeline.Rate / 10, 5000),
                      "Recording did not advance");
            }
            finally
            {
                take.Stop();
                timer.Stop();
                take.Stop(); // Two quick clicks must honor the original stop time.
                Finish(take);
            }
            Check(take.Error == null, take.Error);
            Check(take.Started && take.Stopping && take.OutputActive && take.MicActive == mic, "Wrong take state");
            Check(recording.Frames == take.Frames && recording.Frames > before, "Final frame count mismatch");
            Check(recording.Frames - before <= timer.Elapsed.TotalSeconds * Timeline.Rate + 1, "Pause included in audio");
            float left, right;
            take.GetLevels(out left, out right);
            Check(left == .25f && right == (mic ? .125f : 0f), "Wrong output or mic level");
            take.GetLevels(out left, out right);
            Check(left == 0 && right == 0, "Meters did not reset");
        }

        static void VerifyAudio(Recording recording, long first, long end, int expected)
        {
            // Read checkpoints while paused as well as finalized files.
            using (var stream = new FileStream(recording.PathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new BinaryReader(stream))
            {
                Check(stream.Length == 44 + 2 * recording.Frames, "Wrong saved length");
                stream.Position = 4;
                Check(reader.ReadUInt32() == stream.Length - 8, "Stale RIFF size");
                stream.Position = 40;
                Check(reader.ReadUInt32() == stream.Length - 44, "Stale data size");
                stream.Position = 44 + first * 2;
                int matched = 0;
                for (long i = first; i < end; ++i)
                    if (Math.Abs(reader.ReadInt16() - expected) <= 1) ++matched;
                Check(end > first && matched > (end - first) * .9, "Missing or incorrect mixed samples");
            }
        }

        static void PauseResume(string folder)
        {
            var recording = new Recording(folder);
            long first;
            using (recording)
            {
                Record(recording, true);
                Check(recording.UsedMic && recording.HeardMic && recording.HeardOutput, "Missing source flags");
                string path = recording.PathName;
                first = recording.Frames;
                VerifyAudio(recording, 0, first, 12288);
                Thread.Sleep(150);
                Record(recording, false);
                Check(recording.Parts == 1 && path == recording.PathName, "Resume created another file");
                Check(recording.UsedMic && recording.HeardMic, "Resume lost previous mic state");
            }
            VerifyAudio(recording, 0, first, 12288);
            VerifyAudio(recording, first, recording.Frames, 8192);
        }

        static void OutputOnly(string folder)
        {
            int microphones = Wasapi.Microphones;
            var recording = new Recording(folder);
            using (recording) Record(recording, false);
            Check(!recording.UsedMic && !recording.HeardMic && Wasapi.Microphones == microphones,
                  "Microphone accessed when disabled");
            VerifyAudio(recording, 0, recording.Frames, 8192);
        }

        static void MissingDevice(string folder)
        {
            using (var recording = new Recording(folder))
            {
                var take = new Take(recording, "missing", "mic");
                take.Start();
                Finish(take);
                Check(!take.Started && take.Error == "Missing device", "Startup error lost");
                Check(recording.PathName == null && recording.Frames == 0, "Failed start created a recording");
            }
        }

        static void Disconnect(string folder)
        {
            var recording = new Recording(folder);
            using (recording)
            {
                var take = new Take(recording, "unplug", "mic");
                take.Start();
                Finish(take);
                Check(take.Started && take.Error == "Device disconnected", "Disconnect error lost");
                Check(recording.Frames >= Timeline.Rate / 20, "Lost buffered audio");
            }
            // The final incomplete device packet can leave a short silent tail.
            VerifyAudio(recording, 0, Timeline.Rate / 20, 12288);
        }

        public static int Main()
        {
            string dir = Path.Combine(Path.GetTempPath(), "RecorderTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                foreach (Action<string> test in new Action<string>[] { PauseResume, OutputOnly, MissingDevice, Disconnect })
                {
                    test(dir);
                    Console.WriteLine("PASS " + test.Method.Name);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
            finally
            {
                foreach (string file in Directory.GetFiles(dir, "*.wav")) File.Delete(file);
                Directory.Delete(dir);
            }
        }
    }
}
