namespace NOVA.Core.Psi;

/// <summary>
/// Reads PAT, PMT and SDT from packets of one transponder and builds the list of services.
/// The NIT, when present, adds the other transponders of the same network.
/// </summary>
public sealed class ServiceScanner
{
    private const int PidPat = 0, PidNit = 0x10, PidSdt = 0x11;
    private readonly Dictionary<int, SectionAssembler> _assemblers = [];
    private readonly Dictionary<int, ServiceInfo> _services = [];
    private readonly HashSet<int> _pmtDone = [];
    private readonly Dictionary<int, HashSet<int>> _sdtSeen = [];
    private readonly HashSet<int> _nitSeen = [];
    private readonly Dictionary<(int, string), TransponderInfo> _transponders = [];
    private readonly Dictionary<int, VideoProbe> _video = [];
    private bool _patDone, _sdtDone, _nitDone;

    /// <summary>A clear video PID whose picture size is still being looked for.</summary>
    private sealed class VideoProbe(int sid, string codec)
    {
        public readonly int Sid = sid;
        public readonly string Codec = codec;
        public readonly byte[] Buf = new byte[48 * 1024];
        public int Len, Searched;
        public bool Done;
        public long Count, First, Last;
    }
    private int _tsid = -1, _onid = -1;

    public bool IsComplete => _patDone && _sdtDone && _pmtDone.Count >= _services.Count(s => s.Value.PmtPid > 0);
    public bool HasPat => _patDone;
    public bool HasSdt => _sdtDone;
    public bool HasNit => _nitDone;
    public int Onid => _onid;
    public IReadOnlyCollection<ServiceInfo> Services => _services.Values;
    public IReadOnlyCollection<TransponderInfo> Transponders => _transponders.Values;
    /// <summary>Clear video streams whose picture size has not been read yet (the scan may wait a moment for them).</summary>
    public int PendingVideo => _video.Values.Count(v => !v.Done);

    public void FeedPacket(byte[] p, int off)
    {
        if ((p[off + 1] & 0x80) != 0) return;            // transport error
        int pid = ((p[off + 1] & 0x1F) << 8) | p[off + 2];
        if (pid == PidPat || pid == PidSdt || pid == PidNit || _assemblers.ContainsKey(pid))
            Assembler(pid).Feed(p, off);
        else if (_video.Count > 0 && _video.TryGetValue(pid, out var v))
        {
            long now = Environment.TickCount64;                          // the video bitrate, scrambled or not
            if (v.Count++ == 0) v.First = now;
            v.Last = now;
            if (!v.Done) FeedVideo(v, p, off);
        }
    }

    /// <summary>Writes the measured video bitrate into each service (needs at least 400 ms of its video).</summary>
    public void FinishVideoRates()
    {
        foreach (var v in _video.Values.ToArray())
        {
            long ms = v.Last - v.First;
            if (ms < 400 || v.Count < 20) continue;
            if (_services.TryGetValue(v.Sid, out var svc)) svc.VideoKbps = (int)(v.Count * 188L * 8 / ms);
        }
    }

    /// <summary>Collects the clear payload of a video PID until its sequence header gives the picture size.</summary>
    private void FeedVideo(VideoProbe v, byte[] p, int off)
    {
        if ((p[off + 3] & 0xC0) != 0) { v.Done = true; return; }        // scrambled: the size cannot be read here (the bitrate still counts)
        int afc = (p[off + 3] >> 4) & 3;
        if ((afc & 1) == 0) return;                                      // no payload
        int start = off + 4;
        if (afc == 3) start += 1 + p[off + 4];
        int n = off + 188 - start;
        if (n <= 0) return;
        bool unitStart = (p[off + 1] & 0x40) != 0;
        if (unitStart && v.Len > 0 && v.Len + n > v.Buf.Length) { v.Len = 0; v.Searched = 0; }
        if (v.Len + n > v.Buf.Length) { v.Done = true; return; }         // no header in 48 KB: give up quietly
        Buffer.BlockCopy(p, start, v.Buf, v.Len, n);
        v.Len += n;
        if (v.Len < 64 && !unitStart) return;
        var (w, h) = VideoResolution.Find(v.Buf.AsSpan(v.Searched, v.Len - v.Searched), v.Codec);
        v.Searched = Math.Max(0, v.Len - 320);                           // a header cut at the end is searched again next time
        if (w <= 0) return;
        v.Done = true;
        if (_services.TryGetValue(v.Sid, out var svc)) { svc.VideoWidth = w; svc.VideoHeight = h; }
    }

    private SectionAssembler Assembler(int pid)
    {
        if (!_assemblers.TryGetValue(pid, out var a))
            _assemblers[pid] = a = new SectionAssembler(s => OnSection(pid, s));
        return a;
    }

    private void OnSection(int pid, byte[] s)
    {
        switch (s[0])
        {
            case 0x00 when pid == PidPat: ParsePat(s); break;
            case 0x02: ParsePmt(s); break;
            case 0x42 when pid == PidSdt: ParseSdt(s); break;
            case 0x40 when pid == PidNit: ParseNit(s); break;
        }
    }

    private ServiceInfo Service(int sid)
    {
        if (!_services.TryGetValue(sid, out var svc))
            _services[sid] = svc = new ServiceInfo { Sid = sid, Tsid = _tsid, Onid = Math.Max(0, _onid) };
        return svc;
    }

    private void ParsePat(byte[] s)
    {
        _tsid = (s[3] << 8) | s[4];
        for (int i = 8; i + 4 <= s.Length - 4; i += 4)
        {
            int program = (s[i] << 8) | s[i + 1];
            int pmt = ((s[i + 2] & 0x1F) << 8) | s[i + 3];
            if (program == 0) continue;                  // network PID
            var svc = Service(program);
            svc.Tsid = _tsid;
            svc.PmtPid = pmt;
            Assembler(pmt);
        }
        if (s[6] == s[7]) _patDone = true;
    }

    private void ParsePmt(byte[] s)
    {
        int sid = (s[3] << 8) | s[4];
        if (!_services.TryGetValue(sid, out var svc)) return;
        svc.PcrPid = ((s[8] & 0x1F) << 8) | s[9];
        int progInfo = ((s[10] & 0x0F) << 8) | s[11];
        if (HasCaDescriptor(s, 12, progInfo)) svc.FreeToAir = false;
        svc.CaSystems.Clear();
        CollectCaSystems(s, 12, progInfo, svc.CaSystems);
        svc.Streams.Clear();
        int i = 12 + progInfo, end = s.Length - 4;
        while (i + 5 <= end)
        {
            int type = s[i];
            int pid = ((s[i + 1] & 0x1F) << 8) | s[i + 2];
            int esInfo = ((s[i + 3] & 0x0F) << 8) | s[i + 4];
            if (HasCaDescriptor(s, i + 5, esInfo)) svc.FreeToAir = false;
            CollectCaSystems(s, i + 5, esInfo, svc.CaSystems);
            var st = Classify(type, s, i + 5, esInfo);
            st.Pid = pid;
            if (st.Kind.Length > 0) svc.Streams.Add(st);
            if (st.Kind == "video" && st.Codec.Length > 0 && !_video.ContainsKey(pid) && svc.VideoWidth == 0)
                _video[pid] = new VideoProbe(sid, st.Codec);
            i += 5 + esInfo;
        }
        _pmtDone.Add(sid);
    }

    private static bool HasCaDescriptor(byte[] s, int off, int len)
    {
        for (int i = off, end = Math.Min(off + len, s.Length); i + 2 <= end; i += 2 + s[i + 1])
            if (s[i] == 0x09) return true;
        return false;
    }

    /// <summary>The CA_system_ID of every CA descriptor (tag 0x09) in a descriptor loop, each once.</summary>
    private static void CollectCaSystems(byte[] s, int off, int len, List<int> into)
    {
        for (int i = off, end = Math.Min(off + len, s.Length); i + 2 <= end; i += 2 + s[i + 1])
        {
            if (s[i] != 0x09 || s[i + 1] < 2 || i + 4 > end) continue;
            int id = (s[i + 2] << 8) | s[i + 3];
            if (!into.Contains(id)) into.Add(id);
        }
    }

    private static StreamInfo Classify(int type, byte[] s, int off, int len)
    {
        var st = new StreamInfo { Type = type };
        switch (type)
        {
            case 0x01: case 0x02: st.Kind = "video"; st.Codec = "MPEG-2"; break;
            case 0x1B: st.Kind = "video"; st.Codec = "H.264"; break;
            case 0x24: st.Kind = "video"; st.Codec = "H.265"; break;
            case 0x03: case 0x04: st.Kind = "audio"; st.Codec = "MPEG Audio"; break;
            case 0x0F: case 0x11: st.Kind = "audio"; st.Codec = "AAC"; break;
            case 0x81: st.Kind = "audio"; st.Codec = "AC3"; break;
            case 0x87: st.Kind = "audio"; st.Codec = "E-AC3"; break;
        }
        for (int i = off, end = Math.Min(off + len, s.Length); i + 2 <= end; i += 2 + s[i + 1])
        {
            int tag = s[i], dl = s[i + 1];
            if (i + 2 + dl > end) break;
            switch (tag)
            {
                case 0x0A when dl >= 3: st.Lang = Lang(s, i + 2); break;
                case 0x59 when dl >= 3: st.Kind = "subtitle"; st.Codec = "DVB subtitles"; st.Lang = Lang(s, i + 2); break;
                case 0x56 when dl >= 3 && st.Kind.Length == 0: st.Kind = "teletext"; st.Codec = "Teletext"; st.Lang = Lang(s, i + 2); break;
                case 0x6A when type == 0x06: st.Kind = "audio"; st.Codec = "AC3"; break;
                case 0x7A when type == 0x06: st.Kind = "audio"; st.Codec = "E-AC3"; break;
                case 0x7C when type == 0x06: st.Kind = "audio"; st.Codec = "AAC"; break;
            }
        }
        return st;
    }

    private static string Lang(byte[] s, int i) => System.Text.Encoding.ASCII.GetString(s, i, 3);

    private void ParseSdt(byte[] s)
    {
        int tsid = (s[3] << 8) | s[4];
        _onid = (s[8] << 8) | s[9];
        foreach (var known in _services.Values) known.Onid = _onid;
        int i = 11, end = s.Length - 4;
        while (i + 5 <= end)
        {
            int sid = (s[i] << 8) | s[i + 1];
            bool scrambled = (s[i + 3] & 0x10) != 0;
            int loop = ((s[i + 3] & 0x0F) << 8) | s[i + 4];
            var svc = Service(sid);
            svc.Onid = _onid;
            if (scrambled) svc.FreeToAir = false;
            for (int d = i + 5, dEnd = Math.Min(i + 5 + loop, end); d + 2 <= dEnd; d += 2 + s[d + 1])
            {
                if (s[d] != 0x48) continue;
                svc.ServiceType = s[d + 2];
                int pl = s[d + 3];
                svc.Provider = DvbText.Decode(s.AsSpan(d + 4, pl));
                int nl = s[d + 4 + pl];
                svc.Name = DvbText.Decode(s.AsSpan(d + 5 + pl, nl));
            }
            i += 5 + loop;
        }
        if (!_sdtSeen.TryGetValue(tsid, out var seen)) _sdtSeen[tsid] = seen = [];
        seen.Add(s[6]);
        if (seen.Count > s[7]) _sdtDone = true;
    }

    /// <summary>NIT actual: satellite delivery descriptors of every transponder in the network.</summary>
    private void ParseNit(byte[] s)
    {
        int end = s.Length - 4;
        if (end < 12) return;
        int netDesc = ((s[8] & 0x0F) << 8) | s[9];
        int i = 10 + netDesc;
        if (i + 2 > end) return;
        int loopEnd = Math.Min(end, i + 2 + (((s[i] & 0x0F) << 8) | s[i + 1]));
        i += 2;
        while (i + 6 <= loopEnd)
        {
            int tsid = (s[i] << 8) | s[i + 1], onid = (s[i + 2] << 8) | s[i + 3];
            int len = ((s[i + 4] & 0x0F) << 8) | s[i + 5];
            int dEnd = Math.Min(i + 6 + len, loopEnd);
            for (int d = i + 6; d + 2 <= dEnd; d += 2 + s[d + 1])
            {
                if (s[d] != 0x43 || d + 2 + s[d + 1] > dEnd) continue;
                var tp = Si.SatelliteDelivery(s.AsSpan(d + 2, s[d + 1]));
                if (tp is null || tp.FreqMHz <= 0 || tp.SymbolRate <= 0) continue;
                tp.Tsid = tsid;
                tp.Onid = onid;
                _transponders[(tp.FreqMHz, tp.Pol)] = tp;
            }
            i += 6 + len;
        }
        _nitSeen.Add(s[6]);
        if (_nitSeen.Count > s[7]) _nitDone = true;
    }
}
