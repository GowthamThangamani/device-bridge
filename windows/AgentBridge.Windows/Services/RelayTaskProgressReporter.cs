using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Windows.Services;

public sealed class RelayTaskProgressReporter : IAsyncDisposable
{
    private const int MaxOutputLength = 16_000;
    private const int MaxActions = 12;
    private const int MaxMessageLength = 500;
    private const int MaxActionLength = 400;
    private static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(5);

    private readonly RelayHostClient _relayClient;
    private readonly string _commandId;
    private readonly Action<string> _onError;
    private readonly Action _onCancelRequested;
    private readonly CancellationTokenSource _cancellation;
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly StringBuilder _output = new();
    private readonly List<string> _actions = [];
    private readonly Task _publishLoop;
    private string _phase = "starting";
    private string _message = "Starting the task.";
    private bool _publishFailureReported;

    public RelayTaskProgressReporter(
        RelayHostClient relayClient,
        string commandId,
        CancellationToken cancellationToken,
        Action<string> onError,
        Action onCancelRequested)
    {
        _relayClient = relayClient;
        _commandId = commandId;
        _onError = onError;
        _onCancelRequested = onCancelRequested;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _publishLoop = PublishLoopAsync();
    }

    public void SetPhase(string phase, string message)
    {
        lock (_stateGate)
        {
            _phase = phase;
            _message = message.Length <= MaxMessageLength
                ? message
                : message[..MaxMessageLength];
        }
    }

    public void AppendOutput(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        lock (_stateGate)
        {
            _output.Append(text);
            if (_output.Length > MaxOutputLength)
            {
                _output.Remove(0, _output.Length - MaxOutputLength);
            }
        }
    }

    public void AppendAction(string action)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return;
        }

        lock (_stateGate)
        {
            _actions.Add(
                action.Length <= MaxActionLength
                    ? action
                    : action[..MaxActionLength]);
            if (_actions.Count > MaxActions)
            {
                _actions.RemoveAt(0);
            }
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_cancellation.IsCancellationRequested)
        {
            return;
        }

        await PublishSnapshotAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        try
        {
            await _publishLoop;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            _publishGate.Dispose();
            _cancellation.Dispose();
        }
    }

    private async Task PublishLoopAsync()
    {
        using var timer = new PeriodicTimer(PublishInterval);
        while (await timer.WaitForNextTickAsync(_cancellation.Token))
        {
            await PublishSnapshotAsync(_cancellation.Token);
        }
    }

    private async Task PublishSnapshotAsync(CancellationToken cancellationToken)
    {
        await _publishGate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = CaptureSnapshot();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _cancellation.Token);
            timeout.CancelAfter(PublishTimeout);

            try
            {
                var result = await _relayClient.UpdateTaskProgressAsync(
                    _commandId,
                    snapshot.Phase,
                    snapshot.Message,
                    snapshot.Output,
                    snapshot.Actions,
                    timeout.Token);
                if (!result.Updated)
                {
                    throw new InvalidOperationException(
                        "The relay did not accept the live task progress update.");
                }

                if (_publishFailureReported)
                {
                    _onError("Live task progress updates have resumed.");
                    _publishFailureReported = false;
                }

                if (result.CancelRequested)
                {
                    SetPhase("cancelling", "Stop requested from the phone; stopping the task.");
                    _onCancelRequested();
                }
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested ||
                _cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException exception)
            {
                ReportPublishFailure($"Live task progress update timed out: {exception.Message}");
            }
            catch (Exception exception) when (
                exception is HttpRequestException or
                IOException or
                InvalidOperationException or
                JsonException)
            {
                ReportPublishFailure($"Could not send live task progress: {exception.Message}");
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }

    private ProgressSnapshot CaptureSnapshot()
    {
        lock (_stateGate)
        {
            return new ProgressSnapshot(
                _phase,
                _message,
                _output.ToString(),
                _actions.ToArray());
        }
    }

    private void ReportPublishFailure(string message)
    {
        if (_publishFailureReported)
        {
            return;
        }

        _publishFailureReported = true;
        _onError(message);
    }

    private sealed record ProgressSnapshot(
        string Phase,
        string Message,
        string Output,
        IReadOnlyList<string> Actions);
}
