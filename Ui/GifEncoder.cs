using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace D365.OnPrem.McpServer.Ui
{
    /// <summary>
    /// A small animated GIF writer: a 256-colour palette per frame, and only the changed rectangle after the first frame.
    /// Pixels are 0xRRGGBB (any alpha is ignored).
    /// </summary>
    public sealed class GifEncoder
    {
        private readonly Stream _out;
        private readonly int _width, _height;
        private int[] _previous;

        public GifEncoder(Stream output, int width, int height)
        {
            _out = output;
            _width = width;
            _height = height;
            Ascii("GIF89a");
            Word(width); Word(height);
            _out.Write(new byte[] { 0x00, 0, 0 }, 0, 3);
            _out.Write(new byte[] { 0x21, 0xFF, 0x0B }, 0, 3);
            Ascii("NETSCAPE2.0");
            _out.Write(new byte[] { 3, 1, 0, 0, 0 }, 0, 5); // repeat forever
        }

        public void Add(int[] pixels, int delayMs)
        {
            if (pixels.Length != _width * _height) throw new ArgumentException("Frame size does not match.");
            int left = 0, top = 0, right = _width - 1, bottom = _height - 1;
            if (_previous != null)
            {
                left = _width; top = _height; right = -1; bottom = -1;
                for (var y = 0; y < _height; y++)
                    for (var x = 0; x < _width; x++)
                        if (((pixels[y * _width + x] ^ _previous[y * _width + x]) & 0xFFFFFF) != 0)
                        {
                            if (x < left) left = x;
                            if (x > right) right = x;
                            if (y < top) top = y;
                            bottom = y;
                        }
                if (right < 0) { left = top = right = bottom = 0; } // identical: repeat one pixel to hold the delay
            }
            _previous = pixels;

            int w = right - left + 1, h = bottom - top + 1;
            var region = new int[w * h];
            for (var y = 0; y < h; y++) Array.Copy(pixels, (top + y) * _width + left, region, y * w, w);
            var palette = Palette(region);
            var indexes = Map(region, palette);

            var delay = Math.Max(2, delayMs / 10);
            _out.Write(new byte[] { 0x21, 0xF9, 4, 0x04, (byte)delay, (byte)(delay >> 8), 0, 0 }, 0, 8); // keep the picture underneath
            _out.WriteByte(0x2C);
            Word(left); Word(top); Word(w); Word(h);
            _out.WriteByte(0x87); // local colour table of 256
            for (var i = 0; i < 256; i++)
            {
                var c = i < palette.Count ? palette[i] : 0;
                _out.WriteByte((byte)(c >> 16)); _out.WriteByte((byte)(c >> 8)); _out.WriteByte((byte)c);
            }
            Compress(indexes);
        }

        public void Finish() => _out.WriteByte(0x3B);

        private void Ascii(string text) { foreach (var c in text) _out.WriteByte((byte)c); }
        private void Word(int value) { _out.WriteByte((byte)value); _out.WriteByte((byte)(value >> 8)); }

        private static int Key(int c) => ((c >> 9) & 0x7C00) | ((c >> 6) & 0x3E0) | ((c >> 3) & 0x1F);

        // The most used colours, counted at 5 bits a channel, each shown as the average of what fell into it.
        // Screenshots of a web form have few colours, so this keeps text sharp without dithering.
        private static List<int> Palette(int[] pixels)
        {
            var count = new int[32768];
            var r = new long[32768]; var g = new long[32768]; var b = new long[32768];
            foreach (var p in pixels)
            {
                var k = Key(p);
                count[k]++; r[k] += (p >> 16) & 255; g[k] += (p >> 8) & 255; b[k] += p & 255;
            }
            return Enumerable.Range(0, 32768).Where(k => count[k] > 0).OrderByDescending(k => count[k]).Take(256)
                .Select(k => (int)(r[k] / count[k]) << 16 | (int)(g[k] / count[k]) << 8 | (int)(b[k] / count[k])).ToList();
        }

        private static byte[] Map(int[] pixels, List<int> palette)
        {
            var cache = new int[32768];
            for (var i = 0; i < cache.Length; i++) cache[i] = -1;
            var result = new byte[pixels.Length];
            for (var i = 0; i < pixels.Length; i++)
            {
                var k = Key(pixels[i]);
                if (cache[k] < 0)
                {
                    int best = 0, distance = int.MaxValue;
                    for (var n = 0; n < palette.Count; n++)
                    {
                        var dr = ((pixels[i] >> 16) & 255) - ((palette[n] >> 16) & 255);
                        var dg = ((pixels[i] >> 8) & 255) - ((palette[n] >> 8) & 255);
                        var db = (pixels[i] & 255) - (palette[n] & 255);
                        var d = dr * dr + dg * dg + db * db;
                        if (d < distance) { distance = d; best = n; }
                    }
                    cache[k] = best;
                }
                result[i] = (byte)cache[k];
            }
            return result;
        }

        // Variable-width LZW as GIF defines it: 9 to 12 bits, in blocks of at most 255 bytes.
        private void Compress(byte[] data)
        {
            const int clear = 256, end = 257;
            var block = new byte[255];
            int used = 0, bits = 0, pending = 0, size = 9, next = 258;
            var table = new Dictionary<int, int>();

            void Byte(int value)
            {
                block[used++] = (byte)value;
                if (used == 255) { _out.WriteByte(255); _out.Write(block, 0, 255); used = 0; }
            }
            void Emit(int code)
            {
                pending |= code << bits;
                bits += size;
                while (bits >= 8) { Byte(pending & 255); pending >>= 8; bits -= 8; }
            }

            _out.WriteByte(8);
            Emit(clear);
            int prefix = data[0];
            for (var i = 1; i < data.Length; i++)
            {
                var key = prefix << 8 | data[i];
                if (table.TryGetValue(key, out var code)) { prefix = code; continue; }
                Emit(prefix);
                if (next < 4096)
                {
                    table[key] = next++;
                    if (next > 1 << size && size < 12) size++;
                }
                else
                {
                    Emit(clear);
                    table.Clear(); size = 9; next = 258;
                }
                prefix = data[i];
            }
            Emit(prefix);
            Emit(end);
            if (bits > 0) Byte(pending & 255);
            if (used > 0) { _out.WriteByte((byte)used); _out.Write(block, 0, used); }
            _out.WriteByte(0);
        }
    }
}
