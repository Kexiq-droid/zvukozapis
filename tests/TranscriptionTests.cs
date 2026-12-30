using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace MeetingAudio
{
    // The test executable doubles as a UTF-8 worker, so these checks require
    // neither the Python environment nor access to any recording devices.
    internal static class TranscriptionTests
    {
        static int Simulate(string mode)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.WriteLine("ready");
            if (mode == "empty") { Console.WriteLine("done"); return 0; }
            if (mode == "reordered")
            {
                Console.WriteLine("turn\t980\t1200\t2\tМария\tУточнение.");
                Console.WriteLine("turn\t1200\t1520\t2\tМария\tНовый вопрос.");
                Console.WriteLine("turn\t1680\t2480\t1\tОльга\tВторой голос.");
                Console.WriteLine("turn\t3110\t3790\t2\tМария\tМеня зовут Мария.");
                Console.WriteLine("turn\t3990\t4370\t1\tОльга\tОтвет.");
                Console.WriteLine("turn\t4990\t5150\t2\tМария\tИтог.");
                Console.WriteLine("done");
                return 0;
            }
            if (mode.StartsWith("turns"))
            {
                Console.WriteLine("turn\t1002\t1500\t1\t\tПервый вопрос.");
                Console.WriteLine("turn\t1700\t2500\t2\tБорис\tОтвет: да.");
                Console.WriteLine("turn\t3100\t3750\t1\tМария\tМеня зовут Мария.");
                Console.WriteLine("turn\t4000\t4350\t2\t\tЕщё ответ.");
                Console.WriteLine("turn\t5000\t5100\t1\tМария\tСпасибо.");
                Console.WriteLine("segment\t5400\t5600\tИтог:");
                Console.Out.Flush();
                if (mode == "turns-cancel") { Console.ReadLine(); return 2; }
                if (mode == "turns-fail") { Console.WriteLine("error\tСбой разделения"); return 1; }
                Console.WriteLine("done");
                return 0;
            }
            if (mode == "plain") Console.WriteLine("plain");
            Console.WriteLine("partial\t1002\tПромежуточный текст");
            Console.WriteLine("segment\t1002\t4500\tПривет, мир!");
            Console.WriteLine("progress\t78");
            Console.Out.Flush();
            if (mode == "error") { Console.WriteLine("error\tСбой проверки"); return 1; }
            if (mode == "crash") { Console.Error.WriteLine("Тестовая ошибка"); return 2; }
            if (mode == "live" && Console.ReadLine() != "finish") return 3;
            Console.WriteLine("segment\t3600123\t3608901\t" + (mode == "live" ? "В эфире." : "Конец встречи."));
            Console.WriteLine("done");
            return 0;
        }

        static void Check(bool success, string message)
        {
            if (!success) throw new InvalidOperationException(message);
        }

        static string Exercise(string file, string mode, string action)
        {
            var owner = Dispatcher.CurrentDispatcher;
            int segments = 0, completions = 0;
            bool sawPartial = false, sawProgress = false;
            string error = null;
            var task = mode == "python"
                ? new Transcription(file, action == "finish-early")
                : new Transcription(file, mode == "live", Assembly.GetExecutingAssembly().Location, mode);
            task.Status += delegate(string value)
            {
                Check(owner.CheckAccess(), "Status off dispatcher");
                if (value.Contains("78%")) sawProgress = true;
            };
            task.Partial += delegate(string text)
            {
                Check(owner.CheckAccess() && text == "Промежуточный текст", "Invalid partial");
                sawPartial = true;
            };
            task.Segment += delegate(Cue cue)
            {
                Check(owner.CheckAccess() && sawPartial, "Invalid cue order");
                if (segments++ == 0) Check(cue.StartMs == 1002 && cue.Text == "Привет, мир!", "Bad first cue");
                if (action == "cancel") task.Cancel();
                if (action == "finish") task.Finish();
            };
            task.Completed += delegate(string value)
            {
                Check(owner.CheckAccess(), "Completion off dispatcher");
                error = value;
                ++completions;
            };
            task.Start();
            if (action == "cancel-early") task.Cancel();
            if (action == "finish-early") { task.Finish(); task.Finish(); }
            var timer = Stopwatch.StartNew();
            while (completions == 0 && timer.ElapsedMilliseconds < (mode == "python" ? 90000 : 8000))
            {
                owner.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                Thread.Sleep(8);
            }
            if (completions == 0) task.Cancel();
            Check(completions == 1, "Completion timeout for " + action);
            if (error == null) Check(sawProgress && segments == 2, "Missing notifications");
            return error;
        }

        static CaptionJob CaptionsRun(string file, string mode)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var captions = new Captions();
            int seen = 0;
            captions.Changed += delegate(CaptionJob item)
            {
                Check(dispatcher.CheckAccess(), "Speaker change off dispatcher");
                if (item.Cues.Count == seen || mode == "plain" || mode == "reordered") return;
                Check(item.Cues.Count == ++seen, "Missing cue event");
                var first = item.Cues[0];
                Check(first.SpeakerId == 1 && first.Text == "Первый вопрос." &&
                      first.Speaker == (seen < 3 ? "Собеседник 1" : "Мария"), "Wrong first speaker");
                if (seen >= 2)
                    Check(item.Cues[1].SpeakerId == 2 &&
                          item.Cues[1].Speaker == (seen < 4 ? "Борис" : "Собеседник 2"),
                          "Name conflict did not withdraw a previous name");
                Check(item.SpeakerRevision == (seen < 3 ? 0 : seen == 3 ? 1 : 2), "Wrong revision");
                if (seen == 6 && mode == "turns-cancel") captions.Cancel(item);
            };
            var worker = new Transcription(file, false, Assembly.GetExecutingAssembly().Location, mode);
            var job = captions.Start(worker);
            var timer = Stopwatch.StartNew();
            while (!job.Done && timer.ElapsedMilliseconds < 8000)
            {
                dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                Thread.Sleep(8);
            }
            if (!job.Done) captions.Cancel(job);
            Check(job.Done && !captions.Busy, "Caption job timed out");
            Check(mode == "plain" || mode == "reordered" || seen == 6, "Missing speaker updates");
            return job;
        }

        static void Speakers(string file)
        {
            string text = Transcription.TextPath(file), srt = Transcription.SubtitlePath(file);
            var run = CaptionsRun(file, "turns");
            Check(!run.Failed && run.Cues[0].DisplayText == "Мария: Первый вопрос." &&
                  run.Cues[1].DisplayText == "Собеседник 2: Ответ: да.", "UI labels");
            string words = File.ReadAllText(text), subs = File.ReadAllText(srt);
            Check(words.Contains("[00:00:01] Мария: Первый вопрос.") &&
                  words.Contains("[00:00:01] Собеседник 2: Ответ: да.") &&
                  !words.Contains("Борис") && !words.Contains("Собеседник 1"), "Stale TXT labels");
            Check(subs.Contains("Мария:\r\nПервый вопрос.") && subs.Contains("Собеседник 2:\r\nОтвет: да.") &&
                  !subs.Contains("Борис") && !subs.Contains("Собеседник 1"), "Stale SRT labels");
            var loaded = Transcription.Read(file);
            Check(loaded.Count == 6, "Incorrect round trip cue count");
            for (int i = 0; i < loaded.Count; ++i)
                Check(loaded[i].SpeakerId == run.Cues[i].SpeakerId && loaded[i].Speaker == run.Cues[i].Speaker &&
                      loaded[i].Text == run.Cues[i].Text && loaded[i].DisplayText == run.Cues[i].DisplayText,
                      "Speaker round trip failed at cue " + i);
            Check(loaded[5].SpeakerId == 0 && loaded[5].DisplayText == "Итог:", "Misread legacy colon");
            Console.WriteLine("PASS speaker rename, withdrawal, dispatcher revisions, mixed SRT round trip");

            var collision = new CueHistory();
            collision.Add(new Cue { SpeakerId = 1, Speaker = "Анна" });
            collision.Add(new Cue { SpeakerId = 2, Speaker = "Анна" });
            collision.Add(new Cue { SpeakerId = 2, Speaker = "Анна" });
            Check(collision.Rows[0].Speaker != collision.Rows[1].Speaker &&
                  collision.Rows[1].Speaker == collision.Rows[2].Speaker, "Two speakers with equal first names merged");
            string names = Transcription.NamesPath(file);
            string automatic = File.ReadAllText(names);
            bool blocked = false;
            using (var locked = File.Open(text, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { Transcription.RenameSpeaker(file, loaded, 1, "Мария С."); }
                catch (IOException) { blocked = true; }
            }
            Check(blocked && File.ReadAllText(names) == automatic && loaded[0].Speaker == "Мария" && File.ReadAllText(text) == words &&
                  File.ReadAllText(srt) == subs, "Failed rename must leave the visible rows and both files intact");
            File.WriteAllText(text, words.Replace("Первый вопрос.", "Первый вопрос с правкой."));
            Transcription.RenameSpeaker(file, loaded, 1, "  Мария С.  ");
            Check(File.ReadAllText(text).Contains("Мария С.: Первый вопрос с правкой.") &&
                  loaded[0].Speaker == "Мария С." && Transcription.Read(file)[2].Text == "Меня зовут Мария.",
                  "Renaming a known speaker lost an edit or changed words");
            Transcription.RenameSpeaker(file, loaded, 1, "Маша");
            Check(Transcription.Read(file)[4].Speaker == "Маша", "Second manual rename failed");
            blocked = false;
            try { Transcription.RenameSpeaker(file, run.Cues, 1, "Старый текст"); }
            catch (IOException) { blocked = true; }
            Check(blocked && Transcription.Read(file)[0].Speaker == "Маша", "Stale transcript replaced a later edit");
            Console.WriteLine("PASS manual rename, duplicate names, lock rollback, external TXT edits and stale SRT");

            string originalNames = File.ReadAllText(names);
            var fallback = CaptionsRun(file, "plain");
            Check(!fallback.Failed && fallback.Message.StartsWith("Текст готов без разделения голосов") &&
                  fallback.Worker.UnmatchedNames == 1 && File.ReadAllText(names) == originalNames &&
                  fallback.SpeakerRevision == 0 && fallback.Cues[0].Speaker == "" &&
                  fallback.Cues[0].DisplayText == "Привет, мир!", "Missing plain fallback");
            string originalText = File.ReadAllText(text), originalSrt = File.ReadAllText(srt);
            Check(CaptionsRun(file, "turns-cancel").Message.Contains("отменена"), "Speaker cancellation");
            Check(CaptionsRun(file, "turns-fail").Failed, "Failed speaker pass accepted");
            // Hold the existing TXT open without delete sharing. Publishing
            // the new SRT succeeds first, so TXT replacement must roll it back.
            using (var locked = File.Open(text, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(CaptionsRun(file, "turns").Failed, "Locked transcript overwritten");
            Check(File.ReadAllText(text) == originalText && File.ReadAllText(srt) == originalSrt &&
                  File.ReadAllText(names) == originalNames,
                  "Partial retake overwrote a saved transcript");
            var next = CaptionsRun(file, "reordered");
            Check(!next.Failed && next.Worker.UnmatchedNames == 0 && next.Cues[0].Speaker == "Маша" &&
                  next.Cues[1].Speaker == "Маша" && next.Cues[2].Speaker == "Ольга" &&
                  next.Cues[3].Speaker == "Маша" && next.Cues[5].Speaker == "Маша" &&
                  Transcription.Read(file)[0].Speaker == "Маша" &&
                  File.ReadAllText(text).Contains("Маша: Новый вопрос."), "Lost name after renumbering and splitting turns");
            var edited = Transcription.Read(file);
            Transcription.RenameSpeaker(file, edited, edited[0].SpeakerId, "Мария Волкова");
            next = CaptionsRun(file, "reordered");
            Check(!next.Failed && next.Cues[5].Speaker == "Мария Волкова" &&
                  !File.ReadAllText(names).Contains("Маша"), "Previous manual name resurfaced");
            // Simulate a transcript edited in a version without a names file.
            File.Delete(names);
            next = CaptionsRun(file, "reordered");
            Check(!next.Failed && next.Cues[0].Speaker == "Мария Волкова" && File.Exists(names),
                  "Legacy name not recovered from subtitle timings");
            Console.WriteLine("PASS manual names after missing diarization, swapped IDs, shifted timestamps, second edit and legacy import");
            var folder = Path.GetDirectoryName(file);
            Check(Directory.GetFiles(folder, "*.new").Length == 0 &&
                  Directory.GetFiles(folder, "*.old").Length == 0 &&
                  Directory.GetFiles(folder, "*.partial.srt").Length == 0, "Leftover temporary files");
            Console.WriteLine("PASS plain fallback, speaker cancellation and transactional retake");
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length != 0 && args[0] != "--model-check") return Simulate(args[0]);
            string root = Path.Combine(Path.GetTempPath(), "Transcript-" + Guid.NewGuid().ToString("N"));
            string file = Path.Combine(root, "Встреча №1.wav");
            string text = Transcription.TextPath(file), srt = Transcription.SubtitlePath(file);
            try
            {
                Directory.CreateDirectory(root);
                if (args.Length != 0)
                {
                    // Exercise both pipes with a real interpreter. Only digital silence.
                    using (var wav = new BinaryWriter(File.Create(file)))
                    {
                        wav.Write(0x46464952); wav.Write(96036); wav.Write(0x45564157);
                        wav.Write(0x20746d66); wav.Write(16); wav.Write((short)1);
                        wav.Write((short)1); wav.Write(48000); wav.Write(96000);
                        wav.Write((short)2); wav.Write((short)16); wav.Write(0x61746164);
                        wav.Write(96000); wav.Write(new byte[96000]);
                    }
                    foreach (var action in new[] { "", "finish-early" })
                    {
                        string error = Exercise(file, "python", action);
                        Check(error == "Речь не обнаружена.", "Python check: " + error);
                    }
                    Console.WriteLine("PASS Python UTF-8 paths, offline and live silence");
                    return 0;
                }
                File.WriteAllText(file, "synthetic");
                File.WriteAllText(text, "Сторонний документ");
                Check(Exercise(file, "offline", "") != null && File.ReadAllText(text) == "Сторонний документ",
                    "Unrelated text overwritten");
                File.Delete(text);
                Check(Exercise(file, "offline", "") == null, "Offline run failed");
                Check(File.ReadAllText(text).Contains("[00:00:01] Привет, мир!"), "Missing plain text");
                Check(File.ReadAllText(srt).Contains("01:00:00,123 --> 01:00:08,901"), "Bad SRT timestamp");
                var cues = Transcription.Read(file);
                Check(cues.Count == 2 && cues[1].StartMs == 3600123 && cues[1].EndMs == 3608901 &&
                      cues[1].Text == "Конец встречи.", "Cannot read SRT");
                Console.WriteLine("PASS transcript UTF-8, timecodes and collision handling");
                Check(Exercise(file, "live", "finish-early") == null, "Early finish race");
                Check(Exercise(file, "live", "finish") == null, "Live finish failed");
                string finalText = File.ReadAllText(text), finalSrt = File.ReadAllText(srt);
                Check(finalText.Contains("В эфире.") && !finalText.Contains("Конец встречи."), "Retake failed");
                Console.WriteLine("PASS live and early finish, successful retake");
                Check(Exercise(file, "live", "cancel-early").Contains("отменена"), "Early cancel race");
                Check(Exercise(file, "live", "cancel").Contains("отменена"), "Late cancel failed");
                Check(Exercise(file, "empty", "") == "Речь не обнаружена.", "Silence handling failed");
                Check(Directory.GetFiles(root).Length == 3, "Draft left after cancellation");
                Check(Exercise(file, "error", "").Contains("Сбой проверки"), "Error was not delivered");
                Check(Exercise(file, "crash", "") != null, "Truncated result accepted");
                Check(Directory.GetFiles(root, "*.partial.txt").Length == 2, "Recoverable draft lost");
                Check(File.ReadAllText(text) == finalText && File.ReadAllText(srt) == finalSrt, "Original was damaged");
                Check(File.ReadAllText(file) == "synthetic", "Audio file changed");
                Console.WriteLine("PASS cancellation, silence and crash recovery");
                Speakers(file);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally
            {
                if (Directory.Exists(root))
                {
                    foreach (string item in Directory.GetFiles(root)) File.Delete(item);
                    Directory.Delete(root);
                }
            }
        }
    }
}
