using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using NOVA.Logging;

namespace NOVA.DVB;

/// <summary>
/// Finds SAT&gt;IP servers on the local network with SSDP (the UPnP discovery protocol): an M-SEARCH is multicast
/// to 239.255.255.250:1900 for the SAT&gt;IP device type, each reply's LOCATION is the device description URL,
/// and that XML gives the friendly name, manufacturer, model and the SAT&gt;IP capability string (frontend count).
/// A server can also be added by hand from its host. Everything is async and honours a CancellationToken; nothing
/// here touches the engine or the tuners — it only produces <see cref="SatIpServer"/> entries for the UI to pick from.
/// </summary>
public static class SatIpDiscovery
{
    private const string MulticastAddr = "239.255.255.250";
    private const int SsdpPort = 1900;
    private const string SatIpServerType = "urn:ses-com:device:SatIPServer:1";

    /// <summary>
    /// Broadcasts an M-SEARCH and collects the SAT&gt;IP servers that answer within <paramref name="timeoutMs"/>.
    /// Duplicate replies (same UDN or host) are folded into one. Never throws for a quiet network: it returns what it found.
    /// </summary>
    public static async Task<List<SatIpServer>> DiscoverAsync(int timeoutMs = 3000, CancellationToken ct = default)
    {
        var byKey = new Dictionary<string, SatIpServer>(StringComparer.OrdinalIgnoreCase);
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);

            var req = Encoding.ASCII.GetBytes(
                "M-SEARCH * HTTP/1.1\r\n" +
                $"HOST: {MulticastAddr}:{SsdpPort}\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "MX: 2\r\n" +
                $"ST: {SatIpServerType}\r\n\r\n");
            var target = new IPEndPoint(IPAddress.Parse(MulticastAddr), SsdpPort);
            for (int i = 0; i < 2; i++)                                   // two bursts: UDP discovery is lossy
                try { await sock.SendToAsync(req, SocketFlags.None, target, ct).ConfigureAwait(false); } catch (SocketException) { }

            var buf = new byte[8192];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeoutMs);
            while (!deadline.IsCancellationRequested)
            {
                int n;
                try { n = await sock.ReceiveAsync(buf.AsMemory(), SocketFlags.None, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                if (n <= 0) continue;
                string text = Encoding.ASCII.GetString(buf, 0, n);
                string? loc = Header(text, "LOCATION");
                if (string.IsNullOrEmpty(loc) || !locations.Add(loc)) continue;    // already fetched this description
                var srv = await DescribeAsync(loc, ct).ConfigureAwait(false);
                if (srv == null) continue;
                string key = srv.Udn.Length > 0 ? srv.Udn : srv.Host;
                byKey[key] = srv;
            }
        }
        catch (Exception ex) { Log.Warn($"SAT>IP discovery: {ex.Message}"); }

        return byKey.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Fetches and parses a UPnP device description into a <see cref="SatIpServer"/> (null when it is not a SAT&gt;IP device).</summary>
    public static async Task<SatIpServer?> DescribeAsync(string location, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string xml = await http.GetStringAsync(location, ct).ConfigureAwait(false);
            var srv = ParseDescription(xml);
            if (srv == null) return null;
            if (Uri.TryCreate(location, UriKind.Absolute, out var u)) srv.Host = u.Host;    // the control host comes from LOCATION
            srv.Location = location;
            if (srv.Name.Length == 0) srv.Name = srv.Host;
            return srv;
        }
        catch (Exception ex) { Log.Warn($"SAT>IP describe {location}: {ex.Message}"); return null; }
    }

    /// <summary>Parses the UPnP description XML. Public so it can be unit-tested without the network.</summary>
    public static SatIpServer? ParseDescription(string xml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); } catch { return null; }
        var dev = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "device");
        if (dev == null) return null;

        string Local(string name) => dev.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value?.Trim() ?? "";
        string deviceType = Local("deviceType");
        string caps = dev.Descendants().FirstOrDefault(e => e.Name.LocalName == "X_SATIPCAP")?.Value?.Trim() ?? "";

        // A SAT>IP server is identified by its deviceType or by carrying a SAT>IP capability element.
        if (!deviceType.Contains("SatIPServer", StringComparison.OrdinalIgnoreCase) && caps.Length == 0)
            return null;

        return new SatIpServer
        {
            Name = Local("friendlyName"),
            Manufacturer = Local("manufacturer"),
            Model = Local("modelName"),
            Udn = Local("UDN"),
            Caps = caps,
            FrontendCount = FrontendCount(caps),
        };
    }

    /// <summary>Total frontends from an X_SATIPCAP string such as "DVBS2-4" or "DVBS2-2,DVBT2-2" (sum of the counts).</summary>
    public static int FrontendCount(string caps)
    {
        if (string.IsNullOrWhiteSpace(caps)) return 0;
        int total = 0;
        foreach (var part in caps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(part[(dash + 1)..], out int n) && n > 0) total += n;
        }
        return total;
    }

    /// <summary>Builds a server entry from a host typed by the user (accepts "host", "host:port" or an rtsp/http URL).</summary>
    public static SatIpServer FromManual(string input)
    {
        input = (input ?? "").Trim();
        string host = input;
        int port = 554;
        if (Uri.TryCreate(input, UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.Host))
        {
            host = u.Host;
            if (!u.IsDefaultPort && u.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase)) port = u.Port;
        }
        else
        {
            int colon = host.LastIndexOf(':');
            if (colon > 0 && int.TryParse(host[(colon + 1)..], out int p) && p is > 0 and <= 65535) { port = p; host = host[..colon]; }
        }
        if (host.Length == 0) throw new ArgumentException("Enter a SAT>IP server host or address.");
        return new SatIpServer { Host = host, RtspPort = port, Name = host };
    }

    /// <summary>Reads one header value from an SSDP response (case-insensitive name).</summary>
    private static string? Header(string response, string name)
    {
        foreach (var line in response.Split('\n'))
        {
            int c = line.IndexOf(':');
            if (c <= 0) continue;
            if (line[..c].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return line[(c + 1)..].Trim();
        }
        return null;
    }
}
