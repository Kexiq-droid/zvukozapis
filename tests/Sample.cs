using System;
using System.Globalization;
using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;

namespace MeetingAudio
{
    // Generate Russian test speech locally. No playback and no audio devices.
    static class Sample
    {
        static int Main()
        {
            string path = Path.GetFullPath("build/Проверка речи.wav");
            using (var voice = new SpeechSynthesizer())
            {
                voice.SelectVoiceByHints(VoiceGender.Female, VoiceAge.Adult, 0, new CultureInfo("ru-RU"));
                Console.WriteLine(voice.Voice.Name);
                var format = new SpeechAudioFormatInfo(48000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
                using (var target = new MemoryStream())
                {
                    voice.SetOutputToAudioStream(target, format);
                    voice.Speak("Добрый день! Сегодня мы проверяем, как работает запись нашей встречи.");
                    voice.Speak("Следующее совещание состоится в понедельник в десять часов утра.");
                    voice.Speak("Спасибо за внимание, до свидания.");
                    voice.SetOutputToNull();
                    var pcm = target.ToArray();
                    if (pcm.Length < 480000) throw new Exception("Test audio too short");
                    if (File.Exists(path)) File.Delete(path);
                    using (var writer = new WaveFile(path)) writer.Write(pcm, pcm.Length / 2);
                    Console.WriteLine("Seconds: " + pcm.Length / 96000.0);
                }
            }
            return 0;
        }
    }
}
