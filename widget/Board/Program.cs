using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Windows.Widgets.Providers;
using WinRT;

namespace DeskWidget.Board;

static class Program
{
    const uint CLSCTX_LOCAL_SERVER = 0x4;
    const uint REGCLS_MULTIPLEUSE = 0x1;

    [DllImport("ole32.dll")]
    static extern int CoRegisterClassObject([MarshalAs(UnmanagedType.LPStruct)] Guid rclsid,
        [MarshalAs(UnmanagedType.IUnknown)] object pUnk, uint dwClsContext, uint flags, out uint lpdwRegister);

    [DllImport("ole32.dll")]
    static extern int CoRevokeClassObject(uint dwRegister);

    [MTAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--print") return Print(args);

        ComWrappersSupport.InitializeComWrappers();
        int hr = CoRegisterClassObject(Guid.Parse(WidgetProvider.Clsid), new WidgetProviderFactory<WidgetProvider>(),
            CLSCTX_LOCAL_SERVER, REGCLS_MULTIPLEUSE, out uint cookie);
        if (hr != 0) return hr;
        // 위젯 호스트가 마지막 위젯을 지울 때까지 떠 있는다
        WidgetProvider.EmptyEvent.WaitOne();
        CoRevokeClassObject(cookie);
        return 0;
    }

    /// <summary>
    /// 시험용: 카드 틀과 데이터를 JSON으로 찍는다.
    /// --print schedule|calendar small|medium|large out.json [--data desk.json] [--ics a.ics]... [--holidays h.ics] [--today 2026-10-16]
    /// </summary>
    static int Print(string[] args)
    {
        string? Get(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var def = args[1] == "calendar" ? Cards.Calendar : Cards.Schedule;
        var size = Enum.Parse<CardSize>(args[2], ignoreCase: true);
        var today = DeskState.ParseKey(Get("--today") ?? "") ?? DateOnly.FromDateTime(DateTime.Now);
        var desk = Get("--data") is { } d ? DeskState.Parse(File.ReadAllText(d)) : null;
        var feeds = args.Select((a, i) => (a, i)).Where(x => x.a == "--ics").Select((x, n) => CalendarFeed.Parse(File.ReadAllText(args[x.i + 1]), n, today)).ToList();
        var hol = Get("--holidays") is { } h ? CalendarFeed.ParseHolidays(File.ReadAllText(h), today) : new Dictionary<DateOnly, Holiday>();
        var agenda = new Agenda(desk, feeds, hol);
        var state = new Cards.State(agenda, today, DateTimeOffset.Now, Array.Empty<string>(), !agenda.HasData, CanCheck: desk != null);
        var data = def == Cards.Calendar ? Cards.CalendarData(state, size, 0) : Cards.ScheduleData(state, size);
        var template = JsonDocument.Parse(Cards.Template(def, size)); // 틀이 올바른 JSON인지 확인
        var json = $"{{\"template\":{JsonSerializer.Serialize(template.RootElement)},\"data\":{data.ToJsonString()}}}";
        File.WriteAllText(args[3], json);
        return 0;
    }
}

/// <summary>IClassFactory: 위젯 호스트가 요청하면 WidgetProvider를 만들어 넘긴다.</summary>
[ComImport, ComVisible(false), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("00000001-0000-0000-C000-000000000046")]
interface IClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject);
    [PreserveSig] int LockServer(bool fLock);
}

[ComVisible(true)]
sealed class WidgetProviderFactory<T> : IClassFactory where T : IWidgetProvider, new()
{
    const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);

    public int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;
        if (pUnkOuter != IntPtr.Zero) return CLASS_E_NOAGGREGATION;
        // IUnknown이든 IWidgetProvider든 요청한 인터페이스로 넘겨준다
        IntPtr inspectable = MarshalInspectable<IWidgetProvider>.FromManaged(new T());
        try { return Marshal.QueryInterface(inspectable, in riid, out ppvObject); }
        finally { Marshal.Release(inspectable); }
    }

    public int LockServer(bool fLock) => 0;
}
