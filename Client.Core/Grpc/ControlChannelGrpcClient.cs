using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Client.Core.Services;
using Client.Desktop.Grpc;

namespace Client.Core.Grpc;

public class ControlChannelGrpcClient : IControlChannelClient
{
    private GrpcChannel? _channel;
    private TunnelControl.TunnelControlClient? _client;
    private AsyncDuplexStreamingCall<ControlMessage, ControlResponse>? _streamCall;
    private CancellationTokenSource? _cts;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public async Task ConnectAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        var channelOptions = new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler 
            { 
                UseProxy = false,
                EnableMultipleHttp2Connections = true,
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(10)
            },
            DisposeHttpClient = true,
            MaxReceiveMessageSize = 16 * 1024 * 1024, // 16MB
            MaxSendMessageSize = 16 * 1024 * 1024
        };

        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            channelOptions.Credentials = ChannelCredentials.Insecure;
        }

        _channel = GrpcChannel.ForAddress(uri, channelOptions);
        _client = new TunnelControl.TunnelControlClient(_channel);
        _cts = new CancellationTokenSource();

        _streamCall = _client.StreamControlMessages(cancellationToken: cancellationToken);
    }

    private async Task WriteLockedAsync(ControlMessage message)
    {
        await _sendLock.WaitAsync();
        try
        {
            var streamCall = _streamCall;
            if (streamCall?.RequestStream == null)
                throw new InvalidOperationException("Not connected to gRPC server");

            await streamCall.RequestStream.WriteAsync(message);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task SendAuthAsync(string clientName, string? accessToken = null)
    {
        var message = new ControlMessage 
        { 
            Auth = new AuthMessage 
            { 
                ClientName = clientName,
                AccessToken = accessToken ?? ""
            }
        };

        await WriteLockedAsync(message);
    }

    public async Task SendPingAsync()
    {
        var message = new ControlMessage 
        { 
            Ping = new PingMessage()
        };

        await WriteLockedAsync(message);
    }

    public async Task SendRegisterTunnelAsync(
        string subdomain,
        string localHost,
        int localPort,
        int publicPort = 0)
    {
        var message = new ControlMessage 
        { 
            RegisterTunnel = new RegisterTunnelMessage 
            { 
                Subdomain = subdomain,
                LocalHost = localHost,
                LocalPort = localPort,
                PublicPort = publicPort
            }
        };

        await WriteLockedAsync(message);
    }

    public async Task SendStreamDataAsync(string streamId, ReadOnlyMemory<byte> payload)
    {
        var message = new ControlMessage 
        { 
            StreamData = new StreamDataMessage 
            { 
                StreamId = streamId,
                Payload = Google.Protobuf.ByteString.CopyFrom(payload.Span)
            }
        };

        await WriteLockedAsync(message);
    }

    public async Task SendStreamCloseAsync(string streamId)
    {
        var message = new ControlMessage 
        { 
            StreamClose = new StreamCloseMessage 
            { 
                StreamId = streamId
            }
        };

        await WriteLockedAsync(message);
    }

    public async Task<ControlMessageDto?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (_streamCall?.ResponseStream == null)
            throw new InvalidOperationException("Not connected to gRPC server");

        try
        {
            if (await _streamCall.ResponseStream.MoveNext(cancellationToken))
            {
                var resp = _streamCall.ResponseStream.Current;
                var dto = new ControlMessageDto();
                
                switch (resp.PayloadCase)
                {
                    case ControlResponse.PayloadOneofCase.AuthOk:
                        dto.Type = "auth_ok";
                        dto.ClientId = resp.AuthOk.ClientId;
                        break;
                    case ControlResponse.PayloadOneofCase.AuthError:
                        dto.Type = "auth_error";
                        dto.Error = resp.AuthError.Error;
                        break;
                    case ControlResponse.PayloadOneofCase.Pong:
                        dto.Type = "pong";
                        break;
                    case ControlResponse.PayloadOneofCase.RegisterAck:
                        dto.Type = "register_ack";
                        dto.PublicUrl = resp.RegisterAck.PublicUrl;
                        break;
                    case ControlResponse.PayloadOneofCase.RegisterError:
                        dto.Type = "register_error";
                        dto.Error = resp.RegisterError.Error;
                        break;
                    case ControlResponse.PayloadOneofCase.OpenStream:
                        dto.Type = "open_stream";
                        dto.StreamId = resp.OpenStream.StreamId;
                        break;
                    case ControlResponse.PayloadOneofCase.StreamData:
                        dto.Type = "stream_data";
                        dto.StreamId = resp.StreamData.StreamId;
                        dto.Payload = resp.StreamData.Payload.ToByteArray();
                        break;
                    case ControlResponse.PayloadOneofCase.StreamClose:
                        dto.Type = "stream_close";
                        dto.StreamId = resp.StreamClose.StreamId;
                        break;
                    default:
                        dto.Type = "unknown";
                        break;
                }
                return dto;
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled)
        {
            // Stream was cancelled or closed normally
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        var acquired = false;
        try
        {
            acquired = await _sendLock.WaitAsync(TimeSpan.FromSeconds(2));
            if (_streamCall?.RequestStream != null)
            {
                await _streamCall.RequestStream.CompleteAsync();
            }
        }
        catch
        {
            // Ignore errors during cleanup
        }
        finally
        {
            if (acquired)
            {
                _sendLock.Release();
            }
        }

        _cts?.Cancel();
        _cts?.Dispose();

        if (_channel != null)
        {
            await _channel.ShutdownAsync();
            _channel.Dispose();
        }

        _streamCall?.Dispose();
    }
}
