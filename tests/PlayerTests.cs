using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MeetingAudio
{
    // Exercise the real playback engine off screen with isolated silent files.
    internal static class PlayerTests
    {
        static Window window;
        static RecorderView view;
        static FrameworkElement Page { get { return (FrameworkElement)window.Content; } }
        static T Get<T>(string name) where T : FrameworkElement
        {
            var control = Page.FindName(name) as T;
            if (control == null) throw new Exception("Missing library control: " + name);
            return control;
        }

        static void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
        }

        static void Click(Button button)
        {
            Check(button.IsEnabled && button.Visibility == Visibility.Visible, "Unavailable: " + button.Name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        static void Click(string name) { Click(Get<Button>(name)); }
        static Button RowControl(DependencyObject node, string name = null)
        {
            if (node == null) return null;
            var control = node as Button;
            if (control != null && (name == null || control.Name == name)) return control;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); ++i)
            {
                var button = RowControl(VisualTreeHelper.GetChild(node, i), name);
                if (button != null) return button;
            }
            return null;
        }
        static string Status { get { return Get<TextBlock>("PlaybackState").Text; } }

        static MediaPlayer CurrentPlayer()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var library = typeof(RecorderView).GetField("library", flags).GetValue(view);
            return (MediaPlayer)typeof(LibraryView).GetField("player", flags).GetValue(library);
        }

        static void AssertIdle(ListBox tracks, int expected, string action)
        {
            // A MediaOpened callback can run after selection and start audio
            // without moving the UI slider. Inspect the media clock too.
            WaitFor(() => tracks.SelectedIndex == expected && Status == "Готово", action);
            var watch = Stopwatch.StartNew();
            do
            {
                Pump();
                var media = CurrentPlayer();
                Check(tracks.SelectedIndex == expected && Status == "Готово" &&
                      Get<Slider>("Seek").Value == 0 && !((AudioTrack)tracks.SelectedItem).Playing,
                      action + " started playback or changed selection");
                Check(media == null || media.Position.TotalMilliseconds < 100,
                      action + " advanced the WPF media clock");
            } while (watch.ElapsedMilliseconds < 550);
        }

        static void AssertPausedAt(ListBox tracks, double seconds, string action)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                Pump();
                Check(Status == "На паузе" && !((AudioTrack)tracks.SelectedItem).Playing &&
                      Math.Abs(Get<Slider>("Seek").Value - seconds) < .3, action + " changed playback");
            } while (watch.ElapsedMilliseconds < 600);
            Check(Math.Abs(CurrentPlayer().Position.TotalSeconds - seconds) < .3,
                  action + " did not pause the actual media clock at the requested position");
        }

        static Button CueButton(ListBox cues, int index, string name)
        {
            cues.ScrollIntoView(cues.Items[index]);
            Page.UpdateLayout();
            var button = RowControl(cues.ItemContainerGenerator.ContainerFromIndex(index), name);
            Check(button != null && button.DataContext == cues.Items[index], "Missing " + name + " on cue " + index);
            return button;
        }

        static void CheckSpeakerRows(ListBox cues, string firstSpeaker)
        {
            Check(cues.Items.Count == 3, "Missing transcript rows");
            string[] labels = { firstSpeaker, "Собеседник 2", firstSpeaker };
            string[] lines = { "Начало.", "Собеседник 1 предложил продолжить.", "Завершение." };
            for (int i = 0; i < labels.Length; ++i)
            {
                var button = CueButton(cues, i, "RenameSpeaker");
                var row = (CueRow)button.DataContext;
                Check(row.Speaker == labels[i] && row.Text == lines[i] &&
                      row.DisplayText == labels[i] + ": " + lines[i], "Incorrect speaker or speech on cue " + i);
                if (button.Content is string)
                    Check(((string)button.Content).Contains(labels[i]), "Stale speaker button on cue " + i);
            }
        }

        static void CheckSpeakerEdit(ListBox tracks, ListBox cues, string wav)
        {
            string srt = Transcription.SubtitlePath(wav), txt = Transcription.TextPath(wav);
            string beforeSrt = File.ReadAllText(srt), beforeTxt = File.ReadAllText(txt);
            var editor = Get<Grid>("SpeakerEditor");
            var input = Get<TextBox>("SpeakerName");
            CheckSpeakerRows(cues, "Собеседник 1");
            Click(CueButton(cues, 0, "RenameSpeaker"));
            Check(editor.Visibility == Visibility.Visible, "Speaker editor did not open");
            Check(input.Text == "Собеседник 1" && Get<TextBlock>("RenameHint").Text.Contains("2"),
                  "Current name or count is missing");
            Snapshot("rename-speaker", 626, 755);
            foreach (string invalid in new[] { "    ", "Собеседник 2" })
            {
                input.Text = invalid;
                Click("SaveSpeaker");
                Check(editor.Visibility == Visibility.Visible && Get<TextBlock>("RenameError").Visibility == Visibility.Visible,
                      "Empty or duplicate name accepted");
            }
            input.Text = "Отменённое имя";
            Click("CancelSpeaker");
            Check(editor.Visibility != Visibility.Visible, "Speaker editor did not close on cancel");
            Check(File.ReadAllText(txt) == beforeTxt && File.ReadAllText(srt) == beforeSrt,
                  "Cancelled edit changed transcript files");
            AssertPausedAt(tracks, 9.5, "Cancelling a speaker edit");
            CheckSpeakerRows(cues, "Собеседник 1");

            // Rename from the later turn while the player is paused at the
            // other voice. The literal words 'Собеседник 1' must not change.
            Click(CueButton(cues, 2, "RenameSpeaker"));
            Check(editor.Visibility == Visibility.Visible, "Speaker editor did not reopen");
            input.Text = "Мария";
            Click("SaveSpeaker");
            WaitFor(() => editor.Visibility != Visibility.Visible, "Saving the speaker name");
            AssertPausedAt(tracks, 9.5, "Renaming a speaker");
            CheckSpeakerRows(cues, "Мария");
            Snapshot("renamed-speaker", 626, 755);
            Check(File.ReadAllText(txt) == beforeTxt.Replace("] Собеседник 1: ", "] Мария: "),
                  "TXT did not preserve timestamps, wording or the second speaker");
            Check(File.ReadAllText(srt) == beforeSrt.Replace("\r\nСобеседник 1:\r\n", "\r\nМария:\r\n"),
                  "SRT did not preserve timestamps, wording or the second speaker");
            Console.WriteLine("PASS speaker edit updates all turns and both files, cancel leaves originals intact");
        }

        static void CheckTranscriptPlayback(ListBox tracks, string wav)
        {
            string srt = Transcription.SubtitlePath(wav);
            string txt = Transcription.TextPath(wav);
            try
            {
                File.WriteAllText(srt, "1\r\n00:00:00,000 --> 00:00:02,000\r\nСобеседник 1:\r\nНачало.\r\n\r\n" +
                                       "2\r\n00:00:09,500 --> 00:00:12,000\r\nСобеседник 2:\r\nСобеседник 1 предложил продолжить.\r\n\r\n" +
                                       "3\r\n00:00:13,025 --> 00:00:15,144\r\nСобеседник 1:\r\nЗавершение.\r\n\r\n");
                File.WriteAllText(txt, "Звукозапись · Расшифровка встречи\r\n\r\n" +
                                       "[00:00:00] Собеседник 1: Начало.\r\n" +
                                       "[00:00:09] Собеседник 2: Собеседник 1 предложил продолжить.\r\n" +
                                       "[00:00:13] Собеседник 1: Завершение.\r\n");
                WaitFor(() => CurrentPlayer().Position.TotalSeconds > .4, "Playing the current track");
                var media = CurrentPlayer();
                var text = RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(0), "RowTranscript");
                double before = media.Position.TotalSeconds;
                Click(text);
                Check(CurrentPlayer() == media && tracks.SelectedIndex == 0, "Opening text reloaded the current WAV");
                AssertPausedAt(tracks, before, "Opening text on the playing row");
                var cues = Get<ListBox>("CueList");
                Page.Measure(new Size(626, 755));
                Page.Arrange(new Rect(0, 0, 626, 755));
                Page.UpdateLayout();
                Check(cues.Items.Count == 3, "Cached transcript not displayed");
                Click("PlayPause");
                WaitFor(() => Status == "Воспроизведение" && media.Position.TotalSeconds > before + .3,
                        "Manual playback from inside transcript");
                Click(CueButton(cues, 1, "SeekCue"));
                Check(cues.SelectedIndex == 1, "Wrong cue selected");
                AssertPausedAt(tracks, 9.5, "Choosing a cue during playback");
                CheckSpeakerEdit(tracks, cues, wav);
                Click("AllTracks");
                Page.UpdateLayout();
                AssertPausedAt(tracks, 9.5, "Returning to the list");

                // Open the same transcript before MediaOpened can honor a
                // pending play click. Opening text must revoke that request.
                tracks.SelectedIndex = 1;
                Click(RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(0), "RowPlay"));
                Click(RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(0), "RowTranscript"));
                AssertIdle(tracks, 0, "Opening text during a pending play request");
                CheckSpeakerRows(Get<ListBox>("CueList"), "Мария");
                Click("AllTracks");
                Console.WriteLine("PASS transcript reopens with renamed speaker, pending play cancelled, cue selection stays silent");
            }
            finally { File.Delete(srt); File.Delete(txt); File.Delete(Transcription.NamesPath(wav)); }
        }

        static void Pump()
        {
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
            Thread.Sleep(10);
        }

        static void WaitFor(Func<bool> done, string description)
        {
            var elapsed = Stopwatch.StartNew();
            while (!done())
            {
                if (elapsed.ElapsedMilliseconds > 8000)
                    throw new TimeoutException(description + " (state " + Status + ", position " + Get<Slider>("Seek").Value + ")");
                Pump();
            }
        }

        static void Snapshot(string name, int width, int height)
        {
            var bounds = new Rect(0, 0, width, height);
            Page.Measure(bounds.Size);
            Page.Arrange(bounds);
            Page.UpdateLayout();
            var visual = new DrawingVisual();
            using (var d = visual.RenderOpen())
            {
                d.DrawRectangle(window.Background, null, bounds);
                d.DrawRectangle(new VisualBrush(Page) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds }, null, bounds);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Create(Path.Combine("build", name + ".png"))) png.Save(output);
        }

        static void Silence(string path, int seconds)
        {
            var data = new byte[Timeline.Rate * 2];
            using (var wave = new WaveFile(path))
                for (int i = 0; i < seconds; ++i) wave.Write(data, Timeline.Rate);
        }

        static void Exercise(string first, string newest)
        {
            var recorder = Page;
            Click((Button)window.FindName("Folder"));
            Check(Page != recorder, "Library did not open inside the recorder");
            Snapshot("library-empty", 626, 634);
            var tracks = Get<ListBox>("TrackList");
            Check(tracks.Items.Count == 0, "Isolated library is not empty");
            Console.WriteLine("PASS empty library");

            Silence(first, 30);
            Silence(newest, 60);
            File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddMinutes(-60));
            Click("ReloadTracks");
            var seek = Get<Slider>("Seek");
            WaitFor(() => tracks.Items.Count == 2 && Status == "Готово", "Opening newest WAV");
            Check(tracks.SelectedIndex == 0, "Incorrect initial selection");
            double units = seek.Maximum > 1000 ? 1000 : 1;
            Check(Math.Abs(seek.Maximum / units - 60) < .1, "Wrong initial track duration");
            Click("Mute");
            Check(Get<Slider>("Volume").Value == 0, "Mute did not apply");
            Click("Mute");
            Check(Get<Slider>("Volume").Value > 0, "Unmute did not restore volume");
            Get<Slider>("Volume").Value = 0;
            AssertIdle(tracks, 0, "Opening the library");
            Click("PlayPause");
            WaitFor(() => Status == "Воспроизведение" && seek.Value / units > .2, "Starting playback");
            Click("PlayPause");
            WaitFor(() => Status == "На паузе", "Pausing playback");
            double paused = seek.Value;
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 400) Pump();
            Check(Math.Abs(seek.Value - paused) / units < .2, "Playback progressed while paused");
            Console.WriteLine("PASS play and pause");

            seek.Value = 18 * units;
            Click("ForwardTen");
            WaitFor(() => Math.Abs(seek.Value / units - 28) < .25, "Forward 10 s");
            Click("BackTen");
            WaitFor(() => Math.Abs(seek.Value / units - 18) < .25, "Back 10 s");
            Click("Speed");
            Check(Get<Button>("Speed").Content.ToString() != "1×", "Speed control unchanged");
            Snapshot("library", 626, 634);
            Snapshot("library-narrow", 474, 568);
            Console.WriteLine("PASS seeking and skips");

            var reveal = LibraryView.RevealFile;
            var current = tracks.SelectedItem;
            double position = seek.Value;
            int calls = 0;
            string shown = null;
            try
            {
                LibraryView.RevealFile = path => { ++calls; shown = path; };
                var folder = RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(1), "ShowInFolder");
                Check(folder != null, "Missing folder button on second row");
                Click(folder);
                Pump();
                Check(calls == 1 && shown == first, "Row button did not reveal the older WAV");
                Check(tracks.SelectedIndex == 0 && tracks.SelectedItem == current &&
                      seek.Value == position && Status == "На паузе", "Row reveal changed playback");
                Click("OpenDirectory");
                Pump();
                Check(calls == 2 && shown == newest, "Header did not reveal the selected WAV");
                Check(tracks.SelectedItem == current && seek.Value == position && Status == "На паузе",
                      "Header reveal changed playback");
            }
            finally { LibraryView.RevealFile = reveal; }
            Console.WriteLine("PASS row and header reveal preserve paused track and position");

            // Seeking near the end checks that the player itself was moved,
            // not just the visible thumb. The test deadline is under 30 s.
            tracks.SelectedIndex = 1;
            WaitFor(() => Status == "Готово" && Math.Abs(seek.Maximum / units - 30) < .1, "Switching tracks");
            Check(seek.Value / units < .1, "Previous playback position retained");
            Get<Slider>("Volume").Value = 0;
            AssertIdle(tracks, 1, "Selection while paused");
            Click("PlayPause");
            WaitFor(() => Status == "Воспроизведение" && CurrentPlayer().Position.TotalSeconds > .2,
                    "Playback before changing the selected row");
            tracks.SelectedIndex = 0;
            AssertIdle(tracks, 0, "Selection while playing");

            var row = tracks.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
            Check(row != null, "Missing first row for double-click");
            tracks.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Control.MouseDoubleClickEvent, Source = row
            });
            AssertIdle(tracks, 0, "Double-clicking the row");

            // Supersede an explicit pending play request before the decoder
            // gets a chance to deliver MediaOpened for the first selection.
            var pending = RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(1), "RowPlay");
            Check(pending != null, "Missing second row play button");
            Click(pending);
            Check(tracks.SelectedIndex == 1, "Row play did not select its own track");
            tracks.SelectedIndex = 0;
            tracks.SelectedIndex = 1;
            tracks.SelectedIndex = 0;
            tracks.SelectedIndex = 1;
            AssertIdle(tracks, 1, "Rapid selection after pending play");
            Check(Math.Abs(seek.Maximum / units - 30) < .1, "Wrong final WAV after rapid selection");
            Console.WriteLine("PASS switching, double-click and rapid selection do not autoplay");

            seek.Value = 29 * units;
            Click("PlayPause");
            WaitFor(() => Status == "Завершено", "Reaching end of second track");
            Click("PlayPause");
            WaitFor(() => Status == "Воспроизведение" && seek.Value / units > .1 && seek.Value / units < 5,
                    "Restarting after playback ended");
            var other = RowControl(tracks.ItemContainerGenerator.ContainerFromIndex(0), "RowPlay");
            Check(other != null, "Missing row playback control");
            Click(other);
            WaitFor(() => Status == "Воспроизведение" && tracks.SelectedIndex == 0 && seek.Value > 0, "Switch by play icon");
            Check(seek.Maximum == 60 * units, "Wrong track opened from row icon");
            CheckTranscriptPlayback(tracks, newest);
            Click("LibraryBack");
            Check(Page == recorder, "Recorder did not return after closing the library");
            Console.WriteLine("PASS switch, end, replay and return");

            Wasapi.UseSilence = true;
            var start = (Button)window.FindName("MainAction");
            var library = (Button)window.FindName("Folder");
            var status = (TextBlock)window.FindName("Status");
            Click(start);
            Check(!library.IsEnabled, "Library allowed during recording");
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 1300) Pump();
            Check(status.Text == "Идёт запись", "Synthetic recording did not start");
            Click(start);
            while (status.Text == "Сохранение…" && elapsed.ElapsedMilliseconds < 5000) Pump();
            Check(status.Text == "Запись сохранена", "Synthetic recording not saved");
            Click((Button)window.FindName("Play"));
            Get<Slider>("Volume").Value = 0;
            WaitFor(() => Status == "Воспроизведение" && Get<Slider>("Seek").Value > .1, "Autoplay after save");
            Check(Get<Slider>("Seek").Maximum < 5, "Wrong recording started");
            Click("LibraryBack");
            Check(Page == recorder && library.IsEnabled, "Recorder did not recover after autoplay");
            Console.WriteLine("PASS direct playback after save");
        }

        [STAThread]
        public static int Main()
        {
            string path = Path.GetFullPath(Path.Combine("build", "PlayerTests-" + Guid.NewGuid().ToString("N")));
            string older = Path.Combine(path, "Встреча 2026-03-25 09-15-00.wav");
            string newer = Path.Combine(path, "Встреча 2026-03-25 11-30-00.wav");
            try
            {
                Directory.CreateDirectory(path);
                var app = new Application();
                try
                {
                    view = new RecorderView(path);
                    window = view.Window;
                    Exercise(older, newer);
                }
                finally
                {
                    if (window != null) window.Close();
                    app.Shutdown();
                    foreach (var file in Directory.GetFiles(path, "*.wav")) File.Delete(file);
                    Directory.Delete(path);
                }
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
