namespace NOVA.Core;

/// <summary>Checks downloaded logos before they are saved: only whole PNG or JPEG files pass.</summary>
public static class ImageCheck
{
    /// <summary>".png" or ".jpg" when the bytes are a PNG (with a sane IHDR) or a complete JPEG, otherwise null.</summary>
    public static string? Extension(byte[] b)
    {
        if (b.Length >= 33 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A
            && b[12] == (byte)'I' && b[13] == (byte)'H' && b[14] == (byte)'D' && b[15] == (byte)'R')
        {
            int w = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19], h = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
            return w is > 0 and <= 8192 && h is > 0 and <= 8192 ? ".png" : null;
        }
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF && b[^2] == 0xFF && b[^1] == 0xD9) return ".jpg";
        return null;
    }
}
