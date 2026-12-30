using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace MeetingAudio
{
    internal sealed class CueRow : INotifyPropertyChanged
    {
        public readonly Cue Value;
        public CueRow(Cue value) { Value = value; }
        public string Time { get { return AudioTrack.Clock(Value.StartMs / 1000.0); } }
        public string Text { get { return Value.Text; } }
        public string Speaker { get { return Value.Speaker; } }
        public bool CanRename { get; set; }
        public string DisplayText { get { return Value.DisplayText; } }
        public Visibility LabelVisibility { get { return String.IsNullOrEmpty(Speaker) ? Visibility.Collapsed : Visibility.Visible; } }
        public event PropertyChangedEventHandler PropertyChanged;
        public void RefreshSpeaker()
        {
            if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(String.Empty));
        }
    }

    internal sealed partial class LibraryView
    {
        internal static Func<Window, bool> ConfirmRetake = owner => MessageBox.Show(owner,
            "Расшифровать встречу заново? Указанные вами имена сохранятся. После успешной обработки программа заменит TXT и SRT.",
            "Расшифровка", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        Captions captions;
        ListBox cues;
        Grid textPane;
        Button transcribeAll;
        TextBlock transcriptState;
        Cue pendingCue;
        int speakerRevision;
        bool showingSavedText;
        Grid speakerEditor;
        TextBox speakerName;
        CueRow editingSpeaker;
        Button speakerButton;
        public event Action<string, string, string> SpeakerRenamed;

        void InitTranscript(Captions jobs)
        {
            captions = jobs;
            cues = Get<ListBox>("CueList");
            textPane = Get<Grid>("TextPane");
            transcribeAll = Get<Button>("TranscribeAll");
            transcriptState = Get<TextBlock>("TranscriptState");
            speakerEditor = Get<Grid>("SpeakerEditor");
            speakerName = Get<TextBox>("SpeakerName");
            speakerName.TextChanged += delegate { Get<TextBlock>("RenameError").Visibility = Visibility.Collapsed; };
            Get<Button>("CancelSpeaker").Click += delegate { CloseSpeakerEditor(); };
            Get<Button>("SaveSpeaker").Click += delegate { SaveSpeaker(); };
            Get<Button>("AllTracks").Click += delegate { ShowList(); };
            transcribeAll.Click += delegate { Batch(); };
            Get<Button>("RetryText").Click += delegate
            {
                if (track == null) return;
                PausePlayback();
                if (Captions.HasSavedText(track.FilePath) && !ConfirmRetake(Window.GetWindow(Page)))
                    return;
                ShowText(true);
            };
            Get<Button>("CancelText").Click += delegate
            {
                CaptionJob job = captions.Find(track.FilePath);
                if (job != null)
                {
                    transcriptState.Text = "Отменяем расшифровку…";
                    captions.Cancel(job);
                }
            };
            Get<Button>("CopyText").Click += delegate
            {
                try
                {
                    Clipboard.SetText(String.Join(Environment.NewLine, cues.Items.Cast<CueRow>().Select(r => r.DisplayText)));
                    transcriptState.Text = "Текст скопирован";
                }
                catch (Exception ex) { transcriptState.Text = "Не удалось скопировать. " + ex.Message; }
            };
            Get<Button>("OpenText").Click += delegate
            {
                PausePlayback();
                try
                {
                    string path = Transcription.TextPath(track.FilePath);
                    if (!File.Exists(path)) throw new FileNotFoundException("Текстовый файл не найден.");
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Exception ex) { transcriptState.Text = "Не удалось открыть TXT. " + ex.Message; }
            };
            cues.AddHandler(Button.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e)
            {
                var button = e.OriginalSource as Button;
                var row = button == null ? null : button.DataContext as CueRow;
                if (row == null) return;
                e.Handled = true;
                if (button.Name == "RenameSpeaker") EditSpeaker(button, row);
                else if (button.Name == "SeekCue") SeekCue(row.Value);
            }));
            captions.Changed += OnJob;
        }

        void EditSpeaker(Button button, CueRow row)
        {
            if (!row.CanRename || row.Value.SpeakerId <= 0 || captions.Find(track.FilePath) != null) return;
            PausePlayback();
            editingSpeaker = row;
            speakerButton = button;
            int count = cues.Items.Cast<CueRow>().Count(r => r.Value.SpeakerId == row.Value.SpeakerId);
            Get<TextBlock>("RenameHint").Text = "Имя изменится во всех репликах этого голоса в текущей записи. Всего реплик — " + count + ".";
            speakerName.Text = row.Speaker;
            Get<TextBlock>("RenameError").Visibility = Visibility.Collapsed;
            speakerEditor.Visibility = Visibility.Visible;
            Get<Grid>("LibraryBody").IsEnabled = false;
            speakerName.Focus();
            speakerName.SelectAll();
        }

        void CloseSpeakerEditor()
        {
            speakerEditor.Visibility = Visibility.Collapsed;
            Get<Grid>("LibraryBody").IsEnabled = true;
            if (speakerButton != null && speakerButton.DataContext == editingSpeaker) speakerButton.Focus();
            else cues.Focus();
            editingSpeaker = null;
            speakerButton = null;
        }

        void SaveSpeaker()
        {
            if (editingSpeaker == null) return;
            var row = editingSpeaker;
            string before = row.Speaker;
            string name = speakerName.Text.Trim();
            if (before == name) { CloseSpeakerEditor(); return; }
            try
            {
                Transcription.RenameSpeaker(track.FilePath, cues.Items.Cast<CueRow>().Select(r => r.Value).ToList(),
                                            row.Value.SpeakerId, name);
            }
            catch (Exception ex)
            {
                var error = Get<TextBlock>("RenameError");
                error.Text = ex is ArgumentException ? ex.Message : "Не удалось сохранить имя. " + ex.Message;
                error.Visibility = Visibility.Visible;
                speakerName.Focus();
                return;
            }
            foreach (CueRow item in cues.Items)
                if (item.Value.SpeakerId == row.Value.SpeakerId) item.RefreshSpeaker();
            if (SpeakerRenamed != null) SpeakerRenamed(track.FilePath, before, name);
            CloseSpeakerEditor();
            Report("Имя обновлено во всех репликах и сохранено в TXT и SRT.", false, false);
        }

        void SeekCue(Cue cue)
        {
            PausePlayback();
            if (!opened)
            {
                if (player != null) pendingCue = cue;
                return;
            }
            pendingCue = null;
            seek.Value = Math.Min(seek.Maximum, cue.StartMs / 1000.0);
            SeekToThumb();
            Highlight(seek.Value);
        }

        void Highlight(double time)
        {
            if (textPane.Visibility != Visibility.Visible || cues.Items.Count == 0) return;
            // Windows can return the packet just before the point requested
            // when seeking PCM audio. Keep the chosen cue highlighted there.
            long ms = (long)Math.Round(time * 1000);
            var selected = cues.SelectedItem as CueRow;
            if (selected != null && ms < selected.Value.StartMs && selected.Value.StartMs - ms <= 280) return;
            int low = 0, high = cues.Items.Count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (((CueRow)cues.Items[mid]).Value.StartMs <= ms) low = mid + 1;
                else high = mid - 1;
            }
            if (high == cues.SelectedIndex) return;
            cues.SelectedIndex = high;
            if (high >= 0 && !cues.IsMouseOver) cues.ScrollIntoView(cues.SelectedItem);
        }

        void ShowList()
        {
            pendingCue = null;
            showingSavedText = false;
            textPane.Visibility = Visibility.Collapsed;
            Get<Grid>("ListHeader").Visibility = Get<Border>("ListPane").Visibility = Visibility.Visible;
            cues.Items.Clear();
            UpdateAction();
        }

        void UpdateAction()
        {
            int count = captions.FileCount;
            bool busy = count > 0;
            if (!busy) count = tracks.Items.Cast<AudioTrack>().Count(t => !t.HasTranscript);
            transcribeAll.Visibility = busy || count > 1 ? Visibility.Visible : Visibility.Collapsed;
            transcribeAll.Content = (busy ? "Отменить все (" : "Расшифровать все (") + count + ")";
            transcribeAll.ToolTip = busy ? "Остановить обработку файлов. Готовые тексты сохранятся."
                : "Обработать по очереди только записи без текста";
        }

        void Batch()
        {
            if (captions.FileCount > 0)
            {
                if (MessageBox.Show(Window.GetWindow(Page), "Отменить обработку оставшихся файлов? Готовые расшифровки сохранятся.",
                    "Расшифровка", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    captions.CancelFiles();
                return;
            }
            PausePlayback();
            foreach (AudioTrack audio in tracks.Items)
            {
                if (captions.Find(audio.FilePath) != null || Captions.HasSavedText(audio.FilePath)) continue;
                audio.UpdateText(captions.Start(audio.FilePath, false));
            }
            UpdateAction();
        }

        void ShowText(bool retry)
        {
            if (track == null) return;
            PausePlayback();
            Get<Grid>("ListHeader").Visibility = Get<Border>("ListPane").Visibility = Visibility.Collapsed;
            textPane.Visibility = Visibility.Visible;
            cues.Items.Clear();
            speakerRevision = 0;
            var job = captions.Find(track.FilePath);
            bool retaking = retry || job != null;
            var existing = Transcription.Read(track.FilePath);
            showingSavedText = retaking && existing.Count > 0;
            if (existing.Count > 0)
            {
                AddRows(existing, !retaking);
                Highlight(seek.Value);
                if (!retaking)
                {
                    Report(existing.Any(c => !String.IsNullOrEmpty(c.Speaker))
                        ? "Нажмите на имя, чтобы изменить его, или на реплику, чтобы перейти к ней."
                        : "Для разделения по голосам нажмите «Заново».", false, false);
                    return;
                }
            }
            else if (!retaking && Captions.HasSavedText(track.FilePath))
            {
                Report("Не удалось прочитать таймкоды. Проверьте сохранённый текст.", false, true);
                return;
            }
            try
            {
                if (job == null) job = captions.Start(track.FilePath, false);
                OnJob(job);
            }
            catch (Exception ex)
            {
                showingSavedText = false;
                RefreshNames(true);
                Report(ex.Message, false, true);
            }
        }

        void RefreshNames(bool editable)
        {
            foreach (CueRow row in cues.Items)
            {
                row.CanRename = editable;
                row.RefreshSpeaker();
            }
        }

        void AddRows(List<Cue> rows, bool editable)
        {
            for (int i = cues.Items.Count; i < rows.Count; ++i)
                cues.Items.Add(new CueRow(rows[i]) { CanRename = editable });
        }

        void OnJob(CaptionJob job)
        {
            var item = tracks.Items.Cast<AudioTrack>().FirstOrDefault(t =>
                String.Equals(t.FilePath, job.Worker.WavePath, StringComparison.OrdinalIgnoreCase));
            if (item != null) item.UpdateText(job);
            if (job.Done || !job.Worker.IsLive) UpdateAction();
            if (track == null || !String.Equals(track.FilePath, job.Worker.WavePath, StringComparison.OrdinalIgnoreCase)) return;
            if (textPane.Visibility != Visibility.Visible) return;
            // A retake's provisional speaker numbers have no relation to the
            // old ones. Keep the saved transcript visible until names are final.
            if (showingSavedText)
            {
                if (!job.Done)
                {
                    Report(job.Message + " · Показана сохранённая версия", true, false);
                    return;
                }
                showingSavedText = false;
                if (job.Failed)
                {
                    RefreshNames(true);
                    Report(job.Message, false, true);
                    return;
                }
                pendingCue = null;
                cues.Items.Clear();
            }
            bool editable = job.Done && !job.Failed;
            if (speakerRevision != job.SpeakerRevision || editable)
            {
                speakerRevision = job.SpeakerRevision;
                RefreshNames(editable);
            }
            AddRows(job.Cues, editable);
            if (editable) Highlight(seek.Value);
            Report(job.Message, !job.Done, job.Failed);
        }

        void Report(string message, bool working, bool failed)
        {
            transcriptState.Text = message;
            transcriptState.Foreground = Palette.Color(failed ? "#925012" : "#5546CB");
            Get<Button>("CopyText").IsEnabled = cues.Items.Count > 0;
            Get<Button>("OpenText").Visibility = !working && File.Exists(Transcription.TextPath(track.FilePath))
                ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("CancelText").Visibility = working ? Visibility.Visible : Visibility.Collapsed;
            var retry = Get<Button>("RetryText");
            retry.Visibility = working ? Visibility.Collapsed : Visibility.Visible;
            retry.Content = failed ? "Повторить" : "Заново";
            retry.ToolTip = "Расшифровать эту запись заново";
            var hint = Get<TextBlock>("CueHint");
            hint.Visibility = cues.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = working ? "TinyASR обрабатывает речь на этом компьютере." : "Нет текста для отображения.";
        }
    }
}
