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
    // Off-screen library with three private copies of synthetic Russian speech.
    // Build with UI_TEST and RecorderTests.cs in place of hardware endpoints.
    internal static class LibraryAsrTests
    {
        static Window window;
        static double pausedAt;
        static FrameworkElement Page { get { return (FrameworkElement)window.Content; } }
        static ListBox Tracks { get { return Get<ListBox>("TrackList"); } }
        static readonly Rect Area = new Rect(0, 0, 626, 755);

        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        static T Get<T>(string name) where T : FrameworkElement
        {
            var value = Page.FindName(name) as T;
            Check(value != null, "Missing " + name);
            return value;
        }

        static void Click(Button button)
        {
            Check(button != null && button.IsEnabled && button.Visibility == Visibility.Visible,
                  "Unavailable button " + (button == null ? "(null)" : button.Name));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        static void Layout()
        {
            Page.Measure(Area.Size);
            Page.Arrange(Area);
            Page.UpdateLayout();
        }

        static void CheckMutedPlayback()
        {
            Check(!Tracks.Items.Cast<AudioTrack>().Any(t => t.Playing) &&
                  Get<TextBlock>("PlaybackState").Text != "Воспроизведение" &&
                  Math.Abs(Get<Slider>("Seek").Value - pausedAt) < .25,
                  "Transcription started audio playback");
        }

        static void WaitFor(Func<bool> done, string operation, int timeout, bool inList)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                CheckMutedPlayback();
                if (inList)
                    Check(Get<Border>("ListPane").Visibility == Visibility.Visible &&
                          Get<Grid>("TextPane").Visibility == Visibility.Collapsed, "Batch left the recordings list");
                if (done()) return;
                Thread.Sleep(15);
            } while (clock.Elapsed.TotalSeconds < timeout);
            throw new TimeoutException(operation + " / " + Get<TextBlock>("TranscriptState").Text);
        }

        static Button FindRowButton(DependencyObject parent)
        {
            if (parent == null) return null;
            var button = parent as Button;
            if (button != null && button.Name == "RowTranscript") return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
            {
                var match = FindRowButton(VisualTreeHelper.GetChild(parent, i));
                if (match != null) return match;
            }
            return null;
        }

        static Button Row(int index, string caption)
        {
            Tracks.ScrollIntoView(Tracks.Items[index]);
            Layout();
            Button button = FindRowButton(Tracks.ItemContainerGenerator.ContainerFromIndex(index));
            Check(button != null, "No RowTranscript for track " + index);
            Check(Convert.ToString(button.Content) == caption,
                "Unexpected caption for track " + index + " — " + button.Content);
            return button;
        }

        static void Screenshot()
        {
            Layout();
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                context.DrawRectangle(window.Background, null, Area);
                context.DrawRectangle(new VisualBrush(Page) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = Area },
                                      null, Area);
            }
            var bitmap = new RenderTargetBitmap((int)Area.Width, (int)Area.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(Path.Combine("build", "library-speech.png"))) png.Save(file);
        }

        static bool Saved(string file)
        {
            return File.Exists(Transcription.TextPath(file)) && File.Exists(Transcription.SubtitlePath(file));
        }

        static void Verify(string file)
        {
            var cues = Transcription.Read(file);
            var words = File.ReadAllText(Transcription.TextPath(file));
            Check(cues.Count >= 2 && words.Contains("понедельник") && words.Contains("свидания"),
                  "Missing transcript for " + Path.GetFileName(file));
        }

        static void Exercise(string[] files)
        {
            Click((Button)window.FindName("Folder"));
            Get<Slider>("Volume").Value = 0;
            Layout();
            Check(Tracks.Items.Count == files.Length && Tracks.SelectedIndex == 0, "Incorrect initial list");
            for (int i = 0; i < files.Length; ++i)
                Check(((AudioTrack)Tracks.Items[i]).FilePath == files[i], "Unexpected sort order");
            Click(Row(1, "Расшифровать"));
            WaitFor(() => Saved(files[1]) && Get<Button>("OpenText").Visibility == Visibility.Visible &&
                    Get<Grid>("TextPane").Visibility == Visibility.Visible && Get<ListBox>("CueList").Items.Count >= 2,
                    "One transcript", 50, false);
            Check(Tracks.SelectedIndex == 1, "The wrong file is selected");
            Verify(files[1]);
            Check(Directory.GetFiles(Path.GetDirectoryName(files[1])).Length == 5,
                  "The row action affected a different recording or left temporary files");
            Console.WriteLine("PASS row transcription, no autoplay");

            var saved = new[] { Transcription.TextPath(files[1]), Transcription.SubtitlePath(files[1]) };
            foreach (string path in saved) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
            var times = saved.Select(File.GetLastWriteTimeUtc).ToArray();
            var bytes = saved.Select(File.ReadAllBytes).ToArray();
            Click(Get<Button>("AllTracks"));
            Layout();
            Row(0, "Расшифровать");
            Row(2, "Расшифровать");
            Screenshot();
            Click(Row(1, "Открыть текст"));
            WaitFor(() => Get<Grid>("TextPane").Visibility == Visibility.Visible &&
                          Get<ListBox>("CueList").Items.Count == Transcription.Read(files[1]).Count &&
                          Get<Button>("OpenText").Visibility == Visibility.Visible,
                    "Read cached transcript", 2, false);
            Click(Get<Button>("AllTracks"));
            Console.WriteLine("PASS reopening saved text");

            // Batch work should pause even a playing track with existing
            // sidecars that won't itself be processed again.
            WaitFor(() => Get<Button>("PlayPause").IsEnabled, "Audio ready for batch", 8, true);
            Click(Get<Button>("PlayPause"));
            var start = Stopwatch.StartNew();
            while (Get<Slider>("Seek").Value < .4 && start.Elapsed.TotalSeconds < 8)
            {
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                Thread.Sleep(10);
            }
            pausedAt = Get<Slider>("Seek").Value;
            Check(pausedAt >= .4 && Get<TextBlock>("PlaybackState").Text == "Воспроизведение", "Playback before batch");
            Click(Get<Button>("TranscribeAll"));
            Check(Get<TextBlock>("PlaybackState").Text == "На паузе", "Batch processing did not pause playback");
            CheckMutedPlayback();
            pausedAt = Get<Slider>("Seek").Value;
            WaitFor(() => files.All(Saved) && Enumerable.Range(0, files.Length).All(i =>
            {
                Layout();
                var button = FindRowButton(Tracks.ItemContainerGenerator.ContainerFromIndex(i));
                return button != null && Convert.ToString(button.Content) == "Открыть текст";
            }), "Batch processing", 100, true);
            foreach (var file in files) Verify(file);
            for (int i = 0; i < saved.Length; ++i)
                Check(File.GetLastWriteTimeUtc(saved[i]) == times[i] && bytes[i].SequenceEqual(File.ReadAllBytes(saved[i])),
                      "Existing transcript was overwritten");
            Check(Directory.GetFiles(Path.GetDirectoryName(files[0])).Length == 9, "Unexpected batch output files");
            Console.WriteLine("PASS batch in library, both pending tracks saved and existing sidecars untouched");
            Click(Get<Button>("LibraryBack"));
        }

        [STAThread]
        public static int Main()
        {
            var app = new Application();
            string folder = Path.GetFullPath(Path.Combine("build", "LibraryAsr-" + Guid.NewGuid().ToString("N")));
            string sample = Path.GetFullPath(Path.Combine("build", "Проверка речи.wav"));
            try
            {
                Directory.CreateDirectory(folder);
                var files = new[] { "Встреча 2026-12-30 14-30-00.wav", "Встреча 2026-12-30 12-45-00.wav",
                                    "Встреча 2026-12-30 09-15-00.wav" }.Select(f => Path.Combine(folder, f)).ToArray();
                for (int i = 0; i < files.Length; ++i)
                {
                    File.Copy(sample, files[i]);
                    File.SetLastWriteTimeUtc(files[i], DateTime.UtcNow.AddHours(-i));
                }
                window = new RecorderView(folder).Window;
                Exercise(files);
                window.Close();
                foreach (string path in Directory.GetFiles(folder)) File.Delete(path);
                Directory.Delete(folder);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally { app.Shutdown(); }
        }
    }
}
