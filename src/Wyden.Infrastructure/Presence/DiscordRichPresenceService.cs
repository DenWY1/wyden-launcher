using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Presence;

public sealed class DiscordRichPresenceService : IPresenceService, IDisposable
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;
    private const int OpPing = 3;
    private const int OpPong = 4;

    public const string DefaultApplicationId = "1584653635869085889";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ClearActivityJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ISettingsStore _settingsStore;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool Ok, string? Err)>> _pendingResponses = new(StringComparer.Ordinal);

    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _pipeReadCts;
    private string? _connectedAppId;
    private string? _connectedUsername;
    private PresenceState _lastState = new(PresenceActivityKind.Offline);
    private DateTimeOffset _sessionStartUtc = DateTimeOffset.UtcNow;
    private PresenceConnectionStatus _lastStatus = new(PresenceDiagnosticState.Disabled);
    private (bool Enabled, bool ShowServer, string AppId, string Lang)? _lastAppliedSettings;
    private volatile bool _disposed;

    public DiscordRichPresenceService(ISettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _ = RunReconnectLoopAsync(_lifecycleCts.Token);
    }

    public PresenceConnectionStatus GetDiagnosticStatus()
    {
        var settings = _settingsStore.Current;
        if (!settings.DiscordRpcEnabled)
            return new PresenceConnectionStatus(PresenceDiagnosticState.Disabled);

        var appId = ResolveApplicationId(settings);
        if (string.IsNullOrWhiteSpace(appId))
            return new PresenceConnectionStatus(PresenceDiagnosticState.MissingApplicationId);

        if (_pipe is { IsConnected: true } && string.Equals(_connectedAppId, appId, StringComparison.Ordinal))
            return new PresenceConnectionStatus(PresenceDiagnosticState.Connected, _connectedUsername);

        return _lastStatus.State is PresenceDiagnosticState.Error or PresenceDiagnosticState.DiscordNotRunning
            ? _lastStatus
            : new PresenceConnectionStatus(PresenceDiagnosticState.DiscordNotRunning);
    }

    public async Task<PresenceConnectionStatus> ReconnectAndVerifyAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return new PresenceConnectionStatus(PresenceDiagnosticState.Disabled);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifecycleCts.Token);
        await _gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return new PresenceConnectionStatus(PresenceDiagnosticState.Disabled);

            if (_lastState.Kind == PresenceActivityKind.Offline)
                _lastState = new PresenceState(PresenceActivityKind.InLauncher);

            ClosePipeUnsafe();
            await ApplyCurrentStateCoreAsync(linkedCts.Token).ConfigureAwait(false);
            return GetDiagnosticStatus();
        }
        catch (Exception ex)
        {
            ClosePipeUnsafe();
            _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Error, ex.Message);
            return _lastStatus;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunReconnectLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_disposed) break;
                var settings = _settingsStore.Current;
                if (!settings.DiscordRpcEnabled || string.IsNullOrWhiteSpace(ResolveApplicationId(settings)))
                    continue;
                if (_lastState.Kind == PresenceActivityKind.Offline || _pipe is { IsConnected: true })
                    continue;

                if (await _gate.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (!_disposed && _pipe is not { IsConnected: true } && _lastState.Kind != PresenceActivityKind.Offline)
                            await ApplyCurrentStateCoreAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ClosePipeUnsafe();
                        _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Error, ex.Message);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public async Task UpdatePresenceAsync(PresenceState state, CancellationToken ct = default)
    {
        if (_disposed)
            return;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifecycleCts.Token);
        await _gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;

            if (state.Kind != _lastState.Kind ||
                !string.Equals(state.InstanceName, _lastState.InstanceName, StringComparison.Ordinal))
            {
                _sessionStartUtc = DateTimeOffset.UtcNow;
            }

            _lastState = state;
            await ApplyCurrentStateCoreAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ClosePipeUnsafe();
            _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Error, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static byte[] BuildIpcFrame(int opcode, string jsonPayload)
    {
        var payloadBytes = Encoding.UTF8.GetBytes(jsonPayload);
        var frame = new byte[8 + payloadBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), payloadBytes.Length);
        Buffer.BlockCopy(payloadBytes, 0, frame, 8, payloadBytes.Length);
        return frame;
    }

    public static string BuildSetActivityJson(
        PresenceState state,
        int processId,
        DateTimeOffset startTimestampUtc,
        bool showServerAddress,
        bool isEnglish,
        string nonce)
    {
        if (state.Kind == PresenceActivityKind.Offline)
        {
            return JsonSerializer.Serialize(new
            {
                cmd = "SET_ACTIVITY",
                args = new
                {
                    pid = processId,
                    activity = (object?)null
                },
                nonce
            }, ClearActivityJsonOptions);
        }

        string details;
        string? stateLine;

        switch (state.Kind)
        {
            case PresenceActivityKind.PlayingServer:
            {
                var inst = string.IsNullOrWhiteSpace(state.InstanceName) ? "Minecraft" : state.InstanceName;
                var mc = string.IsNullOrWhiteSpace(state.MinecraftVersion) ? string.Empty : $" ({state.MinecraftVersion})";
                details = $"{inst}{mc}";
                stateLine = showServerAddress && !string.IsNullOrWhiteSpace(state.ServerHost)
                    ? (isEnglish ? $"Server: {state.ServerHost}" : $"Сервер: {state.ServerHost}")
                    : (isEnglish ? "In multiplayer" : "В мультиплеере");
                break;
            }
            case PresenceActivityKind.PlayingInstance:
            {
                var inst = string.IsNullOrWhiteSpace(state.InstanceName) ? "Minecraft" : state.InstanceName;
                var mc = string.IsNullOrWhiteSpace(state.MinecraftVersion) ? string.Empty : $" ({state.MinecraftVersion})";
                details = $"{inst}{mc}";
                stateLine = isEnglish ? "Playing Minecraft" : "Играет в Minecraft";
                break;
            }
            default:
            {
                details = isEnglish ? "In Wyden Launcher" : "В лаунчере Wyden";
                stateLine = isEnglish ? "Browsing instances" : "Выбирает сборку";
                break;
            }
        }

        var payload = new
        {
            cmd = "SET_ACTIVITY",
            args = new
            {
                pid = processId,
                activity = new
                {
                    type = 0,
                    details,
                    state = stateLine,
                    timestamps = new
                    {
                        start = startTimestampUtc.ToUnixTimeSeconds()
                    },
                    assets = new
                    {
                        large_image = "wyden_logo",
                        large_text = "Wyden Launcher"
                    },
                    instance = false
                }
            },
            nonce
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private void OnSettingsChanged(object? sender, LauncherSettings updated)
    {
        if (_disposed)
            return;

        var snapshot = CaptureDiscordSettings(updated);
        if (_lastAppliedSettings.HasValue && _lastAppliedSettings.Value.Equals(snapshot))
            return;

        _ = Task.Run(async () =>
        {
            var token = _lifecycleCts.Token;
            if (token.IsCancellationRequested || _disposed)
                return;

            try
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (_disposed)
                    return;

                await ApplyCurrentStateCoreAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown
            }
            catch (Exception ex)
            {
                ClosePipeUnsafe();
                _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Error, ex.Message);
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    private async Task ApplyCurrentStateCoreAsync(CancellationToken ct)
    {
        var settings = _settingsStore.Current;
        var appId = ResolveApplicationId(settings);
        _lastAppliedSettings = CaptureDiscordSettings(settings);

        if (!settings.DiscordRpcEnabled)
        {
            _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Disabled);
            if (_pipe is { IsConnected: true })
                await TryClearAndDisconnectUnsafeAsync(ct).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrWhiteSpace(appId))
        {
            _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.MissingApplicationId);
            if (_pipe is { IsConnected: true })
                await TryClearAndDisconnectUnsafeAsync(ct).ConfigureAwait(false);
            return;
        }

        if (_lastState.Kind == PresenceActivityKind.Offline)
        {
            if (_pipe is { IsConnected: true })
                await TryClearAndDisconnectUnsafeAsync(ct).ConfigureAwait(false);
            return;
        }

        if (_pipe is null || !_pipe.IsConnected || !string.Equals(_connectedAppId, appId, StringComparison.Ordinal))
        {
            ClosePipeUnsafe();
            var (connected, failStatus) = await TryConnectAndHandshakeUnsafeAsync(appId, ct).ConfigureAwait(false);
            if (!connected)
            {
                _lastStatus = failStatus;
                return;
            }
        }

        var isEnglish = string.Equals(settings.Language, "en", StringComparison.OrdinalIgnoreCase);
        var nonce = Guid.NewGuid().ToString("N");
        var json = BuildSetActivityJson(
            _lastState,
            Environment.ProcessId,
            _sessionStartUtc,
            settings.DiscordRpcShowServerAddress,
            isEnglish,
            nonce);

        var tcs = new TaskCompletionSource<(bool Ok, string? Err)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingResponses[nonce] = tcs;
        try
        {
            await WriteFrameAsync(_pipe!, OpFrame, json, ct).ConfigureAwait(false);
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(2500);
            var (ok, errMsg) = await tcs.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            if (!ok)
            {
                ClosePipeUnsafe();
                _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Error, errMsg ?? "Discord отклонил обновление статуса.");
                return;
            }
        }
        finally
        {
            _pendingResponses.TryRemove(nonce, out _);
        }

        _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Connected, _connectedUsername);
    }

    private async Task<(bool Connected, PresenceConnectionStatus Status)> TryConnectAndHandshakeUnsafeAsync(string appId, CancellationToken ct)
    {
        string? lastError = null;
        var candidatePipeNames = DiscoverDiscordPipeNames();
        foreach (var pipeName in candidatePipeNames)
        {
            ct.ThrowIfCancellationRequested();
            NamedPipeClientStream? candidate = null;
            try
            {
                candidate = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(180);
                await candidate.ConnectAsync(connectCts.Token).ConfigureAwait(false);

                var handshake = JsonSerializer.Serialize(new { v = 1, client_id = appId });
                await WriteFrameAsync(candidate, OpHandshake, handshake, ct).ConfigureAwait(false);
                var (ok, errMsg, username) = await TryReadHandshakeFrameAsync(candidate, ct).ConfigureAwait(false);
                if (ok)
                {
                    _pipe = candidate;
                    _connectedAppId = appId;
                    _connectedUsername = username;
                    StartPipeReaderUnsafe(candidate);
                    return (true, new PresenceConnectionStatus(PresenceDiagnosticState.Connected, username));
                }

                if (!string.IsNullOrWhiteSpace(errMsg))
                    lastError = errMsg;

                candidate.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                candidate?.Dispose();
                throw;
            }
            catch
            {
                candidate?.Dispose();
            }
        }

        return lastError is not null
            ? (false, new PresenceConnectionStatus(PresenceDiagnosticState.Error, lastError))
            : (false, new PresenceConnectionStatus(PresenceDiagnosticState.DiscordNotRunning));
    }

    private static List<string> DiscoverDiscordPipeNames()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var existing = new List<string>();
                foreach (var fullPath in Directory.EnumerateFiles(@"\\.\pipe\", "discord-ipc-*"))
                {
                    var name = Path.GetFileName(fullPath);
                    if (!string.IsNullOrWhiteSpace(name))
                        existing.Add(name);
                }

                existing.Sort(StringComparer.OrdinalIgnoreCase);
                return existing;
            }
            catch
            {
                // Fall back to direct probing if pipe directory enumeration is restricted.
            }
        }

        var fallback = new List<string>(10);
        for (var i = 0; i < 10; i++)
            fallback.Add($"discord-ipc-{i}");
        return fallback;
    }

    private void StartPipeReaderUnsafe(NamedPipeClientStream pipe)
    {
        var readCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token);
        _pipeReadCts = readCts;
        _ = Task.Run(() => RunPipeReaderAsync(pipe, readCts.Token));
    }

    private async Task RunPipeReaderAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        var header = new byte[8];
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                await ReadExactAsync(pipe, header, ct).ConfigureAwait(false);
                var opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                var len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                if (len < 0 || len > 1024 * 256)
                    break;

                var bodyText = string.Empty;
                if (len > 0)
                {
                    var body = new byte[len];
                    await ReadExactAsync(pipe, body, ct).ConfigureAwait(false);
                    bodyText = Encoding.UTF8.GetString(body);
                }

                if (opcode == OpPing)
                {
                    try { await WriteFrameAsync(pipe, OpPong, bodyText, ct).ConfigureAwait(false); }
                    catch { break; }
                    continue;
                }

                if (opcode == OpClose)
                {
                    var (_, closeMsg) = ParseDiscordIpcResponse(opcode, bodyText);
                    FailAllPending(closeMsg ?? "Discord закрыл IPC-соединение.");
                    _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.Error, closeMsg);
                    break;
                }

                var (ok, errMsg) = ParseDiscordIpcResponse(opcode, bodyText);
                var nonce = ExtractNonce(bodyText);
                if (!string.IsNullOrWhiteSpace(nonce) && _pendingResponses.TryRemove(nonce, out var tcs))
                    tcs.TrySetResult((ok, errMsg));
            }
        }
        catch (OperationCanceledException)
        {
            // Intentional disconnect or shutdown
            return;
        }
        catch
        {
            // Discord closed or restarted; mark disconnected for reconnect loop.
        }

        FailAllPending("Соединение с Discord было прервано.");
        if (!_disposed && ReferenceEquals(_pipe, pipe))
        {
            var acquired = false;
            try
            {
                acquired = await _gate.WaitAsync(200, _lifecycleCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (acquired)
            {
                try
                {
                    if (ReferenceEquals(_pipe, pipe))
                    {
                        ClosePipeUnsafe();
                        if (_lastStatus.State == PresenceDiagnosticState.Connected)
                            _lastStatus = new PresenceConnectionStatus(PresenceDiagnosticState.DiscordNotRunning);
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
    }

    private void FailAllPending(string message)
    {
        foreach (var kv in _pendingResponses)
        {
            if (_pendingResponses.TryRemove(kv.Key, out var tcs))
                tcs.TrySetResult((false, message));
        }
    }

    private async Task TryClearAndDisconnectUnsafeAsync(CancellationToken ct)
    {
        try
        {
            if (_pipe is { IsConnected: true })
            {
                var clearJson = BuildSetActivityJson(
                    new PresenceState(PresenceActivityKind.Offline),
                    Environment.ProcessId,
                    DateTimeOffset.UtcNow,
                    showServerAddress: false,
                    isEnglish: false,
                    Guid.NewGuid().ToString("N"));
                await WriteFrameAsync(_pipe, OpFrame, clearJson, ct).ConfigureAwait(false);
                await WriteFrameAsync(_pipe, OpClose, "{}", ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore write errors during disconnect
        }
        finally
        {
            ClosePipeUnsafe();
        }
    }

    private async Task WriteFrameAsync(NamedPipeClientStream pipe, int opcode, string json, CancellationToken ct)
    {
        var frame = BuildIpcFrame(opcode, json);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            writeCts.CancelAfter(1500);
            await pipe.WriteAsync(frame, writeCts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<(bool Ok, string? ErrorMessage, string? Username)> TryReadHandshakeFrameAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(2000);

            var header = new byte[8];
            await ReadExactAsync(pipe, header, readCts.Token).ConfigureAwait(false);
            var opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            var len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
            if (len < 0 || len > 1024 * 256)
                return (false, "Некорректная длина ответа Discord IPC.", null);

            var bodyText = string.Empty;
            if (len > 0)
            {
                var body = new byte[len];
                await ReadExactAsync(pipe, body, readCts.Token).ConfigureAwait(false);
                bodyText = Encoding.UTF8.GetString(body);
            }

            var (ok, err) = ParseDiscordIpcResponse(opcode, bodyText);
            return (ok, err, ok ? ExtractConnectedUsername(bodyText) : null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public static (bool Ok, string? ErrorMessage) ParseDiscordIpcResponse(int opcode, string bodyJson)
    {
        if (opcode == OpClose)
        {
            var msg = ExtractDiscordErrorMessage(bodyJson) ?? "Discord закрыл соединение (проверьте Application ID).";
            return (false, msg);
        }

        if (!string.IsNullOrWhiteSpace(bodyJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyJson);
                if (doc.RootElement.TryGetProperty("evt", out var evtEl) &&
                    string.Equals(evtEl.GetString(), "ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    var msg = ExtractDiscordErrorMessage(bodyJson) ?? "Discord вернул ошибку SET_ACTIVITY.";
                    return (false, msg);
                }
            }
            catch { /* non-JSON body */ }
        }

        return (true, null);
    }

    private static string? ExtractNonce(string bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(bodyJson);
            if (doc.RootElement.TryGetProperty("nonce", out var n) && n.ValueKind == JsonValueKind.String)
                return n.GetString();
        }
        catch { /* ignore */ }
        return null;
    }

    private static string? ExtractConnectedUsername(string bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(bodyJson);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
                user.TryGetProperty("username", out var name) && name.ValueKind == JsonValueKind.String)
            {
                var u = name.GetString();
                return string.IsNullOrWhiteSpace(u) ? null : $"@{u}";
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private static string? ExtractDiscordErrorMessage(string bodyJson)
    {
        if (string.IsNullOrWhiteSpace(bodyJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(bodyJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString();
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("message", out var dm) && dm.ValueKind == JsonValueKind.String)
                return dm.GetString();
        }
        catch { /* ignore */ }
        return null;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read <= 0)
                throw new EndOfStreamException();
            offset += read;
        }
    }

    private static (bool Enabled, bool ShowServer, string AppId, string Lang) CaptureDiscordSettings(LauncherSettings s) =>
        (s.DiscordRpcEnabled, s.DiscordRpcShowServerAddress, ResolveApplicationId(s), s.Language ?? "ru");

    public static string ResolveApplicationId(LauncherSettings settings) => DefaultApplicationId;

    private void ClosePipeUnsafe()
    {
        _connectedAppId = null;
        _connectedUsername = null;
        if (_pipeReadCts is not null)
        {
            try { _pipeReadCts.Cancel(); } catch { /* ignore */ }
            _pipeReadCts.Dispose();
            _pipeReadCts = null;
        }

        if (_pipe is not null)
        {
            try { _pipe.Dispose(); } catch { /* ignore */ }
            _pipe = null;
        }

        FailAllPending("Соединение закрыто.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        try { _lifecycleCts.Cancel(); } catch { /* ignore */ }
        ClosePipeUnsafe();
        try { _lifecycleCts.Dispose(); } catch { /* ignore */ }
    }
}
