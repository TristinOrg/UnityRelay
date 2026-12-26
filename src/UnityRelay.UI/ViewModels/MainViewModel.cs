using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UnityRelay.Core.Mcp;
using UnityRelay.Core.Models;
using UnityRelay.Unity;

namespace UnityRelay.UI.ViewModels;

/// <summary>
/// Coordinates Unity discovery, Coplay package injection, and the Hub endpoints.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private static readonly Uri CoplayEndpoint = new("http://127.0.0.1:8080/");
    private static readonly Uri HubEndpoint    = new("http://127.0.0.1:9000/");

    private readonly UnityProcessDetector  _detector;
    private readonly EditorSessions _sessions;
    private readonly CoplayPackageCache    _packageCache;
    private readonly CoplayMcpServer       _coplayServer;
    private readonly CoplayMcpClient       _coplayClient;
    private readonly HttpMcpReverseProxy   _mcpProxy;
    private readonly CancellationTokenSource _cts = new();
    private int _shutdownStarted;

    [ObservableProperty]
    private ObservableCollection<EditorInstance> _editorInstances = [];

    [ObservableProperty]
    private EditorInstance? _selectedEditor;

    public string McpEndpoint => new Uri(HubEndpoint, "mcp").AbsoluteUri;

    [ObservableProperty]
    private string _logText = "Select a Unity Editor to see its Coplay activity.";

    [ObservableProperty]
    private bool _isActivityOpen;

    [ObservableProperty]
    private bool _closeToTray;

    [ObservableProperty]
    private bool _minimizeToTray;

    private readonly Dictionary<EditorInstance, CoplayActivityLog> _activityLogs = [];

    [ObservableProperty]
    private string? _searchText = string.Empty;

    [ObservableProperty]
    private string _activityStatus = "Select a Unity Editor";

    [ObservableProperty]
    private int _activityFilter;

    [ObservableProperty]
    private IReadOnlyList<ActivityEntry> _visibleEntries = [];

    partial void OnSearchTextChanged(string? value) => FilterActivity();
    partial void OnActivityFilterChanged(int value) => FilterActivity();

    private void FilterActivity()
    {
        var editor = SelectedEditor;
        var log = editor == null ? null : _activityLogs.GetValueOrDefault(editor);
        var title = editor == null ? "Select a Unity Editor" : $"{editor.ProjectName} · {log?.TotalReceived ?? 0} calls";
        if (log == null || log.Entries.Count == 0)
        {
            ActivityStatus = title;
            VisibleEntries = [];
            LogText = SelectedEditor == null ? "Select a Unity Editor to see its Coplay activity."
                : SelectedEditor.State == EditorState.Connected ? "Waiting for a Coplay tool call…" : "Connect to see live activity.";
            return;
        }
        var search = SearchText ?? string.Empty;
        var entries = log.Entries.Where(entry =>
            (ActivityFilter <= 0 || ActivityFilter == 1 && entry.IsChange || ActivityFilter == 2 && entry.Failed)
            && (entry.Summary.Contains(search, StringComparison.OrdinalIgnoreCase)
                || entry.Details.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        ActivityStatus = $"{title} · {entries.Length} shown";
        if (!VisibleEntries.SequenceEqual(entries))
            VisibleEntries = entries;
        LogText = VisibleEntries.Count == 0 ? "No matching activity." : string.Empty;
    }

    [ObservableProperty]
    private string? _startupError;

    private Task _monitor = Task.CompletedTask;
    private Task _restart = Task.CompletedTask;
    private DateTime _nextRestart;
    private bool _ready;
    private readonly ConnectionPreferences _preferences = new();
    private readonly ResidentPackage _resident;
    private readonly HashSet<EditorInstance> _paused = [];

    private Task ChangeConnectionAsync(EditorInstance editor, bool connect)
    {
        if (connect) _paused.Remove(editor);
        else _paused.Add(editor);
        return _sessions.ChangeAsync(editor, connect, _cts.Token);
    }

    private async Task ConnectAvailableAsync(EditorInstance editor, bool registered)
    {
        try
        {
            var package = await _resident.InspectAsync(editor.ProjectPath, _cts.Token);
            if (package.State == "external" && registered && editor.State == EditorState.Available)
                editor.State = EditorState.Connected;
            if (!_preferences.ShouldConnect(package) || _shutdownStarted != 0 || !EditorInstances.Contains(editor) ||
                _paused.Contains(editor) || editor.State != EditorState.Available || !CanConnectEditor(editor)) return;
            _ = ChangeConnectionAsync(editor, true);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            editor.ErrorMessage = ex.Message;
            editor.State = EditorState.Error;
        }
    }

    private Task _startup = Task.CompletedTask;

    [ObservableProperty]
    private string _serviceStatus = "Starting services…";

    [ObservableProperty]
    private bool _isScanning;

    public AsyncRelayCommand ScanEditorsCommand { get; }
    public AsyncRelayCommand ConnectCommand     { get; }
    public AsyncRelayCommand DisconnectCommand  { get; }

    public MainViewModel()
    {
        _detector     = new UnityProcessDetector();
        _packageCache = new CoplayPackageCache();
        _resident = new ResidentPackage(_packageCache);
        _sessions = new EditorSessions(new UnityPackageConnector(_packageCache, new InjectionRecoveryStore()));
        _sessions.Changed += RefreshCommands;
        _coplayServer = new CoplayMcpServer(CoplayEndpoint, line => AppendLog($"[Coplay] {line}"));
        _coplayClient = new CoplayMcpClient(CoplayEndpoint);
        _mcpProxy     = new HttpMcpReverseProxy();

        ScanEditorsCommand = new AsyncRelayCommand(ScanEditorsAsync, () => !IsScanning && _shutdownStarted == 0);
        ConnectCommand = new AsyncRelayCommand(() => ChangeConnectionAsync(SelectedEditor!, true), CanConnect,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        DisconnectCommand = new AsyncRelayCommand(() => ChangeConnectionAsync(SelectedEditor!, false), CanDisconnect,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    public Task StartAsync() => _startup = InitializeAsync();

    private async Task InitializeAsync()
    {
        try
        {
            foreach (var projectPath in await _sessions.RecoverAsync(_cts.Token))
                AppendLog($"[Recovery] Restored package state after an unclean shutdown: {projectPath}");

            AppendLog("[Info] Starting official Coplay MCP server ...");
            await _coplayServer.StartAsync(_cts.Token);
            _cts.Token.ThrowIfCancellationRequested();
            await _mcpProxy.StartAsync(HubEndpoint, CoplayEndpoint, _cts.Token);
            AppendLog($"[Info] UnityRelay ready at {McpEndpoint}");
        }
        catch (Exception ex)
        {
            StartupError = $"Startup failed: {ex.Message}";
            AppendLog($"[Error] Startup failed: {ex.Message}");
        }

        if (!_cts.IsCancellationRequested)
            _monitor = MonitorAsync(_cts.Token);
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                await ScanEditorsAsync();
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    partial void OnSelectedEditorChanged(EditorInstance? value)
    {
        FilterActivity();
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    partial void PublishChanges();

    private void OnActivityChanged()
    {
        FilterActivity();
        PublishChanges();
    }

    private void RefreshCommands()
    {
        foreach (var editor in _activityLogs.Keys.ToArray())
        {
            if (_shutdownStarted != 0 || !EditorInstances.Contains(editor))
            {
                _activityLogs[editor].Dispose();
                _activityLogs.Remove(editor);
            }
        }
        if (_shutdownStarted == 0)
        {
            foreach (var editor in EditorInstances)
            {
                if (_activityLogs.ContainsKey(editor) || editor.State is not
                    (EditorState.Connecting or EditorState.WaitingForCoplay or EditorState.Connected))
                    continue;
                try
                {
                    var log = new CoplayActivityLog(editor.ProcessId);
                    log.Changed += OnActivityChanged;
                    _activityLogs.Add(editor, log);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    AppendLog($"Activity unavailable: {ex.Message}");
                }
            }
        }
        FilterActivity();
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        PublishChanges();
    }

    partial void OnIsScanningChanged(bool value) => ScanEditorsCommand.NotifyCanExecuteChanged();

    private bool CanConnect() => SelectedEditor is { } editor && CanConnectEditor(editor);

    private bool CanConnectEditor(EditorInstance editor)
        => _shutdownStarted == 0 && _ready
           && !IsChanging(editor)
           && (editor.State == EditorState.Available
               || editor.State == EditorState.Error && !UnityManifestManager.HasBackup(editor.ProjectPath));

    private bool CanDisconnect() => SelectedEditor is { } editor && CanDisconnectEditor(editor);

    private bool CanDisconnectEditor(EditorInstance editor)
        => _shutdownStarted == 0
           && editor is { State: EditorState.Connected or EditorState.WaitingForCoplay or EditorState.Error }
           && !IsChanging(editor)
           && _sessions.IsRequested(editor);

    public async Task<object> ControlAsync(string command, string? target)
    {
        if (_shutdownStarted != 0)
            throw new InvalidOperationException("Hub is shutting down.");
        if (command is "auto" or "auto-install")
        {
            if (target is "on" or "off")
                _preferences.Set(command == "auto-install", target == "on");
            else if (target != "status")
                throw new ArgumentException("Expected on, off, or status.");
            return new { _preferences.AutoConnect, _preferences.AutoInstall };
        }
        await _startup;
        await ScanEditorsAsync();
        _cts.Token.ThrowIfCancellationRequested();

        if (command == "list")
            return new { _preferences.AutoConnect, _preferences.AutoInstall, service = ServiceStatus, error = StartupError, endpoint = McpEndpoint, editors = EditorInstances.Select(Describe).ToArray() };

        if (target == "--all" && command is "connect" or "disconnect")
        {
            var editors = EditorInstances.ToArray();
            if (editors.Length == 0)
                throw new InvalidOperationException("No open Unity Editors.");
            var operations = editors.Select(editor => ControlEditorAsync(command, editor)).ToArray();
            return await Task.WhenAll(operations);
        }

        return await ControlEditorAsync(command, EditorTarget.Resolve(EditorInstances, target!));
    }

    private async Task<object> ControlEditorAsync(string command, EditorInstance editor)
    {
        if (command.StartsWith("package-", StringComparison.Ordinal))
            return await PackageAsync(editor, command["package-".Length..]);
        if (command == "activity")
        {
            var entries = _activityLogs.TryGetValue(editor, out var log) ? log.Entries.ToArray() : [];
            return new { editor = Describe(editor), listening = log != null, total = log?.TotalReceived ?? 0, entries };
        }
        if (command == "status")
            return Describe(editor);
        if (command is not ("connect" or "disconnect"))
            throw new ArgumentException("Unknown command.");

        var connect = command == "connect";
        while (connect && editor.State == EditorState.Connecting && IsChanging(editor))
            await Task.Delay(100, _cts.Token);
        if (IsChanging(editor))
            throw new InvalidOperationException("Operation in progress. Check status.");
        if (connect && editor.State == EditorState.Connected ||
            !connect && editor.State == EditorState.Available)
            return Describe(editor);
        if (connect && editor.State != EditorState.WaitingForCoplay && !CanConnectEditor(editor))
            throw new InvalidOperationException(StartupError ?? editor.ErrorMessage ?? ServiceStatus);
        if (!connect && !CanDisconnectEditor(editor))
            throw new InvalidOperationException(editor.ErrorMessage ?? "No Relay-managed connection to stop.");

        if (!connect || editor.State != EditorState.WaitingForCoplay)
            await ChangeConnectionAsync(editor, connect);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((editor.State is EditorState.WaitingForCoplay or EditorState.Disconnecting) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, _cts.Token);
            if (!EditorInstances.Contains(editor))
                throw new InvalidOperationException("Unity Editor closed while connecting.");
        }
        if (editor.State == EditorState.Disconnecting)
            throw new TimeoutException($"Waiting for {editor.ProjectName} to stop its Coplay transport.");
        if (editor.State == EditorState.Error)
            throw new InvalidOperationException($"{editor.ProjectName}: {editor.ErrorMessage ?? "Operation failed."}");
        return Describe(editor);
    }

    private static object Describe(EditorInstance editor) => new
    {
        pid = editor.ProcessId, project = editor.ProjectName, path = editor.ProjectPath,
        version = editor.Version, state = editor.State.ToString(), error = editor.ErrorMessage
    };

    private Task _scan = Task.CompletedTask;

    // Concurrent control requests join the same live scan on the dispatcher.
    private Task ScanEditorsAsync() => _scan.IsCompleted ? _scan = ScanOnceAsync() : _scan;

    private async Task ScanOnceAsync()
    {
        if (IsScanning || _shutdownStarted != 0)
            return;

        try
        {
            IsScanning = true;
            _results.Prune(Environment.TickCount64);
            var token = _cts.Token;
            var detected = await Task.Run(() => _detector.DetectAsync(token), token);
            token.ThrowIfCancellationRequested();
            var selected = SelectedEditor;
            foreach (var previous in EditorInstances.ToArray())
            {
                if (!IsChanging(previous) &&
                    !detected.Any(item => item.ProcessId == previous.ProcessId && item.ProjectPath == previous.ProjectPath &&
                        (item.StartTimeUtcTicks == null || previous.StartTimeUtcTicks == null ||
                         item.StartTimeUtcTicks == previous.StartTimeUtcTicks)))
                {
                    _sessions.Release(previous);
                    EditorInstances.Remove(previous);
                }
            }
            foreach (var editor in detected)
            {
                if (!EditorInstances.Any(item => string.Equals(item.ProjectPath, editor.ProjectPath, StringComparison.OrdinalIgnoreCase)))
                    EditorInstances.Add(editor);
            }
            SelectedEditor = EditorInstances.FirstOrDefault(item => item.ProjectPath == selected?.ProjectPath)
                ?? EditorInstances.FirstOrDefault();

            await UpdateConnectionStatesAsync();
            PruneSessions();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppendLog($"[Error] Scan failed: {ex.Message}");
        }
        finally
        {
            IsScanning = false;
        }
    }

    private async Task UpdateConnectionStatesAsync()
    {
        IReadOnlyList<CoplayUnityInstance> connected;
        try
        {
            connected = await _coplayClient.ListInstancesAsync(_cts.Token);
            _ready = StartupError == null;
            ServiceStatus = StartupError == null ? "Hub online · Coplay online" : "Hub unavailable";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _ready = false;
            ServiceStatus = "Coplay unavailable · retrying";
            if (!_cts.IsCancellationRequested && StartupError == null && _restart.IsCompleted && DateTime.UtcNow >= _nextRestart)
                _restart = RestartServerAsync(_cts.Token);
            connected = [];
        }

        _registrations.Clear();
        if (_ready)
        {
            _registered.Clear();
            foreach (var editor in EditorInstances)
            {
                var match = connected.FirstOrDefault(instance => instance.Matches(editor, EditorInstances));
                if (match == null) continue;
                _registered.Add(editor);
                if (match.SessionId != null) _registrations[editor] = match.SessionId;
            }
        }
        _sessions.Update(EditorInstances, connected);
        _paused.RemoveWhere(editor => !EditorInstances.Contains(editor));
        if (_preferences.AutoConnect && _ready)
            foreach (var editor in EditorInstances.ToArray())
                if (editor.State == EditorState.Available && !_paused.Contains(editor) && CanConnectEditor(editor))
                    await ConnectAvailableAsync(editor, _registered.Contains(editor));
        RefreshCommands();
    }

    private async Task RestartServerAsync(CancellationToken token)
    {
        try
        {
            await _coplayServer.StartAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppendLog($"[Recovery] {ex.Message}");
        }
        finally { _nextRestart = DateTime.UtcNow.AddSeconds(15); }
    }

    private static void AppendLog(string line) => Trace.WriteLine(line);

    /// <summary>
    /// Releases connection requests and stops Relay-owned processes and listeners.
    /// </summary>
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        _cts.Cancel();
        RefreshCommands();
        await _startup;
        await _monitor;
        await _restart;
        await _scan;
        await _sessions.DrainAsync();
        try { await Task.WhenAll(_packageOperations.Values.ToArray()); }
        catch (Exception ex) { AppendLog($"[Package] {ex.Message}"); }
        _sessions.ReleaseAll();
        _coplayClient.Dispose();
        _packageCache.Dispose();
        await CloseSessionsAsync();
        await _mcpProxy.DisposeAsync();
        await _coplayServer.DisposeAsync();
        _cts.Dispose();
    }
}
