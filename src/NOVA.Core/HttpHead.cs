namespace NOVA.Core;

/// <summary>
/// Finds the end of an HTTP request head and splits it into lines. Lines may end in CRLF or in a bare LF:
/// OSCam Stream Relay asks for its source stream with bare LF line endings.
/// </summary>
public static class HttpHead
{
    /// <summary>The number of bytes of the head, the empty line included, or -1 while it is not complete.</summary>
    public static int End(ReadOnlySpan<byte> data)
    {
        for (int i = 1; i < data.Length; i++)
        {
            if (data[i] != '\n') continue;
            if (data[i - 1] == '\n') return i + 1;
            if (i >= 2 && data[i - 1] == '\r' && data[i - 2] == '\n') return i + 1;
        }
        return -1;
    }

    public static string[] Lines(string head) => head.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
}
