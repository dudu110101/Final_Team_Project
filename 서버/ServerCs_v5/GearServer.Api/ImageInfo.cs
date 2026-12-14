// Reads width/height from PNG and JPEG files and rejects files that are not valid PNG/JPEG.
// (Pillow does this in the Python server; this small reader avoids an extra image library.)
namespace GearServer;

public static class ImageInfo
{
    // returns (kind, width, height) or null when the bytes are not a usable PNG/JPEG
    public static (string Kind, int Width, int Height)? Read(byte[] d)
    {
        if (d.Length >= 8 && d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G' && d[4] == 0x0D && d[5] == 0x0A && d[6] == 0x1A && d[7] == 0x0A)
            return Png(d);
        if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8) return Jpeg(d);
        return null;
    }

    static uint[]? _table;
    static uint Crc32(byte[] data, int offset, int count)
    {
        if (_table == null)
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            _table = t;
        }
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < count; i++) crc = _table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    static uint BE32(byte[] d, int p) => ((uint)d[p] << 24) | ((uint)d[p + 1] << 16) | ((uint)d[p + 2] << 8) | d[p + 3];

    static (string, int, int)? Png(byte[] d)
    {
        int pos = 8; int w = 0, h = 0; bool first = true, end = false;
        while (pos + 12 <= d.Length)
        {
            long len = BE32(d, pos);
            if (pos + 12 + len > d.Length) return null;             // truncated
            var type = System.Text.Encoding.ASCII.GetString(d, pos + 4, 4);
            if (BE32(d, pos + 8 + (int)len) != Crc32(d, pos + 4, 4 + (int)len)) return null;   // corrupt chunk
            if (first)
            {
                if (type != "IHDR" || len != 13) return null;
                w = (int)BE32(d, pos + 8); h = (int)BE32(d, pos + 12);
                first = false;
            }
            if (type == "IEND") { end = true; break; }
            pos += 12 + (int)len;
        }
        if (!end || w <= 0 || h <= 0) return null;
        return ("PNG", w, h);
    }

    static (string, int, int)? Jpeg(byte[] d)
    {
        int pos = 2;
        while (pos + 4 <= d.Length)
        {
            if (d[pos] != 0xFF) { pos++; continue; }
            int marker = d[pos + 1];
            if (marker == 0xFF) { pos++; continue; }
            if (marker == 0xD9 || marker == 0xDA) return null;      // end/scan before any frame header
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8)) { pos += 2; continue; }
            int len = (d[pos + 2] << 8) | d[pos + 3];
            if (len < 2 || pos + 2 + len > d.Length) return null;
            bool sof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (sof)
            {
                if (len < 8) return null;
                int h = (d[pos + 5] << 8) | d[pos + 6];
                int w = (d[pos + 7] << 8) | d[pos + 8];
                return w > 0 && h > 0 ? ("JPEG", w, h) : null;
            }
            pos += 2 + len;
        }
        return null;
    }
}
