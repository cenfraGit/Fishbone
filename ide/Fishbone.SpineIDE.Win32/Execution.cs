using Fishbone.DebugClient;
using SpineIDE.Services;
using System.Diagnostics;
using System.Text;

namespace SpineIDE.Win32;

internal static partial class Program
{
    private static ScriptSession _session = null!;
    private static readonly Stopwatch _runClock = new();

    // only touched on the ui thread
    private static bool _running;
    private static bool _paused;
    // the pause after the last statement. resuming it ends the session
    private static bool _atProgramExit;
    // the error the script stopped on, already in the output, so it isn't written again at the end
    private static string? _shownError;
    // a run under the debugger, started here or attached to a host
    private static bool _debugging;

    // the session raises its events on any thread, so each one is posted to the ui thread
    private static void SetupSession()
    {
        _session = new ScriptSession(new FishboneDebugClientSessionFactory(new FishboneDapHostLocator()));
        _session.Started += () => Post(() =>
        {
            SetWindowTextW(_output, "");
            _shownError = null;
            ClearVariables();
            ClearPreview();
            RefreshWatches();
        });
        _session.Output += text => Post(() =>
        {
            if (_shownError is null || text.Trim() != _shownError)
                AppendOutput(text);
        });
        _session.Paused += (snapshot, session, isProgramExit) => Post(() => OnPaused(snapshot, session, isProgramExit));
        _session.Continued += () => Post(() =>
        {
            _paused = false;
            UpdateToolbar();
            ShowCurrentLine(-1);
            SetWindowTextW(_status, "running...");
        });
    }

    private static async void Run()
    {
        if (_running)
            return;
        BeginExecution("running...", debugging: false);

        string? directory = _filePath is null ? null : Path.GetDirectoryName(_filePath);
        ScriptRunOutcome? outcome = await _session.RunAsync(Encoding.UTF8.GetString(GetEditorBytes()), directory, ReadInput);
        Post(() => EndExecution(outcome));
    }

    private static async void DebugOrContinue()
    {
        if (_paused)
        {
            Resume(_session.ContinueAsync);
            return;
        }
        // the debug host runs the script from its file, so it's saved first
        if (_running || !Save())
            return;
        BeginExecution("starting the debugger...", debugging: true);

        ScriptRunOutcome? outcome = await _session.DebugAsync(_filePath!, BreakpointLines());
        Post(() => EndExecution(outcome));
    }

    private const uint SCI_SETREADONLY = 2171;

    // continuing and stepping. either can end the session, so the images are kept for the preview
    // first: every one at the pause after the last statement, otherwise the ones it shows
    private static async void Resume(Func<Task> resume)
    {
        if (!_paused)
            return;
        await KeepImagesAsync();
        try
        {
            await resume();
        }
        catch (Exception exception)
        {
            Post(() => SetWindowTextW(_status, $"couldn't continue: {exception.Message}"));
        }
    }

    private static async void StopSession()
    {
        if (_paused)
            await KeepImagesAsync();
        await _session.StopAsync();
    }

    private static Task KeepImagesAsync()
    {
        if (_atProgramExit)
            return KeepFinalImagesAsync();
        foreach (var (name, image) in _previewImages)
            _keptImages[name] = image;
        return Task.CompletedTask;
    }

    private static async void Attach(int port)
    {
        BeginExecution($"attaching to port {port}...", debugging: true);
        ScriptRunOutcome? outcome = await _session.AttachAsync("127.0.0.1", port, OpenRemoteSource);
        Post(() =>
        {
            _remoteName = null;
            _remoteBuiltIns = null;
            Sci(SCI_SETREADONLY, 0);
            UpdateTitle();
            EndExecution(outcome);
        });
    }

    // shows the host's script. it's the host's copy, so it can't be edited here
    private static Task<IReadOnlyList<int>> OpenRemoteSource(FishboneDebugSource source)
    {
        var opened = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            _remoteName = source.Name;
            Sci(SCI_SETREADONLY, 0);
            LoadDocument(source.Content, null);
            Sci(SCI_SETREADONLY, 1);
            opened.SetResult(BreakpointLines());
        });
        return opened.Task;
    }

    private static void BeginExecution(string status, bool debugging)
    {
        _running = true;
        _debugging = debugging;
        UpdateToolbar();
        _runClock.Restart();
        SetWindowTextW(_status, status);
    }

    private static void EndExecution(ScriptRunOutcome? outcome)
    {
        _running = false;
        _paused = false;
        _debugging = false;
        ShowCurrentLine(-1);
        UpdateToolbar();
        // null means a newer run replaced this one, and that one reports itself
        if (outcome is null)
            return;

        foreach (ScriptExecutionError error in outcome.Errors.Where(error => _shownError is null || !error.ExMessage.Contains(_shownError)))
            AppendOutput(error.HasLocation
                ? $"error at {error.LocationDisplay.ToLowerInvariant()}: {error.ExMessage}{Environment.NewLine}"
                : $"error: {error.ExMessage}{Environment.NewLine}");

        if (outcome.Environment is not null)
            ShowFinalVariables(outcome.Environment, outcome.Configuration);

        string result = outcome.Errors.Count > 0 ? "finished with errors" : "finished";
        SetWindowTextW(_status, $"{result} in {_runClock.Elapsed.TotalMilliseconds:F0} ms");
    }

    private static void OnPaused(FishbonePauseSnapshot snapshot, IFishboneDebugClientSession session, bool isProgramExit)
    {
        FishboneDebugFrame? frame = snapshot.Frames.FirstOrDefault();
        ShowDebugVariables(frame, session);
        if (_remoteName is not null && _remoteBuiltIns is null)
            LoadRemoteBuiltIns(session);
        _paused = true;
        _atProgramExit = isProgramExit;
        UpdateToolbar();

        // the error shows right away. the script can't go on from it, so continuing or stepping ends it
        if (snapshot.Exception is { } error)
        {
            _shownError = error.Description ?? error.Id;
            AppendOutput($"error at line {frame?.Line}: {_shownError}{Environment.NewLine}");
            if (frame is not null)
                ShowCurrentLine(frame.Line - 1);
            SetWindowTextW(_status, $"stopped on an error at line {frame?.Line}. continue or step to end the script");
            return;
        }

        // the pause after the last statement only shows the final values. it stays until the
        // user continues, so they can still be looked at
        if (isProgramExit)
        {
            ShowCurrentLine(-1);
            SetWindowTextW(_status, "the script finished. F5 ends the session");
            return;
        }

        if (frame is not null)
            ShowCurrentLine(frame.Line - 1);
        SetWindowTextW(_status, $"paused ({snapshot.Reason}) at line {frame?.Line}");
    }

    // --------------------------------------------------------------------------------
    // input()
    // --------------------------------------------------------------------------------

    private static TaskCompletionSource<string>? _inputAnswer;

    // the session calls this on the script's thread, and waits on the answer
    private static Task<string> ReadInput(CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            _inputAnswer = answer;
            EnableWindow(_input, true);
            SetFocus(_input);
            SetWindowTextW(_status, "waiting for input...");
        });
        cancellationToken.Register(() => Post(() => EndInput(null)));
        return answer.Task;
    }

    private static void SubmitInput()
    {
        var text = new StringBuilder(GetWindowTextLengthW(_input) + 1);
        GetWindowTextW(_input, text, text.Capacity);
        EndInput(text.ToString());
    }

    // null means the script stopped waiting
    private static void EndInput(string? line)
    {
        if (_inputAnswer is null)
            return;
        if (line is null)
            _inputAnswer.TrySetCanceled();
        else
            _inputAnswer.TrySetResult(line);
        _inputAnswer = null;
        SetWindowTextW(_input, "");
        EnableWindow(_input, false);
        SetFocus(_editor);
        SetWindowTextW(_status, "running...");
    }

    private static void AppendOutput(string text)
    {
        int end = GetWindowTextLengthW(_output);
        SendMessageW(_output, EM_SETSEL, end, end);
        SendMessageW(_output, EM_REPLACESEL, 0, text.ReplaceLineEndings("\r\n"));
    }
}
