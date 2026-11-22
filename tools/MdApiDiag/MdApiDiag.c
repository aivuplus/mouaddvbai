/*
 * MdApiDiag - MD-API host diagnostic plugin (no CA, no descrambling, no keys).
 *
 * Checks, step by step, whether a host (MouadSmartDVB, AltDVB, ...) runs MD-API plugins the way AltDVB 2.4 does:
 *   1 DLL loaded        2 On_Start called        3 GET_VERSION answered        4 host window valid + own window
 *   5 START_FILTER      6 callbacks arrive       7 data correct (TS sync / PID / continuity, PAT CRC)
 *   8 filter replacement (same FILTER_ID, new PID) and STOP_FILTER          9 shutdown (On_Exit, no callback after it)
 * Results: status window (hot key / plugin menu shows it again) and MdApiDiag.log next to the DLL.
 * The same DLL can be loaded in AltDVB to compare both hosts with identical code.
 *
 * Build (x86, MSVC): cl /nologo /LD /O2 /W3 MdApiDiag.c /link /DEF:MdApiDiag.def user32.lib gdi32.lib kernel32.lib /OUT:MdApiDiag.dll
 */
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include <stdarg.h>

#define MDAPI_START_FILTER      0x01020020
#define MDAPI_STOP_FILTER       0x01020021
#define MDAPI_GET_VERSION       0x01020100

#pragma pack(push, 1)
typedef struct
{
    WORD  DLL_ID;
    WORD  Filter_ID;
    WORD  Pid;
    char  Name[34];
    DWORD Irq_Call_Adresse;
    int   Running_ID;
} TSTART_FILTER;                    /* offsets 0x00 0x02 0x04 0x06 0x28 0x2C (AltDVB / MultiDec) */
#pragma pack(pop)

typedef struct { unsigned char b[804]; } TPROGRAMM82;   /* 0x324 bytes, passed by value */

enum { C_LOAD, C_INIT, C_VERSION, C_WINDOW, C_FILTER, C_CALLBACK, C_DATA, C_REPLACE, C_SHUTDOWN, C_COUNT };
static const char *g_names[C_COUNT] = {
    "1 DLL loaded", "2 Init (On_Start)", "3 API version (GET_VERSION)", "4 Windows (host + status)", "5 Filter registration",
    "6 Callbacks executed", "7 Data correct (TS / sections)", "8 Filter replacement + stop", "9 Shutdown" };
static volatile LONG g_res[C_COUNT];      /* 0 = waiting, 1 = pass, -1 = fail */
static char g_detail[C_COUNT][200];

static HINSTANCE g_dll;
static HWND g_host, g_win;
static int g_dllId;
static DWORD g_uiThread;
static CRITICAL_SECTION g_logLock;
static FILE *g_log;
static char g_logPath[MAX_PATH];
static volatile LONG g_exited;

/* per channel */
static int g_sid, g_pmt;
static int g_rid[4];
static DWORD g_channelTick;

/* counters (written by the callback thread) */
static volatile LONG g_secCalls, g_secBadLen, g_patOk, g_patCrcBad, g_assembled, g_sdtSeen, g_patAfterReplace;
static volatile LONG g_tsCalls, g_tsBadSync, g_tsBadPid, g_tsCcErr, g_ts184, g_pmtCalls, g_pmtAfterStop;
static volatile LONG g_threadSwitches, g_onUiThread, g_afterExit, g_lastLen;
static volatile DWORD g_cbThread;
static int g_lastCc[2] = { -1, -1 };
static LONG g_replaceState;               /* 0 none, 1 replaced (waiting), 2 checked */
static DWORD g_replaceTick, g_stopTick;
static LONG g_stopState;                  /* 0 none, 1 stopped (waiting), 2 checked */
static int g_hexDumps;

/* ------------------------------------------------------------------ log */

static void LogLine(const char *fmt, ...)
{
    char text[1024];
    SYSTEMTIME t;
    va_list ap;
    va_start(ap, fmt);
    _vsnprintf(text, sizeof(text) - 1, fmt, ap);
    text[sizeof(text) - 1] = 0;
    va_end(ap);
    GetLocalTime(&t);
    EnterCriticalSection(&g_logLock);
    if (g_log == NULL && g_logPath[0]) g_log = fopen(g_logPath, "a");
    if (g_log)
    {
        fprintf(g_log, "%04d-%02d-%02d %02d:%02d:%02d.%03d [%5lu] %s\n", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds,
                GetCurrentThreadId(), text);
        fflush(g_log);
    }
    LeaveCriticalSection(&g_logLock);
}

static void Set(int check, int result, const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    _vsnprintf(g_detail[check], sizeof(g_detail[check]) - 1, fmt, ap);
    g_detail[check][sizeof(g_detail[check]) - 1] = 0;
    va_end(ap);
    if (g_res[check] != result)
        LogLine("CHECK %s: %s - %s", g_names[check], result > 0 ? "PASS" : result < 0 ? "FAIL" : "waiting", g_detail[check]);
    InterlockedExchange(&g_res[check], result);
    if (g_win) InvalidateRect(g_win, NULL, TRUE);
}

/* ------------------------------------------------------------------ CRC-32/MPEG-2 */

static unsigned int Crc32(const unsigned char *p, int n)
{
    unsigned int crc = 0xFFFFFFFF;
    int i, b;
    for (i = 0; i < n; i++)
    {
        crc ^= (unsigned int)p[i] << 24;
        for (b = 0; b < 8; b++) crc = (crc & 0x80000000) ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
    }
    return crc;
}

static void NoteThread(void)
{
    DWORD id = GetCurrentThreadId();
    DWORD prev = (DWORD)InterlockedCompareExchange((volatile LONG *)&g_cbThread, (LONG)id, 0);
    if (prev != 0 && prev != id) { InterlockedIncrement(&g_threadSwitches); InterlockedExchange((volatile LONG *)&g_cbThread, (LONG)id); }
    if (id == g_uiThread) InterlockedIncrement(&g_onUiThread);
    if (g_exited) InterlockedIncrement(&g_afterExit);
}

static void HexDump(const char *what, int len, const unsigned char *d)
{
    char hex[3 * 16 + 1];
    int i, n = len < 16 ? len : 16;
    for (i = 0; i < n; i++) sprintf(hex + 3 * i, "%02X ", d[i]);
    hex[3 * n] = 0;
    LogLine("%s: length %d, first bytes %s", what, len, hex);
}

/* ------------------------------------------------------------------ filter callbacks */

/* One 184-byte payload block (AltDVB raw chunk). Returns the table id found at a section start, or -1. */
static int CheckBlock(const unsigned char *blk)
{
    int ptr = blk[0], tid, slen;
    if (ptr > 180) return -1;
    tid = blk[1 + ptr];
    if (tid == 0x00 && 1 + ptr + 3 <= 184)
    {
        slen = ((blk[2 + ptr] & 0x0F) << 8) | blk[3 + ptr];
        if ((blk[2 + ptr] & 0xC0) == 0x80 && slen >= 9 && 1 + ptr + 3 + slen <= 184)
        {
            if (Crc32(blk + 1 + ptr, 3 + slen) == 0) return 0x00;
            InterlockedIncrement(&g_patCrcBad);
        }
        return -1;
    }
    if (tid == 0x42 || tid == 0x46) return tid;
    return -1;
}

/* FILTER_ID 1: section mode (PID 0, later replaced by PID 0x11). */
static void __cdecl SectionIrq(int filterId, int length, unsigned char *data)
{
    int i;
    NoteThread();
    InterlockedIncrement(&g_secCalls);
    InterlockedExchange(&g_lastLen, length);
    if (data == NULL || length <= 0) return;
    if (g_hexDumps < 3) { g_hexDumps++; HexDump("section-filter callback", length, data); }
    if (length % 184 != 0)
    {
        /* not AltDVB raw chunks; maybe assembled sections (table id first) */
        InterlockedIncrement(&g_secBadLen);
        if (data[0] == 0x00 && length >= 12 && Crc32(data, length) == 0) InterlockedIncrement(&g_assembled);
        return;
    }
    for (i = 0; i + 184 <= length; i += 184)
    {
        int tid = CheckBlock(data + i);
        if (tid == 0x00)
        {
            if (g_replaceState == 1 && GetTickCount() - g_replaceTick > 300) InterlockedIncrement(&g_patAfterReplace);
            else InterlockedIncrement(&g_patOk);
        }
        else if ((tid == 0x42 || tid == 0x46) && g_replaceState >= 1) InterlockedIncrement(&g_sdtSeen);
    }
}

static void CheckTs(int idx, int expectedPid, int length, const unsigned char *d)
{
    int pid, cc, afc;
    if (length == 184) { InterlockedIncrement(&g_ts184); return; }    /* payload-only mode: no header to check */
    if (length != 188 || d[0] != 0x47) { InterlockedIncrement(&g_tsBadSync); return; }
    pid = ((d[1] & 0x1F) << 8) | d[2];
    if (pid != expectedPid) { InterlockedIncrement(&g_tsBadPid); return; }
    cc = d[3] & 0x0F;
    afc = (d[3] >> 4) & 3;
    if (afc & 1)
    {
        if (g_lastCc[idx] >= 0 && cc != ((g_lastCc[idx] + 1) & 0x0F) && cc != g_lastCc[idx]) InterlockedIncrement(&g_tsCcErr);
        g_lastCc[idx] = cc;
    }
}

/* FILTER_ID 2: TS mode on PID 0 (PAT packets). */
static void __cdecl TsPatIrq(int filterId, int length, unsigned char *data)
{
    NoteThread();
    InterlockedIncrement(&g_tsCalls);
    if (data == NULL) return;
    if (g_hexDumps < 6 && g_tsCalls <= 2) { g_hexDumps++; HexDump("TS-filter callback (PID 0)", length, data); }
    CheckTs(0, 0, length, data);
}

/* FILTER_ID 3: TS mode on the PMT PID of the channel (stopped later with STOP_FILTER). */
static void __cdecl TsPmtIrq(int filterId, int length, unsigned char *data)
{
    NoteThread();
    InterlockedIncrement(&g_tsCalls);
    InterlockedIncrement(&g_pmtCalls);
    if (g_stopState == 1 && GetTickCount() - g_stopTick > 300) InterlockedIncrement(&g_pmtAfterStop);
    if (data == NULL) return;
    CheckTs(1, g_pmt, length, data);
}

/* ------------------------------------------------------------------ host requests */

static int StartFilter(int filterId, int pid, const char *name, void *irq, int *runningId)
{
    TSTART_FILTER sf;
    LRESULT r;
    memset(&sf, 0, sizeof(sf));
    sf.DLL_ID = (WORD)g_dllId;
    sf.Filter_ID = (WORD)filterId;
    sf.Pid = (WORD)pid;
    strncpy(sf.Name, name, sizeof(sf.Name) - 1);
    sf.Irq_Call_Adresse = (DWORD)(DWORD_PTR)irq;
    r = SendMessageA(g_host, WM_USER, MDAPI_START_FILTER, (LPARAM)&sf);
    *runningId = sf.Running_ID;
    LogLine("START_FILTER id %d PID 0x%04X '%s' -> result %ld, Running_ID 0x%08X", filterId, pid, name, (long)r, sf.Running_ID);
    return sf.Running_ID != 0;
}

static void StopFilter(int runningId)
{
    LRESULT r = SendMessageA(g_host, WM_USER, MDAPI_STOP_FILTER, (LPARAM)runningId);
    LogLine("STOP_FILTER 0x%08X -> result %ld", runningId, (long)r);
}

/* ------------------------------------------------------------------ periodic evaluation (UI thread, status window timer) */

static void Evaluate(void)
{
    static DWORD lastStats;
    DWORD now = GetTickCount();
    if (g_exited || g_sid == 0) return;

    if (g_secCalls > 0 || g_tsCalls > 0)
        Set(C_CALLBACK, (g_secCalls > 0 && g_tsCalls > 0) ? 1 : 0, "section calls %ld, TS calls %ld, thread switches %ld%s",
            g_secCalls, g_tsCalls, g_threadSwitches, g_onUiThread ? ", ON THE UI THREAD (AltDVB uses its capture thread)" : "");
    else if (now - g_channelTick > 5000)
        Set(C_CALLBACK, -1, "no callback within 5 s after the channel change (no stream, or filters not served)");

    if (g_tsBadSync || g_tsBadPid || g_tsCcErr || g_patCrcBad || g_secBadLen)
        Set(C_DATA, -1, "TS bad sync %ld, wrong PID %ld, continuity errors %ld; section chunks not 184-multiple %ld (assembled %ld), PAT CRC errors %ld, last length %ld",
            g_tsBadSync, g_tsBadPid, g_tsCcErr, g_secBadLen, g_assembled, g_patCrcBad, g_lastLen);
    else if (g_tsCalls >= 20 && g_patOk >= 3)
        Set(C_DATA, 1, "TS packets ok (%ld, %s), %ld PAT sections with valid CRC in raw %ld-byte chunks", g_tsCalls,
            g_ts184 ? "184-byte payload mode" : "188 bytes, sync/PID/continuity ok", g_patOk, g_lastLen);

    /* replacement: same FILTER_ID 1, PID 0x0011 (SDT) instead of 0x0000 (PAT) */
    if (g_replaceState == 0 && g_patOk >= 5)
    {
        int rid;
        g_replaceTick = now;
        g_replaceState = 1;
        LogLine("replacing filter 1 (PID 0x0000) by PID 0x0011 without STOP_FILTER");
        if (!StartFilter(1, 0x0011, "diag SDT", SectionIrq, &rid)) { g_replaceState = 2; Set(C_REPLACE, -1, "START_FILTER for the replacement was refused"); }
        else g_rid[1] = rid;
    }
    else if (g_replaceState == 1 && now - g_replaceTick > 3000)
    {
        g_replaceState = 2;
        if (g_patAfterReplace > 0) Set(C_REPLACE, -1, "old PAT filter still delivers after replacement (%ld chunks)", g_patAfterReplace);
        else if (g_sdtSeen == 0) Set(C_REPLACE, -1, "no SDT data after replacement (PID 0x0011)");
        else
        {
            Set(C_REPLACE, 0, "replacement ok (%ld SDT chunks, no PAT); testing STOP_FILTER...", g_sdtSeen);
            if (g_rid[3]) { g_stopTick = now; g_stopState = 1; StopFilter(g_rid[3]); g_rid[3] = 0; }
            else Set(C_REPLACE, 1, "replacement ok (%ld SDT chunks, no PAT); no PMT filter to stop", g_sdtSeen);
        }
    }
    if (g_stopState == 1 && now - g_stopTick > 2000)
    {
        g_stopState = 2;
        if (g_pmtAfterStop > 0) Set(C_REPLACE, -1, "PMT filter still delivers after STOP_FILTER (%ld packets)", g_pmtAfterStop);
        else Set(C_REPLACE, 1, "replacement ok (%ld SDT chunks, no PAT); STOP_FILTER ok", g_sdtSeen);
    }

    if (now - lastStats > 5000)
    {
        lastStats = now;
        LogLine("stats: sections %ld (PAT ok %ld, crc bad %ld, non-184 %ld), TS %ld (bad sync %ld, bad PID %ld, CC err %ld, 184-mode %ld), PMT %ld, thread switches %ld",
                g_secCalls, g_patOk, g_patCrcBad, g_secBadLen, g_tsCalls, g_tsBadSync, g_tsBadPid, g_tsCcErr, g_ts184, g_pmtCalls, g_threadSwitches);
    }
}

/* ------------------------------------------------------------------ status window */

static LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    switch (m)
    {
    case WM_TIMER:
        Evaluate();
        InvalidateRect(h, NULL, TRUE);
        return 0;
    case WM_PAINT:
        {
            PAINTSTRUCT ps;
            HDC dc = BeginPaint(h, &ps);
            RECT rc;
            int i, y = 8;
            char line[400];
            HFONT f = (HFONT)GetStockObject(DEFAULT_GUI_FONT);
            HGDIOBJ old = SelectObject(dc, f);
            GetClientRect(h, &rc);
            SetBkMode(dc, TRANSPARENT);
            for (i = 0; i < C_COUNT; i++)
            {
                RECT r2;
                LONG res = g_res[i];
                SetTextColor(dc, res > 0 ? RGB(0, 130, 0) : res < 0 ? RGB(200, 0, 0) : RGB(110, 110, 110));
                _snprintf(line, sizeof(line) - 1, "%-34s %s   %s", g_names[i], res > 0 ? "PASS" : res < 0 ? "FAIL" : "...", g_detail[i]);
                line[sizeof(line) - 1] = 0;
                r2.left = 10; r2.top = y; r2.right = rc.right - 10; r2.bottom = y + 34;
                DrawTextA(dc, line, -1, &r2, DT_LEFT | DT_WORDBREAK | DT_NOPREFIX);
                y += 34;
            }
            SetTextColor(dc, RGB(60, 60, 60));
            _snprintf(line, sizeof(line) - 1, "Log: %s", g_logPath);
            line[sizeof(line) - 1] = 0;
            TextOutA(dc, 10, y + 4, line, (int)strlen(line));
            SelectObject(dc, old);
            EndPaint(h, &ps);
            return 0;
        }
    case WM_CLOSE:
        if (!g_exited) { ShowWindow(h, SW_HIDE); return 0; }
        break;
    case WM_DESTROY:
        KillTimer(h, 1);
        return 0;
    }
    return DefWindowProcA(h, m, w, l);
}

static void CreateStatusWindow(void)
{
    WNDCLASSA wc;
    memset(&wc, 0, sizeof(wc));
    wc.lpfnWndProc = WndProc;
    wc.hInstance = g_dll;
    wc.hCursor = LoadCursor(NULL, IDC_ARROW);
    wc.hbrBackground = (HBRUSH)(COLOR_WINDOW + 1);
    wc.lpszClassName = "MdApiDiagWindow";
    RegisterClassA(&wc);
    g_win = CreateWindowExA(WS_EX_TOOLWINDOW, "MdApiDiagWindow", "MD-API Diagnostic (MdApiDiag.dll)",
                            WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_THICKFRAME, CW_USEDEFAULT, CW_USEDEFAULT, 760, 390,
                            NULL, NULL, g_dll, NULL);
    if (g_win)
    {
        SetTimer(g_win, 1, 500, NULL);
        ShowWindow(g_win, SW_SHOWNOACTIVATE);
    }
}

/* ------------------------------------------------------------------ MD-API exports */

__declspec(dllexport) void __cdecl On_Send_Dll_ID_Name(char *name)
{
    LogLine("On_Send_Dll_ID_Name(buffer %p)", name);
    if (name) strcpy(name, "MD-API Diagnostic");
}

__declspec(dllexport) void __cdecl On_Start(HINSTANCE hInst, HWND hwnd, int logSet, int dllId, char *hotKey, char *apiVersion, int *keepRunning)
{
    char ver[256], host[MAX_PATH];
    LRESULT r;
    g_host = hwnd;
    g_dllId = dllId;
    g_uiThread = GetCurrentThreadId();
    GetModuleFileNameA(NULL, host, sizeof(host));
    LogLine("On_Start: host %s, hInst %p, hwnd %p (IsWindow %d), Log_Set %d, DLL_ID %d, hot key buffer %p, Api_Version %p '%s', Keep_Running %p",
            host, hInst, hwnd, IsWindow(hwnd), logSet, dllId, hotKey, apiVersion, apiVersion ? apiVersion : "", keepRunning);
    Set(C_INIT, 1, "DLL_ID %d, Log_Set %d, host version string '%.60s'", dllId, logSet, apiVersion ? apiVersion : "(none)");
    /* the hot key buffer is left untouched: its size is not part of the API */

    memset(ver, 0, sizeof(ver));
    r = SendMessageA(hwnd, WM_USER, MDAPI_GET_VERSION, (LPARAM)ver);
    ver[sizeof(ver) - 1] = 0;
    LogLine("GET_VERSION -> result %ld, '%s'", (long)r, ver);
    if (strncmp(ver, "MD-API", 6) == 0) Set(C_VERSION, 1, "result %ld, '%s'", (long)r, ver);
    else Set(C_VERSION, -1, "result %ld, answer '%.60s' (expected 'MD-API Version ...')", (long)r, ver);

    CreateStatusWindow();
    if (IsWindow(hwnd) && g_win) Set(C_WINDOW, 1, "host window %p valid, status window created", hwnd);
    else Set(C_WINDOW, -1, "host window %p %s, status window %s", hwnd, IsWindow(hwnd) ? "valid" : "INVALID", g_win ? "created" : "NOT created");
    Set(C_FILTER, 0, "waiting for a channel (On_Channel_Change)");
}

__declspec(dllexport) void __cdecl On_Channel_Change(TPROGRAMM82 programm)
{
    int ok = 1;
    char name[31];
    memcpy(name, programm.b, 30);
    name[30] = 0;
    g_sid = *(WORD *)(programm.b + 0x7A);
    g_pmt = *(WORD *)(programm.b + 0x74);
    LogLine("On_Channel_Change: '%s' SID %d PMT 0x%04X freq %u video 0x%04X audio 0x%04X ECM 0x%04X CA count %d",
            name, g_sid, g_pmt, *(unsigned int *)(programm.b + 0x5C), *(WORD *)(programm.b + 0x6E), *(WORD *)(programm.b + 0x70),
            *(WORD *)(programm.b + 0x78), *(WORD *)(programm.b + 0x186));
    g_channelTick = GetTickCount();
    g_lastCc[0] = g_lastCc[1] = -1;
    g_replaceState = 0;
    g_stopState = 0;
    InterlockedExchange(&g_patOk, 0);
    InterlockedExchange(&g_sdtSeen, 0);
    InterlockedExchange(&g_patAfterReplace, 0);
    InterlockedExchange(&g_pmtAfterStop, 0);
    g_res[C_REPLACE] = 0;
    g_detail[C_REPLACE][0] = 0;

    ok &= StartFilter(1, 0x0000, "diag PAT sections", SectionIrq, &g_rid[1]);
    ok &= StartFilter(2, 0x8000 | 0x0000, "diag PAT TS", TsPatIrq, &g_rid[2]);
    if (g_pmt > 0 && g_pmt < 0x1FFF) ok &= StartFilter(3, 0x8000 | g_pmt, "diag PMT TS", TsPmtIrq, &g_rid[3]);
    if (ok) Set(C_FILTER, 1, "3 filters registered (PAT sections, PAT TS, PMT 0x%04X TS), running ids 0x%08X 0x%08X 0x%08X", g_pmt, g_rid[1], g_rid[2], g_rid[3]);
    else Set(C_FILTER, -1, "START_FILTER refused or no Running_ID (ids 0x%08X 0x%08X 0x%08X)", g_rid[1], g_rid[2], g_rid[3]);
}

__declspec(dllexport) void __cdecl On_Filter_Close(int filterOffset)
{
    LogLine("On_Filter_Close(%d)", filterOffset);
}

__declspec(dllexport) void __cdecl On_Hot_Key(void)
{
    if (g_win) ShowWindow(g_win, SW_SHOW);
}

__declspec(dllexport) void __cdecl On_Menu_Select(UINT menuId)
{
    if (g_win) ShowWindow(g_win, SW_SHOW);
}

__declspec(dllexport) void __cdecl On_Exit(HINSTANCE hInst, HWND hwnd, int logSet)
{
    int i;
    LogLine("On_Exit(hInst %p, hwnd %p, Log_Set %d)", hInst, hwnd, logSet);
    for (i = 1; i <= 3; i++) if (g_rid[i]) { StopFilter(g_rid[i]); g_rid[i] = 0; }
    InterlockedExchange(&g_exited, 1);
    Set(C_SHUTDOWN, 1, "On_Exit called, filters stopped");
    if (g_win)
    {
        if (GetWindowThreadProcessId(g_win, NULL) == GetCurrentThreadId()) DestroyWindow(g_win);
        else PostMessageA(g_win, WM_CLOSE, 0, 0);
        g_win = NULL;
    }
}

/* Result for automated hosts: bit i = check i passed, bit (16 + i) = check i failed. */
__declspec(dllexport) int __cdecl Diag_Result(void)
{
    int i, r = 0;
    for (i = 0; i < C_COUNT; i++) { if (g_res[i] > 0) r |= 1 << i; else if (g_res[i] < 0) r |= 1 << (16 + i); }
    return r;
}

BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID reserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        char *slash;
        g_dll = h;
        DisableThreadLibraryCalls(h);
        InitializeCriticalSection(&g_logLock);
        GetModuleFileNameA(h, g_logPath, sizeof(g_logPath));
        slash = strrchr(g_logPath, '\\');
        if (slash) strcpy(slash + 1, "MdApiDiag.log"); else strcpy(g_logPath, "MdApiDiag.log");
        LogLine("==================== MdApiDiag loaded (process %lu) ====================", GetCurrentProcessId());
        Set(C_LOAD, 1, "DllMain(PROCESS_ATTACH) at %p", h);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        int i;
        if (g_afterExit) LogLine("FAIL: %ld callback(s) arrived AFTER On_Exit", g_afterExit);
        if (!g_exited) LogLine("NOTE: DLL unloaded without On_Exit%s", reserved ? " (process exit)" : "");
        LogLine("summary:");
        for (i = 0; i < C_COUNT; i++)
            LogLine("  %-34s %s  %s", g_names[i], g_res[i] > 0 ? "PASS" : g_res[i] < 0 ? "FAIL" : "not reached", g_detail[i]);
        LogLine("unloaded");
        EnterCriticalSection(&g_logLock);
        if (g_log) { fclose(g_log); g_log = NULL; }
        LeaveCriticalSection(&g_logLock);
    }
    return TRUE;
}
