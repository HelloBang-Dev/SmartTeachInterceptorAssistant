using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SmartTeachPen.Plugins;

namespace CiTong.Services;

/// <summary>
/// 「CI 虚拟机」的外壳服务：命名管道服务端 stp.citong.notify。
/// CI 内核（v21 / v22 两个宿主）在里面把提醒、语音、外观请求发到这里，
/// 提醒交给 SmartTeachIsland 用 CI 1.x 同款横幅 + 特效渲染，语音交给 STP 的 TTS。
/// 对 CI 插件来说，STP 的提醒体系就是 CI 的提醒体系。
/// </summary>
public sealed class CiNotifyServer : IDisposable
{
    public const string PipeName = "stp.citong.notify";

    private readonly Func<string> _dataDir;
    private readonly Func<bool> _stpDark;
    private readonly Action<string> _fallbackToast;
    private readonly Action<string> _fallbackSpeak;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>最近一次转发的提醒，供设置页显示。</summary>
    public string LastNotify { get; private set; } = "";

    public event Action<string>? Notified;

    public CiNotifyServer(Func<string> dataDir, Func<bool> stpDark,
                          Action<string> fallbackToast, Action<string> fallbackSpeak)
    {
        _dataDir = dataDir;
        _stpDark = stpDark;
        _fallbackToast = fallbackToast;
        _fallbackSpeak = fallbackSpeak;
    }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(token);
                var pipe = server;
                server = null;
                _ = Task.Run(() => HandleAsync(pipe));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                server?.Dispose();
                try { await Task.Delay(300, token); } catch { break; }
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync();
                if (string.IsNullOrWhiteSpace(line)) return;

                var reply = Dispatch(line);
                if (reply is not null) await writer.WriteLineAsync(reply);
            }
            catch { }
        }
    }

    /// <summary>处理一条请求，返回要回给内核的那一行（不需要回执就返回 null）。</summary>
    private string? Dispatch(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var op = root.TryGetProperty("op", out var o) ? o.GetString() ?? "" : "";
            var source = root.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "";

            switch (op)
            {
                case "appearance":
                {
                    var cfg = CiAppearanceConfig.Load(_dataDir());
                    return JsonSerializer.Serialize(new
                    {
                        dark = cfg.ResolveDark(_stpDark()),
                        accent = cfg.Accent,
                        mode = cfg.Mode
                    });
                }

                case "notify":
                {
                    var title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
                    var kind = root.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "通知";
                    var seconds = root.TryGetProperty("seconds", out var sec) && sec.TryGetInt32(out var n) ? n : 6;

                    var notification = new StpNotification
                    {
                        Kind = string.IsNullOrWhiteSpace(kind) ? "通知" : kind,
                        Title = title,
                        Body = body,
                        Source = source,
                        Seconds = seconds
                    };

                    var sink = StpServiceBus.Get<IStpNotificationSink>(StpServiceBus.NotificationSink);
                    if (sink is not null)
                    {
                        sink.Show(notification);
                    }
                    else
                    {
                        _fallbackToast(string.IsNullOrWhiteSpace(body) ? title : $"{title} · {body}");
                    }

                    LastNotify = $"{DateTime.Now:HH:mm:ss}  {title} {body}".Trim();
                    Notified?.Invoke(LastNotify);
                    return "{\"ok\":true}";
                }

                case "speak":
                {
                    var text = root.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(text)) return "{\"ok\":true}";

                    var sink = StpServiceBus.Get<IStpNotificationSink>(StpServiceBus.NotificationSink);
                    if (sink is not null) sink.Speak(text);
                    else _fallbackSpeak(text);
                    return "{\"ok\":true}";
                }

                case "ping":
                    return "{\"ok\":true}";

                default:
                    return "{\"ok\":false,\"error\":\"unknown op\"}";
            }
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        _loop = null;
    }
}
