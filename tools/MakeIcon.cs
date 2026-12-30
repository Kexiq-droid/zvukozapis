using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Build with csc /r:System.Drawing.dll /out:build\MakeIcon.exe tools\MakeIcon.cs
// From the project root run build\MakeIcon.exe
internal static class MakeIcon
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
    private static readonly float[] Heights = { .23f, .47f, .68f, .37f, .18f };

    private static Bitmap Draw(int size)
    {
        const int scale = 8;
        int side = size * scale;
        using (var large = new Bitmap(side, side, PixelFormat.Format32bppPArgb))
        using (Graphics g = Graphics.FromImage(large))
        using (var background = new LinearGradientBrush(new Rectangle(0, 0, side, side),
            Color.FromArgb(100, 87, 238), Color.FromArgb(69, 53, 189), 45f))
        using (var tile = new GraphicsPath())
        {
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float margin = size <= 24 ? 0 : (float)Math.Round(.025 * size) * scale;
            float diameter = side * .45f;
            float far = side - margin - diameter;
            tile.AddArc(margin, margin, diameter, diameter, 180, 90);
            tile.AddArc(far, margin, diameter, diameter, 270, 90);
            tile.AddArc(far, far, diameter, diameter, 0, 90);
            tile.AddArc(margin, far, diameter, diameter, 90, 90);
            tile.CloseFigure();
            g.FillPath(background, tile);

            // Snap the small glyphs to the grid so adjacent bars remain distinct.
            float spacing = scale * Math.Max(3, (int)Math.Round(size * .15));
            float width = scale * Math.Max(2, (int)Math.Round(size * .09));
            using (var pen = new Pen(Color.White, width))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                for (int i = 0; i < Heights.Length; ++i)
                {
                    float x = side / 2f + (i - 2) * spacing;
                    if (i != 2 && (int)(width / scale) % 2 == 1)
                        x -= Math.Sign(i - 2) * scale / 2f;
                    float half = (side * Heights[i] - width) / 2f;
                    g.DrawLine(pen, x, side / 2f - half, x, side / 2f + half);
                }
            }
            var icon = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var target = Graphics.FromImage(icon))
            {
                target.InterpolationMode = InterpolationMode.HighQualityBicubic;
                target.PixelOffsetMode = PixelOffsetMode.Half;
                target.DrawImage(large, new Rectangle(0, 0, size, size));
            }
            return icon;
        }
    }

    private static byte[] Frame(int size)
    {
        using (Bitmap icon = Draw(size))
        using (var buffer = new MemoryStream())
        using (var b = new BinaryWriter(buffer))
        {
            if (size >= 128)
                icon.Save(buffer, ImageFormat.Png);
            else
            {
                // BITMAPINFOHEADER followed by bottom-up BGRA and a DWORD-aligned AND mask.
                b.Write(40); b.Write(size); b.Write(size * 2);
                b.Write((short)1); b.Write((short)32);
                b.Write(new byte[24]);
                int stride = (size + 31) / 32 * 4;
                byte[] mask = new byte[size * stride];
                for (int row = 0; row < size; ++row)
                    for (int x = 0; x < size; ++x)
                    {
                        Color pixel = icon.GetPixel(x, size - 1 - row);
                        b.Write(pixel.ToArgb());
                        if (pixel.A == 0) mask[row * stride + x / 8] |= (byte)(128 >> (x % 8));
                    }
                b.Write(mask);
            }
            return buffer.ToArray();
        }
    }

    public static void Main()
    {
        byte[][] frames = Array.ConvertAll(Sizes, Frame);
        using (var b = new BinaryWriter(File.Create(Path.Combine("src", "app.ico"))))
        {
            b.Write((short)0); b.Write((short)1); b.Write((short)Sizes.Length);
            int offset = 6 + 16 * Sizes.Length;
            for (int i = 0; i < Sizes.Length; ++i)
            {
                byte side = (byte)(Sizes[i] % 256);
                b.Write(side); b.Write(side); b.Write((short)0);
                b.Write((short)1); b.Write((short)32);
                b.Write(frames[i].Length); b.Write(offset);
                offset += frames[i].Length;
            }
            foreach (byte[] frame in frames) b.Write(frame);
        }
    }
}
