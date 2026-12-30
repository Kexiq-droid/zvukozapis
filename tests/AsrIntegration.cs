using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MeetingAudio
{
    // Real offline model, simulated capture of generated speech.
    static class AsrIntegration
    {
        static Window window;
        static T Home<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
        static T Library<T>(string name) where T : FrameworkElement { return (T)((FrameworkElement)window.Content).FindName(name); }
        static void Click(Button b)
        {
            if (!b.IsEnabled || b.Visibility == Visibility.Collapsed) throw new Exception("Unavailable " + b.Name);
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        static void Wait(Func<bool> done, string operation)
        {
            var timeout = Stopwatch.StartNew();
            while (!done())
            {
                if (timeout.Elapsed.TotalSeconds > 35)
                    throw new Exception("Timeout " + operation + ": " + Home<TextBlock>("LiveState").Text);
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                Thread.Sleep(10);
            }
        }
        static void Shot(string name)
        {
            var root = (FrameworkElement)window.Content;
            var area = new Rect(0,0,626,845);
            root.Measure(area.Size);
            root.Arrange(area);
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap(626,845,96,96,PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var d = drawing.RenderOpen())
            {
                d.DrawRectangle(window.Background,null,area);
                d.DrawRectangle(new VisualBrush(root) { ViewboxUnits=BrushMappingMode.Absolute, Viewbox=area },null,area);
            }
            bmp.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var file = File.Create(Path.Combine("build",name + ".png"))) png.Save(file);
        }

        static void Verify(string wav)
        {
            var rows = Transcription.Read(wav);
            string words = File.ReadAllText(Transcription.TextPath(wav));
            Console.WriteLine(words);
            if (rows.Count < 2 || !words.Contains("понедельник") || !words.Contains("свидания"))
                throw new Exception("Missing Russian transcript");
            if (rows.Any(r => r.Speaker != "Собеседник 1") || !words.Contains("Собеседник 1:"))
                throw new Exception("A single voice should retain one anonymous label");
            for (int i = 1; i < rows.Count; ++i)
                if (rows[i].StartMs < rows[i - 1].EndMs) throw new Exception("Overlapping cues");
        }

        static void CheckSilent(string path)
        {
            var selected = Library<ListBox>("TrackList").SelectedItem as AudioTrack;
            if (selected == null || selected.FilePath != path || selected.Playing ||
                Library<TextBlock>("PlaybackState").Text == "Воспроизведение" || Library<Slider>("Seek").Value != 0)
                throw new Exception("Retake changed the selection, started playback or moved the player");
        }

        static void VerifyManualNames(string path)
        {
            CheckSilent(path);
            var expected = new[] { "Анна Петрова", "Андрей", "Ирина Серова", "Анна Петрова", "Андрей", "Ирина Серова" };
            var ui = Library<ListBox>("CueList").Items.Cast<CueRow>().ToArray();
            var saved = Transcription.Read(path);
            var txt = File.ReadAllLines(Transcription.TextPath(path)).Skip(2).ToArray();
            if (!ui.Select(row => row.Speaker).SequenceEqual(expected) ||
                !saved.Select(row => row.Speaker).SequenceEqual(expected) ||
                !ui.Select(row => row.Text).SequenceEqual(saved.Select(row => row.Text)) ||
                txt.Length != expected.Length || txt.Where((line, i) => !line.EndsWith("] " + saved[i].DisplayText)).Any() ||
                !saved[3].Text.Contains("Меня зовут Анна,"))
                throw new Exception("Manual names or original speech changed in the UI, TXT or SRT");
        }

        static void CheckRetake(string path)
        {
            var list = Library<ListBox>("CueList");
            list.ScrollIntoView(list.Items[2]);
            list.UpdateLayout();
            Click(RowControl(list.ItemContainerGenerator.ContainerFromIndex(2), "RenameSpeaker"));
            if (Library<TextBox>("SpeakerName").Text != "Собеседник 3")
                throw new Exception("Wrong anonymous voice selected");
            Library<TextBox>("SpeakerName").Text = "Ирина Серова";
            Click(Library<Button>("SaveSpeaker"));
            VerifyManualNames(path);

            var confirm = LibraryView.ConfirmRetake;
            int confirmations = 0;
            try
            {
                LibraryView.ConfirmRetake = owner => { ++confirmations; return true; };
                Click(Library<Button>("RetryText"));
            }
            finally { LibraryView.ConfirmRetake = confirm; }
            if (confirmations != 1 || Library<Button>("CancelText").Visibility != Visibility.Visible)
                throw new Exception("Retry did not start a fresh recognition job");
            VerifyManualNames(path);
            if (list.Items.Cast<CueRow>().Any(row => row.CanRename))
                throw new Exception("Saved transcript still editable during retake");
            Wait(() =>
            {
                CheckSilent(path);
                return Library<Button>("CancelText").Visibility != Visibility.Visible;
            }, "repeat recognition of the three voices");
            // A failed job could leave the previous pair on disk. Check the
            // job result and the newly populated list before reopening it.
            if (Convert.ToString(Library<Button>("RetryText").Content) != "Заново" ||
                Library<Button>("OpenText").Visibility != Visibility.Visible)
                throw new Exception("Retake failed: " + Library<TextBlock>("TranscriptState").Text);
            VerifyManualNames(path);
            if (list.Items.Cast<CueRow>().Any(row => !row.CanRename))
                throw new Exception("Retake names cannot be edited again");

            Click(Library<Button>("LibraryBack"));
            Click(Home<Button>("Folder"));
            Library<Slider>("Volume").Value = 0;
            var page = (FrameworkElement)window.Content;
            page.Measure(new Size(626, 845));
            page.Arrange(new Rect(0, 0, 626, 845));
            page.UpdateLayout();
            var tracks = Library<ListBox>("TrackList");
            int index = tracks.Items.Cast<AudioTrack>().ToList().FindIndex(t => t.FilePath == path);
            if (index < 0) throw new Exception("Missing fixture after reopening the library");
            tracks.ScrollIntoView(tracks.Items[index]);
            tracks.UpdateLayout();
            Click(RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(index), "RowTranscript"));
            Wait(() =>
            {
                CheckSilent(path);
                return Library<Button>("PlayPause").IsEnabled;
            }, "reopening the retake");
            VerifyManualNames(path);
            Console.WriteLine("PASS retake and reopen preserve named and anonymous speaker edits, UI, TXT, SRT and silence");
        }

        static void CheckDialog(string folder)
        {
            // Optional local fixtures: the same six utterances with 800/80 ms pauses.
            if (!File.Exists("build/dialog.wav") || !File.Exists("build/dialog-fast.wav")) return;
            var labels = new[] { "Анна", "Андрей", "Собеседник 3", "Анна", "Андрей", "Собеседник 3" };
            foreach (bool live in new[] { false, true })
            {
                string path;
                var existing = Directory.GetFiles(folder, "*.wav");
                if (live)
                {
                    Wasapi.VoiceOffset = 44;
                    Wasapi.TestVoice = File.ReadAllBytes("build/dialog.wav");
                    Click(Home<Button>("MainAction"));
                    Wait(() => Wasapi.VoiceOffset >= Wasapi.TestVoice.Length, "three-voice stream");
                    Click(Home<Button>("MainAction"));
                    Wait(() => Home<Button>("FullText").Visibility == Visibility.Visible, "finish dialogue");
                    path = Directory.GetFiles(folder, "*.wav").Except(existing).Single();
                    if (!Home<TextBox>("LiveText").Text.Contains("Анна:"))
                        throw new Exception("Live preview did not label the speaker");
                    Click(Home<Button>("FullText"));
                }
                else
                {
                    path = Path.Combine(folder, "Обсуждение проекта.wav");
                    File.Copy("build/dialog-fast.wav", path);
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
                    Click(Home<Button>("Folder"));
                    Shot("dialog-list");
                    Click(RowControl(Library<ListBox>("TrackList").ItemContainerGenerator.ContainerFromIndex(0), "RowTranscript"));
                }
                Library<Slider>("Volume").Value = 0;
                Wait(() => Library<Button>("OpenText").Visibility == Visibility.Visible, "dialogue transcript");
                var list = Library<ListBox>("CueList");
                var rows = Transcription.Read(path);
                var lines = File.ReadAllLines(Transcription.TextPath(path)).Skip(2).ToArray();
                if (!list.Items.Cast<CueRow>().Select(row => row.Speaker).SequenceEqual(labels) ||
                    !rows.Select(row => row.Speaker).SequenceEqual(labels) || lines.Length != labels.Length ||
                    lines.Where((line, i) => !line.EndsWith(rows[i].DisplayText)).Any())
                    throw new Exception("Wrong speaker in UI, saved SRT or TXT");
                if (Library<TextBlock>("PlaybackState").Text == "Воспроизведение")
                    throw new Exception("Opened dialogue with playback");
                Shot(live ? "dialog-live" : "dialog-file");
                Console.WriteLine("PASS 3 speakers + retrospective name in " + (live ? "live" : "file") + " UI, TXT and SRT");
                var nameButton = RowControl(list.ItemContainerGenerator.ContainerFromIndex(0), "RenameSpeaker");
                Click(nameButton);
                Library<TextBox>("SpeakerName").Text = "Анна Петрова";
                Click(Library<Button>("SaveSpeaker"));
                var renamed = Transcription.Read(path);
                if (renamed.Count != 6 || renamed[0].Speaker != "Анна Петрова" || renamed[3].Speaker != "Анна Петрова" ||
                    renamed[1].Speaker != "Андрей" || !renamed[3].Text.Contains("Меня зовут Анна,"))
                    throw new Exception("Renaming auto-detected speaker changed wrong fields");
                if (!live) CheckRetake(path);
                Click(Library<Button>("LibraryBack"));
                if (live && !Home<TextBox>("LiveText").Text.Contains("Анна Петрова:"))
                    throw new Exception("The main window still shows the old speaker name");
                Console.WriteLine("PASS manual name overrides recognition without editing the spoken words");
            }
        }
        static Button RowControl(DependencyObject node, string name = null)
        {
            if (node == null) return null;
            var button = node as Button;
            if (button != null && (name == null || button.Name == name)) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); ++i)
            {
                var match = RowControl(VisualTreeHelper.GetChild(node, i), name);
                if (match != null) return match;
            }
            return null;
        }

        [STAThread]
        public static int Main()
        {
            var app = new Application();
            string folder = Path.GetFullPath(Path.Combine("build","Speech-" + Guid.NewGuid().ToString("N")));
            string sample = Path.GetFullPath("build/Проверка речи.wav");
            try
            {
                Wasapi.TestVoice = File.ReadAllBytes(sample);
                window = new RecorderView(folder).Window;
                Home<ComboBox>("Mic").SelectedIndex = 1;
                Home<CheckBox>("LiveToggle").IsChecked = true;
                var button = Home<Button>("MainAction");
                var timer = Stopwatch.StartNew();
                Click(button);
                Wait(() => Home<TextBox>("LiveText").Text.Length > 0, "live preview");
                Console.WriteLine("PASS first live text at " + timer.Elapsed.TotalSeconds + "s: " + Home<TextBox>("LiveText").Text);
                Wait(() => Wasapi.VoiceOffset >= Wasapi.TestVoice.Length, "sample stream");
                Shot("live");
                Click(button);
                Wait(() => Home<Button>("FullText").Visibility == Visibility.Visible, "finish live");
                string recorded = Directory.GetFiles(folder, "*.wav").Single();
                Verify(recorded);
                Click(Home<Button>("FullText"));
                Library<Slider>("Volume").Value = 0;
                Wait(() => Library<ListBox>("CueList").Items.Count >= 3 && Library<Button>("PlayPause").IsEnabled, "read saved timeline");
                Shot("transcript");
                var cues = Library<ListBox>("CueList");
                Click(RowControl(cues.ItemContainerGenerator.ContainerFromIndex(2)));
                if (Library<TextBlock>("PlaybackState").Text != "Готово" || Library<Slider>("Seek").Value < 6 || cues.SelectedIndex != 2)
                    throw new Exception("Selecting a cue must seek without playing");
                Click(Library<Button>("PlayPause"));
                Wait(() => Library<TextBlock>("PlaybackState").Text == "Воспроизведение" && Library<Slider>("Seek").Value >= 6, "play from cue");
                Click(Library<Button>("PlayPause"));
                Console.WriteLine("Seek position " + Library<Slider>("Seek").Value + "s, row " + (cues.SelectedIndex + 1));
                if (cues.SelectedIndex != 2) throw new Exception("Wrong cue after seek");
                Click(RowControl(cues.ItemContainerGenerator.ContainerFromIndex(1)));
                if (Library<TextBlock>("PlaybackState").Text != "На паузе" || cues.SelectedIndex != 1)
                    throw new Exception("Selecting a cue resumed paused audio");
                Console.WriteLine("PASS cue selection waits for Play and respects pause");
                Shot("transcript");
                Click(Library<Button>("LibraryBack"));
                var offline = Path.Combine(folder,"Повторная проверка.wav");
                File.Copy(sample,offline);
                File.SetLastWriteTimeUtc(offline,DateTime.UtcNow.AddSeconds(10));
                Click(Home<Button>("Folder"));
                Library<Slider>("Volume").Value = 0;
                Shot("saved-meetings");
                Click(RowControl(Library<ListBox>("TrackList").ItemContainerGenerator.ContainerFromIndex(0), "RowTranscript"));
                Wait(() => Library<Button>("OpenText").Visibility == Visibility.Visible, "file transcript");
                Verify(offline);
                Console.WriteLine("PASS live and file through UI");
                Click(Library<Button>("LibraryBack"));
                CheckDialog(folder);
                window.Close();
                foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
                Directory.Delete(folder);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { app.Shutdown(); }
        }
    }
}
