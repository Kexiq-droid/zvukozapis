using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace MeetingAudio
{
    internal sealed class AudioTrack : INotifyPropertyChanged
    {
        public readonly string FilePath;
        public string FileName { get { return Path.GetFileName(FilePath); } }
        public string Title { get; private set; }
        public string Info { get; private set; }
        public string Length { get; private set; }
        public string Format { get; private set; }
        public string TextAction { get; private set; }
        public string TextHint { get; private set; }
        public bool HasTranscript { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;
        public void UpdateText(CaptionJob job)
        {
            if (job == null || job.Done) HasTranscript = Captions.HasSavedText(FilePath);
            string label = HasTranscript ? "Открыть текст" : "Расшифровать";
            string hint = HasTranscript ? "Открыть расшифровку встречи" : "Распознать речь в этой записи на компьютере";
            if (job != null && !job.Done)
            {
                hint = job.Message;
                int pct = hint.LastIndexOf(' ');
                label = job.Queued ? "В очереди" : hint.EndsWith("%") && pct >= 0
                    ? "Готово " + hint.Substring(pct + 1) : "Обработка…";
            }
            else if (job != null && job.Failed && !HasTranscript && !job.Message.Contains("отменена"))
            {
                label = "Повторить";
                hint = job.Message;
            }
            if (label == TextAction && hint == TextHint) return;
            TextAction = label;
            TextHint = hint;
            if (PropertyChanged != null)
            {
                PropertyChanged(this, new PropertyChangedEventArgs("TextAction"));
                PropertyChanged(this, new PropertyChangedEventArgs("TextHint"));
                PropertyChanged(this, new PropertyChangedEventArgs("HasTranscript"));
            }
        }
        bool playing;
        public bool Playing
        {
            get { return playing; }
            set
            {
                if (playing == value) return;
                playing = value;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Playing"));
            }
        }

        public AudioTrack(FileInfo file)
        {
            FilePath = file.FullName;
            Title = Path.GetFileNameWithoutExtension(FilePath);
            const string prefix = "Встреча ";
            DateTime stamp;
            if (Title.StartsWith(prefix) && Title.Length >= prefix.Length + 19 &&
                DateTime.TryParseExact(Title.Substring(prefix.Length, 19), "yyyy-MM-dd HH-mm-ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp))
                Title = prefix + stamp.ToString("dd.MM.yyyy в HH:mm:ss") + Title.Substring(prefix.Length + 19);
            Format = "WAV";
            Length = "—";
            try
            {
                // Our recorder always writes a 44-byte PCM header. Other WAV
                // layouts get a duration when the media decoder opens them.
                using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var input = new BinaryReader(stream))
                {
                    if (stream.Length >= 44 && input.ReadUInt32() == 0x46464952)
                    {
                        stream.Position = 8;
                        if (input.ReadUInt32() == 0x45564157 && input.ReadUInt32() == 0x20746d66 &&
                            input.ReadUInt32() == 16 && input.ReadUInt16() == 1)
                        {
                            int channels = input.ReadUInt16();
                            int rate = input.ReadInt32(), bytesPerSecond = input.ReadInt32();
                            stream.Position = 36;
                            if (input.ReadUInt32() == 0x61746164 && bytesPerSecond > 0 && channels > 0 && rate > 0)
                            {
                                long size = Math.Min(stream.Length - 44, input.ReadUInt32());
                                Length = Clock(size / (double)bytesPerSecond);
                                Format = "WAV   ·   " + (rate / 1000.0).ToString("0.#") + " кГц";
                            }
                        }
                    }
                    Info = "WAV   ·   " + (stream.Length < 1000000
                        ? Math.Ceiling(stream.Length / 1000.0).ToString("0") + " КБ"
                        : (stream.Length / 1000000.0).ToString("0.#") + " МБ");
                }
            }
            catch (IOException) { Info = "Файл недоступен"; }
            catch (UnauthorizedAccessException) { Info = "Нет доступа"; }
        }

        public void SetLength(double seconds)
        {
            Length = Clock(seconds);
            if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Length"));
        }

        public static string Clock(double seconds)
        {
            long total = (long)Math.Max(0, seconds);
            return (total < 3600 ? "" : (total / 3600).ToString("00") + ":")
                + (total / 60 % 60).ToString("00") + ":" + (total % 60).ToString("00");
        }
    }

    // The library owns one media player at a time. Release it before going
    // back to capture so playback can never feed into a new loopback take.
    internal sealed partial class LibraryView : IDisposable
    {
        internal static Action<string> RevealFile = SelectInExplorer;

        static void SelectInExplorer(string path)
        {
            // Routing Explorer's /select through a replacement folder handler
            // can lose the selection. Use RustyFiles' native switch when it
            // owns folder opens, otherwise ask Explorer directly.
            string rusty = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "rustyfiles", "current", "rustyfiles.exe");
            string command = Microsoft.Win32.Registry.GetValue(@"HKEY_CLASSES_ROOT\Folder\shell\open\command", "", "") as string;
            bool useRusty = command != null && command.StartsWith("\"" + rusty + "\"", StringComparison.OrdinalIgnoreCase)
                && File.Exists(rusty);
            string manager = useRusty ? rusty : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            string args = (useRusty ? "--select " : "/select,") + "\"" + path + "\"";
            var start = new ProcessStartInfo(manager, args) { UseShellExecute = false };
            using (Process process = Process.Start(start)) { }
        }

        readonly string directory;
        readonly Action back;
        readonly ListBox tracks;
        readonly Slider seek, volume;
        readonly Button toggle, speed;
        readonly TextBlock state, title, current, duration, format, empty;
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly double[] rates = { 1, 1.25, 1.5, 1.75, 2, .75 };
        public readonly FrameworkElement Page;
        MediaPlayer player;
        AudioTrack track;
        int speedIndex;
        double lastVolume = .8;
        bool opened, playRequested, moving, selecting, ended;

        T Get<T>(string name) where T : FrameworkElement { return (T)Page.FindName(name); }

        public LibraryView(string directory, Action back, Captions jobs)
        {
            this.directory = directory;
            this.back = back;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("Library.xaml"))
                Page = (FrameworkElement)XamlReader.Load(resource);
            tracks = Get<ListBox>("TrackList");
            seek = Get<Slider>("Seek");
            volume = Get<Slider>("Volume");
            speed = Get<Button>("Speed");
            toggle = Get<Button>("PlayPause");
            state = Get<TextBlock>("PlaybackState");
            title = Get<TextBlock>("TrackTitle");
            current = Get<TextBlock>("CurrentTime");
            duration = Get<TextBlock>("EndTime");
            format = Get<TextBlock>("TrackFormat");
            empty = Get<TextBlock>("EmptyLibrary");
            InitTranscript(jobs);
            Get<Button>("LibraryBack").Click += delegate { back(); };
            Get<Button>("OpenDirectory").Click += delegate { OpenDirectory(track); };
            Get<Button>("ReloadTracks").Click += delegate { Load(null); };
            Get<Button>("ReloadTracks").ToolTip = "Обновить список";
            Get<Grid>("ListHeader").SizeChanged += delegate(object sender, SizeChangedEventArgs e)
            {
                Get<TextBlock>("ReloadLabel").Visibility = e.NewSize.Width < 455 ? Visibility.Collapsed : Visibility.Visible;
                Get<TextBlock>("TrackCount").Visibility = e.NewSize.Width < 365 ? Visibility.Collapsed : Visibility.Visible;
            };
            tracks.SelectionChanged += delegate
            {
                if (!selecting) Select(tracks.SelectedItem as AudioTrack);
            };
            tracks.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnTrackButton));
            Page.PreviewKeyDown += OnKey;
            Get<Grid>("Transport").SizeChanged += delegate(object sender, SizeChangedEventArgs e)
            {
                volume.Width = Math.Min(64, Math.Max(0, e.NewSize.Width / 2 - 122));
                volume.Visibility = volume.Width < 30 ? Visibility.Collapsed : Visibility.Visible;
                speed.Width = e.NewSize.Width < 320 ? 54 : 62;
            };
            toggle.Click += delegate { Toggle(); };
            Get<Button>("BackTen").Click += delegate { seek.Value -= 10; };
            Get<Button>("ForwardTen").Click += delegate { seek.Value += 10; };
            Get<Button>("Mute").Click += delegate { volume.Value = volume.Value > 0 ? 0 : lastVolume; };
            speed.Click += delegate
            {
                speedIndex = (speedIndex + 1) % rates.Length;
                speed.Content = rates[speedIndex].ToString("0.##") + "×";
                if (opened && track.Playing) player.SpeedRatio = rates[speedIndex];
            };
            volume.ValueChanged += delegate { ChangeVolume(); };
            seek.ValueChanged += delegate
            {
                current.Text = AudioTrack.Clock(seek.Value);
                if (moving || !opened) return;
                Highlight(seek.Value);
                if (ended && seek.Value < seek.Maximum) { ended = false; Status("На паузе"); }
                if (!seek.IsMouseCaptureWithin) SeekToThumb();
            };
            seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(delegate { SeekToThumb(); }));
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += delegate
            {
                if (opened && !seek.IsMouseCaptureWithin) DisplayPosition(player.Position.TotalSeconds);
            };
        }

        void OpenDirectory(AudioTrack audio)
        {
            try
            {
                if (audio != null)
                {
                    if (!File.Exists(audio.FilePath))
                        throw new FileNotFoundException("Запись перемещена или удалена. Нажмите «Обновить».");
                    RevealFile(audio.FilePath);
                    return;
                }
                Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show("Не удалось открыть папку. " + ex.Message, "Звукозапись"); }
        }

        public void Load(string playFile, bool readText = false)
        {
            string preferred = playFile ?? (track == null ? null : track.FilePath);
            string message = "Здесь появятся сохранённые встречи.";
            AudioTrack[] files = new AudioTrack[0];
            try
            {
                if (Directory.Exists(directory))
                    files = new DirectoryInfo(directory).EnumerateFiles("*.wav")
                        .Where(f => String.Equals(f.Extension, ".wav", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name)
                        .Select(f => new AudioTrack(f)).ToArray();
            }
            catch (IOException ex) { message = ex.Message; }
            catch (UnauthorizedAccessException) { message = "Нет доступа к папке записей."; }
            selecting = true;
            foreach (var item in files) item.UpdateText(captions.Find(item.FilePath));
            tracks.ItemsSource = files;
            Get<TextBlock>("TrackCount").Text = files.Length.ToString();
            empty.Text = message;
            empty.Visibility = files.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var selection = files.FirstOrDefault(f => String.Equals(f.FilePath, preferred, StringComparison.OrdinalIgnoreCase));
            tracks.SelectedItem = selection ?? files.FirstOrDefault();
            selecting = false;
            Select(tracks.SelectedItem as AudioTrack);
            if (readText && selection != null) ShowText(false);
            else if (playFile != null && selection != null && player != null) Toggle();
            if (playFile != null && selection == null)
                MessageBox.Show("Выбранная запись была перемещена или удалена.", "Звукозапись");
            Page.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate
            {
                if (Page.IsVisible) Page.Focus();
            }));
        }

        void OnTrackButton(object sender, RoutedEventArgs e)
        {
            var button = e.OriginalSource as Button;
            if (button == null) return;
            var item = button.DataContext as AudioTrack;
            if (item == null) return;
            if (button.Name == "ShowInFolder")
            {
                OpenDirectory(item);
            }
            else if (button.Name == "RowTranscript")
            {
                if (track != item) tracks.SelectedItem = item;
                ShowText(false);
            }
            else if (button.Name == "RowPlay")
            {
                if (track != item) tracks.SelectedItem = item;
                Toggle();
            }
            else return;
            e.Handled = true;
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (speakerEditor.Visibility == Visibility.Visible)
            {
                if (e.Key == Key.Escape) { e.Handled = true; CloseSpeakerEditor(); }
                else if (e.Key == Key.Enter && speakerName.IsKeyboardFocusWithin)
                {
                    e.Handled = true;
                    if (!e.IsRepeat) SaveSpeaker();
                }
                return;
            }
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (textPane.Visibility == Visibility.Visible) ShowList();
                else back();
            }
        }

        void Select(AudioTrack next)
        {
            CloseAudio();
            track = next;
            var folder = Get<Button>("OpenDirectory");
            string label = next == null ? "Открыть папку" : "Показать в папке";
            Get<TextBlock>("DirectoryLabel").Text = label;
            AutomationProperties.SetName(folder, label);
            folder.ToolTip = next == null ? directory : next.FilePath;
            ShowList();
            DisplayPosition(0);
            duration.Text = "00:00";
            title.ToolTip = next == null ? null : next.FileName;
            title.Text = next == null ? "Выберите запись" : next.Title;
            format.Text = next == null ? "" : next.Format;
            Status(next == null ? "Нет записей" : "Загрузка…");
            if (next == null) return;
            try
            {
                if (!File.Exists(next.FilePath)) { Failed(); return; }
                player = new MediaPlayer { Volume = volume.Value };
                player.MediaOpened += OnOpened;
                player.MediaEnded += OnEnded;
                player.MediaFailed += OnFailed;
                player.Open(new Uri(next.FilePath, UriKind.Absolute));
                player.Pause();
            }
            catch (Exception ex) { Failed(ex); }
        }

        void OnOpened(object sender, EventArgs e)
        {
            if (sender != player) return;
            if (!player.NaturalDuration.HasTimeSpan || player.NaturalDuration.TimeSpan <= TimeSpan.Zero)
            {
                Failed();
                return;
            }
            seek.Maximum = player.NaturalDuration.TimeSpan.TotalSeconds;
            duration.Text = AudioTrack.Clock(seek.Maximum);
            track.SetLength(seek.Maximum);
            opened = true;
            player.Pause();
            Status("Готово");
            if (pendingCue != null) SeekCue(pendingCue);
            if (playRequested)
            {
                playRequested = false;
                Toggle();
            }
        }

        void Failed(Exception error = null)
        {
            if (error != null)
            {
                Console.Error.WriteLine("MediaPlayer: " + error);
                title.ToolTip = error.GetBaseException().Message;
            }
            CloseAudio();
            Status("Ошибка воспроизведения");
            title.Text = "Проверьте файл и устройство звука";
        }

        void OnFailed(object sender, ExceptionEventArgs e) { if (sender == player) Failed(e.ErrorException); }

        void OnEnded(object sender, EventArgs e)
        {
            if (sender != player || !opened) return;
            player.Pause();
            ended = true;
            DisplayPosition(seek.Maximum);
            Status("Завершено");
        }

        void PausePlayback()
        {
            // A transcript can be opened between RowPlay and MediaOpened.
            // Cancel that request as well as pausing an already running clock.
            playRequested = false;
            if (player == null) return;
            player.Pause();
            if (opened && track.Playing)
            {
                DisplayPosition(player.Position.TotalSeconds);
                Status("На паузе");
            }
        }

        void Toggle()
        {
            if (track == null) return;
            if (!opened)
            {
                // A row's Play button can be pressed while its WAV is opening.
                // CloseAudio cancels this request when the selection changes.
                if (player == null) Select(track);
                if (player != null) playRequested = !playRequested;
                return;
            }
            if (track.Playing) PausePlayback();
            else
            {
                if (ended || seek.Value >= seek.Maximum)
                {
                    ended = false;
                    player.Position = TimeSpan.Zero;
                    DisplayPosition(0);
                }
                player.Play();
                player.SpeedRatio = rates[speedIndex];
                Status("Воспроизведение", true);
            }
        }

        void ChangeVolume()
        {
            if (player != null) player.Volume = volume.Value;
            bool muted = volume.Value <= 0;
            if (!muted) lastVolume = volume.Value;
            string label = muted ? "Включить звук" : "Выключить звук";
            var button = Get<Button>("Mute");
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            Get<System.Windows.Shapes.Path>("SpeakerIcon").Data = Geometry.Parse(muted
                ? "M1,6 H5 L10,2 V18 L5,14 H1 Z M14,7 L20,13 M14,13 L20,7"
                : "M1,6 H5 L10,2 V18 L5,14 H1 Z M14,7 Q17,10 14,13 M17,4 Q23,10 17,16");
        }

        void SeekToThumb()
        {
            if (opened) player.Position = TimeSpan.FromSeconds(seek.Value);
        }

        void DisplayPosition(double seconds)
        {
            moving = true;
            try { seek.Value = seconds; }
            finally { moving = false; }
            Highlight(seconds);
        }

        void Status(string label, bool playing = false)
        {
            state.Text = label;
            Get<Ellipse>("PlaybackDot").Fill = Palette.Color(playing || label == "Готово" ? "#88E3C9" :
                label == "На паузе" ? "#FFD48A" : label.StartsWith("Ошибка") ? "#FF7D91" : "#BEB7FF");
            if (track != null) track.Playing = playing;
            if (playing) timer.Start(); else timer.Stop();
            toggle.IsEnabled = seek.IsEnabled = Get<Button>("BackTen").IsEnabled = Get<Button>("ForwardTen").IsEnabled = opened;
            var shape = Get<System.Windows.Shapes.Path>("PlayShape");
            shape.Data = Geometry.Parse(playing ? "M0,0 H6 V21 H0 Z M11,0 H17 V21 H11 Z" : "M0,0 L18,11 0,22 Z");
            shape.Margin = new Thickness(playing ? 0 : 4, 0, 0, 0);
            string action = playing ? "Пауза" : "Воспроизвести";
            toggle.ToolTip = action;
            AutomationProperties.SetName(toggle, action);
        }

        void CloseAudio()
        {
            timer.Stop();
            if (track != null) track.Playing = false;
            opened = playRequested = ended = false;
            if (player == null) return;
            player.MediaOpened -= OnOpened;
            player.MediaEnded -= OnEnded;
            player.MediaFailed -= OnFailed;
            player.Close();
            player = null;
        }

        public void Dispose() { captions.Changed -= OnJob; CloseAudio(); }
    }
}
