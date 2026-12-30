using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MeetingAudio
{
    // Render off screen. UI_TEST has only synthetic endpoints. In the actual
    // executable smoke test we inspect the idle window and never click Record.
    internal static class ViewTests
    {
        static Window window;
        static T Get<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }

        static void Snapshot(string name, int width, int height)
        {
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var d = drawing.RenderOpen())
            {
                d.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
                d.DrawRectangle(new VisualBrush(root) { ViewboxUnits=BrushMappingMode.Absolute, Viewbox=new Rect(0, 0, width, height) },
                    null, new Rect(0, 0, width, height));
            }
            bmp.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var file = File.Create(Path.Combine("build", name + ".png"))) png.Save(file);
        }

#if UI_TEST
        static void Click(string name)
        {
            var button = Get<Button>(name);
            if (!button.IsEnabled || button.Visibility != Visibility.Visible) throw new Exception("Unavailable " + name);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        static void WaitFor(string status, string duration)
        {
            var watch = Stopwatch.StartNew();
            while (Get<TextBlock>("Status").Text != status || (duration != null && Get<TextBlock>("Clock").Text != duration))
            {
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                if (watch.ElapsedMilliseconds > 5000) throw new Exception("Timeout waiting for " + status);
                System.Threading.Thread.Sleep(10);
            }
            Console.WriteLine("PASS " + status);
        }
#endif
        [STAThread]
        public static int Main()
        {
            try
            {
                var app = new Application();
#if UI_TEST
                string path = Path.Combine(Path.GetTempPath(), "MeetingUi-" + Guid.NewGuid().ToString("N"));
                window = new RecorderView(path).Window;
                Snapshot("ui-ready",626,634);
                Click("Refresh");
                Click("MainAction");
                WaitFor("Идёт запись", "00:00:01");
                Snapshot("ui-recording",626,634);
                Click("Secondary");
                WaitFor("На паузе",null);
                Get<ComboBox>("Mic").SelectedIndex = 1;
                Snapshot("ui-paused",474,568);
                Click("Secondary");
                WaitFor("Идёт запись",null);
                Click("MainAction");
                WaitFor("Запись сохранена",null);
                Snapshot("ui-complete",626,634);
                string[] files = Directory.GetFiles(path,"*.wav");
                if (files.Length != 1 || Wasapi.Live != 0 || Wasapi.Microphones != 1 ||
                    Get<Button>("Play").Visibility != Visibility.Visible)
                    throw new Exception("Recorder end state");
                using (var sound = new System.Media.SoundPlayer(files[0])) sound.Load();
                if (new FileInfo(files[0]).Length < 96044) throw new Exception("Too short");
                File.Delete(files[0]);
                Directory.Delete(path);
                Console.WriteLine("PASS UI lifecycle, file load");
#else
                var assembly = Assembly.LoadFrom("Звукозапись.exe");
                var type = assembly.GetType("MeetingAudio.RecorderView", true);
                var view = Activator.CreateInstance(type, new object[] { Path.GetFullPath("Записи") });
                window = (Window)type.GetField("Window").GetValue(view);
                Snapshot("app",626,699);
                Console.WriteLine("Idle EXE: " + Get<TextBlock>("Status").Text);
                Console.WriteLine("Out: " + Get<ComboBox>("Output").SelectedItem);
                Console.WriteLine("Mic: " + Get<ComboBox>("Mic").SelectedItem);
                Console.WriteLine("Note: " + Get<TextBlock>("Note").Text);
                if (window.Icon == null || Get<Button>("Folder") == null) throw new Exception("Missing resource");
#endif
                window.Close();
                app.Shutdown();
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 1; }
        }
    }
}
