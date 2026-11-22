using NOVA.Core;
using Xunit;

namespace NOVA.Tests;

public class ImageCheckTests
{
    private static byte[] Png(int w, int h)
    {
        var b = new byte[40];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        sig.CopyTo(b, 0);
        b[16] = (byte)(w >> 24); b[17] = (byte)(w >> 16); b[18] = (byte)(w >> 8); b[19] = (byte)w;
        b[20] = (byte)(h >> 24); b[21] = (byte)(h >> 16); b[22] = (byte)(h >> 8); b[23] = (byte)h;
        return b;
    }

    [Fact]
    public void Png_with_a_sane_size_passes() => Assert.Equal(".png", ImageCheck.Extension(Png(220, 132)));

    [Fact]
    public void Png_with_zero_or_huge_size_fails()
    {
        Assert.Null(ImageCheck.Extension(Png(0, 132)));
        Assert.Null(ImageCheck.Extension(Png(100000, 132)));
    }

    [Fact]
    public void Complete_jpeg_passes_and_cut_jpeg_fails()
    {
        Assert.Equal(".jpg", ImageCheck.Extension([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9]));
        Assert.Null(ImageCheck.Extension([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x00, 0x00]));
    }

    [Fact]
    public void Html_error_page_fails() => Assert.Null(ImageCheck.Extension(System.Text.Encoding.ASCII.GetBytes("<html><body>404 Not Found</body></html>")));
}
