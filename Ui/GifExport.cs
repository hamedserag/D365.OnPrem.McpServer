using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace D365.OnPrem.McpServer.Ui
{
    /// <summary>Turns a recorded run into an animated GIF with the same markers the player draws, for bug reports.</summary>
    public static class GifExport
    {
        private const int Caption = 56;

        /// <summary>Writes run.gif beside the run's pictures and returns its path.</summary>
        public static string Write(UiRunStore store, string id, int width = 1280, double secondsPerStep = 2)
        {
            var run = store.Get(id);
            width = Math.Max(640, Math.Min(1600, width));
            var delay = (int)(Math.Max(0.5, Math.Min(10, secondsPerStep)) * 1000);
            var scale = width / (double)(int)run["viewport"]["w"];
            var height = (int)Math.Round((int)run["viewport"]["h"] * scale) + Caption;
            var folder = store.Folder(id);
            var path = Path.Combine(folder, "run.gif");
            var frames = 0;

            using (var file = File.Create(path))
            {
                var gif = new GifEncoder(file, width, height);
                var steps = (JArray)run["steps"];
                foreach (JObject step in steps)
                {
                    var before = (string)step["before"];
                    var after = (string)step["after"];
                    if (before != null)
                    {
                        gif.Add(Render(Path.Combine(folder, before), step, run, steps.Count, width, height, scale, true, false), delay);
                        frames++;
                    }
                    if (after == null && before != null) continue;
                    // After a click the old position means nothing, so the result is shown without a marker.
                    var marked = before == null || (string)step["kind"] != "click";
                    gif.Add(Render(after == null ? null : Path.Combine(folder, after), step, run, steps.Count, width, height, scale, marked, true), before == null ? delay : delay * 3 / 4);
                    frames++;
                }
                if (frames == 0) throw new InvalidOperationException("This run has no steps to export.");
                gif.Finish();
            }
            return path;
        }

        private static int[] Render(string picture, JObject step, JObject run, int total, int width, int height, double scale, bool marker, bool result)
        {
            using (var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(frame))
            {
                g.Clear(Color.White);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                if (picture != null && File.Exists(picture))
                    using (var source = Image.FromFile(picture))
                        g.DrawImage(source, new Rectangle(0, 0, width, height - Caption));

                var passed = (bool?)step["passed"] ?? true;
                if (marker && step["box"] is JObject box)
                {
                    var area = new RectangleF((float)((double)box["x"] * scale), (float)((double)box["y"] * scale), (float)((double)box["w"] * scale), (float)((double)box["h"] * scale));
                    var colour = result && !passed ? Color.FromArgb(194, 59, 50) : Color.FromArgb(232, 89, 12);
                    using (var glow = new Pen(Color.FromArgb(70, colour), 10)) g.DrawRectangle(glow, area.X, area.Y, area.Width, area.Height);
                    using (var pen = new Pen(colour, 3)) g.DrawRectangle(pen, area.X, area.Y, area.Width, area.Height);
                    var kind = (string)step["kind"];
                    if (kind == "click" || kind == "fill") Pointer(g, area.X + area.Width / 2, area.Y + area.Height / 2);
                }

                var bar = new Rectangle(0, height - Caption, width, Caption);
                using (var brush = new SolidBrush(passed || !result ? Color.FromArgb(30, 30, 30) : Color.FromArgb(150, 40, 34))) g.FillRectangle(brush, bar);
                var user = (string)step["user"] == "admin" ? "" : "  [" + (string)step["user"] + "]";
                var text = $"{(string)run["case"]}  |  Step {(int)step["n"]}/{total}{user}: {(string)step["caption"]}" +
                           (result ? (passed ? "  |  PASS" : "  |  FAIL: " + (string)step["error"]) : "");
                using (var font = new Font("Segoe UI", 12f))
                using (var format = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                    g.DrawString(text, font, Brushes.White, new RectangleF(12, bar.Y, width - 24, Caption), format);

                var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var pixels = new int[width * height];
                Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); // 32-bit rows have no padding
                frame.UnlockBits(data);
                return pixels;
            }
        }

        private static void Pointer(Graphics g, float x, float y)
        {
            var shape = new[] { new PointF(x, y), new PointF(x + 19, y + 16), new PointF(x + 10, y + 17), new PointF(x + 15, y + 26), new PointF(x + 11, y + 28), new PointF(x + 6, y + 18), new PointF(x, y + 24) };
            g.FillPolygon(Brushes.White, shape);
            using (var pen = new Pen(Color.Black, 1.5f)) g.DrawPolygon(pen, shape);
        }
    }
}
