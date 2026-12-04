param([string]$DataRoot=(Join-Path $env:LOCALAPPDATA 'PathDock'))
# Optional session-local PathDock integration. No changes to prompt or Enter bindings.
if($global:PathDockSession){return}
$global:PathDockRoot=$DataRoot
foreach($directory in @('sessions','requests','replies','activity')){[void][IO.Directory]::CreateDirectory((Join-Path $global:PathDockRoot $directory))}
$global:PathDockSession=[ordered]@{Id=[guid]::NewGuid().ToString('N');Pid=$PID;StartedTicks=[Diagnostics.Process]::GetCurrentProcess().StartTime.ToUniversalTime().Ticks;Generation=0L;Cwd=$PWD.Path;State='Busy';UpdatedUtc=[datetime]::UtcNow.ToString('o')}
$global:PathDockSession.TitleMarker='[PD:'+$global:PathDockSession.Id.Substring(0,6)+']'
$global:PathDockSession.PipeName='PathDock.Shell.'+$global:PathDockSession.Id
$global:PathDockSession.BridgeVersion=5
if(-not ('PathDockBridgeHost' -as [type])){
  $bridgeSource=@'
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;

public static class PathDockBridgeFocus {
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder b, int n);
  public static bool Matches(long window, string title) {
    if(window==0) return false;
    var active=GetForegroundWindow();
    if(active.ToInt64()!=window) return false;
    var text=new StringBuilder(1024);GetWindowText(active,text,text.Capacity);
    return text.ToString()==title;
  }
}

public static class PathDockBridgeHost {
  static readonly object gate = new object();
  static readonly ManualResetEventSlim replyReady = new ManualResetEventSlim(false);
  static volatile bool running;
  static volatile string pendingRequest;
  static volatile string pendingReply;
  static string sessionId = "";
  static string dataRoot = "";
  static string state = "Busy";
  static long generation;
  static string cwd = "";
  static string pipeName = "";

  public static bool HasPending { get { return pendingRequest != null; } }

  public static string EscapeJson(string s) {
    if (s == null) return "";
    var sb = new StringBuilder(s.Length + 8);
    for (int i = 0; i < s.Length; i++) {
      char c = s[i];
      if (c == '\\') sb.Append("\\\\");
      else if (c == '"') sb.Append("\\\"");
      else if (c == '\r') sb.Append("\\r");
      else if (c == '\n') sb.Append("\\n");
      else if (c == '\t') sb.Append("\\t");
      else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
      else sb.Append(c);
    }
    return sb.ToString();
  }

  public static string BuildReplyJson(string result, string code, string message, string warning, string path) {
    var warnJson = string.IsNullOrEmpty(warning) ? "null" : "\"" + EscapeJson(warning) + "\"";
    return "{\"Result\":\"" + EscapeJson(result) + "\",\"Code\":\"" + EscapeJson(code) + "\",\"Message\":\"" + EscapeJson(message) + "\",\"Warning\":" + warnJson + ",\"Path\":\"" + EscapeJson(path) + "\"}";
  }

  public static void Start(string id, string root, string initialCwd) {
    lock (gate) {
      if (running) return;
      sessionId = id; dataRoot = root; cwd = initialCwd ?? ""; state = "Busy";
      pipeName = "PathDock.Shell." + id;
      running = true;
    }
    var thread = new Thread(ServeLoop) { IsBackground = true, Name = "PathDockBridgePipe", Priority = ThreadPriority.BelowNormal };
    thread.Start();
  }

  public static void Stop() {
    running = false;
    replyReady.Set();
    try {
      using (var wake = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut)) { wake.Connect(30); }
    } catch { }
    try {
      var sessionFile = Path.Combine(dataRoot, "sessions", sessionId + ".json");
      if (File.Exists(sessionFile)) File.Delete(sessionFile);
    } catch { }
  }

  public static void UpdateState(string nextState, long nextGeneration, string nextCwd) {
    lock (gate) { state = nextState; generation = nextGeneration; cwd = nextCwd ?? ""; }
  }

  public static bool TryTakeRequest(out string json) {
    lock (gate) {
      json = pendingRequest;
      if (json == null) return false;
      pendingRequest = null;
      return true;
    }
  }

  public static void CompleteRequest(string replyJson) {
    pendingReply = replyJson;
    replyReady.Set();
  }

  public static void RecordActivity(string path) {
    if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(dataRoot) || string.IsNullOrEmpty(sessionId)) return;
    try {
      var target = Path.Combine(dataRoot, "activity", sessionId + ".json");
      var tmp = target + ".tmp";
      var json = "{\"Path\":\"" + EscapeJson(path) + "\",\"Utc\":\"" + DateTime.UtcNow.ToString("o") + "\",\"Source\":\"PowerShell\"}";
      File.WriteAllText(tmp, json, Encoding.UTF8);
      File.Move(tmp, target, true);
    } catch { }
  }

  static void HandleClient(NamedPipeServerStream server) {
    try {
      using (server)
      using (var reader = new StreamReader(server, Encoding.UTF8, false, 4096, true))
      using (var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true }) {
        string line;
        while (running && (line = reader.ReadLine()) != null) {
          if (line.Length == 0) continue;
          if (line == "STATUS") {
            string s, c; long g;
            lock (gate) { s = state; g = generation; c = cwd; }
            writer.WriteLine("{\"State\":\"" + EscapeJson(s) + "\",\"Generation\":" + g + ",\"Cwd\":\"" + EscapeJson(c) + "\"}");
          } else if (line.StartsWith("SWITCH ")) {
            var payload = line.Substring(7);
            lock (gate) {
              if (pendingRequest != null) {
                writer.WriteLine(BuildReplyJson("Rejected", "Busy", "Another switch is pending", null, cwd));
                continue;
              }
              pendingReply = null;
              replyReady.Reset();
              pendingRequest = payload;
            }
            if (replyReady.Wait(2500) && pendingReply != null) {
              writer.WriteLine(pendingReply);
            } else {
              lock (gate) { if (pendingRequest == payload) pendingRequest = null; }
              writer.WriteLine(BuildReplyJson("Rejected", "Expired", "Request timed out waiting for idle prompt", null, cwd));
            }
          }
        }
      }
    } catch { }
  }

  static void ServeLoop() {
    while (running) {
      NamedPipeServerStream server = null;
      try {
        server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        server.WaitForConnection();
        if (!running) { server.Dispose(); break; }
        var accepted = server;
        server = null;
        ThreadPool.QueueUserWorkItem(_ => HandleClient(accepted));
      } catch {
        if (server != null) { try { server.Dispose(); } catch { } }
        if (running) Thread.Sleep(30);
      }
    }
  }
}
'@
  $dll=Join-Path $global:PathDockRoot 'bridge-v5.dll'
  if([IO.File]::Exists($dll)){
    try{[void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))}catch{}
  }
  if(-not ('PathDockBridgeHost' -as [type])){
    $tmpDll=$dll+'.'+$PID+'.tmp'
    try{
      Add-Type -TypeDefinition $bridgeSource -OutputAssembly $tmpDll -ErrorAction Stop
      try{[IO.File]::Move($tmpDll,$dll,$true)}catch{try{[IO.File]::Delete($tmpDll)}catch{}}
      if([IO.File]::Exists($dll)){[void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))}
    }catch{
      try{[IO.File]::Delete($tmpDll)}catch{}
      Add-Type -TypeDefinition $bridgeSource -ErrorAction SilentlyContinue
    }
  }
}
function global:Set-PathDockTitle([string]$State){
  try{
    $title=$Host.UI.RawUI.WindowTitle
    $marker=$global:PathDockSession.TitleMarker
    if($State -eq 'Idle'){
      if(-not $title.Contains($marker)){$Host.UI.RawUI.WindowTitle=$title+' '+$marker}
    }elseif($title.Contains($marker)){
      $Host.UI.RawUI.WindowTitle=$title.Replace(' '+$marker,'').Replace($marker,'')
    }
  }catch{}
}
function global:Write-PathDockSessionFile([string]$State){
  try{
    $global:PathDockSession.State=$State
    $global:PathDockSession.Cwd=$PWD.Path
    $global:PathDockSession.UpdatedUtc=[datetime]::UtcNow.ToString('o')
    $path=Join-Path $global:PathDockRoot ('sessions\'+$global:PathDockSession.Id+'.json')
    [IO.File]::WriteAllText($path+'.tmp',($global:PathDockSession|ConvertTo-Json -Compress))
    [IO.File]::Move($path+'.tmp',$path,$true)
  }catch{}
}
function global:Invoke-PathDockRequest([object]$request,[bool]$fastReply=$false){
  $result='Rejected';$code='InvalidRequest';$message='Invalid request';$warning=$null
  $focusMatches=(-not $request.RequireForeground) -or (('PathDockBridgeFocus' -as [type]) -and [PathDockBridgeFocus]::Matches($request.TargetWindow,$request.TargetTitle))
  $expires=if($request.ExpiresUtc -is [datetime]){[DateTimeOffset]::new($request.ExpiresUtc.ToUniversalTime())}else{[DateTimeOffset]::Parse([string]$request.ExpiresUtc,[Globalization.CultureInfo]::InvariantCulture)}
  if($request.Id -notmatch '^[a-f0-9]{32}$'){$code='InvalidRequest'}
  elseif($request.Session -cne $global:PathDockSession.Id){$code='WrongSession';$message='Session no longer matches'}
  elseif($request.Generation -ne $global:PathDockSession.Generation){$code='GenerationChanged';$message='Command input state has changed'}
  elseif([DateTimeOffset]::UtcNow -ge $expires -or ($expires-[DateTimeOffset]::UtcNow).TotalSeconds -gt 3){$code='Expired';$message='Request expired'}
  elseif(-not $focusMatches){$code='FocusChanged';$message='Foreground window or tab has changed'}
  elseif(-not [IO.Path]::IsPathFullyQualified($request.Path) -or $request.Path -match '[\r\n\x00]'){$code='InvalidPath';$message='Invalid directory path'}
  else{
    try{
      Set-Location -LiteralPath $request.Path -ErrorAction Stop
      # A repaint failure cannot undo a successful Set-Location.
      $result='Applied';$code='Applied';$message=''
    }catch{$code='NavigationFailed';$message=$_.Exception.Message}
    if($result -eq 'Applied'){
      $global:PathDockSession.Cwd=$PWD.Path
      if('PathDockBridgeHost' -as [type]){
        [PathDockBridgeHost]::UpdateState('Idle',$global:PathDockSession.Generation,$PWD.Path)
        # Acknowledge on the pipe right after Set-Location so PathDock unblocks
        # immediately while custom prompts (Oh My Posh/Starship/git) repaint.
        if($fastReply){
          [PathDockBridgeHost]::CompleteRequest([PathDockBridgeHost]::BuildReplyJson($result,$code,$message,$null,$PWD.Path))
        }
      }
      # A numeric second argument is a screen row, not a redraw flag. Passing
      # zero bypasses PSReadLine's old-prompt clearing and causes overlap.
      try{[Microsoft.PowerShell.PSConsoleReadLine]::InvokePrompt($null,$null)}
      catch{$warning='PromptRefreshFailed'}
    }
  }
  if($result -ne 'Applied' -or $warning){
    try{[IO.File]::AppendAllText((Join-Path $global:PathDockRoot 'bridge-events.jsonl'),((@{Utc=[datetime]::UtcNow.ToString('o');RequestId=$request.Id;Code=$code;Warning=$warning;Message=$message}|ConvertTo-Json -Compress)+[Environment]::NewLine))}catch{}
  }
  if($fastReply -and $result -ne 'Applied' -and ('PathDockBridgeHost' -as [type])){
    [PathDockBridgeHost]::CompleteRequest([PathDockBridgeHost]::BuildReplyJson($result,$code,$message,$warning,$PWD.Path))
  }
  return @{Result=$result;Code=$code;Message=$message;Warning=$warning;Path=$PWD.Path}
}
if('PathDockBridgeHost' -as [type]){
  [PathDockBridgeHost]::Start($global:PathDockSession.Id,$global:PathDockRoot,$PWD.Path)
  $null=Register-EngineEvent -SourceIdentifier PowerShell.Exiting -Action {
    if('PathDockBridgeHost' -as [type]){[PathDockBridgeHost]::Stop()}
  }
}
$global:PathDockPreviousLocationHook=$ExecutionContext.InvokeCommand.LocationChangedAction
$global:PathDockLocationHook=[EventHandler[System.Management.Automation.LocationChangedEventArgs]]{
  param($sender,$eventArgs)
  if($eventArgs.NewPath.Provider.Name -ne 'FileSystem'){return}
  $newPath=$eventArgs.NewPath.Path
  $global:PathDockSession.Cwd=$newPath
  if('PathDockBridgeHost' -as [type]){
    [PathDockBridgeHost]::RecordActivity($newPath)
  }else{
    try{
      $path=Join-Path $global:PathDockRoot ('activity\'+$global:PathDockSession.Id+'.json')
      $item=@{Path=$newPath;Utc=[datetime]::UtcNow.ToString('o');Source='PowerShell'}
      [IO.File]::WriteAllText($path+'.tmp',($item|ConvertTo-Json -Compress));[IO.File]::Move($path+'.tmp',$path,$true)
    }catch{}
  }
}
$ExecutionContext.InvokeCommand.LocationChangedAction=[Delegate]::Combine($global:PathDockPreviousLocationHook,$global:PathDockLocationHook)
$global:PathDockRequestFile=Join-Path $global:PathDockRoot ('requests\'+$global:PathDockSession.Id+'.json')
Import-Module PSReadLine -ErrorAction SilentlyContinue
$original=Get-Command PSConsoleHostReadLine -CommandType Function -ErrorAction SilentlyContinue
if($original){
  $global:PathDockOriginalReadLine=$original.ScriptBlock
  function global:PSConsoleHostReadLine {
    $global:PathDockSession.Generation++
    $global:PathDockSession.State='Idle'
    $global:PathDockSession.Cwd=$PWD.Path
    if('PathDockBridgeHost' -as [type]){[PathDockBridgeHost]::UpdateState('Idle',$global:PathDockSession.Generation,$PWD.Path)}
    Set-PathDockTitle 'Idle'
    try{ & $global:PathDockOriginalReadLine }
    finally{
      $global:PathDockSession.Generation++
      $global:PathDockSession.State='Busy'
      if('PathDockBridgeHost' -as [type]){[PathDockBridgeHost]::UpdateState('Busy',$global:PathDockSession.Generation,$PWD.Path)}
      Set-PathDockTitle 'Busy'
      try{if([IO.File]::Exists($global:PathDockRequestFile)){[IO.File]::Delete($global:PathDockRequestFile)}}catch{}
    }
  }
  $null=Register-EngineEvent -SourceIdentifier PowerShell.OnIdle -Action {
    $line=$null;$cursor=0
    [Microsoft.PowerShell.PSConsoleReadLine]::GetBufferState([ref]$line,[ref]$cursor)
    if($line.Length -ne 0){
      if($global:PathDockSession.State -ne 'Busy'){
        $global:PathDockSession.State='Busy'
        if('PathDockBridgeHost' -as [type]){[PathDockBridgeHost]::UpdateState('Busy',$global:PathDockSession.Generation,$PWD.Path)}
      }
      return
    }
    if($global:PathDockSession.State -ne 'Idle' -or $global:PathDockSession.Cwd -cne $PWD.Path){
      $global:PathDockSession.State='Idle'
      $global:PathDockSession.Cwd=$PWD.Path
      if('PathDockBridgeHost' -as [type]){[PathDockBridgeHost]::UpdateState('Idle',$global:PathDockSession.Generation,$PWD.Path)}
      Set-PathDockTitle 'Idle'
    }
    $pipeJson=$null
    if(('PathDockBridgeHost' -as [type]) -and [PathDockBridgeHost]::TryTakeRequest([ref]$pipeJson)){
      try{
        $request=$pipeJson|ConvertFrom-Json
        $null=Invoke-PathDockRequest $request $true
      }catch{
        [PathDockBridgeHost]::CompleteRequest([PathDockBridgeHost]::BuildReplyJson('Rejected','InvalidRequest','Malformed request',$null,$PWD.Path))
      }
      return
    }
    if(-not [IO.File]::Exists($global:PathDockRequestFile)){return}
    try{
      $request=[IO.File]::ReadAllText($global:PathDockRequestFile)|ConvertFrom-Json
      [IO.File]::Delete($global:PathDockRequestFile)
      $response=Invoke-PathDockRequest $request $false
      if($request.Id -match '^[a-f0-9]{32}$'){
        $reply=Join-Path $global:PathDockRoot ('replies\'+$request.Id+'.json')
        [IO.File]::WriteAllText($reply+'.tmp',($response|ConvertTo-Json -Compress));[IO.File]::Move($reply+'.tmp',$reply,$true)
      }
    }catch{}
  }
}
Write-PathDockSessionFile 'Busy'
