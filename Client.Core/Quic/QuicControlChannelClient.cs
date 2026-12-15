using System;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Client.Core.Services;

#pragma warning disable CA1416

namespace Client.Core.Quic;

public class QuicControlChannelClient : IControlChannelClient, INativeStreamTransport
{
    private QuicConnection? _connection;
    private QuicStream? _controlStream;
    private StreamReader? _reader;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public bool UsesNativeDataStreams { get; private set; }

    public async Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (!QuicConnection.IsSupported)
        {
            throw new NotSupportedException("QUIC is not supported on this platform.");
        }

        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 443;
        
        EndPoint endpoint;
        if (IPAddress.TryParse(host, out var parsedIp))
        {
            endpoint = new IPEndPoint(parsedIp, port);
        }
        else
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(host, cancellationToken);
                var preferredIp = ips.FirstOrDefault(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                                  ?? ips.FirstOrDefault();
                endpoint = preferredIp != null ? new IPEndPoint(preferredIp, port) : new DnsEndPoint(host, port);
            }
            catch
            {
                endpoint = new DnsEndPoint(host, port);
            }
        }

        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                ApplicationProtocols = new System.Collections.Generic.List<SslApplicationProtocol> 
                { 
                    new SslApplicationProtocol("tunnel-quic-v2"),
                    new SslApplicationProtocol("tunnel-quic") 
                },
                RemoteCertificateValidationCallback = (sender, cert, chain, errors) => errors == SslPolicyErrors.None
            },
            DefaultStreamErrorCode = 0,
            DefaultCloseErrorCode = 0,
            MaxInboundBidirectionalStreams = 256,
            MaxInboundUnidirectionalStreams = 16,
            IdleTimeout = TimeSpan.FromMinutes(2),
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        };

        _connection = await QuicConnection.ConnectAsync(options, cancellationToken);
        UsesNativeDataStreams = _connection.NegotiatedApplicationProtocol == new SslApplicationProtocol("tunnel-quic-v2");
        
        _controlStream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
        _reader = new StreamReader(_controlStream, Encoding.UTF8, leaveOpen: true);
    }

    public Task SendAuthAsync(string clientName, string accessToken)
    {
        return SendJsonAsync(new { type = "auth", clientName, access_token = accessToken });
    }

    public Task SendPingAsync() => SendJsonAsync(new { type = "ping" });

    public Task SendRegisterTunnelAsync(string subdomain, string localHost, int localPort, int publicPort = 0)
    {
        return SendJsonAsync(new { type = "register_tunnel", subdomain, localHost, localPort, publicPort });
    }

    public async Task SendStreamDataAsync(string streamId, ReadOnlyMemory<byte> payload)
    {
        if (_controlStream == null) return;

        var bufferWriter = new System.Buffers.ArrayBufferWriter<byte>(256 + payload.Length * 2);
        using (var jsonWriter = new Utf8JsonWriter(bufferWriter))
        {
            jsonWriter.WriteStartObject();
            jsonWriter.WriteString("type", "stream_data");
            jsonWriter.WriteString("streamId", streamId);
            jsonWriter.WriteBase64String("payload_b64", payload.Span);
            jsonWriter.WriteEndObject();
        }

        var span = bufferWriter.GetSpan(1);
        span[0] = (byte)'\n';
        bufferWriter.Advance(1);

        await _sendLock.WaitAsync();
        try
        {
            using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _controlStream.WriteAsync(bufferWriter.WrittenMemory, writeCts.Token);
            await _controlStream.FlushAsync(writeCts.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendStreamCloseAsync(string streamId)
    {
        return SendJsonAsync(new { type = "stream_close", streamId });
    }

    public async Task<ControlMessageDto?> ReceiveAsync(CancellationToken cancellationToken)
    {
        if (_reader == null) return null;

        try
        {
            var line = await _reader.ReadLineAsync(cancellationToken);
            if (line == null) return null; // Stream closed

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            
            var type = root.GetProperty("type").GetString() ?? "";
            var dto = new ControlMessageDto { Type = type };
            
            switch (type)
            {
                case "auth_ok":
                    dto.ClientId = root.GetProperty("clientId").GetString();
                    break;
                case "auth_error":
                case "register_error":
                case "rate_limited":
                    dto.Error = root.GetProperty("error").GetString();
                    break;
                case "stream_error":
                    dto.Error = root.TryGetProperty("error", out var seErr) ? seErr.GetString() : null;
                    dto.StreamId = root.TryGetProperty("streamId", out var seId) ? seId.GetString() : null;
                    break;
                case "register_ack":
                    dto.PublicUrl = root.GetProperty("publicUrl").GetString();
                    break;
                case "open_stream":
                case "stream_close":
                    dto.StreamId = root.GetProperty("streamId").GetString();
                    break;
                case "stream_data":
                    dto.StreamId = root.GetProperty("streamId").GetString();
                    var b64 = root.GetProperty("payload_b64").GetString();
                    if (b64 != null) dto.Payload = Convert.FromBase64String(b64);
                    break;
            }
            return dto;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task SendJsonAsync(object payload)
    {
        if (_controlStream == null) return;
        
        var json = JsonSerializer.Serialize(payload) + "\n";
        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync();
        try
        {
            using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _controlStream.WriteAsync(bytes, writeCts.Token);
            await _controlStream.FlushAsync(writeCts.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task RunNativeStreamAcceptLoopAsync(
        Func<string, Stream, CancellationToken, Task> onInboundDataStream,
        CancellationToken cancellationToken)
    {
        if (_connection == null || !UsesNativeDataStreams) return;

        while (!cancellationToken.IsCancellationRequested)
        {
            QuicStream dataStream;
            try
            {
                dataStream = await _connection.AcceptInboundStreamAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (QuicException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = HandleInboundNativeStreamAsync(dataStream, onInboundDataStream, cancellationToken);
        }
    }

    private static async Task HandleInboundNativeStreamAsync(
        QuicStream dataStream,
        Func<string, Stream, CancellationToken, Task> onInboundDataStream,
        CancellationToken cancellationToken)
    {
        try
        {
            await using (dataStream)
            {
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headerCts.CancelAfter(TimeSpan.FromSeconds(10));

                var prefix = new byte[2];
                await dataStream.ReadExactlyAsync(prefix, headerCts.Token);
                byte version = prefix[0];
                int idLen = prefix[1];
                if (version != 0x01 || idLen <= 0)
                {
                    return;
                }

                var idBuf = new byte[idLen];
                await dataStream.ReadExactlyAsync(idBuf, headerCts.Token);
                var streamId = Encoding.UTF8.GetString(idBuf);

                await onInboundDataStream(streamId, dataStream, cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { }
        catch (QuicException) { }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_controlStream != null)
            {
                await _controlStream.DisposeAsync();
            }
            
            if (_connection != null)
            {
                await _connection.CloseAsync(0, cancellationToken: CancellationToken.None);
                await _connection.DisposeAsync();
            }
        }
        catch { }
    }
}
