using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PathDock;

public sealed class ShellSession
{
    public string Id { get; set; } = "";
    public int Pid { get; set; }
    public long StartedTicks { get; set; }
    public long Generation { get; set; }
    public string Cwd { get; set; } = "";
    public string State { get; set; } = "";
    public string TitleMarker { get; set; } = "";
    public string PipeName { get; set; } = "";
    public int BridgeVersion { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

// Single persistent STA background thread for COM (Explorer) and clipboard work.
// Avoids creating and destroying a new OS thread + COM apartment on every call.
internal static class StaWorker
{
    static readonly BlockingCollection<Action> queue = new();
    static readonly object startGate = new();
    static Thread? thread;
    static ExplorerReader? explorer;

    static void EnsureStarted()
    {
        if (thread != null) return;
        lock (startGate)
        {
            if (thread != null) return;
            thread = new Thread(() =>
            {
                foreach (var work in queue.GetConsumingEnumerable())
                {
                    try { work(); } catch { }
                }
            }) { IsBackground = true, Name = "PathDock STA worker", Priority = ThreadPriority.BelowNormal };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
    }

    public static Task<T> Run<T>(Func<T> work)
    {
        EnsureStarted();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(() =>
        {
            try { completion.SetResult(work()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return completion.Task;
    }

    public static Task<T> WithExplorer<T>(Func<ExplorerReader, T> work) => Run(() =>
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                explorer ??= new ExplorerReader();
                return work(explorer);
            }
            catch (Exception ex) when (ex is COMException or InvalidComObjectException)
            {
                try { explorer?.Dispose(); } catch { }
                explorer = null;
                if (attempt == 1) throw;
            }
        }
        throw new InvalidOperationException("Explorer unavailable.");
    });
}

internal static class Services
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    static readonly SemaphoreSlim navigationGate = new(1, 1);

    public static Task SetClipboardText(string text) => StaWorker.Run(() => { System.Windows.Clipboard.SetText(text); return true; });

    public static async Task<string> RunPowerShell(string script, params string[] args)
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        var info = new ProcessStartInfo(File.Exists(executable) ? executable : "pwsh.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var part in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", script }.Concat(args)) info.ArgumentList.Add(part);
        using var process = Process.Start(info) ?? throw new IOException("无法启动 PowerShell。");
        var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(cancellation.Token); } catch { try { process.Kill(true); } catch { } throw new TimeoutException("PowerShell 操作超时。"); }
        var text = await output; var error = await errors;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "PowerShell 操作失败。" : error.Trim());
        return text;
    }

    public static Task<List<string>> ExplorerFolders() => StaWorker.WithExplorer(reader =>
        reader.Read()
            .Where(loc => loc.FileSystem && loc.IsFolder && DialogFollowRules.ValidFileSystemPath(loc.Path))
            .Select(loc => { try { return DockStore.Normalize(loc.Path); } catch { return ""; } })
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList());

    public static Task<bool> NavigateExplorer(IntPtr explorerHwnd, string path) => StaWorker.WithExplorer(reader =>
        Directory.Exists(path) && reader.NavigateActiveTab(explorerHwnd, path));

    public static Task<bool> NavigateFileDialog(IntPtr dialogHwnd, string path) => StaWorker.Run(() =>
    {
        if (!Directory.Exists(path)) return false;
        var dialog = DialogFollowNative.Describe(dialogHwnd);
        if (dialog == null) return false;
        var draft = DialogFollowNative.Capture(dialog);
        if (draft == null) return false;
        return DialogFollowNative.Navigate(dialog, draft, path, () => DialogFollowNative.IsWindow(dialogHwnd));
    });

    static bool QueryPipeStatus(ShellSession session)
    {
        if (string.IsNullOrEmpty(session.PipeName)) return false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(60);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
            writer.WriteLine("STATUS");
            var line = reader.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(150)).GetAwaiter().GetResult();
            if (string.IsNullOrEmpty(line)) return false;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            session.State = root.TryGetProperty("State", out var st) ? st.GetString() ?? "" : "";
            session.Generation = root.TryGetProperty("Generation", out var gen) ? gen.GetInt64() : session.Generation;
            session.Cwd = root.TryGetProperty("Cwd", out var cwd) ? cwd.GetString() ?? session.Cwd : session.Cwd;
            return session.State == "Idle";
        }
        catch { return false; }
    }

    static ShellSession? ReadLiveSessionFile(string file)
    {
        try
        {
            var session = JsonSerializer.Deserialize<ShellSession>(File.ReadAllText(file), Json);
            if (session == null || session.Id != Path.GetFileNameWithoutExtension(file)) return null;
            Process? process = null;
            try { process = Process.GetProcessById(session.Pid); }
            catch (ArgumentException) { try { File.Delete(file); } catch { } return null; }
            using (process)
            {
                if (process.StartTime.ToUniversalTime().Ticks != session.StartedTicks || !process.ProcessName.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(file); } catch { }
                    return null;
                }
            }
            if (session.BridgeVersion >= 4 && !string.IsNullOrEmpty(session.PipeName))
                return QueryPipeStatus(session) ? session : null;
            return session.State == "Idle" && (DateTimeOffset.UtcNow - session.UpdatedUtc).TotalMilliseconds is >= 0 and <= 1200 ? session : null;
        }
        catch { return null; }
    }

    public static List<ShellSession> Sessions(string root)
    {
        var directory = Path.Combine(root, "sessions"); if (!Directory.Exists(directory)) return new();
        var list = new List<ShellSession>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var session = ReadLiveSessionFile(file);
            if (session != null) list.Add(session);
        }
        return list;
    }

    public static ShellSession? MatchSession(string root, TargetWindow target)
    {
        // Fast path: match ONLY the single session file indicated by [PD:xxxxxx] in the window title,
        // avoiding opening or querying unrelated PowerShell tabs.
        var markerMatch = System.Text.RegularExpressions.Regex.Match(target.Title, @"\[PD:([0-9a-f]{6})\]");
        if (!markerMatch.Success) return null;
        var directory = Path.Combine(root, "sessions");
        if (!Directory.Exists(directory)) return null;
        var prefix = markerMatch.Groups[1].Value;
        var candidates = new List<ShellSession>();
        foreach (var file in Directory.EnumerateFiles(directory, prefix + "*.json"))
        {
            var session = ReadLiveSessionFile(file);
            if (session != null) candidates.Add(session);
        }
        return MatchSession(candidates, target);
    }

    internal static ShellSession? MatchSession(IEnumerable<ShellSession> candidates, TargetWindow target)
    {
        var matches = candidates.Where(s => !string.IsNullOrEmpty(s.TitleMarker) && target.Title.Contains(s.TitleMarker, StringComparison.Ordinal)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    public static async Task SwitchSession(string root, ShellSession session, string path, TargetWindow? target = null)
    {
        if (!await navigationGate.WaitAsync(0)) throw new InvalidOperationException("正在切换目录，请稍候再试。");
        try { await SwitchSessionCore(root, session, path, target); }
        finally { navigationGate.Release(); }
    }

    static void ValidateSwitchResponse(JsonElement response, string path)
    {
        if (response.GetProperty("Result").GetString() != "Applied")
        {
            var code = response.TryGetProperty("Code", out var reason) ? reason.GetString() : "LegacyBridge";
            throw new InvalidOperationException(code switch
            {
                "FocusChanged" => "目标窗口或标签已变化，未切换目录。",
                "Expired" => "切换请求超时，已取消。",
                "GenerationChanged" => "目标正在输入或执行命令，未切换目录。",
                "NavigationFailed" => "无法访问目录：" + (response.TryGetProperty("Message", out var detail) ? detail.GetString() : path),
                "LegacyBridge" => "切换未完成，请重新打开目标 PowerShell 标签后再试。",
                _ => "切换未执行：" + code
            });
        }
        if (!response.TryGetProperty("Path", out var actual) || !string.Equals(DockStore.Normalize(actual.GetString()!), DockStore.Normalize(path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("会话返回的目录与请求不一致，请检查目标会话。");
    }

    static async Task SwitchSessionCore(string root, ShellSession session, string path, TargetWindow? target)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var lifetime = session.BridgeVersion < 2 ? 1200 : 2500;
        var payload = JsonSerializer.Serialize(new
        {
            Id = requestId,
            Session = session.Id,
            Generation = session.Generation,
            Path = path,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMilliseconds(lifetime),
            RequireForeground = target != null,
            TargetWindow = target?.Handle.ToInt64() ?? 0,
            TargetTitle = target?.Title ?? ""
        });

        if (session.BridgeVersion >= 4 && !string.IsNullOrEmpty(session.PipeName))
        {
            var replyLine = await Task.Run(async () =>
            {
                using var pipe = new NamedPipeClientStream(".", session.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(200);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 2048, true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 2048, true);
                await writer.WriteLineAsync("SWITCH " + payload);
                return await reader.ReadLineAsync();
            }).WaitAsync(TimeSpan.FromSeconds(3));
            if (string.IsNullOrEmpty(replyLine))
                throw new TimeoutException("未收到会话确认，请检查目标目录；请求已过期，不会延迟执行。");
            using var document = JsonDocument.Parse(replyLine);
            ValidateSwitchResponse(document.RootElement, path);
            return;
        }

        // Legacy file-based fallback for older running PowerShell tabs (BridgeVersion <= 3).
        var fresh = await Task.Run(() => Sessions(root).FirstOrDefault(s => s.Id == session.Id && s.Generation == session.Generation));
        if (fresh == null) throw new InvalidOperationException("会话状态已变化。请确认目标处于空提示符后重试。");
        var request = Path.Combine(root, "requests", session.Id + ".json"); var reply = Path.Combine(root, "replies", requestId + ".json");
        var temporary = request + ".tmp";
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(request)!); Directory.CreateDirectory(Path.GetDirectoryName(reply)!);
            File.WriteAllText(temporary, payload);
            File.Move(temporary, request, true);
        });
        try
        {
            for (var i = 0; i < 100; i++)
            {
                if (File.Exists(reply))
                {
                    using var document = JsonDocument.Parse(await File.ReadAllTextAsync(reply));
                    ValidateSwitchResponse(document.RootElement, path);
                    return;
                }
                await Task.Delay(30);
            }
            throw new TimeoutException("未收到会话确认，请检查目标目录；请求已过期，不会延迟执行。");
        }
        finally { try { if (File.Exists(request)) File.Delete(request); if (File.Exists(reply)) File.Delete(reply); } catch { } }
    }

    public static async Task ManageIntegration(string root, bool install) => await RunPowerShell(Path.Combine(AppContext.BaseDirectory, "Integration", "manage.ps1"), "-Mode", install ? "Install" : "Remove", "-Root", root);
}
