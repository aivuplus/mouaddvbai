namespace NOVA.Core.Psi;

/// <summary>
/// Reads the real picture size of a video stream from its own headers, so HD and SD come from the broadcast
/// and not from the declared service type (which many broadcasters set wrongly):
/// MPEG-2 sequence header, H.264 sequence parameter set, H.265 sequence parameter set.
/// Works on clear (not scrambled) elementary stream bytes only.
/// </summary>
public static class VideoResolution
{
    /// <summary>Looks for a sequence header in <paramref name="es"/> and returns the picture size, or (0, 0).</summary>
    /// <param name="codec">"MPEG-2", "H.264" or "H.265" (as the scanner names them).</param>
    public static (int Width, int Height) Find(ReadOnlySpan<byte> es, string codec)
    {
        for (int i = 0; i + 4 < es.Length; i++)
        {
            if (es[i] != 0 || es[i + 1] != 0 || es[i + 2] != 1) continue;
            byte b = es[i + 3];
            try
            {
                switch (codec)
                {
                    case "MPEG-2" when b == 0xB3 && i + 7 < es.Length:
                    {
                        int w = (es[i + 4] << 4) | (es[i + 5] >> 4), h = ((es[i + 5] & 0x0F) << 8) | es[i + 6];
                        if (Plausible(w, h)) return (w, h);
                        break;
                    }
                    case "H.264" when (b & 0x1F) == 7:
                    {
                        var r = H264Sps(Rbsp(es[(i + 4)..]));
                        if (Plausible(r.Width, r.Height)) return r;
                        break;
                    }
                    case "H.265" when ((b >> 1) & 0x3F) == 33 && i + 5 < es.Length:
                    {
                        var r = HevcSps(Rbsp(es[(i + 5)..]));
                        if (Plausible(r.Width, r.Height)) return r;
                        break;
                    }
                }
            }
            catch (IndexOutOfRangeException) { }             // header cut off at the end of the buffer: try the next one
        }
        return (0, 0);
    }

    private static bool Plausible(int w, int h) => w >= 96 && h >= 96 && w <= 8192 && h <= 4320;

    /// <summary>NAL payload without emulation prevention bytes (00 00 03), up to the next start code, at most 256 bytes.</summary>
    private static byte[] Rbsp(ReadOnlySpan<byte> s)
    {
        var o = new List<byte>(Math.Min(s.Length, 256));
        int zeros = 0;
        for (int i = 0; i < s.Length && o.Count < 256; i++)
        {
            byte b = s[i];
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            if (zeros >= 2 && b <= 1) break;                  // next start code
            o.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return o.ToArray();
    }

    private sealed class Bits(byte[] d)
    {
        private int _pos;
        public int U(int n)
        {
            int v = 0;
            for (int k = 0; k < n; k++)
            {
                if (_pos >> 3 >= d.Length) throw new IndexOutOfRangeException();
                v = (v << 1) | ((d[_pos >> 3] >> (7 - (_pos & 7))) & 1);
                _pos++;
            }
            return v;
        }
        public void Skip(int n) { _pos += n; if (_pos >> 3 > d.Length) throw new IndexOutOfRangeException(); }
        public int Ue()
        {
            int lz = 0;
            while (U(1) == 0) { if (++lz > 31) throw new IndexOutOfRangeException(); }
            return lz == 0 ? 0 : (int)((1L << lz) - 1 + U(lz));
        }
        public int Se() { int k = Ue(); return (k & 1) != 0 ? (k + 1) / 2 : -(k / 2); }
    }

    public static (int Width, int Height) H264Sps(byte[] d)
    {
        var r = new Bits(d);
        int profile = r.U(8);
        r.Skip(16);                                        // constraint flags, level
        r.Ue();                                            // seq_parameter_set_id
        int chroma = 1;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chroma = r.Ue();
            if (chroma == 3) r.Skip(1);
            r.Ue(); r.Ue();                                // bit depths
            r.Skip(1);                                     // qpprime_y_zero_transform_bypass
            if (r.U(1) == 1)                               // seq_scaling_matrix_present
                for (int i = 0; i < (chroma != 3 ? 8 : 12); i++)
                    if (r.U(1) == 1)
                    {
                        int size = i < 6 ? 16 : 64, last = 8, next = 8;
                        for (int j = 0; j < size; j++)
                        {
                            if (next != 0) next = (last + r.Se() + 256) % 256;
                            last = next == 0 ? last : next;
                        }
                    }
        }
        r.Ue();                                            // log2_max_frame_num
        int poc = r.Ue();
        if (poc == 0) r.Ue();
        else if (poc == 1)
        {
            r.Skip(1); r.Se(); r.Se();
            int n = r.Ue();
            for (int i = 0; i < n; i++) r.Se();
        }
        r.Ue();                                            // max_num_ref_frames
        r.Skip(1);                                         // gaps_in_frame_num_allowed
        int wMbs = r.Ue() + 1, hMap = r.Ue() + 1;
        int frameMbsOnly = r.U(1);
        if (frameMbsOnly == 0) r.Skip(1);                  // mb_adaptive_frame_field
        r.Skip(1);                                         // direct_8x8_inference
        int w = wMbs * 16, h = (2 - frameMbsOnly) * hMap * 16;
        if (r.U(1) == 1)                                   // frame_cropping
        {
            int cl = r.Ue(), cr = r.Ue(), ct = r.Ue(), cb = r.Ue();
            int cx = chroma is 1 or 2 ? 2 : 1, cy = (chroma == 1 ? 2 : 1) * (2 - frameMbsOnly);
            w -= (cl + cr) * cx;
            h -= (ct + cb) * cy;
        }
        return (w, h);
    }

    public static (int Width, int Height) HevcSps(byte[] d)
    {
        var r = new Bits(d);
        r.Skip(4);                                         // sps_video_parameter_set_id
        int maxSub = r.U(3);
        r.Skip(1);                                         // temporal_id_nesting
        r.Skip(96);                                        // general profile, tier, flags, level
        var profilePresent = new bool[8];
        var levelPresent = new bool[8];
        for (int i = 0; i < maxSub; i++) { profilePresent[i] = r.U(1) == 1; levelPresent[i] = r.U(1) == 1; }
        if (maxSub > 0) for (int i = maxSub; i < 8; i++) r.Skip(2);
        for (int i = 0; i < maxSub; i++)
        {
            if (profilePresent[i]) r.Skip(88);
            if (levelPresent[i]) r.Skip(8);
        }
        r.Ue();                                            // sps_seq_parameter_set_id
        int chroma = r.Ue();
        if (chroma == 3) r.Skip(1);
        int w = r.Ue(), h = r.Ue();
        if (r.U(1) == 1)                                   // conformance_window
        {
            int cl = r.Ue(), cr = r.Ue(), ct = r.Ue(), cb = r.Ue();
            int sx = chroma is 1 or 2 ? 2 : 1, sy = chroma == 1 ? 2 : 1;
            w -= (cl + cr) * sx;
            h -= (ct + cb) * sy;
        }
        return (w, h);
    }

    /// <summary>"4K", "HD" or "SD" for a picture size (anamorphic 1440x1080 and 960x1080 are HD).</summary>
    public static string Quality(int w, int h) => w >= 3000 || h >= 2000 ? "4K" : w >= 1200 || h >= 700 ? "HD" : w > 0 ? "SD" : "";
}
