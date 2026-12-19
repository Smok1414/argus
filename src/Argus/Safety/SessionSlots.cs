using System.IO.MemoryMappedFiles;

namespace Argus.Safety;

/// <summary>
/// Several Argus sessions run at once (one process per MCP client). Each claims a slot for its lifetime; the islands
/// that are on screen stack downward from the top of the screen by slot order instead of drawing over one another.
/// A slot is claimed with a named mutex (so a crashed process frees it), its "island visible" flag lives in a small
/// shared memory block. Both are per Windows session.
/// </summary>
internal sealed class SessionSlots : IDisposable
{
    private const int Count = 8;
    private const string MapName = @"Local\Argus.Slots";
    private static string MutexName(int i) => $@"Local\Argus.Slot.{i}";

    private readonly MemoryMappedFile? _map;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly Mutex?[] _others = new Mutex?[Count];
    private Mutex? _mine;
    private int _slot = -1;

    /// <summary>Must be created on a thread that lives as long as the process (a mutex belongs to the thread that took it).</summary>
    public SessionSlots()
    {
        try
        {
            _map = MemoryMappedFile.CreateOrOpen(MapName, Count);
            _view = _map.CreateViewAccessor(0, Count);
            for (int i = 0; i < Count && _slot < 0; i++)
            {
                var m = new Mutex(false, MutexName(i));
                bool got;
                try { got = m.WaitOne(0); }
                catch (AbandonedMutexException) { got = true; } // the previous owner died: the slot is ours
                if (got) { _mine = m; _slot = i; _view.Write(i, (byte)0); }
                else m.Dispose();
            }
        }
        catch (Exception e) { Core.Log.Debug("session slots unavailable: " + e.Message); }
    }

    /// <summary>Tell the other sessions whether this one's island is on screen.</summary>
    public void SetVisible(bool visible)
    {
        if (_slot < 0 || _view == null) return;
        try { _view.Write(_slot, (byte)(visible ? 1 : 0)); } catch { }
    }

    /// <summary>How many other sessions with a lower slot number show an island right now (0 = the top of the stack).</summary>
    public int Rank()
    {
        if (_slot < 0 || _view == null) return 0;
        int rank = 0;
        for (int i = 0; i < _slot; i++)
        {
            try
            {
                if (_view.ReadByte(i) != 1) continue;
                var m = _others[i] ??= Mutex.TryOpenExisting(MutexName(i), out var opened) ? opened : null;
                if (m == null) continue;
                bool free;
                try { free = m.WaitOne(0); }
                catch (AbandonedMutexException) { free = true; }
                if (free) { try { m.ReleaseMutex(); } catch { } continue; } // nobody holds it: a stale flag of a dead process
                rank++;
            }
            catch { /* a broken slot never moves the island */ }
        }
        return rank;
    }

    public void Dispose()
    {
        SetVisible(false);
        try { _mine?.ReleaseMutex(); } catch { }
        _mine?.Dispose();
        _view?.Dispose();
        _map?.Dispose();
    }
}
