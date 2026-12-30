using System;
using System.Windows;
using System.Windows.Media;

namespace MeetingAudio
{
    internal static class Palette
    {
        public static SolidColorBrush Color(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        public static double Level(float amplitude)
        {
            return Math.Min(1, Math.Max(0, 1 + Math.Log10(Math.Max(0.00001f, amplitude)) / 3.1));
        }
    }

    internal sealed class LevelMeter : FrameworkElement
    {
        static readonly Brush off = Palette.Color("#E1E3EE"), on = Palette.Color("#6652EA"),
                              high = Palette.Color("#F1A13F"), full = Palette.Color("#E94F66");
        double value;
        public void Update(float level)
        {
            value = level < 0 ? 0 : Math.Max(Palette.Level(level), value - .085);
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            int n = (int)Math.Ceiling(value * 15);
            for (int i = 0; i < 15; ++i)
                dc.DrawRoundedRectangle(i >= n ? off : i == 14 ? full : i > 11 ? high : on, null,
                    new Rect(i * 6, 0, 4, 10), 1.8, 1.8);
        }
    }

    internal sealed class Waveform : FrameworkElement
    {
        static readonly Brush idle = Palette.Color("#565379"), tick = Palette.Color("#77729C"),
                              loud = Palette.Color("#ACA4FF"), medium = Palette.Color("#8683EA");
        readonly double[] history = new double[140];
        int next;
        public void Clear()
        {
            Array.Clear(history, 0, history.Length);
            InvalidateVisual();
        }

        public void Push(float peak)
        {
            history[next] = Math.Pow(Palette.Level(peak), 1.55);
            next = (next + 1) % history.Length;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            int bars = Math.Min(history.Length, (int)(ActualWidth / 6));
            if (bars < 1) return;
            double gap = ActualWidth / bars;
            double center = ActualHeight * .5;
            for (int i = 0; i < bars; ++i)
            {
                double v = history[(next + history.Length - bars + i) % history.Length];
                bool major = (bars / 2 - i) % 10 == 0;
                double h = Math.Max(major ? 7 : 3, v * Math.Min(116, ActualHeight - 3));
                Brush fill = v > .34 ? loud : v > 0 ? medium : major ? tick : idle;
                dc.DrawRoundedRectangle(fill, null, new Rect((i + .5) * gap - 1.5, center - h / 2, 3, h), 1.5, 1.5);
            }
        }
    }
}
