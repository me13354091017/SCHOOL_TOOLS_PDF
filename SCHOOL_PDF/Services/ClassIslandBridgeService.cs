using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace SchoolPdf.Services;

/// <summary>ClassIsland 联动课表快照（由 ClassIsland 联动插件通过 127.0.0.1:17890 推送）。</summary>
public sealed class ClassIslandSchedule
{
    [JsonPropertyName("state")] public string State { get; set; } = "None";
    [JsonPropertyName("stateLabel")] public string StateLabel { get; set; } = "";
    [JsonPropertyName("subject")] public string Subject { get; set; } = "";
    [JsonPropertyName("start")] public string Start { get; set; } = "";
    [JsonPropertyName("end")] public string End { get; set; } = "";
    [JsonPropertyName("remainingSeconds")] public int RemainingSeconds { get; set; }
    [JsonPropertyName("planName")] public string PlanName { get; set; } = "";
    [JsonPropertyName("nextSubject")] public string NextSubject { get; set; } = "";
    [JsonPropertyName("nextStart")] public string NextStart { get; set; } = "";
    [JsonPropertyName("layout")] public List<ClassIslandScheduleItem> Layout { get; set; } = new();
}

public sealed class ClassIslandScheduleItem
{
    [JsonPropertyName("start")] public string Start { get; set; } = "";
    [JsonPropertyName("end")] public string End { get; set; } = "";
    [JsonPropertyName("subject")] public string Subject { get; set; } = "";
    [JsonPropertyName("type")] public int Type { get; set; }
}

/// <summary>STP 侧 ClassIsland 本地联动桥：监听 127.0.0.1:17890（纯回环 TCP + 极简 HTTP），
/// 接收 ClassIsland 插件推送的时间/课表与自动下课事件，并接收自动化命令操控 STP。</summary>
public sealed class ClassIslandBridgeService : IDisposable
{
    public const int DefaultPort = 17890;

    public static ClassIslandBridgeService? Current { get; private set; }

    private readonly Dispatcher _dispatcher;
    private readonly object _stateLock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private DateTime _lastScheduleUtc = DateTime.MinValue;
    private DateTime _lastClassEndUtc = DateTime.MinValue;
    private DateTime _lastClassEndEventUtc = DateTime.MinValue;
    private DateTime _lastClassStartUtc = DateTime.MinValue;
    private ClassIslandSchedule _schedule = new();
    private volatile bool _hasSchedule;
    private bool _enabled = true;

    public ClassIslandSchedule Schedule => _schedule;
    public bool IsConnected => (DateTime.UtcNow - _lastScheduleUtc).TotalSeconds < 8;
    /// <summary>联动总开关当前是否启用（关闭后停止监听端口）。</summary>
    public bool Enabled => _enabled;
    /// <summary>是否正在监听本地联动端口。</summary>
    public bool IsRunning => _listener != null;
    /// <summary>是否接收 ClassIsland 课表/时间同步。</summary>
    public bool SyncScheduleEnabled { get; private set; } = true;
    /// <summary>是否允许 ClassIsland 自动化命令控制 STP。</summary>
    public bool AutomationEnabled { get; private set; } = true;

    /// <summary>课表/时间更新（UI 线程）。</summary>
    public event Action? ScheduleUpdated;
    /// <summary>检测到开始上课（UI 线程）。</summary>
    public event Action? ClassStarted;
    /// <summary>收到 ClassIsland 自动下课信号（UI 线程；同一节课去抖，最多每 15 秒一次）。</summary>
    public event Action? ClassEnded;
    /// <summary>收到外部自动化命令（UI 线程）：action + value。</summary>
    public event Action<string, string?>? CommandReceived;

    public ClassIslandBridgeService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        Current = this;
    }

    /// <summary>应用设置页中的联动设置：总开关控制监听启停，其余开关即时生效。</summary>
    public void ApplySettings(bool enabled, bool syncSchedule, bool automation)
    {
        SyncScheduleEnabled = syncSchedule;
        AutomationEnabled = automation;
        bool wasEnabled = _enabled;
        _enabled = enabled;
        if (!enabled)
        {
            StopListener();
        }
        else if (!wasEnabled || _listener == null)
        {
            Start();
        }
        _dispatcher.BeginInvoke(new Action(() => ScheduleUpdated?.Invoke()));
    }

    public bool Start(int port = DefaultPort)
    {
        if (!_enabled)
            return false;
        if (_listener != null)
            return true;
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Current = this;
            _ = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
            ConsoleLog.Write("ClassIsland", $"本地联动桥已启动: 127.0.0.1:{port}");
            return true;
        }
        catch (Exception ex)
        {
            App.Log("ClassIslandBridge.Start", ex);
            _listener = null;
            _cts = null;
            return false;
        }
    }

    /// <summary>停止本地监听并清掉旧的连接/课表状态；保留 Current 以便设置页显示状态。</summary>
    private void StopListener()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts = null;
        lock (_stateLock)
        {
            _schedule = new ClassIslandSchedule();
            _hasSchedule = false;
            _lastScheduleUtc = DateTime.MinValue;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { App.Log("ClassIslandBridge.Accept", ex); await Task.Delay(200, token).ConfigureAwait(false); }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                client.ReceiveTimeout = 2000;
                client.SendTimeout = 2000;

                var buf = new List<byte>(2048);
                var one = new byte[1];
                int headerEnd = -1;
                while (buf.Count < 65536)
                {
                    int n = await stream.ReadAsync(one.AsMemory(0, 1), token).ConfigureAwait(false);
                    if (n <= 0) break;
                    buf.Add(one[0]);
                    int c = buf.Count;
                    if (c >= 4 && buf[c - 4] == 13 && buf[c - 3] == 10 && buf[c - 2] == 13 && buf[c - 1] == 10)
                    {
                        headerEnd = c;
                        break;
                    }
                }
                if (headerEnd < 0)
                    return;
                string header = Encoding.ASCII.GetString(buf.ToArray(), 0, headerEnd);
                var lines = header.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                    return;
                var first = lines[0].Split(' ');
                string method = first.Length > 0 ? first[0].ToUpperInvariant() : "GET";
                string path = first.Length > 1 ? first[1] : "/";
                int contentLength = 0;
                foreach (var line in lines.Skip(1))
                {
                    int idx = line.IndexOf(':');
                    if (idx > 0 && line[..idx].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line[(idx + 1)..].Trim(), out contentLength);
                }
                contentLength = Math.Clamp(contentLength, 0, 1024 * 1024);
                byte[] bodyBytes = new byte[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    int n = await stream.ReadAsync(bodyBytes.AsMemory(read, contentLength - read), token).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }
                string body = Encoding.UTF8.GetString(bodyBytes, 0, read);

                string response = "{\"ok\":true}";
                if (path.StartsWith("/ping", StringComparison.OrdinalIgnoreCase))
                {
                    response = "{\"ok\":true,\"app\":\"SCHOOL_TOOLS_PDF\"}";
                }
                else if (path.StartsWith("/schedule", StringComparison.OrdinalIgnoreCase) && body.Length > 0)
                {
                    if (!SyncScheduleEnabled)
                    {
                        // 仍记录连接心跳，但不应用课表、不触发自动上下课检测。
                        lock (_stateLock) { _lastScheduleUtc = DateTime.UtcNow; }
                        response = "{\"ok\":true,\"sync\":false}";
                    }
                    else
                    {
                        ApplyScheduleJson(body);
                    }
                }
                else if (path.StartsWith("/event/class-end", StringComparison.OrdinalIgnoreCase)
                         || path.StartsWith("/class-end", StringComparison.OrdinalIgnoreCase))
                {
                    TriggerClassEnded("explicit-event");
                }
                else if (path.StartsWith("/command", StringComparison.OrdinalIgnoreCase))
                {
                    if (!AutomationEnabled)
                    {
                        response = "{\"ok\":false,\"error\":\"automation-disabled\"}";
                    }
                    else
                    {
                    string action = "";
                    string? value = null;
                    if (body.Length > 0 && body.TrimStart().StartsWith("{"))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(body);
                            if (doc.RootElement.TryGetProperty("action", out var a)) action = a.GetString() ?? "";
                            if (doc.RootElement.TryGetProperty("value", out var v)) value = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
                        }
                        catch (Exception ex) { App.Log("ClassIslandBridge.CommandJson", ex); }
                    }
                    if (string.IsNullOrEmpty(action))
                    {
                        int q = path.IndexOf('?');
                        if (q >= 0)
                        {
                            foreach (var kv in path[(q + 1)..].Split('&'))
                            {
                                var parts = kv.Split('=', 2);
                                string k = Uri.UnescapeDataString(parts[0]);
                                string val = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
                                if (k == "action") action = val;
                                else if (k == "value") value = val;
                            }
                        }
                        else
                        {
                            action = Uri.UnescapeDataString(path["/command".Length..].Trim('/'));
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(action))
                    {
                        string act = action.Trim();
                        string? val = value;
                        _dispatcher.BeginInvoke(new Action(() => CommandReceived?.Invoke(act, val)));
                    }
                    }
                }
                else if (path.StartsWith("/status", StringComparison.OrdinalIgnoreCase))
                {
                    response = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        enabled = Enabled,
                        running = IsRunning,
                        syncSchedule = SyncScheduleEnabled,
                        automation = AutomationEnabled,
                        connected = IsConnected,
                        schedule = _schedule,
                        statusText = BuildStatusText()
                    });
                }

                byte[] resp = Encoding.UTF8.GetBytes(response);
                string respHeader = $"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {resp.Length}\r\nConnection: close\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(respHeader);
                await stream.WriteAsync(hb.AsMemory(), token).ConfigureAwait(false);
                await stream.WriteAsync(resp.AsMemory(), token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // 插件未运行/短连接关闭属正常，不刷日志
            if (ex is not IOException && ex is not SocketException && ex is not OperationCanceledException)
                App.Log("ClassIslandBridge.Client", ex);
        }
    }

    private static bool IsOnClassState(string? state) =>
        string.Equals(state, "OnClass", StringComparison.OrdinalIgnoreCase);

    private void ApplyScheduleJson(string body)
    {
        try
        {
            var incoming = JsonSerializer.Deserialize<ClassIslandSchedule>(body);
            if (incoming == null)
                return;
            string prevState;
            bool hadSchedule;
            lock (_stateLock)
            {
                prevState = _schedule.State;
                hadSchedule = _hasSchedule;
                _schedule = incoming;
                _hasSchedule = true;
                _lastScheduleUtc = DateTime.UtcNow;
            }
            _dispatcher.BeginInvoke(new Action(() => ScheduleUpdated?.Invoke()));

            // 自动检测上课→离开上课状态、课间/准备→上课；收到插件显式 /event/class-end 时由 TriggerClassEnded 去抖。
            // 不限定只认 Breaking/AfterSchool：ClassIsland 换课/放学/进入预备等都可能离开 OnClass，
            // 只要从 OnClass 退出且新状态非空就视为下课（比只认两种状态更不容易漏触发自动保存）。
            bool wasOnClass = hadSchedule && IsOnClassState(prevState);
            bool nowOnClass = IsOnClassState(incoming.State);
            bool hasValidState = !string.IsNullOrWhiteSpace(incoming.State);
            bool leftOnClass = wasOnClass && !nowOnClass && hasValidState;
            if (leftOnClass)
            {
                ConsoleLog.Write("ClassIsland", $"课表状态检测到下课: {prevState} -> {incoming.State}");
                TriggerClassEnded("schedule-state");
            }
            else if (hadSchedule && !wasOnClass && nowOnClass)
                TriggerClassStarted();
        }
        catch (Exception ex)
        {
            App.Log("ClassIslandBridge.Schedule", ex);
        }
    }

    private void TriggerClassStarted()
    {
        var now = DateTime.UtcNow;
        lock (_stateLock)
        {
            if ((now - _lastClassStartUtc).TotalSeconds < 3)
                return;
            _lastClassStartUtc = now;
        }
        _dispatcher.BeginInvoke(new Action(() => ClassStarted?.Invoke()));
    }

    private void TriggerClassEnded(string source)
    {
        var now = DateTime.UtcNow;
        lock (_stateLock)
        {
            if ((now - _lastClassEndUtc).TotalSeconds < 2 || (now - _lastClassEndEventUtc).TotalSeconds < 2)
            {
                ConsoleLog.Write("ClassIsland", $"下课信号已去抖忽略: 来源={source}, 距上次={(now - _lastClassEndUtc).TotalSeconds:F1}s");
                return;
            }
            _lastClassEndUtc = now;
            _lastClassEndEventUtc = now;
        }
        ConsoleLog.Write("ClassIsland", $"触发下课事件: 来源={source}");
        _dispatcher.BeginInvoke(new Action(() => ClassEnded?.Invoke()));
    }

    public string BuildStatusText()
    {
        if (!_enabled)
            return "联动已关闭\n（总开关已关闭，不接收 ClassIsland 消息）";
        if (!IsConnected)
            return "未连接 ClassIsland\n（请在 ClassIsland 安装并启用「SCHOOL_TOOLS PDF 联动」插件）";
        if (!SyncScheduleEnabled)
            return "已连接 ClassIsland\n（课表与时间同步已关闭）";
        var s = _schedule;
        string state = string.IsNullOrEmpty(s.StateLabel) ? s.State : s.StateLabel;
        string current = s.State == "OnClass"
            ? $"{state} · {s.Subject}（{s.Start}-{s.End}）"
            : $"{state}";
        if (s.State == "OnClass" && s.RemainingSeconds > 0)
            current += $" · 距下课 {s.RemainingSeconds / 60} 分 {s.RemainingSeconds % 60} 秒";
        var sb = new StringBuilder();
        sb.Append(current);
        if (!string.IsNullOrWhiteSpace(s.NextSubject))
            sb.Append($"\n下节：{s.NextSubject} {s.NextStart}");
        var classes = s.Layout.Where(x => x.Type == 0 && !string.IsNullOrWhiteSpace(x.Subject)).ToList();
        if (classes.Count > 0)
            sb.Append("\n今日课表：" + string.Join(" | ", classes.Select(x => $"{x.Start} {x.Subject}")));
        return sb.ToString();
    }

    public void Dispose()
    {
        StopListener();
        _enabled = false;
        if (ReferenceEquals(Current, this))
            Current = null;
    }
}
