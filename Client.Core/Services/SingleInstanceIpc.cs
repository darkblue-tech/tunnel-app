using System;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Client.Core.Services;

public static class SingleInstanceIpc
{
    private const string PipeName = "darktunnel_ipc_pipe";
    private const string LegacyPipeName = "darkblue.tech Tunnel IPC";

    public static event Action? WakeupRequested;

    private static string GetPortFilePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(appData))
        {
            appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }
        var dir = Path.Combine(appData, "darkblue.tech", "Tunnel");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "single_instance.ipc");
    }

    private static (int port, string token)? ReadPortFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var content = reader.ReadToEnd().Trim();
            var parts = content.Split(':', 2);
            if (parts.Length == 2 && int.TryParse(parts[0], out var port))
            {
                return (port, parts[1]);
            }
        }
        catch { }
        return null;
    }

    private static bool IsValidToken(string expected, string? provided)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static bool CheckAndForwardArgs(string[] args)
    {
        var payload = GetPayloadFromArgs(args);

        if (TryForwardViaTcp(payload))
        {
            return true;
        }

        var token = ReadPortFile(GetPortFilePath())?.token ?? string.Empty;
        var authenticatedPayload = string.IsNullOrEmpty(token) ? payload : $"{token}|{payload}";

        if (TryForwardViaNamedPipe(PipeName, authenticatedPayload))
        {
            return true;
        }

        if (TryForwardViaNamedPipe(LegacyPipeName, authenticatedPayload))
        {
            return true;
        }

        return false;
    }

    private static string GetPayloadFromArgs(string[] args)
    {
        if (args != null && args.Length > 0)
        {
            foreach (var arg in args)
            {
                var clean = arg.Trim().Trim('"', '\'');
                if (clean.StartsWith("darktunnel://", StringComparison.OrdinalIgnoreCase))
                {
                    return clean;
                }
            }

            return string.Join(" ", args);
        }

        return "wakeup";
    }

    private static bool TryForwardViaTcp(string payload)
    {
        return TryConnectAndSendTcp(GetPortFilePath(), payload);
    }

    private static bool TryConnectAndSendTcp(string portFilePath, string payload)
    {
        try
        {
            var info = ReadPortFile(portFilePath);
            if (info == null) return false;

            var (port, token) = info.Value;

            using var client = new TcpClient();
            var connectTask = client.ConnectAsync("127.0.0.1", port);
            if (!connectTask.Wait(1500)) return false;

            using var stream = client.GetStream();
            stream.ReadTimeout = 2000;
            stream.WriteTimeout = 2000;

            var messageBytes = Encoding.UTF8.GetBytes($"{token}|{payload}\n");
            stream.Write(messageBytes, 0, messageBytes.Length);
            stream.Flush();

            using var reader = new StreamReader(stream, Encoding.UTF8);
            var response = reader.ReadLine();
            return response != null && response.StartsWith("OK");
        }
        catch
        {
            return false;
        }
    }

    private static bool TryForwardViaNamedPipe(string pipeName, string payload)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(1500); // 1.5s timeout

            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine(payload);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? _activeIpcToken;

    public static void StartServer()
    {
        _activeIpcToken ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        StartTcpServer(_activeIpcToken);
        StartNamedPipeServer(PipeName, _activeIpcToken);
    }

    private static void StartTcpServer(string secretToken)
    {
        Task.Run(async () =>
        {
            TcpListener? listener = null;
            string? portFile = null;

            try
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();

                var port = ((IPEndPoint)listener.LocalEndpoint).Port;

                portFile = GetPortFilePath();
                var portDir = Path.GetDirectoryName(portFile);
                if (!string.IsNullOrEmpty(portDir) && !OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(portDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    catch { }
                }

                var content = $"{port}:{secretToken}";
                if (!OperatingSystem.IsWindows())
                {
                    await using var fs = new FileStream(portFile, new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    });
                    await using var writer = new StreamWriter(fs, Encoding.UTF8);
                    await writer.WriteAsync(content);
                }
                else
                {
                    await File.WriteAllTextAsync(portFile, content);
                }

                AppDomain.CurrentDomain.ProcessExit += (s, e) =>
                {
                    try { if (File.Exists(portFile)) File.Delete(portFile); } catch { }
                    try { listener.Stop(); } catch { }
                };

                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                using var stream = client.GetStream();
                                using var reader = new StreamReader(stream, Encoding.UTF8);
                                using var writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };

                                var line = await reader.ReadLineAsync();
                                if (!string.IsNullOrEmpty(line))
                                {
                                    var split = line.Split('|', 2);
                                    if (split.Length == 2 && IsValidToken(secretToken, split[0]))
                                    {
                                        await writer.WriteLineAsync("OK");
                                        ProcessIncomingMessage(split[1]);
                                    }
                                }
                            }
                            catch { }
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"TCP IPC Server error: {ex.Message}");
            }
        });
    }

    private static void StartNamedPipeServer(string pipeName, string secretToken)
    {
        Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync();

                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var message = await reader.ReadLineAsync();

                    if (!string.IsNullOrEmpty(message))
                    {
                        var split = message.Split('|', 2);
                        if (split.Length == 2 && IsValidToken(secretToken, split[0]))
                        {
                            ProcessIncomingMessage(split[1]);
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Named Pipe Server error: {ex.Message}");
                    await Task.Delay(500);
                }
            }
        });
    }

    public static void ProcessIncomingMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var clean = message.Trim().Trim('"', '\'');
        var code = ExtractAuthCode(clean);

        if (!string.IsNullOrEmpty(code))
        {
            _ = Task.Run(async () =>
            {
                var handled = AuthService.AuthCodeCompletionSource.TrySetResult(code);
                if (!handled)
                {
                    var auth = new AuthService();
                    await auth.CompletePendingLoginAsync(code);
                }
            });
        }

        WakeupRequested?.Invoke();
    }

    public static string? ExtractAuthCode(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;

        var trimmed = input.Trim().Trim('"', '\'');
        if (!trimmed.StartsWith("darktunnel://", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var httpEquivalent = "http://" + trimmed.Substring("darktunnel://".Length);
            var uri = new Uri(httpEquivalent);
            var query = uri.Query.TrimStart('?');

            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kvp = part.Split('=', 2);
                if (kvp.Length == 2 && string.Equals(kvp[0], "code", StringComparison.OrdinalIgnoreCase))
                {
                    var val = kvp[1].TrimEnd('/');
                    return Uri.UnescapeDataString(val);
                }
            }
        }
        catch
        {
            var codeIndex = trimmed.IndexOf("code=", StringComparison.OrdinalIgnoreCase);
            if (codeIndex >= 0)
            {
                var codePart = trimmed.Substring(codeIndex + 5);
                var ampIndex = codePart.IndexOf('&');
                if (ampIndex >= 0) codePart = codePart.Substring(0, ampIndex);
                var hashIndex = codePart.IndexOf('#');
                if (hashIndex >= 0) codePart = codePart.Substring(0, hashIndex);
                var slashIndex = codePart.IndexOf('/');
                if (slashIndex >= 0) codePart = codePart.Substring(0, slashIndex);
                return Uri.UnescapeDataString(codePart.Trim('"', '\'', '/'));
            }
        }

        return null;
    }
}
