using Client.Core.Grpc;
using Client.Core.Quic;
using Client.Core.WebRtc;
using Client.Core.WebSocket;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Quic;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Client.Core.Services;

public class TunnelEngine
{
    public event Action<string>? OnLog;
    public event Action? OnDisconnected;
    public event Action? OnTokenExpired;
    public event Action<string>? OnConnected;
    public event Action<int>? OnConnectionCountChanged;
    private CancellationTokenSource? _lifetime;
    private bool _intentionalStop;

    public Task StartTunnelAsync(string serverUrl, string subdomain, string localHost, int localPort, int publicPort, string serverToken, string transport = "Auto")
        => StartTunnelAsync(serverUrl, subdomain, localHost, localPort, publicPort, _ => Task.FromResult(serverToken), transport);

    public async Task StartTunnelAsync(string serverUrl, string subdomain, string localHost, int localPort, int publicPort, Func<bool, Task<string>> tokenProvider, string transport = "Auto")
    {
        _lifetime = new CancellationTokenSource();
        _intentionalStop = false;
        _tokenProvider = tokenProvider;
        _forceTokenRefresh = false;
        
        int retryDelay = 1000;
        
        while (!_lifetime.IsCancellationRequested && !_intentionalStop)
        {
            var connectedAt = DateTime.UtcNow;
            try
            {
                await ConnectLoopAsync(serverUrl, subdomain, localHost, localPort, publicPort, transport);
            }
            catch (Exception ex)
            {
                if (!_intentionalStop)
                {
                    Log($"Engine error: {ex.Message}");
                }
            }

            if (!_intentionalStop)
            {
                if (DateTime.UtcNow - connectedAt > TimeSpan.FromMinutes(1)) retryDelay = 1000;

                OnDisconnected?.Invoke();
                Log($"Reconnecting in {retryDelay / 1000} seconds...");
                try
                {
                    await Task.Delay(retryDelay, _lifetime.Token);
                }
                catch (OperationCanceledException) { break; }
                
                retryDelay = Math.Min(retryDelay * 2, 30000); // Max 30 seconds backoff
            }
        }
    }

    private Func<bool, Task<string>>? _tokenProvider;
    private bool _forceTokenRefresh;
    private int _consecutiveAuthFailures;
    private int _consecutiveEmptyTokenFailures;

    private async Task<(IControlChannelClient Client, ControlMessageDto FirstMsg)> TryConnectProtocolAsync(IControlChannelClient client, Uri uri, string serverToken)
    {
        try
        {
            await client.ConnectAsync(uri, _lifetime!.Token);
            await client.SendAuthAsync("desktop-avalonia", serverToken);
            var msg = await client.ReceiveAsync(_lifetime!.Token);
            if (msg == null) throw new Exception("Connection closed immediately after auth");
            return (client, msg);
        }
        catch
        {
            try { await client.DisposeAsync(); } catch { }
            throw;
        }
    }

    private async Task ConnectLoopAsync(string serverUrl, string subdomain, string localHost, int localPort, int publicPort, string transport)
    {
        var serverToken = await _tokenProvider!(_forceTokenRefresh);
        _forceTokenRefresh = false;
        if (string.IsNullOrEmpty(serverToken))
        {
            if (++_consecutiveEmptyTokenFailures < 3)
            {
                Log($"Session token unavailable (attempt {_consecutiveEmptyTokenFailures}/3); retrying...");
                _forceTokenRefresh = true;
                return;
            }

            Log("No valid session token available.");
            OnTokenExpired?.Invoke();
            _intentionalStop = true;
            _lifetime!.Cancel();
            return;
        }
        _consecutiveEmptyTokenFailures = 0;

        var streams = new ConcurrentDictionary<string, LocalStreamSession>();
        IControlChannelClient? client = null;
        ControlMessageDto? firstMsg = null;
        
        var baseUri = new Uri(serverUrl);
        var httpsUri = new Uri($"https://{baseUri.Host}:{baseUri.Port}");
        var quicUri = new Uri($"https://{baseUri.Host}:5003");

        var transportsToTry = transport == "Auto" 
            ? new[] { "QUIC", "WebRTC", "gRPC", "WebSocket" }
            : new[] { transport };

        foreach (var t in transportsToTry)
        {
            try
            {
                Log($"Attempting {t} connection...");
                if (t == "QUIC")
                {
                    var quicClient = new QuicControlChannelClient();
                    var res = await TryConnectProtocolAsync(quicClient, quicUri, serverToken);
                    client = res.Client;
                    firstMsg = res.FirstMsg;
                }
                else if (t == "WebRTC")
                {
                    var webrtcClient = new WebRtcControlChannelClient(serverToken);
                    var res = await TryConnectProtocolAsync(webrtcClient, baseUri, serverToken);
                    client = res.Client;
                    firstMsg = res.FirstMsg;
                }
                else if (t == "gRPC")
                {
                    var grpcClient = new ControlChannelGrpcClient();
                    var res = await TryConnectProtocolAsync(grpcClient, httpsUri, serverToken);
                    client = res.Client;
                    firstMsg = res.FirstMsg;
                }
                else if (t == "WebSocket")
                {
                    var wsClient = new WebSocketControlChannelClient();
                    var res = await TryConnectProtocolAsync(wsClient, baseUri, serverToken);
                    client = res.Client;
                    firstMsg = res.FirstMsg;
                }
                
                Log($"Connected via {t}");
                break;
            }
            catch (Exception ex)
            {
                Log($"{t} failed ({ex.Message})");
            }
        }

        if (client == null)
        {
            Log("All transport methods failed.");
            return;
        }

        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime!.Token);
        var nativeSessions = new ConcurrentDictionary<string, TcpClient>();

        if (client is INativeStreamTransport nativeTransport && nativeTransport.UsesNativeDataStreams)
        {
            _ = nativeTransport.RunNativeStreamAcceptLoopAsync(
                (streamId, quicDataStream, ct) => HandleNativeDataStreamAsync(
                    streamId, quicDataStream, localHost, localPort, nativeSessions, ct),
                connectionCts.Token);
        }

        _ = Task.Run(async () =>
        {
            while (!connectionCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), connectionCts.Token);
                    if (client != null) await client.SendPingAsync();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log($"Keep-alive ping failed ({ex.Message}), resetting connection...");
                    try { connectionCts.Cancel(); } catch { }
                    break;
                }
            }
        }, connectionCts.Token);

        var isRegistered = false;
        var message = firstMsg;

        while (_lifetime != null && !_lifetime.IsCancellationRequested)
        {
            if (message is null) break;

            var type = message.Type;

            switch (type)
            {
                case "auth_ok":
                    Log($"Auth OK: {message.ClientId}");
                    _consecutiveAuthFailures = 0;
                    if (!isRegistered)
                    {
                        await client.SendRegisterTunnelAsync(subdomain, localHost, localPort, publicPort);
                        Log($"Registered tunnel request for {subdomain}.tunnel.darkblue.tech:{publicPort} -> {localHost}:{localPort}");
                        isRegistered = true;
                    }
                    break;
                case "auth_error":
                    Log($"Auth failed: {message.Error}");
                    if ((message.Error == "token_expired" || message.Error == "token_invalid") && ++_consecutiveAuthFailures <= 3)
                    {
                        _forceTokenRefresh = true;
                        return;
                    }
                    if (message.Error == "token_expired" || message.Error == "token_invalid")
                    {
                        OnTokenExpired?.Invoke();
                    }
                    _intentionalStop = true;
                    _lifetime.Cancel();
                    return;
                case "pong":
                    break;
                case "rate_limited":
                    Log($"Rate limited by server: {message.Error}");
                    break;
                case "register_ack":
                    var publicUrl = message.PublicUrl ?? "";
                    Log($"Tunnel ready: {publicUrl}");
                    OnConnected?.Invoke(publicUrl);
                    break;
                case "register_error":
                    Log($"Tunnel registration failed: {message.Error}");
                    _intentionalStop = true;
                    _lifetime.Cancel();
                    return;
                case "open_stream":
                    {
                        var streamId = message.StreamId ?? "";
                        var session = new LocalStreamSession(streamId, localHost, localPort, client, streams, Log, (count) => OnConnectionCountChanged?.Invoke(count));
                        if (streams.TryAdd(streamId, session))
                        {
                            OnConnectionCountChanged?.Invoke(streams.Count);
                            _ = session.StartAsync();
                            Log($"Accepted public connection -> stream {streamId}");
                        }
                        break;
                    }
                case "stream_data":
                    {
                        var streamId = message.StreamId;
                        var payload = message.Payload;
                        if (streamId is null || payload is null) break;

                        if (streams.TryGetValue(streamId, out var session))
                        {
                            session.WriteToLocal(payload);
                        }
                        break;
                    }
                case "stream_close":
                    {
                        var streamId = message.StreamId;
                        if (streamId is null) break;

                        if (streams.TryRemove(streamId, out var session))
                        {
                            await session.CloseAsync();
                            OnConnectionCountChanged?.Invoke(streams.Count);
                            Log($"Stream closed by server: {streamId}");
                        }
                        break;
                    }
                case "stream_error":
                    {
                        var streamId = message.StreamId;
                        if (streamId != null && streams.TryRemove(streamId, out var failed))
                        {
                            Log($"Stream {streamId} closed with error: {message.Error ?? "unknown"}");
                            await failed.CloseAsync();
                            OnConnectionCountChanged?.Invoke(streams.Count);
                        }
                        break;
                    }
                default:
                    Log($"Unknown control message: {type}");
                    break;
            }
            
            message = await client.ReceiveAsync(connectionCts.Token);
        }

        foreach (var kv in streams)
        {
            await kv.Value.CloseAsync();
        }

        foreach (var kv in nativeSessions)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        nativeSessions.Clear();
        OnConnectionCountChanged?.Invoke(0);
        
        connectionCts.Cancel();

        if (client != null)
        {
            await client.DisposeAsync();
        }
    }

#pragma warning disable CA1416
    private async Task HandleNativeDataStreamAsync(
        string streamId,
        Stream quicDataStream,
        string localHost,
        int localPort,
        ConcurrentDictionary<string, TcpClient> nativeSessions,
        CancellationToken ct)
    {
        using var localClient = new TcpClient { NoDelay = true };
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            await localClient.ConnectAsync(localHost, localPort, linkedCts.Token);
            if (!nativeSessions.TryAdd(streamId, localClient))
            {
                return;
            }
            OnConnectionCountChanged?.Invoke(nativeSessions.Count);
            Log($"Accepted public connection -> native QUIC stream {streamId}");

            using var localStream = localClient.GetStream();

            var localToQuic = Task.Run(async () =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
                try
                {
                    while (!linkedCts.IsCancellationRequested)
                    {
                        var read = await localStream.ReadAsync(buffer, 0, buffer.Length, linkedCts.Token);
                        if (read <= 0)
                        {
                            if (quicDataStream is QuicStream qs)
                            {
                                qs.CompleteWrites();
                            }
                            break;
                        }

                        BandwidthTracker.AddTx(read);
                        await quicDataStream.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { try { linkedCts.Cancel(); } catch { } }
                catch (ObjectDisposedException) { try { linkedCts.Cancel(); } catch { } }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }, CancellationToken.None);

            var quicToLocal = Task.Run(async () =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
                try
                {
                    while (!linkedCts.IsCancellationRequested)
                    {
                        var read = await quicDataStream.ReadAsync(buffer, 0, buffer.Length, linkedCts.Token);
                        if (read <= 0)
                        {
                            try { localClient.Client.Shutdown(SocketShutdown.Send); } catch { }
                            break;
                        }

                        await localStream.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token);
                        BandwidthTracker.AddRx(read);
                    }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { try { linkedCts.Cancel(); } catch { } }
                catch (ObjectDisposedException) { try { linkedCts.Cancel(); } catch { } }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }, CancellationToken.None);

            await Task.WhenAll(localToQuic, quicToLocal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"Native stream {streamId} error: {ex.Message}");
        }
        finally
        {
            if (nativeSessions.TryRemove(streamId, out _))
            {
                OnConnectionCountChanged?.Invoke(nativeSessions.Count);
            }
        }
    }
#pragma warning restore CA1416

    public void StopTunnel()
    {
        _intentionalStop = true;
        _lifetime?.Cancel();
        Log("Tunnel stopped.");
    }

    private void Log(string message) => OnLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");


}

internal sealed class LocalStreamSession
{
    private readonly string _streamId;
    private readonly string _localHost;
    private readonly int _localPort;
    private readonly IControlChannelClient _client;
    private readonly ConcurrentDictionary<string, LocalStreamSession> _registry;
    private readonly Action<string> _log;
    private readonly Action<int>? _onCountChanged;
    private readonly System.Threading.Channels.Channel<byte[]> _writeChannel;
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _localClient;
    private NetworkStream? _localStream;
    private bool _closeNotified;
    private int _started;

    public LocalStreamSession(string streamId, string localHost, int localPort, IControlChannelClient client, ConcurrentDictionary<string, LocalStreamSession> registry, Action<string> log, Action<int>? onCountChanged = null)
    {
        _streamId = streamId;
        _localHost = localHost;
        _localPort = localPort;
        _client = client;
        _registry = registry;
        _log = log;
        _onCountChanged = onCountChanged;
        _writeChannel = System.Threading.Channels.Channel.CreateBounded<byte[]>(new System.Threading.Channels.BoundedChannelOptions(512)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait
        });
    }

    public async Task StartAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;

        try
        {
            _localClient = new TcpClient { NoDelay = true };
            await _localClient.ConnectAsync(_localHost, _localPort);
            _localStream = _localClient.GetStream();

            var readTask = ReadLoopAsync();
            var writeTask = WriteLoopAsync();

            await Task.WhenAll(readTask, writeTask);
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
            {
                _log($"Stream {_streamId} error: {ex.Message}");
            }
        }
        finally
        {
            await CloseAndNotifyAsync();
        }
    }

    private async Task ReadLoopAsync()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (!_cts.IsCancellationRequested && _localStream != null)
            {
                var read = await _localStream.ReadAsync(buffer, 0, buffer.Length, _cts.Token);
                if (read <= 0) break;

                BandwidthTracker.AddTx(read);
                
                try
                {
                    await _client.SendStreamDataAsync(_streamId, buffer.AsMemory(0, read));
                }
                catch (Exception ex)
                {
                    if (!_cts.IsCancellationRequested)
                    {
                        _log($"Stream {_streamId} send error: {ex.Message}");
                        break;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _writeChannel.Writer.TryComplete();
        }
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var payload in _writeChannel.Reader.ReadAllAsync(_cts.Token))
        {
            if (_localStream != null)
            {
                await _localStream.WriteAsync(payload, 0, payload.Length, _cts.Token);
                BandwidthTracker.AddRx(payload.Length);
            }
        }
    }

    public void WriteToLocal(byte[] payload)
    {
        if (!_cts.IsCancellationRequested)
        {
            if (!_writeChannel.Writer.TryWrite(payload))
            {
                _log($"Stream {_streamId} local write buffer full, closing stalled stream");
                _ = CloseAndNotifyAsync();
            }
        }
    }

    public async Task CloseAsync()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
            _writeChannel.Writer.TryComplete();
            await DisposeLocalAsync();
        }
    }

    private async Task CloseAndNotifyAsync()
    {
        if (_closeNotified) return;
        _closeNotified = true;

        if (_registry.TryRemove(_streamId, out _))
        {
            _onCountChanged?.Invoke(_registry.Count);
            _cts.Cancel();
            _writeChannel.Writer.TryComplete();
            
            try
            {
                await _client.SendStreamCloseAsync(_streamId);
            }
            catch { }
        }

        await DisposeLocalAsync();
    }

    private async Task DisposeLocalAsync()
    {
        try { _localStream?.Close(); } catch { }
        try { _localClient?.Close(); } catch { }
        _cts.Dispose();
        await Task.CompletedTask;
    }
}
