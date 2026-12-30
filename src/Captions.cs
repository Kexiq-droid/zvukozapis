using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MeetingAudio
{
    // Both pages observe the same job. Changing views doesn't restart
    // recognition or allow a second writer to race on the same sidecars.
    internal sealed class CaptionJob
    {
        readonly CueHistory history = new CueHistory();
        public List<Cue> Cues { get { return history.Rows; } }
        public int SpeakerRevision { get { return history.Revision + (namesRestored ? 1 : 0); } }
        bool namesRestored;
        public void RestoreNames()
        {
            var saved = Worker.RenamedRows;
            if (saved == null || saved.Count != Cues.Count) return;
            for (int i = 0; i < saved.Count; ++i)
            {
                Cues[i].SpeakerId = saved[i].SpeakerId;
                Cues[i].Speaker = saved[i].Speaker;
            }
            namesRestored = true;
        }
        public void Add(Cue cue) { history.Add(cue); }
        public readonly Transcription Worker;
        public string Message = "Запускаем TinyASR…";
        public string Partial = "";
        public bool Done, Failed, Finishing, Queued;
        public CaptionJob(Transcription worker) { Worker = worker; }
        public void Finish()
        {
            if (Done || Finishing || !Worker.IsLive) return;
            Finishing = true;
            Message = "Сохраняем текст…";
            Worker.Finish();
        }
    }

    internal sealed class Captions
    {
        readonly Dictionary<string, CaptionJob> active = new Dictionary<string, CaptionJob>(StringComparer.OrdinalIgnoreCase);
        readonly List<CaptionJob> pending = new List<CaptionJob>();
        CaptionJob running;
        public int FileCount { get { return pending.Count + (running == null ? 0 : 1); } }
        public static bool HasSavedText(string file)
        {
            return File.Exists(Transcription.SubtitlePath(file)) || File.Exists(Transcription.TextPath(file));
        }
        public event Action<CaptionJob> Changed;
        public bool Busy { get { return active.Count != 0; } }
        public CaptionJob Find(string path)
        {
            CaptionJob job;
            return path != null && active.TryGetValue(path, out job) ? job : null;
        }
        void Notify(CaptionJob job)
        {
            if (Changed != null) Changed(job);
        }
        public CaptionJob Start(string file, bool live)
        {
            return Start(new Transcription(file, live));
        }

        internal CaptionJob Start(Transcription worker)
        {
            string file = worker.WavePath;
            CaptionJob job = Find(file);
            if (job != null) return job;
            job = new CaptionJob(worker);
            active.Add(file, job);
            worker.Status += delegate(string status)
            {
                if (!job.Finishing) job.Message = status;
                Notify(job);
            };
            worker.Segment += delegate(Cue cue)
            {
                job.Add(cue);
                job.Partial = "";
                Notify(job);
            };
            worker.Partial += delegate(string text) { job.Partial = text; Notify(job); };
            worker.Completed += delegate(string error) { Complete(job, error); };
            if (worker.IsLive)
            {
                try { worker.Start(); }
                catch { active.Remove(file); throw; }
            }
            else
            {
                job.Queued = true;
                job.Message = "В очереди";
                pending.Add(job);
                Next();
            }
            return job;
        }

        // Keep one file decoder in memory. A live meeting never has to wait
        // behind previously saved recordings.
        void Next()
        {
            if (running != null || pending.Count == 0) return;
            var job = pending[0];
            pending.RemoveAt(0);
            running = job;
            job.Queued = false;
            job.Message = "Запускаем TinyASR…";
            try { job.Worker.Start(); }
            catch (Exception ex) { Complete(job, ex.Message); return; }
            Notify(job);
        }

        void Complete(CaptionJob job, string error)
        {
            active.Remove(job.Worker.WavePath);
            if (running == job) running = null;
            job.Queued = false;
            job.Done = true;
            job.Failed = error != null;
            job.Partial = "";
            if (!job.Failed) job.RestoreNames();
            job.Message = error ?? (job.Worker.Plain ? "Текст готов без разделения голосов" : "Готово · TXT и SRT сохранены");
            if (!job.Failed && job.Worker.UnmatchedNames > 0)
                job.Message = (job.Worker.Plain ? "Текст готов без разделения голосов." : "Не удалось сопоставить все голоса.") +
                              " Ваши имена сохранены для следующей попытки.";
            Notify(job);
            Next();
        }

        public void Cancel(CaptionJob job)
        {
            if (pending.Remove(job)) Complete(job, "Расшифровка отменена.");
            else job.Worker.Cancel();
        }

        public void CancelFiles()
        {
            foreach (var job in pending.ToArray()) Cancel(job);
            if (running != null) running.Worker.Cancel();
        }

        public void CancelAll()
        {
            CancelFiles();
            foreach (var job in active.Values.ToArray()) job.Worker.Cancel();
        }
    }
}
