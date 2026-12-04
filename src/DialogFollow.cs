using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;

namespace PathDock;

internal sealed class DialogFollow : IDisposable
{
    sealed record Visit(IntPtr Explorer, int ExplorerProcess, long Token, long Time, string? CachedPath = null);
    sealed record WorkItem(bool CacheOnly, IntPtr Window, int Process, long Generation, long FilenameVersion, long Time, long VisitToken = 0);
    readonly Action<Action> post;
    readonly DialogFollowNative.EventCallback foregroundCallback, valueCallback;
    readonly Channel<WorkItem> queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(2) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly object workerLock = new();
    IntPtr foregroundHook, valueHook, destroyHook, previous;
    string previousClass = "";
    int stopped, watchReady;
    long generation, visitToken, completedToken, completedDialog, filenameVersion, folderVersion;
    Visit? visit;
    FollowDialog? target;
    Thread? worker;

    internal DialogFollow(Action<Action> post)
    {
        this.post = post;
        foregroundCallback = ForegroundChanged; valueCallback = ValueChanged;
        foregroundHook = DialogFollowNative.SetWinEventHook(3, 3, IntPtr.Zero, foregroundCallback, 0, 0, 0);
        if (foregroundHook == IntPtr.Zero) throw new InvalidOperationException("无法监听文件对话框切换。");
        ForegroundChanged(IntPtr.Zero, 3, DialogFollowNative.GetForegroundWindow(), 0, 0, 0, 0);
    }
    void EnsureWorker()
    {
        lock (workerLock)
        {
            if (worker != null || Volatile.Read(ref stopped) != 0) return;
            worker = new Thread(ReadRequests) { IsBackground = true, Name = "PathDock dialog follow", Priority = ThreadPriority.BelowNormal };
            worker.SetApartmentState(ApartmentState.STA); worker.Start();
        }
    }
    void ForegroundChanged(IntPtr hook, uint evt, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (Volatile.Read(ref stopped) != 0 || window == IntPtr.Zero || window == previous || window != DialogFollowNative.GetForegroundWindow()) return;
        var current = Interlocked.Increment(ref generation);
        var now = clock.ElapsedMilliseconds;
        var source = Volatile.Read(ref visit);
        if (previousClass is "CabinetWClass" or "ExploreWClass" && source?.Explorer == previous)
        {
            var refreshed = source with { Time = now };
            Volatile.Write(ref visit, refreshed);
            // Snapshot the active Explorer folder as the user leaves so closing Explorer afterwards still works.
            if (DialogFollowNative.Class(window) != "#32770")
            {
                queue.Writer.TryWrite(new WorkItem(true, previous, refreshed.ExplorerProcess, current, 0, now, refreshed.Token));
                EnsureWorker();
            }
        }
        previous = window; previousClass = DialogFollowNative.Class(window);
        var tracked = Volatile.Read(ref target);
        if (tracked != null && !DialogFollowNative.IsWindow(new IntPtr(tracked.Identity.Window))) Watch(null);
        if (previousClass is "CabinetWClass" or "ExploreWClass")
        {
            var explorerPid = DialogFollowNative.ProcessId(window);
            var token = ++visitToken;
            Volatile.Write(ref visit, new(window, explorerPid, token, now));
            return;
        }
        if (previousClass != "#32770") return;
        var pid = DialogFollowNative.ProcessId(window);
        if (pid == Environment.ProcessId || pid == 0) return;
        var request = new WorkItem(false, window, pid, current, Interlocked.Read(ref filenameVersion), now);
        if (!queue.Writer.TryWrite(request)) return;
        EnsureWorker();
    }
    void ValueChanged(IntPtr hook, uint evt, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        var current = Volatile.Read(ref target);
        if (current == null || Volatile.Read(ref stopped) != 0) return;
        if (evt == 0x8001)
        {
            if (window != new IntPtr(current.Identity.Window) || objectId != 0 || childId != 0) return;
            Watch(null);
            return;
        }
        if (window == current.Filename) Interlocked.Increment(ref filenameVersion);
        else if (current.AddressWindows.Contains(window)) Interlocked.Increment(ref folderVersion);
    }
    void Watch(FollowDialog? next)
    {
        Volatile.Write(ref watchReady, 0);
        Volatile.Write(ref target, next);
        Interlocked.Exchange(ref filenameVersion, 0); Interlocked.Exchange(ref folderVersion, 0);
        post(() => {
            if (Volatile.Read(ref stopped) != 0 || !ReferenceEquals(Volatile.Read(ref target), next)) return;
            if (valueHook != IntPtr.Zero) DialogFollowNative.UnhookWinEvent(valueHook);
            if (destroyHook != IntPtr.Zero) DialogFollowNative.UnhookWinEvent(destroyHook);
            valueHook = next == null ? IntPtr.Zero : DialogFollowNative.SetWinEventHook(0x800C, 0x800E, IntPtr.Zero, valueCallback, (uint)next.Identity.Process, 0, 0);
            destroyHook = next == null ? IntPtr.Zero : DialogFollowNative.SetWinEventHook(0x8001, 0x8001, IntPtr.Zero, valueCallback, (uint)next.Identity.Process, 0, 0);
            Volatile.Write(ref watchReady, valueHook != IntPtr.Zero && destroyHook != IntPtr.Zero ? 1 : 0);
        });
    }
    bool Current(WorkItem request) => Volatile.Read(ref stopped) == 0 && request.Generation == Interlocked.Read(ref generation)
        && clock.ElapsedMilliseconds - request.Time <= 1500 && DialogFollowNative.GetForegroundWindow() == request.Window;
    void ReadRequests()
    {
        ExplorerReader? reader = null;
        try
        {
            while (queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                if (!queue.Reader.TryRead(out var request)) continue;
                try
                {
                    if (request.CacheOnly)
                    {
                        var activeVisit = Volatile.Read(ref visit);
                        if (activeVisit == null || activeVisit.Token != request.VisitToken || !DialogFollowNative.IsWindow(activeVisit.Explorer)) continue;
                        reader ??= new ExplorerReader();
                        var snapshot = DialogFollowRules.Select(activeVisit.Explorer.ToInt64(), reader.Read(activeVisit.Explorer));
                        if (snapshot.Location != null)
                        {
                            var latest = Volatile.Read(ref visit);
                            if (latest?.Token == request.VisitToken) Volatile.Write(ref visit, latest with { CachedPath = snapshot.Location.Path });
                        }
                        continue;
                    }
                    if (!Current(request)) continue;
                    var source = Volatile.Read(ref visit);
                    if (source == null || clock.ElapsedMilliseconds - source.Time > 120000) continue;
                    if (source.Token == Interlocked.Read(ref completedToken) && request.Window.ToInt64() == Interlocked.Read(ref completedDialog)) continue;
                    // Resolve the Explorer path first before capturing dialog draft, keeping the UI race window tiny.
                    string? path = null;
                    if (DialogFollowNative.IsWindow(source.Explorer) && DialogFollowNative.ProcessId(source.Explorer) == source.ExplorerProcess)
                    {
                        reader ??= new ExplorerReader();
                        var selection = DialogFollowRules.Select(source.Explorer.ToInt64(), reader.Read(source.Explorer));
                        path = selection.Location?.Path;
                        if (path != null && Volatile.Read(ref visit)?.Token == source.Token)
                            Volatile.Write(ref visit, source with { CachedPath = path });
                    }
                    path ??= source.CachedPath;
                    if (path == null || !Current(request) || !Directory.Exists(path)) continue;

                    var dialog = DialogFollowNative.Describe(request.Window);
                    var readiness = Stopwatch.StartNew();
                    while (dialog == null && Current(request) && readiness.ElapsedMilliseconds < 400)
                    {
                        Thread.Sleep(20);
                        dialog = DialogFollowNative.Describe(request.Window);
                    }
                    if (dialog == null) { Watch(null); continue; }
                    var cached = Volatile.Read(ref target);
                    var isNewDialog = cached == null || cached.Identity != dialog.Identity || cached.Filename != dialog.Filename;
                    if (isNewDialog)
                    {
                        Watch(dialog);
                        var registration = Stopwatch.StartNew();
                        while (Current(request) && Volatile.Read(ref watchReady) == 0 && registration.ElapsedMilliseconds < 150) Thread.Sleep(5);
                    }
                    if (Volatile.Read(ref watchReady) == 0 || !Current(request)) continue;
                    if (DialogFollowNative.LocationMatches(dialog.AddressToolbar, path))
                    {
                        Interlocked.Exchange(ref completedToken, source.Token);
                        Interlocked.Exchange(ref completedDialog, request.Window.ToInt64());
                        continue;
                    }
                    var wait = Stopwatch.StartNew();
                    while (Current(request) && DialogFollowNative.InputBusy() && wait.ElapsedMilliseconds < 350) Thread.Sleep(5);
                    if (!Current(request) || DialogFollowNative.InputBusy()) continue;
                    // Snapshot versions right before capture so initial dialog population doesn't false-abort.
                    var readyFilenameVersion = isNewDialog ? Interlocked.Read(ref filenameVersion) : request.FilenameVersion;
                    var readyFolderVersion = Interlocked.Read(ref folderVersion);
                    var draft = DialogFollowNative.Capture(dialog);
                    if (draft == null || readyFilenameVersion != Interlocked.Read(ref filenameVersion)) continue;
                    var intent = new NavigationIntent(dialog.Identity, source.Token, path, request.Generation, readyFilenameVersion, request.Time, readyFolderVersion);
                    var live = new LiveState(dialog.Identity, DialogFollowNative.IdentityMatches(dialog), DialogFollowNative.GetForegroundWindow() == request.Window,
                        true, true, true, true, Interlocked.Read(ref generation), Interlocked.Read(ref filenameVersion), DialogFollowNative.InputBusy(), false,
                        (int)wait.ElapsedMilliseconds, clock.ElapsedMilliseconds, Interlocked.Read(ref folderVersion));
                    if (DialogCommitRules.Check(intent, live) != "Ready" || !DialogFollowNative.DraftUnchanged(dialog, draft)) continue;
                    bool Valid() => Current(request);
                    if (DialogFollowNative.Navigate(dialog, draft, path, Valid))
                    {
                        Interlocked.Exchange(ref completedToken, source.Token);
                        Interlocked.Exchange(ref completedDialog, request.Window.ToInt64());
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine("PathDock dialog follow skipped: " + ex.Message);
                    if (ex is COMException or InvalidComObjectException)
                    {
                        try { reader?.Dispose(); } catch (COMException) { } catch (InvalidComObjectException) { }
                        reader = null;
                    }
                }
            }
        }
        finally { try { reader?.Dispose(); } catch (COMException) { } catch (InvalidComObjectException) { } }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        Interlocked.Increment(ref generation);
        if (foregroundHook != IntPtr.Zero) { DialogFollowNative.UnhookWinEvent(foregroundHook); foregroundHook = IntPtr.Zero; }
        if (valueHook != IntPtr.Zero) { DialogFollowNative.UnhookWinEvent(valueHook); valueHook = IntPtr.Zero; }
        if (destroyHook != IntPtr.Zero) { DialogFollowNative.UnhookWinEvent(destroyHook); destroyHook = IntPtr.Zero; }
        queue.Writer.TryComplete();
    }
}
