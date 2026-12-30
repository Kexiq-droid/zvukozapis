using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace MeetingAudio
{
    internal sealed class Cue
    {
        public long StartMs, EndMs;
        public string Text;
        public int SpeakerId;
        public string Speaker = "";
        public string DisplayText { get { return String.IsNullOrEmpty(Speaker) ? Text : Speaker + ": " + Text; } }
        public Cue Copy() { return (Cue)MemberwiseClone(); }
    }

    // The writer and dispatcher each keep their own history. A later turn
    // can identify a voice, or withdraw its name on conflicting evidence.
    internal sealed class CueHistory
    {
        readonly Dictionary<int, string> names = new Dictionary<int, string>();
        public readonly List<Cue> Rows = new List<Cue>();
        public int Revision { get; private set; }

        public void Add(Cue cue)
        {
            if (cue.SpeakerId > 0)
            {
                // SRT uses labels as voice keys on reopen. Keep two people
                // who introduced themselves with the same first name apart.
                if (names.Any(pair => pair.Key != cue.SpeakerId && pair.Value == cue.Speaker))
                    cue.Speaker += " (" + cue.SpeakerId + ")";
                string previous;
                if (names.TryGetValue(cue.SpeakerId, out previous) && previous != cue.Speaker)
                {
                    foreach (var row in Rows)
                        if (row.SpeakerId == cue.SpeakerId) row.Speaker = cue.Speaker;
                    ++Revision;
                }
                names[cue.SpeakerId] = cue.Speaker;
            }
            Rows.Add(cue);
        }
    }

    // One background thread owns the worker's stdout and the sidecar files.
    // All notifications, including completion, arrive on the owner's dispatcher.
    internal sealed class Transcription
    {
        const string Header = "Звукозапись · Расшифровка встречи";
        const string Anonymous = "Собеседник ";
        const string NoSpeech = "Речь не обнаружена.";
        const string Cancelled = "Расшифровка отменена.";
        static readonly Encoding Utf8 = new UTF8Encoding(false);
        static readonly string Root = FindRoot();
        static readonly string Python = Path.Combine(Root, @".runtime\Scripts\python.exe");
        static readonly string Worker = Path.Combine(Root, @"asr\worker.py");
        readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        readonly object gate = new object();
        readonly string executable, arguments;
        Process active;
        bool started, finishRequested, complete;
        volatile bool cancelled;

        public string WavePath { get; private set; }
        public bool IsLive { get; private set; }
        public bool Plain { get; private set; }
        public int UnmatchedNames { get; private set; }
        public IList<Cue> RenamedRows { get; private set; }
        public event Action<string> Status;
        public event Action<Cue> Segment;
        public event Action<string> Partial;
        public event Action<string> Completed;

        static string FindRoot()
        {
            var folder = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            if (folder.Name.Equals("build", StringComparison.OrdinalIgnoreCase) && folder.Parent != null &&
                File.Exists(Path.Combine(folder.Parent.FullName, @"asr\worker.py")))
                return folder.Parent.FullName;
            return folder.FullName;
        }

        public static bool Available
        {
            get
            {
                if (!File.Exists(Python) || !File.Exists(Worker) ||
                    !File.Exists(Path.Combine(Root, @"asr\recognizer.py"))) return false;
                foreach (string file in new[] { "encoder.int4.onnx", "decoder.int4.onnx", "joiner.int4.onnx",
                                                "config.json", "tokens.json" })
                    if (!File.Exists(Path.Combine(Root, @"asr\model", file))) return false;
                return true;
            }
        }

        public Transcription(string wavePath, bool live)
            : this(wavePath, live, Python, "-I -u \"" + Worker + "\" \"" + Path.GetFullPath(wavePath) +
                                           "\"" + (live ? " --live" : "")) { }

        internal Transcription(string wavePath, bool live, string executable, string arguments)
        {
            WavePath = Path.GetFullPath(wavePath);
            IsLive = live;
            this.executable = executable;
            this.arguments = arguments;
        }

        public static string TextPath(string wavePath) { return Path.ChangeExtension(wavePath, "расшифровка.txt"); }
        public static string SubtitlePath(string wavePath) { return Path.ChangeExtension(wavePath, "расшифровка.srt"); }
        public static string NamesPath(string wavePath) { return Path.ChangeExtension(wavePath, "имена.tsv"); }

        public static List<Cue> Read(string wavePath)
        {
            try { return ParseSubtitles(File.ReadAllLines(SubtitlePath(wavePath), Utf8), null); }
            catch (IOException) { return new List<Cue>(); }
            catch (UnauthorizedAccessException) { return new List<Cue>(); }
        }

        static List<Cue> ParseSubtitles(string[] lines, List<int> labelLines)
        {
            var cues = new List<Cue>();
            for (int i = 0; i < lines.Length; ++i)
            {
                var times = lines[i].Split(new[] { " --> " }, StringSplitOptions.None);
                TimeSpan begin, end;
                if (times.Length != 2 || !ParseTime(times[0], out begin) ||
                    !ParseTime(times[1], out end) || end < begin) continue;
                int first = ++i;
                while (i < lines.Length && lines[i].Length != 0) ++i;
                if (first == i) continue;
                // In the app's SRT only a separate first line can be a label.
                bool labeled = i - first > 1 && lines[first].Length > 1 &&
                               lines[first].EndsWith(":", StringComparison.Ordinal);
                if (labelLines != null) labelLines.Add(labeled ? first : -1);
                string speaker = labeled ? lines[first].Substring(0, lines[first].Length - 1).Trim() : "";
                if (labeled) ++first;
                cues.Add(new Cue { StartMs = (long)begin.TotalMilliseconds, EndMs = (long)end.TotalMilliseconds,
                                   Speaker = speaker, Text = String.Join(" ", lines, first, i - first) });
            }
            RestoreSpeakerIds(cues);
            return cues;
        }

        public static void RenameSpeaker(string wave, IList<Cue> rows, int id, string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) throw new ArgumentException("Введите имя собеседника.");
            if (name.Length > 80 || name.Any(Char.IsControl) || name.IndexOfAny(new[] { ':', '<', '>', '\u2028', '\u2029' }) >= 0)
                throw new ArgumentException("Введите имя до 80 символов без двоеточий, угловых скобок и переносов строк.");
            var target = rows.FirstOrDefault(c => c.SpeakerId == id);
            if (id <= 0 || target == null) throw new ArgumentException("Выберите собеседника.");
            if (name == target.Speaker) return;
            if (rows.Any(c => c.SpeakerId != id && String.Equals(c.Speaker, name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Такое имя уже есть. Добавьте фамилию или инициал.");
            var output = new Sidecars(wave);
            try
            {
                output.PrepareRename(rows, id, name);
                output.Publish(true);
            }
            finally { output.Close(true); }
            foreach (Cue cue in rows)
                if (cue.SpeakerId == id) cue.Speaker = name;
        }

        static void RestoreSpeakerIds(List<Cue> cues)
        {
            // SRT stores display names, not model IDs. Reserve all numbered
            // voices first and assign the remaining IDs in order of appearance.
            var numbered = new HashSet<int>();
            foreach (var cue in cues)
            {
                int id;
                if (cue.Speaker.StartsWith(Anonymous, StringComparison.Ordinal) &&
                    Int32.TryParse(cue.Speaker.Substring(Anonymous.Length), out id) && id > 0 &&
                    cue.Speaker == Anonymous + id)
                {
                    cue.SpeakerId = id;
                    numbered.Add(id);
                }
            }
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            int next = 1;
            foreach (var cue in cues)
            {
                if (cue.SpeakerId != 0 || cue.Speaker.Length == 0) continue;
                int id;
                if (!names.TryGetValue(cue.Speaker, out id))
                {
                    while (numbered.Contains(next)) ++next;
                    names[cue.Speaker] = id = next++;
                }
                cue.SpeakerId = id;
            }
        }

        static bool ParseTime(string time, out TimeSpan result)
        {
            return TimeSpan.TryParseExact(time, @"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture, out result);
        }

        public void Start()
        {
            lock (gate)
            {
                if (started) throw new InvalidOperationException("Расшифровка уже запущена.");
                started = true;
            }
            new Thread(Run) { IsBackground = true, Name = "Local transcription" }.Start();
        }

        public void Finish()
        {
            lock (gate)
            {
                if (!IsLive || complete || cancelled || finishRequested) return;
                finishRequested = true;
                if (active != null) SignalFinish(active);
            }
        }

        static void SignalFinish(Process process)
        {
            try
            {
                process.StandardInput.WriteLine("finish");
                process.StandardInput.Flush();
            }
            catch (IOException) { } // The reader reports errors from an exited worker.
            catch (InvalidOperationException) { }
        }

        public void Cancel()
        {
            lock (gate)
            {
                if (complete || cancelled) return;
                cancelled = true;
                if (active != null) StopWorker(active);
            }
        }

        static void StopWorker(Process process)
        {
            // Closing the pipe also reaches Python behind a venv launcher.
            try { process.StandardInput.Close(); } catch { }
            try { if (!process.HasExited) process.Kill(); } catch { }
        }

        void Notify<T>(Action<T> handler, T value)
        {
            if (handler == null || dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
            {
                if (!cancelled) handler(value);
            }));
        }

        void Run()
        {
            string failure = null;
            var output = new Sidecars(WavePath);
            try
            {
                if (cancelled) return;
                if (executable == Python && !Available)
                    throw new InvalidOperationException("Компоненты TinyASR не найдены рядом с приложением.");
                if (!File.Exists(WavePath)) throw new FileNotFoundException("Запись перемещена или удалена.");
                Notify(Status, "Загрузка TinyASR…");
                output.CheckDestination();
                RunWorker(output);
                if (cancelled) return;
                if (output.Count == 0) throw new InvalidOperationException(NoSpeech);
                output.Prepare();
                lock (gate)
                {
                    if (cancelled) return;
                    output.Publish();
                    RenamedRows = output.RenamedRows;
                    UnmatchedNames = output.UnmatchedNames;
                    complete = true;
                }
            }
            catch (Exception ex) { failure = ex.Message; }
            finally
            {
                lock (gate) { complete = true; }
                output.Close(cancelled);
                if (cancelled) failure = Cancelled;
                if (failure != null && !cancelled && File.Exists(output.TempText))
                    failure += " Промежуточный текст сохранён в файле " + Path.GetFileName(output.TempText) + ".";
                if (!dispatcher.HasShutdownStarted)
                    dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                    {
                        if (Completed != null) Completed(failure);
                    }));
            }
        }

        void RunWorker(Sidecars output)
        {
            var info = new ProcessStartInfo(executable, arguments) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Root,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
            };
            info.EnvironmentVariables["HF_HUB_OFFLINE"] = "1";
            info.EnvironmentVariables["HF_HUB_DISABLE_TELEMETRY"] = "1";
            info.EnvironmentVariables["ORT_DISABLE_TELEMETRY"] = "1";
            info.EnvironmentVariables["MEETING_ASR_STDIN"] = "1";
            using (var process = new Process { StartInfo = info })
            {
                string lastError = null;
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (!String.IsNullOrWhiteSpace(e.Data)) lastError = e.Data;
                };
                process.Start();
                try
                {
                    process.BeginErrorReadLine();
                    lock (gate)
                    {
                        if (cancelled) return;
                        active = process;
                        if (finishRequested) SignalFinish(process);
                    }
                    string line;
                    bool done = false;
                    while (!cancelled && (line = process.StandardOutput.ReadLine()) != null)
                    {
                        if (line == "done") { done = true; continue; }
                        DispatchLine(line, output);
                    }
                    if (cancelled) return;
                    if (!process.WaitForExit(5000))
                        throw new InvalidOperationException("Модуль распознавания не завершил работу.");
                    process.WaitForExit(); // Flush the asynchronous stderr reader.
                    if (process.ExitCode != 0 || !done)
                        throw new InvalidOperationException("Модуль распознавания прервал работу." +
                            (lastError == null ? "" : " " + lastError));
                }
                finally
                {
                    lock (gate) { active = null; }
                    StopWorker(process);
                }
            }
        }

        void DispatchLine(string line, Sidecars output)
        {
            string[] fields = line.Split(new[] { '\t' }, line.StartsWith("turn\t", StringComparison.Ordinal) ? 6 : 4);
            switch (fields[0])
            {
                case "plain":
                    Plain = true;
                    break;
                case "ready":
                    Notify(Status, IsLive ? "Ожидание речи…" : "Распознавание…");
                    break;
                case "partial":
                    if (fields.Length >= 3) Notify(Partial, fields[2]);
                    break;
                case "progress":
                    int pct;
                    if (fields.Length >= 2 && Int32.TryParse(fields[1], out pct) && pct >= 0 && pct <= 100)
                        Notify(Status, "Распознавание · " + pct + "%");
                    break;
                case "turn":
                case "segment":
                    long start, end;
                    bool turn = fields[0] == "turn";
                    int speakerId = 0;
                    int body = turn ? 5 : 3;
                    if (fields.Length != body + 1 || !Int64.TryParse(fields[1], out start) || !Int64.TryParse(fields[2], out end)
                        || start < 0 || start > end || String.IsNullOrWhiteSpace(fields[body])
                        || (turn && (!Int32.TryParse(fields[3], out speakerId) || speakerId <= 0)))
                        throw new InvalidDataException("Некорректный фрагмент расшифровки.");
                    string speaker = turn ? fields[4].Trim() : "";
                    if (turn && speaker.Length == 0) speaker = Anonymous + speakerId;
                    var cue = new Cue { StartMs = start, EndMs = end, Text = fields[body].Trim(),
                                        SpeakerId = speakerId, Speaker = speaker };
                    output.Write(cue);
                    Notify(Segment, cue.Copy());
                    break;
                case "error":
                    throw new InvalidOperationException(fields.Length > 1 ? fields[1] : "Ошибка распознавания.");
            }
        }

        // Emit each final segment immediately. A failed pass never replaces a
        // previous transcript. The TXT file doubles as a recoverable draft.
        sealed class Sidecars
        {
            readonly string text, srt, tempSrt, names, tempNames;
            public IList<Cue> RenamedRows { get; private set; }
            public int UnmatchedNames { get; private set; }
            bool publishNames;
            public readonly string TempText;
            readonly CueHistory history = new CueHistory();
            StreamWriter words;
            public int Count { get { return history.Rows.Count; } }

            public Sidecars(string wave)
            {
                text = TextPath(wave);
                srt = SubtitlePath(wave);
                names = NamesPath(wave);
                string prefix = Path.ChangeExtension(wave, Guid.NewGuid().ToString("N").Substring(0, 10) + ".partial");
                TempText = prefix + ".txt";
                tempSrt = prefix + ".srt";
                tempNames = prefix + ".tsv";
            }

            public void CheckDestination()
            {
                if (!File.Exists(text) && !File.Exists(srt)) return;
                if (File.Exists(text))
                {
                    using (var input = new StreamReader(text, Utf8))
                        if (input.ReadLine() == Header) return;
                }
                throw new IOException("Рядом с записью уже есть другой файл с таким именем. Переименуйте его перед расшифровкой.");
            }

            static StreamWriter Create(string path)
            {
                return new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), Utf8);
            }

            public void Write(Cue cue)
            {
                if (words == null)
                {
                    words = Create(TempText);
                    words.WriteLine(Header);
                    words.WriteLine();
                }
                history.Add(cue);
                WriteText(words, cue);
                words.Flush();
            }

            static void WriteText(StreamWriter output, Cue cue)
            {
                output.WriteLine("[{0}] {1}", TimeSpan.FromMilliseconds(cue.StartMs).ToString(@"hh\:mm\:ss"), cue.DisplayText);
            }

            public void Prepare()
            {
                words.Dispose();
                var previous = !File.Exists(names) && File.Exists(srt)
                    ? ParseSubtitles(File.ReadAllLines(srt, Utf8), null) : new List<Cue>();
                var savedNames = SpeakerNames.Load(names, previous);
                if (savedNames.Match(history.Rows)) RenamedRows = history.Rows;
                UnmatchedNames = savedNames.Unmatched;
                PrepareNames(savedNames, history.Rows);
                if (history.Revision != 0 || RenamedRows != null)
                {
                    // Don't truncate the recoverable draft during a rewrite.
                    string revised = TempText + ".new";
                    try
                    {
                        using (var output = Create(revised))
                        {
                            output.WriteLine(Header);
                            output.WriteLine();
                            foreach (var cue in history.Rows) WriteText(output, cue);
                        }
                        File.Replace(revised, TempText, null);
                    }
                    finally { Discard(revised); }
                }
                using (var subtitles = Create(tempSrt))
                {
                    int index = 0;
                    foreach (var cue in history.Rows)
                    {
                        subtitles.WriteLine(++index);
                        subtitles.WriteLine("{0} --> {1}",
                            TimeSpan.FromMilliseconds(cue.StartMs).ToString(@"hh\:mm\:ss\,fff"),
                            TimeSpan.FromMilliseconds(cue.EndMs).ToString(@"hh\:mm\:ss\,fff"));
                        if (cue.Speaker.Length != 0) subtitles.WriteLine(cue.Speaker + ":");
                        subtitles.WriteLine(cue.Text);
                        subtitles.WriteLine();
                    }
                }
            }

            void PrepareNames(SpeakerNames map, IList<Cue> rows)
            {
                if (!map.Needed(rows) && !File.Exists(names)) return;
                using (var output = Create(tempNames)) map.Write(output, rows);
                publishNames = true;
            }

            public void PrepareRename(IList<Cue> rows, int id, string name)
            {
                const string changed = "Расшифровка изменилась на диске. Откройте её заново и проверьте подписи.";
                var labels = new List<int>();
                var lines = File.ReadAllLines(srt, Utf8);
                var saved = ParseSubtitles(lines, labels);
                var savedNames = SpeakerNames.Load(names, saved);
                savedNames.Rename(rows, id, name);
                var plain = File.Exists(text) ? File.ReadAllLines(text, Utf8) : null;
                if (saved.Count != rows.Count || (plain != null && (plain.Length < rows.Count + 2 || plain[0] != Header)))
                    throw new IOException(changed);
                // Patch only label positions. Keep manual corrections to the
                // words in TXT and the original line breaks within SRT cues.
                for (int i = 0; i < saved.Count; ++i)
                {
                    var cue = saved[i];
                    var row = rows[i];
                    if (cue.StartMs != row.StartMs || cue.EndMs != row.EndMs ||
                        cue.Text != row.Text || cue.Speaker != row.Speaker)
                        throw new IOException(changed);
                    if (row.SpeakerId != id) continue;
                    if (labels[i] < 0) throw new IOException(changed);
                    lines[labels[i]] = name + ":";
                    if (plain != null)
                    {
                        string stamp = "[" + TimeSpan.FromMilliseconds(cue.StartMs).ToString(@"hh\:mm\:ss") + "] ";
                        string prefix = stamp + cue.Speaker + ":";
                        if (!plain[i + 2].StartsWith(prefix, StringComparison.Ordinal)) throw new IOException(changed);
                        plain[i + 2] = stamp + name + ":" + plain[i + 2].Substring(prefix.Length);
                    }
                    cue.Speaker = name;
                }
                PrepareNames(savedNames, saved);
                using (var subtitles = Create(tempSrt))
                    foreach (string line in lines) subtitles.WriteLine(line);
                words = Create(TempText);
                using (words)
                {
                    if (plain != null)
                    {
                        foreach (string line in plain) words.WriteLine(line);
                    }
                    else
                    {
                        words.WriteLine(Header);
                        words.WriteLine();
                        foreach (var cue in saved) WriteText(words, cue);
                    }
                }
            }

            public void Publish(bool rename = false)
            {
                if (!rename || File.Exists(text)) CheckDestination();
                // Publish TXT last so it remains a recoverable draft on error.
                // Roll back both the subtitles and the name map if any file is locked.
                string[] pending = publishNames ? new[] { tempSrt, tempNames, TempText } : new[] { tempSrt, TempText };
                string[] final = publishNames ? new[] { srt, names, text } : new[] { srt, text };
                int done = 0;
                try
                {
                    for (; done < pending.Length; ++done)
                    {
                        if (File.Exists(final[done])) File.Replace(pending[done], final[done], pending[done] + ".old");
                        else File.Move(pending[done], final[done]);
                    }
                }
                catch
                {
                    while (--done >= 0)
                    {
                        string backup = pending[done] + ".old";
                        if (File.Exists(backup)) File.Replace(backup, final[done], null);
                        else File.Move(final[done], pending[done]);
                    }
                    throw;
                }
                foreach (string path in pending) Discard(path + ".old");
            }

            static void Discard(string path)
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            public void Close(bool cancel)
            {
                if (words != null)
                {
                    try { words.Dispose(); } catch (IOException) { }
                    if (cancel || Count == 0) Discard(TempText);
                }
                Discard(tempSrt);
                Discard(tempNames);
            }
        }
    }
}
