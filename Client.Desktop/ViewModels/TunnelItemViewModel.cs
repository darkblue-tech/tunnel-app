using Avalonia.Threading;
using Client.Core.Models;
using Client.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading.Tasks;

namespace Client.Desktop.ViewModels;

public partial class TunnelItemViewModel : ViewModelBase
{
    private readonly TunnelEngine _engine;
    private readonly AuthService _authService;
    private readonly ApiService _apiService;

    [ObservableProperty]
    private TunnelModel _data;

    [ObservableProperty]
    private string _status = "DISCONNECTED";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private bool _isActuallyConnected;

    [ObservableProperty]
    private int _activeConnections;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _logs = "";

    [ObservableProperty]
    private string _displayUrl = "";

    public event Action<string>? OnLogReceived;
    public event Action? OnSessionExpired;

    private readonly MainWindowViewModel _parent;
    private readonly Func<bool> _isGlobalConnected;

    public TunnelItemViewModel(TunnelModel model, AuthService authService, ApiService apiService, MainWindowViewModel parent)
    {
        _data = model;
        _authService = authService;
        _apiService = apiService;
        _parent = parent;
        _isGlobalConnected = () => (_parent.CurrentViewModel as MainViewModel)?.IsConnected ?? false;
        _displayUrl = model.PublicUrl;
        _engine = new TunnelEngine();
        _engine.OnLog += OnEngineLog;
        _engine.OnDisconnected += OnEngineDisconnected;
        _engine.OnConnected += OnEngineConnected;
        _engine.OnConnectionCountChanged += OnConnectionCountChanged;
        _engine.OnTokenExpired += OnEngineTokenExpired;
    }

    private void OnEngineTokenExpired()
    {
        _ = Task.Run(async () =>
        {
            var newToken = await _authService.RefreshTokenAsync(force: true);
            if (!string.IsNullOrEmpty(newToken))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    IsConnected = false;
                    Start();
                });
                return;
            }

            if (!await _authService.HasSavedSessionAsync())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    IsActuallyConnected = false;
                    Status = "SESSION EXPIRED";
                    OnSessionExpired?.Invoke();
                });
                return;
            }

            // Refresh failed transiently (e.g. offline / wake from sleep); keep session and retry
            Dispatcher.UIThread.Post(() =>
            {
                IsActuallyConnected = false;
                IsConnected = false;
                Status = "RECONNECTING...";
            });

            await Task.Delay(5000);
            Dispatcher.UIThread.Post(() =>
            {
                if (_isGlobalConnected() && IsSelected && !IsConnected)
                {
                    Start();
                }
            });
        });
    }

    partial void OnIsSelectedChanged(bool value)
    {
        if (value && _isGlobalConnected())
        {
            Start();
        }
        else if (!value)
        {
            Stop();
        }
    }

    public void Start()
    {
        if (IsConnected) return;
        Status = "CONNECTING...";
        IsConnected = true;

        var subdomain = ParseSubdomain(Data.PublicUrl);
        var (localHost, localPort) = ParseLocalTarget(Data.LocalTarget);

        _ = Task.Run(async () =>
        {
            var edgeNodeInfo = await _apiService.GetPreferredEdgeNodeAsync();
            var serverUrl = edgeNodeInfo?.Url ?? "wss://tunnel.darkblue.tech/ws";

            if (edgeNodeInfo != null && _parent.MainVM != null)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _parent.MainVM.SelectedRegion = string.IsNullOrEmpty(edgeNodeInfo.Region) ? "EU" : edgeNodeInfo.Region.ToUpper();
                });

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var ping = new System.Net.NetworkInformation.Ping();
                        var host = new Uri(serverUrl).Host;
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var reply = await ping.SendPingAsync(host, 3000);
                        sw.Stop();
                        if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
                        {
                            var ms = reply.RoundtripTime > 0 ? (int)reply.RoundtripTime : (int)sw.ElapsedMilliseconds;
                            if (ms == 0) ms = 1;
                            Avalonia.Threading.Dispatcher.UIThread.Post(() => _parent.MainVM.Ping = ms);
                        }
                    }
                    catch { }
                });
            }

            var storage = new SecretStorage();
            var transport = await storage.GetSecretAsync("transport") ?? "Auto";
            await _engine.StartTunnelAsync(serverUrl, subdomain, localHost, localPort, Data.PublicPort, (forceRefresh) => _authService.GetTokenAsync(forceRefresh), transport);
        });
    }

    public void Stop()
    {
        if (!IsConnected) return;
        _engine.StopTunnel();
        IsConnected = false;
        IsActuallyConnected = false;
        ActiveConnections = 0;
        Status = "DISCONNECTED";
    }

    private string ParseSubdomain(string publicUrl)
    {
        // https://subdomain.tunnel.darkblue.tech:port
        try
        {
            var uri = new Uri(publicUrl);
            var hostParts = uri.Host.Split('.');
            if (hostParts.Length > 0) return hostParts[0];
        }
        catch { }
        return Data.Name;
    }

    private (string, int) ParseLocalTarget(string localTarget)
    {
        if (string.IsNullOrWhiteSpace(localTarget)) return ("127.0.0.1", 80);
        
        var parts = localTarget.Split(':');
        if (parts.Length == 1)
        {
            if (int.TryParse(parts[0], out var port)) return ("127.0.0.1", port);
            return (parts[0], 80);
        }

        var host = parts[0];
        var p = int.TryParse(parts[1], out var parsedPort) ? parsedPort : 80;
        return (host, p);
    }

    private void OnEngineConnected(string publicUrl)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsConnected) 
            {
                Status = "CONNECTED";
                IsActuallyConnected = true;
                if (!string.IsNullOrEmpty(publicUrl)) 
                {
                    var url = publicUrl;
                    if (url.StartsWith("https://") && !url.Contains(":443"))
                    {
                        url = "http://" + url.Substring(8);
                    }
                    DisplayUrl = url;
                }
            }
        });
    }

    private void OnEngineDisconnected()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsConnected)
            {
                Status = "RECONNECTING...";
                IsActuallyConnected = false;
                ActiveConnections = 0;
                OnEngineLog("Connection lost. Engine is attempting to reconnect...");
            }
        });
    }

    private void OnConnectionCountChanged(int count)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ActiveConnections = count;
        });
    }

    private void OnEngineLog(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Logs += $"{message}{Environment.NewLine}";
            OnLogReceived?.Invoke(message);
        });
    }
}
