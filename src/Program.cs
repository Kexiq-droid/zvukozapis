using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace MeetingAudio
{
    static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                var app = new Application();
                var view = new RecorderView(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Записи"));
                if (args.Contains("--library")) view.OpenLibrary();
                return app.Run(view.Window);
            }
            catch (Exception e)
            {
                MessageBox.Show(e.GetBaseException().Message, "Звукозапись", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }

    internal sealed class RecorderView
    {
        const string Hint = "Выберите те же наушники или динамики, что и в приложении для звонков. В запись попадут все звуки этого выхода.";
        const string SilentOutput = "Нет звука от собеседников. Если они говорят, нажмите «Пауза» и выберите выход, который используется в звонке.";
        const string SilentMic = "Нет сигнала с микрофона. Если вы говорите, проверьте микрофон или выберите другой на паузе.";
        readonly string directory;
        readonly ComboBox output, mic;
        readonly Button main, secondary, refresh, play;
        readonly TextBlock status, note, timerText;
        readonly LevelMeter speakers = new LevelMeter(), voice = new LevelMeter();
        readonly Waveform waveform = new Waveform();
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly Stopwatch silentOut = new Stopwatch(), silentMic = new Stopwatch();
        public readonly Window Window;
        readonly object recorderPage;
        readonly Captions captions = new Captions();
        readonly CheckBox liveToggle;
        readonly Grid livePanel;
        readonly TextBlock liveState;
        readonly TextBox liveText;
        readonly Button fullText;
        CaptionJob liveJob;
        string liveFile;
        bool transcribe, waitingToClose;
        LibraryView library;
        Recording session;
        Take take;
        bool pausing, loading, live, closing;
        string lastFile;

        T Find<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }

        public RecorderView(string directory)
        {
            this.directory = directory;
            var assembly = Assembly.GetExecutingAssembly();
            using (var stream = assembly.GetManifestResourceStream("Main.xaml"))
                Window = (Window)XamlReader.Load(stream);
            using (var stream = assembly.GetManifestResourceStream("app.ico"))
            {
                var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var image = decoder.Frames.OrderBy(f => f.PixelWidth).Last();
                Window.Icon = image;
                Find<Image>("Logo").Source = image;
            }
            Window.Height = Math.Min(Window.Height, SystemParameters.WorkArea.Height - 12);
            output = Find<ComboBox>("Output");
            mic = Find<ComboBox>("Mic");
            main = Find<Button>("MainAction");
            secondary = Find<Button>("Secondary");
            refresh = Find<Button>("Refresh");
            play = Find<Button>("Play");
            status = Find<TextBlock>("Status");
            note = Find<TextBlock>("Note");
            timerText = Find<TextBlock>("Clock");
            Find<Grid>("HistoryHost").Children.Add(waveform);
            Find<Grid>("OutputMeterHost").Children.Add(speakers);
            Find<Grid>("MicMeterHost").Children.Add(voice);
            recorderPage = Window.Content;
            liveToggle = Find<CheckBox>("LiveToggle");
            livePanel = Find<Grid>("LivePanel");
            liveState = Find<TextBlock>("LiveState");
            liveText = Find<TextBox>("LiveText");
            fullText = Find<Button>("FullText");
            liveToggle.IsChecked = Transcription.Available;
#if UI_TEST
            liveToggle.IsChecked = false;
#endif
            liveToggle.ToolTip = "TinyASR · Русский язык · Обработка на этом компьютере";
            fullText.Click += delegate { ShowLibrary(lastFile, true); };
            captions.Changed += OnCaptionChange;
            Find<Button>("Folder").Click += delegate { OpenLibrary(); };
            play.Click += delegate { ShowLibrary(lastFile); };
            main.Click += delegate
            {
                if (take != null) RequestStop(false);
                else if (session != null) Finish(null);
                else Begin();
            };
            secondary.Click += delegate
            {
                if (take != null) RequestStop(true);
                else if (session != null) Begin();
            };
            refresh.Click += delegate { LoadDevices(); };
            output.SelectionChanged += SelectionChanged;
            mic.SelectionChanged += SelectionChanged;
            timer.Interval = TimeSpan.FromMilliseconds(50);
            timer.Tick += delegate { Tick(); };
            Window.Closing += OnClose;
            LoadDevices();
        }

        public void OpenLibrary() { ShowLibrary(null); }

        void ShowLibrary(string file, bool readText = false)
        {
            if (session != null || library != null) return;
            try
            {
                library = new LibraryView(directory, HideLibrary, captions);
                library.SpeakerRenamed += delegate(string path, string before, string name)
                {
                    if (liveJob == null || !liveJob.Done ||
                        !String.Equals(liveJob.Worker.WavePath, path, StringComparison.OrdinalIgnoreCase)) return;
                    foreach (var cue in liveJob.Cues)
                        if (cue.Speaker == before) cue.Speaker = name;
                    UpdateLiveText();
                };
                Window.Content = library.Page;
                Window.Title = "Мои записи — Звукозапись";
                library.Load(file, readText);
            }
            catch (Exception ex) { HideLibrary(); Alert("Не удалось открыть записи. " + ex.Message); }
        }

        void HideLibrary()
        {
            if (library != null) library.Dispose();
            library = null;
            Window.Content = recorderPage;
            Window.Title = "Звукозапись";
        }

        static string Device(ComboBox selector)
        {
            var selected = selector.SelectedItem as Endpoint;
            return selected == null ? null : selected.Id;
        }

        static void Populate(ComboBox selector, bool isOutput)
        {
            string previous = Device(selector);
            var items = Wasapi.Devices(isOutput)
                .OrderByDescending(d => d.IsDefault).ThenByDescending(d => d.IsCommunications)
                .ThenBy(d => d.Name).ToList();
            if (!isOutput)
                items.Add(new Endpoint { Name = "Не записывать мой голос", Id = "" });
            else if (items.Count == 0)
                items.Add(new Endpoint { Name = "Нет подключённых устройств" });
            selector.ItemsSource = items;
            selector.SelectedItem = items.FirstOrDefault(e => e.Id == previous) ?? items[0];
        }

        void LoadDevices()
        {
            loading = true;
            string error = null;
            try { Populate(output, true); Populate(mic, false); }
            catch (Exception ex) { output.ItemsSource = mic.ItemsSource = null; error = ex.Message; }
            finally { loading = false; }
            UpdateSelectors();
            SetButtons();
            if (session == null)
            {
                bool ready = !String.IsNullOrEmpty(Device(output));
                State(ready ? "Готово к записи" : "Нет устройства", ready ? "#88E3C9" : "#FFC271");
                Note(ready ? Hint : "Подключите наушники или динамики и нажмите «Обновить».", !ready);
            }
            if (error != null) Note(error, true);
        }

        void SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (loading) return;
            UpdateSelectors();
            if (session == null) Note(Hint, false);
        }

        void UpdateSelectors()
        {
            output.ToolTip = output.SelectedItem == null ? null : output.SelectedItem.ToString();
            mic.ToolTip = mic.SelectedItem == null ? null : mic.SelectedItem.ToString();
            bool muted = String.IsNullOrEmpty(Device(mic));
            Find<Border>("MicTile").Opacity = muted ? .48 : 1;
            voice.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        }

        void SetButtons()
        {
            bool running = take != null, active = session != null;
            bool enabled = !String.IsNullOrEmpty(Device(output));
            Find<Button>("Folder").IsEnabled = !active;
            liveToggle.IsEnabled = !active;
            output.IsEnabled = mic.IsEnabled = refresh.IsEnabled = !running;
            main.IsEnabled = active || enabled;
            secondary.IsEnabled = running || enabled;
            secondary.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            play.Visibility = !active && lastFile != null ? Visibility.Visible : Visibility.Collapsed;
            var glyph = Find<Border>("RecordShape");
            var label = Find<TextBlock>("ActionLabel");
            label.Text = active ? "Остановить" : "Начать запись";
            AutomationProperties.SetName(main, label.Text);
            main.Background = active ? Palette.Color("#E6435A") : Brushes.White;
            label.Foreground = active ? Brushes.White : Palette.Color("#201E38");
            glyph.CornerRadius = new CornerRadius(active ? 3 : 8);
            glyph.Background = active ? Brushes.White : Palette.Color("#ED455D");
            var pauseLabel = Find<TextBlock>("PauseLabel");
            pauseLabel.Text = running ? "Пауза" : "Продолжить";
            AutomationProperties.SetName(secondary, pauseLabel.Text);
            Find<System.Windows.Shapes.Path>("PauseShape").Data = Geometry.Parse(running
                ? "M0,0 H4 V14 H0 Z M8,0 H12 V14 H8 Z" : "M0,0 L11,7 0,14 Z");
        }

        void Begin()
        {
            string outputId = Device(output), micId = Device(mic);
            if (String.IsNullOrEmpty(outputId)) return;
            if (session == null)
            {
                transcribe = liveToggle.IsChecked == true;
                liveFile = null;
                liveJob = null;
                liveText.Clear();
                livePanel.Visibility = transcribe ? Visibility.Visible : Visibility.Collapsed;
                fullText.Visibility = Visibility.Collapsed;
                liveState.Text = "TinyASR · Текст появится, когда вы заговорите";
                if (transcribe && Window.WindowState == WindowState.Normal && Window.IsVisible &&
                    Window.Height < 884 && Window.Height >= 722)
                {
                    var area = SystemParameters.WorkArea;
                    if (area.Contains(new Point(Window.Left, Window.Top)))
                    {
                        Window.Height = Math.Min(884, area.Height - 12);
                        Window.Top = Math.Max(area.Top, Math.Min(Window.Top, area.Bottom - Window.Height));
                    }
                }
                session = new Recording(directory);
                lastFile = null;
                waveform.Clear();
                ShowTime(0);
            }
            live = pausing = false;
            take = new Take(session, outputId, String.IsNullOrEmpty(micId) ? null : micId);
            State("Подключение…", "#C0BAFF");
            SetButtons();
            secondary.IsEnabled = false;
            Note("Подключаем выбранные устройства…", false);
            take.Start();
            timer.Start();
        }

        void FollowRecording(string path)
        {
            if (!transcribe || String.IsNullOrEmpty(path) || path == liveFile) return;
            if (liveJob != null) liveJob.Finish();
            liveFile = path;
            liveJob = null;
            try
            {
                liveJob = captions.Start(path, true);
                UpdateLiveText();
            }
            catch (Exception ex) { liveState.Text = "Текст недоступен. " + ex.Message; }
        }

        void OnCaptionChange(CaptionJob job)
        {
            if (job == liveJob) UpdateLiveText();
            if (waitingToClose && !captions.Busy)
                Window.Dispatcher.BeginInvoke(new Action(Window.Close));
        }

        void UpdateLiveText()
        {
            CaptionJob job = liveJob;
            if (job == null) return;
            fullText.Visibility = session == null && job.Done && !job.Failed ? Visibility.Visible : Visibility.Collapsed;
            liveState.Foreground = Palette.Color(job.Failed ? "#925012" : "#5546CB");
            liveState.Text = job.Done || job.Finishing ? job.Message :
                take == null ? "На паузе" : !String.IsNullOrEmpty(job.Partial) ? "TinyASR · Предварительный текст" :
                job.Cues.Count > 0 ? "TinyASR · Русский язык" : job.Message;
            // Only keep the tail on screen. The full timeline is in the library.
            string text = String.Join(Environment.NewLine, job.Cues.Skip(Math.Max(0, job.Cues.Count - 5)).Select(c => c.DisplayText));
            if (!String.IsNullOrEmpty(job.Partial)) text += (text.Length == 0 ? "" : Environment.NewLine) + job.Partial;
            if (text == liveText.Text) return;
            liveText.Text = text;
            liveText.ScrollToEnd();
        }

        void RequestStop(bool pause)
        {
            pausing = pause;
            take.Stop();
            main.IsEnabled = secondary.IsEnabled = false;
            State(pause ? "Пауза…" : "Сохранение…", "#C0BAFF");
        }

        void Tick()
        {
            if (take == null) return;
            if (take.Done)
            {
                string error = take.Error;
                take = null;
                timer.Stop();
                speakers.Update(-1);
                voice.Update(-1);
                if (pausing && error == null)
                {
                    State("На паузе", "#FFD48A");
                    Window.Title = "Пауза — Звукозапись";
                    Note("Запись на паузе. Можно сменить устройства и продолжить в том же файле.", false);
                    ShowTime(session.Frames);
                    SetButtons();
                    UpdateLiveText();
                }
                else Finish(error);
                return;
            }
            if (!take.Started || take.Stopping) return;
            FollowRecording(session.PathName);
            if (!live)
            {
                live = true;
                secondary.IsEnabled = true;
                silentOut.Restart();
                silentMic.Restart();
                State("Идёт запись", "#FF637B");
                UpdateLiveText();
            }
            ShowTime(take.Frames);
            float left, right;
            take.GetLevels(out left, out right);
            speakers.Update(left);
            voice.Update(right);
            waveform.Push(Math.Max(left, right));
            if (left > .0005f) silentOut.Restart();
            if (right > .0005f) silentMic.Restart();
            bool withMic = !String.IsNullOrEmpty(Device(mic));
            if (silentOut.Elapsed.TotalSeconds > (take.OutputActive ? 35 : 8))
                Note(SilentOutput, true);
            else if (withMic && silentMic.Elapsed.TotalSeconds > (take.MicActive ? 60 : 12))
                Note(SilentMic, true);
            else Note(withMic ? "Записываются все звуки выбранного выхода и ваш микрофон. Кнопка отключения звука в звонке не выключает микрофон здесь."
                             : "Записываются все звуки выбранного выхода. Ваш микрофон выключен.", false);
        }

        void Finish(string error)
        {
            var ended = session;
            session = null;
            try { ended.Dispose(); }
            catch (Exception e) { error = "Не удалось завершить сохранение. " + e.Message; }
            lastFile = ended.PathName;
            FollowRecording(lastFile);
            if (liveJob != null) liveJob.Finish();
            UpdateLiveText();
            if (lastFile == null) livePanel.Visibility = Visibility.Collapsed;
            ShowTime(ended.Frames);
            Window.Title = "Звукозапись";
            SetButtons();
            if (error != null)
            {
                State("Запись прервана", "#FFC271");
                Note(lastFile == null ? "Проверьте устройства и нажмите «Обновить»." : "Проверьте сохранённую часть в папке «Мои записи».", true);
                Alert(error + Environment.NewLine + Environment.NewLine + note.Text);
            }
            else if (lastFile == null)
            {
                State("Готово к записи", "#88E3C9");
                Note(Hint, false);
            }
            else
            {
                State("Запись сохранена", "#88E3C9");
                string name = ended.Parts == 1 ? Path.GetFileName(lastFile) : "Файлов в папке «Мои записи» — " + ended.Parts;
                bool missing = !ended.HeardOutput || (ended.UsedMic && !ended.HeardMic);
                string result = !ended.HeardOutput ? "С выбранного выхода не было сигнала."
                    : missing ? "С микрофона не было сигнала." : "Сохранено в папке «Мои записи».";
                Note(name + Environment.NewLine + result, missing);
                play.ToolTip = lastFile;
            }
        }

        void State(string text, string color)
        {
            status.Text = text;
            Find<Ellipse>("StatusDot").Fill = Palette.Color(color);
        }

        void Note(string text, bool warn)
        {
            if (note.Text == text) return;
            note.Text = text;
            note.Foreground = Palette.Color(warn ? "#925012" : "#61657D");
            Find<System.Windows.Shapes.Path>("NoteIcon").Stroke = note.Foreground;
        }

        void ShowTime(long frames)
        {
            long seconds = frames / Timeline.Rate;
            string text = String.Format("{0:00}:{1:00}:{2:00}", seconds / 3600, seconds / 60 % 60, seconds % 60);
            if (timerText.Text != text) timerText.Text = text;
            if (take != null && live)
            {
                string title = "● " + text + " — Звукозапись";
                if (Window.Title != title) Window.Title = title;
            }
        }

        void Alert(string text)
        {
            MessageBox.Show(Window, text, "Звукозапись", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        void OnClose(object sender, CancelEventArgs args)
        {
            if (session == null)
            {
                if (captions.Busy)
                {
                    if (MessageBox.Show(Window, "Расшифровка ещё идёт. Прервать её и выйти? Аудиозапись сохранится.",
                        "Звукозапись", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    {
                        args.Cancel = true;
                        return;
                    }
                    captions.CancelAll();
                }
                if (library != null) { library.Dispose(); library = null; }
                return;
            }
            if (!closing && MessageBox.Show(Window, "Завершить запись, сохранить файл и закрыть приложение?",
                    "Звукозапись", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                args.Cancel = true;
                return;
            }
            closing = true;
            timer.Stop();
            string error = null;
            if (take != null)
            {
                take.Stop();
                if (!take.Wait(4000))
                {
                    args.Cancel = true;
                    closing = false;
                    timer.Start();
                    Alert("Устройство пока не ответило. Дождитесь окончания сохранения.");
                    return;
                }
                error = take.Error;
                take = null;
            }
            if (session != null) Finish(error);
            if (captions.Busy)
            {
                args.Cancel = true;
                waitingToClose = true;
                Window.Content = recorderPage;
                ((FrameworkElement)recorderPage).IsEnabled = false;
                State("Сохраняем текст…", "#C0BAFF");
            }
        }
    }
}
