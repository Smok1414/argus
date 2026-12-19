using System.Security.Cryptography;
using System.Text;
using Argus.Core;

namespace Argus.Safety;

/// <summary>Serializes one complete action and its expectation on the same browser tab across MCP processes.</summary>
internal sealed class BrowserCallLock : IDisposable
{
    private readonly Mutex _mutex;
    private BrowserCallLock(Mutex mutex) => _mutex = mutex;

    public static BrowserCallLock Acquire(CdpTarget tab, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string identity = (tab is ExtTab ext ? ext.ConnectionId : "devtools") + ":" + tab.Id;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
        var mutex = new Mutex(false, @"Local\Argus.Browser." + hash);
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException)
        {
            mutex.ReleaseMutex(); mutex.Dispose();
            throw new ToolError("The previous controller ended during a browser action. Its result is unknown; read the page before deciding what to do. This action was not sent.");
        }
        if (!acquired) { mutex.Dispose(); throw ToolError.Busy("BUSY: another Argus session is working in this browser tab. Nothing was queued or sent. Observe fresh state after it finishes."); }
        if (ct.IsCancellationRequested) { mutex.ReleaseMutex(); mutex.Dispose(); ct.ThrowIfCancellationRequested(); }
        return new BrowserCallLock(mutex);
    }

    public void Dispose() { try { _mutex.ReleaseMutex(); } finally { _mutex.Dispose(); } }
}
