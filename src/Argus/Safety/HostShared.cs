using System.IO.MemoryMappedFiles;

namespace Argus.Safety;

/// <summary>
/// Fast state shared by the one host and every MCP session: halt, hook availability, physical input timestamps and
/// activity. A pipe carries the slow things (overlay text); this carries what is read on every keystroke.
/// </summary>
internal sealed unsafe class HostShared : IDisposable
{
    public static string Map => HostNames.StateMap;
    private const int Slots = 12;
    private const int Bytes = Slots * sizeof(long);

    private const int IHalted = 0, IHooks = 1, IHotkey = 2, IUserInput = 3, IUiEvent = 4,
        ITravel = 5, IKeyDown = 6, IDeliberate = 7, IActivity = 8;

    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _base;

    private HostShared(MemoryMappedFile map)
    {
        _map = map;
        _view = map.CreateViewAccessor(0, Bytes);
        _base = null;
        byte* p = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _base = p + _view.PointerOffset;
    }

    public static HostShared Create() => new(MemoryMappedFile.CreateOrOpen(Map, Bytes));

    public static HostShared? TryOpen()
    {
        try { return new HostShared(MemoryMappedFile.OpenExisting(Map)); }
        catch { return null; }
    }

    private ref long Slot(int i) => ref *(long*)(_base + i * sizeof(long));

    private long Get(int i) => Interlocked.Read(ref Slot(i));
    private void Set(int i, long v) => Interlocked.Exchange(ref Slot(i), v);

    public bool Halted { get => Get(IHalted) != 0; set => Set(IHalted, value ? 1 : 0); }
    public bool HooksActive { get => Get(IHooks) != 0; set => Set(IHooks, value ? 1 : 0); }
    public bool HotkeyActive { get => Get(IHotkey) != 0; set => Set(IHotkey, value ? 1 : 0); }
    public long LastUserInputTick { get => Get(IUserInput); set => Set(IUserInput, value); }
    public long LastUiEventTick { get => Get(IUiEvent); set => Set(IUiEvent, value); }
    public long Travel => Get(ITravel);
    public long LastKeyDownTick => Get(IKeyDown);
    public long LastDeliberateTick => Get(IDeliberate);
    public long LastActivityTick => Get(IActivity);
    public void AddTravel(int px) => Interlocked.Add(ref Slot(ITravel), px);
    public void KeyDown(long tick) => Set(IKeyDown, tick);
    public void Deliberate(long tick) => Set(IDeliberate, tick);
    public void NoteActivity() => Set(IActivity, Environment.TickCount64);

    public void Dispose()
    {
        try { _view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
        _view.Dispose();
        _map.Dispose();
    }
}
