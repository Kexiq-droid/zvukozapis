using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace MeetingAudio
{
    // A meeting can contain several takes separated by pauses. Only one
    // capture thread owns the file at a time. Pausing releases both devices.
    internal sealed class Recording : IDisposable
    {
        const long PartFrames = 4L * 3600 * Timeline.Rate;
        readonly string directory;
        string stem;
        WaveFile file;
        long finishedFrames;
        public string PathName { get; private set; }
        public int Parts { get; private set; }
        public long Frames { get { return finishedFrames + (file == null ? 0 : file.Frames); } }
        public bool HeardOutput, HeardMic;
        public bool UsedMic;

        public Recording(string directory) { this.directory = directory; }

        public void Open()
        {
            if (file != null) return;
            Directory.CreateDirectory(directory);
            if (stem == null)
                stem = "Встреча " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
            string name = stem + (Parts == 0 ? "" : " — часть " + (Parts + 1));
            for (int i = 1; i <= 500; ++i)
            {
                string path = Path.Combine(directory, name + (i == 1 ? "" : " (" + i + ")") + ".wav");
                try { file = new WaveFile(path); }
                catch (IOException) { if (File.Exists(path)) continue; throw; }
                PathName = path;
                ++Parts;
                return;
            }
            throw new IOException("Не удалось выбрать свободное имя файла.");
        }

        public void Append(Timeline timeline, long end)
        {
            while (timeline.Position < end)
            {
                if (file.Frames == PartFrames)
                {
                    ClosePart();
                    Open();
                }
                timeline.Render(Math.Min(end, timeline.Position + PartFrames - file.Frames), file);
            }
        }

        public void Checkpoint() { if (file != null) file.Checkpoint(); }

        void ClosePart()
        {
            if (file == null) return;
            var part = file;
            file = null;
            finishedFrames += part.Frames;
            part.Dispose();
        }
        public void Dispose() { ClosePart(); }
    }

    internal sealed class Take
    {
        readonly Recording recording;
        readonly string outputId, micId;
        readonly Thread worker;
        long stopTime, elapsed;
        readonly object levels = new object();
        float outputPeak, micPeak;
        public volatile bool Started, Done;
        public volatile bool OutputActive, MicActive;
        public string Error { get; private set; }
        public long Frames { get { return Interlocked.Read(ref elapsed); } }
        public bool Stopping { get { return Interlocked.Read(ref stopTime) != 0; } }

        public Take(Recording recording, string outputId, string micId)
        {
            this.recording = recording;
            this.outputId = outputId;
            this.micId = micId;
            elapsed = recording.Frames;
            worker = new Thread(Run) { Name = "Meeting audio", IsBackground = true };
            worker.SetApartmentState(ApartmentState.MTA);
        }

        public void Start() { worker.Start(); }
        public void Stop() { Interlocked.CompareExchange(ref stopTime, Stopwatch.GetTimestamp(), 0); }
        public bool Wait(int ms) { return worker.Join(ms); }

        public void GetLevels(out float output, out float mic)
        {
            lock (levels)
            {
                output = outputPeak;
                mic = micPeak;
                outputPeak = micPeak = 0;
            }
        }

        void CollectLevels(Timeline timeline)
        {
            float output, mic;
            timeline.ReadPeaks(out output, out mic);
            lock (levels)
            {
                outputPeak = Math.Max(outputPeak, output);
                micPeak = Math.Max(micPeak, mic);
            }
            if (output > .0005f) OutputActive = recording.HeardOutput = true;
            if (mic > .0005f) MicActive = recording.HeardMic = true;
        }

        void Run()
        {
            try
            {
                // Open the microphone first. Bluetooth devices can switch to
                // their call profile when the microphone becomes active.
                using (var mic = micId == null ? null : new Wasapi(micId, false))
                using (var output = new Wasapi(outputId, true))
                {
                    if (Stopping) return;
                    if (mic != null) mic.Start();
                    output.Start();
                    if (Stopping) return;
                    recording.Open();
                    if (mic != null) recording.UsedMic = true;
                    Capture(output, mic);
                    recording.Checkpoint();
                }
            }
            catch (Exception ex)
            {
                Error = (ex is IOException || ex is UnauthorizedAccessException)
                    ? "Проверьте свободное место и доступ к папке записей. " + ex.Message : ex.Message;
            }
            finally { Done = true; }
        }

        void Capture(Wasapi output, Wasapi mic)
        {
            long previous = recording.Frames;
            var timeline = new Timeline(Stopwatch.GetTimestamp());
            Action<float[], int, long> addOutput = timeline.AddOutput, addMic = timeline.AddMic;
            long last = 0;
            Started = true;

            while (true)
            {
                long stop = Interlocked.Read(ref stopTime);
                // Allow the last hardware packet to arrive, but never render
                // past the instant the user requested pause or stop.
                if (stop != 0) Thread.Sleep(25);
                long end = Math.Max(0, timeline.FrameAt(stop != 0 ? stop : Stopwatch.GetTimestamp()));
                if (end - last > Timeline.Rate)
                {
                    recording.Append(timeline, last);
                    throw new InvalidOperationException("Запись прервалась из-за длительной задержки системы или перехода в спящий режим.");
                }
                try
                {
                    output.Drain(addOutput);
                    if (mic != null) mic.Drain(addMic);
                    CollectLevels(timeline);
                }
                catch
                {
                    recording.Append(timeline, end);
                    throw;
                }
                Interlocked.Exchange(ref elapsed, previous + end);
                last = end;
                recording.Append(timeline, stop == 0 ? end - Timeline.Rate / 3 : end);
                if (stop != 0) return;
                Thread.Sleep(8);
            }
        }
    }
}
