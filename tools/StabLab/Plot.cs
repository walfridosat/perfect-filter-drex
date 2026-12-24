using System.IO.Compression;

namespace StabLab;

// Tiny RGB canvas with anti-aliased-ish lines and a PNG writer (no external packages).
public sealed class Canvas
{
    public readonly int W, H;
    readonly byte[] px;
    public Canvas(int w, int h, byte r = 255, byte g = 255, byte b = 255)
    {
        W = w; H = h; px = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++) { px[3 * i] = r; px[3 * i + 1] = g; px[3 * i + 2] = b; }
    }

    public void Dot(double x, double y, (byte r, byte g, byte b) c, double alpha = 1, int rad = 0)
    {
        int cx = (int)Math.Round(x), cy = (int)Math.Round(y);
        for (int dy = -rad; dy <= rad; dy++)
            for (int dx = -rad; dx <= rad; dx++)
            {
                int xx = cx + dx, yy = cy + dy;
                if (xx < 0 || yy < 0 || xx >= W || yy >= H) continue;
                int i = 3 * (yy * W + xx);
                px[i] = (byte)(px[i] * (1 - alpha) + c.r * alpha);
                px[i + 1] = (byte)(px[i + 1] * (1 - alpha) + c.g * alpha);
                px[i + 2] = (byte)(px[i + 2] * (1 - alpha) + c.b * alpha);
            }
    }

    public void Line(double x0, double y0, double x1, double y1, (byte, byte, byte) c, double alpha = 1, int rad = 0)
    {
        double len = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
        int steps = Math.Max(1, (int)Math.Ceiling(len * 2));
        for (int s = 0; s <= steps; s++) { double t = (double)s / steps; Dot(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, c, alpha, rad); }
    }

    public void Save(string path)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, W); WriteBE(ihdr, 4, H); ihdr[8] = 8; ihdr[9] = 2; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        Chunk(fs, "IHDR", ihdr);
        using var raw = new MemoryStream();
        for (int y = 0; y < H; y++) { raw.WriteByte(0); raw.Write(px, y * W * 3, W * 3); }
        using var comp = new MemoryStream();
        using (var z = new ZLibStream(comp, CompressionLevel.Optimal, true)) { raw.Position = 0; raw.CopyTo(z); }
        Chunk(fs, "IDAT", comp.ToArray());
        Chunk(fs, "IEND", Array.Empty<byte>());
    }

    static void WriteBE(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; WriteBE(len, 0, data.Length); s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type); s.Write(t); s.Write(data);
        uint crc = Crc(t, 0xFFFFFFFF); crc = Crc(data, crc) ^ 0xFFFFFFFF;
        var cb = new byte[4]; WriteBE(cb, 0, (int)crc); s.Write(cb);
    }

    static uint[] table;
    static uint Crc(byte[] d, uint c)
    {
        if (table == null)
        {
            table = new uint[256];
            for (uint n = 0; n < 256; n++) { uint v = n; for (int k = 0; k < 8; k++) v = (v & 1) != 0 ? 0xEDB88320 ^ (v >> 1) : v >> 1; table[n] = v; }
        }
        foreach (byte b in d) c = table[(c ^ b) & 0xFF] ^ (c >> 8);
        return c;
    }
}
