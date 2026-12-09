using OmniSharp.Extensions.DebugAdapter.Client;
using OmniSharp.Extensions.DebugAdapter.Protocol.Events;
using OmniSharp.Extensions.DebugAdapter.Protocol.Models;
using OmniSharp.Extensions.DebugAdapter.Protocol.Requests;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Channels;
using DapStackFrame = OmniSharp.Extensions.DebugAdapter.Protocol.Models.StackFrame;

namespace Fishbone.DebugClient;

public sealed class FishboneDebugClientSession : IFishboneDebugClientSession
{
    public const long ThreadId = 1;
    private readonly IFishboneDapHostLocator? _hostLocator;
    private readonly string? _launchScriptPath;
    private readonly string _host;
    private readonly int _port;
    private readonly Channel<ProtocolEvent> _events = Channel.CreateUnbounded<ProtocolEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private Process? _process;
    private TcpClient? _tcpClient;
    private Task _transportClosed = Task.Delay(Timeout.Infinite);
    private DebugAdapterClient? _client;
    private Source? _dapSource;
    private Task? _eventPump;
    private Task? _transportMonitor;
    private int _generation;
    private int? _exitCode;
    private FishboneDebugException? _lastException;
    private bool _disposed;
    private int _connected;
    private int _configured;
    private IReadOnlyList<FishboneBreakpointResult> _initialBreakpointResults = [];

    public FishboneDebugClientSession(string scriptPath, IFishboneDapHostLocator hostLocator)
    {
        _launchScriptPath = Path.GetFullPath(scriptPath);
        _hostLocator = hostLocator;
        _host = string.Empty;
        Ownership = FishboneDebugSessionOwnership.Launched;
    }

    private FishboneDebugClientSession(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A host is required.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _host = host;
        _port = port;
        Ownership = FishboneDebugSessionOwnership.Attached;
    }

    public static FishboneDebugClientSession Attach(string host, int port) => new(host, port);

    public event EventHandler<FishboneDebugEvent>? EventReceived;
    public FishboneDebugSessionState State { get; private set; } = FishboneDebugSessionState.Starting;
    public FishboneDebugSessionOwnership Ownership { get; }

    public bool PauseAtEnd { get; set; }
    public FishboneDebugSource? Source { get; private set; }

    public async Task<FishboneDebugSource> ConnectAsync(bool stopOnEntry = false, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _connected, 1) != 0)
            return Source ?? throw new InvalidOperationException("The DAP connection is still being initialized.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            PublishState(FishboneDebugSessionState.Starting);
            string host = _host;
            int port = _port;
            if (Ownership == FishboneDebugSessionOwnership.Launched)
            {
                _process = StartHost();
                _process.Exited += OnProcessExited;
                string endpoint = await ReadEndpointAsync(_process, linked.Token).ConfigureAwait(false);
                (host, port) = ParseEndpoint(endpoint);
            }

            _tcpClient = new TcpClient();
            await _tcpClient.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            var stream = new DisconnectSignalingStream(_tcpClient.GetStream());
            _client = DebugAdapterClient.Create(options =>
            {
                options.WithInput(stream).WithOutput(stream);
                options.ClientId = "spineide";
                options.ClientName = "SpineIDE";
                options.AdapterId = "fishbone";
                options.LinesStartAt1 = true;
                options.ColumnsStartAt1 = true;
                options.PathFormat = PathFormat.Path;
                options.SupportsVariableType = true;
                options.SupportsVariablePaging = true;
                options.OnStopped(value => Enqueue(new StoppedProtocolEvent(value)));
                options.OnOutput(value => Enqueue(new OutputProtocolEvent(value)));
                options.OnContinued(_ => Enqueue(new ContinuedProtocolEvent()));
                options.OnTerminated(_ => Enqueue(new TerminatedProtocolEvent()));
                options.OnExited(value => _exitCode = checked((int)value.ExitCode));
            });
            _eventPump = PumpEventsAsync(_lifetime.Token);
            _transportClosed = stream.Disconnected;
            _transportMonitor = WatchTransportAsync(stream.Disconnected, _lifetime.Token);
            await _client.Initialize(linked.Token).ConfigureAwait(false);
            var attach = new AttachRequestArguments();
            attach.ExtensionData["stopOnEntry"] = stopOnEntry;
            attach.ExtensionData["pauseAtEnd"] = PauseAtEnd;
            await _client.Attach(attach, linked.Token).ConfigureAwait(false);
            var loaded = await _client.RequestLoadedSources(new LoadedSourcesArguments(), linked.Token).ConfigureAwait(false);
            _dapSource = loaded.Sources?.FirstOrDefault()
                ?? throw new InvalidOperationException("The Fishbone debug host did not expose a source.");
            long sourceReference = _dapSource.SourceReference
                ?? throw new InvalidOperationException("The Fishbone debug source has no source reference.");
            var sourceResponse = await _client.RequestSource(new SourceArguments
            {
                Source = _dapSource,
                SourceReference = sourceReference
            }, linked.Token).ConfigureAwait(false);
            Source = new FishboneDebugSource(
                _dapSource.Name ?? "Remote Fishbone Script",
                _dapSource.Path,
                sourceReference,
                sourceResponse.Content,
                sourceResponse.MimeType);
            return Source;
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _connected, 0);
            PublishState(FishboneDebugSessionState.Faulted);
            Publish(new FishboneDebugFailed(exception));
            await DisposeTransportAsync(killProcess: Ownership == FishboneDebugSessionOwnership.Launched).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IReadOnlyList<FishboneBreakpointResult>> ConfigureAsync(IReadOnlyList<int> breakpoints, CancellationToken cancellationToken = default)
    {
        if (Source is null) throw new InvalidOperationException("Connect before configuring the debug session.");
        if (Interlocked.Exchange(ref _configured, 1) != 0) return _initialBreakpointResults;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            DebugAdapterClient client = RequireClient();
            await client.SetExceptionBreakpoints(new SetExceptionBreakpointsArguments
            {
                Filters = new Container<string>("all")
            }, linked.Token).ConfigureAwait(false);
            _initialBreakpointResults = await SetBreakpointsAsync(breakpoints, linked.Token).ConfigureAwait(false);
            await client.RequestConfigurationDone(new ConfigurationDoneArguments(), linked.Token).ConfigureAwait(false);
            if (State != FishboneDebugSessionState.Paused)
                PublishState(FishboneDebugSessionState.Running);
            return _initialBreakpointResults;
        }
        catch (Exception exception)
        {
            PublishState(FishboneDebugSessionState.Faulted);
            Publish(new FishboneDebugFailed(exception));
            await DisposeTransportAsync(killProcess: Ownership == FishboneDebugSessionOwnership.Launched).ConfigureAwait(false);
            throw;
        }
    }

    public async Task StartAsync(IReadOnlyList<int> breakpoints, CancellationToken cancellationToken = default)
    {
        await ConnectAsync(stopOnEntry: false, cancellationToken).ConfigureAwait(false);
        await ConfigureAsync(breakpoints, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FishboneBreakpointResult>> SetBreakpointsAsync(IReadOnlyList<int> lines, CancellationToken cancellationToken = default)
    {
        DebugAdapterClient client = RequireClient();
        int[] requested = lines.Distinct().Order().ToArray();
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var response = await client.SetBreakpoints(new SetBreakpointsArguments
            {
                Source = _dapSource ?? throw new InvalidOperationException("The debug source is not available."),
                Breakpoints = new Container<SourceBreakpoint>(requested.Select(line => new SourceBreakpoint { Line = line }))
            }, cancellationToken).ConfigureAwait(false);
            // results come back in request order. each keeps the line that was asked for, so a
            // breakpoint the adapter bound to a later line stays where the user put it
            var results = (response.Breakpoints ?? []).Select((breakpoint, index) => new FishboneBreakpointResult(
                index < requested.Length ? requested[index] : breakpoint.Line ?? 0, breakpoint.Verified, breakpoint.Message)).ToArray();
            return results;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<FishboneDebugImage> GetImageAsync(FishboneVariableHandle handle, CancellationToken cancellationToken = default)
    {
        if (State != FishboneDebugSessionState.Paused || handle.Generation != Volatile.Read(ref _generation))
            throw new InvalidOperationException("The image belongs to an inactive pause.");
        var response = await RequireClient()
            .SendRequest(ImageCommand, new { variablesReference = handle.Reference })
            .Returning<ImageResponse>(cancellationToken)
            .ConfigureAwait(false);
        return new FishboneDebugImage(Convert.FromBase64String(response.Png), response.Width, response.Height,
            response.Regions ?? [], response.Contours ?? []);
    }

    public async Task<IReadOnlyList<FishboneDebugBuiltIn>> GetBuiltInsAsync(CancellationToken cancellationToken = default)
    {
        var response = await RequireClient()
            .SendRequest(BuiltInsCommand, new { })
            .Returning<BuiltInsResponse>(cancellationToken)
            .ConfigureAwait(false);
        return response.BuiltIns ?? [];
    }

    // the custom requests the Fishbone debug adapter serves, see FishboneImageArguments and FishboneBuiltInsArguments there
    private const string ImageCommand = "fishbone/image";
    private const string BuiltInsCommand = "fishbone/builtins";
    private sealed record BuiltInsResponse(FishboneDebugBuiltIn[]? BuiltIns);
    private const string ImageKind = "fishbone.image";
    private const string FailedEvaluation = "failedEvaluation";

    private sealed record ImageResponse(string Png, int Width, int Height, FishboneDebugRegion[]? Regions, FishboneDebugContour[]? Contours);

    public async Task<IReadOnlyList<FishboneDebugVariable>> GetVariablesAsync(FishboneVariableHandle handle, CancellationToken cancellationToken = default)
    {
        if (State != FishboneDebugSessionState.Paused || handle.Generation != Volatile.Read(ref _generation))
            throw new InvalidOperationException("The variable reference belongs to an inactive pause.");
        var response = await RequireClient().RequestVariables(new VariablesArguments { VariablesReference = handle.Reference }, cancellationToken).ConfigureAwait(false);
        return (response.Variables ?? []).Select(variable => MapVariable(variable, handle.Generation)).ToArray();
    }

    public async Task<FishboneDebugVariable> EvaluateAsync(string expression, CancellationToken cancellationToken = default)
    {
        int generation = Volatile.Read(ref _generation);
        if (State != FishboneDebugSessionState.Paused)
            throw new InvalidOperationException("Watches are evaluated while the script is paused.");
        var response = await RequireClient().RequestEvaluate(new EvaluateArguments { Expression = expression, Context = "watch" }, cancellationToken)
            .ConfigureAwait(false);
        // the adapter answers a watch that failed with the reason
        if (response.PresentationHint?.Attributes?.Any(attribute => attribute.ToString() == FailedEvaluation) == true)
            throw new InvalidOperationException(response.Result);
        return MapVariable(new Variable
        {
            Name = expression,
            Value = response.Result,
            Type = response.Type,
            VariablesReference = response.VariablesReference,
            PresentationHint = response.PresentationHint,
            NamedVariables = response.NamedVariables,
            IndexedVariables = response.IndexedVariables
        }, generation);
    }

    public async Task<FishboneDebugCompletions?> GetCompletionsAsync(string expression, int caret, CancellationToken cancellationToken = default)
    {
        if (State != FishboneDebugSessionState.Paused)
            return null;
        // columns start at 1
        var response = await RequireClient().RequestCompletions(new CompletionsArguments { Text = expression, Column = caret + 1 }, cancellationToken)
            .ConfigureAwait(false);
        var targets = response.Targets?.ToArray() ?? [];
        if (targets.Length == 0)
            return null;
        int start = (int)(targets[0].Start ?? caret + 1) - 1;
        return new FishboneDebugCompletions(start, targets.Select(target => target.Label).ToArray());
    }

    public Task ContinueAsync(CancellationToken cancellationToken = default) => ResumeAsync(
        client => client.RequestContinue(new ContinueArguments { ThreadId = ThreadId }, cancellationToken));

    public Task PauseAsync(CancellationToken cancellationToken = default) =>
        RequireClient().RequestPause(new PauseArguments { ThreadId = ThreadId }, cancellationToken);

    public Task StepIntoAsync(CancellationToken cancellationToken = default) => ResumeAsync(
        client => client.RequestStepIn(new StepInArguments { ThreadId = ThreadId }, cancellationToken));

    public Task StepOverAsync(CancellationToken cancellationToken = default) => ResumeAsync(
        client => client.RequestNext(new NextArguments { ThreadId = ThreadId }, cancellationToken));

    public Task StepOutAsync(CancellationToken cancellationToken = default) => ResumeAsync(
        client => client.RequestStepOut(new StepOutArguments { ThreadId = ThreadId }, cancellationToken));

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (Ownership == FishboneDebugSessionOwnership.Attached)
        {
            await DisconnectAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        if (State is FishboneDebugSessionState.Completed or FishboneDebugSessionState.Faulted)
            return;
        PublishState(FishboneDebugSessionState.Stopping);
        try
        {
            if (_client is not null)
                await _client.RequestTerminate(new TerminateArguments(), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Process cleanup below is authoritative when the protocol transport is already gone.
        }
        await WaitForExitOrKillAsync().ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (State is FishboneDebugSessionState.Completed or FishboneDebugSessionState.Faulted)
            return;
        PublishState(FishboneDebugSessionState.Stopping);
        try
        {
            // a detached host whose script was on its last line finishes and closes the
            // connection before its answer goes out, and the dap client waits for that answer
            // forever. the connection closing after the request means the disconnect is done
            if (_client is not null)
                await Task.WhenAny(
                    _client.RequestDisconnect(new DisconnectArguments { TerminateDebuggee = false }, cancellationToken),
                    _transportClosed).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            PublishState(FishboneDebugSessionState.Completed);
            Publish(new FishboneDebugTerminated(null));
            _tcpClient?.Dispose();
        }
    }

    private Process StartHost()
    {
        FishboneDapHostCommand host = (_hostLocator ?? throw new InvalidOperationException("No DAP host locator was configured.")).Locate();
        var startInfo = new ProcessStartInfo(host.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_launchScriptPath) ?? AppContext.BaseDirectory
        };
        foreach (string argument in host.PrefixArguments) startInfo.ArgumentList.Add(argument);
        startInfo.ArgumentList.Add(_launchScriptPath!);
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add("0");
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start()) throw new InvalidOperationException("Could not start fishbone-dap.");
        _ = PumpStandardErrorAsync(process, _lifetime.Token);
        return process;
    }

    private static async Task<string> ReadEndpointAsync(Process process, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string? line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(line) ? throw new InvalidOperationException("fishbone-dap did not publish an endpoint.") : line;
    }

    private async Task PumpStandardErrorAsync(Process process, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return;
            Publish(new FishboneDebugOutput(line + Environment.NewLine, FishboneDebugOutputCategory.Stderr));
        }
    }

    private static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        int separator = endpoint.LastIndexOf(':');
        if (separator <= 0 || !int.TryParse(endpoint[(separator + 1)..], out int port))
            throw new FormatException($"Invalid fishbone-dap endpoint: {endpoint}");
        return (endpoint[..separator], port);
    }

    private async Task ResumeAsync(Func<DebugAdapterClient, Task> request)
    {
        if (State != FishboneDebugSessionState.Paused) return;
        int pause = Volatile.Read(ref _generation);
        await request(RequireClient()).ConfigureAwait(false);
        // the pause is over once the adapter accepts, before its continued event arrives, so
        // this pause's handles stop working now. the next pause can be announced before the
        // answer arrives, and its handles are already newer, so they're left alone
        Interlocked.CompareExchange(ref _generation, pause + 1, pause);
    }

    private async Task PumpEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (ProtocolEvent item in _events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                switch (item)
                {
                    case StoppedProtocolEvent stopped:
                        await PublishPauseAsync(stopped.Value, cancellationToken).ConfigureAwait(false);
                        break;
                    case OutputProtocolEvent output:
                        Publish(new FishboneDebugOutput(output.Value.Output, output.Value.Category == OutputEventCategory.StandardError
                            ? FishboneDebugOutputCategory.Stderr : FishboneDebugOutputCategory.Stdout));
                        break;
                    case ContinuedProtocolEvent:
                        PublishState(FishboneDebugSessionState.Running);
                        Publish(new FishboneDebugContinued());
                        break;
                    case TerminatedProtocolEvent:
                        if (_exitCode is not null and not 0 && _lastException is not null)
                            Publish(new FishboneDebugFailed(new InvalidOperationException(
                                $"{_lastException.Id}: {_lastException.Description}")));
                        PublishState(FishboneDebugSessionState.Completed);
                        Publish(new FishboneDebugTerminated(_exitCode));
                        break;
                    case TransportFailedProtocolEvent failed:
                        if (State is FishboneDebugSessionState.Completed or FishboneDebugSessionState.Stopping)
                            break;
                        PublishState(FishboneDebugSessionState.Faulted);
                        Publish(new FishboneDebugFailed(failed.Exception));
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            PublishState(FishboneDebugSessionState.Faulted);
            Publish(new FishboneDebugFailed(exception));
        }
    }

    private async Task PublishPauseAsync(StoppedEvent stopped, CancellationToken cancellationToken)
    {
        int generation = Interlocked.Increment(ref _generation);
        long threadId = stopped.ThreadId ?? ThreadId;
        var stack = await RequireClient().RequestStackTrace(new StackTraceArguments { ThreadId = threadId }, cancellationToken).ConfigureAwait(false);
        var frames = ImmutableArray.CreateBuilder<FishboneDebugFrame>();
        foreach (DapStackFrame frame in stack.StackFrames ?? [])
        {
            var scopesResponse = await RequireClient().RequestScopes(new ScopesArguments { FrameId = frame.Id }, cancellationToken).ConfigureAwait(false);
            var scopes = ImmutableArray.CreateBuilder<FishboneDebugScope>();
            foreach (Scope scope in scopesResponse.Scopes)
            {
                var handle = new FishboneVariableHandle(generation, scope.VariablesReference);
                var variablesResponse = await RequireClient().RequestVariables(new VariablesArguments { VariablesReference = scope.VariablesReference }, cancellationToken).ConfigureAwait(false);
                scopes.Add(new FishboneDebugScope(scope.Name, handle,
                    (variablesResponse.Variables ?? []).Select(variable => MapVariable(variable, generation)).ToImmutableArray()));
            }
            frames.Add(new FishboneDebugFrame(frame.Id, frame.Name ?? "<script>", frame.Source?.Path,
                frame.Line, frame.Column, scopes.ToImmutable()));
        }

        FishboneDebugException? exception = null;
        if (stopped.Reason == StoppedEventReason.Exception)
        {
            var info = await RequireClient().RequestExceptionInfo(new ExceptionInfoArguments { ThreadId = threadId }, cancellationToken).ConfigureAwait(false);
            exception = new FishboneDebugException(info.ExceptionId, info.Description);
            _lastException = exception;
        }

        PublishState(FishboneDebugSessionState.Paused);
        Publish(new FishboneDebugPaused(new FishbonePauseSnapshot(generation, stopped.Reason.ToString(), stopped.Description,
            frames.ToImmutable(), exception)));
    }

    // an image's reference is for fetching the image, not for expanding it
    private static FishboneDebugVariable MapVariable(Variable variable, int generation)
    {
        var handle = variable.VariablesReference == 0 ? null : new FishboneVariableHandle(generation, variable.VariablesReference);
        bool isImage = handle is not null && variable.PresentationHint?.Kind?.ToString() == ImageKind;
        // an image that holds several has children too, under the same reference
        bool hasChildren = !isImage || variable.IndexedVariables > 0 || variable.NamedVariables > 0;
        return new FishboneDebugVariable(
            variable.Name, variable.Value, variable.Type,
            hasChildren ? handle : null,
            variable.NamedVariables, variable.IndexedVariables,
            isImage ? handle : null);
    }

    private void Enqueue(ProtocolEvent item) => _events.Writer.TryWrite(item);
    private void Publish(FishboneDebugEvent item) => EventReceived?.Invoke(this, item);
    private void PublishState(FishboneDebugSessionState state)
    {
        State = state;
        Publish(new FishboneDebugStateChanged(state));
    }

    private DebugAdapterClient RequireClient() => _client ?? throw new InvalidOperationException("The DAP client is not connected.");

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (_process is { } process) _exitCode = process.ExitCode;
        if (State is FishboneDebugSessionState.Completed or FishboneDebugSessionState.Stopping) return;
        Enqueue(new TransportFailedProtocolEvent(new IOException("fishbone-dap exited unexpectedly.")));
    }

    private async Task WatchTransportAsync(Task disconnected, CancellationToken cancellationToken)
    {
        // The wrapped transport stream completes 'disconnected' exactly when the protocol reader
        // sees the peer go away, so there is no polling and no false positive under load. A
        // disconnect that arrives after the session already finished is ignored downstream
        // (PumpEventsAsync drops transport faults once the state is Completed/Stopping).
        try
        {
            await disconnected.WaitAsync(cancellationToken).ConfigureAwait(false);
            Enqueue(new TransportFailedProtocolEvent(new IOException("The DAP connection was closed.")));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task WaitForExitOrKillAsync()
    {
        if (_process is null || _process.HasExited) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    private async Task DisposeTransportAsync(bool killProcess)
    {
        if (killProcess) await WaitForExitOrKillAsync().ConfigureAwait(false);
        _client?.Dispose();
        _tcpClient?.Dispose();
        _process?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (State is FishboneDebugSessionState.Running or FishboneDebugSessionState.Paused)
            await StopAsync().ConfigureAwait(false);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _events.Writer.TryComplete();
        if (_eventPump is not null)
        {
#pragma warning disable VSTHRD003
            try { await _eventPump.ConfigureAwait(false); } catch (OperationCanceledException) { }
#pragma warning restore VSTHRD003
        }
        if (_transportMonitor is not null)
        {
#pragma warning disable VSTHRD003
            try { await _transportMonitor.ConfigureAwait(false); } catch (OperationCanceledException) { }
#pragma warning restore VSTHRD003
        }
        // after terminated the host waits for us to hang up before it exits, so hang up first.
        // only then: a hang-up while the script still runs makes the host finish it unattended
        if (State == FishboneDebugSessionState.Completed)
            _tcpClient?.Dispose();
        await DisposeTransportAsync(killProcess: true).ConfigureAwait(false);
        _requestGate.Dispose();
        _lifetime.Dispose();
    }

    private abstract record ProtocolEvent;
    private sealed record StoppedProtocolEvent(StoppedEvent Value) : ProtocolEvent;
    private sealed record OutputProtocolEvent(OutputEvent Value) : ProtocolEvent;
    private sealed record ContinuedProtocolEvent : ProtocolEvent;
    private sealed record TerminatedProtocolEvent : ProtocolEvent;
    private sealed record TransportFailedProtocolEvent(Exception Exception) : ProtocolEvent;
}