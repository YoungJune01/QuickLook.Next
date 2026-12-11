using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Independent of the authenticated host protocols. One client, one bounded buffer, one
// dispatcher admission at a time. The UI does not wait for a pipe read or a client disconnect.
[SupportedOSPlatform("windows")]
internal sealed class ExternalPreviewServer : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly NamedPipeServerStream _pipe;
    private readonly Task _completion;
    private int _disposed;

    public static string CurrentPipeName()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        using Process process = Process.GetCurrentProcess();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("Current user SID is unavailable.");
        return FormattableString.Invariant($"QuickLook.Next.Preview.v1.{sid}.{process.SessionId}");
    }

    public ExternalPreviewServer(string pipeName, Func<ExternalPreviewRequest, CancellationToken, Task> dispatch)
    {
        _pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _completion = Task.Run(() => RunAsync(dispatch, _shutdown.Token));
    }

    private async Task RunAsync(Func<ExternalPreviewRequest, CancellationToken, Task> dispatch, CancellationToken token)
    {
        byte[] buffer = new byte[ExternalPreviewProtocol.MaximumRequestBytes + 1];
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                ExternalPreviewRequest? request = null;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    deadline.CancelAfter(RequestTimeout);
                    try
                    {
                        request = await ExternalPreviewProtocol.ReadAsync(_pipe, buffer, deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                    catch (IOException) { } // Broken or abandoned client connection.
                }
                if (token.IsCancellationRequested)
                    break;
                _pipe.Disconnect();
                if (request is { } valid)
                    await dispatch(valid, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Fail closed on listener failure; never replace it with a broader-access pipe.
            DiagLog.Write("App", "external preview listener stopped: " + ex.GetType().Name);
        }
        finally { _pipe.Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _shutdown.Cancel();
        _pipe.Dispose();
        _ = _completion.ContinueWith(_ => _shutdown.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
