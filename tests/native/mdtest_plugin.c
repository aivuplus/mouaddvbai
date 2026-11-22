/*
 * MD-API test plugin (test project only, never shipped with MouadSmartDVB).
 * Exercises the host the way AltDVB-style plugins do: On_Start / On_Channel_Change / On_Exit,
 * SendMessage(WM_USER, MDAPI_xxx) requests and a section filter on PID 0 (PAT).
 * Build (x86): cl /nologo /LD /O2 mdtest_plugin.c /link /DEF:mdtest_plugin.def user32.lib kernel32.lib /OUT:mdtest.dll
 */
#include <windows.h>
#include <string.h>

#define MDAPI_GET_PROGRAMM      0x01020010
#define MDAPI_SET_PROGRAMM      0x01020011
#define MDAPI_START_FILTER      0x01020020
#define MDAPI_STOP_FILTER       0x01020021
#define MDAPI_SCAN_CURRENT_TP   0x01020030
#define MDAPI_GET_VERSION       0x01020100
#define MDAPI_DVB_COMMAND       0x01020060

#pragma pack(push, 1)
typedef struct
{
    WORD  DLL_ID;
    WORD  Filter_ID;
    WORD  Pid;
    char  Name[34];
    DWORD Irq_Call_Adresse;
    int   Running_ID;
} TSTART_FILTER;                    /* offsets 0x00 0x02 0x04 0x06 0x28 0x2C */
#pragma pack(pop)

typedef struct { unsigned char b[804]; } TPROGRAMM82;   /* layout checked by the host (0x324 bytes) */

static HWND g_hwnd;
static int  g_dllId;
static volatile LONG g_sections;     /* PAT sections received */
static volatile LONG g_blockMs;      /* next callback sleeps this long (hang test) */
static volatile LONG g_started, g_exits, g_channelChanges, g_lastSid, g_versionOk, g_filterOk;

static volatile LONG g_tsPackets;

/* TS filter: changes the packet in place like a descrambler plugin (clears the scrambling bits, marks byte 4). */
static void __cdecl TsIrq(int filterId, int length, unsigned char *data)
{
    if (length == 188 && data != NULL && data[0] == 0x47)
    {
        data[3] &= 0x3F;
        data[4] = 0xAB;
        InterlockedIncrement(&g_tsPackets);
    }
}

static volatile LONG g_lastLength, g_badChunks, g_cbThread;

/* Section filter: AltDVB delivers the raw payload of each packet (184 bytes, or 368 / 920 when configured):
 * byte 0 = pointer field, then the section (PAT: table id 0x00). Anything else is counted as a bad chunk. */
static void __cdecl FilterIrq(int filterId, int length, unsigned char *data)
{
    LONG ms = InterlockedExchange(&g_blockMs, 0);
    if (ms > 0) Sleep((DWORD)ms);
    InterlockedExchange(&g_lastLength, length);
    InterlockedExchange(&g_cbThread, (LONG)GetCurrentThreadId());
    if (data == NULL || length <= 0 || length % 184 != 0) { InterlockedIncrement(&g_badChunks); return; }
    if (data[0] <= 180 && data[1 + data[0]] == 0x00 && (data[2 + data[0]] & 0xC0) == 0x80) InterlockedIncrement(&g_sections);
}

__declspec(dllexport) void __cdecl On_Send_Dll_ID_Name(char *name)
{
    strcpy(name, "MD-API Test Plugin");
}

__declspec(dllexport) void __cdecl On_Start(HINSTANCE hInst, HWND hwnd, BOOLEAN logSet, int dllId, char *hotKey, char *apiVersion, int *keepRunning)
{
    char ver[128];
    g_hwnd = hwnd;
    g_dllId = dllId;
    strcpy(hotKey, "Ctrl+T");
    if (keepRunning) *keepRunning = 1;
    memset(ver, 0, sizeof(ver));
    if (SendMessageA(hwnd, WM_USER, MDAPI_GET_VERSION, (LPARAM)ver) == 1 && strstr(ver, "MD-API") != NULL) g_versionOk = 1;
    InterlockedIncrement(&g_started);
}

__declspec(dllexport) void __cdecl On_Exit(HINSTANCE hInst, HWND hwnd, BOOLEAN logSet)
{
    InterlockedIncrement(&g_exits);
}

__declspec(dllexport) void __cdecl On_Channel_Change(TPROGRAMM82 programm)
{
    TSTART_FILTER sf;
    g_lastSid = *(WORD *)(programm.b + 0x7A);
    InterlockedIncrement(&g_channelChanges);
    memset(&sf, 0, sizeof(sf));
    sf.DLL_ID = (WORD)g_dllId;
    sf.Filter_ID = 1;
    sf.Pid = 0x0000;                   /* PAT, section mode */
    strcpy(sf.Name, "test PAT");
    sf.Irq_Call_Adresse = (DWORD)(DWORD_PTR)FilterIrq;
    if (SendMessageA(g_hwnd, WM_USER, MDAPI_START_FILTER, (LPARAM)&sf) == 1 && sf.Running_ID != 0) g_filterOk = 1;
}

__declspec(dllexport) void __cdecl On_Filter_Close(int filterOffset) { }
__declspec(dllexport) void __cdecl On_Hot_Key(void) { }

/* ---- test probes (called by the test program) ---- */
__declspec(dllexport) int  __cdecl Test_Started(void) { return g_started; }
__declspec(dllexport) int  __cdecl Test_Exits(void) { return g_exits; }
__declspec(dllexport) int  __cdecl Test_ChannelChanges(void) { return g_channelChanges; }
__declspec(dllexport) int  __cdecl Test_LastSid(void) { return g_lastSid; }
__declspec(dllexport) int  __cdecl Test_VersionOk(void) { return g_versionOk; }
__declspec(dllexport) int  __cdecl Test_FilterOk(void) { return g_filterOk; }
__declspec(dllexport) int  __cdecl Test_Sections(void) { return g_sections; }
__declspec(dllexport) void __cdecl Test_BlockNextCallback(int ms) { InterlockedExchange(&g_blockMs, ms); }
__declspec(dllexport) int  __cdecl Test_TsPackets(void) { return g_tsPackets; }
__declspec(dllexport) int  __cdecl Test_LastLength(void) { return g_lastLength; }
__declspec(dllexport) int  __cdecl Test_BadChunks(void) { return g_badChunks; }
__declspec(dllexport) int  __cdecl Test_CallbackThread(void) { return g_cbThread; }

/* Starts a TS-mode filter (PID | 0x8000) with filter id 2; returns the running id (0 = refused). */
__declspec(dllexport) int __cdecl Test_StartTsFilter(int pid)
{
    TSTART_FILTER sf;
    memset(&sf, 0, sizeof(sf));
    sf.DLL_ID = (WORD)g_dllId;
    sf.Filter_ID = 2;
    sf.Pid = (WORD)(pid | 0x8000);
    strcpy(sf.Name, "test TS");
    sf.Irq_Call_Adresse = (DWORD)(DWORD_PTR)TsIrq;
    if (SendMessageA(g_hwnd, WM_USER, MDAPI_START_FILTER, (LPARAM)&sf) != 1) return 0;
    return sf.Running_ID;
}

/* Starts the PAT filter (id 1) again without STOP_FILTER; returns the running id. */
__declspec(dllexport) int __cdecl Test_RestartPatFilter(void)
{
    TSTART_FILTER sf;
    memset(&sf, 0, sizeof(sf));
    sf.DLL_ID = (WORD)g_dllId;
    sf.Filter_ID = 1;
    sf.Pid = 0x0000;
    strcpy(sf.Name, "test PAT");
    sf.Irq_Call_Adresse = (DWORD)(DWORD_PTR)FilterIrq;
    if (SendMessageA(g_hwnd, WM_USER, MDAPI_START_FILTER, (LPARAM)&sf) != 1) return 0;
    return sf.Running_ID;
}

__declspec(dllexport) int __cdecl Test_StopFilter(int runningId)
{
    return (int)SendMessageA(g_hwnd, WM_USER, MDAPI_STOP_FILTER, (LPARAM)runningId);
}

/* Sends MDAPI_SET_PROGRAMM for (sid, frequency in kHz, volt 0x12 = H / 0x0D = V, ECM PID); returns the host's answer. */
__declspec(dllexport) int __cdecl Test_SetProgramm(int sid, unsigned int freqKHz, int volt, int ecm)
{
    TPROGRAMM82 p;
    memset(&p, 0, sizeof(p));
    *(unsigned int *)(p.b + 0x5C) = freqKHz;
    p.b[0x61] = (unsigned char)volt;
    *(WORD *)(p.b + 0x78) = (WORD)ecm;
    *(WORD *)(p.b + 0x7A) = (WORD)sid;
    return (int)SendMessageA(g_hwnd, WM_USER, MDAPI_SET_PROGRAMM, (LPARAM)&p);
}

/* Sends a request the host does not support; must be answered 0 (no fake success). */
__declspec(dllexport) int __cdecl Test_ScanCurrentTp(void)
{
    return (int)SendMessageA(g_hwnd, WM_USER, MDAPI_SCAN_CURRENT_TP, 0);
}

/* Sends control word 11 22 33 66 44 55 66 FF with DVB_COMMAND (length 7, parity at [6]) in MD-API order:
 * four 16-bit little-endian words, i.e. the bytes of each pair swapped, as plugins send it to AltDVB. */
__declspec(dllexport) int __cdecl Test_SendCw(int parity)
{
    static const unsigned char cw[8] = { 0x11, 0x22, 0x33, 0x66, 0x44, 0x55, 0x66, 0xFF };
    unsigned char b[16];
    int i;
    memset(b, 0, sizeof(b));
    *(WORD *)b = 7;
    b[6] = (unsigned char)parity;
    for (i = 0; i < 4; i++) { b[8 + 2 * i] = cw[2 * i + 1]; b[8 + 2 * i + 1] = cw[2 * i]; }
    return (int)SendMessageA(g_hwnd, WM_USER, MDAPI_DVB_COMMAND, (LPARAM)b);
}
